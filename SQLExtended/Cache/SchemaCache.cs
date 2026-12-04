using Microsoft.Data.SqlClient;
using SQLExtended.Cache.Models;
using SQLExtended.Decryption;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SQLExtended.Cache;

/// <summary>
/// Singleton shared schema cache. Combines fast in-memory ConcurrentDictionary lookups
/// with SQLite persistence across SSMS restarts.
///
/// All lookup methods return from memory (sub-millisecond).
/// Population methods query SQL Server and update both memory and SQLite.
/// </summary>
internal sealed class SchemaCache : ISchemaCache, IDisposable
{
    private static readonly Lazy<SchemaCache> _instance = new(() => new SchemaCache());
    public static SchemaCache Instance => _instance.Value;

    // In-memory storage: connectionKey → database → data
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, DatabaseCacheData>> _memoryCache = new();
    private readonly ConcurrentDictionary<string, CacheState> _stateMap = new(); // "connKey|db" → state
    private readonly ConcurrentDictionary<string, DateTime> _lastRefreshMap = new(); // "connKey|db" → last full refresh

    private SchemaCacheSqliteStore _store;
    private Timer _periodicRefreshTimer;

    /// <summary>
    /// Per-database clear generations, keyed "connKey|db". A load captures one before it starts and re-checks it
    /// before publishing, so a <see cref="ClearDatabase"/> that lands while the queries run wins over the schema
    /// they return — otherwise the queued fire-and-forget save would write the cleared database back to SQLite.
    /// Entries are incremented, never removed: a load still holding an older value has to be able to see it move.
    /// </summary>
    private readonly ConcurrentDictionary<string, int> _generations = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Bumped by <see cref="ClearAll"/> for every database, including one whose per-key counter was never created.
    /// Read through <see cref="Volatile"/> because the timer thread and the thread-pool load both touch it.
    /// </summary>
    private int _globalGeneration;

    /// <summary>
    /// <c>DetectDdlChanges</c>, captured whenever the settings are applied. Held as a field rather than read
    /// in <see cref="OnPeriodicRefresh"/> because that runs on a timer thread, and the settings singleton
    /// must not be faulted in from one (Diagnostics/CLAUDE.md).
    /// </summary>
    private volatile bool _detectDdlChanges = true;
    private readonly ConcurrentDictionary<string, string> _connectionStrings = new(); // connKey → connString (for periodic refresh)

    // Limits concurrent SQL Server connections during cache loads to avoid pool exhaustion.
    // Each database load uses 1 connection; this caps how many databases load simultaneously.
    private static readonly SemaphoreSlim _loadSemaphore = new(3);

    public event EventHandler<CacheRefreshEventArgs> CacheRefreshed;

    private SchemaCache() { }

    /// <summary>
    /// Initialize SQLite store and load any previously cached data into memory.
    /// Call once during package initialization.
    /// </summary>
    public void Initialize()
    {
        var settings = Settings.SQLExtendedSettings.Current;

        _store = new SchemaCacheSqliteStore();
        _store.Initialize(settings.MaxCacheAgeDays);

        // Load previously cached databases from SQLite into memory
        var cached = _store.GetCachedDatabases();
        foreach (var (connKey, db) in cached)
        {
            try
            {
                var data = _store.LoadDatabase(connKey, db);
                if (data != null)
                {
                    StampCacheData(connKey, db, data);
                    SetState(connKey, db, CacheState.Stale); // Mark as stale until refreshed
                }
            }
            catch
            {
                // Skip corrupt cache entries
            }
        }

        ApplyRefreshSettings();
        Settings.SQLExtendedSettings.Changed += OnSettingsChanged;
    }

    private void OnSettingsChanged(object sender, EventArgs e) => ApplyRefreshSettings();

    /// <summary>
    /// Arms (or disarms) the periodic incremental refresh from <c>AutoRefreshIntervalMinutes</c>, and takes a
    /// copy of <c>DetectDdlChanges</c> for the timer thread to read.
    ///
    /// <para>Re-applied on every settings save rather than only at startup, because the dialog does not say
    /// "applies on the next start" for these two - it says "set to 0 to disable", and a disable that needs an
    /// SSMS restart to take effect is the same silence this whole pass is about. An interval of 0 disposes
    /// the timer outright; explicit and connection-triggered refreshes are untouched either way.</para>
    /// </summary>
    private void ApplyRefreshSettings()
    {
        var settings = Settings.SQLExtendedSettings.Current;
        _detectDdlChanges = settings.DetectDdlChanges;

        _periodicRefreshTimer?.Dispose();
        _periodicRefreshTimer = null;

        int minutes = settings.AutoRefreshIntervalMinutes;
        if (minutes <= 0)
            return;

        var period = TimeSpan.FromMinutes(minutes);
        _periodicRefreshTimer = new Timer(OnPeriodicRefresh, null, period, period);
    }

