using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using ICSharpCode.AvalonEdit.Editing;
using Microsoft.Win32;
using SQLExtended.SchemaCompare.Engine;
using SQLExtended.Localization;

namespace SQLExtended.SchemaCompare.UI;

/// <summary>
/// The change script for what the compare found: which way, whether to drop, whether to wrap it in a transaction.
/// Regenerated on every choice; the text can be edited before it's copied or saved, and a regenerate asks first.
/// </summary>
public partial class ScriptWindow : Window
{
    private readonly List<CompareItem> _items;
    private readonly SchemaSet _left, _right;
    private readonly CompareOptions _compare;
    private readonly CompareSettings _settings;
    private readonly string _leftPath, _rightPath, _scope;
    private readonly bool _ready;
    private static string Plural(long n) => n == 1 || Loc.Instance.Language == Loc.SimplifiedChinese ? "" : "s";
    private bool _edited, _generating;
    private string _generated = "";

    internal ScriptWindow(List<CompareItem> items, SchemaSet left, SchemaSet right, CompareOptions compare, CompareSettings settings, string leftPath, string rightPath, string scope)
    {
        (_items, _left, _right, _compare, _settings, _leftPath, _rightPath, _scope) = (items, left, right, compare, settings, leftPath, rightPath, scope);
        InitializeComponent();

        (_settings.ScriptLeftToRight ? LeftToRight : RightToLeft).IsChecked = true;
        IncludeDrops.IsChecked = _settings.ScriptIncludeDrops;
        UseTransaction.IsChecked = _settings.ScriptUseTransaction;
        LeftToRight.ToolTip = Loc.Instance.Format("L_Script_for_the_target_0_97177ef5", rightPath);
        RightToLeft.ToolTip = Loc.Instance.Format("L_Script_for_the_source_0_94cd4fbc", leftPath);

        Editor.SetResourceReference(Control.BackgroundProperty, "SqlxSurface");
        Editor.SetResourceReference(Control.ForegroundProperty, "SqlxText");
        Editor.SetResourceReference(ICSharpCode.AvalonEdit.TextEditor.LineNumbersForegroundProperty, "SqlxTextMuted");
        Editor.TextArea.SetResourceReference(TextArea.SelectionBrushProperty, "SqlxSelection");
        Editor.TextArea.SetResourceReference(TextArea.SelectionForegroundProperty, "SqlxSelectionText");
        Editor.TextArea.SelectionBorder = null;
        Editor.Options.EnableHyperlinks = false;
        Editor.Options.EnableEmailHyperlinks = false;
        Editor.Options.HighlightCurrentLine = false;
        Editor.TextChanged += (_, _) => _edited = !_generating && Editor.Text != _generated;

        // AvalonEdit's highlighting colours are values, not resource references: swap the definition with the theme.
        var host = CompareHost.Current;
        EventHandler themeChanged = (_, _) => Editor.SyntaxHighlighting = SqlHighlighting.For(host.IsDark);
        themeChanged(null, EventArgs.Empty);
        host.ThemeChanged += themeChanged;
        Closed += (_, _) => host.ThemeChanged -= themeChanged;
        WindowTitleBar.Follow(this);

        _ready = true;
        Loaded += async (_, _) => await RegenerateAsync();
    }

    private async void OnOptionChanged(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _settings.ScriptLeftToRight = LeftToRight.IsChecked == true;
        _settings.ScriptIncludeDrops = IncludeDrops.IsChecked == true;
        _settings.ScriptUseTransaction = UseTransaction.IsChecked == true;
        _settings.Save();
        await RegenerateAsync();
    }

    private async Task RegenerateAsync()
    {
        if (_edited && MessageBox.Show(this, Loc.Instance["Msg_SchemaCompare_RegenerateConfirm"], Title,
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        var options = new ScriptOptions
        {
            LeftToRight = LeftToRight.IsChecked == true, IncludeDrops = IncludeDrops.IsChecked == true, UseTransaction = UseTransaction.IsChecked == true,
            LeftName = _leftPath, RightName = _rightPath,
        };
        TargetText.Text = Loc.Instance.Format("L_Run_against_the_0_1_2_2b1bd141",
            options.LeftToRight ? Loc.Instance["L_target_0e8a3ad9"] : Loc.Instance["L_source_828d338a"],
            options.LeftToRight ? _rightPath : _leftPath, _scope);
        StatusText.Text = Loc.Instance["L_Writing_the_script_8b9f4fca"];
        Cursor = System.Windows.Input.Cursors.AppStarting;

        try
        {
            var compare = _compare;
            var script = await Task.Run(() => ChangeScripter.Generate(_items, _left, _right, compare, options));
            _generating = true;
            _generated = script.Text;
            Editor.Text = script.Text;
            Editor.ScrollToHome();
            _edited = false;

            string onlyOnTarget = script.NotDropped.Count > 0 ? Loc.Instance.Format("L_0_only_in_the_target_and_left_alone_e8489993", script.NotDropped.Count) : "";
            StatusText.Text = Loc.Instance.Format("L_0_to_create_1_to_change_2_to_drop_3_Review_d034861f", script.Created, script.Altered, script.Dropped, onlyOnTarget);
            WarningText.Text = script.Warnings.Count == 0 ? "" : Loc.Instance.Format("L_0_warning_1_see_the_top_of_the_script_b8dd9c63", script.Warnings.Count, Plural(script.Warnings.Count));
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.Instance.Format("L_Couldn_t_write_the_script_0_39d12b5b", ex.Message);
        }
        finally
        {
            _generating = false;
            Cursor = null;
        }
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(Editor.Text);
        StatusText.Text = Loc.Instance["L_Copied_to_the_clipboard_fee2a7f7"];
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        string target = LeftToRight.IsChecked == true ? _rightPath : _leftPath;
        string name = Path.GetFileName((target ?? "").TrimEnd('\\', '/'));
        string stamp = DateTime.Now.ToString("yyyy-MM-dd HHmm");
        string fileName = string.IsNullOrEmpty(name) ? Loc.Instance["L_Change_script_756011cd"] + " " + stamp + ".sql" : Loc.Instance.Format("L_Change_script_for_0_1_sql_5f2af55e", name, stamp);
        var dialog = new SaveFileDialog
        {
            Title = Loc.Instance["L_Save_the_change_script_f4de3808"],
            Filter = Loc.Instance["L_SQL_scripts_sql_sql_All_files_90ca4429"],
            FileName = fileName,
        };
        if (!string.IsNullOrEmpty(_settings.ScriptFolder) && Directory.Exists(_settings.ScriptFolder)) dialog.InitialDirectory = _settings.ScriptFolder;
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            // With a BOM, so SSMS reads anything outside ASCII in the script as it was written.
            File.WriteAllText(dialog.FileName, Editor.Text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            _settings.ScriptFolder = Path.GetDirectoryName(dialog.FileName);
            _settings.Save();
            StatusText.Text = Loc.Instance.Format("L_Saved_0_6d7ea191", dialog.FileName);
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.Instance.Format("L_Couldn_t_save_0_75186118", ex.Message);
        }
    }
}
