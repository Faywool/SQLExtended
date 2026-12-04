using System;
using System.Collections.Generic;

namespace SQLExtended.IntelliSense;

/// <summary>
/// Table aliases as completion candidates. An alias is the one name a statement declares for itself, and it
/// is the name people type — <c>ON PL.Id = pim</c> wants <c>PIM</c>, not the columns offered as <c>PIM.Id</c>
/// — so aliases rank in their own band (<see cref="CompletionRanking.AliasScore"/>) rather than by how well
/// the typed word happens to match them.
///
/// <para>Two things decide whether an alias may be offered, and both are here rather than in
/// <c>SqlCompletionSource</c> so the test project can reach them:</para>
/// <list type="bullet">
/// <item><description><b>Position.</b> An alias is only a valid thing to type in the column/expression
/// positions — after <c>ON</c>, <c>WHERE</c>, <c>SELECT</c>, <c>AND</c>, a comparison, an opening parenthesis
/// or a comma. After <c>FROM</c> or <c>JOIN</c> the next word is an object name, and an alias offered there
/// inserts <c>FROM PL</c>, which does not parse. The analyzer already names both of those positions
/// (<see cref="SqlContextAnalyzer.CompletionType.ColumnInContext"/> and
/// <see cref="SqlContextAnalyzer.CompletionType.JoinOnCondition"/>), so no new pattern is needed — the same
/// reasoning <c>JoinClauseBuilder.IsJoinTarget</c> uses for the word JOIN, applied to its opposite.</description></item>
/// <item><description><b>Scope.</b> Only aliases the current statement declares, taken from the table
/// references <see cref="AliasResolver"/> parses. An alias from another statement is not in scope, and the
/// name would fail at execution.</description></item>
/// </list>
///
/// <para>An item built from these rows carries <see cref="IsAliasKey"/> in its Properties, the way snippet
/// and parameter items are marked: <c>SqlCompletionItemManager</c> reads it for the band and
/// <c>SqlCompletionCommitManager</c> for the usage history. Whether the match happened at all is still
/// decided by <see cref="CompletionRanking.Match"/>, so the two guards on the loose kinds apply unchanged —
/// a two-character subsequence is not a match, and the first typed character must open the name.</para>
///
/// <para>The issue #11 rule keeps working without a special case: an alias typed from its beginning is a
/// word-start match, so Space may commit it, while a mid-word match is still refused by
/// <see cref="CompletionCommitRules"/>.</para>
/// </summary>
internal static class AliasCompletion
{
    /// <summary>
    /// The item property that marks a completion item as a table alias. Read by
    /// <c>SqlCompletionItemManager</c> (for <see cref="CompletionRanking.AliasScore"/>) and by
    /// <c>SqlCompletionCommitManager</c> (an alias is not a schema object, so it records no usage).
    /// </summary>
    internal const string IsAliasKey = "IsAlias";

    private static readonly IReadOnlyList<AliasResolver.TableReference> None = Array.Empty<AliasResolver.TableReference>();

    /// <summary>
    /// True in the positions where an alias is a valid thing to type: the column/expression positions of the
    /// current statement. <c>FROM</c> and <c>JOIN</c> report <see cref="SqlContextAnalyzer.CompletionType.TableName"/>
    /// and are deliberately not in this set — the next word there is an object name.
    /// </summary>
    internal static bool IsAliasPosition(SqlContextAnalyzer.CompletionType type)
        => type == SqlContextAnalyzer.CompletionType.ColumnInContext || type == SqlContextAnalyzer.CompletionType.JoinOnCondition;

    /// <summary>
    /// The aliases of the statement's table references, in the order they are declared, when the cursor is in
    /// an alias position. Empty everywhere else — including in a <c>FROM</c>/<c>JOIN</c> object position where
    /// the same aliases are still in scope but an alias is not what may be typed next. At most one row per
    /// name: two references cannot carry the same alias in SQL that parses, and one item per name keeps the
    /// list from showing the same alias twice.
    /// </summary>
    internal static IReadOnlyList<AliasResolver.TableReference> InScope(
        SqlContextAnalyzer.AnalysisResult analysis,
        IReadOnlyList<AliasResolver.TableReference> tables)
    {
        if (analysis == null || tables == null || tables.Count == 0 || !IsAliasPosition(analysis.Type))
            return None;

        List<AliasResolver.TableReference> aliases = null;
        HashSet<string> seen = null;
        foreach (var table in tables)
        {
            if (table == null || string.IsNullOrEmpty(table.Alias))
                continue;

            seen ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!seen.Add(table.Alias))
                continue;

            (aliases ??= new()).Add(table);
        }

        return aliases ?? None;
    }
}