    // --- State ---

    public CacheState GetState(string connectionKey, string database)
    {
        string key = $"{connectionKey}|{database}";
        return _stateMap.TryGetValue(key, out var state) ? state : CacheState.NotLoaded;
    }

    private void SetState(string connectionKey, string database, CacheState state)
    {
        string key = $"{connectionKey}|{database}";
        _stateMap[key] = state;
    }

    public int GetObjectCount(string connectionKey, string database)
    {
        if (_memoryCache.TryGetValue(connectionKey, out var dbs) &&
            dbs.TryGetValue(database, out var data))
            return data.Objects.Count;
        return 0;
    }

    // --- Population ---

    public async Task LoadDatabaseAsync(string connectionString, string database, bool forceFullRefresh = false)
    {
        string connKey = GetConnectionKey(connectionString);
        string effectiveConnStr = ConnectionHelper.GetConnectionStringForDatabase(connectionString, database);

        // Remember the connection string for periodic refresh
        _connectionStrings[connKey + "|" + database] = effectiveConnStr;

        // Check if we already have fresh data (unless forced)
        if (!forceFullRefresh && GetState(connKey, database) == CacheState.Ready)
            return;

        // Captured before the load starts: a clear that lands from here until the publish makes this result older
        // than the clear, and publishing it would serve a database the user just cleared and write it back to
        // SQLite. Captured before SetState(Loading) on purpose, so a clear during the semaphore wait is still seen.
        var generation = CaptureGenerations(connKey, database);

        SetState(connKey, database, CacheState.Loading);

        await _loadSemaphore.WaitAsync();
        try
        {
            var data = await SchemaCacheLoader.LoadFullAsync(effectiveConnStr, database);
            TryPublishDatabase(connKey, database, data, generation, "full");
        }
        catch (Exception ex)
        {
            // The state is all the UI gets — "Error loading schema" in the cache window, "Schema: Error" on
            // the toolbar — and neither can say why. This is the only record of the reason, and for a server
            // that cannot be connected to at all (an Azure database behind an auth mode the harvested
            // connection string cannot express, a firewall, a missing permission) it is the whole diagnosis.
            Diagnostics.SQLExtendedLog.Error("SchemaCache", $"Full load failed for {connKey}/{database}", ex);

            SetState(connKey, database, CacheState.Error);
            CacheRefreshed?.Invoke(this, new CacheRefreshEventArgs(connKey, database, CacheState.Error, 0));
        }
        finally
        {
            _loadSemaphore.Release();
        }
    }

