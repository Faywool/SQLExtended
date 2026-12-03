namespace SQLExtended.History.Models;

/// <summary>
/// Why a revision exists. Persisted as <c>history.kind</c>, so the numbers are part of the file format: add new kinds at
/// the end and never renumber the existing ones.
/// </summary>
public enum HistorySnapshotKind
{
    /// <summary>
    /// The tab's text changed and the timer captured it. This is also what every row of a pre-revision-chain store is
    /// migrated to, because those rows were all captured on a text change.
    /// </summary>
    Edit = 0,

    /// <summary>Captured at the moment the statement was executed, so a run is distinguishable from an edit.</summary>
    Execution = 1
}