using System;
using System.Collections.Generic;
using System.Linq;
using SQLExtended.Cache;
using SQLExtended.Diagnostics;

namespace SQLExtended.SchemaDetails;

/// <summary>One column as the Summary tab shows it: the type it is declared with, and what keys and indexes it takes part in.</summary>
internal sealed class TableColumnDetail
{
    public string Name { get; set; }
    public string DataType { get; set; }
    public bool IsNullable { get; set; }
    public bool IsPrimaryKey { get; set; }
    public bool IsForeignKey { get; set; }
    public string Description { get; set; }
    public List<TableIndexBadge> Indexes { get; } = new();
}

/// <summary>
/// One index a column takes part in. <see cref="Kind"/> is what the badge says (PK / UQ / CI / NCI) and
/// <see cref="ColumnCount"/> is the number of key columns, which is how a composite index is told apart
/// from a single-column one at a glance.
/// </summary>
internal sealed class TableIndexBadge
{
    public string Name { get; set; }
    public string Kind { get; set; }
    public int ColumnCount { get; set; }
    public string Columns { get; set; }
}

/// <summary>A table's shape, for the Schema Viewer's Summary tab.</summary>
internal sealed class TableDetails
{
    public string Database { get; set; }
    public string Schema { get; set; }
    public string Name { get; set; }
    public string Description { get; set; }
    public List<TableColumnDetail> Columns { get; set; } = new();
}

