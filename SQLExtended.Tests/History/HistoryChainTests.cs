using System;
using System.IO;
using System.Linq;
using SQLExtended.History;
using SQLExtended.History.Models;
using Xunit;

namespace SQLExtended.Tests.History;

/// <summary>
/// The list's order and the server in its Server column are computed outside SSMS, so both are pinned here: a chain shown
/// out of order reads as a different script's history, and a mis-parsed connection string shows the wrong server without
/// any error at all.
/// </summary>
public sealed class HistoryChainTests
{
    private static HistorySnapshot Snap(long id, string scriptKey, int revision, HistorySnapshotKind kind = HistorySnapshotKind.Edit) => new()
    {
        Id = id,
        ScriptKey = scriptKey,
        Revision = revision,
        Kind = kind,
        DocumentTitle = scriptKey,
        TextHash = "h" + id,
        CapturedAtUtc = DateTime.UtcNow
    };

    // --- The chain ---

    [Fact]
    public void Ordering_keeps_a_script_together_and_newest_revision_first()
    {
        var rows = new[]
        {
            Snap(1, "P:a.sql", 1),
            Snap(2, "P:b.sql", 1),
            Snap(3, "P:a.sql", 2),
            Snap(4, "P:b.sql", 2),
            Snap(5, "P:a.sql", 3)
        };

        var ordered = RevisionChain.Order(rows);

        // a.sql was touched last, so its chain comes first, and inside it the newest revision leads.
        Assert.Equal(new long[] { 5, 3, 1, 4, 2 }, ordered.Select(s => s.Id).ToArray());
        Assert.Equal(new[] { "P:a.sql", "P:a.sql", "P:a.sql", "P:b.sql", "P:b.sql" }, ordered.Select(s => s.ScriptKey).ToArray());
    }

    [Fact]
    public void Ordering_breaks_a_revision_tie_by_id_so_the_list_never_flickers_between_reloads()
    {
        var rows = new[] { Snap(10, "P:a.sql", 2), Snap(11, "P:a.sql", 2) };

        var ordered = RevisionChain.Order(rows);

        Assert.Equal(new long[] { 11, 10 }, ordered.Select(s => s.Id).ToArray());
    }

    [Fact]
    public void Ordering_of_nothing_is_nothing()
    {
        Assert.Empty(RevisionChain.Order(Array.Empty<HistorySnapshot>()));
        Assert.Empty(RevisionChain.Order(null));
    }

    [Fact]
    public void Rows_without_a_script_key_fall_into_one_chain()
    {
        var rows = new[] { Snap(1, null, 1), Snap(2, null, 2) };

        var ordered = RevisionChain.Order(rows);

        Assert.Equal(new long[] { 2, 1 }, ordered.Select(s => s.Id).ToArray());
    }

    // --- Script identity ---

    [Fact]
    public void A_saved_script_is_keyed_by_path_and_a_pathless_one_by_title()
    {
        Assert.Equal(@"P:D:\work\a.sql", ScriptIdentity.Key(@"D:\work\a.sql", "a.sql"));
        Assert.Equal("T:SQLQuery1.sql", ScriptIdentity.Key(null, "SQLQuery1.sql"));
        Assert.Equal("T:", ScriptIdentity.Key("", null));
    }

    [Fact]
    public void Two_windows_with_the_same_name_but_different_folders_are_different_scripts()
    {
        Assert.NotEqual(ScriptIdentity.Key(@"D:\a\SQLQuery1.sql", "SQLQuery1.sql"), ScriptIdentity.Key(@"D:\b\SQLQuery1.sql", "SQLQuery1.sql"));
    }

    [Fact]
    public void An_unsaved_window_is_displayed_by_its_caption_and_keyed_by_an_opaque_hash()
    {
        string scratch = Path.Combine(Path.GetTempPath(), "~vswqvtdvrd.sql");

        Assert.True(ScriptIdentity.IsTemporaryPath(scratch));
        Assert.Equal("SQLQuery1.sql", ScriptIdentity.DisplayName(scratch, "SQLQuery1.sql"));

        string key = ScriptIdentity.Key(scratch, "SQLQuery1.sql");
        Assert.StartsWith("U:", key);
        Assert.DoesNotContain("~vs", key);
        Assert.DoesNotContain("vswqvtdvrd", key);
    }

