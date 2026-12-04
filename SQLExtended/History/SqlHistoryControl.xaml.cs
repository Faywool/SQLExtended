using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio.Shell;
using SQLExtended.History.Models;
using SQLExtended.Localization;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SQLExtended.History;

public partial class SqlHistoryControl : UserControl
{
    private System.Windows.Threading.DispatcherTimer _debounceTimer;
    private List<HistoryScriptViewModel> _scripts = new();
    private List<HistoryItemViewModel> _revisions = new();
    private bool _reloading;

    public SqlHistoryControl()
    {
        InitializeComponent();
        InitializeSyntaxHighlighting();

        _debounceTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _debounceTimer.Tick += (s, e) => { _debounceTimer.Stop(); ReloadResults(); };

        Loaded += (s, e) =>
        {
            SearchTextBox.Focus();
            ReloadResults();
        };

        HistoryService.Instance.SnapshotAdded += OnSnapshotAdded;
    }

    private void OnSnapshotAdded(object sender, HistorySnapshot e)
    {
        // Auto-refresh both panes when new snapshots arrive.
        Dispatcher.BeginInvoke(new Action(ReloadResults));
    }

    private void InitializeSyntaxHighlighting()
    {
        // The embedded T-SQL definition, recoloured for a light theme and re-applied on a switch.
        Theme.TsqlHighlighting.Attach(PreviewEditor);
    }

    // --- Loading + filtering ---

