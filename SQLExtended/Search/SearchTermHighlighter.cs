using System;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;
using SQLExtended.Cache;

namespace SQLExtended.Search;

/// <summary>
/// AvalonEdit line transformer that highlights all occurrences of a search term
/// with a background color in the preview editor, by the same rule the search matched with
/// (<see cref="SearchTextMatcher"/>) — under whole word, <c>personal</c> stays unmarked when <c>person</c> is searched.
/// </summary>
internal sealed class SearchTermHighlighter : DocumentColorizingTransformer
{
    private string _searchTerm;

    private static readonly SolidColorBrush HighlightBrush =
        new(Color.FromArgb(0x60, 0xFF, 0xD7, 0x00)); // semi-transparent gold

    static SearchTermHighlighter()
    {
        HighlightBrush.Freeze();
    }

    public string SearchTerm
    {
        get => _searchTerm;
        set => _searchTerm = value;
    }

    public bool WholeWord { get; set; }

    /// <summary>Match the way the search did — under Wildcard, <c>person*</c> is a pattern, not seven literal characters.</summary>
    public bool Wildcard { get; set; }

    protected override void ColorizeLine(DocumentLine line)
    {
        if (string.IsNullOrEmpty(_searchTerm))
            return;

        string lineText = CurrentContext.Document.GetText(line);
        int startOffset = line.Offset;
        int index = 0;

        while (SearchTextMatcher.TryFind(lineText, _searchTerm, index, WholeWord, Wildcard, out int found, out int length))
        {
            base.ChangeLinePart(
                startOffset + found,
                startOffset + found + length,
                element => element.TextRunProperties.SetBackgroundBrush(HighlightBrush));

            // Advance past what actually matched: stepping by the pattern's length would leave the rest of a
            // wildcard's span unmarked and look for the next hit in the middle of the current one.
            index = found + Math.Max(1, length);
        }
    }
}
