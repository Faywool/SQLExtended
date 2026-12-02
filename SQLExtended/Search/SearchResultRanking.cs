using System;
using System.Collections.Generic;
using System.Linq;
using SQLExtended.Cache;
using SQLExtended.Cache.Models;

namespace SQLExtended.Search;

/// <summary>
/// One row of the results list: a single object, plus every place in it that matched.
///
/// <para>One table with four matching columns used to arrive as four rows, and a procedure whose name and
/// body both matched as two. That answers "which text matched" while hiding "how many objects matched",
/// which is the question the list is scanned for. The hits are kept, in the order
/// <see cref="SearchResultRanking"/> put them, so the row can say how many and the preview can jump to the
/// best one.</para>
/// </summary>
internal sealed class SearchHitGroup
{
    internal SearchHitGroup(string databaseName, int databaseOrder, IReadOnlyList<SearchResult> hits, int bestScore, int bestWeight)
    {
        DatabaseName = databaseName;
        DatabaseOrder = databaseOrder;
        Hits = hits;
        Best = hits[0];
        BestScore = bestScore;
        BestWeight = bestWeight;
    }

    public string DatabaseName { get; }
    public int DatabaseOrder { get; }
    public IReadOnlyList<SearchResult> Hits { get; }
    public SearchResult Best { get; }
    public int HitCount => Hits.Count;

    /// <summary>How well the best hit matched: 4 exact, 3 prefix, 2 contains, 1 weak (a definition snippet).</summary>
    public int BestScore { get; }

    /// <summary>Where the best hit was: an object name outranks a column name, which outranks a body.</summary>
    public int BestWeight { get; }

    public string ObjectName => Best.ObjectName;
    public string SchemaName => Best.SchemaName;

    /// <summary>For a column hit the parent's type — a "column" is not a thing Object Explorer can reveal.</summary>
    public string EffectiveType => Best.ParentObjectType ?? Best.ObjectType;

