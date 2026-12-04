using System;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using SQLExtended.History;
using SQLExtended.History.Models;
using Xunit;

namespace SQLExtended.Tests.History;

/// <summary>
/// Pins the store's migration off an older history.db and the retention policy, against a real SQLite file: these are the
/// two failures that would be silent (a user's history dropped on upgrade, or a file that grows all session), and neither
/// can be seen by reading the SQL.
/// </summary>
public sealed class HistoryStoreTests : IDisposable
{
    private readonly string _root;
    private readonly string _dbPath;

    public HistoryStoreTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "SQLExtendedTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "history.db");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* the WAL side files can stay locked for a moment */ }
    }

    // --- Helpers ---

    /// <summary>The table exactly as it shipped before the revision chain: ten columns, no kind, no script key.</summary>
    private void CreateLegacyStore(params (string Path, string Title, string Text)[] rows)
    {
        using var conn = new SQLiteConnection($"Data Source={_dbPath};Version=3;");
        conn.Open();
        using (var ddl = new SQLiteCommand(@"
            CREATE TABLE history (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                captured_at     TEXT    NOT NULL,
                document_path   TEXT,
                document_title  TEXT    NOT NULL,
                connection_key  TEXT,
                database_name   TEXT,
                text_hash       TEXT    NOT NULL,
                text            TEXT    NOT NULL,
                text_length     INTEGER NOT NULL,
                was_executed    INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX idx_history_captured ON history(captured_at DESC);
            CREATE INDEX idx_history_doc      ON history(document_path, captured_at DESC);
            CREATE INDEX idx_history_hash     ON history(text_hash);", conn))
        {
            ddl.ExecuteNonQuery();
        }

        for (int i = 0; i < rows.Length; i++)
        {
            using var insert = new SQLiteCommand(@"
                INSERT INTO history (captured_at, document_path, document_title, connection_key, database_name, text_hash, text, text_length, was_executed)
                VALUES (@ts, @path, @title, 'Data Source=SQL01;Initial Catalog=Sales', 'Sales', @hash, @text, @len, 0);", conn);
            insert.Parameters.AddWithValue("@ts", new DateTime(2026, 1, 2, 3, 4, i, DateTimeKind.Utc).ToString("o"));
            insert.Parameters.AddWithValue("@path", (object)rows[i].Path ?? DBNull.Value);
            insert.Parameters.AddWithValue("@title", rows[i].Title);
            insert.Parameters.AddWithValue("@hash", "legacy-hash-" + i);
            insert.Parameters.AddWithValue("@text", rows[i].Text);
            insert.Parameters.AddWithValue("@len", rows[i].Text.Length);
            insert.ExecuteNonQuery();
        }
    }

    private HistoryStore OpenStore()
    {
        var store = new HistoryStore(_dbPath);
        store.Initialize();
        return store;
    }

    private static HistorySnapshot Edit(string path, string title, string text, string hash, string server = null) => new()
    {
        CapturedAtUtc = DateTime.UtcNow,
        DocumentPath = path,
        DocumentTitle = title,
        ConnectionKey = "Data Source=" + (server ?? "SQL01") + ";Initial Catalog=Sales",
        DatabaseName = "Sales",
        ServerName = server,
        TextHash = hash,
        Text = text,
        TextLength = text.Length,
        Kind = HistorySnapshotKind.Edit
    };

    private static HistorySnapshot Execution(string path, string title, string text, string hash, string server) => new()
    {
        CapturedAtUtc = DateTime.UtcNow,
        DocumentPath = path,
        DocumentTitle = title,
        ConnectionKey = "Data Source=" + server + ";Initial Catalog=Sales",
        DatabaseName = "Sales",
        ServerName = server,
        TextHash = hash,
        Text = text,
        TextLength = text.Length,
        Kind = HistorySnapshotKind.Execution
    };

    /// <summary>A revision captured while the window was still untitled: no path, and a <c>U:</c> key of its own.</summary>
    private static HistorySnapshot Scratch(string key, string title, string text, string hash) => new()
    {
        CapturedAtUtc = DateTime.UtcNow,
        ScriptKey = key,
        DocumentPath = null,
        DocumentTitle = title,
        ConnectionKey = "Data Source=SQL01;Initial Catalog=Sales",
        DatabaseName = "Sales",
        ServerName = null,
        TextHash = hash,
        Text = text,
        TextLength = text.Length,
        Kind = HistorySnapshotKind.Edit
    };

    // --- Migration ---

    [Fact]
    public void Migration_turns_legacy_rows_into_an_ordered_edit_chain()
    {
        const string path = @"D:\work\report.sql";
        CreateLegacyStore(
            (path, "report.sql", "select 1"),
            (path, "report.sql", "select 2"),
            (path, "report.sql", "select 3"));

        using var store = OpenStore();
        var rows = store.Query(null, null).OrderBy(s => s.Revision).ToList();

        Assert.Equal(3, rows.Count);
        Assert.All(rows, s => Assert.Equal(HistorySnapshotKind.Edit, s.Kind));
        Assert.All(rows, s => Assert.False(s.WasExecuted));
        Assert.All(rows, s => Assert.Equal("P:" + path, s.ScriptKey));
        Assert.All(rows, s => Assert.Null(s.ServerName));
        Assert.Equal(new[] { 1, 2, 3 }, rows.Select(s => s.Revision).ToArray());
        Assert.Equal(new[] { "select 1", "select 2", "select 3" }, rows.Select(s => s.Text).ToArray());
    }

    [Fact]
    public void Migration_keys_rows_without_a_path_by_title()
    {
        CreateLegacyStore((null, "SQLQuery1.sql", "select 1"));

        using var store = OpenStore();
        var row = Assert.Single(store.Query(null, null));

        Assert.Equal("T:SQLQuery1.sql", row.ScriptKey);
        Assert.Equal(1, row.Revision);
        Assert.Equal(HistorySnapshotKind.Edit, row.Kind);
    }

    [Fact]
    public void Migration_runs_twice_without_losing_rows_or_throwing()
    {
        CreateLegacyStore((@"D:\work\a.sql", "a.sql", "select 1"), (@"D:\work\a.sql", "a.sql", "select 2"));

        using (var first = OpenStore())
        {
            Assert.Equal(2, first.GetRowCount());
        }

        // The second open runs CreateSchema + MigrateSchema over an already-migrated file: the ALTERs must be skipped,
        // because a repeated ADD COLUMN throws and Initialize would take the whole tool window down with it.
        using (var second = OpenStore())
        {
            Assert.Equal(2, second.GetRowCount());
            second.Insert(Edit(@"D:\work\a.sql", "a.sql", "select 3", "h3"));
            Assert.Equal(3, second.GetRowCount());
            Assert.Equal(3, second.GetLatestForScript(@"P:D:\work\a.sql").Revision);
        }
    }

    // --- The chain ---

    [Fact]
    public void An_execution_continues_the_chain_and_carries_its_server()
    {
        using var store = OpenStore();
        store.Insert(Edit(null, "SQLQuery1.sql", "select 1", "h1", "SQL01"));
        store.Insert(Edit(null, "SQLQuery1.sql", "select 2", "h2", "SQL01"));
        store.Insert(Execution(null, "SQLQuery1.sql", "select 2", "h2", "SQL02"));

        var rows = store.Query(null, null).OrderBy(s => s.Revision).ToList();

        Assert.Equal(new[] { 1, 2, 3 }, rows.Select(s => s.Revision).ToArray());
        Assert.Equal(new[] { HistorySnapshotKind.Edit, HistorySnapshotKind.Edit, HistorySnapshotKind.Execution }, rows.Select(s => s.Kind).ToArray());
        Assert.Equal("T:SQLQuery1.sql", rows[2].ScriptKey);
        Assert.Equal("SQL02", rows[2].ServerName);
        Assert.True(rows[2].WasExecuted);
    }

    [Fact]
    public void Latest_for_script_reports_the_newest_revision_without_its_text()
    {
        using var store = OpenStore();
        store.Insert(Edit(@"D:\work\b.sql", "b.sql", "select 1", "h1"));
        store.Insert(Edit(@"D:\work\b.sql", "b.sql", "select 2", "h2"));

        var latest = store.GetLatestForScript(@"P:D:\work\b.sql");

        Assert.NotNull(latest);
        Assert.Equal(2, latest.Revision);
        Assert.Equal("h2", latest.TextHash);
        Assert.Null(latest.Text);   // the dedupe path must not drag a 5 MB script through memory
    }

    [Fact]
    public void Chains_of_different_scripts_do_not_share_revision_numbers()
    {
        using var store = OpenStore();
        store.Insert(Edit(@"D:\work\a.sql", "a.sql", "a1", "a1"));
        store.Insert(Edit(@"D:\work\b.sql", "b.sql", "b1", "b1"));
        store.Insert(Edit(@"D:\work\a.sql", "a.sql", "a2", "a2"));

        Assert.Equal(2, store.GetLatestForScript(@"P:D:\work\a.sql").Revision);
        Assert.Equal(1, store.GetLatestForScript(@"P:D:\work\b.sql").Revision);
    }

    [Fact]
    public void Query_finds_a_row_by_its_server()
    {
        using var store = OpenStore();
        store.Insert(Edit(null, "one.sql", "select 1", "h1", "PROD-SQL01"));
        store.Insert(Edit(null, "two.sql", "select 2", "h2", "DEV-SQL02"));

        var hit = Assert.Single(store.Query("prod-sql", null));

        Assert.Equal("PROD-SQL01", hit.ServerName);
    }

    // --- Retention ---

    [Fact]
    public void Retention_keeps_the_newest_revisions_and_the_first()
    {
        using var store = OpenStore();
        for (int i = 1; i <= 10; i++) store.Insert(Edit(@"D:\work\long.sql", "long.sql", "text " + i, "h" + i), maxRevisionsPerScript: 5);

        var revisions = store.Query(null, null).Select(s => s.Revision).OrderBy(r => r).ToArray();

        // The newest five plus the script's first revision: what the session typed, and where it started.
        Assert.Equal(new[] { 1, 6, 7, 8, 9, 10 }, revisions);
    }

    [Fact]
    public void Retention_does_not_trim_until_the_cap_is_passed()
    {
        using var store = OpenStore();
        for (int i = 1; i <= 4; i++) store.Insert(Edit(null, "short.sql", "text " + i, "h" + i), maxRevisionsPerScript: 5);

        Assert.Equal(4, store.GetRowCount());
    }

    [Fact]
    public void Purge_keeps_the_first_revision_of_each_script()
    {
        using var store = OpenStore();
        for (int i = 1; i <= 10; i++) store.Insert(Edit(@"D:\work\purge.sql", "purge.sql", "text " + i, "h" + i));

        int removed = store.Purge(retentionDays: 0, maxPerDocument: 2);

        var revisions = store.Query(null, null).Select(s => s.Revision).OrderBy(r => r).ToArray();
        Assert.Equal(new[] { 1, 9, 10 }, revisions);
        Assert.Equal(7, removed);
    }

    [Fact]
    public void Purge_of_zero_keeps_everything()
    {
        using var store = OpenStore();
        for (int i = 1; i <= 3; i++) store.Insert(Edit(null, "keep.sql", "text " + i, "h" + i));

        Assert.Equal(0, store.Purge(retentionDays: 0, maxPerDocument: 0));
        Assert.Equal(3, store.GetRowCount());
    }

    // --- Saving an untitled window ---

    [Fact]
    public void Adopting_a_scratch_chain_moves_its_revisions_onto_the_saved_file()
    {
        const string path = @"D:\work\report.sql";
        using var store = OpenStore();
        store.Insert(Scratch("U:abc", "SQLQuery1.sql", "select 1", "u1"));
        store.Insert(Scratch("U:abc", "SQLQuery1.sql", "select 2", "u2"));

        Assert.Equal(2, store.MoveScript("U:abc", "P:" + path, path));

        var rows = store.Query(null, null).OrderBy(s => s.Revision).ToList();
        Assert.Equal(new[] { 1, 2 }, rows.Select(s => s.Revision).ToArray());
        Assert.All(rows, s => Assert.Equal("P:" + path, s.ScriptKey));
        Assert.All(rows, s => Assert.Equal(path, s.DocumentPath));
        Assert.All(rows, s => Assert.Equal(path, s.DocumentTitle));

        store.Insert(Edit(path, path, "select 3", "h3"));
        Assert.Equal(3, store.GetLatestForScript("P:" + path).Revision);
    }

    [Fact]
    public void Adopting_onto_an_already_tracked_file_continues_its_revision_numbers()
    {
        const string path = @"D:\work\report.sql";
        using var store = OpenStore();
        store.Insert(Edit(path, path, "select 1", "h1"));
        store.Insert(Scratch("U:abc", "SQLQuery1.sql", "select 2", "u2"));
        store.Insert(Scratch("U:abc", "SQLQuery1.sql", "select 3", "u3"));

        Assert.Equal(2, store.MoveScript("U:abc", "P:" + path, path));

        var revisions = store.Query(null, null).Select(s => s.Revision).OrderBy(r => r).ToArray();
        Assert.Equal(new[] { 1, 2, 3 }, revisions);
        Assert.Equal(3, store.GetLatestForScript("P:" + path).Revision);
    }

    [Fact]
    public void Adopting_a_chain_that_does_not_exist_moves_nothing()
    {
        const string path = @"D:\work\report.sql";
        using var store = OpenStore();

        Assert.Equal(0, store.MoveScript("U:missing", "P:" + path, path));
        Assert.Equal(0, store.GetRowCount());
    }

    [Fact]
    public void Adopting_a_chain_onto_itself_is_a_no_op()
    {
        const string path = @"D:\work\report.sql";
        using var store = OpenStore();
        store.Insert(Edit(path, path, "select 1", "h1"));

        Assert.Equal(0, store.MoveScript("P:" + path, "P:" + path, path));
        Assert.Equal(1, store.GetRowCount());
    }

    // --- Backfill of names already in the file ---

    [Fact]
    public void Migration_replaces_a_scratch_name_with_the_saved_file_name()
    {
        const string path = @"D:\work\report.sql";
        CreateLegacyStore((path, "~vs8A3C.sql", "select 1"));

        using var store = OpenStore();

        Assert.Equal("report.sql", Assert.Single(store.Query(null, null)).DocumentTitle);
    }

    [Fact]
    public void Migration_clears_a_scratch_name_that_has_nothing_behind_it()
    {
        CreateLegacyStore((null, "~vs8A3C.sql", "select 1"));

        using var store = OpenStore();

        Assert.Equal(string.Empty, Assert.Single(store.Query(null, null)).DocumentTitle);
    }

    [Fact]
    public void Migration_leaves_a_real_tab_name_alone_and_is_idempotent()
    {
        CreateLegacyStore((null, "SQLQuery1.sql", "select 1"));

        using (var first = OpenStore())
        {
            Assert.Equal("SQLQuery1.sql", Assert.Single(first.Query(null, null)).DocumentTitle);
        }

        using var second = OpenStore();
        Assert.Equal("SQLQuery1.sql", Assert.Single(second.Query(null, null)).DocumentTitle);
    }
}