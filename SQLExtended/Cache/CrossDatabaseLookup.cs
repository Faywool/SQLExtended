using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Microsoft.Data.SqlClient;
using SQLExtended.Cache.Models;

namespace SQLExtended.Cache;

/// <summary>
/// Answers the current keystroke's cross-database question — <c>SELECT * FROM OtherDb.dbo.Or</c>,
/// <c>FROM OtherDb.</c>, <c>SELECT o. FROM OtherDb.dbo.Orders o</c> — without waiting for the whole of OtherDb
/// to be cached.
///
/// <para>The alternative was to wait for <c>SchemaCache.LoadDatabaseAsync</c>. That load reads every object,
/// every column, every index and every foreign key in the database: on a real database it takes seconds, which
/// is not a keystroke, and the completion that started it would have returned an empty list for the one context
/// the user had just asked about. So the load is started as before (the caller does it) and the keystroke is
/// answered by a read scoped to the database, schema or table actually being completed. This class deliberately
/// does not put its answer into the schema cache: a partial load would make the cache look complete while it was
/// not.</para>
///
/// <para>Each answer is memoised, successes for a minute and failures for two. Completion asks on every
/// keystroke, so without the first a slow instance stacks a query per character, and without the second a
/// database this login cannot open pays the command timeout per character for an answer that will not change.
/// The memo belongs to the session; <c>SchemaCache.ClearAll</c> is not needed for it to expire.</para>
/// </summary>
internal static class CrossDatabaseLookup
{
    /// <summary>
    /// Long enough for a first connection on a cold pool, short enough that a completion against a database
    /// this login cannot read does not freeze the list. The failure memo is what keeps that to once per database.
    /// </summary>
    private const int CommandTimeoutSeconds = 3;

    /// <summary>Memo-key part for "every schema of the database". A schema name cannot contain NUL, so no real schema collides with it.</summary>
    private const string AllSchemasQualifier = "\0all";

    private static readonly TimeSpan SuccessTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan FailureTtl = TimeSpan.FromSeconds(120);

    private static readonly ConcurrentDictionary<string, (DateTime FetchedAt, IReadOnlyList<string> Value, bool Failed)> _schemas =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, (DateTime FetchedAt, IReadOnlyList<CachedObject> Value, bool Failed)> _objects =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, (DateTime FetchedAt, IReadOnlyList<CachedColumn> Value, bool Failed)> _columns =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The schemas of <paramref name="database"/> that own at least one user object, or null when the read
    /// failed (which the caller treats as "nothing to add", exactly like a failed cache load).
    /// </summary>
    public static IReadOnlyList<string> GetSchemas(string connectionString, string database)
    {
        if (string.IsNullOrEmpty(connectionString) || string.IsNullOrEmpty(database))
            return null;

        string key = Key(connectionString, database, null);
        if (TryGetMemo(_schemas, key, out var cached))
            return cached;

        var rows = Read(connectionString, database, CrossDatabaseSql.Schemas, schema: null, table: null,
            reader => reader.GetString(0), $"the schemas of [{database}]");
        _schemas[key] = (DateTime.UtcNow, (IReadOnlyList<string>)rows ?? Array.Empty<string>(), rows == null);
        return rows;
    }

    /// <summary>
    /// The user tables, views and synonyms of every schema in <paramref name="database"/>, or null when the read
    /// failed. This is the read behind <c>OtherDb.</c>: a bare database qualifier names no schema, and a table
    /// outside <c>dbo</c> is as valid a completion as one inside it.
    /// </summary>
    public static IReadOnlyList<CachedObject> GetObjects(string connectionString, string database) =>
        GetObjects(connectionString, database, schema: null);

