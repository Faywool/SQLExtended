using EnvDTE;
using Microsoft.VisualStudio.CommandBars;
using SQLExtended.Localization;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using System;
using System.Collections.Generic;
using SQLExtended.Localization;
using System.ComponentModel.Design;
using System.Linq;
using Task = System.Threading.Tasks.Task;

namespace SQLExtended;

/// <summary>
/// Adds the top-level "SQLExtended" menu to the SSMS main menu bar at runtime.
///
/// SSMS 22's shell does not reliably merge the VSCT-declared top-level menu (the command table
/// merges without error yet the menu never renders, and only appeared once under a debugger-forced
/// rebuild). Rather than keep fighting the static command-table merge, we build the menu against the
/// live menu model via DTE <see cref="CommandBars"/> — the same "inject at runtime" approach
/// <see cref="ObjectExplorer.ObjectExplorerMenuService"/> uses for the Object Explorer tree.
///
/// Each item routes to the command that is already registered on the package's command service
/// (by <c>*Command.InitializeAsync</c>), so the existing handlers are reused as-is. Everything is
/// wrapped in try/catch and polls for the menu bar, so a failure here never crashes SSMS.
/// </summary>
internal static class MainMenuService
{
    private static readonly Guid CommandSet = new Guid("a1b2c3d4-e5f6-7890-abcd-123456789abc");
    private const string MenuCaption = "SQLExtended";
    private const string MenuBarName = "MenuBar";

    // Keep the event sinks alive: CommandBarEvents are held only weakly by the automation model, so
    // without a strong reference the GC collects them and the Click handlers silently stop firing.
    private static readonly List<CommandBarEvents> _eventSinks = new List<CommandBarEvents>();

    private static AsyncPackage _package;
    private static OleMenuCommandService _commandService;
    private static bool _built;

    /// <summary>
    /// One node of the menu: a command, a submenu, or a separator (both fields null).
    ///
    /// The menu used to be a flat list of thirty entries, which is a wall of text rather than a menu: the
    /// commands people reach for while reading a query belong on the top level, and everything else is a
    /// subject, not an item. View Schema left the menu entirely - it is on the editor's context menu and on
    /// Ctrl+Shift+D, and a viewer for the object under the cursor is not something to hunt for in a menu.
    /// Check for Updates moved into the Settings dialog, where the update settings already live.
    /// </summary>
    private sealed class MenuNode
    {
        public string Key;
        public int CommandId;
        public List<MenuNode> Children;

        public bool IsSeparator => Key == null && Children == null;
        public bool IsSubMenu => Children != null;
    }

    private static MenuNode Command(string key, int commandId) => new MenuNode { Key = key, CommandId = commandId };
    private static MenuNode Separator() => new MenuNode();
    private static MenuNode SubMenu(string key, params MenuNode[] children) => new MenuNode { Key = key, Children = new List<MenuNode>(children) };

