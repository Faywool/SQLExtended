using System;

namespace SQLExtended.History.Models;

/// <summary>
/// One row of the history window's master list: a script's identity and activity, without any revision text.
/// Produced by <see cref="HistoryStore.GetScriptSummaries"/>'s GROUP BY, never by loading revisions and folding them in memory.
/// </summary>
public sealed class HistoryScriptSummary
{
    public string ScriptKey { get; set; }
    public string DocumentPath { get; set; }
    public string DocumentTitle { get; set; }
    public string ServerName { get; set; }
    public int RevisionCount { get; set; }
    public DateTime LastUsedUtc { get; set; }
}