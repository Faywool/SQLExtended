using SQLExtended.History.Models;
using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Globalization;
using System.IO;
using System.Text;

namespace SQLExtended.History;

/// <summary>
/// SQLite persistence for tab history. Stored at %APPDATA%\SQLExtended\SSMS\history.db so history survives SSMS restarts.
/// </summary>
/// <remarks>
/// Schema v2 turned the table into a revision chain: <c>script_key</c> says which script a row belongs to,
/// <c>revision</c> orders the chain and <c>kind</c> says why the revision exists. <see cref="Initialize"/> upgrades a v1
/// file in place — the missing columns are added and every existing row is backfilled as an <c>Edit</c> with its
/// sequential revision number — so an existing history.db is never dropped and never fails to open. Every step of that
/// upgrade is idempotent, so an interrupted one simply continues on the next start.
/// </remarks>
internal sealed class HistoryStore : IDisposable
{
    /// <summary>Every column <see cref="Query"/>, <see cref="GetById"/> and <see cref="GetLatestForScript"/> read. Reads are by name, so order is free.</summary>
    private const string Columns =
        "id, captured_at, document_path, document_title, connection_key, database_name, server_name, script_key, revision, kind, text_hash, text_length, was_executed";

    /// <summary>Same as <see cref="Columns"/> with the text: only the list needs the buffer, and a dedupe check must not pull megabytes.</summary>
    private const string ColumnsWithText = Columns + ", text";

    private readonly string _dbPath;
    private SQLiteConnection _conn;
    private readonly object _writeLock = new();

    public HistoryStore()
        : this(DefaultDatabasePath)
    {
    }

    /// <summary>Lets a test point the store at a temp file instead of the real %APPDATA% one.</summary>
    public HistoryStore(string dbPath)
    {
        if (string.IsNullOrWhiteSpace(dbPath)) throw new ArgumentException("A database path is required.", nameof(dbPath));
        string directory = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        _dbPath = dbPath;
    }