    // Top level, in display order. A separator is drawn as a group break above the next control, at every
    // level. Keep SsmsSchemaViewerPackage.vsct's groups in the same order: that table does not render in
    // SSMS 22, but it is where the shortcuts are declared.
    private static readonly MenuNode[] Items =
    {
        // Things you do while reading a query, in the order you reach for them.
        Command("Menu_OpenDefinition", 0x0110),
        Command("Menu_LocateInObjectExplorer", 0x0120),
        Command("Menu_ExecuteCurrentStatement", 0x0280),
        Separator(),
        SubMenu("Menu_GroupFormat",
            Command("Menu_FormatSql", 0x0200),
            Command("Menu_FormatSelection", 0x0250),
            Command("Menu_FormatWith", 0x0260),
            Separator(),
            Command("Menu_UppercaseKeywords", 0x0270),
            Command("Menu_RemoveBrackets", 0x0271),
            Command("Menu_InsertSemicolons", 0x0272)),
        SubMenu("Menu_GroupEdit",
            Command("Menu_QualifyColumns", 0x0230),
            Command("Menu_AlignOn", 0x0240),
            Separator(),
            Command("Menu_ParseStatistics", 0x0d00)),
        Command("Menu_SchemaCompare", 0x0f30),
        SubMenu("Menu_GroupTools",
            Command("Menu_SqlSearch", 0x0400),
            Command("Menu_SqlHistory", 0x0700),
            Command("Menu_ScriptLibrary", 0x0900),
            Separator(),
            Command("Menu_ValidateSchemaReferences", 0x0a00),
            Command("Menu_ScriptCast", 0x0f40)),
        SubMenu("Menu_GroupGrid",
            Command("Menu_FindInResults", 0x0c20),
            Command("Menu_GoToColumn", 0x0c30),
            Command("Menu_GridAggregates", 0x0c10),
            Separator(),
            Command("Menu_CopyAsInFilter", 0x0c40),
            Command("Menu_ScriptResultsAsInsert", 0x0c00),
            Command("Menu_ExportToExcel", 0x0c50)),
        SubMenu("Menu_GroupMonitoring",
            Command("Menu_PerformanceMonitor", 0x0f00),
            Command("Menu_AgentJobs", 0x0f10),
            Separator(),
            Command("Menu_AlwaysOnMonitor", 0x0e00),
            Command("Menu_ReplicationMonitor", 0x0f20)),
        SubMenu("Menu_GroupCache",
            Command("Menu_SchemaCache", 0x0330),
            Separator(),
            Command("Menu_RefreshSchemaCache", 0x0300),
            Command("Menu_RefreshAllDatabases", 0x0310),
            Command("Menu_ClearSchemaCache", 0x0320)),
        Separator(),
        Command("Menu_EnvironmentTabs", 0x0505),
        Command("Menu_RegroupServersNow", 0x0b00),
        Separator(),
        SubMenu("Menu_GroupSettings",
            Command("Menu_SqlExtendedSettings", 0x0500),
            Separator(),
            Command("Menu_Formatter", 0x0210),
            Command("Menu_Snippets", 0x0220)),
    };

