using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using SQLExtended.SchemaCompare.Engine;
using SQLExtended.Theme;
using SQLExtended.Localization;

namespace SQLExtended.SchemaCompare.UI;

/// <summary>
/// The whole compare: sources, object list, options and diff. Hosted by the SSMS tool window and by the standalone
/// shell's MainWindow; what differs between the two is behind <see cref="ICompareHost"/>.
/// </summary>
public partial class SchemaCompareView : UserControl
{
    private readonly ICompareHost _host;
    private readonly CompareSettings _settings;
    private readonly DispatcherTimer _optionsDebounce;
    private SchemaSet _left, _right;
    private List<CompareItem> _items = new();

    /// <summary>Which objects the change script covers, by row key, so a tick survives re-normalising.</summary>
    private readonly Dictionary<string, bool> _included = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Rows handed out by the last <see cref="RefreshList"/>, for the header count.</summary>
    private readonly List<ItemView> _rows = new();

    private bool _busy;

    public SchemaCompareView()
    {
        _host = CompareHost.Current ?? throw new InvalidOperationException("CompareHost.Current must be set before the view is created.");
        _settings = _host.Settings;
        InitializeComponent();

        if (_host.HasThemeSwitch)
        {
            (_host.ThemeMode switch { "light" => ThemeLight, "dark" => ThemeDark, _ => ThemeSsms }).IsChecked = true;
            ThemeSwitch.ToolTip = _host.ThemeSource;
        }
        else
        {
            ThemeSwitch.Visibility = Visibility.Collapsed; // Inside SSMS the theme is SSMS's.
        }

        // Brushes handed out as values (the list's status glyphs, the chip) don't follow a resource swap; re-issue them.
        // Held only while loaded: the host's event outlives a closed tool window.
        EventHandler themeChanged = (_, _) =>
        {
            if (_host.HasThemeSwitch) ThemeSwitch.ToolTip = _host.ThemeSource;
            RefreshList((ObjectList.SelectedItem as ItemView)?.Key);
        };
        Loaded += (_, _) =>
        {
            _host.ThemeChanged -= themeChanged;
            _host.ThemeChanged += themeChanged;
        };
        Unloaded += (_, _) =>
        {
            _host.ThemeChanged -= themeChanged;
            SaveState();
        };

        OptionsHost.DataContext = _settings.Options;
        ShowIdentical.IsChecked = _settings.ShowIdentical;
        OriginalToggle.IsChecked = _settings.ShowOriginal;
        OptionsToggle.IsChecked = _settings.OptionsPanelOpen;
        ApplyOptionsPanel();
        LeftPath.ItemsSource = _settings.LeftHistory.ToList();
        RightPath.ItemsSource = _settings.RightHistory.ToList();
        LeftPath.Text = _settings.LeftHistory.FirstOrDefault() ?? "";
        RightPath.Text = _settings.RightHistory.FirstOrDefault() ?? "";

        // Checkbox clicks arrive in a burst when the user is working down the list; recompare once they stop.
        _optionsDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _optionsDebounce.Tick += async (_, _) =>
        {
            _optionsDebounce.Stop();
            await RecompareAsync();
        };

        Diff.HunkChanged += (_, _) => UpdateHunkText();
        SetStatus(Loc.Instance["L_Choose_two_sources_and_press_Compare_Each_4c9275ca"]);
    }

    public void SetLeft(string path) => LeftPath.Text = path;

    public void StartCompare(string left, string right)
    {
        LeftPath.Text = left;
        RightPath.Text = right;
        _ = CompareAsync();
    }

    private Window OwnerWindow => Window.GetWindow(this);

    /// <summary>Called on unload, and by the shell when its window closes.</summary>
    public void SaveState()
    {
        _settings.ShowIdentical = ShowIdentical.IsChecked == true;
        _settings.ShowOriginal = OriginalToggle.IsChecked == true;
        _settings.OptionsPanelOpen = OptionsToggle.IsChecked == true;
        _settings.Save();
    }

    // ---- loading and comparing ------------------------------------------------------------------------------