    private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _debounceTimer.Stop();
        _debounceTimer.Start();
    }

    private void SearchTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _debounceTimer.Stop();
            ReloadResults();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SearchTextBox.Clear();
            ReloadResults();
            e.Handled = true;
        }
    }

    private void DateFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Fires once during XAML parse (IsSelected="True" on a ComboBoxItem) before
        // other named controls exist. The Loaded handler will do the initial reload.
        if (!IsLoaded) return;
        ReloadResults();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => ReloadResults();

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        SearchTextBox.Clear();
        ReloadResults();
        SearchTextBox.Focus();
    }

    private DateTime? GetDateFilterCutoff()
    {
        int idx = DateFilterCombo.SelectedIndex;
        return idx switch
        {
            0 => DateTime.UtcNow.Date,
            1 => DateTime.UtcNow.AddDays(-7),
            2 => DateTime.UtcNow.AddDays(-30),
            _ => (DateTime?)null
        };
    }

    private void ReloadResults()
    {
        if (_reloading) return;
        _reloading = true;
        try
        {
            string term = SearchTextBox.Text?.Trim();
            var since = GetDateFilterCutoff();
            string previousScriptKey = (ScriptsList.SelectedItem as HistoryScriptViewModel)?.ScriptKey;
            long? previousRevisionId = (RevisionsList.SelectedItem as HistoryItemViewModel)?.Id;

            // The master list is one row per script, aggregated in SQLite; no revision text is read here.
            var summaries = HistoryService.Instance.QueryScripts(term, since, 500);
            _scripts = summaries.Select(s => new HistoryScriptViewModel(s)).ToList();
            ScriptsList.ItemsSource = _scripts;
            CountText.Text = Loc.Instance.Format("History_ScriptCount", _scripts.Count, Plural(_scripts.Count));
            StatusText.Text = HistoryService.Instance.IsInitialized
                ? Loc.Instance.Format("History_Database", HistoryService.Instance.DatabasePath)
                : Loc.Instance["History_Disabled"];

            // Keep the selected script across a refresh; fall back to the first one when it is gone or on first load.
            var selected = previousScriptKey == null
                ? null
                : _scripts.FirstOrDefault(s => string.Equals(s.ScriptKey, previousScriptKey, StringComparison.Ordinal));
            selected ??= _scripts.FirstOrDefault();

            if (selected == null)
            {
                LoadRevisions(null, null);
                return;
            }

            ScriptsList.SelectedItem = selected;
            ScriptsList.ScrollIntoView(selected);
            LoadRevisions(selected, previousRevisionId);
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.Instance.Format("History_LoadError", ex.Message);
        }
        finally
        {
            _reloading = false;
        }
    }

    private void ScriptsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // ReloadResults restores the selection itself and then calls LoadRevisions with the revision to keep.
        if (_reloading) return;
        LoadRevisions(ScriptsList.SelectedItem as HistoryScriptViewModel, null);
    }

    /// <summary>
    /// Loads the selected script's revisions, newest first, and previews the revision it had selected if that one is
    /// still in the chain — otherwise the newest. Only this script's rows are read, and without their text.
    /// </summary>
    private void LoadRevisions(HistoryScriptViewModel script, long? preferredRevisionId)
    {
        try
        {
            if (script == null)
            {
                _revisions = new List<HistoryItemViewModel>();
                RevisionsList.ItemsSource = _revisions;
                RevisionsHeader.Text = Loc.Instance["History_SelectScript"];
                RevisionsCountText.Text = string.Empty;
                ClearPreview();
                return;
            }

            var snapshots = HistoryService.Instance.GetRevisions(script.ScriptKey, 500);
            _revisions = snapshots.Select(s => new HistoryItemViewModel(s)).ToList();
            RevisionsList.ItemsSource = _revisions;
            RevisionsHeader.Text = Loc.Instance.Format("History_RevisionsFor", script.DocumentTitle);
            RevisionsCountText.Text = Loc.Instance.Format("History_RevisionCount", _revisions.Count, Plural(_revisions.Count));

            HistoryItemViewModel pick = null;
            if (preferredRevisionId.HasValue)
                pick = _revisions.FirstOrDefault(r => r.Id == preferredRevisionId.Value);
            pick ??= _revisions.FirstOrDefault();

            if (pick == null)
            {
                ClearPreview();
                return;
            }

            RevisionsList.SelectedItem = pick;
            RevisionsList.ScrollIntoView(pick);
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.Instance.Format("History_LoadError", ex.Message);
        }
    }

    private void ClearPreview()
    {
        PreviewEditor.Text = string.Empty;
        PreviewHeader.Text = Loc.Instance["History_SelectSnapshot"];
    }

    private HistoryItemViewModel SelectedRevision => RevisionsList.SelectedItem as HistoryItemViewModel;

    private void RevisionsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var vm = SelectedRevision;
        if (vm == null) { ClearPreview(); return; }

        try
        {
            var full = HistoryService.Instance.GetById(vm.Id);
            PreviewEditor.Text = full?.Text ?? "";
            PreviewHeader.Text = vm.DetailHeader;
        }
        catch (Exception ex)
        {
            PreviewEditor.Text = Loc.Instance.Format("History_PreviewError", ex.Message);
        }
    }

    private void RevisionsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        OpenInNewWindow_Click(sender, null);
    }

    // --- Actions ---

    private void OpenInNewWindow_Click(object sender, RoutedEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var vm = SelectedRevision;
        if (vm == null) return;

        try
        {
            var full = HistoryService.Instance.GetById(vm.Id);
            if (full == null) return;

            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                OpenTextInNewQueryWindow(full.Text);
            });
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.Instance.Format("History_OpenError", ex.Message);
        }
    }

    private static void OpenTextInNewQueryWindow(string text)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        var dte = (DTE2)Package.GetGlobalService(typeof(DTE));
        if (dte == null) return;

        // Write the snapshot to a temp .sql file and open it — this makes SSMS treat it as a SQL
        // query window (with T-SQL syntax highlighting and execute support) instead of a plain text doc.
        string tempPath = null;
        try
        {
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SQLExtended", "History");
            System.IO.Directory.CreateDirectory(dir);
            tempPath = System.IO.Path.Combine(dir, $"History_{DateTime.Now:yyyyMMdd_HHmmss_fff}.sql");
            System.IO.File.WriteAllText(tempPath, text ?? "", new System.Text.UTF8Encoding(false));

            dte.ItemOperations.OpenFile(tempPath, EnvDTE.Constants.vsViewKindTextView);
        }
        catch
        {
            try { System.Windows.Clipboard.SetText(text); } catch { }
        }
    }

    private void CopyText_Click(object sender, RoutedEventArgs e)
    {
        var vm = SelectedRevision;
        if (vm == null) return;
        try
        {
            var full = HistoryService.Instance.GetById(vm.Id);
            if (full != null) System.Windows.Clipboard.SetText(full.Text ?? "");
            StatusText.Text = Loc.Instance["History_Copied"];
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.Instance.Format("History_CopyError", ex.Message);
        }
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        var vm = SelectedRevision;
        if (vm == null) return;
        try
        {
            HistoryService.Instance.DeleteById(vm.Id);
            // Both panes come from the store, so this refreshes the chain, the counts, and drops the script row when
            // its last revision is gone.
            ReloadResults();
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.Instance.Format("History_DeleteError", ex.Message);
        }
    }

    private static string Plural(long n) => n == 1 || Loc.Instance.Language == Loc.SimplifiedChinese ? "" : "s";
}

