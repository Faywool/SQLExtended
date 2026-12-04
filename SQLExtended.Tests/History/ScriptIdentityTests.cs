using System;
using System.IO;
using SQLExtended.History;
using Xunit;

namespace SQLExtended.Tests.History;

/// <summary>
/// Pins the rule that decides what a history row calls itself. The failures it guards are the ones that were silent on
/// screen: an unsaved window listed as its <c>~vs….sql</c> scratch file, a caption shown with the server and spid still
/// attached, and a stored name so long it pushes the timestamp out of the row.
/// </summary>
public sealed class ScriptIdentityTests
{
    private static string ScratchPath()
    {
        string name = "~vs" + Guid.NewGuid().ToString("N").Substring(0, 4).ToUpperInvariant() + ".sql";
        return Path.Combine(Path.GetTempPath(), name);
    }

    [Fact]
    public void A_scratch_file_name_is_never_a_display_name()
    {
        string scratch = ScratchPath();
        Assert.True(ScriptIdentity.IsTemporaryPath(scratch));

        Assert.Equal(string.Empty, ScriptIdentity.DisplayName(scratch, "~vs8A3C.sql"));
        Assert.Equal(string.Empty, ScriptIdentity.StoredDisplayName(scratch, "~vs8A3C.sql"));
        Assert.Equal(string.Empty, ScriptIdentity.DisplayName(scratch, null));
        Assert.Equal(string.Empty, ScriptIdentity.StoredDisplayName(scratch, null));
    }

    [Fact]
    public void A_stored_temp_path_is_never_a_display_name()
    {
        string scratch = ScratchPath();

        Assert.Equal(string.Empty, ScriptIdentity.StoredDisplayName(null, scratch));
        Assert.Equal(string.Empty, ScriptIdentity.DisplayName(scratch, scratch));
    }

    [Fact]
    public void The_ssms_caption_suffix_and_the_modified_marker_are_removed()
    {
        string scratch = ScratchPath();

        Assert.Equal("SQLQuery1.sql", ScriptIdentity.DisplayName(scratch, "SQLQuery1.sql - SQL01 (sa (52))"));
        Assert.Equal("SQLQuery1.sql", ScriptIdentity.DisplayName(scratch, "SQLQuery1.sql*"));
        Assert.Equal("SQLQuery1.sql", ScriptIdentity.DisplayName(scratch, "SQLQuery1.sql - SQL01 (sa (52)) *"));
    }

    [Fact]
    public void A_dash_inside_a_real_name_survives()
    {
        Assert.Equal("my - report.sql", ScriptIdentity.DisplayName(ScratchPath(), "my - report.sql"));
    }

    [Fact]
    public void The_last_path_segment_stands_in_when_the_stored_title_is_unusable()
    {
        Assert.Equal("report.sql", ScriptIdentity.StoredDisplayName(@"D:\work\report.sql", "~vs8A3C.sql"));
        Assert.Equal("report.sql", ScriptIdentity.StoredDisplayName(@"D:\work\report.sql", string.Empty));
        Assert.Equal("report.sql", ScriptIdentity.StoredDisplayName(@"D:\work\report.sql", null));
        Assert.Equal("report.sql", ScriptIdentity.StoredDisplayName(@"D:\work\report.sql", "report.sql"));
    }

    [Fact]
    public void A_window_whose_caption_was_never_read_keeps_the_stored_title()
    {
        Assert.Equal("SQLQuery1.sql", ScriptIdentity.StoredDisplayName(null, "SQLQuery1.sql"));
    }

    [Fact]
    public void A_long_name_is_capped_with_an_ellipsis()
    {
        string longTitle = new string('a', ScriptIdentity.MaxDisplayNameLength + 80);

        string capped = ScriptIdentity.DisplayName(ScratchPath(), longTitle);

        Assert.Equal(ScriptIdentity.MaxDisplayNameLength, capped.Length);
        Assert.EndsWith("…", capped);
        Assert.Equal(ScriptIdentity.MaxDisplayNameLength, ScriptIdentity.StoredDisplayName(null, longTitle).Length);
    }

    [Fact]
    public void A_scratch_file_sitting_next_to_the_user_s_files_is_still_temporary()
    {
        Assert.True(ScriptIdentity.IsTemporaryPath(@"D:\work\~vs8A3C.sql"));
        Assert.True(ScriptIdentity.IsTemporaryPath(@"D:\work\~$budget.xlsx"));
        Assert.StartsWith("U:", ScriptIdentity.Key(@"D:\work\~vs8A3C.sql", "SQLQuery1.sql"));

        // Only a leading tilde marks a scratch file — a tilde later in the name does not.
        Assert.False(ScriptIdentity.IsTemporaryPath(@"D:\work\tilde~name.sql"));
        Assert.StartsWith("P:", ScriptIdentity.Key(@"D:\work\tilde~name.sql", "tilde~name.sql"));
    }

    [Fact]
    public void A_document_in_a_temp_subfolder_is_temporary()
    {
        Assert.True(ScriptIdentity.IsTemporaryPath(Path.Combine(Path.GetTempPath(), "history-tests", "~vs1.sql")));
        Assert.True(ScriptIdentity.IsTemporaryPath(Path.Combine(Path.GetTempPath(), "scratch.sql")));
    }

    [Fact]
    public void A_scratch_identity_survives_a_caption_change_but_not_a_save()
    {
        string scratch = Path.Combine(Path.GetTempPath(), "~vsAAAA.sql");
        string saved = @"D:\work\report.sql";

        Assert.Equal(ScriptIdentity.Key(scratch, "SQLQuery1.sql"), ScriptIdentity.Key(scratch, "SQLQuery1.sql - SQL01 (sa (52))"));
        Assert.NotEqual(ScriptIdentity.Key(scratch, "SQLQuery1.sql"), ScriptIdentity.Key(saved, "report.sql"));
    }

    [Fact]
    public void A_document_with_no_path_and_no_title_is_untitled()
    {
        Assert.Equal("T:", ScriptIdentity.Key(null, null));
        Assert.Equal(string.Empty, ScriptIdentity.DisplayName(null, null));
        Assert.Equal(string.Empty, ScriptIdentity.StoredDisplayName(null, null));
    }
}