    [Fact]
    public void Two_untitled_windows_do_not_collide_even_when_their_captions_match()
    {
        string first = Path.Combine(Path.GetTempPath(), "~vswqvtdvrd.sql");
        string second = Path.Combine(Path.GetTempPath(), "~vs8a2f19c1.sql");

        // SSMS can give two scratch windows the same caption; the hashed path is what keeps their revisions apart.
        Assert.NotEqual(ScriptIdentity.Key(first, "SQLQuery1.sql"), ScriptIdentity.Key(second, "SQLQuery1.sql"));
        Assert.NotEqual(ScriptIdentity.Key(first, "SQLQuery1.sql"), ScriptIdentity.Key(second, "SQLQuery2.sql"));
        Assert.Equal("SQLQuery1.sql", ScriptIdentity.DisplayName(first, "SQLQuery1.sql"));
        Assert.Equal("SQLQuery2.sql", ScriptIdentity.DisplayName(second, "SQLQuery2.sql"));
    }

    [Fact]
    public void A_file_in_the_temp_folder_is_unsaved_even_without_the_tilde_prefix()
    {
        string scratch = Path.Combine(Path.GetTempPath(), "scratch-a1b2.sql");

        Assert.True(ScriptIdentity.IsTemporaryPath(scratch));
        Assert.Equal("SQLQuery7.sql", ScriptIdentity.DisplayName(scratch, "SQLQuery7.sql"));
    }

    [Fact]
    public void A_window_caption_is_cut_back_to_the_tab_title()
    {
        Assert.Equal("SQLQuery1.sql", ScriptIdentity.TitleFromCaption("SQLQuery1.sql - SQL01 (sa (52))"));
        Assert.Equal(@"C:\work\a.sql", ScriptIdentity.TitleFromCaption(@"C:\work\a.sql - SQL01"));
        Assert.Equal("SQLQuery1.sql", ScriptIdentity.TitleFromCaption("SQLQuery1.sql*"));
        Assert.Equal(string.Empty, ScriptIdentity.TitleFromCaption(null));
    }

    [Fact]
    public void A_scratch_document_name_still_displays_the_caption_prefix()
    {
        // SSMS can report the %TEMP% scratch name as Document.Name; the window caption still starts with the tab title,
        // and that is what the list must show.
        string scratch = Path.Combine(Path.GetTempPath(), "~vswqvtdvrd.sql");
        string title = ScriptIdentity.TitleFromCaption("SQLQuery1.sql - SQL01 (sa (52))");

        Assert.True(ScriptIdentity.IsTemporaryPath(scratch));
        Assert.Equal("SQLQuery1.sql", ScriptIdentity.DisplayName(scratch, title));
    }

    [Fact]
    public void A_saved_file_keeps_the_path_as_its_display_name()
    {
        Assert.Equal(@"D:\work\a.sql", ScriptIdentity.DisplayName(@"D:\work\a.sql", "a.sql"));
        Assert.StartsWith("P:", ScriptIdentity.Key(@"D:\work\a.sql", "a.sql"));
        Assert.False(ScriptIdentity.IsTemporaryPath(@"D:\work\a.sql"));
    }

    // --- The server ---

    [Theory]
    [InlineData("Data Source=SQL01;Initial Catalog=Sales;Integrated Security=True", "SQL01")]
    [InlineData("Server=tcp:sql01.corp.local,1433;Database=Sales", "tcp:sql01.corp.local,1433")]
    [InlineData("  Data Source=  SQL01  ;Initial Catalog=Sales", "SQL01")]
    [InlineData("Data Source=ADMIN:SQL01;Initial Catalog=Sales", "SQL01")]   // a DAC window names the admin slot, not the server
    [InlineData("Data Source=;Initial Catalog=Sales", "")]
    [InlineData("not a connection string at all = = ", "")]
    public void The_server_comes_from_the_connection_string(string connectionString, string expected)
    {
        Assert.Equal(expected, ScriptIdentity.ServerFromConnectionString(connectionString) ?? "");
    }

    [Fact]
    public void A_missing_server_is_null_rather_than_empty()
    {
        Assert.Null(ScriptIdentity.ServerFromConnectionString(null));
        Assert.Null(ScriptIdentity.ServerFromConnectionString(""));
        Assert.Null(ScriptIdentity.ServerFromConnectionString("   "));
        Assert.Null(ScriptIdentity.ServerFromConnectionString("Data Source=;Initial Catalog=Sales"));
        Assert.Null(ScriptIdentity.ServerFromConnectionString("not a connection string at all = = "));
    }
}