using System;

namespace SQLExtended.History.Models;

/// <summary>
/// One revision of one script. Persisted in history.db.
/// </summary>
/// <remarks>
/// A script's history is a chain of these, not a single row: <see cref="ScriptKey"/> says which script the revision
/// belongs to and <see cref="Revision"/> orders the chain, so the edits around an execution and the execution itself are
/// one ordered history rather than unrelated snapshots.
/// </remarks>
public sealed class HistorySnapshot
{
    public long Id { get; set; }

    /// <summary>Identity of the script this revision belongs to: <c>P:&lt;path&gt;</c> for a saved window, <c>U:&lt;hash of the scratch path&gt;</c> for an untitled one that still has a path, <c>T:&lt;title&gt;</c> for one with no path at all.</summary>
    public string ScriptKey { get; set; }

    /// <summary>1-based position of this revision in its script's chain.</summary>
    public int Revision { get; set; }

    /// <summary>Why this revision exists — a timer capture of an edit, or the moment the statement was executed.</summary>
    public HistorySnapshotKind Kind { get; set; }

    public DateTime CapturedAtUtc { get; set; }

    /// <summary>Full path on disk if the tab is backed by a file; null for untitled query windows.</summary>
    public string DocumentPath { get; set; }

    /// <summary>
    /// Display name at capture time: the tab caption (<c>SQLQuery1.sql</c>) for an untitled window or the path for a
    /// saved one. May be empty — the list derives the name again at read time and renders an empty one as "Untitled
    /// query"; a scratch <c>~vs….sql</c> name is never stored here.
    /// </summary>
    public string DocumentTitle { get; set; }

    /// <summary>Connection string at capture time (best-effort). May carry credentials, so it is never logged or shown.</summary>
    public string ConnectionKey { get; set; }

    /// <summary>Database name at capture time (best-effort).</summary>
    public string DatabaseName { get; set; }

    /// <summary>Server (DataSource) at capture time, or null when the window's connection could not be read.</summary>
    public string ServerName { get; set; }

    /// <summary>SHA-256 of <see cref="Text"/>, used for dedupe.</summary>
    public string TextHash { get; set; }

    public string Text { get; set; }

    public int TextLength { get; set; }

    /// <summary>True when this revision was captured at execution rather than on a timer tick.</summary>
    public bool WasExecuted => Kind == HistorySnapshotKind.Execution;

    /// <summary>First non-blank line of <see cref="Text"/>, truncated. Used by the list UI.</summary>
    public string Preview
    {
        get
        {
            if (string.IsNullOrEmpty(Text)) return "";
            int i = 0;
            while (i < Text.Length)
            {
                int nl = Text.IndexOf('\n', i);
                int end = nl < 0 ? Text.Length : nl;
                string line = Text.Substring(i, end - i).TrimEnd('\r').Trim();
                if (line.Length > 0)
                    return line.Length > 200 ? line.Substring(0, 200) : line;
                if (nl < 0) break;
                i = nl + 1;
            }
            return "";
        }
    }
}