using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.Data;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;
using System;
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
/// Filters and ranks completion items with a preference for exact object-name
/// matches. Without this, when typing "TimesheetItem" both "TimesheetItem" and
/// "TimesheetItem_BU" score as substring matches and the default item manager
/// can pick the wrong one as the preselected best match.
/// </summary>
internal sealed class SqlCompletionItemManager : IAsyncCompletionItemManager
{
    public Task<ImmutableArray<CompletionItem>> SortCompletionListAsync(
        IAsyncCompletionSession session,
        AsyncCompletionSessionInitialDataSnapshot data,
        CancellationToken token)
    {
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

        // Read once per update, not per item. This runs on a worker thread, where
        // SQLExtendedSettings.Current must not be faulted in (Diagnostics/CLAUDE.md) - it cannot be here,
        // because SqlCompletionSource.InitializeCompletion read it on the UI thread to open this session.
        bool camelCase = Settings.SQLExtendedSettings.Current.CamelCaseMatching;
        bool fuzzy = Settings.SQLExtendedSettings.Current.FuzzyMatching;

        // Score every item against the typed text
        var scored = data.InitialSortedItemList
            .Select(item => new { Item = item, Score = Score(item, typedText, camelCase, fuzzy) })
            .Where(x => x.Score.Matched)
            .ToList();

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

        // Order by rank, then by the quality of the match, then alphabetically. Before this, the list kept the
        // alphabetical order it started in and only the selection respected the rank: a fuzzy search answered
        // with the same rows in catalog order, which reads as "the ranking does not do anything". Items of the
        // same rank and quality still come back alphabetically, so a plain prefix search looks unchanged.
        var ordered = scored
            .OrderBy(x => x.Score.Rank)
            .ThenByDescending(x => x.Score.Quality)
            .ThenBy(x => x.Item.SortText ?? x.Item.DisplayText, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // The best item is now the first one; the comparison that used to live here would have to agree with
        // the ordering above or the list and the selection would name different items.
        int bestIdx = 0;

        var filtered = ordered
            .Select(x => new CompletionItemWithHighlight(x.Item))
            .ToImmutableArray();

        // Hard-select only when the user has typed the start of the best item's name. With nothing typed, or when
        // the best item merely contains the typed text (FROM inside DATEFROMPARTS, issue #11), soft-select so
        // finishing the word with Space does not accept it.
        var best = ordered[bestIdx].Item;
        var hint = CompletionCommitRules.IsWordStartMatch(typedText, best.DisplayText, best.FilterText)
            ? UpdateSelectionHint.Selected
            : UpdateSelectionHint.SoftSelected;

        return Task.FromResult(new FilteredCompletionModel(
            filtered, bestIdx, data.SelectedFilters,
            hint, centerSelection: false, uniqueItem: null));
    }

    private struct MatchScore
    {
        public bool Matched;
        public int Rank; // lower is better
        public int Quality; // higher is better, only set where a rank holds more than one kind of match
    }

    /// <summary>
    /// Ranks an item against typed text. Lower rank wins.
    /// Exact name match beats prefix match beats substring match beats a camelCase hump match beats a
    /// subsequence match (characters typed in order, some skipped: "prolist" → ProductList).
    /// </summary>
    private static MatchScore Score(CompletionItem item, string typed, bool camelCase, bool fuzzy)
    {
        // Empty query — everything matches, keep original sort order
        if (string.IsNullOrEmpty(typed))
            return new MatchScore { Matched = true, Rank = 100 };

        string display = item.DisplayText ?? string.Empty;
        string filter = item.FilterText ?? display;

        // The "primary name" is the part after the last dot (e.g., "dbo.Table" → "Table").
        string primaryName = display;
        int dotIdx = display.LastIndexOf('.');
        if (dotIdx >= 0 && dotIdx + 1 < display.Length)
            primaryName = display.Substring(dotIdx + 1);

        // 0: exact match on display text (e.g., typed "dbo.TimesheetItem")
        if (string.Equals(display, typed, StringComparison.OrdinalIgnoreCase))
            return new MatchScore { Matched = true, Rank = 0 };

        // 1: exact match on primary name (e.g., typed "TimesheetItem" → "TimesheetItem" wins over "TimesheetItem_BU")
        if (string.Equals(primaryName, typed, StringComparison.OrdinalIgnoreCase))
            return new MatchScore { Matched = true, Rank = 1 };

        // 2: prefix match on display text
        if (display.StartsWith(typed, StringComparison.OrdinalIgnoreCase))
            return new MatchScore { Matched = true, Rank = 2 };

        // 3: prefix match on primary name
        if (primaryName.StartsWith(typed, StringComparison.OrdinalIgnoreCase))
            return new MatchScore { Matched = true, Rank = 3 };

        // 4: substring in primary name
        if (primaryName.IndexOf(typed, StringComparison.OrdinalIgnoreCase) >= 0)
            return new MatchScore { Matched = true, Rank = 4 };

        // 5: substring anywhere in filter text
        if (filter.IndexOf(typed, StringComparison.OrdinalIgnoreCase) >= 0)
            return new MatchScore { Matched = true, Rank = 5 };

        // 6: camelCase hump match ("OD" -> "OrderDetails", "od" -> "order_details"). Last, and only when the
        // setting is on: it is the loosest rule here, and every item it admits is one the five rules above
        // already rejected, so it can only ever add to the bottom of the list. Off, a typed string matching
        // nothing still dismisses the session - the pre-existing behaviour, which must not change for anyone
        // who did not ask for hump matching.
        if (camelCase && SqlCompletionContext.IsCamelCaseMatch(typed, primaryName))
            return new MatchScore { Matched = true, Rank = 6 };

        // 7: subsequence — every typed character appears in the name, in order, with characters skipped
        // between them ("prolist" → ProductList, "bprm" → BS_ProductReleaseMapping). The loosest rule in the
        // list, so it ranks below the hump rule and below everything else. Every item it admits shares this
        // rank, so the score it returns orders them among themselves: a match that starts the name, lands on
        // word boundaries and keeps its characters together beats one whose letters are merely present. That
        // ordering is what the caller sorts by — without it, the four tables "bprm" matches would come back
        // alphabetically, which is not an answer to a fuzzy search. Best-effort (soft) selection only, so
        // Space cannot commit a name the user has not actually started typing.
        if (fuzzy)
        {
            int quality = SqlCompletionContext.MatchSubsequence(typed, primaryName);
            if (quality > 0)
                return new MatchScore { Matched = true, Rank = 7, Quality = quality };
        }

        return new MatchScore { Matched = false };
    }
}