    public async Task IncrementalRefreshAsync(string connectionString, string database)
    {
        string connKey = GetConnectionKey(connectionString);
        string effectiveConnStr = ConnectionHelper.GetConnectionStringForDatabase(connectionString, database);
        string dbKey = $"{connKey}|{database}";

        if (!_lastRefreshMap.TryGetValue(dbKey, out var lastRefresh))
        {
            // No previous refresh — do a full load instead
            await LoadDatabaseAsync(connectionString, database, forceFullRefresh: true);
            return;
        }

        // Same reason as in LoadDatabaseAsync: the column-change fallback below publishes a full load, and a clear
        // that lands while these queries run must win over the schema they return.
        var generation = CaptureGenerations(connKey, database);

        await _loadSemaphore.WaitAsync();
        try
        {
            var modifiedObjects = await Task.Run(() =>
                SchemaCacheLoader.LoadModifiedSince(effectiveConnStr, lastRefresh));

            // Checked before the "nothing modified" return: an ALTER TABLE … ADD COLUMN may leave
            // sys.objects.modify_date untouched, so LoadModifiedSince can hand back nothing to patch while every
            // column set in the database is stale. Returning here would advance the watermark and keep it that way
            // for the rest of the session, which is exactly the "Detect DDL changes" promise being broken.
            if (await Task.Run(() => SchemaCacheLoader.AnyColumnChangedSince(effectiveConnStr, lastRefresh)))
            {
                // Patching the object list cannot refresh columns, indexes or parameters, which all hang off the
                // tables, so the database is re-read in full and published exactly as LoadDatabaseAsync publishes.
                var reloaded = await SchemaCacheLoader.LoadFullAsync(effectiveConnStr, database);
                TryPublishDatabase(connKey, database, reloaded, generation, "column-change");
                return;
            }

            if (modifiedObjects.Count == 0)
                return;

            if (!GenerationIsCurrent(connKey, database, generation))
            {
                Diagnostics.SQLExtendedLog.Info("SchemaCache",
                    $"Discarded the incremental refresh of {connKey}/{database}: the cache was cleared while it ran");
                return;
            }

            // Update in-memory cache. The patch goes onto a copy and the reference is swapped, because readers on
            // other threads enumerate the published list (Search, FindObject, GetObjects) and mutating it in place
            // threw "Collection was modified" out of their enumeration mid-listing. A reader that already took the
            // old reference keeps enumerating a list that no longer changes; the swap itself is atomic.
            if (_memoryCache.TryGetValue(connKey, out var dbs) &&
                dbs.TryGetValue(database, out var data))
            {
                var updated = new List<CachedObject>(data.Objects.Count + modifiedObjects.Count);
                updated.AddRange(data.Objects);

                foreach (var obj in modifiedObjects)
                {
                    obj.ConnectionKey = connKey;
                    obj.DatabaseName = database;

                    // Replace or add the object
                    int existing = updated.FindIndex(o =>
                        o.SchemaName == obj.SchemaName && o.ObjectName == obj.ObjectName);
                    if (existing >= 0)
                        updated[existing] = obj;
                    else
                        updated.Add(obj);
                }

                data.Objects = updated;
            }

            // Advanced only once the patch above actually landed: a failed or discarded refresh has to be retried
            // against the same watermark, not skipped for another interval.
            _lastRefreshMap[dbKey] = DateTime.UtcNow;
            CacheRefreshed?.Invoke(this, new CacheRefreshEventArgs(
                connKey, database, CacheState.Ready, GetObjectCount(connKey, database)));
        }
        catch (Exception ex)
        {
            // Non-critical — the previous load's data stays served — but a refresh that has been failing
            // silently for an hour is why the cache looks stale.
            Diagnostics.SQLExtendedLog.Warning("SchemaCache", $"Incremental refresh failed for {connKey}/{database}", ex);
        }
        finally
        {
            _loadSemaphore.Release();
        }
    }

    /// <summary>
    /// Triggers a full refresh for all known connection+database pairs. Fire-and-forget.
    /// </summary>
    public void RefreshAllAsync()
    {
        foreach (var kvp in _connectionStrings)
        {
            try
            {
                var parts = kvp.Key.Split('|');
                if (parts.Length != 2) continue;
                string database = parts[1];
                string connStr = kvp.Value;
                _ = LoadDatabaseAsync(connStr, database, forceFullRefresh: true);
            }
            catch { }
        }
    }

    public void ClearDatabase(string connectionKey, string database)
    {
        // Bumped before the memory entry goes: a load already in flight compares this after its queries return and
        // discards its result, so a clear can never be undone by a save that was queued before it.
        BumpGeneration(DatabaseKey(connectionKey, database));

        if (_memoryCache.TryGetValue(connectionKey, out var dbs))
            dbs.TryRemove(database, out _);
        _stateMap.TryRemove($"{connectionKey}|{database}", out _);
        _lastRefreshMap.TryRemove($"{connectionKey}|{database}", out _);
        _connectionStrings.TryRemove($"{connectionKey}|{database}", out _);
        _store?.ClearDatabase(connectionKey, database);
    }

