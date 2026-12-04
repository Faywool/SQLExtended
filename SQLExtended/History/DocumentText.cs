using System;
using System.Collections.Generic;
using EnvDTE;
using Microsoft.VisualStudio.Shell;

namespace SQLExtended.History;

/// <summary>
/// Reading the buffer and the caption out of a query window. Every capture path — the idle scan, an execution and a
/// document lifecycle event — reads through here, so the soft catches and the "selection or whole buffer" rule are
/// decided once instead of three times.
/// </summary>
internal static class DocumentText
{
    /// <summary>Whether a document is a query window: its language is SQL, or — for a scratch document — its name ends in .sql.</summary>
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

    /// <summary>The whole buffer, or null when the document is gone or has no text view.</summary>
    public static bool TryRead(Document document, out string text)
    {
        return TryRead(document, selectionOnly: false, out text);
    }

    /// <summary>The selection when there is one, otherwise the whole buffer. This is what F5 actually ran.</summary>
    public static bool TryReadForExecution(Document document, out string text)
    {
        return TryRead(document, selectionOnly: true, out text);
    }

    /// <summary>
    /// The name the user sees for the window. A saved tab's <c>Name</c> is its file name and an untitled tab's is
    /// <c>SQLQuery1.sql</c> — the latter is what the history list must show, because the only other name an untitled tab
    /// has is the <c>~vs….sql</c> scratch path under <c>%TEMP%</c>. Should the RDT hand back that scratch name as the
    /// document name, the window caption (<c>SQLQuery1.sql - SERVER (login (52))</c>) still starts with the title shown on
    /// the tab, so it is cut back to that instead. A background tab often has no <c>ActiveWindow</c>, so the document's
    /// own windows are asked as well; when none of them yields a usable title the result is empty, never the scratch
    /// name — the history list turns an empty name into "untitled".
    /// </summary>
    public static string Caption(Document document)
    {
        if (document == null) return null;
        ThreadHelper.ThrowIfNotOnUIThread();

        string name = null;
        try
        {
            name = (document.Name ?? string.Empty).Trim();
        }
        catch (Exception)
        {
        }

        if (!string.IsNullOrEmpty(name) && !ScriptIdentity.IsTemporaryPath(name)) return name;

        foreach (string caption in WindowCaptions(document))
        {
            string fromCaption = ScriptIdentity.TitleFromCaption(caption);
            if (!string.IsNullOrEmpty(fromCaption) && !ScriptIdentity.IsTemporaryPath(fromCaption)) return fromCaption;
        }

        return string.Empty;
    }

    /// <summary>
    /// The captions of the windows that show a document, the active one first. <c>Document.ActiveWindow</c> is null when
    /// the tab is not in front, and the only other handle on it is the document's own windows; a window that throws or
    /// carries no caption is skipped rather than failing the name.
    /// </summary>
    private static IEnumerable<string> WindowCaptions(Document document)
    {
        var captions = new List<string>(2);
        try
        {
            string active = document.ActiveWindow?.Caption;
            if (!string.IsNullOrEmpty(active)) captions.Add(active);
        }
        catch (Exception)
        {
        }

        try
        {
            foreach (Window window in document.Windows)
            {
                string caption;
                try
                {
                    caption = window?.Caption;
                }
                catch (Exception)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(caption)) captions.Add(caption);
            }
        }
        catch (Exception)
        {
        }

        return captions;
    }

    private static bool TryRead(Document document, bool selectionOnly, out string text)
    {
        text = null;
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            if (!(document?.Object("TextDocument") is TextDocument textDocument)) return false;
            text = selectionOnly && !textDocument.Selection.IsEmpty
                ? textDocument.Selection.Text
                : textDocument.StartPoint.CreateEditPoint().GetText(textDocument.EndPoint);
            return text != null;
        }
        catch (Exception)
        {
            return false;
        }
    }
}