    public bool IsColumnMatch => string.Equals(Best.MatchLocation, "ColumnName", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Turns the per-database hits the cache returns into one ranked row per object.
///
/// <para>Ranking is by match quality first: an exact object-name match must never sit below a database's
/// worth of hits on a column called the same thing, which is what selection order alone did. Ties fall back
/// to the order the databases were selected in, so rows from one database stay adjacent and the list does
/// not reshuffle between two searches whose terms match equally well.</para>
///
/// <para>Free of WPF and of the shell, so the tests can pin it: every mistake this file can make is a row
/// that looks plausible in the wrong place.</para>
/// </summary>
internal static class SearchResultRanking
{
    // Match quality, highest first.
    internal const int ExactScore = 4;
    internal const int PrefixScore = 3;
    internal const int ContainsScore = 2;
    internal const int WeakScore = 1;

    // Where the hit was, highest first.
    private const int ObjectNameWeight = 40;
    private const int JobNameWeight = 35;
    private const int ColumnNameWeight = 30;
    private const int CommandWeight = 10;
    private const int DefinitionWeight = 5;

    /// <summary>
    /// How well <paramref name="text"/> matches the term: an exact name beats a name that starts with it,
    /// which beats one that merely contains it. <paramref name="wholeWord"/> is
    /// <see cref="SearchTextMatcher"/>'s rule, so ranking cannot disagree with what was listed.
    /// </summary>
    internal static int Score(string term, string text, bool wholeWord)
    {
        if (string.IsNullOrEmpty(term) || string.IsNullOrEmpty(text))
            return 0;

        if (string.Equals(text, term, StringComparison.OrdinalIgnoreCase))
            return ExactScore;
        if (text.StartsWith(term, StringComparison.OrdinalIgnoreCase))
            return PrefixScore;
        return SearchTextMatcher.Contains(text, term, wholeWord) ? ContainsScore : WeakScore;
    }

    /// <summary>Where a hit was found, as a rank: a name hit is worth more than a body hit.</summary>
    internal static int LocationWeight(string matchLocation)
    {
        if (string.IsNullOrEmpty(matchLocation))
            return 0;

        if (string.Equals(matchLocation, "ObjectName", StringComparison.OrdinalIgnoreCase)) return ObjectNameWeight;
        if (string.Equals(matchLocation, "StepName", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(matchLocation, "JobName", StringComparison.OrdinalIgnoreCase)) return JobNameWeight;
        if (string.Equals(matchLocation, "ColumnName", StringComparison.OrdinalIgnoreCase)) return ColumnNameWeight;
        if (string.Equals(matchLocation, "Command", StringComparison.OrdinalIgnoreCase)) return CommandWeight;
        if (string.Equals(matchLocation, "Definition", StringComparison.OrdinalIgnoreCase)) return DefinitionWeight;
        return DefinitionWeight;
    }

    internal static int TypeRank(string objectType) => (objectType ?? "").Trim().ToUpperInvariant() switch
    {
        "U" => 0,
        "V" => 1,
        "P" or "PC" => 2,
        "FN" => 3,
        "IF" => 4,
        "TF" => 5,
        "SN" => 6,
        "TR" => 7,
        _ => 8
    };

    /// <summary>
    /// Collapses hits into one row per object, best hit first inside each row, and orders the rows.
    /// <paramref name="hits"/> carries the database each result came from, because the same
    /// <c>dbo.Orders</c> exists in every database and must not collapse across them.
    /// </summary>
    internal static List<SearchHitGroup> Group(string term, bool wholeWord, IEnumerable<(string Database, int DatabaseOrder, SearchResult Result)> hits)
    {
        var byObject = new Dictionary<string, List<SearchResult>>(StringComparer.OrdinalIgnoreCase);
        var databaseOf = new Dictionary<string, (string Database, int Order)>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();

        foreach (var (database, databaseOrder, result) in hits)
        {
            // A null from the cache (a definition search that returned nothing) is not a hit.
            if (result == null) continue;

            string key = GroupKey(database, result.SchemaName, result.ObjectName);
            if (!byObject.TryGetValue(key, out var list))
            {
                list = new List<SearchResult>();
                byObject[key] = list;
                databaseOf[key] = (database, databaseOrder);
                order.Add(key);
            }

            list.Add(result);
        }

        var groups = new List<SearchHitGroup>(order.Count);
        foreach (string key in order)
        {
            var list = byObject[key];
            var ranked = list
                .OrderByDescending(r => Score(term, ScoreText(r), wholeWord))
                .ThenByDescending(r => LocationWeight(r.MatchLocation))
                .ThenBy(r => r.MatchDetail?.Length ?? 0)
                .ThenBy(r => r.MatchDetail ?? "", StringComparer.OrdinalIgnoreCase)
                .ToList();

            var (database, databaseOrder) = databaseOf[key];
            groups.Add(new SearchHitGroup(database, databaseOrder, ranked,
                Score(term, ScoreText(ranked[0]), wholeWord), LocationWeight(ranked[0].MatchLocation)));
        }

        return groups
            .OrderByDescending(g => g.BestScore)
            .ThenByDescending(g => g.BestWeight)
            .ThenBy(g => g.DatabaseOrder)
            .ThenBy(g => TypeRank(g.EffectiveType))
            .ThenBy(g => g.SchemaName ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.ObjectName ?? "", StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The text a hit is ranked on: the name that matched, not the definition snippet — a snippet carries
    /// its own context and would score an exact name match as a mere substring.
    /// </summary>
    private static string ScoreText(SearchResult result)
    {
        if (string.Equals(result.MatchLocation, "ObjectName", StringComparison.OrdinalIgnoreCase))
            return result.ObjectName;
        if (string.Equals(result.MatchLocation, "ColumnName", StringComparison.OrdinalIgnoreCase))
            return result.MatchDetail;
        return result.MatchDetail ?? result.ObjectName;
    }

    private static string GroupKey(string database, string schema, string name) =>
        string.Join("\u0000", database ?? "", schema ?? "", name ?? "");
}