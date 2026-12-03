using EnvDTE;
using Microsoft.VisualStudio.Shell;
using System;

namespace SQLExtended.History;

/// <summary>
/// Reads a query window's text. EnvDTE objects are apartment-bound, so every method here must run on the UI thread —
/// which is why the tracker reads the buffer there and hashes it somewhere else.
/// </summary>
internal static class DocumentText
{
    /// <summary>A window whose editor is the SQL editor, or an unsaved <c>.sql</c> document.</summary>
    public static bool IsSqlDocument(Document document)
    {
        if (document == null) return false;
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            string language = document.Language;
            if (!string.IsNullOrEmpty(language) && language.IndexOf("SQL", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return (document.Name ?? string.Empty).EndsWith(".sql", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>The whole buffer — a revision is the document, not the current selection.</summary>
    public static bool TryRead(Document document, out string text)
    {
        return TryRead(document, selectionOnly: false, out text);
    }

    /// <summary>The selection when there is one, otherwise the whole buffer — what SSMS itself runs.</summary>
    public static bool TryReadForExecution(Document document, out string text)
    {
        return TryRead(document, selectionOnly: true, out text);
    }

    private static bool TryRead(Document document, bool selectionOnly, out string text)
    {
        text = null;
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            if (!(document?.Object("TextDocument") is TextDocument doc)) return false;
            text = selectionOnly && !doc.Selection.IsEmpty
                ? doc.Selection.Text
                : doc.StartPoint.CreateEditPoint().GetText(doc.EndPoint);
            return text != null;
        }
        catch (Exception)
        {
            return false;
        }
    }
}