/// <summary>
/// Reads what the Summary tab needs in one round trip: the columns with their descriptions, then the
/// primary and foreign keys, then every index each column appears in.
///
/// It is deliberately not built on the schema cache: the cache holds one database's objects and is only
/// populated after a completion or an explicit load, while this dialog is opened from the cursor and has
/// to answer for whichever database the query names — including the cross-database case, where the object
/// lives somewhere the cache has never loaded.
/// </summary>
internal static class TableDetailsService
{
    /// <summary>
    /// Loads the table's details, or null when the object is not a table (the Summary tab is for tables).
    /// The name may carry a database and a schema, both optional.
    /// </summary>
    public static TableDetails Load(string connectionString, string database, string schema, string table)
    {
        if (string.IsNullOrWhiteSpace(connectionString) || string.IsNullOrWhiteSpace(table)) return null;

        try
        {
            string qualifiedName = Qualify(database, schema, table);

            // The catalog views below are the *current* database's: OBJECT_ID resolves a three-part name
            // against the named database, so leaving the connection on the query window's database would
            // read this database's sys.columns for another database's object_id — either nothing, or a
            // different table that happens to hold the same id. Switching the connection is the same move
            // CrossDatabaseLookup makes.
            if (!string.IsNullOrEmpty(database))
                connectionString = ConnectionHelper.GetConnectionStringForDatabase(connectionString, database);

            using var conn = SqlConnectionFactory.Create(connectionString);
            conn.Open();

            using var command = conn.CreateCommand();
            command.CommandText = @"
SET NOCOUNT ON;

SELECT c.column_id, c.name, ty.name, c.max_length, c.precision, c.scale, c.is_nullable,
       CONVERT(nvarchar(max), ep.value) AS description
FROM sys.columns c
JOIN sys.types ty ON ty.user_type_id = c.user_type_id
LEFT JOIN sys.extended_properties ep
       ON ep.class = 1 AND ep.major_id = c.object_id AND ep.minor_id = c.column_id AND ep.name = 'MS_Description'
WHERE c.object_id = OBJECT_ID(@object)
ORDER BY c.column_id;

SELECT ic.column_id, i.is_primary_key
FROM sys.index_columns ic
JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id
WHERE ic.object_id = OBJECT_ID(@object) AND ic.is_included_column = 0 AND i.is_primary_key = 1
GROUP BY ic.column_id, i.is_primary_key;

SELECT fkc.parent_column_id
FROM sys.foreign_key_columns fkc
WHERE fkc.parent_object_id = OBJECT_ID(@object)
GROUP BY fkc.parent_column_id;

SELECT i.name, i.type_desc, i.is_primary_key, i.is_unique_constraint, i.is_unique, ic.column_id, ic.key_ordinal
FROM sys.indexes i
JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
WHERE i.object_id = OBJECT_ID(@object) AND i.type > 0 AND ic.is_included_column = 0 AND ic.key_ordinal > 0
ORDER BY i.index_id, ic.key_ordinal;

SELECT CONVERT(nvarchar(max), ep.value)
FROM sys.extended_properties ep
WHERE ep.class = 1 AND ep.major_id = OBJECT_ID(@object) AND ep.minor_id = 0 AND ep.name = 'MS_Description';
";
            command.Parameters.AddWithValue("@object", qualifiedName);

            using var reader = command.ExecuteReader();

            var columns = new List<TableColumnDetail>();
            var byId = new Dictionary<int, TableColumnDetail>();

            while (reader.Read())
            {
                var column = new TableColumnDetail
                {
                    Name = reader.GetString(1),
                    DataType = SchemaQueryService.FormatDataType(reader.GetString(2), reader.GetInt16(3), reader.GetByte(4), reader.GetByte(5)),
                    IsNullable = reader.GetBoolean(6),
                    Description = reader.IsDBNull(7) ? null : reader.GetString(7),
                };

                columns.Add(column);
                byId[reader.GetInt32(0)] = column;
            }

            if (columns.Count == 0) return null;   // not an object with columns: a module, or no such table

            if (reader.NextResult())
            {
                while (reader.Read())
                    if (byId.TryGetValue(reader.GetInt32(0), out var column)) column.IsPrimaryKey = true;
            }

            if (reader.NextResult())
            {
                while (reader.Read())
                    if (byId.TryGetValue(reader.GetInt32(0), out var column)) column.IsForeignKey = true;
            }

            // Every index is collected whole before the badges are handed out: a badge says how many key
            // columns the index has, which is only known after its last row has been read.
            if (reader.NextResult())
            {
                var order = new List<IndexAccumulator>();
                var byName = new Dictionary<string, IndexAccumulator>(StringComparer.OrdinalIgnoreCase);

                while (reader.Read())
                {
                    string name = reader.GetString(0);
                    if (!byName.TryGetValue(name, out var accumulator))
                    {
                        accumulator = new IndexAccumulator
                        {
                            Name = name,
                            Kind = BadgeKind(reader.GetString(1), reader.GetBoolean(2), reader.GetBoolean(3), reader.GetBoolean(4)),
                        };
                        byName[name] = accumulator;
                        order.Add(accumulator);
                    }

                    accumulator.ColumnIds.Add(reader.GetInt32(5));
                }

                foreach (var accumulator in order)
                {
                    string columnList = string.Join(", ", accumulator.ColumnIds.Where(byId.ContainsKey).Select(id => byId[id].Name));

                    foreach (int columnId in accumulator.ColumnIds)
                    {
                        if (!byId.TryGetValue(columnId, out var column)) continue;

                        column.Indexes.Add(new TableIndexBadge
                        {
                            Name = accumulator.Name,
                            Kind = accumulator.Kind,
                            ColumnCount = accumulator.ColumnIds.Count,
                            Columns = columnList,
                        });
                    }
                }
            }

            string description = null;
            if (reader.NextResult() && reader.Read() && !reader.IsDBNull(0)) description = reader.GetString(0);

            return new TableDetails
            {
                Database = database,
                Schema = schema,
                Name = table,
                Description = description,
                Columns = columns,
            };
        }
        catch (Exception ex)
        {
            SQLExtendedLog.Warning("SchemaDetails", $"Could not read the details of {Qualify(database, schema, table)}", ex);
            return null;
        }
    }

    /// <summary>
    /// The badge text for one index: PK and UQ are constraints, CI/NCI are the plain indexes, and the two
    /// clustering kinds are kept distinct because "is this clustered" is the first thing the plan depends on.
    /// </summary>
    private static string BadgeKind(string typeDesc, bool isPrimaryKey, bool isUniqueConstraint, bool isUnique)
    {
        if (isPrimaryKey) return "PK";
        if (isUniqueConstraint) return "UQ";

        bool clustered = typeDesc?.IndexOf("CLUSTERED", StringComparison.OrdinalIgnoreCase) >= 0
                         && typeDesc.IndexOf("NONCLUSTERED", StringComparison.OrdinalIgnoreCase) < 0;

        if (clustered) return "CI";
        return isUnique ? "UQ" : "NCI";
    }

    private sealed class IndexAccumulator
    {
        public string Name { get; set; }
        public string Kind { get; set; }
        public List<int> ColumnIds { get; } = new();
    }

    private static string Qualify(string database, string schema, string table) =>
        string.Join(".", new[] { database, schema, table }.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => $"[{p}]"));
}