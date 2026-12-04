using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using SQLExtended.Cache;
using SQLExtended.Cache.Models;
using SQLExtended.Localization;
using SQLExtended.Monitoring.Jobs;
using SQLExtended.Settings;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace SQLExtended.Search;

/// <summary>
/// WPF control for the SQL Search tool window.
/// Server/database/type multi-select filters with schema preview pane.
/// </summary>
public partial class SqlSearchControl : UserControl
{
    private CancellationTokenSource _searchCts;

    /// <summary>Bumped whenever the preview is replaced, so a script that arrives late cannot paint over it.</summary>
    private int _previewVersion;
    private System.Windows.Threading.DispatcherTimer _debounceTimer;
    private List<ObjectExplorerHelper.ServerInfo> _servers = new();
    private bool _isLoadingServers;

    /// <summary>
    /// Set by the Object Explorer context menu before the window is shown, to pre-select a specific
    /// server (by connection key) and database. Consumed once on the next <see cref="LoadServers"/>.
    /// </summary>
    internal static (string ConnKey, string Database)? PendingTarget;
    private string _pendingTargetDatabase;
    private readonly SearchTermHighlighter _searchHighlighter = new();
    private readonly SearchTermHighlighter _tempTableHighlighter = new();

    /// <summary>
    /// SERVERPROPERTY('ServerName') for the searched server, learned from the job step search's probe. The
    /// Job Properties dialog needs the SMO server name in the job's URN, which behind an AG listener or a
    /// CNAME is not the connection string's Data Source.
    /// </summary>
    private string _jobServerName;

    /// <summary>
    /// Database loads already in flight, keyed "connection|database". A search waits for the databases it is
    /// about to query, and two searches in a row (a debounce tick, then Enter) must join the same load rather
    /// than queue a second one behind it.
    /// </summary>
    private readonly ConcurrentDictionary<string, Task> _pendingLoads = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// How long a search waits for an uncached database before running against what it has. Long enough for a
    /// big schema over a slow link, short enough that a dead server does not leave the window spinning.
    /// </summary>
    private static readonly TimeSpan IndexWaitTimeout = TimeSpan.FromSeconds(90);

    public SqlSearchControl()
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        try
        {
            InitializeComponent();
            _uiBuilt = true;

            InitializeSyntaxHighlighting();
            PreviewEditor.TextArea.TextView.LineTransformers.Add(_searchHighlighter);
            TempTableEditor.TextArea.TextView.LineTransformers.Add(_tempTableHighlighter);

            _debounceTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(300)
            };
            _debounceTimer.Tick += (s, e) =>
            {
                _debounceTimer.Stop();
                ExecuteSearch();
            };

            Loaded += (s, e) =>
            {
                ApplySearchDefaults();
                SearchTextBox.Focus();
                LoadServers();
            };

            Unloaded += (s, e) =>
            {
                // Persist what the frame was set to as it goes away. Skipped when the database list never loaded:
                // an empty list would otherwise be saved as "all databases" and lose the remembered selection.
                if (DatabaseList.Items.Count > 0)
                    SaveSearchOptions(GetSelectedDatabases());
            };

