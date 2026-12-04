using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.Data;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SQLExtended.IntelliSense;

/// <summary>
/// MEF-exported provider for the SQL completion item manager. Runs before the
/// default so our ranking takes precedence for SQL buffers.
/// </summary>
[Export(typeof(IAsyncCompletionItemManagerProvider))]
[Name("SQLExtended SQL Completion Item Manager")]
[ContentType("SQL")]
[Order(Before = "default")]
internal sealed class SqlCompletionItemManagerProvider : IAsyncCompletionItemManagerProvider
{
    public IAsyncCompletionItemManager GetOrCreate(ITextView textView)
        => textView.Properties.GetOrCreateSingletonProperty(() => new SqlCompletionItemManager());
}

/// <summary>
/// Filters and scores completion items, and decides which row the list opens on.
///
/// <para>Every item gets one weighted score from <see cref="CompletionRanking"/> — the kind of match sets a
/// band, the quality of the match and the usage history move it inside that band. That replaced a ladder of
/// ranks, which could not express "this prefix matches several tables and I use one of them all day": every
/// prefix match scored alike and came back alphabetically, so the furniture never rose.</para>
///
/// <para>The bands exist so the small terms cannot overturn the name. A user who types <c>ProductList</c> in
/// full must see it first whatever they used ten minutes ago; a user who types <c>pro</c> wants their own
/// <c>ProductList</c> above the other twelve tables that also start with <c>pro</c>.</para>
/// </summary>
internal sealed class SqlCompletionItemManager : IAsyncCompletionItemManager
{
    public Task<ImmutableArray<CompletionItem>> SortCompletionListAsync(
        IAsyncCompletionSession session,
        AsyncCompletionSessionInitialDataSnapshot data,
        CancellationToken token)
    {
        // No typed text yet, so there is nothing to score: order the list the way the source built it and let
        // the first UpdateCompletionListAsync rank it once a character arrives.
        var sorted = data.InitialItemList
            .OrderBy(i => i.SortText ?? i.DisplayText, StringComparer.OrdinalIgnoreCase)
            .ToImmutableArray();
        return Task.FromResult(sorted);
    }

    public Task<FilteredCompletionModel> UpdateCompletionListAsync(
        IAsyncCompletionSession session,
        AsyncCompletionSessionDataSnapshot data,
        CancellationToken token)
    {
        string typedText = session.ApplicableToSpan.GetText(data.Snapshot) ?? string.Empty;

        // Read once per update, not per item. This runs on a worker thread, where SQLExtendedSettings.Current
        // must not be faulted in (Diagnostics/CLAUDE.md) - it cannot fault in here, because
        // SqlCompletionSource.InitializeCompletion read it on the UI thread to open this session.
        bool camelCase = Settings.SQLExtendedSettings.Current.CamelCaseMatching;
        bool fuzzy = Settings.SQLExtendedSettings.Current.FuzzyMatching;

        int contextCap = ContextCap(Settings.SQLExtendedSettings.Current.CompletionContextWeight);
        var scope = CompletionScope.Get(session.TextView.TextBuffer);
        if (contextCap > 0)
            CompletionUsagePersistence.EnsureLoaded(Settings.SQLExtendedSettings.Current.CompletionUsage);

        var now = DateTime.UtcNow;
        var scored = new List<ScoredItem>();
        foreach (var item in data.InitialSortedItemList)
        {
            if (string.IsNullOrEmpty(typedText))
            {
                scored.Add(new ScoredItem(item, 0));
                continue;
            }

            var match = CompletionRanking.Match(typedText, item.DisplayText, item.FilterText, camelCase, fuzzy);
            if (!match.Matched)
                continue;

            bool isAlias = IsAliasItem(item);

            // An alias takes the alias band whatever kind of match admitted it (a fuzzy-matched alias still
            // means more than an exactly typed table name), and it takes no usage context: usage is keyed by
            // name, so an alias "PIM" and a table called PIM would otherwise share one history.
            int context = 0;
            if (contextCap > 0 && !isAlias)
            {
                int usage = CompletionUsageStore.Instance.Score(scope.Server, scope.Database, item.DisplayText, now);
                context = Math.Min(contextCap, usage);
            }

            scored.Add(new ScoredItem(item, CompletionRanking.Score(match, typedText.Length, context, isAlias)));
        }

        if (scored.Count == 0)
        {
            // Nothing matches the typed text — dismiss so a commit char doesn't
            // accept some unrelated first item. The user can re-trigger completion
            // (Ctrl+Space) if they want to see the full list again.
            session.Dismiss();
            return Task.FromResult(new FilteredCompletionModel(
                ImmutableArray<CompletionItemWithHighlight>.Empty, 0, data.SelectedFilters,
                UpdateSelectionHint.SoftSelected, centerSelection: false, uniqueItem: null));
        }

        // Highest score first; the name breaks ties so equal scores still read alphabetically, which keeps a
        // plain prefix search looking exactly as it did before the scores existed.
        var ordered = scored
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Item.SortText ?? x.Item.DisplayText, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Item.DisplayText, StringComparer.OrdinalIgnoreCase)
            .ToList();

        int bestIdx = 0;

        var filtered = ordered
            .Select(x => new CompletionItemWithHighlight(x.Item))
            .ToImmutableArray();

        // Hard-select only when the user has typed the start of the best item's name. With nothing typed, or
        // when the best item merely contains the typed text (FROM inside DATEFROMPARTS, issue #11), or when a
        // usage history put a loosely matched name first, soft-select so finishing the word with Space does
        // not accept it.
        // The best-scoring item is always the hard-selected one: Enter must take it whatever kind of match it
        // is (issue: "no need for an exact match before the first item is selected"). Space is still guarded —
        // CompletionCommitRules.SpaceMayCommit rejects a non-word-start match in the commit manager — so the
        // hard selection cannot cost a word the user has already typed.
        var hint = UpdateSelectionHint.Selected;

        return Task.FromResult(new FilteredCompletionModel(
            filtered, bestIdx, data.SelectedFilters,
            hint, centerSelection: false, uniqueItem: null));
    }

    /// <summary>How many of the 70 context points the setting allows.</summary>
    private static int ContextCap(Settings.CompletionContextWeightLevel level) => level switch
    {
        Settings.CompletionContextWeightLevel.Off => 0,
        Settings.CompletionContextWeightLevel.Low => CompletionRanking.MaxContext / 2,
        _ => CompletionRanking.MaxContext,
    };

    /// <summary>
    /// True when the item inserts a table alias rather than a schema object, read from the
    /// <see cref="AliasCompletion.IsAliasKey"/> property <c>SqlCompletionSource.AppendAliasItems</c> sets.
    /// </summary>
    private static bool IsAliasItem(CompletionItem item)
        => item.Properties.TryGetProperty(AliasCompletion.IsAliasKey, out bool isAlias) && isAlias;

    private readonly struct ScoredItem
    {
        public ScoredItem(CompletionItem item, int score)
        {
            Item = item;
            Score = score;
        }

        public CompletionItem Item { get; }

        public int Score { get; }
    }
}