    /// <summary>
    /// The user tables, views and synonyms of one schema in <paramref name="database"/> — or of every schema when
    /// <paramref name="schema"/> is null or empty — or null when the read failed.
    /// </summary>
    public static IReadOnlyList<CachedObject> GetObjects(string connectionString, string database, string schema)
    {
        if (string.IsNullOrEmpty(connectionString) || string.IsNullOrEmpty(database))
            return null;

        // A sentinel rather than null in the key, because GetSchemas already uses the bare "<server>|<db>|" form
        // and a schema actually named after a separator character cannot collide with this one.
        bool allSchemas = string.IsNullOrEmpty(schema);
        string qualifier = allSchemas ? AllSchemasQualifier : schema;
        string key = Key(connectionString, database, qualifier);
        if (TryGetMemo(_objects, key, out var cached))
            return cached;

        var rows = Read(connectionString, database, allSchemas ? CrossDatabaseSql.DatabaseObjects : CrossDatabaseSql.Objects,
            allSchemas ? null : schema, table: null,
            reader => new CachedObject
            {
                DatabaseName = database,
                SchemaName = reader.GetString(0),
                ObjectName = reader.GetString(1),
                ObjectType = reader.GetString(2).Trim(),
                RowCount = reader.IsDBNull(3) ? 0 : Convert.ToInt64(reader.GetValue(3))
            }, allSchemas ? $"the objects of [{database}]" : $"the objects of [{database}].{schema}");
        _objects[key] = (DateTime.UtcNow, (IReadOnlyList<CachedObject>)rows ?? Array.Empty<CachedObject>(), rows == null);
        return rows;
    }

    /// <summary>
    /// The columns of one table or view in <paramref name="database"/>, or null when the read failed. No primary
    /// or foreign key flags: those need two more statements, and the load that was just started fills them in.
    /// </summary>
    public static IReadOnlyList<CachedColumn> GetColumns(string connectionString, string database, string schema, string table)
    {
        if (string.IsNullOrEmpty(connectionString) || string.IsNullOrEmpty(database) ||
            string.IsNullOrEmpty(schema) || string.IsNullOrEmpty(table))
            return null;

        string key = Key(connectionString, database, $"{schema}.{table}");
        if (TryGetMemo(_columns, key, out var cached))
            return cached;

        var rows = Read(connectionString, database, CrossDatabaseSql.Columns, schema, table,
            reader => new CachedColumn
            {
                SchemaName = schema,
                TableName = table,
                ColumnName = reader.GetString(0),
                Ordinal = reader.GetInt32(1),
                DataType = SchemaCacheLoader.FormatDataType(reader.GetString(2), reader.GetInt16(3), reader.GetByte(4), reader.GetByte(5)),
                IsNullable = reader.GetBoolean(6),
                IsIdentity = reader.GetBoolean(7),
                IsComputed = reader.GetBoolean(8),
                DefaultDefinition = reader.IsDBNull(9) ? null : reader.GetString(9)
            }, $"the columns of [{database}].{schema}.{table}");
        _columns[key] = (DateTime.UtcNow, (IReadOnlyList<CachedColumn>)rows ?? Array.Empty<CachedColumn>(), rows == null);
        return rows;
    }

    private static List<T> Read<T>(
        string connectionString, string database, string sql, string schema, string table, Func<SqlDataReader, T> map, string what)
    {
        var rows = new List<T>();
        try
        {
            // The database is the one thing this read changes about the harvested connection string, and the
            // factory is the only place allowed to open one (an Entra connection carries a token, not a password).
            using var conn = SqlConnectionFactory.Create(ConnectionHelper.GetConnectionStringForDatabase(connectionString, database));
            conn.Open();

            using var cmd = new SqlCommand(sql, conn) { CommandTimeout = CommandTimeoutSeconds };
            if (schema != null)
                cmd.Parameters.AddWithValue("@schema", schema);
            if (table != null)
                cmd.Parameters.AddWithValue("@table", table);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                rows.Add(map(reader));
            return rows;
        }
        catch (Exception ex)
        {
            // A database that is offline, detached, or closed to this login: the list stays empty, which is what
            // it did before this read existed, but the reason is in the log instead of nowhere. Never rethrown —
            // a failed direct read must not cost the completion list its other contexts.
            Diagnostics.SQLExtendedLog.Warning("SchemaCache", $"Cross-database read of {what} failed", ex);
            return null;
        }
    }

    /// <summary>
    /// Keyed the way the schema cache keys its own data — server, database, then what was asked for — so two
    /// query windows on different servers cannot share one database's answer.
    /// </summary>
    private static string Key(string connectionString, string database, string qualifier) =>
        $"{SchemaCache.Instance.GetConnectionKey(connectionString)}|{database}|{qualifier}";

    private static bool TryGetMemo<T>(ConcurrentDictionary<string, (DateTime FetchedAt, IReadOnlyList<T> Value, bool Failed)> memo, string key, out IReadOnlyList<T> value)
    {
        value = null;
        if (!memo.TryGetValue(key, out var entry))
            return false;

        var ttl = entry.Failed ? FailureTtl : SuccessTtl;
        if (DateTime.UtcNow - entry.FetchedAt > ttl)
            return false;

        value = entry.Value;
        return true;
    }
}