    /// <summary>
    /// Resolves the main menu bar and injects the SQLExtended menu. The menu bar may not be ready when
    /// the package loads, so we poll for a short while before giving up.
    /// </summary>
    public static async Task InitializeAsync(AsyncPackage package)
    {
        _package = package;
        _commandService = await package.GetServiceAsync(typeof(IMenuCommandService)) as OleMenuCommandService;

        for (int attempt = 0; attempt < 20 && !_built; attempt++)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (TryBuild())
                return;
            await Task.Delay(1000);
        }
    }

    private static bool TryBuild()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            if (!(Package.GetGlobalService(typeof(SDTE)) is DTE dte))
                return false;

            var commandBars = dte.CommandBars as CommandBars;
            var menuBar = commandBars?[MenuBarName];
            if (menuBar == null)
                return false;

            // Idempotent: remove any SQLExtended popup we (or a prior session) left behind.
            for (int i = menuBar.Controls.Count; i >= 1; i--)
            {
                var existing = menuBar.Controls[i];
                if (string.Equals(existing.Caption, MenuCaption, StringComparison.Ordinal))
                    existing.Delete(false);
            }

            var popup = (CommandBarPopup)menuBar.Controls.Add(
                MsoControlType.msoControlPopup, Type.Missing, Type.Missing, Type.Missing, true);
            popup.Caption = MenuCaption;

            AddNodes(dte, popup, Items);

            _built = true;
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SQLExtended] MainMenuService.TryBuild failed: {ex}");
            return false;
        }
    }

    /// <summary>
    /// Adds <paramref name="nodes"/> to <paramref name="parent"/>, recursing into submenus. A separator
    /// sets <c>BeginGroup</c> on the control that follows it, which is how every level draws its breaks.
    /// </summary>
    private static void AddNodes(DTE dte, CommandBarPopup parent, IReadOnlyList<MenuNode> nodes)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        bool pendingSeparator = false;

        foreach (var node in nodes)
        {
            if (node.IsSeparator)
            {
                pendingSeparator = true;
                continue;
            }

            CommandBarControl control;
            if (node.IsSubMenu)
            {
                var sub = (CommandBarPopup)parent.CommandBar.Controls.Add(
                    MsoControlType.msoControlPopup, Type.Missing, Type.Missing, Type.Missing, true);
                sub.Caption = Loc.Instance[node.Key];
                AddNodes(dte, sub, node.Children);
                control = sub;
            }
            else
            {
                control = AddCommandButton(dte, parent, node.Key, node.CommandId);
            }

            if (pendingSeparator)
            {
                control.BeginGroup = true;
                pendingSeparator = false;
            }
        }
    }

    private static CommandBarButton AddCommandButton(DTE dte, CommandBarPopup parent, string key, int commandId)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var button = (CommandBarButton)parent.CommandBar.Controls.Add(
            MsoControlType.msoControlButton, Type.Missing, Type.Missing, Type.Missing, true);
        button.Caption = Loc.Instance[key];
        button.Style = MsoButtonStyle.msoButtonCaption;
        // A runtime-built button shows no shortcut of its own, and the shortcut is how most of these are
        // reached - without it the menu is where people never learn there is one. But the command table's
        // ToolTipText already carries the chord for most editor commands, and the shell appends the live
        // binding to that ScreenTip itself, so setting it here for a tooltip that already names the chord
        // prints it twice. Leave such a tooltip alone.
        string shortcut = ShortcutText(dte, commandId);
        if (shortcut != null && !TooltipNamesShortcut(button.TooltipText, shortcut))
            button.ShortcutText = shortcut;

        var sink = (CommandBarEvents)dte.Events.CommandBarEvents[button];
        sink.Click += (object ctrl, ref bool handled, ref bool cancelDefault) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try { _commandService?.GlobalInvoke(new CommandID(CommandSet, commandId)); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[SQLExtended] menu invoke {commandId:X} failed: {ex}"); }
            handled = true;
        };
        _eventSinks.Add(sink);

        // Format With... is followed by its saved presets, which exist as commands but on no table of their own.
        if (commandId == FormatWithCommand.FormatWithCommandId)
            AddFormatPresets(dte, parent);

        return button;
    }

    /// <summary>The four Format Preset slots, as buttons under Format With... Each is its own command so it can be bound.</summary>
    private static void AddFormatPresets(DTE dte, CommandBarPopup parent)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var presets = Settings.SQLExtendedSettings.Load().GetFormatPresets();
        for (int slot = 0; slot < FormatWithCommand.PresetSlots; slot++)
        {
            string name = slot < presets.Count ? presets[slot].Name : Loc.Instance["Menu_NoPresetSaved"];
            int id = FormatWithCommand.FormatPreset1CommandId + slot;
            var button = AddCommandButton(dte, parent, "Menu_FormatPreset", id);
            // The preset's own name is data, not a catalogue string: only the caption around it is translated.
            button.Caption = Loc.Instance.Format("Menu_FormatPreset", slot + 1, name);
            if (slot == 0)
                button.BeginGroup = true;
        }
    }

    /// <summary>
    /// Every command on the menu with its current shortcuts, in menu order — what the Settings dialog's Keyboard Shortcuts
    /// tab lists, so the tab and the menu cannot disagree. A command with no binding has an empty list.
    /// Format Preset 1–4 follow Format With…, they are on no menu (they exist to be bound to a key), so this tab is the one
    /// place that shows which preset each slot holds and what, if anything, it is bound to.
    /// </summary>
    internal static List<(string Caption, IReadOnlyList<string> Shortcuts)> CommandShortcuts()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var dte = Package.GetGlobalService(typeof(SDTE)) as DTE;
        var rows = new List<(string, IReadOnlyList<string>)>();
        IReadOnlyList<string> Bound(int id) => dte == null ? Array.Empty<string>() : Shortcuts(dte, id);

        void Walk(IReadOnlyList<MenuNode> nodes)
        {
            foreach (var node in nodes)
            {
                if (node.IsSeparator)
                    continue;

                if (node.IsSubMenu)
                {
                    Walk(node.Children);
                    continue;
                }

                rows.Add((Loc.Instance[node.Key], Bound(node.CommandId)));

                if (node.CommandId == FormatWithCommand.FormatWithCommandId)
                {
                    var presets = Settings.SQLExtendedSettings.Load().GetFormatPresets();
                    for (int slot = 0; slot < FormatWithCommand.PresetSlots; slot++)
                    {
                        string name = slot < presets.Count ? presets[slot].Name : Loc.Instance["Menu_NoPresetSaved"];
                        rows.Add((Loc.Instance.Format("Menu_FormatPreset", slot + 1, name), Bound(FormatWithCommand.FormatPreset1CommandId + slot)));
                    }
                }
            }
        }

        Walk(Items);

        // Commands on no menu. View Schema left the main menu (it acts on the object under the cursor, and
        // lives on the editor's context menu and its chord), but a chord is exactly what this tab is for.
        foreach (var (key, id) in UnlistedCommands)
            rows.Add((Loc.Instance[key], Bound(id)));

        return rows;
    }

    /// <summary>Commands that exist, and can carry a chord, but appear on no menu of ours.</summary>
    private static readonly (string Key, int CommandId)[] UnlistedCommands =
    {
        ("Menu_ViewSchema", 0x0100),
    };

    /// <summary>The first of <see cref="Shortcuts"/>, for the menu item; null when the command has none.</summary>
    private static string ShortcutText(DTE dte, int commandId)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var shortcuts = Shortcuts(dte, commandId);
        return shortcuts.Count > 0 ? shortcuts[0] : null;
    }

    /// <summary>
    /// True when a tooltip already names the chord. Whitespace is ignored on both sides, so
    /// "Ctrl+K,Ctrl+Y" and "Ctrl+K, Ctrl+Y" - the two spellings a command table and a keyboard binding
    /// each use - count as the same chord.
    /// </summary>
    internal static bool TooltipNamesShortcut(string tooltip, string shortcut)
    {
        if (string.IsNullOrEmpty(tooltip) || string.IsNullOrEmpty(shortcut))
            return false;
        return WithoutWhitespace(tooltip).IndexOf(WithoutWhitespace(shortcut), StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static string WithoutWhitespace(string text)
    {
        var builder = new System.Text.StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (!char.IsWhiteSpace(c))
                builder.Append(c);
        }
        return builder.ToString();
    }

    /// <summary>
    /// The command's shortcuts as SSMS currently binds them ("Ctrl+K, Ctrl+Y"), read rather than hard-coded so a user's own
    /// reassignment shows. Query-editor scope first, as it wins at the keyboard; a chord bound in several scopes appears once.
    /// Within that scope a chord bound nowhere else leads, rather than whatever order SSMS returns the bindings in.
    /// </summary>
    private static IReadOnlyList<string> Shortcuts(DTE dte, int commandId)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var editor = new List<string>();
        var other = new List<string>();
        try
        {
            if (dte.Commands.Item(CommandSet.ToString("B"), commandId)?.Bindings is not object[] bindings)
                return editor;

            foreach (var binding in bindings)
            {
                // "Scope::Keys", e.g. "SQL Query Editor::Ctrl+K, Ctrl+A" or "Global::Ctrl+Shift+D"
                string text = binding as string;
                int split = text?.IndexOf("::", StringComparison.Ordinal) ?? -1;
                if (split < 0)
                    continue;
                string keys = text.Substring(split + 2);
                (text.StartsWith("SQL Query Editor", StringComparison.OrdinalIgnoreCase) ? editor : other).Add(keys);
            }
        }
        catch
        {
            // Fall through with whatever was read
        }
        var ordered = editor.Distinct().OrderBy(keys => other.Contains(keys)).ToList();
        foreach (var keys in other)
        {
            if (!ordered.Contains(keys))
                ordered.Add(keys);
        }
        return ordered;
    }
}