    public void ClearAll()
    {
        // The global counter covers any database no map below has listed yet; the per-key ones cover every database
        // these maps do know about, so a load that is mid-query for one of them sees its generation move as well.
        Interlocked.Increment(ref _globalGeneration);

        foreach (var connKvp in _memoryCache)
            foreach (var db in connKvp.Value.Keys)
                BumpGeneration(DatabaseKey(connKvp.Key, db));

        // Databases that never reached memory — mid-load, or loaded and since dropped from it — live in the state
        // map (Loading/Ready/Error) or the refresh map, and a load for one of those is exactly what would resurrect it.
        foreach (var stateKey in _stateMap.Keys)
            BumpGeneration(stateKey);
        foreach (var refreshKey in _lastRefreshMap.Keys)
            BumpGeneration(refreshKey);

        _memoryCache.Clear();
        _stateMap.Clear();
        _lastRefreshMap.Clear();
        _connectionStrings.Clear();
        _store?.ClearAll();

        // Decrypted module text is memoised separately, keyed by object version rather than by database, so
        // clearing the cache has to say so explicitly — otherwise "Clear All Cache" would leave the one kind
        // of definition a user might most want re-read behind.
        ModuleDecryptionService.ClearCache();

        // Same reasoning for the system catalog: it is keyed per server rather than per database,
        // so nothing above touches it — and it memoises servers whose catalog could not be read,
        // which makes this the only way to retry one in the same session.
        SystemCatalogCache.Instance.Clear();

        // And for linked servers, which memoise failures per remote server the same way.
        LinkedServerCache.Instance.Clear();
    }

    // --- Lookups (all from in-memory cache) ---

    public IReadOnlyList<CachedDatabase> GetDatabases(string connectionKey)
    {
        if (!_memoryCache.TryGetValue(connectionKey, out var dbs))
            return Array.Empty<CachedDatabase>();

        return dbs.Keys.Select(name => new CachedDatabase { Name = name }).ToList();
    }

