using System;
using System.Collections.Generic;
using System.Text;
using Microsoft.SqlServer.Management.Common;
using Microsoft.SqlServer.Management.Smo;
using SQLExtended.Diagnostics;

namespace SQLExtended.SchemaDetails;

/// <summary>
/// The full CREATE script for a table: columns with their defaults and identity, the primary key, every
/// index, every foreign key, check constraints and the column and table descriptions.
///
/// It is SMO rather than string-building on purpose. The hand-built script in
/// <see cref="SchemaQueryService"/> covers what completion and the hover need, and it cannot be allowed to
/// grow into a second, subtly different scripter; "create exactly this table again" is the one question
/// where a missing check constraint or a filtered index is not cosmetic. SMO already answers it for the
/// folder export (<c>Export/SchemaExportService.cs</c>), so this is that same <see cref="Scripter"/> with
/// the options that matter for a single table.
/// </summary>
internal static class TableScriptService
{
    /// <summary>
    /// Scripts the table, or returns null when it is not one — the caller falls back to the lighter
    /// script the Schema Viewer has always shown.
    /// </summary>
    public static string ScriptCreate(string connectionString, string database, string schema, string table)
    {
        if (string.IsNullOrWhiteSpace(connectionString) || string.IsNullOrWhiteSpace(table)) return null;

        Server server = null;

        try
        {
            server = new Server(new ServerConnection { ConnectionString = connectionString });
            Database db = ResolveDatabase(server, database);
            if (db == null) return null;

            Table tableObject = string.IsNullOrEmpty(schema)
                ? db.Tables[table]
                : db.Tables[table, schema];

            if (tableObject == null) return null;

            // The child collections the script needs — indexes, foreign keys, checks, extended properties —
            // are loaded lazily one property at a time unless prefetched. With PrefetchObjects left on, SMO
            // re-runs its own prefetch on every Script() call; off, the few collections that are actually
            // scripted are read straight from the object we already hold.
            var scripter = new Scripter(server)
            {
                Options = new ScriptingOptions
                {
                    ScriptDrops = false,
                    WithDependencies = false,
                    Indexes = true,
                    DriAll = true,
                    Triggers = true,
                    ExtendedProperties = true,
                    SchemaQualify = true,
                    SchemaQualifyForeignKeysReferences = true,
                    IncludeHeaders = false,
                    IncludeIfNotExists = false,
                    IncludeDatabaseContext = false,
                    Permissions = false,
                    NoCollation = false,
                    ScriptBatchTerminator = true,
                },
                PrefetchObjects = false,
            };

            var sb = new StringBuilder();
            foreach (string statement in scripter.Script(new SqlSmoObject[] { tableObject }))
            {
                string text = (statement ?? "").Trim();
                if (text.Length == 0) continue;

                sb.AppendLine(text);
                sb.AppendLine("GO");
            }

            return sb.Length == 0 ? null : sb.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            SQLExtendedLog.Warning("SchemaDetails", $"Could not script {database}.{schema}.{table} with SMO", ex);
            return null;
        }
        finally
        {
            // SMO keeps its own pooled connection open on the Server object. The viewer runs this once per
            // table selected, and a connection nobody closes is what fills the pool after an afternoon.
            try
            {
                // Server is not IDisposable in this SMO build; disconnecting its connection is what releases
                // the pooled connection it opened.
                server?.ConnectionContext?.Disconnect();
            }
            catch
            {
                // A failed disconnect is not worth replacing the answer that was already computed.
            }
        }
    }

    /// <summary>
    /// The database the name points at, else the one the connection is on. A name that does not resolve is
    /// left to the caller's fallback rather than being reported: the viewer has other ways to draw the
    /// object, and a script that silently comes from the wrong database would be worse than none.
    /// </summary>
    private static Database ResolveDatabase(Server server, string database)
    {
        if (!string.IsNullOrEmpty(database) && server.Databases.Contains(database)) return server.Databases[database];
        if (!string.IsNullOrEmpty(server.ConnectionContext.DatabaseName)) return server.Databases[server.ConnectionContext.DatabaseName];
        return null;
    }
}