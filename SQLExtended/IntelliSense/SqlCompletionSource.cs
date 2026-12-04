using Microsoft.VisualStudio.Core.Imaging;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.Data;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Adornments;
using Microsoft.VisualStudio.Threading;
using SQLExtended.Cache;
using SQLExtended.Cache.Models;
using SQLExtended.Formatting;
using SQLExtended.Localization;
using SQLExtended.Snippets;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SQLExtended.IntelliSense;

/// <summary>
/// Provides table/view completion and column completion from the shared schema cache.
/// Table completion triggers after FROM, JOIN, INTO, UPDATE, DELETE keywords.
/// Column completion triggers after alias/table dot or in SELECT/WHERE/ON contexts.
/// </summary>
internal sealed class SqlCompletionSource : IAsyncCompletionSource
{
    private static readonly ImmutableArray<CompletionFilter> TableFilter =
        ImmutableArray.Create(new CompletionFilter(Loc.Instance["L_Tables_193daf13"], "T", new ImageElement(CompletionIcons.Table.ToImageId())));
    private static readonly ImmutableArray<CompletionFilter> ViewFilter =
        ImmutableArray.Create(new CompletionFilter(Loc.Instance["L_Views_24be6128"], "V", new ImageElement(CompletionIcons.View.ToImageId())));
    private static readonly ImmutableArray<CompletionFilter> LinkedServerFilter =
        ImmutableArray.Create(new CompletionFilter(Loc.Instance["L_Linked_servers_30b21d47"], "L", new ImageElement(CompletionIcons.LinkedServer.ToImageId())));
    private static readonly ImmutableArray<CompletionFilter> SynonymFilter =
        ImmutableArray.Create(new CompletionFilter(Loc.Instance["L_Synonyms_275759b4"], "Y", new ImageElement(CompletionIcons.Synonym.ToImageId())));
    private static readonly ImmutableArray<CompletionFilter> ColumnFilter =
        ImmutableArray.Create(new CompletionFilter(Loc.Instance["L_Columns_cf723c59"], "C", new ImageElement(CompletionIcons.Column.ToImageId())));
    private static readonly ImmutableArray<CompletionFilter> AliasFilter =
        ImmutableArray.Create(new CompletionFilter(Loc.Instance["L_Aliases_6a8b49f2"], "A", new ImageElement(CompletionIcons.Alias.ToImageId())));
    private static readonly ImmutableArray<CompletionFilter> ProcFilter =
        ImmutableArray.Create(new CompletionFilter(Loc.Instance["L_Procedures_d682fc9d"], "P", new ImageElement(CompletionIcons.StoredProcedure.ToImageId())));
    private static readonly ImmutableArray<CompletionFilter> FunctionFilter =
        ImmutableArray.Create(new CompletionFilter(Loc.Instance["L_Functions_2b961dea"], "F", new ImageElement(CompletionIcons.ScalarFunction.ToImageId())));
    private static readonly ImmutableArray<CompletionFilter> KeywordFilter =
        ImmutableArray.Create(new CompletionFilter(Loc.Instance["L_Keywords_f530db58"], "K", new ImageElement(CompletionIcons.Keyword.ToImageId())));
    private static readonly CompletionFilter SnippetFilterItem =
        new CompletionFilter(Loc.Instance["L_Snippets_ae05fb5b"], "S", new ImageElement(CompletionIcons.Snippet.ToImageId()));
    private static readonly ImmutableArray<CompletionFilter> SnippetFilter =
        ImmutableArray.Create(SnippetFilterItem);
    private static readonly ImmutableArray<CompletionFilter> DatabaseFilter =
        ImmutableArray.Create(new CompletionFilter(Loc.Instance["L_Databases_d9df769b"], "D", new ImageElement(CompletionIcons.Database.ToImageId())));
    private static readonly ImmutableArray<CompletionFilter> SchemaFilter =
        ImmutableArray.Create(new CompletionFilter(Loc.Instance["L_Schemas_db77ed06"], "H", new ImageElement(CompletionIcons.Schema.ToImageId())));
    private static readonly ImmutableArray<CompletionFilter> EmptyFilters = ImmutableArray<CompletionFilter>.Empty;

    // --- Current-window local tables (#temp, ##global, @tableVar) ---
    // Derived entirely from this window's buffer, memoized on the snapshot version so a
    // burst of keystrokes reuses one parse. Per-view because the source is created per
    // ITextView (see SqlCompletionSourceProvider), giving each window its own local scope.
    private int _localTablesVersion = -1;
    private IReadOnlyList<LocalTableScanner.LocalTable> _localTables;

    // Snapshot text is needed by both InitializeCompletion (UI thread) and
    // GetCompletionContextAsync for the same trigger. GetText() copies the whole buffer —
    // a large allocation that, repeated per keystroke on a big script, drives GC pauses felt
    // as scroll/typing jank. Cache it by snapshot version so one keystroke copies at most once.
    /// <summary>
    /// The display and matching settings for the session being built, captured on the UI thread in
    /// <see cref="InitializeCompletion"/> and read by the background phases.
    ///
    /// <para><c>SQLExtendedSettings.Current</c> faults itself in on first touch and must not do that from a
    /// worker thread (Diagnostics/CLAUDE.md), and <see cref="GetCompletionContextAsync"/> - where the items
    /// and their suffixes are actually built - is one. Capturing it per session also means the whole list is
    /// built from one consistent set of values rather than re-reading a static between items.</para>
    /// </summary>
    private Settings.SQLExtendedSettings _sessionSettings = new();

    private int _snapshotTextVersion = -1;
    private string _snapshotText;

    private string GetSnapshotText(ITextSnapshot snapshot)
    {
        int version = snapshot.Version.VersionNumber;
        if (_snapshotText != null && _snapshotTextVersion == version)
            return _snapshotText;

        _snapshotText = snapshot.GetText();
        _snapshotTextVersion = version;
        return _snapshotText;
    }

    private IReadOnlyList<LocalTableScanner.LocalTable> GetLocalTables(ITextSnapshot snapshot)
    {
        int version = snapshot.Version.VersionNumber;
        if (_localTables != null && _localTablesVersion == version)
            return _localTables;

        _localTables = LocalTableScanner.Scan(snapshot.GetText());
        _localTablesVersion = version;
        return _localTables;
    }

    /// <summary>
    /// Returns the columns of a local table (with empty PK/FK flags) when <paramref name="tableName"/>
    /// names one in the current window; otherwise null so the caller falls back to the shared cache.
    /// </summary>
    private static IReadOnlyList<(CachedColumn Column, bool IsPrimaryKey, bool IsForeignKey)> TryGetLocalColumns(
        IReadOnlyList<LocalTableScanner.LocalTable> localTables, string tableName)
    {
        var local = LocalTableScanner.Find(localTables, tableName);
        if (local == null)
            return null;
        return local.Columns.Select(c => (c, false, false)).ToList();
    }

    public CompletionStartData InitializeCompletion(
        CompletionTrigger trigger, SnapshotPoint triggerLocation, CancellationToken token)
    {
        DebugLog($"[Source] InitializeCompletion reason={trigger.Reason} char='{trigger.Character}' pos={triggerLocation.Position}");

        // The master switch. Gated here rather than in the provider because every route into the list -
        // typing, Ctrl+Space, the command filter and the command handler - arrives through this method,
        // and because leaving the MEF part composed lets the setting take effect without restarting SSMS.
        var settings = Settings.SQLExtendedSettings.Current;
        if (!settings.IntelliSenseEnabled)
            return default;

        _sessionSettings = settings;

        // Don't participate if triggered by deletion
        if (trigger.Reason == CompletionTriggerReason.Backspace ||
            trigger.Reason == CompletionTriggerReason.Deletion)
            return default;

        var snapshot = triggerLocation.Snapshot;
        int position = triggerLocation.Position;

        // Get the full text and analyze context
        string fullText = GetSnapshotText(snapshot);
        var analysis = SqlContextAnalyzer.Analyze(fullText, position);

        DebugLog($"[Source] Context type={analysis.Type}");

        // Inside a string literal nothing is offered: the text there is data the statement will store, not SQL,
        // so a committed item silently rewrites it - and no identifier in it can come from the schema. Gated
        // here for the same reason as the master switch: every route in (typing, Ctrl+Space, the command filter
        // and the command handler) arrives through this method. Lexed from the top of the document, not the
        // line, because an unterminated literal may have been opened on an earlier line.
        // The one deliberate exception is a USE HINT name, which is completed *inside* its quotes on purpose:
        // the names are a closed vocabulary of engine options (not schema) and the item inserts its own quotes.
        if (analysis.Type != SqlContextAnalyzer.CompletionType.UseHintName &&
            SqlQuotePairing.IsInsideString(fullText, position))
        {
            DebugLog("[Source] Inside a string literal - not participating");
            return default;
        }

        switch (analysis.Type)
        {
            case SqlContextAnalyzer.CompletionType.TableName:
            case SqlContextAnalyzer.CompletionType.ColumnAfterDot:
            case SqlContextAnalyzer.CompletionType.ColumnInContext:
            case SqlContextAnalyzer.CompletionType.JoinOnCondition:
            case SqlContextAnalyzer.CompletionType.ProcedureName:
            case SqlContextAnalyzer.CompletionType.InsertColumnTemplate:
            case SqlContextAnalyzer.CompletionType.UpdateSetTemplate:
            case SqlContextAnalyzer.CompletionType.IndexColumn:
            case SqlContextAnalyzer.CompletionType.IndexHintName:
            case SqlContextAnalyzer.CompletionType.DatabaseName:
            case SqlContextAnalyzer.CompletionType.LinkedServerName:
            case SqlContextAnalyzer.CompletionType.CollationName:
                {
                    var span = FindApplicableSpan(triggerLocation, analysis.Type);

                    // "Auto-trigger after keywords". With nothing typed yet, participating here IS the list
                    // opening by itself the moment the keyword lands (FROM, JOIN, EXEC, USE, COLLATE ...).
                    // Off, it waits for a character or for Ctrl+Space, which is what the checkbox promises -
                    // not that completion stops working. ColumnAfterDot is exempt: that list opened because
                    // the user typed '.', which is not a keyword trigger and not what the setting names.
                    if (span.Length == 0 &&
                        analysis.Type != SqlContextAnalyzer.CompletionType.ColumnAfterDot &&
                        !IsExplicitInvoke(trigger) &&
                        !settings.AutoTriggerAfterKeyword)
                        return default;

                    return new CompletionStartData(CompletionParticipation.ProvidesItems, span);
                }

            case SqlContextAnalyzer.CompletionType.FunctionArgument:
            case SqlContextAnalyzer.CompletionType.DbccCommand:
            case SqlContextAnalyzer.CompletionType.AlterTarget:
            case SqlContextAnalyzer.CompletionType.AlterTableAction:
            case SqlContextAnalyzer.CompletionType.AlterIndexAction:
            case SqlContextAnalyzer.CompletionType.AlterIndexName:
            case SqlContextAnalyzer.CompletionType.QueryHint:
            case SqlContextAnalyzer.CompletionType.UseHintName:
            case SqlContextAnalyzer.CompletionType.TableHint:
                {
                    // Argument value suggestions (data types, dateparts), DBCC command
                    // names, and ALTER clauses need no DB and should appear immediately —
                    // including right after the triggering '(' or trailing space.
                    var span = FindApplicableSpan(triggerLocation, analysis.Type);
                    return new CompletionStartData(CompletionParticipation.ProvidesItems, span);
                }

            case SqlContextAnalyzer.CompletionType.StarExpansion:
                {
                    // Only on explicit invoke (Ctrl+Space at the star) — popping up while '*'
                    // is typed would risk a later commit char swallowing the star mid-flow.
                    if (!IsExplicitInvoke(trigger))
                        return default;
                    int starLen = Math.Min(analysis.StarReplaceLength, position);
                    var starSpan = new SnapshotSpan(snapshot, position - starLen, starLen);
                    return new CompletionStartData(CompletionParticipation.ProvidesItems, starSpan);
                }

            case SqlContextAnalyzer.CompletionType.Keyword:
                {
                    // For keyword/snippet completion, only participate if user is typing
                    // an identifier (at least 1 char) or explicitly invoked (Ctrl+Space)
                    var span = FindApplicableSpan(triggerLocation, analysis.Type);
                    if (span.Length > 0 || IsExplicitInvoke(trigger))
                        return new CompletionStartData(CompletionParticipation.ProvidesItems, span);
                    return default;
                }

            default:
                DebugLog($"[Source] No participation for context {analysis.Type}");
                return default;
        }
    }

