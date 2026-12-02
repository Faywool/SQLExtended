using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using SQLExtended.Localization;
using SQLExtended.Settings;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;

namespace SQLExtended.Monitoring.Jobs;

/// <summary>
/// The SQL Server Agent jobs dashboard. Pinned to the connection it was opened from (forced to msdb), polls
/// sysjobs / sysjobactivity / sysjobhistory on a timer, and loads per-job steps and history on demand.
///
/// <para><b>This window does not follow the active query window.</b> Agent work is per-instance and long-running:
/// you leave the window up watching one server's overnight jobs while editing queries against another, and a
/// dashboard that silently re-pointed itself would mean every reading — and worse, every Run now / Stop / Enable —
/// landed on whichever editor last had focus. So the connection is captured once, when the window is opened, and
/// the window keeps it until closed. The tool window is registered <c>MultiInstances</c> so one window per server
/// can be open at the same time; see <see cref="MonitorWindows"/> for the matching and reuse rules, shared with the
/// other three dashboards.</para>
///
/// Threading matches the other two dashboards: collection runs entirely on a background thread and only the
/// merge into the bound collection happens on the UI thread. Polls never overlap — a slow server makes the
/// interval effectively longer rather than queueing work up behind itself.
///
/// Category and name filtering are applied through the grid's <see cref="ICollectionView"/> rather than in the
/// WHERE clause. Job counts are small, and filtering client-side means the "Show hidden categories" toggle and
/// every keystroke in the filter box are instant instead of a round trip — and the status line can report how
/// many rows the filter is holding back, which a server-side filter cannot.
/// </summary>
public partial class JobsControl : UserControl
{
    private readonly ObservableCollection<JobRow> _jobs = new ObservableCollection<JobRow>();
    private readonly ICollectionView _jobsView;
    private readonly DispatcherTimer _timer;

    private AsyncPackage _package;
    private CancellationTokenSource _inFlight;
    private bool _polling;

    // A poll finished against a connection this window is no longer pinned to; its replacement runs as soon as the
    // in-flight one has unwound (BeginRefresh refuses to overlap polls).
    private bool _restartAfterPoll;

    // The connection actually used for the last successful poll, reused by the on-demand detail loads.
    private string _monitorConnection;

    // The connection this window is pinned to, captured when it was opened. Every poll uses this and never asks
    // SSMS what the active editor is connected to — see the class remarks.
    private readonly MonitorPin _pin = new MonitorPin();

    // SERVERPROPERTY('ServerName') from the last poll. The Job Properties dialog needs the name SMO knows the
    // instance by for its URN, which is not necessarily the connection string's Data Source.
    private string _serverName;

    // SUSER_SNAME() from the last poll, for the header. Until one arrives the connection string's own answer stands
    // in — see MonitorPin.LoginFor. Worth having in view here: what this login may start, stop or disable is a
    // different set from what it may see.
    private string _loginName;

    // Which job the Steps/History tabs currently show, so switching tabs does not re-query needlessly.
    private Guid _detailJobId;
    private List<JobHistoryRow> _allHistory = new List<JobHistoryRow>();

    // An error the user has to read outlives the next poll — see ShowNotice's sticky parameter.
    private bool _noticeIsSticky;

    // What the banner's Copy button hands over: the message plus whatever long-form detail came with it.
    private string _noticeClipboardText;

    private const int HistoryMaxRows = 1000;
    private static readonly int[] IntervalSeconds = { 5, 10, 15, 30, 60 };

    /// <summary>
    /// The server this window is pinned to, normalised for matching (see <see cref="MonitorWindows.ServerKey"/>).
    /// Null until the window is pinned. <see cref="JobsCommand"/> reads this to decide whether an open window
    /// already covers the server being asked for.
    /// </summary>
    internal string PinnedServerKey => _pin.ServerKey;

    /// <summary>
    /// Set by the hosting tool window so the pane's caption can name the server. With several windows open the
    /// caption is the only thing distinguishing their tabs, so it is not optional decoration.
    /// </summary>
    internal Action<string> CaptionChanged;

    public JobsControl()
    {
        InitializeComponent();

        JobGrid.ItemsSource = _jobs;
        _jobsView = CollectionViewSource.GetDefaultView(_jobs);
        _jobsView.Filter = JobFilter;

        foreach (int seconds in IntervalSeconds)
            IntervalCombo.Items.Add(seconds + "s");
        IntervalCombo.SelectedIndex = NearestIntervalIndex(SQLExtendedSettings.Current.JobsRefreshSeconds);

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(IntervalSeconds[IntervalCombo.SelectedIndex]) };
        _timer.Tick += (s, e) => BeginRefresh(userInitiated: false);

