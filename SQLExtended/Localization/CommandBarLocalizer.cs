using EnvDTE;
using Microsoft.VisualStudio.CommandBars;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using System;
using System.Text;
using Task = System.Threading.Tasks.Task;

namespace SQLExtended.Localization;

/// <summary>
/// Rewrites the SQLExtended toolbar's captions and ScreenTips in the language the settings chose. A toolbar is
/// the one place where the command table's own text cannot be replaced at run time: the <c>TextChanges</c>
/// command flag (which is what makes <see cref="OleMenuCommand.Text"/> reach a menu) is not honoured for toolbar
/// controls, so the shell keeps painting the satellite table's language there. The DTE automation model can
/// change the merged controls directly — their Caption/TooltipText are writable, and the shell repaints at once.
/// <para>
/// The controls expose no command identity (Id is 0, OnAction and Tag are empty for a package's merged buttons),
/// so each is found by the caption the shell rendered, in either language. Nothing is written when the caption
/// already speaks the selected language, which leaves an all-English or all-Chinese shell exactly as the command
/// table rendered it.
/// </para>
/// </summary>
internal static class CommandBarLocalizer
{
    private const string ToolbarName = "SQLExtended";
    private const int Attempts = 20;

    // Order matches the toolbar's placements; the lookup does not rely on it, but it keeps the log readable.
    private static readonly (string CaptionKey, string TooltipKey)[] Buttons =
    {
        ("Menu_RefreshSchemaCache", "Tooltip_RefreshSchemaCache"),
        ("Menu_SqlSearch", "Tooltip_SqlSearch"),
        ("Menu_FormatSql", "Tooltip_FormatSql"),
        ("Menu_SqlHistory", "Tooltip_SqlHistory"),
        ("Menu_SqlExtendedSettings", "Tooltip_SqlExtendedSettings"),
    };

    /// <summary>
    /// Applies the toolbar text once the shell has built it. The toolbar is created lazily (it is hidden until
    /// the user shows it, and the table is merged after the package loads), so the first attempts can miss it.
    /// </summary>
    public static async Task InitializeAsync(AsyncPackage package)
    {
        for (int attempt = 1; attempt <= Attempts; attempt++)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            try
            {
                if (TryApply()) return;
            }
            catch (Exception ex)
            {
                // A COM failure here would fail identically on every retry.
                Diagnostics.SQLExtendedLog.Warning("CommandBarLocalizer", "Toolbar localization failed", ex);
                return;
            }

            if (attempt < Attempts) await Task.Delay(1000);
        }

        Diagnostics.SQLExtendedLog.Info("CommandBarLocalizer", $"Gave up after {Attempts} s: the SQLExtended toolbar was not found, or some of its controls were not; those keep the shell's text");
    }

    private static bool TryApply()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (!(Package.GetGlobalService(typeof(SDTE)) is DTE dte)) return false;
        if (!(dte.CommandBars is CommandBars bars)) return false;

        CommandBar toolbar = FindToolbar(bars);
        if (toolbar == null) return false;

        int count = toolbar.Controls.Count;
        if (count == 0) return false; // the bar exists before its buttons do

        int localized = 0;
        int unknown = 0;
        foreach ((string captionKey, string tooltipKey) in Buttons)
        {
            CommandBarControl control = FindControl(toolbar, captionKey);
            if (control == null)
            {
                unknown++;
                continue;
            }

            string target = Loc.Instance[captionKey];
            if (SameCaption(control.Caption, target)) continue; // the table already speaks the selected language

            // FindControl matched either spelling, so an unmatched target means the caption is English.
            control.Caption = target;
            control.TooltipText = Loc.Instance[tooltipKey];
            localized++;
        }

        if (localized > 0)
            Diagnostics.SQLExtendedLog.Info("CommandBarLocalizer", $"Localized {localized} of {Buttons.Length} toolbar controls");
        if (unknown > 0)
            Diagnostics.SQLExtendedLog.Info("CommandBarLocalizer", $"{unknown} toolbar controls were not found by either caption; left unlocalized");

        // Not "true" while controls are missing: the bar is merged button by button, and the first poll can see some
        // of them. Returning true here ended the retry after one second, so a button that appeared later — or one
        // whose caption had not turned up yet — stayed in the shell's language for the whole session.
        return unknown == 0;
    }

    private static CommandBar FindToolbar(CommandBars bars)
    {
        CommandBar direct = null;
        try
        {
            // The run-time top-level menu is also called "SQLExtended", so this lookup can hand back a popup.
            direct = bars[ToolbarName];
        }
        catch (Exception)
        {
            // Not created yet.
        }

        if (direct == null) return null;
        if (IsToolbar(direct)) return direct;

        for (int i = 1; i <= bars.Count; i++)
        {
            try
            {
                CommandBar candidate = bars[i];
                if (IsToolbar(candidate)) return candidate;
            }
            catch (Exception)
            {
                // A bar that cannot be read is not the one we need.
            }
        }

        return null;
    }

    private static bool IsToolbar(CommandBar bar) =>
        bar != null
        && bar.Type == MsoBarType.msoBarTypeNormal
        && string.Equals(bar.Name, ToolbarName, StringComparison.Ordinal);

    private static CommandBarControl FindControl(CommandBar bar, string captionKey)
    {
        // Three spellings, not two: the shell paints the caption from the satellite table chosen by *its* UI
        // culture, which is neither the setting's language nor English when the two differ — a Chinese SSMS with
        // English selected in our settings paints 中文 here while the menu (TextChanges) already reads English.
        string target = Loc.Instance[captionKey];
        string english = Loc.Instance.EnglishText(captionKey);
        string chinese = Loc.TextFor(Loc.SimplifiedChinese, captionKey);

        for (int i = 1; i <= bar.Controls.Count; i++)
        {
            CommandBarControl control;
            try
            {
                control = bar.Controls[i];
            }
            catch (Exception)
            {
                continue;
            }

            if (control == null) continue;
            if (SameCaption(control.Caption, target)
                || SameCaption(control.Caption, english)
                || SameCaption(control.Caption, chinese))
            {
                return control;
            }
        }

        return null;
    }

    private static bool SameCaption(string rendered, string expected)
    {
        if (string.IsNullOrEmpty(rendered) || string.IsNullOrEmpty(expected)) return false;
        return string.Equals(NormalizeCaption(rendered), NormalizeCaption(expected), StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeCaption(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c == '&') continue; // accelerator marker, not part of the caption
            if (c == '\u2026') builder.Append("...");
            else builder.Append(c);
        }

        return builder.ToString().Trim();
    }
}