    public async Task<CompletionContext> GetCompletionContextAsync(IAsyncCompletionSession session, CompletionTrigger trigger, SnapshotPoint triggerLocation, SnapshotSpan applicableToSpan, CancellationToken token)
    {
        DebugLog($"[Source] GetCompletionContextAsync reason={trigger.Reason} span=[{applicableToSpan.Start.Position},{applicableToSpan.End.Position}]");
        try
        {
            // Analyze context first — keywords/snippets don't need a DB connection
            string fullText = GetSnapshotText(triggerLocation.Snapshot);
            int position = triggerLocation.Position;
            var analysis = SqlContextAnalyzer.Analyze(fullText, position);
            DebugLog($"[Source] Async context type={analysis.Type}");

            // Keywords and snippets work without a connection
            if (analysis.Type == SqlContextAnalyzer.CompletionType.Keyword)
                return BuildKeywordAndSnippetCompletion(fullText, position);

            // Function argument suggestions (data types, dateparts) need no connection
            if (analysis.Type == SqlContextAnalyzer.CompletionType.FunctionArgument)
                return BuildFunctionArgumentCompletion(analysis.ArgumentKind);

            // DBCC command names need no connection
            if (analysis.Type == SqlContextAnalyzer.CompletionType.DbccCommand)
                return BuildDbccCommandCompletion();

            // ALTER clauses need no connection
            if (analysis.Type == SqlContextAnalyzer.CompletionType.AlterTarget)
                return BuildAlterClauseCompletion(SqlAlterCommands.Targets, Loc.Instance["L_ALTER_target_670df612"]);
            if (analysis.Type == SqlContextAnalyzer.CompletionType.AlterTableAction)
                return BuildAlterClauseCompletion(SqlAlterCommands.TableActions, Loc.Instance["L_ALTER_TABLE_action_801dc1a7"]);
            if (analysis.Type == SqlContextAnalyzer.CompletionType.AlterIndexAction)
                return BuildAlterClauseCompletion(SqlAlterCommands.IndexActions, Loc.Instance["L_ALTER_INDEX_action_9dc4f7cb"]);
            if (analysis.Type == SqlContextAnalyzer.CompletionType.AlterIndexName)
                return BuildAlterClauseCompletion(SqlAlterCommands.IndexNameHints, Loc.Instance["L_index_e540cdd1"]);

            // OPTION ( … ) query hints and USE HINT names need no connection either
            if (analysis.Type == SqlContextAnalyzer.CompletionType.QueryHint)
                return BuildAlterClauseCompletion(SqlQueryHints.Hints, Loc.Instance["L_query_hint_5c37ffc5"]);
            if (analysis.Type == SqlContextAnalyzer.CompletionType.UseHintName)
                return BuildUseHintNameCompletion();
            if (analysis.Type == SqlContextAnalyzer.CompletionType.TableHint)
                return BuildAlterClauseCompletion(SqlQueryHints.TableHints, Loc.Instance["L_table_hint_ebb04685"]);

            // All other completions need a connection + cache
            string connectionString = null;
            string currentDb = null;

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            connectionString = ConnectionHelper.GetActiveConnectionString();
            currentDb = ConnectionHelper.GetCurrentDatabaseName();

            // Remember which server and database this list is built for. The usage history that reorders
            // equally good matches is keyed by that pair — the same dbo.Orders is a different object in every
            // database — and the item manager and commit manager only ever see the buffer, so it is carried
            // there. Stamped on the UI thread, where the connection is known.
            CompletionScope.Set(session.TextView.TextBuffer, SchemaCache.Instance.GetConnectionKey(connectionString), currentDb);
            // Back to a background thread for the rest. The local-table scan (a full ScriptDom
            // parse of the whole buffer) and the database-list query below must NOT run on the UI
            // thread — on a large script the parse alone freezes SSMS. (Task.Yield would have kept
            // the continuation on the UI thread; awaiting the default scheduler leaves it.)
            await TaskScheduler.Default;

            // Database list (USE …) needs only a connection, not a loaded schema cache.
            if (analysis.Type == SqlContextAnalyzer.CompletionType.DatabaseName)
            {
                if (string.IsNullOrEmpty(connectionString))
                    return CompletionContext.Empty;
                return BuildDatabaseCompletion(connectionString);
            }

            // OPENQUERY( and EXEC (…) AT: linked server names, which also need only a connection.
            if (analysis.Type == SqlContextAnalyzer.CompletionType.LinkedServerName)
            {
                if (string.IsNullOrEmpty(connectionString))
                    return CompletionContext.Empty;
                var serverItems = new List<CompletionItem>();
                AppendLinkedServerItems(serverItems, connectionString, SchemaCache.Instance.GetConnectionKey(connectionString));
                return serverItems.Count > 0 ? new CompletionContext(serverItems.ToImmutableArray()) : CompletionContext.Empty;
            }

            // Collation names (COLLATE …) also need only a connection.
            if (analysis.Type == SqlContextAnalyzer.CompletionType.CollationName)
            {
                if (string.IsNullOrEmpty(connectionString))
                    return CompletionContext.Empty;
                return BuildCollationCompletion(connectionString, currentDb);
            }

            if (string.IsNullOrEmpty(connectionString) || string.IsNullOrEmpty(currentDb))
                return CompletionContext.Empty;

            var cache = SchemaCache.Instance;
            string connKey = cache.GetConnectionKey(connectionString);
            var state = cache.GetState(connKey, currentDb);

            // Warm the server's system catalog on any completion rather than waiting for the first
            // "sys." — it is one query per server per session, and starting it here means the list
            // is already in memory the first time someone types the dot instead of the first
            // attempt coming back empty.
            SystemCatalogCache.Instance.EnsureLoaded(connectionString, connKey);

            // The same for the linked server names: a local query, once per server per session.
            if (_sessionSettings.LinkedServerCompletion != Settings.LinkedServerCompletionLevel.Off)
                LinkedServerCache.Instance.EnsureServers(connectionString, connKey);

            // Trigger cache load if not loaded
            if (state == CacheState.NotLoaded)
            {
                _ = cache.LoadDatabaseAsync(connectionString, currentDb);
                return CompletionContext.Empty;
            }

            var localTables = GetLocalTables(triggerLocation.Snapshot);

            switch (analysis.Type)
            {
                case SqlContextAnalyzer.CompletionType.TableName:
                    return BuildTableCompletion(cache, connectionString, connKey, currentDb, analysis, triggerLocation, localTables);

                case SqlContextAnalyzer.CompletionType.ColumnAfterDot:
                    return BuildColumnCompletionForDot(cache, connectionString, connKey, currentDb, analysis, localTables);

                case SqlContextAnalyzer.CompletionType.ColumnInContext:
                    return BuildColumnCompletionForContext(cache, connectionString, connKey, currentDb, analysis, localTables);

                case SqlContextAnalyzer.CompletionType.JoinOnCondition:
                    return BuildJoinConditionCompletion(cache, connectionString, connKey, currentDb, analysis, localTables);

                case SqlContextAnalyzer.CompletionType.ProcedureName:
                    return BuildProcedureCompletion(cache, connectionString, connKey, currentDb, triggerLocation);

                case SqlContextAnalyzer.CompletionType.InsertColumnTemplate:
                    return BuildInsertTemplateCompletion(cache, connectionString, connKey, currentDb, analysis);

                case SqlContextAnalyzer.CompletionType.UpdateSetTemplate:
                    return BuildUpdateTemplateCompletion(cache, connectionString, connKey, currentDb, analysis);

                case SqlContextAnalyzer.CompletionType.IndexColumn:
                    return BuildIndexColumnCompletion(cache, connectionString, connKey, currentDb, analysis, localTables);

                case SqlContextAnalyzer.CompletionType.IndexHintName:
                    return BuildIndexHintNameCompletion(cache, connectionString, connKey, currentDb, analysis);

                case SqlContextAnalyzer.CompletionType.StarExpansion:
                    return BuildStarExpansionCompletion(cache, connectionString, connKey, currentDb, analysis, localTables);

                default:
                    return CompletionContext.Empty;
            }
        }
        catch (OperationCanceledException)
        {
            return CompletionContext.Empty;
        }
        catch
        {
            // Never crash SSMS
            return CompletionContext.Empty;
        }
    }

    public Task<object> GetDescriptionAsync(
        IAsyncCompletionSession session, CompletionItem item, CancellationToken token)
    {
        // Show the carried description for ALTER clause items
        if (item.Properties.TryGetProperty<string>(ClauseDescriptionKey, out var clauseDesc) &&
            !string.IsNullOrEmpty(clauseDesc))
            return Task.FromResult<object>(clauseDesc);

        // Show signature + description for built-in function items
        if (item.Properties.TryGetProperty<string>(BuiltInFunctionKey, out var fnName))
        {
            var fn = SqlBuiltInFunctions.Find(fnName);
            if (fn != null)
                return Task.FromResult<object>($"{fn.Signature}\n{Loc.Instance.Format("L_0_function_returns_1_8b687f4e", fn.Category, fn.ReturnType)}\n\n{fn.Description}");
        }

        // Show syntax + description for DBCC command items
        if (item.Properties.TryGetProperty<string>(DbccCommandKey, out var dbccName))
        {
            var cmd = SqlDbccCommands.Find(dbccName);
            if (cmd != null)
            {
                string syntax = string.IsNullOrEmpty(cmd.Syntax)
                    ? $"DBCC {cmd.Name}"
                    : $"DBCC {cmd.Name} {cmd.Syntax}";
                return Task.FromResult<object>($"{syntax}\n{Loc.Instance.Format("L_0_command_2e7541c4", cmd.Category)}\n\n{cmd.Description}");
            }
        }

        // Show snippet description and resolved body preview for snippet items
        if (item.Filters.Length > 0 && ReferenceEquals(item.Filters[0], SnippetFilterItem))
        {
            var snippet = SnippetManager.Instance.FindByCode(item.DisplayText);
            if (snippet != null)
            {
                string desc = !string.IsNullOrEmpty(snippet.Description)
                    ? snippet.Description + "\n\n"
                    : "";

                // For tooltip, fully resolve all placeholders (system + defaults for custom)
                string preview = SnippetPlaceholderResolver.Resolve(snippet.Body, snippet.Defaults);
                return Task.FromResult<object>($"{desc}{preview}");
            }
        }

        return Task.FromResult<object>(item.DisplayText);
    }

    // --- Table completion (Phase 2 logic) ---

    private CompletionContext BuildTableCompletion(
        ISchemaCache cache, string connectionString, string connKey, string currentDb, SqlContextAnalyzer.AnalysisResult analysis,
        SnapshotPoint triggerLocation, IReadOnlyList<LocalTableScanner.LocalTable> localTables)
    {
        // Determine the already-typed qualifier before the cursor:
        //   []                  → current-db tables/views + server databases
        //   [X]                 → schema X tables (current db) and/or, if X is a database, its schemas
        //   [Db, Schema]        → tables/views in Db.Schema
        int pos = triggerLocation.Position;
        int lookBack = Math.Min(pos, 500);
        string textBefore = triggerLocation.Snapshot.GetText(pos - lookBack, lookBack);
        var parts = SqlCompletionContext.GetQualifierParts(textBefore);

        var items = new List<CompletionItem>();

        // FROM / JOIN: a picked table is inserted with an alias ("dbo.Company c"), unless the setting is off or
        // the name being replaced already has one after it. Null means no alias.
        ISet<string> aliasTaken = _sessionSettings.AutoAliasTables && analysis.AcceptsAlias && !JoinClauseBuilder.IsFollowedByAlias(TextToLineEnd(triggerLocation))
            ? JoinClauseBuilder.NamesInScope(AliasResolver.Resolve(analysis.StatementText))
            : null;

        if (parts.Count == 0)
        {
            // Bare object position: this window's local temp tables/variables first (they're
            // never schema-qualified), then current-database tables/views with schema in the
            // inserted text, then the databases available on the server.
            // A JOIN's target: the foreign keys of the tables already in scope name both the table worth
            // joining and the predicate to join it on, so offer those as whole clauses above the plain list.
            if (analysis.IsJoinTarget)
                AppendJoinClauseItems(items, cache, connKey, currentDb, analysis);

            AppendLocalTableItems(items, localTables, aliasTaken);
            AppendObjectItems(items, cache, connKey, currentDb, schemaFilter: null, qualifyWithSchema: true, aliasTaken: aliasTaken);
            AppendDatabaseItems(items, connectionString, currentDb);
            AppendLinkedServerItems(items, connectionString, connKey);
        }
        else if (parts.Count == 1)
        {
            // Interpretation C: a linked server → its databases (four-part naming).
            AppendLinkedDatabaseItems(items, connectionString, connKey, parts[0]);

            string qualifier = parts[0];

            // Interpretation A: a schema in the current database → its tables/views.
            AppendObjectItems(items, cache, connKey, currentDb, schemaFilter: qualifier, qualifyWithSchema: false, aliasTaken: aliasTaken);

            // Interpretation A': "sys." / "INFORMATION_SCHEMA." — the catalog views and DMVs, which
            // the schema cache does not hold (it loads is_ms_shipped = 0 only).
            AppendSystemObjectItems(items, connectionString, connKey, qualifier, aliasTaken);

            // Interpretation B: a database on the server → all of its tables/views, across every schema, then its
            // schemas. Typing "OtherDb." is nearly always the start of a table name and dbo is the schema an
            // unqualified name resolves to, so making the user type "OtherDb.dbo." was a keystroke nobody expects.
            // A table outside dbo is just as much a name the user may have meant, and leaving it out was silent:
            // a database whose tables live in another schema looked empty. The inserted name carries its schema
            // for every object, dbo included — behind the typed database a bare name would resolve to that
            // database's default schema, which need not be dbo, so the schema is what makes the insert mean what
            // the item displays. Objects come first (the "~obj_" prefix sorts before "~schema_"), then the schema
            // names.
            if (IsKnownDatabase(connectionString, qualifier))
            {
                AppendObjectItems(items, cache, connKey, qualifier, schemaFilter: null, qualifyWithSchema: true,
                    ensureConnectionString: connectionString, aliasTaken: aliasTaken, sortPrefix: "~obj_");
                AppendSchemaItems(items, cache, connectionString, connKey, qualifier);
            }
        }
        else if (parts.Count == 2)
        {
            // database.schema. → tables/views in that database+schema.
            string db = parts[0];
            // "MyDb..Orders" is "MyDb.dbo.Orders", T-SQL's own rule for an omitted part. Filtering the list on
            // the empty string matches no schema at all, so the list came back empty with nothing to explain it.
            string schema = SqlCompletionContext.ResolveSchemaPart(parts[1]);
            if (IsKnownDatabase(connectionString, db))
            {
                AppendObjectItems(items, cache, connKey, db, schemaFilter: schema, qualifyWithSchema: false,
                    ensureConnectionString: connectionString, aliasTaken: aliasTaken);

                // "MyDb.sys." resolves to the same catalog: it is a property of the instance, and the
                // cache is keyed per server for that reason. No per-database load is needed here.
                AppendSystemObjectItems(items, connectionString, connKey, schema, aliasTaken);
            }

            // linkedserver.database. → that remote database's tables across every schema, then its schemas:
            // sp_tables_ex returns TABLE_SCHEM per object, so the whole database is one read and dbo is
            // not privileged here any more than it is for a local database.
            AppendLinkedObjectItems(items, connectionString, connKey, parts[0], parts[1], schema: null, aliasTaken: aliasTaken,
                qualifyWithSchema: true);
            AppendLinkedSchemaItems(items, connectionString, connKey, parts[0], parts[1]);
        }
        else if (parts.Count == 3)
        {
            // linkedserver.database.schema. → the remote tables and views.
            AppendLinkedObjectItems(items, connectionString, connKey, parts[0], parts[1], parts[2], aliasTaken);
        }

        return items.Count > 0
            ? new CompletionContext(items.ToImmutableArray())
            : CompletionContext.Empty;
    }

    /// <summary>The rest of the cursor's line, at most 200 characters.</summary>
    private static string TextToLineEnd(SnapshotPoint point)
    {
        var line = point.GetContainingLine();
        return point.Snapshot.GetText(point.Position, Math.Min(line.End.Position - point.Position, 200));
    }

    /// <summary>" alias" for a table being inserted, or empty when <paramref name="aliasTaken"/> is null (no alias here).</summary>
    private static string AliasSuffix(string tableName, ISet<string> aliasTaken) =>
        aliasTaken == null ? string.Empty : " " + JoinClauseBuilder.MakeAlias(tableName, aliasTaken, Settings.SQLExtendedSettings.Current.UppercaseTableAliases);

    /// <summary>
    /// Whether a synonym belongs in a list of the given object types. One whose target could not be resolved (a linked
    /// server, or a database this login cannot read) belongs in every such list: offering it where it does not fit
    /// costs a glance, while leaving it out is the gap this exists to close - and cross-server synonyms are the
    /// commonest kind.
    /// </summary>
    private static bool SynonymMayTarget(CachedObject synonym, params string[] types) =>
        synonym.BaseObjectType == null || Array.IndexOf(types, synonym.BaseObjectType) >= 0;

    /// <summary>"Synonym → [db].[dbo].[Target]", or plain "Synonym" if the target was never read.</summary>
    private static string SynonymSuffix(CachedObject synonym) =>
        string.IsNullOrEmpty(synonym.BaseObjectName)
            ? Loc.Instance["L_Synonym_76ea3a6d"]
            : Loc.Instance.Format("L_Synonym_0_597b95be", synonym.BaseObjectName);