        Unloaded += OnUnloaded;
    }

    internal void SetPackage(AsyncPackage package) => _package = package;

    // -------------------------------------------------------------------------------------------------
    // Pinning
    // -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Binds this window to one server for the rest of its life and starts a collection. UI thread only.
    /// </summary>
    /// <param name="connectionString">
    /// Any connection to the instance — the active query window's, or Object Explorer's for the clicked node. It
    /// is re-pointed at msdb here, so callers do not have to care which database it arrived on.
    /// </param>
    /// <param name="serverLabel">
    /// How the caller names the server (the Object Explorer node's name, say). Only used for the caption until the
    /// first poll reports <c>SERVERPROPERTY('ServerName')</c>; null falls back to the connection's Data Source.
    /// </param>
    internal void PinTo(string connectionString, string serverLabel)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        // Nothing to pin to. A window already watching a server keeps it — losing a working pin because the caller
        // could not resolve a connection this time would be a worse outcome than doing nothing.
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            if (!_pin.IsPinned) ShowNoConnection(serverLabel);
            return;
        }

        // Re-pinning to a different instance: everything on screen belongs to the old one, and a job_id means
        // nothing over there. Only reachable when the window cap is hit (see JobsCommand), never silently.
        if (_pin.Set(connectionString))
        {
            _jobs.Clear();
            ClearDetail();
            _serverName = null;
            _loginName = null;
            TimingText.Text = "";
        }

        ApplyPinnedChrome(serverLabel);

        // A stale "no connection" or previous server's error must not outlive the new pin.
        _noticeIsSticky = false;
        ShowNotice(null);

        BeginRefresh(userInitiated: true);
    }

    /// <summary>Names the pinned server in the caption, the header and the header's tooltip.</summary>
    private void ApplyPinnedChrome(string serverLabel)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        string display = FirstNonEmpty(_serverName, serverLabel, _pin.Target) ?? Loc.Instance["L_not_connected_13a4cc6a"];
        string login = _pin.LoginFor(_loginName);

        ServerText.Text = display;
        LoginText.Text = string.IsNullOrEmpty(login) ? "" : Loc.Instance.Format("L_as_0_aeb0cd5a", login);
        ServerText.ToolTip = LoginText.ToolTip = _pin.Describe(display, login);

        // The login is deliberately not in the caption: with several windows docked the tab strip has room for the
        // server and nothing else, and the server is what distinguishes them.
        CaptionChanged?.Invoke(display);
    }

    /// <summary>
    /// Nothing to pin to. Left unpinned deliberately: the next Refresh falls back to the active query window and
    /// pins to that, which is what the message tells the user to do.
    /// </summary>
    internal void ShowNoConnection(string requestedServer)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        ShowNotice(string.IsNullOrEmpty(requestedServer)
            ? Loc.Instance["L_No_SQL_connection_to_pin_this_window_to_Op_04938242"]
            : Loc.Instance.Format("L_Could_not_get_a_connection_for_0_Open_a_qu_469cd3e2", requestedServer), sticky: true);

        StatusText.Text = Loc.Instance["L_Not_connected_882afe6d"];
        CaptionChanged?.Invoke(null);
    }

    /// <summary>
    /// Says that this window was re-pointed at a different server because the window cap was reached, rather than
    /// a new one being opened. Sticky: the user asked for a server and got an existing window's contents replaced,
    /// which they have to know about — the grid alone gives no hint that anything was displaced.
    /// </summary>
    internal void ShowRepinnedNotice(int maxWindows)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        ShowNotice(Loc.Instance.Format("L_This_window_was_re_pinned_to_0_1_Agent_Job_ef4d284f", _pin.Target, maxWindows), sticky: true);
    }

    private static string FirstNonEmpty(params string[] values)
    {
        foreach (string value in values)
            if (!string.IsNullOrWhiteSpace(value)) return value;
        return null;
    }

    private static int NearestIntervalIndex(int seconds)
    {
        int best = 0;
        for (int i = 1; i < IntervalSeconds.Length; i++)
            if (Math.Abs(IntervalSeconds[i] - seconds) < Math.Abs(IntervalSeconds[best] - seconds)) best = i;
        return best;
    }

    // -------------------------------------------------------------------------------------------------
    // Toolbar
    // -------------------------------------------------------------------------------------------------

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        // Pressing Refresh is the user acknowledging whatever the banner said.
        _noticeIsSticky = false;
        BeginRefresh(userInitiated: true);
    }

    private void AutoRefresh_Changed(object sender, RoutedEventArgs e)
    {
        if (AutoRefreshCheck.IsChecked == true)
        {
            _timer.Start();
            BeginRefresh(userInitiated: true);
        }
        else
        {
            _timer.Stop();
        }
    }

    private void Interval_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_timer == null) return;
        int index = Math.Max(0, Math.Min(IntervalSeconds.Length - 1, IntervalCombo.SelectedIndex));
        _timer.Interval = TimeSpan.FromSeconds(IntervalSeconds[index]);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        try { _inFlight?.Cancel(); } catch { }
    }

    // -------------------------------------------------------------------------------------------------
    // Filtering
    // -------------------------------------------------------------------------------------------------

    private void Filter_Changed(object sender, TextChangedEventArgs e) => RefreshFilter();

    private void ShowHidden_Changed(object sender, RoutedEventArgs e) => RefreshFilter();

    private void RefreshFilter()
    {
        if (_jobsView == null) return;
        _jobsView.Refresh();
        UpdateStatus();
    }

    private bool JobFilter(object item)
    {
        if (!(item is JobRow job)) return false;

        if (job.IsHiddenCategory && ShowHiddenCheck?.IsChecked != true) return false;

        string text = FilterBox?.Text;
        if (string.IsNullOrWhiteSpace(text)) return true;

        text = text.Trim();
        return Contains(job.Name, text) || Contains(job.Category, text) || Contains(job.Owner, text);
    }

    private static bool Contains(string haystack, string needle) =>
        haystack != null && haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;

    // -------------------------------------------------------------------------------------------------
    // Refresh pipeline
    // -------------------------------------------------------------------------------------------------

    /// <summary>Fire-and-forget refresh. Silently no-ops if a poll is already running.</summary>
    internal void BeginRefresh(bool userInitiated)
    {
        if (_polling)
        {
            if (userInitiated) StatusText.Text = Loc.Instance["L_A_refresh_is_already_running_3c7ffc93"];
            return;
        }

        var package = _package;
        if (package == null) { StatusText.Text = Loc.Instance["L_Package_not_initialised_8f1b2a84"]; return; }

        _ = package.JoinableTaskFactory.RunAsync(async () => await RefreshAsync(package, userInitiated));
    }

    private async Task RefreshAsync(AsyncPackage package, bool userInitiated)
    {
        _polling = true;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(package.DisposalToken);
        _inFlight = cts;

        try
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(cts.Token);
            RefreshButton.IsEnabled = false;

            // Progress and the early paint are for the polls a person is waiting on — the first one and an explicit
            // Refresh. On the timer they would replace a settled summary with a flicker of step text and re-merge
            // the grid twice per tick, which is cost and noise for a window already populated.
            var progress = userInitiated
                ? new MonitorStatusReporter(package.JoinableTaskFactory, cts.Token, text => StatusText.Text = text)
                : null;

            if (userInitiated) StatusText.Text = Loc.Instance["L_Connecting_to_msdb_f74251e6"];

            if (!_pin.IsPinned)
            {
                // Unpinned: the window was opened with nothing to pin to, so Refresh means "use the active query
                // window now, and keep it" — which is exactly what ShowNoConnection told the user to do.
                // Connection discovery must happen on the UI thread; it reflects into SSMS's editor internals.
                string baseConnection = ConnectionHelper.GetActiveConnectionString();
                if (string.IsNullOrEmpty(baseConnection))
                {
                    ShowNoConnection(null);
                    return;
                }

                _pin.Set(baseConnection);
                _noticeIsSticky = false;
                ShowNotice(null);
                ApplyPinnedChrome(null);
            }

            // The pinned connection, not whatever the active editor happens to be on. Captured here on the UI
            // thread so the poll can be compared against it afterwards and discarded if the pin moved underneath.
            string connection = JobQueryService.BuildMonitorConnectionString(_pin.Connection);

            var settings = SQLExtendedSettings.Current;
            var hidden = JobValueParser.ParseCategories(settings.JobsHiddenCategories);
            int averageSamples = settings.JobsAverageSampleRuns;

            // Shows the job list as soon as it and the current activity are in, rather than after the run-history
            // read that only fills in two of its columns. The collection awaits this, so nothing is writing to the
            // snapshot while the grid reads it — see MonitorPlan.
            Func<JobsSnapshot, Task> jobsReady = !userInitiated ? (Func<JobsSnapshot, Task>)null : async partial =>
            {
                await package.JoinableTaskFactory.SwitchToMainThreadAsync(cts.Token);

                if (string.Equals(JobQueryService.BuildMonitorConnectionString(_pin.Connection), connection, StringComparison.Ordinal))
                    ApplyJobs(partial, stillCollecting: true);

                await TaskScheduler.Default;
            };

            // Everything from here is off the UI thread.
            await TaskScheduler.Default;
            var snapshot = await JobQueryService.CollectAsync(connection, hidden, averageSamples, progress, jobsReady, cts.Token).ConfigureAwait(false);

            await package.JoinableTaskFactory.SwitchToMainThreadAsync(cts.Token);

            // The window was re-pinned while this poll was in flight, so the snapshot describes a server this
            // window no longer shows. Applying it would put another instance's jobs under the new caption. The
            // re-pin's own BeginRefresh was refused as "already running", so the replacement is queued here —
            // otherwise the new server's grid stays empty until the next timer tick, or forever with Auto off.
            if (!string.Equals(JobQueryService.BuildMonitorConnectionString(_pin.Connection), connection, StringComparison.Ordinal))
            {
                _restartAfterPoll = true;
                return;
            }

            // A different server invalidates the detail tabs — the selected job_id means nothing over there.
            if (!string.Equals(_monitorConnection, connection, StringComparison.Ordinal))
                ClearDetail();

            _monitorConnection = connection;
            Apply(snapshot);
        }
        catch (OperationCanceledException)
        {
            // Tool window closed or SSMS shutting down — nothing to report.
        }
        catch (Exception ex)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            StatusText.Text = Loc.Instance.Format("L_Refresh_failed_0_61a4823c", ex.Message);
            ShowNotice(ex.Message, tooltip: ex.ToString(), sticky: true);

            // A failing server on a timer would otherwise log and retry forever.
            if (AutoRefreshCheck.IsChecked == true)
            {
                AutoRefreshCheck.IsChecked = false;
                StatusText.Text = Loc.Instance.Format("L_Refresh_failed_auto_refresh_stopped_0_1fe91a29", ex.Message);
            }

            ActivityLogHelper.LogError(package, "SQLExtended Agent Jobs", "Refresh failed: " + ex);
        }
        finally
        {
            _polling = false;
            if (_inFlight == cts) _inFlight = null;
            try { cts.Dispose(); } catch { }

            try
            {
                await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
                RefreshButton.IsEnabled = true;

                if (_restartAfterPoll)
                {
                    _restartAfterPoll = false;
                    BeginRefresh(userInitiated: false);
                }
            }
            catch { }
        }
    }

    /// <summary>
    /// Merges a completed snapshot into the bound collection and updates the chrome. UI thread only.
    ///
    /// Split so the grid can be drawn part-way through a collection — see <see cref="ApplyJobs"/>. Both halves run
    /// here in order, so a poll that had no early paint (every timer tick) ends up in exactly the state it did
    /// before the split.
    /// </summary>
    private void Apply(JobsSnapshot snapshot)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        ApplyJobs(snapshot, stillCollecting: false);
        if (!snapshot.IsAvailable) return;

        ShowNotice(snapshot.Warnings.Count == 0 ? null : Loc.Instance.Format("L_Note_0_6d700f05", string.Join("; ", snapshot.Warnings)));
        TimingText.Text = BuildTiming(snapshot);
    }

    /// <summary>
    /// The job grid and the status line.
    ///
    /// <para>Called twice on a user-initiated poll — once the moment the jobs and their activity are in (with
    /// <paramref name="stillCollecting"/> set, from <c>JobQueryService</c>'s hook) and once at the end, by which
    /// time the run history has filled in the last-run and average columns on the same row instances. It is
    /// therefore written to be idempotent: a merge, a view refresh and text, nothing that accumulates.</para>
    /// </summary>
    private void ApplyJobs(JobsSnapshot snapshot, bool stillCollecting)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        // The instance's own name for itself, which the caption and header prefer over the connect target — behind
        // a listener or a CNAME they differ, and with several windows open the real name is what tells them apart.
        _serverName = snapshot.ServerName;
        _loginName = snapshot.LoginName;
        ApplyPinnedChrome(null);

        if (!snapshot.IsAvailable)
        {
            _jobs.Clear();
            ClearDetail();

            // Sticky: "Agent is not installed here" is a standing condition, not a transient warning, and it must
            // not be displaced by the next poll finding nothing to report.
            ShowNotice(snapshot.UnavailableReason, sticky: true);
            StatusText.Text = Loc.Instance["L_Nothing_to_monitor_fd0cb6f7"];
            TimingText.Text = "";

            if (AutoRefreshCheck.IsChecked == true)
                AutoRefreshCheck.IsChecked = false;
            return;
        }

        RowMerge.Apply(_jobs, snapshot.Jobs, r => r.Key, CopyJob);
        _jobsView.Refresh();

        UpdateStatus(snapshot, stillCollecting);
    }

    /// <summary>
    /// When the snapshot was taken, how many sections it read and how long it took. The section count is here
    /// because what this window can cover varies with the login's rights: "3 sections" beside a column of dashes
    /// says something a duration on its own does not.
    /// </summary>
    private static string BuildTiming(JobsSnapshot snapshot)
    {
        string sections = snapshot.SectionsFailed > 0
            ? Loc.Instance.Format("L_0_of_1_sections_439cef4a", snapshot.SectionsRead - snapshot.SectionsFailed, snapshot.SectionsRead)
            : Loc.Instance.Format("L_0_sections_b48b02c8", snapshot.SectionsRead);

        return $"{snapshot.CollectedAtLocal:HH:mm:ss} · {sections} · {snapshot.Duration.TotalMilliseconds:N0} ms";
    }

    /// <param name="stillCollecting">
    /// Set while only the job list and its activity are in. Says so, because the grid looks complete at that point
    /// while its last-run and average columns are still empty.
    /// </param>
    private void UpdateStatus(JobsSnapshot snapshot = null, bool stillCollecting = false)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_jobs.Count == 0 && snapshot == null) return;

        int shown = _jobsView.Cast<object>().Count();
        int running = _jobs.Count(j => j.IsRunning);
        int failed = _jobs.Count(j => j.IsFailed);
        int disabled = _jobs.Count(j => !j.IsEnabled);

        var parts = new List<string> { Loc.Instance.Format("L_0_of_1_job_s_28e7c4db", shown, _jobs.Count) };
        if (running > 0) parts.Add(Loc.Instance.Format("L_0_running_f7755e15", running));
        if (failed > 0) parts.Add(Loc.Instance.Format("L_0_last_failed_b337f4e4", failed));
        if (disabled > 0) parts.Add(Loc.Instance.Format("L_0_disabled_14f4d219", disabled));

        string status = string.Join(" · ", parts);

        int hiddenCount = _jobs.Count(j => j.IsHiddenCategory);
        if (hiddenCount > 0 && ShowHiddenCheck.IsChecked != true)
            status += Loc.Instance.Format("L_0_hidden_by_category_tick_Show_hidden_cate_b7dbdeac", hiddenCount);

        if (stillCollecting) status += Loc.Instance["L_Still_reading_the_run_history_9196a2c6"];

        StatusText.Text = status;
    }

    /// <param name="tooltip">
    /// Optional long-form detail (a full stack trace). The banner has to stay short enough to read at a glance,
    /// but for a reflection failure into SSMS internals the trace is the only thing that identifies the cause,
    /// and the ActivityLog is not written unless SSMS was launched with /log — so it hangs off the banner.
    /// </param>
    /// <param name="sticky">
    /// Keep the message until the user does something about it. Without this the next poll — 15 seconds away, or
    /// immediately if the action triggered a refresh — replaces it with that snapshot's (usually empty) warning
    /// text, and an error the user needed to read flashes up and vanishes.
    /// </param>
    private void ShowNotice(string text, string tooltip = null, bool sticky = false)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        // A non-sticky message must not paint over a sticky one that is still standing.
        if (_noticeIsSticky && !sticky) return;

        _noticeIsSticky = sticky && !string.IsNullOrWhiteSpace(text);

        if (string.IsNullOrWhiteSpace(text))
        {
            NoticeBorder.Visibility = Visibility.Collapsed;
            NoticeText.Text = "";
            NoticeText.ToolTip = null;
            _noticeClipboardText = null;
            return;
        }

        NoticeText.Text = text;

        // A raw string tooltip renders as one unwrapped line and a stack trace runs off the screen.
        NoticeText.ToolTip = string.IsNullOrWhiteSpace(tooltip)
            ? null
            : new TextBlock { Text = tooltip, TextWrapping = TextWrapping.Wrap, MaxWidth = 700, FontFamily = new System.Windows.Media.FontFamily("Consolas"), FontSize = 11 };

        // Assembled here rather than at copy time so the button always hands over the detail that belongs to the
        // message currently on screen, and includes the server — the first thing anyone reading a pasted error asks.
        _noticeClipboardText = BuildNoticeClipboardText(text, tooltip);

        NoticeBorder.Visibility = Visibility.Visible;
    }

    private string BuildNoticeClipboardText(string text, string detail)
    {
        var builder = new StringBuilder();
        builder.AppendLine(Loc.Instance["L_SQLExtended_Agent_Jobs_5c6ad3a6"]);
        builder.AppendLine(Loc.Instance.Format("L_Server_0_8757a797", string.IsNullOrEmpty(_serverName) ? Loc.Instance["L_unknown_d4bdf564"] : _serverName));
        builder.AppendLine(Loc.Instance.Format("L_When_0_yyyy_MM_dd_HH_mm_ss_3258a413", DateTime.Now));
        builder.AppendLine();
        builder.AppendLine(text);

        if (!string.IsNullOrWhiteSpace(detail))
        {
            builder.AppendLine();
            builder.AppendLine(Loc.Instance["L_detail_0fb20099"]);
            builder.AppendLine(detail);
        }

        return builder.ToString();
    }

    private void NoticeCopy_Click(object sender, RoutedEventArgs e)
    {
        string payload = _noticeClipboardText;
        if (string.IsNullOrEmpty(payload)) return;

        try
        {
            Clipboard.SetText(payload);
            StatusText.Text = Loc.Instance["L_Copied_the_message_and_its_detail_to_the_c_1638c680"];
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.Instance.Format("L_Copy_failed_0_63340d65", ex.Message);
        }
    }

    private void NoticeClose_Click(object sender, RoutedEventArgs e)
    {
        // Dismissing is the acknowledgement, so the sticky flag goes with it.
        _noticeIsSticky = false;
        ShowNotice(null);
    }

    /// <summary>Row copier for the in-place merge. JobId is excluded — it is what matched the rows.</summary>
    private static void CopyJob(JobRow into, JobRow from)
    {
        into.Name = from.Name;
        into.IsEnabled = from.IsEnabled;
        into.Category = from.Category;
        into.IsHiddenCategory = from.IsHiddenCategory;
        into.Owner = from.Owner;
        into.Description = from.Description;
        into.DateCreated = from.DateCreated;
        into.StepCount = from.StepCount;
        into.NotifyLevelEmail = from.NotifyLevelEmail;
        into.NotifyOperator = from.NotifyOperator;
        into.NotifyEmailAddress = from.NotifyEmailAddress;

        into.StartExecutionDate = from.StartExecutionDate;
        into.StopExecutionDate = from.StopExecutionDate;
        into.NextRunDate = from.NextRunDate;
        into.CurrentStepId = from.CurrentStepId;
        into.CurrentStepName = from.CurrentStepName;
        into.ElapsedSeconds = from.ElapsedSeconds;

        into.LastRunOutcome = from.LastRunOutcome;
        into.LastRunDate = from.LastRunDate;
        into.LastRunDurationSeconds = from.LastRunDurationSeconds;
        into.AverageDurationSeconds = from.AverageDurationSeconds;
        into.LastRunMessage = from.LastRunMessage;
    }

    // -------------------------------------------------------------------------------------------------
    // Run now / Stop / Enable / Disable
    // -------------------------------------------------------------------------------------------------

    /// <summary>
    /// WPF does not select the row under a right-click, so without this the context menu would act on whatever
    /// was selected before — which for destructive items is the wrong job, silently.
    /// </summary>
    private void JobGrid_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var row = FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject);
        if (row?.Item is JobRow) JobGrid.SelectedItem = row.Item;
    }

    private void JobContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        var job = JobGrid.SelectedItem as JobRow;
        bool has = job != null;

        // A disabled job can still be started by hand, so Run Now is gated on "not already running" only.
        RunNowItem.IsEnabled = has && !job.IsRunning;
        StopItem.IsEnabled = has && job.IsRunning;
        EnableItem.IsEnabled = has && !job.IsEnabled;
        DisableItem.IsEnabled = has && job.IsEnabled;
        PropertiesItem.IsEnabled = has;
    }

    private void RunNow_Click(object sender, RoutedEventArgs e) => RunAction(JobAction.Start);
    private void Stop_Click(object sender, RoutedEventArgs e) => RunAction(JobAction.Stop);
    private void Enable_Click(object sender, RoutedEventArgs e) => RunAction(JobAction.Enable);
    private void Disable_Click(object sender, RoutedEventArgs e) => RunAction(JobAction.Disable);

    /// <summary>
    /// Confirms, then performs one of the four state-changing actions and refreshes.
    ///
    /// The confirmation is not ceremony: this window follows whatever query window has focus, so the instance it
    /// is pointed at is not always the one the user has in mind, and starting or stopping a production job by a
    /// misclick in a grid is not recoverable. The prompt therefore names both the job and the server.
    /// </summary>
    private void RunAction(JobAction action)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        if (!(JobGrid.SelectedItem is JobRow job)) { StatusText.Text = Loc.Instance["L_Select_a_job_first_6e0aa02d"]; return; }

        var package = _package;
        if (package == null) return;

        string connection = _monitorConnection;
        if (string.IsNullOrEmpty(connection))
        {
            StatusText.Text = Loc.Instance["L_Refresh_first_so_the_dashboard_knows_which_ce8269fa"];
            return;
        }

        if (!Confirm(action, job)) return;

        // Acting on a job supersedes whatever the banner was complaining about.
        _noticeIsSticky = false;
        ShowNotice(null);

        var jobId = job.JobId;
        string jobName = job.Name;
        string verb = DescribeAction(action);

        StatusText.Text = Loc.Instance.Format("L_0_1_70e6cb95", verb, jobName);

        _ = package.JoinableTaskFactory.RunAsync(async () =>
        {
            try
            {
                await TaskScheduler.Default;

                switch (action)
                {
                    case JobAction.Start: await JobActionService.StartAsync(connection, jobId, package.DisposalToken).ConfigureAwait(false); break;
                    case JobAction.Stop: await JobActionService.StopAsync(connection, jobId, package.DisposalToken).ConfigureAwait(false); break;
                    case JobAction.Enable: await JobActionService.SetEnabledAsync(connection, jobId, true, package.DisposalToken).ConfigureAwait(false); break;
                    case JobAction.Disable: await JobActionService.SetEnabledAsync(connection, jobId, false, package.DisposalToken).ConfigureAwait(false); break;
                }

                // Starting and stopping are asynchronous inside Agent: sp_start_job returns once the request is
                // accepted, and sysjobactivity catches up a moment later. Refreshing immediately would show the
                // old state and read as "the command did nothing".
                if (action == JobAction.Start || action == JobAction.Stop)
                    await Task.Delay(TimeSpan.FromSeconds(1), package.DisposalToken).ConfigureAwait(false);

                await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
                StatusText.Text = action == JobAction.Start
                    ? Loc.Instance.Format("L_Started_0_Agent_runs_it_in_the_background_95ac59a2", jobName)
                    : Loc.Instance.Format("L_0_succeeded_1_20c6533a", verb, jobName);

                BeginRefresh(userInitiated: false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);

                // Typically "job is already running", "job is not running", or a permissions refusal — the
                // server's own wording is more accurate than anything this code could pre-check for.
                StatusText.Text = Loc.Instance.Format("L_0_failed_1_1249fa26", verb, ex.Message);
                ShowNotice(Loc.Instance.Format("L_0_failed_on_1_2_35a9d344", verb, jobName, ex.Message), tooltip: ex.ToString(), sticky: true);
                ActivityLogHelper.LogError(package, "SQLExtended Agent Jobs", $"{verb} failed on {jobName}: {ex}");
            }
        });
    }

    private bool Confirm(JobAction action, JobRow job)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        string server = string.IsNullOrEmpty(_serverName) ? Loc.Instance["L_the_current_server_c838eb4c"] : _serverName;
        string question;

        switch (action)
        {
            case JobAction.Start:
                question = Loc.Instance.Format("L_Run_the_job_0_now_on_1_66c3a978", job.Name, server);
                break;
            case JobAction.Stop:
                question = Loc.Instance.Format("L_Stop_the_running_job_0_on_1_The_current_st_349dfc17", job.Name, server);
                break;
            case JobAction.Enable:
                question = Loc.Instance.Format("L_Enable_the_job_0_on_1_It_will_run_on_its_s_00918728", job.Name, server);
                break;
            default:
                question = Loc.Instance.Format("L_Disable_the_job_0_on_1_It_will_stop_runnin_aab6cf6f", job.Name, server);
                break;
        }

        // DEFBUTTON_SECOND puts the focus on No: for Stop and Disable, Enter should not be the destructive answer.
        int result = VsShellUtilities.ShowMessageBox(_package, question, Loc.Instance["L_SQLExtended_Agent_Jobs_181653f8"],
            OLEMSGICON.OLEMSGICON_QUERY, OLEMSGBUTTON.OLEMSGBUTTON_YESNO, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_SECOND);

        return result == (int)Microsoft.VisualStudio.VSConstants.MessageBoxResult.IDYES;
    }

    /// <summary>
    /// The action's label for the status line. <see cref="JobActionService.Describe"/> returns the English word the
    /// activity log also writes, so the visible text gets its own translation rather than leaking that one.
    /// </summary>
    private static string DescribeAction(JobAction action)
    {
        switch (action)
        {
            case JobAction.Start: return Loc.Instance["L_Run_now_2af00e23"];
            case JobAction.Stop: return Loc.Instance["L_Stop_9e253470"];
            case JobAction.Enable: return Loc.Instance["L_Enable_20063ad9"];
            default: return Loc.Instance["L_Disable_9a7d4e06"];
        }
    }

    // -------------------------------------------------------------------------------------------------
    // Job Properties — hands off to SSMS's own dialog, the same one Object Explorer opens
    // -------------------------------------------------------------------------------------------------

    private void JobGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // MouseDoubleClick fires for the column headers, the scrollbars and the empty area below the rows too,
        // so only act when the click actually landed inside a row.
        if (FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject) == null) return;

        e.Handled = true;
        OpenJobProperties();
    }

    private void JobGrid_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        OpenJobProperties();
    }

    private void JobProperties_Click(object sender, RoutedEventArgs e) => OpenJobProperties();

    private static T FindAncestor<T>(DependencyObject from) where T : DependencyObject
    {
        while (from != null)
        {
            if (from is T match) return match;
            from = from is System.Windows.Media.Visual || from is System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(from)
                : LogicalTreeHelper.GetParent(from);
        }
        return null;
    }

    /// <summary>
    /// Opens SSMS's Job Properties dialog for the selected job, then refreshes so any edit is reflected.
    ///
    /// The dialog is modal and WinForms — it blocks this method until closed, which is why the refresh is
    /// afterwards rather than on a timer tick. Auto-refresh is paused across it: a background poll mutating
    /// the grid underneath a modal dialog buys nothing and the timer would otherwise keep firing.
    /// </summary>
    private void OpenJobProperties()
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        if (!(JobGrid.SelectedItem is JobRow job)) { StatusText.Text = Loc.Instance["L_Select_a_job_first_6e0aa02d"]; return; }

        var package = _package;
        if (package == null) return;

        if (string.IsNullOrEmpty(_monitorConnection) || string.IsNullOrEmpty(_serverName))
        {
            StatusText.Text = Loc.Instance["L_Refresh_first_so_the_dashboard_knows_which_3604184e"];
            return;
        }

        bool wasAutoRefreshing = AutoRefreshCheck.IsChecked == true;
        var uiShell = Package.GetGlobalService(typeof(SVsUIShell)) as IVsUIShell;
        bool opened = false;

        try
        {
            if (wasAutoRefreshing) _timer.Stop();

            IntPtr owner = IntPtr.Zero;
            uiShell?.GetDialogOwnerHwnd(out owner);
            uiShell?.EnableModeless(0);

            StatusText.Text = Loc.Instance.Format("L_Opening_Job_Properties_for_0_d0e3bdec", job.Name);
            JobDialogLauncher.ShowJobProperties(package, _serverName, job.JobId, job.Name, _monitorConnection, owner);
            StatusText.Text = Loc.Instance.Format("L_Closed_Job_Properties_for_0_327768e9", job.Name);
            opened = true;
        }
        catch (Exception ex)
        {
            // Undocumented internals: a servicing update that moves one of the types costs this menu item and
            // nothing else. Object Explorer is always still there as the way in.
            StatusText.Text = Loc.Instance.Format("L_Could_not_open_the_Job_Properties_dialog_0_32ade88f", JobDialogLauncher.Innermost(ex).Message);
            ShowNotice(Loc.Instance.Format("L_Could_not_open_SSMS_s_Job_Properties_dialo_c066d807", job.Name)
                     + JobDialogLauncher.DescribeChain(ex)
                     + Loc.Instance["L_Right_click_the_job_in_Object_Explorer_ins_2074cea1"],
                       tooltip: ex.ToString(), sticky: true);
            ActivityLogHelper.LogError(package, "SQLExtended Agent Jobs", "Job Properties launch failed: " + ex);
        }
        finally
        {
            uiShell?.EnableModeless(1);
            if (wasAutoRefreshing) _timer.Start();
        }

        // Only on success. Refreshing after a failure was overwriting the error banner with the next poll's
        // (empty) warning text, so the message the user needed flashed up and vanished.
        if (!opened) return;

        // The dialog may have renamed, retimed or disabled the job; the detail tabs are stale for the same reason.
        ClearDetail();
        BeginRefresh(userInitiated: true);
    }

    // -------------------------------------------------------------------------------------------------
    // Steps / History — loaded on demand for the selected job
    // -------------------------------------------------------------------------------------------------

    private void JobGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => LoadDetailIfNeeded();

    private void Tabs_Changed(object sender, SelectionChangedEventArgs e)
    {
        // TabControl bubbles SelectionChanged from the grids inside it; only react to the tabs themselves.
        if (!ReferenceEquals(e.OriginalSource, Tabs)) return;
        LoadDetailIfNeeded();
    }

    private void ClearDetail()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _detailJobId = Guid.Empty;
        _allHistory = new List<JobHistoryRow>();
        if (StepGrid != null) StepGrid.ItemsSource = null;
        if (HistoryGrid != null) HistoryGrid.ItemsSource = null;
    }

    /// <summary>
    /// Loads steps and history for the selected job, but only while one of those tabs is actually showing —
    /// a selection change on the Jobs tab should not fire two more queries the user will never look at.
    /// </summary>
    private void LoadDetailIfNeeded()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (Tabs == null || Tabs.SelectedIndex == 0) return;

        var job = JobGrid?.SelectedItem as JobRow;
        if (job == null)
        {
            StepsHint.Text = Loc.Instance["L_Select_a_job_on_the_Jobs_tab_1ad75cb5"];
            HistoryHint.Text = Loc.Instance["L_Select_a_job_on_the_Jobs_tab_1ad75cb5"];
            return;
        }

        if (job.JobId == _detailJobId) return;

        var package = _package;
        if (package == null) return;

        string connection = _monitorConnection;
        if (string.IsNullOrEmpty(connection))
        {
            StepsHint.Text = Loc.Instance["L_Refresh_first_so_the_dashboard_knows_which_80b15747"];
            HistoryHint.Text = Loc.Instance["L_Refresh_first_so_the_dashboard_knows_which_80b15747"];
            return;
        }

        _detailJobId = job.JobId;
        int historyDays = SQLExtendedSettings.Current.JobsHistoryDays;

        StepsHint.Text = Loc.Instance.Format("L_Loading_steps_for_0_95b3a2e8", job.Name);
        HistoryHint.Text = Loc.Instance.Format("L_Loading_history_for_0_84773026", job.Name);

        _ = package.JoinableTaskFactory.RunAsync(async () =>
        {
            try
            {
                await TaskScheduler.Default;
                var steps = await JobQueryService.GetStepsAsync(connection, job.JobId, package.DisposalToken).ConfigureAwait(false);
                var history = await JobQueryService.GetHistoryAsync(connection, job.JobId, historyDays, HistoryMaxRows, package.DisposalToken).ConfigureAwait(false);

                await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);

                // The user may have moved on while this was in flight; do not overwrite a newer selection.
                if (_detailJobId != job.JobId) return;

                StepGrid.ItemsSource = steps;
                StepsHint.Text = Loc.Instance.Format("L_0_step_s_in_1_70c108fb", steps.Count, job.Name);

                _allHistory = history;
                ApplyHistoryFilter();
                HistoryHint.Text = history.Count == 0
                    ? Loc.Instance.Format("L_No_history_for_0_in_the_last_1_day_s_Agent_9a30a47f", job.Name, historyDays)
                    : (history.Count >= HistoryMaxRows
                        ? Loc.Instance.Format("L_0_history_row_s_for_1_over_the_last_2_day_a7738d07", history.Count, job.Name, historyDays, HistoryMaxRows)
                        : Loc.Instance.Format("L_0_history_row_s_for_1_over_the_last_2_day_e6dd617f", history.Count, job.Name, historyDays));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
                _detailJobId = Guid.Empty;
                StepsHint.Text = ex.Message;
                HistoryHint.Text = ex.Message;
            }
        });
    }

    private void JobOutcomesOnly_Changed(object sender, RoutedEventArgs e) => ApplyHistoryFilter();

    private void ApplyHistoryFilter()
    {
        if (HistoryGrid == null) return;
        bool summaryOnly = JobOutcomesOnlyCheck.IsChecked == true;
        HistoryGrid.ItemsSource = summaryOnly ? _allHistory.Where(h => h.IsJobSummary).ToList() : _allHistory;
    }

    // -------------------------------------------------------------------------------------------------
    // Copy / open as query
    // -------------------------------------------------------------------------------------------------

    private void CopyTab_Click(object sender, RoutedEventArgs e)
    {
        var grid = ActiveGrid();
        if (grid == null || grid.Items.Count == 0) { StatusText.Text = Loc.Instance["L_Nothing_to_copy_on_this_tab_ed4c3bac"]; return; }

        var text = new StringBuilder();
        var columns = grid.Columns.Where(c => c.Visibility == Visibility.Visible).ToList();

        text.AppendLine(string.Join("\t", columns.Select(c => c.Header?.ToString() ?? "")));

        foreach (var item in grid.Items)
        {
            var cells = columns.Select(c => CellText(c, item)?.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ') ?? "");
            text.AppendLine(string.Join("\t", cells));
        }

        try
        {
            Clipboard.SetText(text.ToString());
            StatusText.Text = Loc.Instance.Format("L_Copied_0_row_s_as_tab_separated_text_971ded13", grid.Items.Count);
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.Instance.Format("L_Copy_failed_0_63340d65", ex.Message);
        }
    }

    /// <summary>
    /// Resolves a cell's displayed text for the clipboard. Template columns (the coloured outcome cells) have
    /// no binding to read, so their underlying property is looked up by the column's SortMemberPath — which is
    /// set on exactly those columns for this reason.
    /// </summary>
    private static string CellText(DataGridColumn column, object item)
    {
        if (column is DataGridBoundColumn bound && bound.Binding is Binding binding)
            return ValueOf(item, binding.Path?.Path);

        return ValueOf(item, column.SortMemberPath);
    }

    private static string ValueOf(object item, string path)
    {
        if (item == null || string.IsNullOrEmpty(path)) return "";
        var property = item.GetType().GetProperty(path);
        return property == null ? "" : Convert.ToString(property.GetValue(item));
    }

    private DataGrid ActiveGrid()
    {
        switch (Tabs.SelectedIndex)
        {
            case 0: return JobGrid;
            case 1: return StepGrid;
            case 2: return HistoryGrid;
            default: return null;
        }
    }

    private void OpenAsQuery_Click(object sender, RoutedEventArgs e)
    {
        var settings = SQLExtendedSettings.Current;
        string sql;

        switch (Tabs.SelectedIndex)
        {
            case 0:
                sql = JobQueryService.CollectSqlForDisplay(settings.JobsAverageSampleRuns);
                break;
            case 1:
                if (_detailJobId == Guid.Empty) { StatusText.Text = Loc.Instance["L_Select_a_job_first_6e0aa02d"]; return; }
                sql = JobQueryService.StepsSqlForDisplay(_detailJobId);
                break;
            case 2:
                if (_detailJobId == Guid.Empty) { StatusText.Text = Loc.Instance["L_Select_a_job_first_6e0aa02d"]; return; }
                sql = JobQueryService.HistorySqlForDisplay(_detailJobId, settings.JobsHistoryDays, HistoryMaxRows);
                break;
            default:
                StatusText.Text = Loc.Instance["L_No_query_backs_this_tab_16d0882a"];
                return;
        }

        OpenTextInNewQueryWindow(sql);
    }

    /// <summary>
    /// Writes the SQL to a temp .sql file and opens it as a query window, so it gets T-SQL highlighting and F5.
    /// Mirrors the approach in the Always On monitor and the Script Library.
    /// </summary>
    private void OpenTextInNewQueryWindow(string text)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        var dte = (DTE2)Package.GetGlobalService(typeof(DTE));
        if (dte == null) { StatusText.Text = Loc.Instance["L_No_DTE_available_611c0905"]; return; }

        try
        {
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SQLExtended", "AgentJobs");
            System.IO.Directory.CreateDirectory(dir);
            string path = System.IO.Path.Combine(dir, $"AgentJobs_{DateTime.Now:yyyyMMdd_HHmmss_fff}.sql");
            System.IO.File.WriteAllText(path, text, new UTF8Encoding(false));

            dte.ItemOperations.OpenFile(path, EnvDTE.Constants.vsViewKindTextView);
            StatusText.Text = Loc.Instance["L_Opened_the_tab_s_query_in_a_new_window_41028797"];
        }
        catch (Exception ex)
        {
            try { Clipboard.SetText(text); } catch { }
            StatusText.Text = Loc.Instance.Format("L_Could_not_open_a_query_window_0_Copied_the_4b3c1c77", ex.Message);
        }
    }
}