            SchemaCache.Instance.CacheRefreshed += (s, e) =>
            {
                Dispatcher.BeginInvoke(new Action(() => UpdateConnectionInfo()));
            };
        }
        catch (Exception ex)
        {
            // The shell builds a tool window's pane through Activator.CreateInstance, so anything thrown here
            // reaches SqlSearchCommand as a bare TargetInvocationException ("调用的目标发生了异常"), whose own
            // message names nothing at all — which is exactly how a NullReferenceException inside
            // InitializeComponent once shipped as "check that AvalonEdit and SQLite are installed". Log the chain
            // (SQLExtendedLog keeps the wrapping type and every inner one) and rethrow with the real failure in
            // this message, because that message is what the command's dialog quotes.
            Exception cause = Innermost(ex);
            SQLExtended.Diagnostics.SQLExtendedLog.Error("SQLExtended SQL Search", "Building the SQL Search UI failed.", ex);
            throw new InvalidOperationException(
                $"The SQL Search window could not be built: {cause.GetType().Name}: {cause.Message}", ex);
        }
    }

    /// <summary>
    /// False until <see cref="InitializeComponent"/> has built the whole tree. The multi-select dropdowns attach
    /// their <c>Checked</c> handler in the XAML and set <c>IsChecked="True"</c> on the same element, and the
    /// handler runs as that property is applied — before the checkboxes later in the BAML exist. Every summary
    /// update therefore has to tell "the tree is half-built" from "nothing is selected", or the first one it
    /// counts is null and the window dies on open.
    /// </summary>
    private bool _uiBuilt;

    /// <summary>The deepest link of an exception chain — the one that actually says what failed.</summary>
    private static Exception Innermost(Exception ex)
    {
        while (ex?.InnerException != null) ex = ex.InnerException;
        return ex;
    }

    /// <summary>
    /// The result cap for a search, from the Search tab. Clamped to at least 1: a hand-edited 0 in the
    /// settings file would otherwise make every search return nothing, which reads as "no matches".
    /// </summary>
    private static int MaxResultsSetting() => Math.Max(1, SQLExtendedSettings.Current.DefaultMaxSearchResults);

    /// <summary>
    /// Applies the Search tab's defaults and this window's last state as it opens. The tab's <c>DefaultSearch*</c>
    /// values are the starting point for a fresh install; once the window has searched, the options it remembers
    /// (type filter, "search in", wildcard, database selection) win, because that is the way of working the user
    /// left behind. Applied once from <c>Loaded</c>: anything changed during a session stays changed.
    /// </summary>
    private void ApplySearchDefaults()
    {
        var settings = SQLExtendedSettings.Current;
        SearchObjectNamesCheck.IsChecked = settings.DefaultSearchObjectNames;
        SearchColumnNamesCheck.IsChecked = settings.DefaultSearchColumnNames;
        SearchDefinitionsCheck.IsChecked = settings.DefaultSearchDefinitions;

        // A remembered CSV wins over the Search tab's defaults; an absent one leaves them in place.
        ApplySearchInFlags(settings.SearchInFlags);
        ApplyTypeFilter(settings.SearchTypeFilter);

        // Last state rather than a default, so restored without saving it straight back.
        _isRestoringSearchMode = true;
        try
        {
            MatchWholeWordCheck.IsChecked = settings.SearchMatchWholeWord;
            WildcardCheck.IsChecked = settings.SearchWildcard;
        }
        finally { _isRestoringSearchMode = false; }

        UpdateDatabaseSummary();
        UpdateTypeSummary();
        UpdateSearchInSummary();
    }

    private bool _isRestoringSearchMode;

    /// <summary>
    /// Saves the toggles' state as they change, then re-runs the search: toggling either one is always a request
    /// to see the same term matched another way, and a stale list would contradict the highlighting the preview
    /// would then apply.
    /// </summary>
    private void MatchWholeWord_Changed(object sender, RoutedEventArgs e) => SaveSearchModeAndRerun();

    private void Wildcard_Changed(object sender, RoutedEventArgs e) => SaveSearchModeAndRerun();

    private void SaveSearchModeAndRerun()
    {
        if (_isRestoringSearchMode) return;

        try
        {
            var settings = SQLExtendedSettings.Current;
            settings.SearchMatchWholeWord = MatchWholeWordCheck.IsChecked == true;
            settings.SearchWildcard = WildcardCheck.IsChecked == true;
            settings.Save();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SQLExtended] SQL Search match mode save failed: {ex}");
        }

        if (!string.IsNullOrWhiteSpace(SearchTextBox.Text))
        {
            _debounceTimer.Stop();
            ExecuteSearch();
        }
    }

    private void ApplySearchInFlags(string csv)
    {
        var flags = ParseCsv(csv);
        if (flags.Count == 0) return;

        SearchObjectNamesCheck.IsChecked = flags.Contains("N");
        SearchColumnNamesCheck.IsChecked = flags.Contains("C");
        SearchDefinitionsCheck.IsChecked = flags.Contains("D");
        SearchJobStepsCheck.IsChecked = flags.Contains("J");
    }

    /// <summary>
    /// Restores the type dropdown. Empty means "no filter", which is every type - the same meaning
    /// <see cref="GetTypeFilter"/> gives an all-or-none selection.
    /// </summary>
    private void ApplyTypeFilter(string csv)
    {
        var types = ParseCsv(csv);
        if (types.Count == 0)
            types.UnionWith(new[] { "U", "V", "P", "FN", "IF", "TF" });

        ChkTypeTables.IsChecked = types.Contains("U");
        ChkTypeViews.IsChecked = types.Contains("V");
        ChkTypeProcs.IsChecked = types.Contains("P");
        ChkTypeFunctions.IsChecked = types.Contains("FN") || types.Contains("IF") || types.Contains("TF");
    }

    private static HashSet<string> ParseCsv(string csv)
    {
        var values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(csv)) return values;

        foreach (string part in csv.Split(','))
        {
            string value = part.Trim();
            if (value.Length > 0) values.Add(value);
        }

        return values;
    }

    // --- Multi-select dropdowns ---

    private void ToggleDatabaseDropDown_Click(object sender, RoutedEventArgs e) => TogglePopup(DatabasePopup);
    private void ToggleTypesDropDown_Click(object sender, RoutedEventArgs e) => TogglePopup(TypesPopup);
    private void ToggleSearchInDropDown_Click(object sender, RoutedEventArgs e) => TogglePopup(SearchInPopup);

    private static void TogglePopup(Popup popup) => popup.IsOpen = !popup.IsOpen;

    /// <summary>
    /// The dropdowns stay open on their own (StaysOpen="True") so a checkbox click inside the popup cannot be
    /// swallowed by light-dismiss. Clicking anywhere else in the control closes them here; the toggle buttons are
    /// exempt because their own Click closes the popup they belong to.
    /// </summary>
    private void Root_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;

        ClosePopupsExcept(IsWithin(source, DatabaseDropDownButton) ? DatabasePopup
            : IsWithin(source, TypesDropDownButton) ? TypesPopup
            : IsWithin(source, SearchInDropDownButton) ? SearchInPopup
            : null);
    }

    private void ClosePopupsExcept(Popup keep)
    {
        foreach (var popup in new[] { DatabasePopup, TypesPopup, SearchInPopup })
        {
            if (!ReferenceEquals(popup, keep)) popup.IsOpen = false;
        }
    }

    private static bool IsWithin(DependencyObject source, DependencyObject container)
    {
        while (source != null)
        {
            if (ReferenceEquals(source, container)) return true;
            source = source is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }

        return false;
    }

    // The three dropdowns below run these from the XAML's Checked/Unchecked/SelectionChanged, which fire during
    // InitializeComponent as each IsChecked="True" is applied — while the rest of the group is still null. The
    // tree is rebuilt by ApplySearchDefaults from Loaded, which calls all three summaries itself, so skipping
    // until then costs nothing.
    private void DatabaseList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_uiBuilt) UpdateDatabaseSummary();
    }

    private void TypeFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (_uiBuilt) UpdateTypeSummary();
    }

    private void SearchIn_Changed(object sender, RoutedEventArgs e)
    {
        if (_uiBuilt) UpdateSearchInSummary();
    }

    /// <summary>Select-all / clear for a checkbox dropdown: one button, switched between the two labels.</summary>
    private void ToggleAllTypes_Click(object sender, RoutedEventArgs e)
    {
        SetChecked(CountChecked(ChkTypeTables, ChkTypeViews, ChkTypeProcs, ChkTypeFunctions) < 4,
                   ChkTypeTables, ChkTypeViews, ChkTypeProcs, ChkTypeFunctions);
        UpdateTypeSummary();
    }

    private void ToggleAllSearchIn_Click(object sender, RoutedEventArgs e)
    {
        SetChecked(CountChecked(SearchObjectNamesCheck, SearchColumnNamesCheck, SearchDefinitionsCheck, SearchJobStepsCheck) < 4,
                   SearchObjectNamesCheck, SearchColumnNamesCheck, SearchDefinitionsCheck, SearchJobStepsCheck);
        UpdateSearchInSummary();
    }

    /// <summary>Counts the boxes that are ticked. Null-tolerant on purpose: it runs from a handler that the XAML can
    /// raise before the group's later boxes exist (see <see cref="_uiBuilt"/>), and a summary line is never worth a
    /// crashed window.</summary>
    private static int CountChecked(params CheckBox[] boxes) => boxes.Count(box => box != null && box.IsChecked == true);

    private static void SetChecked(bool value, params CheckBox[] boxes)
    {
        foreach (var box in boxes) box.IsChecked = value;
    }

    private void UpdateDatabaseSummary()
    {
        int total = DatabaseList.Items.Count;
        int selected = DatabaseList.SelectedItems.Count;

        DatabaseSummaryText.Text = total == 0 || selected == total
            ? Loc.Instance["L_All_databases_0926b161"]
            : selected == 0
                ? Loc.Instance["L_None_selected_5798946a"]
                : Loc.Instance.Format("L_0__databases_1ad5d56c", selected);
    }

    private void UpdateTypeSummary()
    {
        int selected = CountChecked(ChkTypeTables, ChkTypeViews, ChkTypeProcs, ChkTypeFunctions);

        TypesSummaryText.Text = selected == 4
            ? Loc.Instance["L_All_types_30c8a0fc"]
            : selected == 0
                ? Loc.Instance["L_None_selected_5798946a"]
                : Loc.Instance.Format("L_0__types_3087765b", selected);

        TypesSelectAllButton.Content = selected == 4 ? Loc.Instance["L_None_6eef6648"] : Loc.Instance["Search_All"];
    }

    private void UpdateSearchInSummary()
    {
        int selected = CountChecked(SearchObjectNamesCheck, SearchColumnNamesCheck, SearchDefinitionsCheck, SearchJobStepsCheck);

        SearchInSummaryText.Text = selected == 4
            ? Loc.Instance["Search_All"]
            : selected == 0
                ? Loc.Instance["L_None_selected_5798946a"]
                : Loc.Instance.Format("L_0__selected_e5084bff", selected);

        SearchInSelectAllButton.Content = selected == 4 ? Loc.Instance["L_None_6eef6648"] : Loc.Instance["Search_All"];
    }

    /// <summary>
    /// Saves the options a search is about to run with, so the next session opens on the same filters. Called
    /// when a search starts, and when the window closes if the database list was loaded.
    /// </summary>
    private void SaveSearchOptions(List<string> databases)
    {
        try
        {
            var settings = SQLExtendedSettings.Current;
            settings.SearchMatchWholeWord = MatchWholeWordCheck.IsChecked == true;
            settings.SearchWildcard = WildcardCheck.IsChecked == true;
            settings.SearchTypeFilter = BuildTypeFilterCsv();
            settings.SearchInFlags = BuildSearchInFlagsCsv();
            settings.SearchDatabases = string.Join(",", databases);
            settings.Save();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SQLExtended] SQL Search options save failed: {ex}");
        }
    }

    private string BuildTypeFilterCsv()
    {
        var types = new List<string>();
        if (ChkTypeTables.IsChecked == true) types.Add("U");
        if (ChkTypeViews.IsChecked == true) types.Add("V");
        if (ChkTypeProcs.IsChecked == true) types.Add("P");
        if (ChkTypeFunctions.IsChecked == true) { types.Add("FN"); types.Add("IF"); types.Add("TF"); }
        return string.Join(",", types);
    }

    private string BuildSearchInFlagsCsv()
    {
        var flags = new List<string>();
        if (SearchObjectNamesCheck.IsChecked == true) flags.Add("N");
        if (SearchColumnNamesCheck.IsChecked == true) flags.Add("C");
        if (SearchDefinitionsCheck.IsChecked == true) flags.Add("D");
        if (SearchJobStepsCheck.IsChecked == true) flags.Add("J");
        return string.Join(",", flags);
    }

    /// <summary>
    /// Selects the databases to start from: a pending Object Explorer target wins, then the remembered
    /// selection, and only a first open with nothing remembered selects every database - the window's default.
    /// </summary>
    private void RestoreDatabaseSelection(List<string> databases)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        var remembered = ParseCsv(SQLExtendedSettings.Current.SearchDatabases);
        if (remembered.Count > 0)
        {
            var present = databases.Where(db => remembered.Contains(db)).ToList();
            if (present.Count > 0)
            {
                foreach (string db in present) DatabaseList.SelectedItems.Add(db);
                return;
            }

            // The remembered databases are not on this server (a different one was picked): fall back to the
            // Search tab's default scope rather than opening with nothing selected.
            ApplyDefaultScope(databases);
            return;
        }

        DatabaseList.SelectAll();
    }

    // --- Server / Database population ---

    private void LoadServers()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _isLoadingServers = true;
        try
        {
            _servers = ObjectExplorerHelper.GetConnectedServers();
            ServerCombo.Items.Clear();
            foreach (var server in _servers)
                ServerCombo.Items.Add(new ComboBoxItem { Content = server.DisplayName, Tag = server });

            // A pending target (from the Object Explorer context menu) wins over the active connection.
            var target = PendingTarget;
            PendingTarget = null;
            string preferredKey = target?.ConnKey;
            _pendingTargetDatabase = target?.Database;

            if (string.IsNullOrEmpty(preferredKey))
            {
                try
                {
                    string activeConn = ConnectionHelper.GetActiveConnectionString();
                    if (!string.IsNullOrEmpty(activeConn))
                        preferredKey = SchemaCache.Instance.GetConnectionKey(activeConn);
                }
                catch { }
            }

            if (!string.IsNullOrEmpty(preferredKey))
            {
                for (int i = 0; i < _servers.Count; i++)
                {
                    if (string.Equals(_servers[i].ServerName, preferredKey, StringComparison.OrdinalIgnoreCase))
                    {
                        ServerCombo.SelectedIndex = i;
                        break;
                    }
                }
            }

            if (ServerCombo.SelectedIndex < 0 && ServerCombo.Items.Count > 0)
                ServerCombo.SelectedIndex = 0;

            // SelectionChanged is suppressed while loading, so whatever we just selected has to load its
            // databases here - unconditionally. Gating this on a single server or a pending target left the
            // ordinary first open (two or more connected servers, no Object Explorer target) with a server
            // named in the combo and an empty database list, and reselecting the same item fires nothing:
            // the only way out was to pick another server and come back.
            if (ServerCombo.SelectedIndex >= 0)
                LoadDatabasesForSelectedServer();
        }
        finally
        {
            _isLoadingServers = false;
        }

        UpdateConnectionInfo();
    }

    /// <summary>
    /// Selects the databases the default scope asks for. <c>AllCachedDatabases</c> selects the lot, which is
    /// what this always did; <c>CurrentDatabase</c> selects the one the active connection is pointing at.
    ///
    /// <para>Falls back to selecting all when the current database cannot be named or is not in the list -
    /// which is the normal case when the chosen server is not the one the active query window is on. An
    /// empty selection would be the literal reading of "current database" there, and it makes the window
    /// open unable to search anything, reported as "Select at least one database" for a scope the user never
    /// chose per search.</para>
    /// </summary>
    private void ApplyDefaultScope(List<string> databases)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        if (SQLExtendedSettings.Current.DefaultSearchScope == SearchScope.CurrentDatabase)
        {
            string current = null;
            try { current = ConnectionHelper.GetCurrentDatabaseName(); } catch { }

            if (!string.IsNullOrEmpty(current) && databases.Contains(current))
            {
                DatabaseList.SelectedItem = current;
                return;
            }
        }

        DatabaseList.SelectAll();
    }

    private void ServerCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_isLoadingServers) return;
        LoadDatabasesForSelectedServer();
    }

    private void LoadDatabasesForSelectedServer()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        DatabaseList.Items.Clear();

        var serverInfo = GetSelectedServer();
        if (serverInfo == null) return;

        StatusText.Text = Loc.Instance["Search_LoadingDatabases"];

        string connStr = serverInfo.ConnectionString;
        if (string.IsNullOrEmpty(connStr))
        {
            // Try to get connection from active editor if server matches
            try
            {
                string active = ConnectionHelper.GetActiveConnectionString();
                if (!string.IsNullOrEmpty(active))
                {
                    string activeKey = SchemaCache.Instance.GetConnectionKey(active);
                    if (string.Equals(activeKey, serverInfo.ServerName, StringComparison.OrdinalIgnoreCase))
                        connStr = active;
                }
            }
            catch { }
        }

        if (string.IsNullOrEmpty(connStr))
        {
            StatusText.Text = Loc.Instance["Search_NoConnectionForServer"];
            return;
        }

        // Store for later use
        serverInfo.ConnectionString = connStr;

        // The read is a round trip, and the combo above it stays live: switching servers while it runs used to
        // paint the previous server's databases under the new server's name, and the selection that followed was
        // applied to a list the user was no longer looking at.
        string requestedServer = serverInfo.ServerName;

        _ = Task.Run(() =>
        {
            var databases = ObjectExplorerHelper.GetDatabases(connStr);

            Dispatcher.BeginInvoke(new Action(() =>
            {
                var current = GetSelectedServer();
                if (current == null || !string.Equals(current.ServerName, requestedServer, StringComparison.OrdinalIgnoreCase))
                    return;

                DatabaseList.Items.Clear();
                foreach (string db in databases)
                    DatabaseList.Items.Add(db);

                // Pre-select the pending target database (from the OE menu) when present; else the remembered
                // selection, or every database on a first open. A target chosen from Object Explorer is an
                // explicit answer to the same question, so it wins.
                string pendingDb = _pendingTargetDatabase;
                _pendingTargetDatabase = null;
                if (!string.IsNullOrEmpty(pendingDb) && databases.Contains(pendingDb))
                    DatabaseList.SelectedItem = pendingDb;
                else
                    RestoreDatabaseSelection(databases);

                UpdateDatabaseSummary();
                StatusText.Text = Loc.Instance.Format("Search_DatabasesFound", databases.Count);
            }));
        });
    }

    private void RefreshServers_Click(object sender, RoutedEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        LoadServers();
    }

    private void SelectAllDatabases_Click(object sender, RoutedEventArgs e)
    {
        DatabaseList.SelectAll();
        UpdateDatabaseSummary();
    }

    private void SelectNoDatabases_Click(object sender, RoutedEventArgs e)
    {
        DatabaseList.UnselectAll();
        UpdateDatabaseSummary();
    }

    private ObjectExplorerHelper.ServerInfo GetSelectedServer()
    {
        return (ServerCombo.SelectedItem as ComboBoxItem)?.Tag as ObjectExplorerHelper.ServerInfo;
    }

    private List<string> GetSelectedDatabases()
    {
        var result = new List<string>();
        foreach (var item in DatabaseList.SelectedItems)
        {
            if (item is string s)
                result.Add(s);
            else
                result.Add(item?.ToString() ?? "");
        }
        return result;
    }

    private string GetTypeFilter()
    {
        var types = new List<string>();
        if (ChkTypeTables.IsChecked == true) types.Add("U");
        if (ChkTypeViews.IsChecked == true) types.Add("V");
        if (ChkTypeProcs.IsChecked == true) types.Add("P");
        if (ChkTypeFunctions.IsChecked == true) { types.Add("FN"); types.Add("IF"); types.Add("TF"); }

        // If all or none selected, return null (no filter)
        if (types.Count == 0 || types.Count >= 7) return null;
        return string.Join(",", types);
    }

    // --- Search ---

    private void SearchTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _debounceTimer.Stop();
            ExecuteSearch();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SearchTextBox.Clear();
            CancelPendingSearch();
            _previewVersion++;
            ResultsList.ItemsSource = null;
            ClearPreview();
            StatusText.Text = Loc.Instance["Search_Ready"];
            e.Handled = true;
        }
    }

    private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _debounceTimer.Stop();
        if (!string.IsNullOrWhiteSpace(SearchTextBox.Text) && SearchTextBox.Text.Length >= 2)
        {
            _debounceTimer.Start();
        }
        else if (string.IsNullOrEmpty(SearchTextBox.Text))
        {
            CancelPendingSearch();
            _previewVersion++;
            ResultsList.ItemsSource = null;
            ClearPreview();
            StatusText.Text = Loc.Instance["Search_Ready"];
        }
    }

    private void Search_Click(object sender, RoutedEventArgs e) => ExecuteSearch();

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        // Clearing means the answer no longer matters. The run kept going, finished a minute later and repainted
        // rows into a list the user had just emptied.
        CancelPendingSearch();
        _previewVersion++;
        SearchTextBox.Clear();
        ResultsList.ItemsSource = null;
        ClearPreview();
        StatusText.Text = Loc.Instance["Search_Ready"];
        SearchTextBox.Focus();
    }

    private void CancelPendingSearch()
    {
        try
        {
            _searchCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already finished and disposed; there is nothing left to cancel.
        }
    }

    private void ExecuteSearch()
        {
            string searchTerm = SearchTextBox.Text?.Trim();
            if (string.IsNullOrWhiteSpace(searchTerm))
                return;

            var serverInfo = GetSelectedServer();
            if (serverInfo == null)
            {
                StatusText.Text = Loc.Instance["Search_SelectServerFirst"];
                return;
            }

            var selectedDatabases = GetSelectedDatabases();
            if (selectedDatabases.Count == 0)
            {
                StatusText.Text = Loc.Instance["Search_SelectAtLeastOneDatabase"];
                return;
            }

            // A search is the moment the window's options become "the last options": remember them for the
            // next session, on top of the per-frame save on close.
            SaveSearchOptions(selectedDatabases);

            _searchCts?.Cancel();
            _searchCts = new CancellationTokenSource();
            var token = _searchCts.Token;

            var options = BuildSearchOptions();

            // Agent job steps are not part of SearchOptions: they live in msdb, belong to the server rather than to
            // any of the selected databases, and none of the cache plumbing SearchOptions drives knows about them.
            bool searchJobSteps = SearchJobStepsCheck.IsChecked == true;

            string connStr = serverInfo.ConnectionString;
            string connectionKey = SchemaCache.Instance.GetConnectionKey(connStr);

            var databaseOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < selectedDatabases.Count; i++)
                databaseOrder[selectedDatabases[i]] = i;

            // Say what it is waiting for. A first search on a server whose databases are not cached spends its time
            // indexing, and a bare "Searching" over a minute of that reads as a hang.
            int uncached = selectedDatabases.Count(db => SchemaCache.Instance.GetState(connectionKey, db) != CacheState.Ready);
            StatusText.Text = uncached == 0
                ? Loc.Instance["Search_Searching"]
                : Loc.Instance.Format("Search_IndexingFirst", uncached);

            _ = Task.Run(() => RunSearchAsync(searchTerm, options, searchJobSteps, connStr, connectionKey, selectedDatabases, databaseOrder, token));
        }

        /// <summary>
        /// The search itself, off the UI thread. The order matters: the databases are indexed first, because a
        /// database that was still loading used to be searched while empty, and the status line then said "No
        /// matches found" for a database nobody had looked at yet.
        ///
        /// <para>Agent job steps run alongside the indexing rather than after it: they come from msdb, which the
        /// schema cache knows nothing about, so they are the one part of the answer that need not wait.</para>
        /// </summary>
        private async Task RunSearchAsync(string searchTerm, SearchOptions options, bool searchJobSteps, string connectionString,
                                          string connectionKey, List<string> databases, Dictionary<string, int> databaseOrder, CancellationToken token)
        {
            try
            {
                var cache = SchemaCache.Instance;

                Task<JobStepSearchService.Result> jobTask = searchJobSteps
                    ? JobStepSearchService.SearchAsync(connectionString, searchTerm, options.MaxResults, options.WholeWord, options.Wildcard, token)
                    : null;

                var unindexed = await EnsureDatabasesIndexedAsync(connectionString, connectionKey, databases, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                var hits = new List<(string Database, int DatabaseOrder, SearchResult Result)>();
                foreach (string db in databases)
                {
                    token.ThrowIfCancellationRequested();
                    foreach (var result in cache.Search(connectionKey, db, searchTerm, options))
                        hits.Add((db, databaseOrder[db], result));
                }

                // One row per object, best match first: four matching columns on one table are one table.
                var results = SearchResultRanking.Group(searchTerm, options.WholeWord, hits)
                    .Select(group => new SearchResultViewModel(group, connectionKey, connectionString))
                    .ToList();
                int hitCount = results.Sum(r => r.HitCount);

                JobStepSearchService.Result jobResult = null;
                if (jobTask != null)
                {
                    jobResult = await jobTask.ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    results.AddRange(jobResult.Matches.Select(m => new SearchResultViewModel(m, connectionKey, connectionString)));
                }

                int jobCount = jobResult?.Matches.Count ?? 0;
                string jobServer = jobResult?.ServerName;

                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (token.IsCancellationRequested) return;
                    _jobServerName = jobServer ?? _jobServerName;
                    ResultsList.ItemsSource = results;
                    StatusText.Text = BuildResultStatus(results.Count, hitCount, databases.Count, unindexed.Count, jobCount, jobResult);
                }));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    StatusText.Text = Loc.Instance.Format("Search_Error", ex.Message);
                }));
            }
        }

        /// <summary>
        /// What the status line says once the list is filled. A search that could not index a database says so
        /// instead of "no matches": the two look identical on screen and only one of them is an answer.
        /// </summary>
        private static string BuildResultStatus(int objects, int hits, int databases, int unindexed, int jobSteps, JobStepSearchService.Result jobResult)
        {
            string warning = JobStepWarningText(jobResult);

            if (objects == 0 && jobSteps == 0)
                return unindexed == 0
                    ? Loc.Instance["Search_NoMatches"]
                    : Loc.Instance.Format("Search_NoMatchesUnindexed", unindexed);

            string message = jobSteps == 0
                ? Loc.Instance.Format("Search_Matches", objects, databases, hits)
                : Loc.Instance.Format("Search_MatchesWithJobs", objects, databases, hits, jobSteps);
            if (unindexed > 0)
                message += " " + Loc.Instance.Format("Search_Incomplete", unindexed);
            if (!string.IsNullOrEmpty(warning))
                message += " " + warning;
            return message;
        }

        /// <summary>
        /// The job step search's own warning, in the interface language. It is never dropped: a restricted login
        /// sees only its own jobs and a missing Agent returns nothing at all, and both are indistinguishable from
        /// "no job step matches" without it.
        /// </summary>
        private static string JobStepWarningText(JobStepSearchService.Result jobResult)
        {
            return jobResult?.WarningKind switch
            {
                JobStepWarning.ReadFailed => Loc.Instance.Format("Search_JobWarningReadFailed", jobResult.WarningDetail),
                JobStepWarning.NoResponse => Loc.Instance["Search_JobWarningNoResponse"],
                JobStepWarning.AgentNotInstalled => Loc.Instance["Search_JobWarningNoAgent"],
                JobStepWarning.RestrictedLogin => Loc.Instance["Search_JobWarningRestricted"],
                _ => null
            };
        }

        /// <summary>
        /// Waits for the databases about to be searched to be in the cache, and reports the ones that are not.
        ///
        /// <para>Returns the databases still unindexed: a load that failed, or one that outlasted
        /// <see cref="IndexWaitTimeout"/>. They are still searched — whatever is in the cache answers something,
        /// and the status line says the answer is incomplete.</para>
        /// </summary>
        private async Task<List<string>> EnsureDatabasesIndexedAsync(string connectionString, string connectionKey, List<string> databases, CancellationToken token)
        {
            var cache = SchemaCache.Instance;
            var pending = new List<Task>();

            foreach (string db in databases)
            {
                token.ThrowIfCancellationRequested();
                if (cache.GetState(connectionKey, db) == CacheState.Ready) continue;
                pending.Add(LoadOrJoinAsync(connectionString, connectionKey, db));
            }

            if (pending.Count > 0)
            {
                var all = Task.WhenAll(pending);
                var finished = await Task.WhenAny(all, Task.Delay(IndexWaitTimeout, token)).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                if (finished == all)
                {
                    try { await all.ConfigureAwait(false); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        // LoadDatabaseAsync records its own failures as CacheState.Error; this is the unexpected kind.
                        Diagnostics.SQLExtendedLog.Error("Search", "Waiting for the schema cache before a search failed", ex);
                    }
                }
                else
                {
                    // Still indexing. The exception is observed here so it cannot surface as an unobserved task.
                    _ = all.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default);
                }
            }

            return databases.Where(db => cache.GetState(connectionKey, db) != CacheState.Ready).ToList();
        }

        /// <summary>Joins a load already in flight for this database rather than queueing a second one behind it.</summary>
        private Task LoadOrJoinAsync(string connectionString, string connectionKey, string database)
        {
            string key = connectionKey + "|" + database;
            if (_pendingLoads.TryGetValue(key, out var running) && !running.IsCompleted)
                return running;

            string databaseConnectionString = ConnectionHelper.GetConnectionStringForDatabase(connectionString, database);
            var load = SchemaCache.Instance.LoadDatabaseAsync(databaseConnectionString, database);
            _pendingLoads[key] = load;
            return load;
        }

    private SearchOptions BuildSearchOptions()
    {
        return new SearchOptions
        {
            TypeFilter = GetTypeFilter(),
            SearchObjectNames = SearchObjectNamesCheck.IsChecked == true,
            SearchColumnNames = SearchColumnNamesCheck.IsChecked == true,
            SearchDefinitions = SearchDefinitionsCheck.IsChecked == true,
            WholeWord = MatchWholeWordCheck.IsChecked == true,
            Wildcard = WildcardCheck.IsChecked == true,
            MaxResults = MaxResultsSetting()
        };
    }

    private void UpdateConnectionInfo()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            var server = GetSelectedServer();
            string db = null;
            try { db = ConnectionHelper.GetCurrentDatabaseName(); } catch { }

            ConnectionText.Text = server != null
                ? (string.IsNullOrEmpty(db) ? server.DisplayName : $"{server.DisplayName} / {db}")
                : "";
        }
        catch
        {
            ConnectionText.Text = "";
        }
    }

    // --- Syntax highlighting ---

    private void InitializeSyntaxHighlighting()
    {
        // The embedded T-SQL definition, recoloured for a light theme and re-applied on a switch.
        Theme.TsqlHighlighting.Attach(PreviewEditor, TempTableEditor);
    }

    // --- Schema preview ---

    private void ResultsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ResultsList.SelectedItem is SearchResultViewModel vm)
            LoadSchemaPreview(vm);
        else
            ClearPreview();
    }

    private void LoadSchemaPreview(SearchResultViewModel vm)
    {
        if (vm.IsJobStep)
        {
            ShowJobStepPreview(vm);
            return;
        }

        bool isTable = vm.ObjectType == "U";

        TempTableTab.Visibility = isTable ? Visibility.Visible : Visibility.Collapsed;
        if (!isTable && PreviewTabs.SelectedItem == TempTableTab)
            PreviewTabs.SelectedItem = SchemaTab;

        string dbPrefix = !string.IsNullOrEmpty(vm.DatabaseName) ? $"{vm.DatabaseName}." : "";
        string objectName = vm.MatchLocation == "ColumnName"
            ? $"{dbPrefix}{vm.SchemaName}.{vm.ObjectName}"
            : $"{dbPrefix}{vm.SchemaName}.{vm.DisplayName}";

        // The object being loaded - on a column match that is the table, not the column (DisplayName).
        PreviewHeader.Text = Loc.Instance.Format("Search_PreviewLoading", objectName);
        PreviewHeader.SetResourceReference(ForegroundProperty, "SqlxHeading");
        PreviewEditor.Text = "";
        TempTableEditor.Text = "";

        string targetConnStr = ConnectionHelper.GetConnectionStringForDatabase(vm.ConnectionString, vm.DatabaseName);
        int version = ++_previewVersion;

        _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
        {
            string schemaScript = null;
            Exception error = null;

            await Task.Run(() =>
            {
                try
                {
                    schemaScript = SchemaQueryService.GetSchemaScript(targetConnStr, objectName, vm.ConnectionKey);
                }
                catch (Exception ex) { error = ex; }
            });

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

            // The user selected another row while this script was on its way. Rendering it now would show one
            // object's script under the next object's heading, which reads as a wrong script rather than as a
            // race.
            if (version != _previewVersion) return;

            if (error != null)
            {
                SetPreviewText(vm, Loc.Instance.Format("Search_PreviewError", error.Message), isError: true);
            }
            else if (!string.IsNullOrEmpty(schemaScript))
            {
                SetPreviewText(vm, schemaScript, isError: false);

                if (isTable)
                {
                    var settings = SQLExtendedSettings.Load();
                    TempTableEditor.Text = TempTableScriptBuilder.Build(schemaScript, vm.ObjectName, settings.TempTableDropIfExists);
                }
            }
            else
            {
                SetPreviewText(vm, Loc.Instance.Format("Search_NoSchema", objectName), isError: true);
            }
        });
    }

    /// <summary>
    /// Shows a job step's command in the preview pane. No round trip: the command text came back with the
    /// search itself, which is the whole reason job steps are read live rather than from a cache.
    ///
    /// The header is commented with <c>--</c> even for a CmdExec or PowerShell step. Those are not T-SQL and
    /// the pane's highlighting will be wrong for them regardless; what matters is that the command is shown
    /// verbatim below a header saying which subsystem runs it.
    /// </summary>
    private void ShowJobStepPreview(SearchResultViewModel vm)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _previewVersion++;

        var step = vm.JobStep;

        TempTableTab.Visibility = Visibility.Collapsed;
        if (PreviewTabs.SelectedItem == TempTableTab)
            PreviewTabs.SelectedItem = SchemaTab;

        var sb = new System.Text.StringBuilder();
        string disabled = step.JobEnabled ? "" : Loc.Instance["Search_PreviewJobDisabled"];
        sb.AppendLine(Loc.Instance.Format("Search_PreviewJob", step.JobName, disabled));
        sb.AppendLine(Loc.Instance.Format("Search_PreviewStep", step.StepId, step.StepName));
        if (!string.IsNullOrEmpty(step.Subsystem))
            sb.AppendLine(Loc.Instance.Format("Search_PreviewSubsystem", step.Subsystem));
        if (!string.IsNullOrEmpty(step.StepDatabase))
            sb.AppendLine(Loc.Instance.Format("Search_PreviewDatabase", step.StepDatabase));
        sb.AppendLine("-- " + new string('-', 70));
        sb.AppendLine();
        sb.Append(step.Command ?? Loc.Instance["Search_PreviewEmptyCommand"]);

        PreviewHeader.Text = Loc.Instance.Format("Search_PreviewJobHeader", step.JobName, vm.StepDisplay);
        PreviewHeader.SetResourceReference(ForegroundProperty, "SqlxHeading");

        _searchHighlighter.SearchTerm = SearchTextBox.Text?.Trim();
        _searchHighlighter.WholeWord = MatchWholeWordCheck.IsChecked == true;
        _searchHighlighter.Wildcard = WildcardCheck.IsChecked == true;
        PreviewEditor.Text = sb.ToString();
        RevealFirstMatchInPreview(sb.ToString());
        TempTableEditor.Text = "";
    }

    /// <summary>
    /// Paints one preview. Must be called on the UI thread: it used to post itself through
    /// <c>Dispatcher.BeginInvoke</c>, which put the paint one message-loop turn after the caller's generation check —
    /// so the check passed, the user picked another row, and the queued paint then landed on the new row's header.
    /// </summary>
    private void SetPreviewText(SearchResultViewModel vm, string text, bool isError)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        string dbPrefix = !string.IsNullOrEmpty(vm.DatabaseName) ? $"{vm.DatabaseName}." : "";
        string headerName = vm.MatchLocation == "ColumnName"
            ? $"{dbPrefix}{vm.SchemaName}.{vm.ObjectName}"
            : $"{dbPrefix}{vm.SchemaName}.{vm.DisplayName}";

        PreviewHeader.Text = headerName;
        PreviewHeader.SetResourceReference(ForegroundProperty, isError ? "SqlxError" : "SqlxHeading");

        _searchHighlighter.SearchTerm = isError ? null : SearchTextBox.Text?.Trim();
        _searchHighlighter.WholeWord = MatchWholeWordCheck.IsChecked == true;
        _searchHighlighter.Wildcard = WildcardCheck.IsChecked == true;
        PreviewEditor.Text = text;
        RevealFirstMatchInPreview(text);
    }

    /// <summary>
    /// Puts the first match in the preview in view, and selects it.
    ///
    /// <para>A definition match on line 400 of a procedure used to open the pane at line 1, with the hit
    /// somewhere below the fold — which on screen is indistinguishable from "this object does not contain what
    /// you searched for". The term is the one the highlighter is already painting with, so the scroll cannot
    /// land on a different occurrence than the highlighted one.</para>
    /// </summary>
    private void RevealFirstMatchInPreview(string text)
    {
        string term = _searchHighlighter.SearchTerm;
        if (string.IsNullOrEmpty(term) || string.IsNullOrEmpty(text))
            return;

        // The same matcher the highlighter paints with, wildcard included: looking for the literal text of
        // "person*" found nothing, so the pane opened at line 1 with no selection and no highlight.
        if (!SearchTextMatcher.TryFind(text, term, 0, _searchHighlighter.WholeWord, _searchHighlighter.Wildcard, out int index, out int length))
            return;

        try
        {
            var document = PreviewEditor.Document;
            if (document == null)
                return;

            int offset = Math.Min(index, document.TextLength);
            PreviewEditor.ScrollToLine(document.GetLineByOffset(offset).LineNumber);
            PreviewEditor.Select(offset, Math.Min(Math.Max(1, length), document.TextLength - offset));
        }
        catch (Exception ex)
        {
            // The text is already in the pane; a failed scroll costs the highlight, not the preview.
            Diagnostics.SQLExtendedLog.Warning("Search", "Could not bring the match into view in the preview", ex);
        }
    }

    private void ClearPreview()
    {
        _previewVersion++;
        PreviewHeader.Text = Loc.Instance["Search_SelectResult"];
        PreviewHeader.SetResourceReference(ForegroundProperty, "SqlxTextMuted");
        _searchHighlighter.SearchTerm = null;
        _tempTableHighlighter.SearchTerm = null;
        PreviewEditor.Text = "";
        TempTableEditor.Text = "";
        TempTableTab.Visibility = Visibility.Collapsed;
        PreviewTabs.SelectedItem = SchemaTab;
    }

    // --- Result actions ---

    private void ResultsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        ViewSchemaDialogForSelectedResult();
    }

    private void ViewSchemaDialog_Click(object sender, RoutedEventArgs e)
    {
        ViewSchemaDialogForSelectedResult();
    }

    private void CopyName_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsList.SelectedItem is SearchResultViewModel vm)
        {
            try { Clipboard.SetText(vm.DisplayName); } catch { }
        }
    }

    private void CopyQualifiedName_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsList.SelectedItem is SearchResultViewModel vm)
        {
            try { Clipboard.SetText(vm.QualifiedName); } catch { }
        }
    }

    private void CopySchemaScript_Click(object sender, RoutedEventArgs e)
    {
        string text = PreviewTabs.SelectedItem == TempTableTab
            ? TempTableEditor.Text
            : PreviewEditor.Text;
        if (!string.IsNullOrWhiteSpace(text))
        {
            try { Clipboard.SetText(text); } catch { }
        }
    }

    private void FindReferences_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsList.SelectedItem is SearchResultViewModel vm)
        {
            SearchTextBox.Text = vm.DisplayName;
            SearchObjectNamesCheck.IsChecked = false;
            SearchColumnNamesCheck.IsChecked = false;
            SearchDefinitionsCheck.IsChecked = true;
            ExecuteSearch();
        }
    }

    /// <summary>
    /// Selects the selected row's object in Object Explorer — the search window's counterpart of the editor's
    /// Locate command, and half of why a result is worth having: before this a row could be copied, scripted or
    /// opened in the schema dialog, but the object it names could not be reached in the tree.
    ///
    /// <para>The target is resolved on the server rather than taken from the row: the row carries a name and a
    /// type, not the identity (schema, parent, trigger's table) <see cref="ObjectExplorerHelper.RevealAsync"/>
    /// walks to. A job step has no object at all, so it is reported rather than guessed at.</para>
    /// </summary>
    private void LocateSelectedResultInObjectExplorer()
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        if (ResultsList.SelectedItem is not SearchResultViewModel vm)
            return;

        if (vm.IsJobStep)
        {
            StatusText.Text = Loc.Instance["Search_LocateJobStep"];
            return;
        }

        string objectName = string.IsNullOrEmpty(vm.SchemaName) ? vm.ObjectName : $"{vm.SchemaName}.{vm.ObjectName}";
        string displayName = vm.QualifiedName;
        string connectionString = vm.ConnectionString;
        string databaseName = vm.DatabaseName;

        StatusText.Text = Loc.Instance.Format("Search_Locating", displayName);

        _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
        {
            try
            {
                SchemaQueryService.ResolvedObject target = null;
                if (!string.IsNullOrEmpty(databaseName))
                {
                    string targetConnectionString = ConnectionHelper.GetConnectionStringForDatabase(connectionString, databaseName);
                    await Task.Run(() => target = SchemaQueryService.ResolveObject(targetConnectionString, objectName)).ConfigureAwait(false);
                }

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

                if (target == null)
                {
                    StatusText.Text = Loc.Instance.Format("Search_LocateNotFound", displayName);
                    return;
                }

                string server = ConnectionHelper.NormalizeHarvestedDataSource(new SqlConnectionStringBuilder(connectionString).DataSource);
                var outcome = await ObjectExplorerHelper.RevealAsync(server, target, connectWith: null, strictServer: true, activate: true);

                StatusText.Text = outcome switch
                {
                    ObjectExplorerHelper.RevealOutcome.Found => Loc.Instance.Format("Search_Located", target.QualifiedName),
                    ObjectExplorerHelper.RevealOutcome.Partial => Loc.Instance.Format("Search_LocatedPartial", target.QualifiedName),
                    ObjectExplorerHelper.RevealOutcome.DatabaseNotFound => Loc.Instance.Format("Search_LocateDatabaseNotFound", target.Database),
                    ObjectExplorerHelper.RevealOutcome.ServerNotConnected => Loc.Instance["Search_LocateServerNotConnected"],
                    _ => Loc.Instance["Search_LocateNoObjectExplorer"]
                };
            }
            catch (Exception ex)
            {
                StatusText.Text = Loc.Instance.Format("Search_LocateFailed", ex.Message);
            }
        });
    }

    private void LocateInObjectExplorer_Click(object sender, RoutedEventArgs e)
    {
        LocateSelectedResultInObjectExplorer();
    }

    private void OpenJobProperties_Click(object sender, RoutedEventArgs e)
    {
        OpenJobPropertiesForSelectedResult();
    }

    /// <summary>
    /// Opens SSMS's own Job Properties dialog for the selected job step — the job equivalent of "Open in
    /// Schema Viewer", and what a double-click on a job step result does.
    ///
    /// Everything about the launch is <see cref="JobDialogLauncher"/>'s; the only thing this adds is the
    /// server name, which has to be the SMO name rather than the connection string's Data Source and is
    /// therefore taken from the search probe rather than guessed here.
    /// </summary>
    private void OpenJobPropertiesForSelectedResult()
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        if (ResultsList.SelectedItem is not SearchResultViewModel vm || !vm.IsJobStep)
        {
            StatusText.Text = Loc.Instance["Search_SelectJobStepFirst"];
            return;
        }

        if (string.IsNullOrEmpty(_jobServerName))
        {
            StatusText.Text = Loc.Instance["Search_ServerNameUnknown"];
            return;
        }

        var uiShell = Package.GetGlobalService(typeof(SVsUIShell)) as IVsUIShell;
        IntPtr owner = IntPtr.Zero;
        uiShell?.GetDialogOwnerHwnd(out owner);

        try
        {
            uiShell?.EnableModeless(0);
            StatusText.Text = Loc.Instance.Format("Search_OpeningJobProperties", vm.JobStep.JobName);
            JobDialogLauncher.ShowJobProperties(ServiceProvider.GlobalProvider, _jobServerName, vm.JobStep.JobId, vm.JobStep.JobName,
                                                JobStepSearchService.BuildConnectionString(vm.ConnectionString), owner);
            StatusText.Text = Loc.Instance.Format("Search_ClosedJobProperties", vm.JobStep.JobName);
        }
        catch (Exception ex)
        {
            // Undocumented SSMS internals: a servicing update that moves one of the types costs this one
            // action. Object Explorer and the Agent jobs dashboard are both still there as the way in.
            StatusText.Text = Loc.Instance.Format("Search_JobPropertiesFailed", JobDialogLauncher.Innermost(ex).Message);
        }
        finally
        {
            uiShell?.EnableModeless(1);
        }
    }

    private void ViewSchemaDialogForSelectedResult()
    {
        if (ResultsList.SelectedItem is not SearchResultViewModel vm)
            return;

        // A job step has nothing to script — the job equivalent of the schema dialog is SSMS's own properties
        // sheet, so a double-click on one goes there rather than reporting an object that cannot be found.
        if (vm.IsJobStep)
        {
            OpenJobPropertiesForSelectedResult();
            return;
        }

        try
        {
            string objectName = vm.MatchLocation == "ColumnName"
                ? $"{vm.SchemaName}.{vm.ObjectName}"
                : $"{vm.SchemaName}.{vm.DisplayName}";

            string targetConnStr = ConnectionHelper.GetConnectionStringForDatabase(vm.ConnectionString, vm.DatabaseName);
            string connectionKey = vm.ConnectionKey;
            string databaseName = vm.DatabaseName;

            // Off the UI thread, like the preview path above: for a module defined WITH ENCRYPTION the
            // script is built by opening an administrator connection and briefly ALTERing the object, which
            // inline would freeze SSMS until it finished.
            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                string schemaScript = null;
                Exception error = null;

                await Task.Run(() =>
                {
                    try { schemaScript = SchemaQueryService.GetSchemaScript(targetConnStr, objectName, connectionKey); }
                    catch (Exception ex) { error = ex; }
                });

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

                if (error != null)
                {
                    StatusText.Text = Loc.Instance.Format("Search_Error", error.Message);
                }
                else if (!string.IsNullOrEmpty(schemaScript))
                {
                    new SchemaDialog(objectName, schemaScript, targetConnStr).ShowDialog();
                }
                else
                {
                    string dbInfo = !string.IsNullOrEmpty(databaseName) ? Loc.Instance.Format("L_in_0_2751b539", databaseName) : "";
                    StatusText.Text = Loc.Instance.Format("Search_ObjectNotFound", objectName, dbInfo);
                }
            });
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.Instance.Format("Search_Error", ex.Message);
        }
    }
}