    /// <summary>
    /// Appends table/view completion items for a database. When <paramref name="qualifyWithSchema"/> the inserted
    /// text is "schema.object"; otherwise just the object name (the schema, or the schema part of a four-part
    /// linked name, was already typed and stays put). The bare <c>FROM</c> list and the <c>OtherDb.</c> /
    /// <c>LinkedSrv.db.</c> form both qualify: behind a database qualifier a bare name resolves to that database's
    /// default schema, which is not necessarily <c>dbo</c>, so a <c>dbo</c> object carries its schema there too —
    /// the insert would otherwise be ambiguous and would not match the displayed name. The replacement span starts
    /// after the typed dot, so this whole text is what lands in the editor.
    /// If the target database is not yet cached and <paramref name="ensureConnectionString"/> is supplied, a
    /// background load is kicked off and this pass reads the schema — or, with no <paramref name="schemaFilter"/>,
    /// every schema — directly (<see cref="CrossDatabaseLookup"/>) rather than showing nothing.
    /// </summary>
    private void AppendObjectItems(
        List<CompletionItem> items, ISchemaCache cache, string connKey, string database,
        string schemaFilter, bool qualifyWithSchema, string ensureConnectionString = null, ISet<string> aliasTaken = null,
        string sortPrefix = null)
    {
        IReadOnlyList<CachedObject> objects;
        if (ensureConnectionString != null && !EnsureDatabaseLoaded(cache, ensureConnectionString, connKey, database))
        {
            // The load has just been started, but it reads every object, column, index and foreign key in the
            // database and does not finish inside one keystroke — so waiting for it would answer this list
            // with nothing, which is the failure this path exists to remove. What is being completed is read
            // directly instead — one schema, or every schema for the bare-database form — and
            // CrossDatabaseLookup memoises the answer, success and failure alike.
            objects = schemaFilter == null
                ? CrossDatabaseLookup.GetObjects(ensureConnectionString, database)
                : CrossDatabaseLookup.GetObjects(ensureConnectionString, database, schemaFilter);
        }
        else
        {
            objects = cache.GetObjects(connKey, database);
        }

        if (objects == null || objects.Count == 0)
            return;

        foreach (var obj in objects)
        {
            string type = obj.ObjectType?.Trim();
            if (type != "U" && type != "V" && !(type == "SN" && SynonymMayTarget(obj, "U", "V")))
                continue;

            if (schemaFilter != null &&
                !string.Equals(obj.SchemaName, schemaFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            string insertText = ObjectCompletionText.InsertText(obj.SchemaName, obj.ObjectName, qualifyWithSchema) + AliasSuffix(obj.ObjectName, aliasTaken);
            string displayText = $"{obj.SchemaName}.{obj.ObjectName}";

            // Row counts are the one part of this suffix that costs something to be wrong about: they are
            // whatever the cache last loaded, so on a busy table the number is stale by construction. The
            // setting is for people who would rather see no number than an old one.
            string suffix = type == "SN"
                ? SynonymSuffix(obj)
                : type != "U"
                    ? Loc.Instance["L_View_69bd4ef9"]
                    : _sessionSettings.ShowRowCounts
                        ? Loc.Instance.Format("L_Table_0_N0_rows_bbb5035f", obj.RowCount)
                        : Loc.Instance["L_Table_0424f6e7"];

            var icon = new ImageElement(CompletionIcons.ForObjectType(type).ToImageId());
            var filters = type == "U" ? TableFilter : type == "V" ? ViewFilter : SynonymFilter;

            items.Add(new CompletionItem(
                displayText: displayText,
                source: this,
                icon: icon,
                filters: filters,
                suffix: suffix,
                insertText: insertText,
                sortText: sortPrefix + displayText,
                // The quoted form is in the filter text too, so a user who starts with "[" — how you reach
                // a name with a space in it — still matches the item.
                filterText: ObjectCompletionText.FilterText(displayText, obj.ObjectName),
                attributeIcons: ImmutableArray<ImageElement>.Empty));
        }
    }

    /// <summary>
    /// Appends the catalog views, DMVs and table-valued DMVs of <c>sys</c> / <c>INFORMATION_SCHEMA</c>
    /// when that is the schema the user typed. These live in <see cref="SystemCatalogCache"/> rather
    /// than the schema cache — see that class for why they are held per server rather than per
    /// database — so this is a second pass over a different store, not a filter change on the first.
    ///
    /// Only ever called with a schema qualifier already typed. Folding these into the bare object
    /// list would bury a database's own tables under ~1,100 system objects, which is the opposite of
    /// useful; the user asks for them by typing "sys.".
    /// </summary>
    private void AppendSystemObjectItems(List<CompletionItem> items, string connectionString, string connKey, string schema, ISet<string> aliasTaken = null)
    {
        if (!SystemCatalogCache.IsSystemSchema(schema))
            return;
        if (!SystemCatalogCache.Instance.EnsureLoaded(connectionString, connKey))
            return;

        foreach (var obj in SystemCatalogCache.Instance.GetObjects(connKey))
        {
            if (!string.Equals(obj.SchemaName, schema, StringComparison.OrdinalIgnoreCase))
                continue;

            string type = obj.ObjectType;

            // Scalar functions have no place in a FROM clause; they are offered by
            // BuildFunctionCompletion for the "SELECT sys.…" position instead.
            if (type == "FN")
                continue;

            string typeLabel = type switch
            {
                "U" => Loc.Instance["L_System_table_18a8228c"],
                "V" => obj.ObjectName.StartsWith("dm_", StringComparison.OrdinalIgnoreCase)
                    ? Loc.Instance["L_Dynamic_management_view_f7bf62d9"]
                    : Loc.Instance["L_System_view_47b87ee4"],
                "IF" or "TF" => Loc.Instance["L_Table_valued_function_78741224"],
                _ => Loc.Instance["L_System_object_63f68876"]
            };

            var filters = type == "U" ? TableFilter
                        : type == "V" ? ViewFilter
                        : FunctionFilter;

            string displayText = $"{obj.SchemaName}.{obj.ObjectName}";

            items.Add(new CompletionItem(
                displayText: displayText,
                source: this,
                icon: new ImageElement(CompletionIcons.ForObjectType(type).ToImageId()),
                filters: filters,
                suffix: typeLabel,
                // The schema is already typed and stays put, so only the object name is inserted. A table-valued
                // function takes its arguments next, so only tables and views get an alias.
                insertText: SqlIdentifierQuoting.QuoteObjectIfNeeded(obj.ObjectName) + (type is "U" or "V" ? AliasSuffix(obj.ObjectName, aliasTaken) : string.Empty),
                sortText: displayText,
                filterText: $"{obj.SchemaName}.{obj.ObjectName} {obj.ObjectName}",
                attributeIcons: ImmutableArray<ImageElement>.Empty));
        }
    }

    /// <summary>
    /// Appends one item per local table defined in the current window (#temp, ##global, @tableVar).
    /// These sort ahead of everything else (a leading space sortText) since the user just declared
    /// them and is most likely to want them.
    /// </summary>
    private void AppendLocalTableItems(List<CompletionItem> items, IReadOnlyList<LocalTableScanner.LocalTable> localTables, ISet<string> aliasTaken = null)
    {
        if (localTables == null || localTables.Count == 0)
            return;

        var icon = new ImageElement(CompletionIcons.Table.ToImageId());
        foreach (var lt in localTables)
        {
            string kind = lt.IsTableVariable ? Loc.Instance["L_Table_variable_23f78454"]
                        : lt.IsGlobal ? Loc.Instance["L_Global_temp_table_88ef3f6e"]
                        : Loc.Instance["L_Local_temp_table_3def4d89"];
            string suffix = lt.Columns.Count > 0 ? Loc.Instance.Format("L_0_1_cols_da561bd7", kind, lt.Columns.Count) : kind;

            items.Add(new CompletionItem(
                displayText: lt.Name,
                source: this,
                icon: icon,
                filters: TableFilter,
                suffix: suffix,
                insertText: SqlIdentifierQuoting.QuoteObjectIfNeeded(lt.Name) + AliasSuffix(lt.Name, aliasTaken),
                sortText: $" 0_{lt.Name}",   // leading space sorts ahead of all alnum sortTexts
                filterText: SqlIdentifierQuoting.QuoteObjectIfNeeded(lt.Name) == lt.Name
                    ? lt.Name
                    : $"{lt.Name} {SqlIdentifierQuoting.QuoteObjectIfNeeded(lt.Name)}",
                attributeIcons: ImmutableArray<ImageElement>.Empty));
        }
    }

    /// <summary>
    /// Appends one item per database on the server. Picking one inserts the database name;
    /// the user then types '.' to drill into its schemas (three-part naming). Databases sort
    /// after tables/views (they share the bare FROM list).
    /// </summary>
    private void AppendDatabaseItems(List<CompletionItem> items, string connectionString, string currentDb)
    {
        if (string.IsNullOrEmpty(connectionString))
            return;

        var names = GetDatabaseNames(connectionString);
        if (names == null || names.Count == 0)
            return;

        var icon = new ImageElement(CompletionIcons.Database.ToImageId());
        foreach (var name in names)
        {
            string insertText = SqlIdentifierQuoting.QuoteIfNeeded(name);
            string suffix = string.Equals(name, currentDb, StringComparison.OrdinalIgnoreCase)
                ? Loc.Instance["L_Database_current_be9e1971"]
                : Loc.Instance["L_Database_61074f1c"];

            items.Add(new CompletionItem(
                displayText: name,
                source: this,
                icon: icon,
                filters: DatabaseFilter,
                suffix: suffix,
                insertText: insertText,
                sortText: $"~db_{name}",   // '~' sorts databases after the schema-qualified objects
                filterText: name,
                attributeIcons: ImmutableArray<ImageElement>.Empty));
        }
    }

    /// <summary>
    /// Appends one item per schema in the given database. Picking one inserts the schema name;
    /// the user types '.' to reach its tables. Loads the database in the background if needed, and
    /// reads the schema list directly for this keystroke when the load has not finished.
    /// </summary>
    private void AppendSchemaItems(
        List<CompletionItem> items, ISchemaCache cache, string connectionString, string connKey, string database)
    {
        var schemas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!EnsureDatabaseLoaded(cache, connectionString, connKey, database))
        {
            // Same trade as AppendObjectItems: the load was started but cannot finish inside this keystroke,
            // so "OtherDb." is answered by a direct read of the schema list. A read that fails adds nothing —
            // exactly what a failed cache load did before — and the two system schemas below still appear.
            var direct = CrossDatabaseLookup.GetSchemas(connectionString, database);
            if (direct != null)
                foreach (var schema in direct)
                    schemas.Add(schema);
        }
        else
        {
            var objects = cache.GetObjects(connKey, database);
            if (objects != null)
                foreach (var obj in objects)
                    if (!string.IsNullOrEmpty(obj.SchemaName))
                        schemas.Add(obj.SchemaName);
        }

        // sys and INFORMATION_SCHEMA exist in every database but own no cached object, so they would
        // never appear from the loop above — and "MyDb." offering every schema except the two the
        // user is most likely to want next reads as them not existing.
        foreach (var systemSchema in SystemCatalogCache.SystemSchemas)
            schemas.Add(systemSchema);

        var icon = new ImageElement(CompletionIcons.Schema.ToImageId());
        foreach (var schema in schemas)
        {
            string insertText = SqlIdentifierQuoting.QuoteIfNeeded(schema);
            items.Add(new CompletionItem(
                displayText: schema,
                source: this,
                icon: icon,
                filters: SchemaFilter,
                suffix: Loc.Instance.Format("L_Schema_0_97be3af0", database),
                insertText: insertText,
                // dbo leads the list: it is the default schema and what an unqualified name resolves to, so a
                // three-part name is nearly always about it. Alphabetically it falls in the middle of the list,
                // behind every "app" and "archive" schema the user has to scroll past.
                sortText: string.Equals(schema, "dbo", StringComparison.OrdinalIgnoreCase) ? $"~schema_0_{schema}" : $"~schema_1_{schema}",
                filterText: schema,
                attributeIcons: ImmutableArray<ImageElement>.Empty));
        }
    }

    /// <summary>
    /// Ensures the given database's schema is cached. Returns true if it is ready; otherwise
    /// kicks off a background load (when not already loading) and returns false, and the caller
    /// either adds nothing (the load's result appears on a later keystroke) or answers this one
    /// from a direct read through <see cref="CrossDatabaseLookup"/>.
    /// </summary>
    private static bool EnsureDatabaseLoaded(ISchemaCache cache, string connectionString, string connKey, string database)
    {
        var state = cache.GetState(connKey, database);
        if (state == CacheState.Ready || state == CacheState.Stale)
            return true;
        if (state == CacheState.NotLoaded)
            _ = cache.LoadDatabaseAsync(connectionString, database);
        return false;
    }

    /// <summary>Case-insensitive check that <paramref name="name"/> is a database on the server.</summary>
    private static bool IsKnownDatabase(string connectionString, string name)
    {
        if (string.IsNullOrEmpty(connectionString) || string.IsNullOrEmpty(name))
            return false;
        var names = GetDatabaseNames(connectionString);
        return names != null && names.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
    }

    // --- Database completion (USE …) ---

    /// <summary>
    /// Cached database lists per connection key, with a short TTL. The set of
    /// databases on a server changes rarely; refetching on every keystroke would
    /// stall IntelliSense.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime FetchedAt, List<string> Names)>
        _databaseListCache = new();

    private static readonly TimeSpan DatabaseListTtl = TimeSpan.FromSeconds(60);

    private CompletionContext BuildDatabaseCompletion(string connectionString)
    {
        var names = GetDatabaseNames(connectionString);
        if (names == null || names.Count == 0)
            return CompletionContext.Empty;

        var icon = new ImageElement(CompletionIcons.Database.ToImageId());
        var items = new List<CompletionItem>(names.Count);

        foreach (var name in names)
        {
            // Always insert the database name bracketed so it survives reserved words
            // and names containing spaces or hyphens (e.g. "USE [My DB]").
            string insertText = $"[{name}]";

            items.Add(new CompletionItem(
                displayText: name,
                source: this,
                icon: icon,
                filters: EmptyFilters,
                suffix: Loc.Instance["L_Database_61074f1c"],
                insertText: insertText,
                sortText: name,
                filterText: name,
                attributeIcons: ImmutableArray<ImageElement>.Empty));
        }

        return new CompletionContext(items.ToImmutableArray());
    }

    private static List<string> GetDatabaseNames(string connectionString)
    {
        string key = SchemaCache.Instance.GetConnectionKey(connectionString);

        if (_databaseListCache.TryGetValue(key, out var entry) &&
            DateTime.UtcNow - entry.FetchedAt < DatabaseListTtl)
        {
            return entry.Names;
        }

        var names = new List<string>();
        try
        {
            var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString)
            {
                InitialCatalog = "master",
                ConnectTimeout = 5
            };
            // Through the factory, not "new SqlConnection": an Entra sign-in arrives as a credential-free string and
            // only the factory attaches the token, so a direct new here fails to log in on Azure — and this list is
            // what decides whether "OtherDb." is offered at all.
            using var conn = SqlConnectionFactory.Create(builder.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT name FROM sys.databases
                                WHERE state_desc = 'ONLINE'
                                  AND HAS_DBACCESS(name) = 1
                                ORDER BY name";
            cmd.CommandTimeout = 5;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                names.Add(reader.GetString(0));
        }
        catch (Exception ex)
        {
            // Reaching master is its own connect and its own permission, separate from every other read the
            // extension makes - on Azure SQL Database a contained user cannot get there at all. The fallback
            // means completion still offers something, which is exactly why the failure has to be recorded.
            Diagnostics.SQLExtendedLog.Warning("Completion", Loc.Instance.Format("L_Could_not_list_databases_on_0_connecting_t_2107de2b", key), ex);

            // Fall back to whatever the schema cache already knows.
            var cached = SchemaCache.Instance.GetDatabases(key);
            if (cached != null)
                foreach (var d in cached)
                    names.Add(d.Name);
        }

        _databaseListCache[key] = (DateTime.UtcNow, names);
        return names;
    }

    // --- Collation completion (COLLATE …) ---

    /// <summary>
    /// Server collation list per connection key. The set of collations a server supports is
    /// fixed for its version, so it's fetched once and kept for the session (~5,500 rows).
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, List<(string Name, string Description)>>
        _collationListCache = new();

    /// <summary>Default collation per "connKey|database", with a short TTL (it can be ALTERed, rarely).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime FetchedAt, string Name)>
        _defaultCollationCache = new();

    private static readonly TimeSpan DefaultCollationTtl = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Builds the COLLATE argument list: the current database's default collation first (so it's
    /// the preselected suggestion), then the DATABASE_DEFAULT keyword, then every collation the
    /// server supports in alphabetical order.
    /// </summary>
    private CompletionContext BuildCollationCompletion(string connectionString, string currentDb)
    {
        var collations = GetCollations(connectionString);
        if (collations == null || collations.Count == 0)
            return CompletionContext.Empty;

        string defaultCollation = GetDefaultCollation(connectionString, currentDb);

        var icon = new ImageElement(CompletionIcons.Collation.ToImageId());
        var items = new List<CompletionItem>(collations.Count + 2);

        // Database default first — a leading-space sortText sorts (and thus soft-selects) it
        // ahead of everything else when nothing has been typed yet.
        if (!string.IsNullOrEmpty(defaultCollation))
        {
            string desc = collations.FirstOrDefault(c => string.Equals(c.Name, defaultCollation, StringComparison.OrdinalIgnoreCase)).Description;
            items.Add(new CompletionItem(
                displayText: defaultCollation,
                source: this,
                icon: icon,
                filters: KeywordFilter,
                suffix: string.IsNullOrEmpty(desc) ? Loc.Instance["L_Database_default_375ecf7d"] : Loc.Instance.Format("L_Database_default_0_c203da98", desc),
                insertText: defaultCollation,
                sortText: " 0_default",
                filterText: defaultCollation,
                attributeIcons: ImmutableArray<ImageElement>.Empty));
        }

        // DATABASE_DEFAULT keyword — collate to whatever the current database uses (tempdb-safe).
        string dbDefaultKw = CaseKeyword("DATABASE_DEFAULT");
        items.Add(new CompletionItem(
            displayText: dbDefaultKw,
            source: this,
            icon: icon,
            filters: KeywordFilter,
            suffix: Loc.Instance["L_Use_the_collation_of_the_current_database_721c5645"],
            insertText: dbDefaultKw,
            sortText: " 1_database_default",
            filterText: "DATABASE_DEFAULT",
            attributeIcons: ImmutableArray<ImageElement>.Empty));

        foreach (var (name, description) in collations)
        {
            if (string.Equals(name, defaultCollation, StringComparison.OrdinalIgnoreCase))
                continue; // already listed at the top

            items.Add(new CompletionItem(
                displayText: name,
                source: this,
                icon: icon,
                filters: KeywordFilter,
                suffix: description ?? Loc.Instance["L_Collation_71fdd764"],
                insertText: name,
                sortText: name,
                filterText: name,
                attributeIcons: ImmutableArray<ImageElement>.Empty));
        }

        return new CompletionContext(items.ToImmutableArray());
    }

    private static List<(string Name, string Description)> GetCollations(string connectionString)
    {
        string key = SchemaCache.Instance.GetConnectionKey(connectionString);
        if (_collationListCache.TryGetValue(key, out var cached))
            return cached;

        var collations = new List<(string, string)>();
        try
        {
            var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString) { ConnectTimeout = 5 };
            // The factory attaches the Entra token; a direct new SqlConnection has no credentials for one.
            using var conn = SqlConnectionFactory.Create(builder.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name, description FROM sys.fn_helpcollations() ORDER BY name";
            cmd.CommandTimeout = 10;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                collations.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
        }
        catch
        {
            return null; // don't cache a failed fetch — retry on the next trigger
        }

        _collationListCache[key] = collations;
        return collations;
    }

    private static string GetDefaultCollation(string connectionString, string database)
    {
        if (string.IsNullOrEmpty(database))
            return null;

        string key = SchemaCache.Instance.GetConnectionKey(connectionString) + "|" + database;
        if (_defaultCollationCache.TryGetValue(key, out var entry) &&
            DateTime.UtcNow - entry.FetchedAt < DefaultCollationTtl)
        {
            return entry.Name;
        }

        string name = null;
        try
        {
            var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString) { ConnectTimeout = 5 };
            // Same reason as the other two: an Entra sign-in is credential-free on the connection string.
            using var conn = SqlConnectionFactory.Create(builder.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT CONVERT(sysname, DATABASEPROPERTYEX(@db, 'Collation'))";
            cmd.Parameters.AddWithValue("@db", database);
            cmd.CommandTimeout = 5;
            name = cmd.ExecuteScalar() as string;
        }
        catch
        {
            return null; // don't cache a failed fetch
        }

        _defaultCollationCache[key] = (DateTime.UtcNow, name);
        return name;
    }

    // --- Stored procedure completion (Phase 4 logic) ---

    private CompletionContext BuildProcedureCompletion(
        ISchemaCache cache, string connectionString, string connKey, string currentDb, SnapshotPoint triggerLocation)
    {
        // Check for schema prefix (e.g., "dbo.")
        int pos = triggerLocation.Position;
        int lookBack = Math.Min(pos, 500);
        string textBefore = triggerLocation.Snapshot.GetText(pos - lookBack, lookBack);
        string schemaPrefix = SqlCompletionContext.GetSchemaPrefix(textBefore);

        // "EXEC LinkedSrv.db.dbo.usp" — the server, then its databases. Procedures on a linked server are never
        // listed (LinkedServerCache has no way to read them), so the list stops there.
        var items = new List<CompletionItem>();
        var parts = SqlCompletionContext.GetQualifierParts(textBefore);
        if (parts.Count == 0)
            AppendLinkedServerItems(items, connectionString, connKey);
        else if (parts.Count == 1)
            AppendLinkedDatabaseItems(items, connectionString, connKey, parts[0]);

        var objects = cache.GetObjects(connKey, currentDb);
        if (objects == null || objects.Count == 0)
            return items.Count > 0 ? new CompletionContext(items.ToImmutableArray()) : CompletionContext.Empty;

        foreach (var obj in objects)
        {
            string type = obj.ObjectType?.Trim();
            if (type != "P" && !(type == "SN" && SynonymMayTarget(obj, "P")))
                continue;

            if (schemaPrefix != null &&
                !string.Equals(obj.SchemaName, schemaPrefix, StringComparison.OrdinalIgnoreCase))
                continue;

            string insertText = schemaPrefix != null
                ? SqlIdentifierQuoting.QuoteObjectIfNeeded(obj.ObjectName)
                : $"{SqlIdentifierQuoting.QuoteIfNeeded(obj.SchemaName)}.{SqlIdentifierQuoting.QuoteObjectIfNeeded(obj.ObjectName)}";

            string displayText = $"{obj.SchemaName}.{obj.ObjectName}";

            // Build parameter summary for suffix
            var parameters = cache.GetParameters(connKey, currentDb, obj.SchemaName, obj.ObjectName);
            string suffix = BuildParameterSummary(parameters);
            if (type == "SN")
                suffix = string.IsNullOrEmpty(suffix) ? SynonymSuffix(obj) : $"{SynonymSuffix(obj)} \u00B7 {suffix}";

            var icon = new ImageElement((type == "SN" ? CompletionIcons.Synonym : CompletionIcons.StoredProcedure).ToImageId());

            var item = new CompletionItem(
                displayText: displayText,
                source: this,
                icon: icon,
                filters: type == "SN" ? SynonymFilter : ProcFilter,
                suffix: suffix,
                insertText: insertText,
                sortText: displayText,
                filterText: $"{obj.SchemaName}.{obj.ObjectName} {obj.ObjectName}",
                attributeIcons: ImmutableArray<ImageElement>.Empty);

            // When enabled, accepting the item expands to the full "@param = value" call as an
            // interactive tab-stop snippet (see ProcParameterExpansion / the commit manager). Tag it
            // as a snippet so Space never triggers the expansion — only Tab/Enter do.
            if (Settings.SQLExtendedSettings.Current.ExpandProcedureParameters && parameters != null && parameters.Count > 0)
            {
                item.Properties.AddProperty(ProcParameterExpansion.InfoKey,
                    new ProcParameterExpansion.Info(insertText, parameters));
                item.Properties.AddProperty(SqlCompletionCommitManager.IsSnippetKey, true);
            }

            items.Add(item);
        }

        return new CompletionContext(items.ToImmutableArray());
    }

    // --- Function completion (Phase 4 logic) ---

    /// <summary>
    /// Builds completion items for functions in a given schema.
    /// Called when the dot prefix is not found as an alias (likely a schema name).
    /// </summary>
    private CompletionContext BuildFunctionCompletion(
        ISchemaCache cache, string connKey, string currentDb, string schemaPrefix)
    {
        var items = new List<CompletionItem>();

        // "SELECT sys.fn_…" — the system functions and table-valued DMVs, which the schema cache
        // does not hold. Appended before the early return below so this still works in a database
        // whose own object list is empty.
        AppendSystemFunctionItems(items, connKey, schemaPrefix);

        var objects = cache.GetObjects(connKey, currentDb);
        if (objects == null || objects.Count == 0)
            return items.Count > 0 ? new CompletionContext(items.ToImmutableArray()) : CompletionContext.Empty;

        foreach (var obj in objects)
        {
            string type = obj.ObjectType?.Trim();
            // Only a synonym known to point at a function: unresolved ones already sit in the table and EXEC lists,
            // and every "dbo." would otherwise offer them a third time.
            if (type != "FN" && type != "IF" && type != "TF" && !(type == "SN" && obj.BaseObjectType is "FN" or "IF" or "TF"))
                continue;

            if (schemaPrefix != null &&
                !string.Equals(obj.SchemaName, schemaPrefix, StringComparison.OrdinalIgnoreCase))
                continue;

            // Schema is already typed before the dot, so just insert the name
            string insertText = SqlIdentifierQuoting.QuoteObjectIfNeeded(obj.ObjectName);
            string displayText = $"{obj.SchemaName}.{obj.ObjectName}";

            string typeLabel = type switch
            {
                "FN" => Loc.Instance["L_Scalar_Function_93f32643"],
                "IF" => Loc.Instance["L_Inline_Table_Function_6cdaaa21"],
                "TF" => Loc.Instance["L_Table_Function_5c2e259a"],
                "SN" => SynonymSuffix(obj),
                _ => Loc.Instance["L_Type_Function_bde2a69d"]
            };

            var parameters = cache.GetParameters(connKey, currentDb, obj.SchemaName, obj.ObjectName);
            string paramSummary = BuildParameterSummary(parameters);
            string suffix = string.IsNullOrEmpty(paramSummary)
                ? typeLabel
                : $"{typeLabel} \u00B7 {paramSummary}";

            var icon = new ImageElement(CompletionIcons.ForObjectType(type).ToImageId());

            var item = new CompletionItem(
                displayText: displayText,
                source: this,
                icon: icon,
                filters: type == "SN" ? SynonymFilter : FunctionFilter,
                suffix: suffix,
                insertText: insertText,
                sortText: displayText,
                filterText: $"{obj.SchemaName}.{obj.ObjectName} {obj.ObjectName}",
                attributeIcons: ImmutableArray<ImageElement>.Empty);

            items.Add(item);
        }

        return new CompletionContext(items.ToImmutableArray());
    }

    /// <summary>
    /// Builds a short parameter summary like "(3 params)" or "(@CustomerID int, @Name nvarchar)".
    /// </summary>
    private static string BuildParameterSummary(IReadOnlyList<CachedParameter> parameters)
    {
        if (parameters == null || parameters.Count == 0)
            return Loc.Instance["L_no_params_95ad21fd"];

        if (parameters.Count > 3)
            return Loc.Instance.Format("L_0_params_d253fa01", parameters.Count);

        var parts = new List<string>();
        foreach (var p in parameters)
        {
            string name = p.ParameterName;
            string type = p.DataType ?? Loc.Instance["L_unknown_50d8b4a9"];
            parts.Add($"{name} {type}");
        }
        return $"({string.Join(", ", parts)})";
    }

    /// <summary>
    /// Appends the scalar and table-valued functions of <c>sys</c> for the expression position
    /// ("SELECT sys.fn_…", "CROSS APPLY sys.dm_exec_sql_text(…)"). No connection string is taken:
    /// the catalog is either already loaded or the caller gets nothing this pass — every path that
    /// reaches here has already been through <see cref="AppendSystemObjectItems"/>'s warm-up or the
    /// one in the completion entry point.
    /// </summary>
    private void AppendSystemFunctionItems(List<CompletionItem> items, string connKey, string schemaPrefix)
    {
        if (!SystemCatalogCache.IsSystemSchema(schemaPrefix))
            return;

        foreach (var obj in SystemCatalogCache.Instance.GetObjects(connKey))
        {
            string type = obj.ObjectType;
            if (type != "FN" && type != "IF" && type != "TF")
                continue;
            if (!string.Equals(obj.SchemaName, schemaPrefix, StringComparison.OrdinalIgnoreCase))
                continue;

            string typeLabel = type == "FN" ? Loc.Instance["L_System_scalar_function_a6a6b9e8"] : Loc.Instance["L_System_table_valued_function_8b02e421"];
            string displayText = $"{obj.SchemaName}.{obj.ObjectName}";

            items.Add(new CompletionItem(
                displayText: displayText,
                source: this,
                icon: new ImageElement(CompletionIcons.ForObjectType(type).ToImageId()),
                filters: FunctionFilter,
                suffix: typeLabel,
                insertText: SqlIdentifierQuoting.QuoteObjectIfNeeded(obj.ObjectName),
                sortText: displayText,
                filterText: $"{obj.SchemaName}.{obj.ObjectName} {obj.ObjectName}",
                attributeIcons: ImmutableArray<ImageElement>.Empty));
        }
    }

    // --- Column completion after dot (alias. or table.) ---

    private CompletionContext BuildColumnCompletionForDot(
        ISchemaCache cache, string connectionString, string connKey, string currentDb, SqlContextAnalyzer.AnalysisResult analysis,
        IReadOnlyList<LocalTableScanner.LocalTable> localTables)
    {
        // A local temp table / table variable referenced directly by name ("#tmp.").
        if (LocalTableScanner.IsLocalName(analysis.DotPrefix))
        {
            var localCols = TryGetLocalColumns(localTables, analysis.DotPrefix);
            if (localCols != null)
                return BuildColumnItemsFrom(localCols);
        }

        // Resolve the dot prefix to a table
        var tables = AliasResolver.Resolve(analysis.StatementText);
        var tableRef = AliasResolver.FindByIdentifier(tables, analysis.DotPrefix);

        if (tableRef != null)
        {
            var columns = GetColumnsForReference(cache, connectionString, connKey, currentDb, tableRef, localTables);
            return BuildColumnItemsFrom(columns);
        }

        // Prefix is not an alias — it might be a schema name.
        // Show functions from that schema (e.g., "SELECT dbo.fn_GetName")
        return BuildFunctionCompletion(cache, connKey, currentDb, analysis.DotPrefix);
    }

    // --- Column completion in context (SELECT, WHERE, etc.) ---

    private CompletionContext BuildColumnCompletionForContext(
        ISchemaCache cache, string connectionString, string connKey, string currentDb, SqlContextAnalyzer.AnalysisResult analysis,
        IReadOnlyList<LocalTableScanner.LocalTable> localTables)
    {
        // Get all tables referenced in the current statement
        var tables = AliasResolver.Resolve(analysis.StatementText);
        if (tables.Count == 0)
            return CompletionContext.Empty;

        var items = new List<CompletionItem>();
        AppendAliasItems(items, analysis, tables);
        AppendColumnItems(items, cache, connectionString, connKey, currentDb, tables, localTables);
        return new CompletionContext(items.ToImmutableArray());
    }

    /// <summary>
    /// Appends one completion item per alias declared on a table reference of the current statement, so that
    /// what is typed after <c>ON</c>, <c>WHERE</c>, <c>SELECT</c> or a comparison can be the alias itself
    /// ("PIM") rather than only its qualified columns ("PIM.Id"). Offered only where an alias is a valid thing
    /// to type (<see cref="AliasCompletion.IsAliasPosition"/>) and only for aliases in scope, and marked with
    /// <see cref="AliasCompletion.IsAliasKey"/> so the item manager ranks it in <see cref="CompletionRanking.AliasScore"/>.
    /// </summary>
    private void AppendAliasItems(List<CompletionItem> items, SqlContextAnalyzer.AnalysisResult analysis, IReadOnlyList<AliasResolver.TableReference> tables)
    {
        foreach (var tableRef in AliasCompletion.InScope(analysis, tables))
        {
            string alias = tableRef.Alias;
            string quoted = SqlIdentifierQuoting.QuoteIfNeeded(alias);
            string table = string.IsNullOrEmpty(tableRef.Schema) ? tableRef.Table : $"{tableRef.Schema}.{tableRef.Table}";

            var item = new CompletionItem(
                displayText: alias,
                source: this,
                icon: new ImageElement(CompletionIcons.Alias.ToImageId()),
                filters: AliasFilter,
                suffix: table,
                insertText: quoted,
                sortText: alias,
                filterText: quoted == alias ? alias : $"{alias} {quoted}",
                attributeIcons: ImmutableArray<ImageElement>.Empty);

            item.Properties.AddProperty(AliasCompletion.IsAliasKey, true);
            items.Add(item);
        }
    }

    /// <summary>
    /// Appends one completion item per column across all the given tables. When more than
    /// one table is in scope the columns are prefixed with the alias/table reference so the
    /// produced text is unambiguous (e.g. "o.CustomerID").
    /// </summary>
    private void AppendColumnItems(
        List<CompletionItem> items, ISchemaCache cache, string connectionString, string connKey, string currentDb,
        IReadOnlyList<AliasResolver.TableReference> tables,
        IReadOnlyList<LocalTableScanner.LocalTable> localTables)
    {
        bool multipleTables = tables.Count > 1;

        foreach (var tableRef in tables)
        {
            // An aliased table prefixes its columns even when it is alone, so "FROM dbo.Company c WHERE " offers c.ACTIVE.
            string prefix = multipleTables || (_sessionSettings.AutoAliasTables && !string.IsNullOrEmpty(tableRef.Alias)) ? tableRef.ReferenceName : null;

            // The prefix is the alias when the statement declared one, otherwise the table's own name — and a table
            // called [Order] or [Ongoing Qty] reaches here as bare text, so "Order.Id" was inserted without the
            // brackets that make it parse. QuoteObjectIfNeeded leaves @table and #temp prefixes alone.
            if (prefix != null) prefix = SqlIdentifierQuoting.QuoteObjectIfNeeded(prefix);

            var columns = GetColumnsForReference(cache, connectionString, connKey, currentDb, tableRef, localTables);
            foreach (var (col, isPk, isFk) in columns)
            {
                string quoted = SqlIdentifierQuoting.QuoteIfNeeded(col.ColumnName);
                string insertText = prefix != null ? $"{prefix}.{quoted}" : quoted;
                string displayText = prefix != null ? $"{prefix}.{col.ColumnName}" : col.ColumnName;
                string suffix = BuildColumnSuffix(col, isPk, isFk, _sessionSettings.ShowColumnTypeInfo);

                var icon = new ImageElement(
                    CompletionIcons.ForColumn(isPk, isFk, col.IsIdentity, col.IsComputed).ToImageId());

                var item = new CompletionItem(
                    displayText: displayText,
                    source: this,
                    icon: icon,
                    filters: ColumnFilter,
                    suffix: suffix,
                    insertText: insertText,
                    sortText: prefix != null ? $"{prefix}.{col.Ordinal:D4}" : $"{col.Ordinal:D4}",
                    // The quoted form is in the filter text too, so a user who starts with "[" — which is
                    // how you reach a column with a space in its name — still matches the item.
                    filterText: quoted == col.ColumnName ? $"{col.ColumnName} {displayText}" : $"{col.ColumnName} {displayText} {quoted}",
                    attributeIcons: ImmutableArray<ImageElement>.Empty);

                items.Add(item);
            }
        }
    }

    // --- JOIN <table> completion: whole join clauses from foreign keys ---

    /// <summary>
    /// Appends a whole join clause - table, alias and ON predicate together - for every foreign key between
    /// a table already in scope and one of its neighbours, in both directions. "FROM dbo.[Order] o JOIN "
    /// offers "dbo.Customer c ON c.Id = o.CustomerId" (a key on Order) alongside
    /// "dbo.OrderItem oi ON oi.OrderId = o.Id" (a key on OrderItem pointing back at it).
    ///
    /// <para>These are added <i>before</i> the plain table list rather than instead of it: a join to a table
    /// with no declared relationship is perfectly ordinary, and a list that silently omitted every unrelated
    /// table would be worse than no suggestions at all.</para>
    /// </summary>
    private void AppendJoinClauseItems(
        List<CompletionItem> items, ISchemaCache cache, string connKey, string currentDb,
        SqlContextAnalyzer.AnalysisResult analysis)
    {
        var tables = AliasResolver.Resolve(analysis.StatementText);
        if (tables.Count == 0)
            return;

        var relations = new List<JoinClauseBuilder.Relation>();
        foreach (var t in tables)
        {
            if (string.IsNullOrEmpty(t.Table))
                continue;

            string db = t.Database ?? currentDb;
            string schema = ResolveTableSchema(cache, connKey, db, t.Schema, t.Table);

            foreach (var fk in cache.GetForeignKeys(connKey, db, schema, t.Table))
                relations.Add(new JoinClauseBuilder.Relation { ScopeTable = t, Fk = fk, Direction = JoinClauseBuilder.FkDirection.FromScope });

            foreach (var fk in cache.GetReferencingForeignKeys(connKey, db, schema, t.Table))
                relations.Add(new JoinClauseBuilder.Relation { ScopeTable = t, Fk = fk, Direction = JoinClauseBuilder.FkDirection.ToScope });
        }

        if (relations.Count == 0)
            return;

        // Schema-qualified to match the plain table items, which qualify at this position for the same
        // reason: the completion is committed into a query that may not be running under that schema.
        var suggestions = JoinClauseBuilder.Build(relations, tables, qualifyWithSchema: true,
            uppercaseAliases: Settings.SQLExtendedSettings.Current.UppercaseTableAliases);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int order = 0;

        foreach (var s in suggestions.OrderBy(x => x.Table, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Predicate, StringComparer.OrdinalIgnoreCase))
        {
            if (!seen.Add(s.InsertText))
                continue;

            var icon = new ImageElement(CompletionIcons.ForeignKey.ToImageId());
            items.Add(new CompletionItem(
                displayText: s.InsertText,
                source: this,
                icon: icon,
                filters: JoinFilter,
                // The key's name is what tells two suggestions to the same table apart - BillToAddressId
                // and ShipToAddressId both read as "dbo.Address a ON ..." until the suffix names the key.
                suffix: string.IsNullOrEmpty(s.ForeignKeyName) ? Loc.Instance["L_Join_e0d73143"] : s.ForeignKeyName,
                insertText: s.InsertText,
                sortText: $"!0_{order++:D3}",   // '!' sorts ahead of the alnum table sortTexts
                // Filterable by the table name on its own, so typing "Cust" after JOIN narrows to the join
                // clause and the plain "dbo.Customer" item together rather than dropping the clause.
                filterText: $"{s.Schema}.{s.Table} {s.Table}",
                attributeIcons: ImmutableArray<ImageElement>.Empty));
        }
    }

    // --- JOIN ... ON condition completion (foreign-key-aware) ---

    private static readonly ImmutableArray<CompletionFilter> JoinFilter =
        ImmutableArray.Create(new CompletionFilter(Loc.Instance["L_Joins_36cb6826"], "J", new ImageElement(CompletionIcons.ForeignKey.ToImageId())));

    /// <summary>
    /// Builds completion for a JOIN's ON clause. Foreign-key relationships between the
    /// just-joined table and the other tables already in scope are offered first as
    /// complete predicates (e.g. "o.CustomerID = c.CustomerID"), followed by the plain
    /// column list so the user can still author the condition by hand.
    /// </summary>
    private CompletionContext BuildJoinConditionCompletion(
        ISchemaCache cache, string connectionString, string connKey, string currentDb, SqlContextAnalyzer.AnalysisResult analysis,
        IReadOnlyList<LocalTableScanner.LocalTable> localTables)
    {
        var tables = AliasResolver.Resolve(analysis.StatementText);
        if (tables.Count == 0)
            return CompletionContext.Empty;

        // Identify the just-joined (right) table; fall back to the last one parsed.
        var rightTable = AliasResolver.FindByIdentifier(tables, analysis.JoinedTableReference)
                         ?? tables[tables.Count - 1];

        var items = new List<CompletionItem>();
        AppendAliasItems(items, analysis, tables);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int order = 0;

        foreach (var leftTable in tables)
        {
            if (ReferenceEquals(leftTable, rightTable))
                continue;

            foreach (var predicate in BuildForeignKeyPredicates(cache, connKey, currentDb, rightTable, leftTable))
            {
                if (!seen.Add(predicate))
                    continue;

                var icon = new ImageElement(CompletionIcons.ForeignKey.ToImageId());
                items.Add(new CompletionItem(
                    displayText: predicate,
                    source: this,
                    icon: icon,
                    filters: JoinFilter,
                    suffix: Loc.Instance["L_Foreign_key_ec49828d"],
                    insertText: predicate,
                    sortText: $"!0_{order++:D3}",   // '!' sorts ahead of the alnum column sortTexts
                    filterText: predicate,
                    attributeIcons: ImmutableArray<ImageElement>.Empty));
            }
        }

        // Always also offer plain columns so the user can build the condition manually.
        AppendColumnItems(items, cache, connectionString, connKey, currentDb, tables, localTables);

        return items.Count > 0
            ? new CompletionContext(items.ToImmutableArray())
            : CompletionContext.Empty;
    }

    /// <summary>
    /// Produces join predicates from the foreign keys declared between two tables, in both
    /// directions. Each predicate pairs the FK columns with the referenced columns, joined
    /// by AND for composite keys, e.g. "o.CustomerID = c.CustomerID".
    /// </summary>
    private static IEnumerable<string> BuildForeignKeyPredicates(
        ISchemaCache cache, string connKey, string currentDb,
        AliasResolver.TableReference right, AliasResolver.TableReference left)
    {
        var results = new List<string>();
        string rightDb = right.Database ?? currentDb;
        string leftDb = left.Database ?? currentDb;

        // FKs declared on the right table that reference the left table. Both schemas are resolved, not assumed to be
        // dbo: a table in another schema has its keys stored there, and assuming dbo silently produced no predicate.
        foreach (var fk in cache.GetForeignKeys(connKey, rightDb, ResolveTableSchema(cache, connKey, rightDb, right.Schema, right.Table), right.Table))
        {
            if (ReferencesTable(fk, left))
                results.Add(FormatPredicate(right.ReferenceName, fk.Columns, left.ReferenceName, fk.ReferencedColumns));
        }

        // FKs declared on the left table that reference the right table.
        foreach (var fk in cache.GetForeignKeys(connKey, leftDb, ResolveTableSchema(cache, connKey, leftDb, left.Schema, left.Table), left.Table))
        {
            if (ReferencesTable(fk, right))
                results.Add(FormatPredicate(left.ReferenceName, fk.Columns, right.ReferenceName, fk.ReferencedColumns));
        }

        return results;
    }

    private static bool ReferencesTable(CachedForeignKey fk, AliasResolver.TableReference table)
    {
        if (!string.Equals(fk.ReferencedTable, table.Table, StringComparison.OrdinalIgnoreCase))
            return false;

        // Only enforce schema equality when both sides specify one (the parsed reference
        // often omits it, in which case the table-name match is sufficient).
        if (!string.IsNullOrEmpty(table.Schema) && !string.IsNullOrEmpty(fk.ReferencedSchema))
            return string.Equals(fk.ReferencedSchema, table.Schema, StringComparison.OrdinalIgnoreCase);

        return true;
    }

    /// <summary>
    /// Formats a join predicate from comma-separated column lists, pairing them positionally
    /// and combining composite keys with AND.
    /// </summary>
    private static string FormatPredicate(string leftRef, string leftCols, string rightRef, string rightCols)
    {
        var lc = (leftCols ?? string.Empty).Split(',');
        var rc = (rightCols ?? string.Empty).Split(',');
        int n = Math.Min(lc.Length, rc.Length);

        var parts = new List<string>(n);
        // The two sides are table references (an alias or the table's own name), so they need the same quoting the
        // columns get: a table called [Order] pairs as "[Order].Id = o.OrderId", not "Order.Id = …", which no longer parses.
        string left = SqlIdentifierQuoting.QuoteObjectIfNeeded(leftRef);
        string right = SqlIdentifierQuoting.QuoteObjectIfNeeded(rightRef);
        for (int i = 0; i < n; i++)
            parts.Add($"{left}.{SqlIdentifierQuoting.QuoteIfNeeded(lc[i].Trim())} = {right}.{SqlIdentifierQuoting.QuoteIfNeeded(rc[i].Trim())}");

        return string.Join(" AND ", parts);
    }

    // --- INSERT all-columns template ---

    /// <summary>
    /// Builds two completion items offering an "all columns" INSERT template
    /// when the cursor sits after "INSERT INTO [schema.]table ". Identity and
    /// computed columns are skipped. The default style (from FormatterOptions)
    /// is preselected; the other is offered as an alternative.
    /// </summary>
    private CompletionContext BuildInsertTemplateCompletion(
        ISchemaCache cache, string connectionString, string connKey, string currentDb, SqlContextAnalyzer.AnalysisResult analysis)
    {
        string table = analysis.TargetTable;
        if (string.IsNullOrEmpty(table))
            return CompletionContext.Empty;

        string database = analysis.TargetDatabase ?? currentDb;
        if (connectionString != null)
            EnsureDatabaseLoaded(cache, connectionString, connKey, database);

        string schema = ResolveTableSchema(cache, connKey, database, analysis.TargetSchema, table);

        var columns = cache.GetColumns(connKey, database, schema, table);
        if (columns == null || columns.Count == 0)
            return CompletionContext.Empty;

        // Filter out identity, computed and rowversion columns — they cannot be inserted into: all three fail the
        // whole statement, and the UPDATE template already skipped rowversion for the same reason.
        var insertable = columns.Where(c => !c.IsIdentity && !c.IsComputed && !UpdateTemplateBuilder.IsRowVersion(c.DataType)).ToList();
        if (insertable.Count == 0)
            return CompletionContext.Empty;

        FormatterOptions opts;
        try { opts = FormatterOptions.Load(); }
        catch { opts = new FormatterOptions(); }

        bool selectIsDefault = opts.InsertTemplateDefaultStyle == InsertTemplateStyleOption.SelectAssign;

        string valuesBody = BuildInsertTemplateBody(insertable, opts, useSelectAssign: false);
        string selectBody = BuildInsertTemplateBody(insertable, opts, useSelectAssign: true);

        // Lower sortText wins; default style sorts first.
        var valuesItem = MakeItem(
            display: Loc.Instance["L_all_columns_VALUES_c1406c5e"],
            suffix: Loc.Instance.Format("L_INSERT_template_for_0_1_2_columns_1d421bdb", schema, table, insertable.Count),
            body: valuesBody,
            sortText: selectIsDefault ? "~1_insert_values" : "~0_insert_values",
            filterText: Loc.Instance["L_all_columns_insert_template_values_8586f965"]);

        var selectItem = MakeItem(
            display: Loc.Instance["L_all_columns_SELECT_col_val_76e36cb7"],
            suffix: Loc.Instance.Format("L_INSERT_SELECT_template_for_0_1_2_columns_19fd9ef3", schema, table, insertable.Count),
            body: selectBody,
            sortText: selectIsDefault ? "~0_insert_select" : "~1_insert_select",
            filterText: Loc.Instance["L_all_columns_insert_template_select_assign_c076cc6f"]);

        return new CompletionContext(ImmutableArray.Create(valuesItem, selectItem));
    }

    /// <summary>
    /// Builds the "(all columns) SET col = val" item after "UPDATE [schema.]table ": every assignable column outside
    /// the primary key set to a placeholder, and a WHERE on the key (see <see cref="UpdateTemplateBuilder"/>).
    /// </summary>
    private CompletionContext BuildUpdateTemplateCompletion(
        ISchemaCache cache, string connectionString, string connKey, string currentDb, SqlContextAnalyzer.AnalysisResult analysis)
    {
        string table = analysis.TargetTable;
        if (string.IsNullOrEmpty(table))
            return CompletionContext.Empty;

        string database = analysis.TargetDatabase ?? currentDb;
        if (connectionString != null)
            EnsureDatabaseLoaded(cache, connectionString, connKey, database);

        string schema = ResolveTableSchema(cache, connKey, database, analysis.TargetSchema, table);

        var columns = cache.GetColumns(connKey, database, schema, table);
        if (columns == null || columns.Count == 0)
            return CompletionContext.Empty;

        var keyColumns = cache.GetIndexes(connKey, database, schema, table)?.FirstOrDefault(ix => ix.IsPrimaryKey)?.KeyColumnNames().ToList();

        FormatterOptions opts;
        try { opts = FormatterOptions.Load(); }
        catch { opts = new FormatterOptions(); }

        string indent = opts.IndentStyle == IndentStyleOption.Tabs ? "\t" : new string(' ', Math.Max(1, opts.IndentSize));
        string body = UpdateTemplateBuilder.Build(columns, keyColumns, DefaultValueFor, indent,
            opts.CommaPosition == CommaPositionOption.LeadingComma, opts.KeywordCase);
        if (body == null)
            return CompletionContext.Empty;

        int setCount = columns.Count(c => UpdateTemplateBuilder.IsSettable(c)
            && !(keyColumns?.Contains(c.ColumnName, StringComparer.OrdinalIgnoreCase) ?? false));
        string where = keyColumns is { Count: > 0 } ? Loc.Instance["L_WHERE_on_the_primary_key_c9a4f4f4"] : Loc.Instance["L_no_primary_key_WHERE_1_0_48736f39"];

        // The filter text leaves out "set", so typing SET by hand narrows this away instead of committing the template.
        return new CompletionContext(ImmutableArray.Create(MakeItem(
            display: Loc.Instance["L_all_columns_SET_col_val_0bd030d3"],
            suffix: Loc.Instance.Format("L_UPDATE_template_for_0_1_2_columns_3_c46527a1", schema, table, setCount, where),
            body: body,
            sortText: "~0_update_set",
            filterText: Loc.Instance["L_all_columns_update_template_c5e702ff"])));
    }

    /// <summary>The given schema, or - when the reference left it out - the schema the cache finds the table or view in (default dbo).</summary>
    private static string ResolveTableSchema(ISchemaCache cache, string connKey, string database, string schema, string table)
    {
        if (!string.IsNullOrEmpty(schema))
            return schema;

        var objects = cache.GetObjects(connKey, database);
        var match = objects?.FirstOrDefault(o =>
            string.Equals(o.ObjectName, table, StringComparison.OrdinalIgnoreCase) &&
            o.ObjectType?.Trim() is "U" or "V" or "SN");
        return match?.SchemaName ?? "dbo";
    }

    // --- CREATE INDEX column lists ---

    /// <summary>
    /// Builds completion for a column slot in "CREATE INDEX ix ON dbo.Orders (" - the key list, the INCLUDE
    /// list or a filtered index's WHERE - from the columns of the table the index is being created on. Columns
    /// already named in either list are left out: a column cannot be both a key and an included column, nor
    /// appear twice in one list. (The analyzer excludes nothing in a filter, where repeating a column is normal.)
    /// </summary>
    private CompletionContext BuildIndexColumnCompletion(
        ISchemaCache cache, string connectionString, string connKey, string currentDb, SqlContextAnalyzer.AnalysisResult analysis,
        IReadOnlyList<LocalTableScanner.LocalTable> localTables)
    {
        string table = analysis.TargetTable;
        if (string.IsNullOrEmpty(table))
            return CompletionContext.Empty;

        string database = analysis.TargetDatabase ?? currentDb;
        string schema = ResolveTableSchema(cache, connKey, database, analysis.TargetSchema, table);
        var existing = analysis.ExistingColumns ?? Array.Empty<string>();

        var items = new List<CompletionItem>();
        foreach (var (col, isPk, isFk) in GetColumnsWithFlags(cache, connectionString, connKey, database, schema, table, localTables))
        {
            if (existing.Contains(col.ColumnName, StringComparer.OrdinalIgnoreCase))
                continue;

            string quoted = SqlIdentifierQuoting.QuoteIfNeeded(col.ColumnName);
            var icon = new ImageElement(CompletionIcons.ForColumn(isPk, isFk, col.IsIdentity, col.IsComputed).ToImageId());

            items.Add(new CompletionItem(
                displayText: col.ColumnName,
                source: this,
                icon: icon,
                filters: ColumnFilter,
                suffix: BuildColumnSuffix(col, isPk, isFk, _sessionSettings.ShowColumnTypeInfo),
                insertText: quoted,
                sortText: $"{col.Ordinal:D4}",
                // The quoted form is in the filter text too, so starting with "[" still matches the item.
                filterText: quoted == col.ColumnName ? col.ColumnName : $"{col.ColumnName} {quoted}",
                attributeIcons: ImmutableArray<ImageElement>.Empty));
        }

        return items.Count == 0 ? CompletionContext.Empty : new CompletionContext(items.ToImmutableArray());
    }

    // --- WITH (INDEX ( … )) index names ---

    /// <summary>
    /// Builds the index names of the hinted table for "FROM dbo.Orders o WITH (INDEX (" and "WITH (FORCESEEK (".
    /// The reference before WITH is normally the table itself, but "UPDATE o WITH (" names an alias declared in
    /// the FROM clause, so an unqualified name that is an alias in this statement is resolved through it first.
    /// </summary>
    private CompletionContext BuildIndexHintNameCompletion(
        ISchemaCache cache, string connectionString, string connKey, string currentDb, SqlContextAnalyzer.AnalysisResult analysis)
    {
        string table = analysis.TargetTable;
        if (string.IsNullOrEmpty(table))
            return CompletionContext.Empty;

        string database = analysis.TargetDatabase;
        string schema = analysis.TargetSchema;
        if (schema == null)
        {
            var aliased = AliasResolver.Resolve(analysis.StatementText)
                .FirstOrDefault(t => t.Alias != null && string.Equals(t.Alias, table, StringComparison.OrdinalIgnoreCase));
            if (aliased != null)
                (database, schema, table) = (aliased.Database, aliased.Schema, aliased.Table);
        }

        database ??= currentDb;
        if (connectionString != null)
            EnsureDatabaseLoaded(cache, connectionString, connKey, database);
        schema = ResolveTableSchema(cache, connKey, database, schema, table);

        var items = new List<CompletionItem>();
        foreach (var ix in cache.GetIndexes(connKey, database, schema, table))
        {
            if (string.IsNullOrEmpty(ix.IndexName))
                continue;

            string quoted = SqlIdentifierQuoting.QuoteIfNeeded(ix.IndexName);
            string kind = ix.IsPrimaryKey ? $"{ix.IndexType} PK" : ix.IsUnique ? Loc.Instance.Format("L_UNIQUE_0_27367b9f", ix.IndexType) : ix.IndexType;
            string suffix = string.IsNullOrEmpty(ix.KeyColumns) ? kind?.ToLowerInvariant() : $"{kind?.ToLowerInvariant()} ({ix.KeyColumns})";
            var icon = new ImageElement((ix.IsPrimaryKey ? CompletionIcons.PrimaryKey : CompletionIcons.Index).ToImageId());

            items.Add(new CompletionItem(
                displayText: ix.IndexName,
                source: this,
                icon: icon,
                filters: ImmutableArray<CompletionFilter>.Empty,
                suffix: suffix ?? string.Empty,
                insertText: quoted,
                // The clustered index / primary key first - it is the one most often forced - then by name.
                sortText: $"{(ix.IsPrimaryKey || ix.IndexType == "CLUSTERED" ? 0 : 1)}_{ix.IndexName}",
                filterText: quoted == ix.IndexName ? ix.IndexName : $"{ix.IndexName} {quoted}",
                attributeIcons: ImmutableArray<ImageElement>.Empty));
        }

        return items.Count == 0 ? CompletionContext.Empty : new CompletionContext(items.ToImmutableArray());
    }

    // --- SELECT * expansion ---

    /// <summary>
    /// Builds items that expand a SELECT-list "*" (or "alias.*") into the explicit column
    /// list of the table(s) in scope. The applicable span covers the star token, so a
    /// commit replaces it. With a bare "*" over multiple tables, every table's columns are
    /// alias-prefixed; per-table items are also offered so one source can be picked.
    /// </summary>
    private CompletionContext BuildStarExpansionCompletion(
        ISchemaCache cache, string connectionString, string connKey, string currentDb, SqlContextAnalyzer.AnalysisResult analysis,
        IReadOnlyList<LocalTableScanner.LocalTable> localTables)
    {
        var tables = AliasResolver.Resolve(analysis.StatementText);
        if (tables.Count == 0)
            return CompletionContext.Empty;

        var items = new List<CompletionItem>();

        if (!string.IsNullOrEmpty(analysis.DotPrefix))
        {
            // alias.* — expand only that table's columns, keeping the alias prefix.
            var tableRef = AliasResolver.FindByIdentifier(tables, analysis.DotPrefix);
            if (tableRef == null && LocalTableScanner.IsLocalName(analysis.DotPrefix))
                tableRef = new AliasResolver.TableReference { Table = analysis.DotPrefix };
            if (tableRef != null)
                AddStarExpansionItem(items, cache, connectionString, connKey, currentDb, new[] { tableRef }, localTables,
                    prefixOverride: analysis.DotPrefix, sortText: "!*0");
        }
        else
        {
            AddStarExpansionItem(items, cache, connectionString, connKey, currentDb, tables, localTables,
                prefixOverride: null, sortText: "!*0");

            if (tables.Count > 1)
            {
                int order = 1;
                foreach (var t in tables)
                    AddStarExpansionItem(items, cache, connectionString, connKey, currentDb, new[] { t }, localTables,
                        prefixOverride: t.ReferenceName, sortText: $"!*{order++}");
            }
        }

        return items.Count > 0
            ? new CompletionContext(items.ToImmutableArray())
            : CompletionContext.Empty;
    }

    /// <summary>
    /// Appends one expansion item covering the given tables. Columns are prefixed with
    /// <paramref name="prefixOverride"/> when set (the alias.* case), or with each table's
    /// reference name when more than one table contributes columns.
    /// </summary>
    private void AddStarExpansionItem(
        List<CompletionItem> items, ISchemaCache cache, string connectionString, string connKey, string currentDb,
        IReadOnlyList<AliasResolver.TableReference> tables,
        IReadOnlyList<LocalTableScanner.LocalTable> localTables, string prefixOverride, string sortText)
    {
        bool prefixEach = prefixOverride != null || tables.Count > 1;
        var parts = new List<string>();
        foreach (var t in tables)
        {
            string prefix = prefixOverride ?? (prefixEach ? t.ReferenceName : null);
            foreach (var (col, _, _) in GetColumnsForReference(cache, connectionString, connKey, currentDb, t, localTables))
            {
                string quoted = SqlIdentifierQuoting.QuoteIfNeeded(col.ColumnName);
                parts.Add(prefix != null ? $"{prefix}.{quoted}" : quoted);
            }
        }

        if (parts.Count == 0)
            return;

        string expansion = string.Join(", ", parts);
        string label = prefixOverride != null ? $"{prefixOverride}.*" : "*";
        string preview = expansion.Length > 80 ? expansion.Substring(0, 77) + "…" : expansion;

        var item = new CompletionItem(
            displayText: $"{label} → {preview}",
            source: this,
            icon: new ImageElement(CompletionIcons.Column.ToImageId()),
            filters: ColumnFilter,
            suffix: Loc.Instance.Format("L_Expand_to_0_columns_bc52b7d5", parts.Count),
            insertText: expansion,
            sortText: sortText,
            filterText: label,
            attributeIcons: ImmutableArray<ImageElement>.Empty);
        // Tab/Enter only — Space must type through and never swallow the star.
        item.Properties.AddProperty(SqlCompletionCommitManager.IsSnippetKey, true);
        items.Add(item);
    }

    private CompletionItem MakeItem(string display, string suffix, string body, string sortText, string filterText)
    {
        var icon = new ImageElement(CompletionIcons.Snippet.ToImageId());
        var item = new CompletionItem(
            displayText: display,
            source: this,
            icon: icon,
            filters: SnippetFilter,
            suffix: suffix,
            insertText: body,
            sortText: sortText,
            filterText: filterText,
            attributeIcons: ImmutableArray<ImageElement>.Empty);
        item.Properties.AddProperty(SqlCompletionCommitManager.IsSnippetKey, true);
        return item;
    }

    /// <summary>
    /// Builds the INSERT template body. Two flavors:
    ///   VALUES form:        (cols) VALUES (vals)
    ///   SELECT-assign form: (cols) SELECT col1 = val1, col2 = val2
    /// Respects keyword casing, indent style/size, comma position, columns/values-per-line,
    /// and InsertParenthesesOnSameLine from FormatterOptions.
    /// </summary>
    private static string BuildInsertTemplateBody(
        IReadOnlyList<CachedColumn> columns, FormatterOptions opts, bool useSelectAssign)
    {
        string indent = opts.IndentStyle == IndentStyleOption.Tabs
            ? "\t"
            : new string(' ', Math.Max(1, opts.IndentSize));
        bool leadingComma = opts.CommaPosition == CommaPositionOption.LeadingComma;
        bool parensSameLine = opts.InsertParenthesesOnSameLine;

        string valuesKw = ApplyCase("VALUES", opts.KeywordCase);
        string selectKw = ApplyCase("SELECT", opts.KeywordCase);

        int colsPerLine = Math.Max(1, opts.InsertColumnsPerLine);
        int valsPerLine = Math.Max(1, opts.InsertValuesPerLine);

        var sb = new System.Text.StringBuilder();

        // Column list — same for both forms.
        AppendList(sb, columns.Select(c => SqlIdentifierQuoting.QuoteIfNeeded(c.ColumnName)).ToList(),
            indent, leadingComma, colsPerLine, parensSameLine);

        if (useSelectAssign)
        {
            sb.AppendLine();
            sb.AppendLine(selectKw);
            // assignments: col = value
            var assigns = new List<string>(columns.Count);
            foreach (var c in columns)
                assigns.Add($"{SqlIdentifierQuoting.QuoteIfNeeded(c.ColumnName)} = {DefaultValueFor(c)}");
            AppendStackedItems(sb, assigns, indent, leadingComma, valsPerLine);
        }
        else
        {
            sb.AppendLine();
            sb.AppendLine(valuesKw);
            var values = columns.Select(DefaultValueFor).ToList();
            AppendList(sb, values, indent, leadingComma, valsPerLine, parensSameLine);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Appends a parenthesized comma-separated list (used for column list and VALUES block).
    /// Wraps every <paramref name="perLine"/> items.
    /// </summary>
    private static void AppendList(
        System.Text.StringBuilder sb, IReadOnlyList<string> items,
        string indent, bool leadingComma, int perLine, bool parensSameLine)
    {
        if (parensSameLine)
        {
            sb.Append('(');
            AppendItems(sb, items, indent, leadingComma, perLine, firstLineHasOpenParen: true);
            sb.Append(')');
        }
        else
        {
            sb.AppendLine("(");
            AppendItems(sb, items, indent, leadingComma, perLine, firstLineHasOpenParen: false);
            sb.AppendLine();
            sb.Append(')');
        }
    }

    private static void AppendItems(
        System.Text.StringBuilder sb, IReadOnlyList<string> items,
        string indent, bool leadingComma, int perLine, bool firstLineHasOpenParen)
    {
        for (int i = 0; i < items.Count; i++)
        {
            bool isFirstOnLine = (i % perLine) == 0;
            bool isLastItem = i == items.Count - 1;

            if (isFirstOnLine)
            {
                if (i > 0 || !firstLineHasOpenParen)
                {
                    if (i > 0) sb.AppendLine();
                    sb.Append(indent);
                }
                else
                {
                    // first item on the same line as '(' — no indent
                }
            }

            if (leadingComma && i > 0 && isFirstOnLine)
                sb.Append(", ");

            sb.Append(items[i]);

            if (!isLastItem && !leadingComma)
                sb.Append(", ");
            else if (!isLastItem && leadingComma && !isFirstOnLineNext(i, perLine))
                sb.Append(", ");
        }
    }

    private static bool isFirstOnLineNext(int i, int perLine) => ((i + 1) % perLine) == 0;

    /// <summary>
    /// Appends a stacked list (one assignment per "slot") without parentheses, used for
    /// the SELECT-assign form. Indented by <paramref name="indent"/>.
    /// </summary>
    private static void AppendStackedItems(
        System.Text.StringBuilder sb, IReadOnlyList<string> items,
        string indent, bool leadingComma, int perLine)
    {
        for (int i = 0; i < items.Count; i++)
        {
            bool isFirstOnLine = (i % perLine) == 0;
            bool isLastItem = i == items.Count - 1;

            if (isFirstOnLine)
            {
                if (i > 0) sb.AppendLine();
                sb.Append(indent);
            }

            if (leadingComma && i > 0 && isFirstOnLine)
                sb.Append(", ");

            sb.Append(items[i]);

            if (!isLastItem && !leadingComma)
                sb.Append(", ");
            else if (!isLastItem && leadingComma && ((i + 1) % perLine) != 0)
                sb.Append(", ");
        }
    }

    private static string ApplyCase(string keyword, CasingOption casing)
    {
        return casing switch
        {
            CasingOption.Upper => keyword.ToUpperInvariant(),
            CasingOption.Lower => keyword.ToLowerInvariant(),
            _ => keyword
        };
    }

    /// <summary>
    /// Active keyword/identifier casing from the formatter's current profile. Read per completion
    /// build so casing changes apply without an SSMS restart; falls back to Unchanged on any error.
    /// </summary>
    private static (CasingOption Keyword, CasingOption Identifier) GetActiveCasing()
    {
        try { return FormatterProfileManager.Instance.GetActiveCasing(); }
        catch { return (CasingOption.Unchanged, CasingOption.Unchanged); }
    }

    /// <summary>Applies the formatter's keyword casing to a completion's SQL keyword text.</summary>
    private static string CaseKeyword(string text) => ApplyCase(text, GetActiveCasing().Keyword);

    /// <summary>
    /// Returns a sensible placeholder literal for the given column's type.
    /// Nullable columns without a known default get NULL; otherwise we pick a
    /// type-appropriate zero/empty literal.
    /// </summary>
    private static string DefaultValueFor(CachedColumn col)
        => DefaultValueForType(col.DataType, col.IsNullable);

    /// <summary>
    /// Returns a sensible placeholder literal for a SQL data type (used for both INSERT-template
    /// values and stored-procedure parameter expansion). Known types get a type-appropriate
    /// zero/empty literal; anything else falls back to NULL.
    /// </summary>
    internal static string DefaultValueForType(string dataType, bool isNullable)
    {
        string type = (dataType ?? string.Empty).Trim().ToLowerInvariant();

        switch (type)
        {
            case "bit":
                return "0";
            case "tinyint":
            case "smallint":
            case "int":
            case "bigint":
            case "decimal":
            case "numeric":
            case "money":
            case "smallmoney":
            case "float":
            case "real":
                return "0";
            case "char":
            case "varchar":
            case "text":
                return "''";
            case "nchar":
            case "nvarchar":
            case "ntext":
                return "N''";
            case "date":
            case "datetime":
            case "datetime2":
            case "smalldatetime":
                return "GETDATE()";
            case "datetimeoffset":
                return "SYSDATETIMEOFFSET()";
            case "time":
                return "CAST(GETDATE() AS time)";
            case "uniqueidentifier":
                return "NEWID()";
            case "binary":
            case "varbinary":
            case "image":
                return "0x";
            case "xml":
                return "''";
            default:
                return "NULL";
        }
    }

    // --- Column item building helpers ---

    /// <summary>Builds a single-table column completion list (no alias prefixing) from resolved columns.</summary>
    private CompletionContext BuildColumnItemsFrom(
        IReadOnlyList<(CachedColumn Column, bool IsPrimaryKey, bool IsForeignKey)> columns)
    {
        if (columns == null || columns.Count == 0)
            return CompletionContext.Empty;

        var items = new List<CompletionItem>();

        foreach (var (col, isPk, isFk) in columns)
        {
            string displayText = col.ColumnName;
            string insertText = SqlIdentifierQuoting.QuoteIfNeeded(col.ColumnName);
            string suffix = BuildColumnSuffix(col, isPk, isFk, _sessionSettings.ShowColumnTypeInfo);

            var icon = new ImageElement(
                CompletionIcons.ForColumn(isPk, isFk, col.IsIdentity, col.IsComputed).ToImageId());

            var item = new CompletionItem(
                displayText: displayText,
                source: this,
                icon: icon,
                filters: ColumnFilter,
                suffix: suffix,
                insertText: insertText,
                sortText: $"{col.Ordinal:D4}",
                filterText: insertText == col.ColumnName ? col.ColumnName : $"{col.ColumnName} {insertText}",
                attributeIcons: ImmutableArray<ImageElement>.Empty);

            items.Add(item);
        }

        return new CompletionContext(items.ToImmutableArray());
    }

    /// <summary>
    /// Gets columns for a table along with PK/FK flags from the cache. <paramref name="database"/>
    /// is the table's resolved database — the current one, or the qualifier of a cross-database
    /// reference (whose cache load is kicked off in the background if not yet available).
    /// </summary>
    /// <summary>
    /// The columns of a table named in the statement. A four-part name reads the linked server's columns, and its
    /// missing parts stay missing: "LS..dbo.T" has no database to default to, and the remote default schema is not
    /// necessarily dbo.
    /// </summary>
    private IReadOnlyList<(CachedColumn Column, bool IsPrimaryKey, bool IsForeignKey)> GetColumnsForReference(
        ISchemaCache cache, string connectionString, string connKey, string currentDb, AliasResolver.TableReference t,
        IReadOnlyList<LocalTableScanner.LocalTable> localTables)
    {
        if (!string.IsNullOrEmpty(t.Server))
            return GetLinkedColumns(connectionString, connKey, t.Server, t.Database, t.Schema, t.Table);

        // "dbo" was assumed whenever the reference left the schema out, which is wrong for every table in another
        // schema: the alias was offered and then "o." completed nothing, because the columns were looked up under a
        // schema the table is not in. ResolveTableSchema asks the cache where the table actually lives - the same
        // rule the column lists below already use.
        string database = t.Database ?? currentDb;
        string schema = ResolveTableSchema(cache, connKey, database, t.Schema, t.Table);
        return GetColumnsWithFlags(cache, connectionString, connKey, database, schema, t.Table, localTables);
    }

    /// <summary>
    /// A linked server table's columns, read the first time they are asked for — so the first "lt." comes back
    /// empty and the next one has them. No key flags: sp_columns_ex does not report them.
    /// </summary>
    private IReadOnlyList<(CachedColumn Column, bool IsPrimaryKey, bool IsForeignKey)> GetLinkedColumns(
        string connectionString, string connKey, string server, string database, string schema, string table)
    {
        var linked = LinkedServerCache.Instance;
        if (_sessionSettings.LinkedServerCompletion < Settings.LinkedServerCompletionLevel.Objects ||
            !linked.EnsureColumns(connectionString, connKey, server, NullIfEmpty(database), NullIfEmpty(schema), table))
            return Array.Empty<(CachedColumn, bool, bool)>();
        return linked.GetColumns(connKey, server, NullIfEmpty(database), NullIfEmpty(schema), table).Select(c => (c, false, false)).ToList();
    }

    private static string NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;

    // --- Linked servers ---

    /// <summary>
    /// The linked server names, in the bare FROM / JOIN / EXEC list and after OPENQUERY( and ) AT. The list is
    /// the local sys.servers, read once per server per session; the first ask starts that read and offers nothing.
    /// </summary>
    private void AppendLinkedServerItems(List<CompletionItem> items, string connectionString, string connKey)
    {
        var linked = LinkedServerCache.Instance;
        if (_sessionSettings.LinkedServerCompletion == Settings.LinkedServerCompletionLevel.Off || !linked.EnsureServers(connectionString, connKey))
            return;

        var icon = new ImageElement(CompletionIcons.LinkedServer.ToImageId());
        foreach (var server in linked.GetServers(connKey))
        {
            // SERVER\INSTANCE and host names with dots or hyphens are the usual linked server names, so most need brackets.
            string quoted = SqlIdentifierQuoting.QuoteIfNeeded(server.Name);
            items.Add(new CompletionItem(
                displayText: server.Name,
                source: this,
                icon: icon,
                filters: LinkedServerFilter,
                suffix: string.IsNullOrEmpty(server.Description) ? Loc.Instance["L_Linked_server_1cb84ede"] : Loc.Instance.Format("L_Linked_server_0_f9ce9d98", server.Description),
                insertText: quoted,
                sortText: $"~ls_{server.Name}",   // after the databases' "~db_"
                filterText: quoted == server.Name ? server.Name : $"{server.Name} {quoted}",
                attributeIcons: ImmutableArray<ImageElement>.Empty));
        }
    }

    /// <summary>"LinkedSrv." → the databases on it. Asks the linked server (sp_catalogs), so the first ask offers nothing.</summary>
    private void AppendLinkedDatabaseItems(List<CompletionItem> items, string connectionString, string connKey, string server)
    {
        var linked = LinkedServerCache.Instance;
        if (_sessionSettings.LinkedServerCompletion < Settings.LinkedServerCompletionLevel.Databases ||
            !linked.EnsureServers(connectionString, connKey) || linked.FindServer(connKey, server) is not { } info ||
            !linked.EnsureDatabases(connectionString, connKey, info.Name))
            return;

        var icon = new ImageElement(CompletionIcons.Database.ToImageId());
        foreach (string db in linked.GetDatabases(connKey, info.Name))
        {
            string quoted = SqlIdentifierQuoting.QuoteIfNeeded(db);
            items.Add(new CompletionItem(
                displayText: db,
                source: this,
                icon: icon,
                filters: DatabaseFilter,
                suffix: Loc.Instance.Format("L_Database_0_e0d9b25a", info.Name),
                insertText: quoted,
                sortText: $"~lsdb_{db}",
                filterText: quoted == db ? db : $"{db} {quoted}",
                attributeIcons: ImmutableArray<ImageElement>.Empty));
        }
    }

    /// <summary>"LinkedSrv.db." → the schemas that own a table or view there, taken from the object list.</summary>
    private void AppendLinkedSchemaItems(List<CompletionItem> items, string connectionString, string connKey, string server, string database)
    {
        var objects = GetLinkedObjects(connectionString, connKey, server, database, out string serverName);
        if (objects == null)
            return;

        var icon = new ImageElement(CompletionIcons.Schema.ToImageId());
        foreach (string schema in objects.Select(o => o.Schema).Where(s => !string.IsNullOrEmpty(s)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string quoted = SqlIdentifierQuoting.QuoteIfNeeded(schema);
            items.Add(new CompletionItem(
                displayText: schema,
                source: this,
                icon: icon,
                filters: SchemaFilter,
                suffix: Loc.Instance.Format("L_Schema_0_1_13c413f1", serverName, database),
                insertText: quoted,
                sortText: $"~ls_schema_{schema}",
                filterText: quoted == schema ? schema : $"{schema} {quoted}",
                attributeIcons: ImmutableArray<ImageElement>.Empty));
        }
    }

    /// <summary>"LinkedSrv.db.schema." → its tables and views, with an alias where the position takes one.
    /// <paramref name="qualifyWithSchema"/> is for the bare "LinkedSrv.db." form, where no schema has been typed:
    /// it inserts "schema.object", a <c>dbo</c> object included, because a bare name there resolves to the remote
    /// login's default schema rather than necessarily <c>dbo</c> (the same rule as <see cref="AppendObjectItems"/>).</summary>
    private void AppendLinkedObjectItems(
        List<CompletionItem> items, string connectionString, string connKey, string server, string database, string schema, ISet<string> aliasTaken,
        bool qualifyWithSchema = false)
    {
        var objects = GetLinkedObjects(connectionString, connKey, server, database, out string serverName);
        if (objects == null)
            return;

        foreach (var obj in objects)
        {
            // "LS.db..T" leaves the schema empty: every schema then applies, as it does on the server.
            if (!string.IsNullOrEmpty(schema) && !string.Equals(obj.Schema, schema, StringComparison.OrdinalIgnoreCase))
                continue;

            string type = obj.Type == "VIEW" ? "V" : obj.Type == "SYNONYM" ? "SN" : "U";
            string quotedName = SqlIdentifierQuoting.QuoteObjectIfNeeded(obj.Name);
            string displayText = string.IsNullOrEmpty(obj.Schema) ? obj.Name : $"{obj.Schema}.{obj.Name}";
            // "LS.db." has no schema segment of its own, so the schema is part of the inserted name — dbo
            // included, since a bare remote name resolves to the remote login's default schema. "LS.db.." passes
            // the empty schema (every schema applies) and must qualify as well: the list shows "Final.T", so a bare
            // insert would commit the wrong object's name whenever the default schema is not the one shown.
            bool qualify = qualifyWithSchema && string.IsNullOrEmpty(schema) && !string.IsNullOrEmpty(obj.Schema);
            string insertText = (qualify ? $"{SqlIdentifierQuoting.QuoteIfNeeded(obj.Schema)}.{quotedName}" : quotedName) + AliasSuffix(obj.Name, aliasTaken);

            items.Add(new CompletionItem(
                displayText: displayText,
                source: this,
                icon: new ImageElement(CompletionIcons.ForObjectType(type).ToImageId()),
                filters: type == "U" ? TableFilter : type == "V" ? ViewFilter : SynonymFilter,
                suffix: Loc.Instance.Format("L_0_1_78edd11d", (type == "U" ? Loc.Instance["L_Table_0424f6e7"] : type == "V" ? Loc.Instance["L_View_69bd4ef9"] : Loc.Instance["L_Synonym_76ea3a6d"]), serverName),
                insertText: insertText,
                sortText: $"~ls_obj_{displayText}",
                filterText: ObjectCompletionText.FilterText(displayText, obj.Name),
                attributeIcons: ImmutableArray<ImageElement>.Empty));
        }
    }

    /// <summary>
    /// A remote database's tables and views, or null when the setting stops short of them, the name is not a
    /// linked server, or the read has not finished (it is started here). <paramref name="serverName"/> is the
    /// server's own spelling, for the suffix.
    /// </summary>
    private IReadOnlyList<LinkedObject> GetLinkedObjects(string connectionString, string connKey, string server, string database, out string serverName)
    {
        serverName = null;
        var linked = LinkedServerCache.Instance;
        if (_sessionSettings.LinkedServerCompletion < Settings.LinkedServerCompletionLevel.Objects ||
            !linked.EnsureServers(connectionString, connKey) || linked.FindServer(connKey, server) is not { } info)
            return null;

        serverName = info.Name;
        return linked.EnsureObjects(connectionString, connKey, info.Name, NullIfEmpty(database))
            ? linked.GetObjects(connKey, info.Name, NullIfEmpty(database))
            : null;
    }

    private IReadOnlyList<(CachedColumn Column, bool IsPrimaryKey, bool IsForeignKey)> GetColumnsWithFlags(
        ISchemaCache cache, string connectionString, string connKey, string database, string schema, string tableName,
        IReadOnlyList<LocalTableScanner.LocalTable> localTables = null)
    {
        // Local temp tables / table variables come from the current window, not the shared cache.
        if (LocalTableScanner.IsLocalName(tableName))
        {
            var local = TryGetLocalColumns(localTables, tableName);
            if (local != null)
                return local;
        }

        // Kick off a background load for a not-yet-cached database (cross-database references);
        // whatever is already in memory still serves this pass.
        if (connectionString != null)
            EnsureDatabaseLoaded(cache, connectionString, connKey, database);

        var columns = cache.GetColumns(connKey, database, schema, tableName);

        // A synonym into another database on this server: GetColumns follows it, but only into a database already
        // cached, so start that load the same way; the next completion has the columns.
        if ((columns == null || columns.Count == 0) && connectionString != null &&
            cache.ResolveSynonym(connKey, database, schema, tableName) is { } synonymTarget &&
            !string.Equals(synonymTarget.Database, database, StringComparison.OrdinalIgnoreCase))
            EnsureDatabaseLoaded(cache, connectionString, connKey, synonymTarget.Database);

        // A synonym through a linked server: ResolveSynonym stops at the server, so its columns come from there.
        if ((columns == null || columns.Count == 0) &&
            cache.FindObject(connKey, database, schema, tableName) is { } synonym && synonym.ObjectType?.Trim() == "SN" &&
            SynonymTarget.Parse(synonym.BaseObjectName) is { Server: not null } remote)
            return GetLinkedColumns(connectionString, connKey, remote.Server, remote.Database, remote.Schema, remote.Name);

        // "FROM sys.dm_exec_requests r WHERE r." — a system object resolves to nothing in the schema
        // cache, so fall back to the server's catalog. Checked after the miss rather than before it,
        // so a user table in a schema literally named "sys" still wins. System objects have no
        // primary or foreign keys to report, hence the flags below are all false.
        if ((columns == null || columns.Count == 0) && SystemCatalogCache.IsSystemSchema(schema))
        {
            var systemColumns = SystemCatalogCache.Instance.GetColumns(connKey, schema, tableName);
            return systemColumns.Select(c => (Column: c, IsPrimaryKey: false, IsForeignKey: false)).ToList();
        }

        if (columns == null || columns.Count == 0)
        {
            // The table is missing from the cache: the database is still loading (EnsureDatabaseLoaded above
            // started it), or the table is newer than the cache. Reading that one table's columns answers this
            // keystroke, where the full load takes seconds and would leave "o." with nothing. The flags are
            // false until the cache has the table, which is the same trade the system-catalog path takes.
            var direct = CrossDatabaseLookup.GetColumns(connectionString, database, schema, tableName);
            if (direct == null || direct.Count == 0)
                return Array.Empty<(CachedColumn, bool, bool)>();
            return direct.Select(c => (Column: c, IsPrimaryKey: false, IsForeignKey: false)).ToList();
        }

        // Build PK column set from indexes
        var pkColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var indexes = cache.GetIndexes(connKey, database, schema, tableName);
        foreach (var idx in indexes)
        {
            if (idx.IsPrimaryKey)
                pkColumns.UnionWith(idx.KeyColumnNames());   // "OrderDate DESC" is the column OrderDate
        }

        // Build FK column set from foreign keys
        var fkColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var foreignKeys = cache.GetForeignKeys(connKey, database, schema, tableName);
        foreach (var fk in foreignKeys)
        {
            if (!string.IsNullOrEmpty(fk.Columns))
            {
                foreach (var col in fk.Columns.Split(','))
                    fkColumns.Add(col.Trim());
            }
        }

        return columns.Select(c => (
            Column: c,
            IsPrimaryKey: pkColumns.Contains(c.ColumnName),
            IsForeignKey: fkColumns.Contains(c.ColumnName)
        )).ToList();
    }

    /// <summary>
    /// Builds the suffix text shown to the right of a column completion item.
    /// Example: "int NOT NULL (PK)" or "nvarchar(50) NULL"
    ///
    /// <para>With <c>ShowColumnTypeInfo</c> off the type, nullability and default are dropped and only the
    /// key/identity flags remain. The flags are deliberately kept: "(PK)" is not type information, and it is
    /// the part of this line people scan for.</para>
    /// </summary>
    private static string BuildColumnSuffix(CachedColumn col, bool isPk, bool isFk, bool showTypeInfo)
    {
        string typeStr = col.DataType ?? Loc.Instance["L_unknown_50d8b4a9"];

        // Add flags
        var flags = new List<string>();
        if (isPk) flags.Add("PK");
        if (isFk) flags.Add("FK");
        if (col.IsIdentity) flags.Add("Identity");

        string nullability = col.IsNullable ? "NULL" : "NOT NULL";
        string flagStr = flags.Count > 0 ? $" ({string.Join(", ", flags)})" : "";

        // Include default if present
        string defaultStr = !string.IsNullOrEmpty(col.DefaultDefinition)
            ? $" = {col.DefaultDefinition}"
            : "";

        if (!showTypeInfo)
            return flags.Count > 0 ? string.Join(", ", flags) : string.Empty;

        return $"{typeStr} {nullability}{flagStr}{defaultStr}";
    }

    /// <summary>Ctrl+Space (or the commit-if-unique form), as opposed to the list opening while typing.</summary>
    private static bool IsExplicitInvoke(CompletionTrigger trigger)
        => trigger.Reason == CompletionTriggerReason.Invoke ||
           trigger.Reason == CompletionTriggerReason.InvokeAndCommitIfUnique;

    /// <summary>
    /// Finds the span of the identifier being typed at the trigger location.
    /// For dot-triggered completion, only includes the part after the dot.
    /// </summary>
    private static SnapshotSpan FindApplicableSpan(
        SnapshotPoint triggerLocation, SqlContextAnalyzer.CompletionType contextType)
    {
        var snapshot = triggerLocation.Snapshot;
        int end = triggerLocation.Position;
        int start = end;

        // For dot-qualified contexts only the segment after the final dot is replaced;
        // the already-typed qualifier (alias., schema., database.schema.) stays put.
        // This covers column-after-dot and the (possibly multi-part) table/procedure name.
        if (contextType == SqlContextAnalyzer.CompletionType.ColumnAfterDot ||
            contextType == SqlContextAnalyzer.CompletionType.TableName ||
            contextType == SqlContextAnalyzer.CompletionType.ProcedureName)
        {
            while (start > 0)
            {
                char c = snapshot[start - 1];
                if (c == '.')
                    break; // stop at the dot
                // Brackets are part of the segment being replaced. Typing the opening bracket is how anyone
                // reaches a column with a space in its name, and since the inserted text brings its own
                // brackets, leaving a typed "[" outside the span produces "t.[[Ongoing Qty]".
                if (char.IsLetterOrDigit(c) || c == '_' || c == '#' || c == '@' || c == '[' || c == ']')
                    start--;
                else
                    break;
            }
        }
        else
        {
            // Walk backward over identifier chars (letters, digits, _, ., [, ], #, @)
            while (start > 0)
            {
                char c = snapshot[start - 1];
                if (char.IsLetterOrDigit(c) || c == '_' || c == '.' || c == '[' || c == ']' || c == '#' || c == '@')
                    start--;
                else
                    break;
            }

            // A USE HINT name is inserted with its own quotes, so an opening quote already typed is replaced
            // along with the name - otherwise "('DISA" commits as "(''DISABLE_...'".
            if (contextType == SqlContextAnalyzer.CompletionType.UseHintName && start > 0 && snapshot[start - 1] == '\'')
                start--;
        }

        // A bracket that opens before the span is part of the name being typed: "[My Ta|" has to replace
        // "[My Ta", not "Ta" — the inserted text brings its own brackets, so a leftover opener produces
        // "FROM [My dbo.[My Table]". The backward scans above stop at the space inside the bracket.
        start = IncludeOpenBracket(snapshot, start);

        return new SnapshotSpan(snapshot, start, end - start);
    }

    /// <summary>
    /// Extends <paramref name="start"/> back to an unclosed <c>[</c> on the same line, so the whole partially typed
    /// bracketed identifier is replaced. Returns the same value when no bracket is open.
    /// </summary>
    private static int IncludeOpenBracket(ITextSnapshot snapshot, int start)
    {
        for (int i = start - 1; i >= 0; i--)
        {
            char c = snapshot[i];
            if (c == ']') return start;          // the name before the span is closed — nothing to take
            if (c == '[') return i;              // the bracket itself is the start of the segment
            if (c == '\n' || c == '\r') return start;

            // A quote or a statement end means this line is not a bracketed name: `SELECT '[' + My Ta` would
            // otherwise take the `[` out of the string literal and replace half of it on commit.
            if (c == '\'' || c == '"' || c == ';') return start;
        }

        return start;
    }

    private CompletionContext BuildKeywordAndSnippetCompletion(string fullText, int position)
    {
        // Determine which text is before cursor for context detection
        int lookBack = Math.Min(position, 500);
        string textBeforeCursor = fullText.Substring(position - lookBack, lookBack);

        var items = new List<CompletionItem>();

        // Add context-aware keywords
        var context = SqlKeywords.DetectContext(textBeforeCursor);
        var keywords = SqlKeywords.GetKeywordsForContext(context);
        var keywordIcon = new ImageElement(CompletionIcons.Keyword.ToImageId());

        foreach (var kw in keywords)
        {
            string text = CaseKeyword(kw.Text);
            var item = new CompletionItem(
                displayText: text,
                source: this,
                icon: keywordIcon,
                filters: KeywordFilter,
                suffix: Loc.Instance["L_Keyword_a3926e03"],
                insertText: text,
                sortText: $"~1_{kw.Text}",  // Sort after schema objects but before snippets
                filterText: kw.Text,
                attributeIcons: ImmutableArray<ImageElement>.Empty);

            items.Add(item);
        }

        // Add built-in T-SQL functions (GETDATE, STRING_SPLIT, DATEADD, …) in any
        // expression-capable context. They intermix alphabetically with keywords
        // and surface their signature/description in the tooltip.
        if ((context & FunctionCompletionContexts) != 0)
            AddBuiltInFunctionItems(items);

        // Add snippets (resolve $placeholder$ tokens at insertion time)
        var snippetIcon = new ImageElement(CompletionIcons.Snippet.ToImageId());
        var snippets = SnippetManager.Instance.Snippets;

        DebugLog($"[Snippets] Building {snippets.Count} snippets");

        foreach (var snippet in snippets)
        {
            var customPlaceholders = SnippetPlaceholderResolver.GetCustomPlaceholderNames(snippet.Body);
            bool hasCursor = snippet.Body != null &&
                snippet.Body.IndexOf("$cursor$", StringComparison.OrdinalIgnoreCase) >= 0;
            bool hasExpansion = customPlaceholders.Count > 0 || hasCursor;

            if (hasExpansion)
                DebugLog($"[Snippets] '{snippet.Code}' has {customPlaceholders.Count} custom placeholders{(hasCursor ? " + $cursor$" : "")}: {string.Join(", ", customPlaceholders)}");

            // For expansion snippets, resolve only system placeholders (custom ones become tab stops).
            // For plain snippets, resolve everything.
            var resolvedBody = hasExpansion
                ? SnippetPlaceholderResolver.ResolveSystemOnly(snippet.Body)
                : SnippetPlaceholderResolver.Resolve(snippet.Body);

            var item = new CompletionItem(
                displayText: snippet.Code,
                source: this,
                icon: snippetIcon,
                filters: SnippetFilter,
                suffix: snippet.Title,
                insertText: resolvedBody,
                sortText: $"~0_{snippet.Code}",  // Sort snippets first (they match short prefixes)
                filterText: snippet.Code,
                attributeIcons: ImmutableArray<ImageElement>.Empty);

            // Tag all snippet items so space never commits them
            item.Properties.AddProperty(SqlCompletionCommitManager.IsSnippetKey, true);

            // Tag expansion snippets so the commit manager can start a tab-stop session
            if (hasExpansion)
                item.Properties.AddProperty(SqlCompletionCommitManager.SnippetExpansionKey, true);

            items.Add(item);
        }

        return items.Count > 0
            ? new CompletionContext(items.ToImmutableArray())
            : CompletionContext.Empty;
    }

    // --- Built-in T-SQL function completion ---

    /// <summary>Property key tagging a completion item as a built-in function (value = function name).</summary>
    internal const string BuiltInFunctionKey = "BuiltInFunction";

    /// <summary>
    /// Contexts where built-in functions are syntactically reasonable. Excludes
    /// pure statement-start / DDL positions where a function call makes no sense.
    /// </summary>
    private const KeywordContext FunctionCompletionContexts =
        KeywordContext.AfterSelect | KeywordContext.AfterWhere | KeywordContext.AfterGroupBy |
        KeywordContext.AfterOrderBy | KeywordContext.Expression | KeywordContext.AfterSet |
        KeywordContext.Block | KeywordContext.AfterJoin;

    private static readonly ImageElement ScalarFunctionIcon = new(CompletionIcons.ScalarFunction.ToImageId());
    private static readonly ImageElement TableFunctionIcon = new(CompletionIcons.TableFunction.ToImageId());

    private void AddBuiltInFunctionItems(List<CompletionItem> items)
    {
        foreach (var fn in SqlBuiltInFunctions.All)
        {
            bool isTableFn = string.Equals(fn.ReturnType, "table", StringComparison.OrdinalIgnoreCase);
            var icon = isTableFn ? TableFunctionIcon : ScalarFunctionIcon;

            // Suffix shows the parameter list and return type, e.g. "(datepart, number, date) : date".
            string paramPart = fn.RequiresParentheses
                ? $"({string.Join(", ", fn.Parameters.Select(p => p.Display))})"
                : string.Empty;
            string suffix = $"{paramPart} : {fn.ReturnType} · {fn.Category}";

            string name = CaseKeyword(fn.Name);
            var item = new CompletionItem(
                displayText: name,
                source: this,
                icon: icon,
                filters: FunctionFilter,
                suffix: suffix,
                insertText: name,
                sortText: $"~1_{fn.Name}",  // intermix with keywords, alphabetically
                filterText: fn.Name,
                attributeIcons: ImmutableArray<ImageElement>.Empty);

            item.Properties.AddProperty(BuiltInFunctionKey, fn.Name);
            items.Add(item);
        }
    }

    // --- Function argument value completion (data types, dateparts) ---

    private static readonly ImageElement DataTypeIcon = new(CompletionIcons.DataType.ToImageId());
    private static readonly ImageElement DatePartIcon = new(CompletionIcons.DatePart.ToImageId());

    private CompletionContext BuildFunctionArgumentCompletion(SqlArgKind kind)
    {
        switch (kind)
        {
            case SqlArgKind.DataType:
                // Data types (INT, NVARCHAR, …) are keywords — follow the formatter's keyword casing.
                // Dateparts (yyyy, dd, …) are left as-is since they aren't cased as keywords.
                return BuildArgSuggestionItems(SqlBuiltInFunctions.DataTypes, DataTypeIcon, applyKeywordCase: true);
            case SqlArgKind.DatePart:
                return BuildArgSuggestionItems(SqlBuiltInFunctions.DateParts, DatePartIcon, applyKeywordCase: false);
            default:
                return CompletionContext.Empty;
        }
    }

    private CompletionContext BuildArgSuggestionItems(IReadOnlyList<SqlArgSuggestion> suggestions, ImageElement icon, bool applyKeywordCase)
    {
        var items = new List<CompletionItem>(suggestions.Count);
        foreach (var s in suggestions)
        {
            string name = applyKeywordCase ? CaseKeyword(s.Name) : s.Name;
            items.Add(new CompletionItem(
                displayText: name,
                source: this,
                icon: icon,
                filters: EmptyFilters,
                suffix: s.Detail,
                insertText: name,
                sortText: s.SortKey,
                filterText: s.Name,
                attributeIcons: ImmutableArray<ImageElement>.Empty));
        }

        return items.Count > 0
            ? new CompletionContext(items.ToImmutableArray())
            : CompletionContext.Empty;
    }

    // --- DBCC command completion ---

    /// <summary>Property key tagging a completion item as a DBCC command (value = command name).</summary>
    internal const string DbccCommandKey = "DbccCommand";

    private static readonly ImageElement DbccIcon = new(CompletionIcons.DbccCommand.ToImageId());

    private CompletionContext BuildDbccCommandCompletion()
    {
        var commands = SqlDbccCommands.All;
        var items = new List<CompletionItem>(commands.Count);

        foreach (var cmd in commands)
        {
            string name = CaseKeyword(cmd.Name);
            var item = new CompletionItem(
                displayText: name,
                source: this,
                icon: DbccIcon,
                filters: KeywordFilter,
                suffix: Loc.Instance.Format("L_DBCC_0_5469ba20", cmd.Category),
                insertText: name,
                sortText: cmd.Name,
                filterText: cmd.Name,
                attributeIcons: ImmutableArray<ImageElement>.Empty);

            item.Properties.AddProperty(DbccCommandKey, cmd.Name);
            items.Add(item);
        }

        return items.Count > 0
            ? new CompletionContext(items.ToImmutableArray())
            : CompletionContext.Empty;
    }

    // --- ALTER clause completion (object kinds, table sub-actions) ---

    /// <summary>Property key carrying a completion item's tooltip description directly.</summary>
    internal const string ClauseDescriptionKey = "ClauseDescription";

    private static readonly ImageElement AlterClauseIcon = new(CompletionIcons.Keyword.ToImageId());

    private CompletionContext BuildAlterClauseCompletion(IReadOnlyList<AlterClause> clauses, string suffix)
    {
        var items = new List<CompletionItem>(clauses.Count);
        foreach (var c in clauses)
        {
            string keyword = CaseKeyword(c.Keyword);
            var item = new CompletionItem(
                displayText: keyword,
                source: this,
                icon: AlterClauseIcon,
                filters: KeywordFilter,
                suffix: suffix,
                insertText: keyword,
                sortText: c.Keyword,
                filterText: c.Keyword,
                attributeIcons: ImmutableArray<ImageElement>.Empty);

            item.Properties.AddProperty(ClauseDescriptionKey, c.Description);
            items.Add(item);
        }

        return items.Count > 0
            ? new CompletionContext(items.ToImmutableArray())
            : CompletionContext.Empty;
    }

    /// <summary>
    /// Builds the hint names for USE HINT ( … ). Each is inserted as a quoted string literal and in upper case
    /// whatever the keyword-casing setting says - it is a string value, not a keyword.
    /// </summary>
    private CompletionContext BuildUseHintNameCompletion()
    {
        var items = new List<CompletionItem>(SqlQueryHints.UseHintNames.Count);
        foreach (var h in SqlQueryHints.UseHintNames)
        {
            var item = new CompletionItem(
                displayText: h.Keyword,
                source: this,
                icon: AlterClauseIcon,
                filters: KeywordFilter,
                suffix: "USE HINT",
                insertText: $"'{h.Keyword}'",
                sortText: h.Keyword,
                // With the quote too, so typing "'" first still matches (the quote is part of the replaced span).
                filterText: $"{h.Keyword} '{h.Keyword}",
                attributeIcons: ImmutableArray<ImageElement>.Empty);

            item.Properties.AddProperty(ClauseDescriptionKey, h.Description);
            items.Add(item);
        }

        return new CompletionContext(items.ToImmutableArray());
    }

    // [Conditional("DEBUG")] removes every call site (and its string-interpolation argument)
    // from Release builds. This logger does synchronous file I/O and was being invoked from
    // InitializeCompletion on the UI thread for every keystroke — a per-character disk write
    // that stalled typing and scrolling in shipped builds.
    [System.Diagnostics.Conditional("DEBUG")]
    internal static void DebugLog(string message)
    {
        try
        {
            var path = Path.Combine(@"C:\TEMP\sqlextended-ssms-debug.log");
            File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss.fff}] [Completion] {message}{Environment.NewLine}");
        }
        catch { }
    }
}