    private async void OnCompare(object sender, RoutedEventArgs e) => await CompareAsync();

    private async Task CompareAsync()
    {
        if (_busy) return;
        string leftPath = LeftPath.Text?.Trim().Trim('"'), rightPath = RightPath.Text?.Trim().Trim('"');
        if (string.IsNullOrEmpty(leftPath) || string.IsNullOrEmpty(rightPath))
        {
            SetStatus(Loc.Instance["L_Choose_a_source_and_a_target_first_2d375423"]);
            return;
        }

        // Anything a database side needs asked for (a password, a connection) is asked for here, on the UI thread,
        // before anything starts. The connection strings are taken here too, so the background work never asks the host.
        if (!PrepareSide(leftPath, out string leftConnection) || !PrepareSide(rightPath, out string rightConnection)) return;

        SetBusy(true);
        try
        {
            void Progress(string message) => Dispatcher.BeginInvoke(new Action(() => SetStatus(message)));
            var started = Stopwatch.StartNew();
            var leftTask = LoadSource(leftPath, leftConnection, "Left", Progress);
            var rightTask = LoadSource(rightPath, rightConnection, "Right", Progress);
            _left = await leftTask;
            _right = await rightTask;

            CompareSettings.Remember(_settings.LeftHistory, leftPath);
            CompareSettings.Remember(_settings.RightHistory, rightPath);
            LeftPath.ItemsSource = _settings.LeftHistory.ToList();
            RightPath.ItemsSource = _settings.RightHistory.ToList();
            LeftPath.Text = leftPath;
            RightPath.Text = rightPath;
            _settings.Save();

            LeftInfo.Text = Describe(_left);
            RightInfo.Text = Describe(_right);
            LeftInfo.ToolTip = Warnings(_left);
            RightInfo.ToolTip = Warnings(_right);

            await RecompareAsync(fromCompare: true);
            SetStatus(Loc.Instance.Format("L_Compared_in_0_0_0_s_1_2_412e7965", started.Elapsed.TotalSeconds, Summary(), WarningSummary()));
        }
        catch (Exception ex)
        {
            SetStatus(Loc.Instance.Format("L_Couldn_t_compare_0_4c0c7956", ex.Message));
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>A folder or project is read from disk; a live database is scripted into a cache folder first.</summary>
    private static Task<SchemaSet> LoadSource(string path, string connectionString, string side, Action<string> progress)
    {
        if (connectionString == null) return Task.Run(() => ObjectExtractor.Load(path, progress));
        return Task.Run(() => DatabaseSide.Load(path, connectionString, side, progress));
    }

    /// <summary>
    /// For a <c>mssql://</c> side: lets the host ask for whatever it needs, then takes the connection string. A folder
    /// or project gets a null connection string. False when the compare can't go ahead; the status line says why.
    /// </summary>
    private bool PrepareSide(string path, out string connectionString)
    {
        connectionString = null;
        if (!DatabaseSide.IsDatabase(path)) return true;
        if (!DatabaseSide.TryParse(path, out string server, out string database))
        {
            SetStatus(Loc.Instance.Format("L_0_isn_t_a_database_use_1_server_database_3d587220", path, DatabaseSide.Prefix));
            return false;
        }

        if (!_host.PrepareDatabase(OwnerWindow, path, server, out string message))
        {
            SetStatus(message ?? Loc.Instance["L_Compare_cancelled_58680ac7"]);
            return false;
        }

        connectionString = _host.ConnectionStringFor(server, database);
        return true;
    }

    /// <summary>Re-normalises with the current options without re-reading the files.</summary>
    private async Task RecompareAsync(bool fromCompare = false)
    {
        if (_left == null || _right == null) return;

        var options = _settings.Options.Clone();
        var left = _left;
        var right = _right;
        string selectedKey = (ObjectList.SelectedItem as ItemView)?.Item.Left?.Key ?? (ObjectList.SelectedItem as ItemView)?.Item.Right?.Key;

        if (!fromCompare) SetStatus(Loc.Instance["L_Applying_options_686f1143"]);
        _items = await Task.Run(() => SchemaComparer.Compare(left, right, options));
        ScriptButton.IsEnabled = true;
        RefreshList(selectedKey);
        if (!fromCompare) SetStatus(Summary() + WarningSummary());
    }

    private static string Describe(SchemaSet set)
    {
        string kind = set.Kind switch
        {
            SourceKind.Export => Loc.Instance["L_Export_f3e4fadb"],
            SourceKind.DatabaseProject => Loc.Instance["L_Database_project_7fbf4ee0"],
            SourceKind.Database => Loc.Instance["L_Database_scripted_just_now_b59c2af3"],
            _ => Loc.Instance["L_Folder_30baa249"],
        };
        string text = Loc.Instance.Format("L_0_1_files_2_objects_cab8fc74", kind, set.FileCount, set.Objects.Count);
        if (set.Warnings.Count > 0) text += Loc.Instance.Format("L_0_1_hover_e82239d9", set.Warnings.Count, set.Warnings.Count == 1 ? Loc.Instance["L_warning_383fd7bf"] : Loc.Instance["L_warnings_bd207fab"]);
        return text;
    }

    private static string Warnings(SchemaSet set) => set.Warnings.Count == 0 ? null : string.Join(Environment.NewLine, set.Warnings.Take(40)) + (set.Warnings.Count > 40 ? Environment.NewLine + Loc.Instance.Format("L_and_0_more_8d6629e7", set.Warnings.Count - 40) : "");

    private string Summary()
    {
        int Count(CompareStatus s) => _items.Count(i => i.Status == s);
        return Loc.Instance.Format("L_0_different_1_only_in_the_source_2_only_in_538cecc2", Count(CompareStatus.Different), Count(CompareStatus.LeftOnly), Count(CompareStatus.RightOnly), Count(CompareStatus.Identical));
    }

    private string WarningSummary()
    {
        int warnings = (_left?.Warnings.Count ?? 0) + (_right?.Warnings.Count ?? 0);
        return warnings == 0 ? "" : Loc.Instance.Format("L_0_1_hover_the_source_line_under_each_path_7e3df9b5", warnings, warnings == 1 ? Loc.Instance["L_warning_383fd7bf"] : Loc.Instance["L_warnings_bd207fab"]);
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        CompareButton.IsEnabled = !busy;
        StatusFooter.SetBusy(StatusText, busy);
        Cursor = busy ? System.Windows.Input.Cursors.AppStarting : null;
    }

    private void SetStatus(string text) => StatusText.Text = text;

    // ---- the list -------------------------------------------------------------------------------------------

    private void OnFilterChanged(object sender, RoutedEventArgs e) => RefreshList((ObjectList.SelectedItem as ItemView)?.Key);

    /// <summary>One row per object. Whether it is ticked is carried by row key, so an options change keeps it.</summary>
    private ItemView ViewFor(CompareItem item)
    {
        string key = RowKey(item);
        bool included = !_included.TryGetValue(key, out bool ticked) || ticked;
        var view = new ItemView(item, included);
        view.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(ItemView.IsIncluded)) return;
            _included[key] = view.IsIncluded;
            UpdateIncludedText();
        };
        _rows.Add(view);
        return view;
    }