    public IReadOnlyList<CachedObject> GetObjects(string connectionKey, string database, string schema = null, string typeFilter = null)
    {
        var data = GetDatabaseData(connectionKey, database);
        if (data == null) return Array.Empty<CachedObject>();

        IEnumerable<CachedObject> objects = data.Objects;
        if (!string.IsNullOrEmpty(schema))
            objects = objects.Where(o => string.Equals(o.SchemaName, schema, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(typeFilter))
            objects = objects.Where(o => string.Equals(o.ObjectType, typeFilter, StringComparison.OrdinalIgnoreCase));

        return objects.ToList();
    }

    public CachedObject FindObject(string connectionKey, string database, string schema, string name)
    {
        var data = GetDatabaseData(connectionKey, database);
        if (data == null) return null;

        if (!string.IsNullOrEmpty(schema))
        {
            return data.Objects.FirstOrDefault(o =>
                string.Equals(o.SchemaName, schema, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(o.ObjectName, name, StringComparison.OrdinalIgnoreCase));
        }

        // No schema specified — prefer dbo, then first match
        return data.Objects.FirstOrDefault(o =>
                string.Equals(o.ObjectName, name, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(o.SchemaName, "dbo", StringComparison.OrdinalIgnoreCase))
            ?? data.Objects.FirstOrDefault(o =>
                string.Equals(o.ObjectName, name, StringComparison.OrdinalIgnoreCase));
    }

    public (string Database, string Schema, string Name)? ResolveSynonym(string connectionKey, string database, string schema, string name)
    {
        var obj = FindObject(connectionKey, database, schema, name);
        if (obj?.ObjectType?.Trim() != "SN")
            return null;
        var target = SynonymTarget.Parse(obj.BaseObjectName);
        if (target == null || target.Server != null)
            return null;
        return (target.Database ?? database, target.Schema ?? "dbo", target.Name);
    }

    // Columns, indexes and parameters follow a synonym to its target when the name has none of its own: "FROM dbo.Syn s
    // WHERE s." should list the base table's columns, and "EXEC dbo.SynProc" its parameters. A synonym cannot point at
    // another synonym, so one hop is all there is. A target in a database not yet cached just yields nothing.
    public IReadOnlyList<CachedColumn> GetColumns(string connectionKey, string database, string schema, string tableName)
    {
        var columns = GetOwnColumns(connectionKey, database, schema, tableName);
        return columns.Count == 0 && ResolveSynonym(connectionKey, database, schema, tableName) is { } t
            ? GetOwnColumns(connectionKey, t.Database, t.Schema, t.Name)
            : columns;
    }

    private IReadOnlyList<CachedColumn> GetOwnColumns(string connectionKey, string database, string schema, string tableName)
    {
        var data = GetDatabaseData(connectionKey, database);
        if (data == null) return Array.Empty<CachedColumn>();

        return data.Columns.Where(c =>
            string.Equals(c.SchemaName, schema, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.TableName, tableName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(c => c.Ordinal)
            .ToList();
    }

    public IReadOnlyList<CachedIndex> GetIndexes(string connectionKey, string database, string schema, string tableName)
    {
        var indexes = GetOwnIndexes(connectionKey, database, schema, tableName);
        return indexes.Count == 0 && ResolveSynonym(connectionKey, database, schema, tableName) is { } t
            ? GetOwnIndexes(connectionKey, t.Database, t.Schema, t.Name)
            : indexes;
    }

    private IReadOnlyList<CachedIndex> GetOwnIndexes(string connectionKey, string database, string schema, string tableName)
    {
        var data = GetDatabaseData(connectionKey, database);
        if (data == null) return Array.Empty<CachedIndex>();

        return data.Indexes.Where(i =>
            string.Equals(i.SchemaName, schema, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(i.TableName, tableName, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public IReadOnlyList<CachedForeignKey> GetForeignKeys(string connectionKey, string database, string schema, string tableName)
    {
        var data = GetDatabaseData(connectionKey, database);
        if (data == null) return Array.Empty<CachedForeignKey>();

        return data.ForeignKeys.Where(fk =>
            string.Equals(fk.SchemaName, schema, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(fk.TableName, tableName, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public IReadOnlyList<CachedForeignKey> GetReferencingForeignKeys(string connectionKey, string database, string schema, string tableName)
    {
        var data = GetDatabaseData(connectionKey, database);
        if (data == null) return Array.Empty<CachedForeignKey>();

        // Schema is only compared when both sides name one. A parsed reference usually omits it, and
        // requiring a match there would drop every incoming key for a table written unqualified - which
        // on screen is a table that simply has no relationships rather than a lookup that did not apply.
        return data.ForeignKeys.Where(fk =>
            string.Equals(fk.ReferencedTable, tableName, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrEmpty(schema) || string.IsNullOrEmpty(fk.ReferencedSchema) ||
             string.Equals(fk.ReferencedSchema, schema, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    public IReadOnlyList<CachedParameter> GetParameters(string connectionKey, string database, string schema, string objectName)
    {
        var parameters = GetOwnParameters(connectionKey, database, schema, objectName);
        return parameters.Count == 0 && ResolveSynonym(connectionKey, database, schema, objectName) is { } t
            ? GetOwnParameters(connectionKey, t.Database, t.Schema, t.Name)
            : parameters;
    }

    private IReadOnlyList<CachedParameter> GetOwnParameters(string connectionKey, string database, string schema, string objectName)
    {
        var data = GetDatabaseData(connectionKey, database);
        if (data == null) return Array.Empty<CachedParameter>();

        return data.Parameters.Where(p =>
            string.Equals(p.SchemaName, schema, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(p.ObjectName, objectName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p.Ordinal)
            .ToList();
    }

    // --- Search ---

    public IReadOnlyList<SearchResult> Search(string connectionKey, string database, string searchTerm, SearchOptions options = null)
    {
        options ??= new SearchOptions();
        var results = new List<SearchResult>();

        // The cap bounds OBJECTS, not rows. The result view draws one row per object and renders that object's other
        // hits as "+N more", so counting rows let one wide table whose 40 columns match the term spend the whole
        // per-database budget and hide every other table behind a single "+39 more" row.
        var objects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // A row per matching column, but only this many per object: the object's row shows the rest as "+N more"
        // anyway, and a table with hundreds of matching columns must not fill memory with rows nothing renders.
        const int maxColumnHitsPerObject = 25;
        var columnHitsByObject = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        // In-memory search for object names (case-insensitive substring, or whole word)
        var data = GetDatabaseData(connectionKey, database);
        if (data != null)
        {
            // Parse comma-separated type filter once
            HashSet<string> typeFilters = null;
            if (!string.IsNullOrEmpty(options.TypeFilter))
            {
                typeFilters = new HashSet<string>(
                    options.TypeFilter.Split(','),
                    StringComparer.OrdinalIgnoreCase);
            }

            if (options.SearchObjectNames)
            {
                foreach (var obj in data.Objects)
                {
                    if (!SearchTextMatcher.Matches(obj.ObjectName, searchTerm, options.WholeWord, options.Wildcard))
                        continue;

                    if (typeFilters != null && !typeFilters.Contains(obj.ObjectType))
                        continue;

                    results.Add(new SearchResult
                    {
                        SchemaName = obj.SchemaName,
                        ObjectName = obj.ObjectName,
                        ObjectType = obj.ObjectType,
                        MatchLocation = "ObjectName",
                        MatchDetail = obj.ObjectName
                    });
                    objects.Add(SearchObjectKey(obj.SchemaName, obj.ObjectName));

                    // The budget is spent, so the definition pass does not run either: it would only add objects
                    // the cap exists to bound.
                    if (objects.Count >= options.MaxResults) return results;
                }
            }

            if (options.SearchColumnNames)
            {
                // Parent object types - for the type filter and for the "COLUMN · VIEW" label. Built on the first
                // matching column rather than up front, so a search that matches no column pays nothing for it.
                Dictionary<(string schema, string name), string> objectTypes = null;

                foreach (var col in data.Columns)
                {
                    if (!SearchTextMatcher.Matches(col.ColumnName, searchTerm, options.WholeWord, options.Wildcard))
                        continue;

                    if (objectTypes == null)
                    {
                        objectTypes = new Dictionary<(string, string), string>(data.Objects.Count, EqualityComparer<(string, string)>.Default);
                        foreach (var obj in data.Objects)
                            objectTypes[(obj.SchemaName, obj.ObjectName)] = obj.ObjectType;
                    }

                    objectTypes.TryGetValue((col.SchemaName, col.TableName), out var parentType);
                    if (typeFilters != null && parentType != null && !typeFilters.Contains(parentType))
                        continue;

                    string objectKey = SearchObjectKey(col.SchemaName, col.TableName);
                    bool knownObject = objects.Contains(objectKey);

                    // A column of an object already listed joins that object's row; a column of a new object is the
                    // row itself, so it is the one the budget must have room for.
                    if (!knownObject && objects.Count >= options.MaxResults) return results;
                    if (columnHitsByObject.TryGetValue(objectKey, out int hits) && hits >= maxColumnHitsPerObject) continue;

                    columnHitsByObject[objectKey] = hits + 1;
                    objects.Add(objectKey);
                    results.Add(new SearchResult
                    {
                        SchemaName = col.SchemaName,
                        ObjectName = col.TableName,
                        ObjectType = "Column",
                        MatchLocation = "ColumnName",
                        MatchDetail = col.ColumnName,
                        ParentObjectType = parentType
                    });
                }
            }
        }

        // For definition search, delegate to SQLite (has the full text indexed)
        if (options.SearchDefinitions && _store != null)
        {
            try
            {
                var storeResults = _store.Search(connectionKey, database, searchTerm, new SearchOptions
                {
                    SearchObjectNames = false,
                    SearchColumnNames = false,
                    SearchDefinitions = true,
                    TypeFilter = options.TypeFilter,
                    WholeWord = options.WholeWord,
                    Wildcard = options.Wildcard,
                    ExcludeNameMatchesFromDefinitions = options.SearchObjectNames,
                    // The full budget, not options.MaxResults - results.Count: `results` now carries up to 25 rows per
                    // object, so that subtraction measured rows against an object budget and a wide table could drive
                    // it to zero or below — which returned no definitions at all.
                    MaxResults = options.MaxResults
                });
                results.AddRange(storeResults);
            }
            catch
            {
                // SQLite search failure is non-critical
            }
        }

        return results;
    }

    /// <summary>
    /// The key the in-memory passes de-duplicate objects by: schema and object name, as the result view groups
    /// them. "\0" cannot appear in a T-SQL identifier, so no pair of names can collide across the separator.
    /// </summary>
    private static string SearchObjectKey(string schema, string name) => (schema ?? "") + "\0" + (name ?? "");

    // --- Connection key helpers ---

    public string GetConnectionKey(string connectionString)
    {
        try
        {
            var builder = new SqlConnectionStringBuilder(connectionString);
            return builder.DataSource?.ToLowerInvariant() ?? "unknown";
        }
        catch
        {
            return "unknown";
        }
    }

    /// <summary>
    /// Returns all known connection keys and their associated connection strings.
    /// Used by ObjectExplorerHelper to enumerate cached servers.
    /// </summary>
    public List<(string ConnectionKey, string ConnectionString)> GetKnownConnectionKeys()
    {
        var result = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var kvp in _connectionStrings)
        {
            // Keys are "connKey|database", extract the connKey part
            string key = kvp.Key;
            int pipe = key.IndexOf('|');
            string connKey = pipe >= 0 ? key.Substring(0, pipe) : key;

            if (seen.Add(connKey))
                result.Add((connKey, kvp.Value));
        }

        return result;
    }

    /// <summary>
    /// Returns a snapshot of every database currently held in the cache, grouped (by the caller)
    /// per server. Unions the in-memory store (authoritative for what's actually cached, including
    /// data hydrated from SQLite at startup) with the state map (which also tracks databases that
    /// are mid-load or errored before any objects land in memory).
    /// </summary>
    public IReadOnlyList<CacheSnapshotEntry> GetCacheSnapshot()
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // "connKey|db"

        foreach (var connKvp in _memoryCache)
            foreach (var db in connKvp.Value.Keys)
                keys.Add($"{connKvp.Key}|{db}");

        foreach (var stateKey in _stateMap.Keys)
            keys.Add(stateKey);

        var result = new List<CacheSnapshotEntry>(keys.Count);
        foreach (var key in keys)
        {
            int pipe = key.IndexOf('|');
            if (pipe <= 0 || pipe == key.Length - 1) continue;

            string connKey = key.Substring(0, pipe);
            string database = key.Substring(pipe + 1);

            var objects = GetObjects(connKey, database);

            result.Add(new CacheSnapshotEntry
            {
                ConnectionKey = connKey,
                Database = database,
                State = GetState(connKey, database),
                ObjectCount = objects.Count,
                ObjectTypeCounts = BuildTypeCounts(objects),
                LastRefreshUtc = _lastRefreshMap.TryGetValue(key, out var t) ? t : (DateTime?)null,
                ConnectionString = _connectionStrings.TryGetValue(key, out var cs) ? cs : null
            });
        }

        return result;
    }

    // Maps sys.objects type codes to display categories, in the order they should appear.
    private static readonly (string Label, string[] Types)[] _typeGroups =
    {
        ("Tables", new[] { "U" }),
        ("Views", new[] { "V" }),
        ("Procedures", new[] { "P" }),
        ("Functions", new[] { "FN", "IF", "TF" }),
        ("Synonyms", new[] { "SN" }),
        ("Table types", new[] { "TT" }),
    };

    private static IReadOnlyList<ObjectTypeCount> BuildTypeCounts(IReadOnlyList<CachedObject> objects)
    {
        if (objects == null || objects.Count == 0)
            return Array.Empty<ObjectTypeCount>();

        var byType = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var obj in objects)
        {
            string type = obj.ObjectType?.Trim() ?? "";
            byType.TryGetValue(type, out int n);
            byType[type] = n + 1;
        }

        var result = new List<ObjectTypeCount>();
        var accounted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (label, types) in _typeGroups)
        {
            int count = 0;
            foreach (var t in types)
            {
                if (byType.TryGetValue(t, out int n)) count += n;
                accounted.Add(t);
            }
            if (count > 0)
                result.Add(new ObjectTypeCount { Label = label, Count = count });
        }

        // Anything not in a known group (defensive — keeps the breakdown total honest).
        int other = byType.Where(kv => !accounted.Contains(kv.Key)).Sum(kv => kv.Value);
        if (other > 0)
            result.Add(new ObjectTypeCount { Label = "Other", Count = other });

        return result;
    }

    // --- Private helpers ---

    /// <summary>"connKey|db" — the key the state map and the generation counters share.</summary>
    private static string DatabaseKey(string connectionKey, string database) => $"{connectionKey}|{database}";

    /// <summary>
    /// Marks every load captured under <paramref name="databaseKey"/> as older than the clear that just happened.
    /// Incremented rather than removed: a load that captured the previous value has to be able to see it move.
    /// </summary>
    private void BumpGeneration(string databaseKey) => _generations.AddOrUpdate(databaseKey, 1, (_, generation) => generation + 1);

    /// <summary>
    /// The counters a load has to match when its queries return. <c>Key</c> is what <see cref="ClearDatabase"/> bumps;
    /// <c>Global</c> is what <see cref="ClearAll"/> bumps, so a clear beats a load whose per-key counter it never saw.
    /// </summary>
    private (int Key, int Global) CaptureGenerations(string connectionKey, string database)
        => (_generations.TryGetValue(DatabaseKey(connectionKey, database), out int key) ? key : 0, Volatile.Read(ref _globalGeneration));

    private bool GenerationIsCurrent(string connectionKey, string database, (int Key, int Global) captured)
        => (_generations.TryGetValue(DatabaseKey(connectionKey, database), out int key) ? key : 0) == captured.Key
            && Volatile.Read(ref _globalGeneration) == captured.Global;

    /// <summary>
    /// Publishes a database that has just been loaded: stamps the connection onto its objects, marks it Ready,
    /// advances the refresh watermark, persists it and raises <see cref="CacheRefreshed"/>. Shared by the full load
    /// and by the incremental refresh's column-change fallback, so both publish identically.
    ///
    /// <para>Returns false, and publishes nothing, when a clear moved the generation while the load ran: the result
    /// is older than the clear and must be neither served from memory nor written back to SQLite.</para>
    /// </summary>
    private bool TryPublishDatabase(string connectionKey, string database, DatabaseCacheData data, (int Key, int Global) generation, string source)
    {
        if (!GenerationIsCurrent(connectionKey, database, generation))
        {
            // The clear removed the state entry; this only drops a Loading marker that this load re-added after the
            // clear ran, which would otherwise leave the database reading "Loading" for the rest of the session.
            _stateMap.TryRemove(DatabaseKey(connectionKey, database), out _);
            Diagnostics.SQLExtendedLog.Info("SchemaCache",
                $"Discarded the {source} load of {connectionKey}/{database}: the cache was cleared while it ran");
            return false;
        }

        // Stamp connection/database info on all objects
        StampCacheData(connectionKey, database, data);

        SetState(connectionKey, database, CacheState.Ready);
        _lastRefreshMap[DatabaseKey(connectionKey, database)] = DateTime.UtcNow;

        // Persist to SQLite (fire-and-forget on background thread). The generation is re-checked inside the task as
        // well: it can start after a clear that landed between the check above and this line, and a save running
        // after a clear is exactly the resurrection the counter exists to stop.
        _ = Task.Run(() =>
        {
            try
            {
                if (GenerationIsCurrent(connectionKey, database, generation))
                    _store?.SaveDatabase(connectionKey, database, data);
                else
                    Diagnostics.SQLExtendedLog.Info("SchemaCache", $"Skipped saving {connectionKey}/{database}: the cache was cleared while the load ran");
            }
            catch { /* SQLite write failure is non-critical */ }
        });

        CacheRefreshed?.Invoke(this, new CacheRefreshEventArgs(connectionKey, database, CacheState.Ready, data.Objects.Count));
        return true;
    }

    private DatabaseCacheData GetDatabaseData(string connectionKey, string database)
    {
        if (_memoryCache.TryGetValue(connectionKey, out var dbs) &&
            dbs.TryGetValue(database, out var data))
            return data;
        return null;
    }

    private void StampCacheData(string connectionKey, string database, DatabaseCacheData data)
    {
        foreach (var obj in data.Objects)
        {
            obj.ConnectionKey = connectionKey;
            obj.DatabaseName = database;
        }

        var dbs = _memoryCache.GetOrAdd(connectionKey, _ => new ConcurrentDictionary<string, DatabaseCacheData>(StringComparer.OrdinalIgnoreCase));
        dbs[database] = data;
    }

    private void OnPeriodicRefresh(object state)
    {
        // "Detect DDL changes ... and auto-refresh affected objects" is exactly what an incremental refresh
        // is - LoadModifiedSince against modify_date - so off, there is nothing for this tick to do. The
        // timer is left running: the setting can be turned back on without an SSMS restart.
        if (!_detectDdlChanges)
            return;

        foreach (var kvp in _connectionStrings)
        {
            try
            {
                var parts = kvp.Key.Split('|');
                if (parts.Length != 2) continue;
                string connKey = parts[0];
                string database = parts[1];
                string connStr = kvp.Value;

                if (GetState(connKey, database) == CacheState.Ready)
                {
                    // Fire-and-forget incremental refresh
                    _ = IncrementalRefreshAsync(connStr, database);
                }
            }
            catch
            {
                // Periodic refresh failure is non-critical
            }
        }
    }

    public void Dispose()
    {
        Settings.SQLExtendedSettings.Changed -= OnSettingsChanged;
        _periodicRefreshTimer?.Dispose();
        _store?.Dispose();
    }
}
