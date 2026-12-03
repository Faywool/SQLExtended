using SQLExtended.History.Models;
using System;
using System.Collections.Generic;
using System.Linq;

namespace SQLExtended.History;

/// <summary>
/// Puts a flat set of revisions back into chains: one script's revisions together, newest script first, newest revision
/// first inside the chain. Pure, so the ordering is testable without a database.
/// </summary>
internal static class RevisionChain
{
    /// <summary>
    /// Groups <paramref name="snapshots"/> by <see cref="HistorySnapshot.ScriptKey"/>. A chain's place in the list is its
    /// newest revision (the highest <see cref="HistorySnapshot.Id"/>), so the script touched last is listed first and its
    /// revisions read newest-first below it; revisions of one script are never separated by another script's.
    /// </summary>
    public static List<HistorySnapshot> Order(IEnumerable<HistorySnapshot> snapshots)
    {
        var ordered = new List<HistorySnapshot>();
        if (snapshots == null) return ordered;

        List<HistorySnapshot> all = snapshots.Where(s => s != null).ToList();
        if (all.Count == 0) return ordered;

        var chains = all
            .GroupBy(s => s.ScriptKey ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .Select(group => new
            {
                Newest = group.Max(s => s.Id),
                Revisions = group.OrderByDescending(s => s.Revision).ThenByDescending(s => s.Id).ToList()
            })
            .OrderByDescending(chain => chain.Newest)
            .ThenBy(chain => chain.Revisions[0].ScriptKey, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var chain in chains) ordered.AddRange(chain.Revisions);
        return ordered;
    }
}