    private static string RowKey(CompareItem item) => item.Type + "|" + ((item.Left ?? item.Right)?.Key ?? item.DisplayName);

    private void UpdateIncludedText()
    {
        int total = _rows.Count(r => r.CanInclude);
        int included = _rows.Count(r => r.CanInclude && r.IsIncluded);
        IncludedText.Text = Loc.Instance.Format("L_0_of_1_included_cd871ef1", included, total);
    }

    private void OnIncludeAll(object sender, RoutedEventArgs e) => SetAllIncluded(true);

    private void OnIncludeNone(object sender, RoutedEventArgs e) => SetAllIncluded(false);

    private void SetAllIncluded(bool included)
    {
        foreach (var row in _rows.Where(r => r.CanInclude).ToList()) row.IsIncluded = included;
        UpdateIncludedText();
    }

    private void RefreshList(string selectedKey)
    {
        _rows.Clear();
        int Count(CompareStatus s) => _items.Count(i => i.Status == s);
        CountDifferent.Text = Loc.Instance.Format("L_Different_0_5b919aa9", Count(CompareStatus.Different));
        CountLeftOnly.Text = Loc.Instance.Format("L_Only_in_the_source_0_6dc296f2", Count(CompareStatus.LeftOnly));
        CountRightOnly.Text = Loc.Instance.Format("L_Only_in_the_target_0_c5fcf11b", Count(CompareStatus.RightOnly));
        CountIdentical.Text = Loc.Instance.Format("L_Identical_0_49f55803", Count(CompareStatus.Identical));

        string search = SearchBox.Text?.Trim() ?? "";
        var visible = _items.Where(i => i.Status switch
            {
                CompareStatus.Different => ShowDifferent.IsChecked == true,
                CompareStatus.LeftOnly => ShowLeftOnly.IsChecked == true,
                CompareStatus.RightOnly => ShowRightOnly.IsChecked == true,
                _ => ShowIdentical.IsChecked == true,
            })
            .Where(i => search.Length == 0 || i.DisplayName.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0 || i.Type.ToString().IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0)
            .Select(ViewFor).ToList();

        var grouped = new ListCollectionView(visible);
        grouped.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ItemView.TypeText)));
        ObjectList.ItemsSource = grouped;
        UpdateIncludedText();
        var reselect = selectedKey == null ? null : visible.FirstOrDefault(v => v.Key == selectedKey);
        if (reselect != null)
        {
            ObjectList.SelectedItem = reselect;
            ObjectList.ScrollIntoView(reselect);
            ShowSelected();
        }
        else if (visible.Count > 0)
        {
            ObjectList.SelectedIndex = 0;
        }
        else
        {
            ShowSelected();
        }
    }

    private void OnObjectSelected(object sender, SelectionChangedEventArgs e) => ShowSelected();

    private void ShowSelected()
    {
        if (ObjectList.SelectedItem is not ItemView view)
        {
            ObjectTitle.Text = ObjectType.Text = "";
            StatusChip.Visibility = Visibility.Collapsed;
            LeftFiles.Text = RightFiles.Text = "";
            ScriptObjectButton.IsEnabled = false;
            Diff.Clear();
            return;
        }

        var item = view.Item;
        ScriptObjectButton.IsEnabled = item.Status != CompareStatus.Identical;
        ObjectType.Text = TypeLabel(item.Type);
        ObjectTitle.Text = item.DisplayName;

        // The chip: the status colour as text on a faint wash of itself, readable in either theme.
        var color = (view.StatusBrush as SolidColorBrush)?.Color ?? Colors.Gray;
        StatusChip.Background = new SolidColorBrush(Color.FromArgb(0x2E, color.R, color.G, color.B));
        StatusChipText.Foreground = view.StatusBrush;
        StatusChipText.Text = view.StatusText;
        StatusChip.Visibility = Visibility.Visible;
        LeftFiles.Text = Files(item.Left, _left) ?? Loc.Instance["L_not_in_the_source_db75ed23"];
        RightFiles.Text = Files(item.Right, _right) ?? Loc.Instance["L_not_in_the_target_68a846dd"];
        LeftFiles.ToolTip = item.Left == null ? null : string.Join(Environment.NewLine, item.Left.Files);
        RightFiles.ToolTip = item.Right == null ? null : string.Join(Environment.NewLine, item.Right.Files);

        var options = _settings.Options;
        if (OriginalToggle.IsChecked == true)
        {
            // As written: only case and whitespace are ignored (they are line-level choices, not rewrites).
            Diff.Show(Normalizer.Raw(item.Left), Normalizer.Raw(item.Right), options.IgnoreCase, options.IgnoreWhitespace);
        }
        else
        {
            Diff.Show(item.LeftText, item.RightText, options.IgnoreCase, options.IgnoreWhitespace);
        }
    }

    private static string Files(SchemaObject obj, SchemaSet set)
    {
        if (obj == null) return null;
        var files = obj.Statements.Select(s => s.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return files.Count == 1 ? files[0] : Loc.Instance.Format("L_0_1_more_aa4796d2", files[0], files.Count - 1);
    }

    private void UpdateHunkText()
    {
        int count = Diff.HunkCount;
        HunkText.Text = Diff.Diff == null ? "" : count == 0 ? Loc.Instance["L_No_differences_shown_9b08376b"] : Loc.Instance.Format("L_Difference_0_of_1_a8b2520e", Math.Max(Diff.CurrentHunk + 1, 1), count);
    }

    private void OnNextDifference(object sender, RoutedEventArgs e)
    {
        if (Diff.HunkCount > 0 && Diff.CurrentHunk < Diff.HunkCount - 1) Diff.NextHunk();
        else OnNextObject(sender, e); // At the last difference, Next moves on to the next object, as WinMerge's does.
    }

    private void OnPreviousDifference(object sender, RoutedEventArgs e) => Diff.PreviousHunk();

    private void OnNextObject(object sender, RoutedEventArgs e)
    {
        if (ObjectList.SelectedIndex < ObjectList.Items.Count - 1) ObjectList.SelectedIndex++;
        ObjectList.ScrollIntoView(ObjectList.SelectedItem);
    }

    private void OnPreviousObject(object sender, RoutedEventArgs e)
    {
        if (ObjectList.SelectedIndex > 0) ObjectList.SelectedIndex--;
        ObjectList.ScrollIntoView(ObjectList.SelectedItem);
    }

    private void OnViewModeChanged(object sender, RoutedEventArgs e) => ShowSelected();

    // ---- options --------------------------------------------------------------------------------------------

    private void OnOptionChanged(object sender, RoutedEventArgs e)
    {
        _optionsDebounce.Stop();
        _optionsDebounce.Start();
    }

    private void OnOptionTextChanged(object sender, RoutedEventArgs e) => OnOptionChanged(sender, e);

    private async void OnResetOptions(object sender, RoutedEventArgs e)
    {
        _settings.Options = new CompareOptions();
        OptionsHost.DataContext = _settings.Options;
        await RecompareAsync();
    }

    private void OnOptionsToggled(object sender, RoutedEventArgs e) => ApplyOptionsPanel();

    private void OnThemeChosen(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || !_host.HasThemeSwitch) return; // The constructor's initial check, before the view exists.
        string mode = sender == ThemeLight ? "light" : sender == ThemeDark ? "dark" : "ssms";
        if (mode != _host.ThemeMode) _host.ThemeMode = mode;
    }

    private void ApplyOptionsPanel()
    {
        bool open = OptionsToggle.IsChecked == true;
        OptionsPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        OptionsColumn.Width = open ? new GridLength(310) : new GridLength(0);
    }

    // ---- sources --------------------------------------------------------------------------------------------

    private void OnBrowseLeft(object sender, RoutedEventArgs e) => Browse(LeftPath);

    private void OnBrowseRight(object sender, RoutedEventArgs e) => Browse(RightPath);

    private void Browse(ComboBox target)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog { Description = Loc.Instance["L_Choose_an_export_folder_a_database_project_bfa3e6dd"], ShowNewFolderButton = false };
        string current = target.Text?.Trim().Trim('"');
        try
        {
            if (!string.IsNullOrEmpty(current) && !DatabaseSide.IsDatabase(current))
            {
                string folder = File.Exists(current) ? Path.GetDirectoryName(current) : current;
                if (Directory.Exists(folder)) dialog.SelectedPath = folder;
            }
        }
        catch
        {
            // A remembered path on a disconnected drive just means no starting point.
        }

        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK) target.Text = dialog.SelectedPath;
    }

    private void OnDatabaseLeft(object sender, RoutedEventArgs e) => ChooseDatabase(LeftPath);

    private void OnDatabaseRight(object sender, RoutedEventArgs e) => ChooseDatabase(RightPath);

    private void ChooseDatabase(ComboBox target)
    {
        // Starting from the other side's server is the usual case: the same database on another environment is a new server.
        string current = DatabaseSide.IsDatabase(target.Text) ? target.Text : (target == LeftPath ? RightPath : LeftPath).Text;
        string chosen = _host.ChooseDatabase(OwnerWindow, current);
        if (chosen != null) target.Text = chosen;
    }

    private void OnSwap(object sender, RoutedEventArgs e)
    {
        (LeftPath.Text, RightPath.Text) = (RightPath.Text, LeftPath.Text);
        (_left, _right) = (_right, _left);
        (LeftInfo.Text, RightInfo.Text) = (RightInfo.Text, LeftInfo.Text);
        (LeftInfo.ToolTip, RightInfo.ToolTip) = (RightInfo.ToolTip, LeftInfo.ToolTip);
        _ = RecompareAsync();
    }

    // ---- context menu ---------------------------------------------------------------------------------------

    private void OnOpenLeftFile(object sender, RoutedEventArgs e) => OpenFile((ObjectList.SelectedItem as ItemView)?.Item.Left);

    private void OnOpenRightFile(object sender, RoutedEventArgs e) => OpenFile((ObjectList.SelectedItem as ItemView)?.Item.Right);

    private void OpenFile(SchemaObject obj)
    {
        string file = obj?.Files.FirstOrDefault();
        if (file == null || !File.Exists(file)) return;
        try
        {
            _host.OpenFile(file);
        }
        catch (Exception ex)
        {
            SetStatus(Loc.Instance.Format("L_Couldn_t_open_0_1_070e099b", file, ex.Message));
        }
    }

    // ---- change script --------------------------------------------------------------------------------------

    /// <summary>Scripts what the list shows: its status boxes and name filter narrow the script as they narrow the list.</summary>
    private void OnScriptChanges(object sender, RoutedEventArgs e)
    {
        var included = _rows.Where(r => r.CanInclude && r.IsIncluded).Select(r => r.Item).ToList();
        int shown = _rows.Count(r => r.CanInclude);
        if (included.Count == 0)
        {
            SetStatus(Loc.Instance["L_No_differences_in_the_list_to_script_7a7f4eb6"]);
            return;
        }

        string scope = included.Count == shown ? Loc.Instance.Format("L_all_0_differences_c13f39d2", shown) : Loc.Instance.Format("L_0_of_1_included_cd871ef1", included.Count, shown);
        OpenScript(included, scope);
    }

    private void OnScriptObject(object sender, RoutedEventArgs e)
    {
        if (ObjectList.SelectedItem is not ItemView view) return;
        if (view.Item.Status == CompareStatus.Identical)
        {
            SetStatus(Loc.Instance.Format("L_0_is_identical_nothing_to_script_f568b9fb", view.Item.DisplayName));
            return;
        }

        OpenScript(new List<CompareItem> { view.Item }, Loc.Instance.Format("L_0_1_only_850884af", view.Item.Type, view.Item.DisplayName));
    }

    private void OpenScript(List<CompareItem> items, string scope)
    {
        if (_left == null || _right == null) return;
        var window = new ScriptWindow(items, _left, _right, _settings.Options.Clone(), _settings, LeftPath.Text, RightPath.Text, scope) { Owner = OwnerWindow };
        window.Show();
    }

    private void OnCopyName(object sender, RoutedEventArgs e)
    {
        if (ObjectList.SelectedItem is ItemView view) Clipboard.SetText(view.Item.DisplayName);
    }

    private async void OnExcludeObject(object sender, RoutedEventArgs e)
    {
        if (ObjectList.SelectedItem is not ItemView view) return;
        string pattern = view.Item.Type + ":" + view.Item.DisplayName;
        var options = _settings.Options;
        options.ExcludeObjects = string.IsNullOrWhiteSpace(options.ExcludeObjects) ? pattern : options.ExcludeObjects.TrimEnd() + Environment.NewLine + pattern;
        OptionsHost.DataContext = null;
        OptionsHost.DataContext = options;
        await RecompareAsync();
    }

    /// <summary>The type name a user reads. The enum name stays the key `CompareOptions` matches on.</summary>
    private static string TypeLabel(SchemaObjectType type) => type switch
    {
        SchemaObjectType.Schema => Loc.Instance["L_Type_Schema_cf3ba5d2"],
        SchemaObjectType.Table => Loc.Instance["L_Type_Table_9af4f9e1"],
        SchemaObjectType.View => Loc.Instance["L_Type_View_dd09ab5e"],
        SchemaObjectType.Procedure => Loc.Instance["L_Type_Procedure_915857ac"],
        SchemaObjectType.Function => Loc.Instance["L_Type_Function_bde2a69d"],
        SchemaObjectType.Trigger => Loc.Instance["L_Type_Trigger_5efc16d2"],
        SchemaObjectType.DatabaseTrigger => Loc.Instance["L_Type_DatabaseTrigger_14c59b0e"],
        SchemaObjectType.TableType => Loc.Instance["L_Type_TableType_2930be6e"],
        SchemaObjectType.UserDefinedType => Loc.Instance["L_Type_UserDefinedType_eca1d1aa"],
        SchemaObjectType.Sequence => Loc.Instance["L_Type_Sequence_4ed9a3b9"],
        SchemaObjectType.Synonym => Loc.Instance["L_Type_Synonym_1e23c1fe"],
        SchemaObjectType.User => Loc.Instance["L_Type_User_999b4d0d"],
        SchemaObjectType.Role => Loc.Instance["L_Type_Role_42a565ce"],
        SchemaObjectType.Login => Loc.Instance["L_Type_Login_165f26b4"],
        SchemaObjectType.Permissions => Loc.Instance["L_Type_Permissions_d5a9fe6a"],
        SchemaObjectType.ExtendedProperties => Loc.Instance["L_Type_ExtendedProperties_f2940124"],
        SchemaObjectType.Other => Loc.Instance["L_Type_Other_90b919e9"],
        _ => type.ToString()
    };

    /// <summary>A row of the object list.</summary>
    private sealed class ItemView : INotifyPropertyChanged
    {
        private bool _isIncluded;

        public ItemView(CompareItem item, bool isIncluded)
        {
            Item = item;
            _isIncluded = isIncluded;
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public CompareItem Item { get; }

        /// <summary>Only a difference can be left out; an identical object has nothing to script.</summary>
        public bool CanInclude => Item.Status != CompareStatus.Identical;

        public bool IsIncluded
        {
            get => _isIncluded;
            set
            {
                if (_isIncluded == value) return;
                _isIncluded = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsIncluded)));
            }
        }

        /// <summary>The action the script takes on the target, left being the source.</summary>
        public string ActionText => Item.Status switch
        {
            CompareStatus.Different => Loc.Instance["L_Change_64fbd995"],
            CompareStatus.LeftOnly => Loc.Instance["L_Add_61cc55aa"],
            CompareStatus.RightOnly => Loc.Instance["History_Delete"],
            _ => "",
        };

        public string Key => (Item.Left ?? Item.Right)?.Key;

        public string Name => Item.DisplayName;

        public string TypeText => TypeLabel(Item.Type);

        public string Glyph => Item.Status switch
        {
            CompareStatus.Different => "≠",
            CompareStatus.LeftOnly => "◀",
            CompareStatus.RightOnly => "▶",
            _ => "=",
        };

        public string StatusText => Item.Status switch
        {
            CompareStatus.Different => Loc.Instance["L_different_517d5a72"],
            CompareStatus.LeftOnly => Loc.Instance["L_only_in_the_source_97bc618a"],
            CompareStatus.RightOnly => Loc.Instance["L_only_in_the_target_c0a364db"],
            _ => Loc.Instance["L_identical_d3f23119"],
        };

        public Brush StatusBrush => CompareHost.Current.GetBrush(Item.Status switch
        {
            CompareStatus.Different => "SqlxWarn",
            CompareStatus.LeftOnly => "SqlxBad",
            CompareStatus.RightOnly => "SqlxGood",
            _ => "SqlxTextMuted",
        });
    }
}