/// <summary>Master-list row: one script, without any of its revision text.</summary>
public sealed class HistoryScriptViewModel
{
    public HistoryScriptViewModel(HistoryScriptSummary summary)
    {
        ScriptKey = summary.ScriptKey;
        DocumentTitle = DisplayTitle(summary);
        ServerDisplay = string.IsNullOrWhiteSpace(summary.ServerName) ? "\u2014" : summary.ServerName;
        RevisionCount = summary.RevisionCount;
        RevisionCountDisplay = Loc.Instance.Format("History_RevisionCount", summary.RevisionCount, Plural(summary.RevisionCount));

        var local = summary.LastUsedUtc.ToLocalTime();
        LastUsedDisplay = local.ToString(IsToday(local) ? "HH:mm:ss" : "MMM d HH:mm");
        FullLastUsedDisplay = local.ToString("yyyy-MM-dd HH:mm:ss");
    }

    public string ScriptKey { get; }
    public string DocumentTitle { get; }
    public string ServerDisplay { get; }
    public int RevisionCount { get; }
    public string RevisionCountDisplay { get; }
    public string LastUsedDisplay { get; }
    public string FullLastUsedDisplay { get; }

    private static bool IsToday(DateTime local) => local.Date == DateTime.Now.Date;

    /// <summary>
    /// The same name rule the revision rows use: the stored title, else the saved file's last segment, else "Untitled
    /// query" — never the <c>~vs….sql</c> scratch name.
    /// </summary>
    private static string DisplayTitle(HistoryScriptSummary summary)
    {
        string title = ScriptIdentity.StoredDisplayName(summary.DocumentPath, summary.DocumentTitle);
        return string.IsNullOrEmpty(title) ? Loc.Instance["History_UntitledQuery"] : title;
    }

    private static string Plural(long n) => n == 1 || Loc.Instance.Language == Loc.SimplifiedChinese ? "" : "s";
}

/// <summary>Detail-list row: one revision, without its text (the preview reads that on selection).</summary>
public sealed class HistoryItemViewModel
{
    // "Edit #12" / "Execution #13": the localized kind word, then the revision number in the chain.
    private const string RevisionFormat = "L_0____1_5de6c3c1";

    public HistoryItemViewModel(HistorySnapshot snap)
    {
        Id = snap.Id;
        DocumentTitle = DisplayTitle(snap);
        var local = snap.CapturedAtUtc.ToLocalTime();
        TimeDisplay = local.ToString(IsToday(local) ? "HH:mm:ss" : "MMM d HH:mm");
        FullTimeDisplay = local.ToString("yyyy-MM-dd HH:mm:ss");
        LengthDisplay = FormatLength(snap.TextLength);
        IsExecution = snap.Kind == HistorySnapshotKind.Execution;
        Revision = snap.Revision;
        KindLabel = Loc.Instance[IsExecution ? "L_Execution_6d525b71" : "L_Edit_5301648d"];
        BadgeDisplay = Revision > 0 ? Loc.Instance.Format(RevisionFormat, KindLabel, Revision) : KindLabel;
        DetailHeader = $"{DocumentTitle} — {BadgeDisplay} — {FullTimeDisplay}";
    }

    public long Id { get; }
    public string DocumentTitle { get; }
    public string TimeDisplay { get; }
    public string FullTimeDisplay { get; }
    public string LengthDisplay { get; }

    /// <summary>True for a snapshot taken because the script ran, which the list paints differently.</summary>
    public bool IsExecution { get; }

    /// <summary>Position of this snapshot in its script's chain, 1 being the oldest.</summary>
    public int Revision { get; }

    public string KindLabel { get; }

    /// <summary>"Edit #12" — what the row calls itself.</summary>
    public string BadgeDisplay { get; }

    /// <summary>Header of the preview pane: script, kind and revision, timestamp.</summary>
    public string DetailHeader { get; }

    private static bool IsToday(DateTime local) => local.Date == DateTime.Now.Date;

    /// <summary>
    /// The name a revision shows. The rule is applied here, at read time, so a row written by an older build — one that
    /// can still hold the <c>~vs….sql</c> name SSMS gave the <c>%TEMP%</c> file — stops showing it as soon as this build
    /// reads it, without rewriting the history file. A row with no usable name reads as "Untitled query" instead.
    /// </summary>
    private static string DisplayTitle(HistorySnapshot snap)
    {
        string title = ScriptIdentity.StoredDisplayName(snap.DocumentPath, snap.DocumentTitle);
        return string.IsNullOrEmpty(title) ? Loc.Instance["History_UntitledQuery"] : title;
    }

    private static string FormatLength(int chars)
    {
        if (chars < 1024) return Loc.Instance.Format("History_Characters", chars);
        return $"{chars / 1024.0:0.#} KB";
    }
}