    private static string DefaultDatabasePath
    {
        get
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "SQLExtended", "SSMS", "history.db");
        }
    }

    public string DatabasePath => _dbPath;

    public void Initialize()
    {
        if (_conn != null) return;
        _conn = new SQLiteConnection($"Data Source={_dbPath};Version=3;Journal Mode=WAL;");
        _conn.Open();
        CreateSchema();
        MigrateSchema();
    }

    /// <summary>
    /// The current shape. <c>CREATE TABLE IF NOT EXISTS</c> is a no-op on a v1 file, which is why <see cref="MigrateSchema"/>
    /// exists; on a new file this is the whole schema.
    /// </summary>
    private void CreateSchema()
    {
        const string ddl = @"
            CREATE TABLE IF NOT EXISTS history (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                captured_at     TEXT    NOT NULL,
                document_path   TEXT,
                document_title  TEXT    NOT NULL,
                connection_key  TEXT,
                database_name   TEXT,
                server_name     TEXT,
                script_key      TEXT,
                revision        INTEGER NOT NULL DEFAULT 0,
                kind            INTEGER NOT NULL DEFAULT 0,
                text_hash       TEXT    NOT NULL,
                text            TEXT    NOT NULL,
                text_length     INTEGER NOT NULL,
                was_executed    INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_history_captured ON history(captured_at DESC);
            CREATE INDEX IF NOT EXISTS idx_history_doc      ON history(document_path, captured_at DESC);
            CREATE INDEX IF NOT EXISTS idx_history_hash     ON history(text_hash);";

        using var cmd = new SQLiteCommand(ddl, _conn);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Brings a pre-v2 file up to date: adds the columns it lacks, then backfills them so every old row becomes an
    /// <c>Edit</c> with its sequential revision number in its script's chain. Idempotent by construction — the ALTERs are
    /// skipped for columns that exist and the backfills are written as <c>WHERE … IS NULL</c>.
    /// </summary>
    private void MigrateSchema()
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var info = new SQLiteCommand("PRAGMA table_info(history);", _conn))
        using (SQLiteDataReader reader = info.ExecuteReader())
        {
            while (reader.Read()) existing.Add(reader.GetString(1));
        }

        AddColumn(existing, "server_name", "TEXT");
        AddColumn(existing, "script_key", "TEXT");
        AddColumn(existing, "revision", "INTEGER NOT NULL DEFAULT 0");
        AddColumn(existing, "kind", "INTEGER NOT NULL DEFAULT 0");

        // After the columns, so a v1 file indexes the new chain; on a fresh file this is the only chain index.
        Execute("CREATE INDEX IF NOT EXISTS idx_history_script ON history(script_key, revision);");

        // A row with no script key is a pre-v2 row: give it the same identity the live tracker would.
        Execute(@"UPDATE history SET script_key = CASE
                     WHEN document_path IS NOT NULL AND document_path <> '' THEN 'P:' || document_path
                     ELSE 'T:' || document_title
                 END
                 WHERE script_key IS NULL OR script_key = '';");

        // Oldest row of a script is revision 1. The subquery scans one script's partition through idx_history_script,
        // so this is linear in the table rather than quadratic.
        Execute(@"UPDATE history SET revision = (
                     SELECT COUNT(*) FROM history AS older
                     WHERE older.script_key = history.script_key AND older.id <= history.id
                 )
                 WHERE revision IS NULL OR revision <= 0;");

        // was_executed is the only trace of intent a v1 row can carry; shipping code never set it, so in practice this
        // is every row as Edit, which is what those rows were.
        Execute(@"UPDATE history SET kind = CASE WHEN was_executed <> 0 THEN 1 ELSE 0 END WHERE kind IS NULL;");

        // A row written before the caption was read can still carry the scratch `~vs….sql` name SSMS gave its temp file,
        // and a new build cannot re-capture rows that already exist — so the name is derived again from what the row does
        // have. Rows with a usable title are left alone; a saved path contributes its file name; a scratch row with
        // nothing usable is cleared, which the list renders as "untitled" instead of the scratch name it showed before.
        BackfillDisplayNames();
    }

    /// <summary>
    /// Re-derives <c>document_title</c> for rows whose name is missing or is a scratch file name. The rule lives in
    /// <see cref="ScriptIdentity.StoredDisplayName"/>, which is also what the list applies at read time; only rows that
    /// change are written, so the second start finds nothing to do.
    /// </summary>
    private void BackfillDisplayNames()
    {
        var updates = new List<(long Id, string Title)>();
        using (var select = new SQLiteCommand(
            @"SELECT id, document_path, document_title FROM history
              WHERE document_title IS NULL OR document_title = '' OR document_title LIKE '%~%';", Connection))
        using (SQLiteDataReader reader = select.ExecuteReader())
        {
            while (reader.Read())
            {
                long id = reader.GetInt64(0);
                string path = reader.IsDBNull(1) ? null : reader.GetString(1);
                string stored = reader.IsDBNull(2) ? null : reader.GetString(2);
                string derived = ScriptIdentity.StoredDisplayName(path, stored);
                if (string.Equals(derived, stored ?? string.Empty, StringComparison.Ordinal)) continue;
                updates.Add((id, derived));
            }
        }

        if (updates.Count == 0) return;

        using var transaction = Connection.BeginTransaction();
        foreach ((long id, string title) in updates)
        {
            using var update = new SQLiteCommand("UPDATE history SET document_title = @title WHERE id = @id;", Connection, transaction);
            update.Parameters.AddWithValue("@title", title);
            update.Parameters.AddWithValue("@id", id);
            update.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private void AddColumn(HashSet<string> existing, string name, string definition)
    {
        if (existing.Contains(name)) return;
        Execute($"ALTER TABLE history ADD COLUMN {name} {definition};");
        existing.Add(name);
    }

    private void Execute(string sql)
    {
        using var cmd = new SQLiteCommand(sql, _conn);
        cmd.ExecuteNonQuery();
    }

    private SQLiteConnection Connection => _conn ?? throw new InvalidOperationException("HistoryStore.Initialize must be called before the store is used.");

    /// <summary>
    /// Appends a revision and returns the new id.
    /// </summary>
    /// <param name="maxRevisionsPerScript">
    /// When greater than zero the script is trimmed to its newest this-many revisions plus its first one as soon as the
    /// insert passes that, so a long editing session cannot grow the file without bound between daily purges.
    /// </param>
    public long Insert(HistorySnapshot snap, int maxRevisionsPerScript = 0)
    {
        if (snap == null) throw new ArgumentNullException(nameof(snap));

        lock (_writeLock)
        {
            SQLiteConnection connection = Connection;
            string scriptKey = string.IsNullOrEmpty(snap.ScriptKey) ? ScriptIdentity.Key(snap.DocumentPath, snap.DocumentTitle) : snap.ScriptKey;

            using (var revision = new SQLiteCommand("SELECT COALESCE(MAX(revision), 0) + 1 FROM history WHERE script_key = @key;", connection))
            {
                revision.Parameters.AddWithValue("@key", scriptKey);
                snap.Revision = Convert.ToInt32(revision.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            snap.ScriptKey = scriptKey;

            using (var cmd = new SQLiteCommand(@"
                INSERT INTO history (captured_at, document_path, document_title, connection_key, database_name, server_name,
                                     script_key, revision, kind, text_hash, text, text_length, was_executed)
                VALUES (@ts, @path, @title, @ck, @db, @server, @key, @revision, @kind, @hash, @text, @len, @ex);
                SELECT last_insert_rowid();", connection))
            {
                cmd.Parameters.AddWithValue("@ts", snap.CapturedAtUtc.ToString("o", CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("@path", (object)snap.DocumentPath ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@title", snap.DocumentTitle ?? "");
                cmd.Parameters.AddWithValue("@ck", (object)snap.ConnectionKey ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@db", (object)snap.DatabaseName ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@server", (object)snap.ServerName ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@key", scriptKey);
                cmd.Parameters.AddWithValue("@revision", snap.Revision);
                cmd.Parameters.AddWithValue("@kind", (int)snap.Kind);
                cmd.Parameters.AddWithValue("@hash", snap.TextHash ?? "");
                cmd.Parameters.AddWithValue("@text", snap.Text ?? "");
                cmd.Parameters.AddWithValue("@len", snap.TextLength);
                cmd.Parameters.AddWithValue("@ex", snap.WasExecuted ? 1 : 0);
                snap.Id = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            TrimScript(connection, scriptKey, snap.Revision, maxRevisionsPerScript);
            return snap.Id;
        }
    }

    /// <summary>
    /// Moves every revision of <paramref name="oldKey"/> onto <paramref name="newKey"/>, continuing the target script's
    /// numbering when it already has revisions, and rewrites the moved rows' path and name to the saved file. Used when
    /// an untitled window is saved: its history was keyed by the hash of the scratch path, and the saved file is a
    /// different script key — without the move the tab would start a second script beside the history it already had.
    /// </summary>
    /// <returns>The number of rows moved.</returns>
    public int MoveScript(string oldKey, string newKey, string documentPath)
    {
        if (string.IsNullOrEmpty(oldKey) || string.IsNullOrEmpty(newKey)) return 0;
        if (string.Equals(oldKey, newKey, StringComparison.Ordinal)) return 0;

        lock (_writeLock)
        {
            SQLiteConnection connection = Connection;
            int offset;
            using (var existing = new SQLiteCommand("SELECT COALESCE(MAX(revision), 0) FROM history WHERE script_key = @key;", connection))
            {
                existing.Parameters.AddWithValue("@key", newKey);
                offset = Convert.ToInt32(existing.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            using var transaction = connection.BeginTransaction();
            int moved;
            using (var move = new SQLiteCommand(
                @"UPDATE history SET script_key = @new, revision = revision + @offset, document_path = @path, document_title = @title
                  WHERE script_key = @old;", connection, transaction))
            {
                move.Parameters.AddWithValue("@new", newKey);
                move.Parameters.AddWithValue("@offset", offset);
                move.Parameters.AddWithValue("@path", (object)documentPath ?? DBNull.Value);
                move.Parameters.AddWithValue("@title", (object)documentPath ?? DBNull.Value);
                move.Parameters.AddWithValue("@old", oldKey);
                moved = move.ExecuteNonQuery();
            }

            transaction.Commit();
            return moved;
        }
    }

    /// <summary>Keeps the newest <paramref name="keep"/> revisions plus the script's first one.</summary>
    private static void TrimScript(SQLiteConnection connection, string scriptKey, int newestRevision, int keep)
    {
        if (keep <= 0 || newestRevision <= keep + 1) return;
        using var cmd = new SQLiteCommand("DELETE FROM history WHERE script_key = @key AND revision < @floor AND revision > 1;", connection);
        cmd.Parameters.AddWithValue("@key", scriptKey);
        cmd.Parameters.AddWithValue("@floor", newestRevision - keep + 1);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// The newest revision of a script without its text — enough to decide whether an incoming capture is a duplicate.
    /// </summary>
    public HistorySnapshot GetLatestForScript(string scriptKey)
    {
        if (_conn == null || string.IsNullOrEmpty(scriptKey)) return null;

        // Reads take the same lock as the writes: there is one SQLiteConnection for the store, and SQLite does not
        // allow one connection to be used from two threads at once. Captures arrive on the thread pool while the
        // history window queries from the UI thread, so an unlocked read here is a real concurrent use.
        lock (_writeLock)
        {
            using var cmd = new SQLiteCommand($"SELECT {Columns} FROM history WHERE script_key = @key ORDER BY revision DESC, id DESC LIMIT 1;", _conn);
            cmd.Parameters.AddWithValue("@key", scriptKey);
            using SQLiteDataReader reader = cmd.ExecuteReader();
            return reader.Read() ? ReadSnapshot(reader, includeText: false) : null;
        }
    }

    public List<HistorySnapshot> Query(string searchTerm, DateTime? sinceUtc, int maxResults = 500)
    {
        var results = new List<HistorySnapshot>();
        if (_conn == null) return results;

        var sql = new StringBuilder("SELECT ").Append(ColumnsWithText).Append(" FROM history WHERE 1 = 1");
        if (!string.IsNullOrWhiteSpace(searchTerm))
            sql.Append(" AND (document_title LIKE @pattern COLLATE NOCASE OR server_name LIKE @pattern COLLATE NOCASE OR text LIKE @pattern COLLATE NOCASE)");
        if (sinceUtc.HasValue) sql.Append(" AND captured_at >= @since");
        sql.Append(" ORDER BY id DESC LIMIT @limit;");

        lock (_writeLock)
        {
            using var cmd = new SQLiteCommand(sql.ToString(), _conn);
            if (!string.IsNullOrWhiteSpace(searchTerm)) cmd.Parameters.AddWithValue("@pattern", "%" + searchTerm.Trim() + "%");
            if (sinceUtc.HasValue) cmd.Parameters.AddWithValue("@since", sinceUtc.Value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("@limit", Math.Max(1, maxResults));

            using SQLiteDataReader reader = cmd.ExecuteReader();
            while (reader.Read()) results.Add(ReadSnapshot(reader, includeText: true));
        }

        return results;
    }

    /// <summary>
    /// One row per script for the history window's master list: the newest revision's name/server, the script's total
    /// revision count, and when it was last used. GROUP BY keeps the list from reading any revision text, and the window
    /// loads only the revisions of the script the user selects.
    /// </summary>
    /// <param name="searchTerm">Matched against the script name (its title, or the path of a saved file).</param>
    /// <param name="sinceUtc">When set, only scripts whose <em>last</em> activity is on or after this instant are returned;
    /// old revisions of a still-active script do not hide it, and do not shrink its count.</param>
    public List<HistoryScriptSummary> GetScriptSummaries(string searchTerm, DateTime? sinceUtc, int maxResults = 500)
    {
        var results = new List<HistoryScriptSummary>();
        if (_conn == null) return results;

        var sql = new StringBuilder(@"
            SELECT h.script_key, h.document_path, h.document_title, h.server_name,
                   s.revision_count, s.last_used
            FROM history h
            INNER JOIN (
                SELECT script_key, COUNT(*) AS revision_count, MAX(revision) AS last_revision, MAX(captured_at) AS last_used
                FROM history
                GROUP BY script_key");
        if (sinceUtc.HasValue) sql.Append(" HAVING MAX(captured_at) >= @since");
        sql.Append(@"
            ) s ON s.script_key = h.script_key AND h.revision = s.last_revision
            WHERE 1 = 1");
        if (!string.IsNullOrWhiteSpace(searchTerm))
            sql.Append(" AND (h.document_title LIKE @pattern COLLATE NOCASE OR h.document_path LIKE @pattern COLLATE NOCASE)");
        sql.Append(" ORDER BY s.last_used DESC, s.last_revision DESC LIMIT @limit;");

        using var cmd = new SQLiteCommand(sql.ToString(), _conn);
        lock (_writeLock)
        {
            if (!string.IsNullOrWhiteSpace(searchTerm)) cmd.Parameters.AddWithValue("@pattern", "%" + searchTerm.Trim() + "%");
            if (sinceUtc.HasValue) cmd.Parameters.AddWithValue("@since", sinceUtc.Value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("@limit", Math.Max(1, maxResults));

            using SQLiteDataReader reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                results.Add(new HistoryScriptSummary
                {
                    ScriptKey = GetString(reader, "script_key") ?? "",
                    DocumentPath = GetString(reader, "document_path"),
                    DocumentTitle = GetString(reader, "document_title") ?? "",
                    ServerName = GetString(reader, "server_name"),
                    RevisionCount = GetInt32(reader, "revision_count"),
                    LastUsedUtc = ParseTimestamp(GetString(reader, "last_used"))
                });
            }
        }

        return results;
    }

    /// <summary>
    /// The revisions of one script, newest first, without their text: the detail pane binds timestamps and kinds, and the
    /// preview asks <see cref="GetById"/> for the one revision it shows. Reading per selection is what keeps a long
    /// history from being materialised in memory just to fill the master list.
    /// </summary>
    public List<HistorySnapshot> GetRevisionsForScript(string scriptKey, int maxResults = 500)
    {
        var results = new List<HistorySnapshot>();
        if (_conn == null || string.IsNullOrEmpty(scriptKey)) return results;

        lock (_writeLock)
        {
            using var cmd = new SQLiteCommand($"SELECT {Columns} FROM history WHERE script_key = @key ORDER BY revision DESC, id DESC LIMIT @limit;", _conn);
            cmd.Parameters.AddWithValue("@key", scriptKey);
            cmd.Parameters.AddWithValue("@limit", Math.Max(1, maxResults));

            using SQLiteDataReader reader = cmd.ExecuteReader();
            while (reader.Read()) results.Add(ReadSnapshot(reader, includeText: false));
        }

        return results;
    }

    public HistorySnapshot GetById(long id)
    {
        if (_conn == null) return null;

        lock (_writeLock)
        {
            using var cmd = new SQLiteCommand($"SELECT {ColumnsWithText} FROM history WHERE id = @id;", _conn);
            cmd.Parameters.AddWithValue("@id", id);
            using SQLiteDataReader reader = cmd.ExecuteReader();
            return reader.Read() ? ReadSnapshot(reader, includeText: true) : null;
        }
    }

    public void DeleteById(long id)
    {
        if (_conn == null) return;
        lock (_writeLock)
        {
            using var cmd = new SQLiteCommand("DELETE FROM history WHERE id = @id;", Connection);
            cmd.Parameters.AddWithValue("@id", id);
            cmd.ExecuteNonQuery();
        }
    }

    public void ClearAll()
    {
        if (_conn == null) return;
        lock (_writeLock)
        {
            Execute("DELETE FROM history;");
            Execute("VACUUM;");
        }
    }

    /// <summary>
    /// Applies the retention policy: drops rows older than <paramref name="retentionDays"/> and trims every script to its
    /// newest <paramref name="maxPerDocument"/> revisions plus its first. A value of zero means "no limit" for that rule.
    /// </summary>
    public int Purge(int retentionDays, int maxPerDocument)
    {
        if (_conn == null) return 0;

        lock (_writeLock)
        {
            int removed = 0;

            if (retentionDays > 0)
            {
                using var byAge = new SQLiteCommand("DELETE FROM history WHERE captured_at < @cutoff;", Connection);
                byAge.Parameters.AddWithValue("@cutoff", DateTime.UtcNow.AddDays(-retentionDays).ToString("o", CultureInfo.InvariantCulture));
                removed += byAge.ExecuteNonQuery();
            }

            if (maxPerDocument > 0)
            {
                // rn counts revisions newest-first inside a script and cnt is the script's total; keeping rn == cnt is the
                // only way to keep the first revision, which the per-script cap must not throw away.
                using var byCount = new SQLiteCommand(@"
                    DELETE FROM history WHERE id IN (
                        SELECT id FROM (
                            SELECT id,
                                   ROW_NUMBER() OVER (PARTITION BY script_key ORDER BY revision DESC, id DESC) AS rn,
                                   COUNT(*)     OVER (PARTITION BY script_key)                            AS cnt
                            FROM history)
                        WHERE rn > @cap AND rn < cnt);", Connection);
                byCount.Parameters.AddWithValue("@cap", maxPerDocument);
                removed += byCount.ExecuteNonQuery();
            }

            return removed;
        }
    }

    public long GetRowCount()
    {
        if (_conn == null) return 0;

        // The command is built *and* executed inside the lock. `SQLiteConnection.AddCommand` registers it on the
        // connection, so even constructing one touches state the writer thread is also touching.
        lock (_writeLock)
        {
            using var cmd = new SQLiteCommand("SELECT COUNT(*) FROM history;", _conn);
            return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Reads one row by column name, so a SELECT that leaves out the text cannot silently shift every field one to the left.
    /// </summary>
    private static HistorySnapshot ReadSnapshot(SQLiteDataReader r, bool includeText)
    {
        var snapshot = new HistorySnapshot
        {
            Id = r.GetInt64(r.GetOrdinal("id")),
            CapturedAtUtc = ParseTimestamp(GetString(r, "captured_at")),
            DocumentPath = GetString(r, "document_path"),
            DocumentTitle = GetString(r, "document_title") ?? "",
            ConnectionKey = GetString(r, "connection_key"),
            DatabaseName = GetString(r, "database_name"),
            ServerName = GetString(r, "server_name"),
            ScriptKey = GetString(r, "script_key"),
            Revision = GetInt32(r, "revision"),
            Kind = (HistorySnapshotKind)GetInt32(r, "kind"),
            TextHash = GetString(r, "text_hash"),
            TextLength = GetInt32(r, "text_length")
        };

        if (includeText) snapshot.Text = GetString(r, "text");
        return snapshot;
    }

    private static string GetString(SQLiteDataReader reader, string column)
    {
        int ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static int GetInt32(SQLiteDataReader reader, string column)
    {
        int ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? 0 : Convert.ToInt32(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    }

    private static DateTime ParseTimestamp(string value)
    {
        if (string.IsNullOrEmpty(value)) return DateTime.MinValue;
        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime parsed)
            ? parsed.ToUniversalTime()
            : DateTime.MinValue;
    }

    public void Dispose()
    {
        SQLiteConnection connection = _conn;
        _conn = null;
        connection?.Dispose();
    }
}