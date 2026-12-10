using Microsoft.VisualStudio.Shell;
using SQLExtended.Cache;
using SQLExtended.Theme;
using SQLExtended.Cache.Models;
using SQLExtended.Decryption;
using SQLExtended.Export;
using SQLExtended.Localization;
using SQLExtended.Settings;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Task = System.Threading.Tasks.Task;

namespace SQLExtended;

/// <summary>
/// WPF control for the Schema Cache tool window. Shows a live Server → Database tree of
/// everything the shared <see cref="SchemaCache"/> currently holds, with per-node refresh
/// and clear actions. Rebuilds on <see cref="ISchemaCache.CacheRefreshed"/> and on a short
/// timer (so mid-load states and relative timestamps stay current).
/// </summary>
public partial class SchemaCacheControl : UserControl
{
    // State colors keyed by CacheState (frozen so they can cross threads / be shared).
    private static Brush ReadyBrush => Theme.ThemeManager.Get("SqlxGood");
    private static Brush StaleBrush => Theme.ThemeManager.Get("SqlxWarn");
    private static Brush LoadingBrush => Theme.ThemeManager.Get("SqlxHeading");
    private static Brush ErrorBrush => Theme.ThemeManager.Get("SqlxError");
    private static Brush NotLoadedBrush => Theme.ThemeManager.Get("SqlxTextMuted");

    private readonly DispatcherTimer _timer;
    private readonly HashSet<string> _collapsedServers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _expandedDatabases = new(StringComparer.OrdinalIgnoreCase);

    // The linked-server branch starts collapsed, at every level: it is reference, not the cache's main content.
    private readonly HashSet<string> _expandedLinked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Which node is selected, carried across rebuilds. The tree's ItemsSource is replaced wholesale every
    /// five seconds, so without this the toolbar's Export button would lose its target on the next tick.
    /// </summary>
    private string _selectedKey;

    private CancellationTokenSource _exportCts;
    private bool _exporting;

    /// <summary>
    /// Set for a message the user still needs to see a moment later — an export summary, or a "no
    /// connection available" refusal. Rebuild's own counts line would otherwise overwrite it within
    /// five seconds, which reads as the action having done nothing at all.
    /// </summary>
    private bool _statusSticky;

    private static string DbKey(string connectionKey, string database) => $"{connectionKey}|{database}";

    private static string SelectionKeyForServer(string connectionKey) => $"s|{connectionKey}";
    private static string SelectionKeyForDatabase(string connectionKey, string database) => $"d|{connectionKey}|{database}";

    private static string Plural(long n) => n == 1 || Loc.Instance.Language == Loc.SimplifiedChinese ? "" : "s";

    public SchemaCacheControl()
    {
        InitializeComponent();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _timer.Tick += (s, e) => Rebuild();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        SchemaCache.Instance.CacheRefreshed += OnCacheRefreshed;
        LinkedServerCache.Instance.Changed += OnLinkedServersChanged;
        Rebuild();
        _timer.Start();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        SchemaCache.Instance.CacheRefreshed -= OnCacheRefreshed;
        LinkedServerCache.Instance.Changed -= OnLinkedServersChanged;
    }

    private void OnCacheRefreshed(object sender, CacheRefreshEventArgs e)
        => Dispatcher.BeginInvoke(new Action(() => Rebuild()));

    private void OnLinkedServersChanged(object sender, EventArgs e)
        => Dispatcher.BeginInvoke(new Action(() => Rebuild()));

    // --- Tree construction ---

    private void Rebuild(bool capture = true)
    {
        // Capture the user's current expand/collapse and selection choices before we replace the nodes.
        // Selection is captured even when `capture` is false: that flag exists so Expand/Collapse all can
        // override the recorded expansion state, and letting it skip the selection too would re-apply a
        // stale one — the Export button would then be aimed at whatever was selected two clicks ago.
        if (CacheTree.ItemsSource is IEnumerable<ServerNode> existing)
        {
            _selectedKey = null;

            foreach (var s in existing)
            {
                if (capture)
                {
                    if (s.IsExpanded) _collapsedServers.Remove(s.ConnectionKey);
                    else _collapsedServers.Add(s.ConnectionKey);
                }

                if (s.IsSelected) _selectedKey = SelectionKeyForServer(s.ConnectionKey);

                foreach (var node in s.Linked?.AllNodes() ?? Enumerable.Empty<LinkedNode>())
                {
                    if (capture)
                    {
                        if (node.IsExpanded) _expandedLinked.Add(node.Key);
                        else _expandedLinked.Remove(node.Key);
                    }
                    if (node.IsSelected) _selectedKey = "l|" + node.Key;
                }

                if (s.Databases != null)
                {
                    foreach (var d in s.Databases)
                    {
                        if (capture)
                        {
                            string dk = DbKey(d.ConnectionKey, d.Name);
                            if (d.IsExpanded) _expandedDatabases.Add(dk);
                            else _expandedDatabases.Remove(dk);
                        }

                        // A selected type-count row keeps its database selected: it is the database the
                        // user is looking at, and it is what the toolbar's Export button should act on.
                        if (d.IsSelected || d.TypeCounts?.Any(t => t.IsSelected) == true)
                            _selectedKey = SelectionKeyForDatabase(d.ConnectionKey, d.Name);
                    }
                }
            }
        }

        var snapshot = SchemaCache.Instance.GetCacheSnapshot();

        // A server whose linked servers were read but none of whose databases is cached still gets a node.
        var serverKeys = snapshot.Select(e => e.ConnectionKey)
            .Concat(LinkedServerCache.Instance.ConnectionKeys)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        bool linkedHidden = SQLExtendedSettings.Current.LinkedServerCompletion == LinkedServerCompletionLevel.Off;

        var servers = serverKeys
            .GroupJoin(snapshot, k => k, e => e.ConnectionKey, (k, entries) => new { Key = k, Entries = entries.ToList() }, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var dbs = g.Entries.OrderBy(e => e.Database, StringComparer.OrdinalIgnoreCase)
                           .Select(e =>
                           {
                               var node = DatabaseNode.From(e);
                               node.IsExpanded = _expandedDatabases.Contains(DbKey(e.ConnectionKey, e.Database));
                               node.IsSelected = _selectedKey == SelectionKeyForDatabase(e.ConnectionKey, e.Database);
                               return node;
                           })
                           .ToList();
                int objects = g.Entries.Sum(e => e.ObjectCount);
                var linked = BuildLinkedGroup(g.Key);
                return new ServerNode
                {
                    ConnectionKey = g.Key,
                    Name = g.Key,
                    Databases = dbs,
                    Linked = linked,
                    // With linked servers turned off and nothing read, the branch would be an empty row under every server.
                    Children = linkedHidden && LinkedServerCache.Instance.GetServersState(g.Key, out _) == LinkedLoadState.NotLoaded
                        ? dbs.Cast<object>().ToList()
                        : dbs.Cast<object>().Append(linked).ToList(),
                    Summary = Loc.Instance.Format("L_0_database_1_2_N0_object_3_ae9a36f3", dbs.Count, Plural(dbs.Count), objects, Plural(objects)),
                    IsExpanded = !_collapsedServers.Contains(g.Key),
                    IsSelected = _selectedKey == SelectionKeyForServer(g.Key)
                };
            })
            .ToList();

        CacheTree.ItemsSource = servers;

        bool empty = servers.Count == 0;
        EmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;

        // An export in progress owns the status line, and a sticky message is one the user still needs.
        if (_exporting || _statusSticky)
            return;

        // A cache load that could not decrypt an encrypted module has no other way to say so — it runs on a
        // timer with no UI. Sticky, so the five-second rebuild does not wipe it before it is read, and
        // reported once so it does not re-stick after Refresh acknowledges it.
        var decryption = ModuleDecryptionService.LastRun;
        if (decryption != null && decryption.HasProblem && !decryption.Reported)
        {
            decryption.Reported = true;
            SetStatus(decryption.Summary, sticky: true);
            return;
        }

        if (empty)
        {
            StatusText.Text = "";
        }
        else
        {
            int dbCount = servers.Sum(s => s.Databases.Count);
            int objCount = snapshot.Sum(e => e.ObjectCount);
            StatusText.Text = Loc.Instance.Format("L_0_server_1_2_database_3_4_N0_objects_cache_27ce815c", servers.Count, Plural(servers.Count), dbCount, Plural(dbCount), objCount);
        }
    }

    /// <summary>Writes the status line. <paramref name="sticky"/> keeps it there past the next rebuild.</summary>
    private void SetStatus(string text, bool sticky = false)
    {
        StatusText.Text = text;
        _statusSticky = sticky;
    }

    // --- Toolbar ---

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        // Pressing Refresh is an acknowledgement of whatever the status line was holding.
        _statusSticky = false;
        Rebuild();
    }

    /// <summary>
    /// Loads schema for every database on every connected server into the cache. Server enumeration
    /// and the active-connection fallback must run on the UI thread; the per-database loads are
    /// kicked off on a background thread (and self-throttle inside <see cref="SchemaCache"/>).
    /// </summary>
    private void CacheAllDatabases_Click(object sender, RoutedEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        var servers = ObjectExplorerHelper.GetConnectedServers();

        string active = null;
        try { active = ConnectionHelper.GetActiveConnectionString(); } catch { }

        // Resolve a usable connection string per server now, while on the UI thread.
        var targets = new List<string>();
        foreach (var s in servers)
        {
            string connStr = s.ConnectionString;
            if (string.IsNullOrEmpty(connStr) && !string.IsNullOrEmpty(active) &&
                string.Equals(SchemaCache.Instance.GetConnectionKey(active), s.ServerName, StringComparison.OrdinalIgnoreCase))
                connStr = active;

            if (!string.IsNullOrEmpty(connStr) && !targets.Contains(connStr))
                targets.Add(connStr);
        }

        if (targets.Count == 0)
        {
            StatusText.Text = Loc.Instance["L_No_connected_server_available_open_a_query_8d615ae6"];
            return;
        }

        StatusText.Text = Loc.Instance["L_Enumerating_databases_e3b0d0ba"];

        _ = Task.Run(() =>
        {
            int dbTotal = 0;
            foreach (string connStr in targets)
            {
                foreach (string db in ObjectExplorerHelper.GetDatabases(connStr))
                {
                    _ = SchemaCache.Instance.LoadDatabaseAsync(connStr, db);
                    dbTotal++;
                }
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                StatusText.Text = dbTotal == 0
                    ? Loc.Instance["L_No_databases_found_to_cache_9821b50a"]
                    : Loc.Instance.Format("L_Loading_0_database_1_into_the_cache_5ffa0f3f", dbTotal, Plural(dbTotal));
                Rebuild();
            }));
        });
    }

    private void ExpandAll_Click(object sender, RoutedEventArgs e)
    {
        _collapsedServers.Clear();
        foreach (var entry in SchemaCache.Instance.GetCacheSnapshot())
            _expandedDatabases.Add(DbKey(entry.ConnectionKey, entry.Database));
        foreach (var server in CacheTree.ItemsSource as IEnumerable<ServerNode> ?? Enumerable.Empty<ServerNode>())
            foreach (var node in server.Linked?.AllNodes() ?? Enumerable.Empty<LinkedNode>())
                _expandedLinked.Add(node.Key);
        Rebuild(capture: false);
    }

    private void CollapseAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var entry in SchemaCache.Instance.GetCacheSnapshot())
            _collapsedServers.Add(entry.ConnectionKey);
        _expandedDatabases.Clear();
        _expandedLinked.Clear();
        Rebuild(capture: false);
    }

    // --- Context menu: database ---

    private void RefreshDatabase_Click(object sender, RoutedEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if ((sender as MenuItem)?.DataContext is DatabaseNode node)
            RefreshDatabase(node);
    }

    private void ClearDatabase_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.DataContext is DatabaseNode node)
        {
            SchemaCache.Instance.ClearDatabase(node.ConnectionKey, node.Name);
            StatusText.Text = Loc.Instance.Format("L_Removed_0_1_from_cache_460ea167", node.ConnectionKey, node.Name);
            Rebuild();
        }
    }

    private void CopyDatabaseName_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.DataContext is DatabaseNode node)
            TrySetClipboard(node.Name);
    }

    // --- Context menu: server ---

    private void RefreshServer_Click(object sender, RoutedEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if ((sender as MenuItem)?.DataContext is ServerNode node)
        {
            int refreshed = 0;
            foreach (var db in node.Databases)
                if (RefreshDatabase(db, silent: true)) refreshed++;
            StatusText.Text = refreshed > 0
                ? Loc.Instance.Format("L_Refreshing_0_database_1_on_2_3f70eda2", refreshed, Plural(refreshed), node.Name)
                : Loc.Instance.Format("L_No_connection_available_to_refresh_0_open_68038607", node.Name);
        }
    }

    private void ClearServer_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.DataContext is ServerNode node)
        {
            foreach (var db in node.Databases.ToList())
                SchemaCache.Instance.ClearDatabase(node.ConnectionKey, db.Name);
            StatusText.Text = Loc.Instance.Format("L_Removed_0_from_cache_da5f8650", node.Name);
            Rebuild();
        }
    }

    private void CopyServerName_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.DataContext is ServerNode node)
            TrySetClipboard(node.Name);
    }

    // --- Linked servers ---

    /// <summary>
    /// The "Linked servers" branch under one server: what <see cref="LinkedServerCache"/> holds for it, which is only
    /// what IntelliSense has asked for so far (or what was loaded from here), at the level the setting allows.
    /// </summary>
    private LinkedGroupNode BuildLinkedGroup(string connectionKey)
    {
        var cache = LinkedServerCache.Instance;
        var state = cache.GetServersState(connectionKey, out string error);
        var group = new LinkedGroupNode { ConnectionKey = connectionKey, Key = $"{connectionKey}|" };

        var servers = cache.GetSnapshot(connectionKey).Select(ls =>
        {
            var server = new LinkedServerNode
            {
                ConnectionKey = connectionKey,
                Name = ls.Server.Name,
                Key = $"{connectionKey}|{ls.Server.Name}",
                Product = string.Join(" · ", new[] { ls.Server.Description, ls.Server.DataSource }.Where(x => !string.IsNullOrWhiteSpace(x))),
                StateBrush = BrushFor(ls.DatabasesState),
                StateText = ls.DatabasesState switch
                {
                    LinkedLoadState.Ready => Loc.Instance.Format("L_Databases_read_0_11d41aaa", ls.DatabasesLoadedUtc.HasValue ? RelativeTime(ls.DatabasesLoadedUtc.Value) : ""),
                    LinkedLoadState.Loading => Loc.Instance["L_Reading_databases_93a92886"],
                    LinkedLoadState.Failed => Loc.Instance.Format("L_Could_not_read_databases_0_234b5110", ls.DatabasesError),
                    _ => Loc.Instance["L_Databases_not_read_right_click_to_load_e4f44c42"]
                },
                Detail = ls.DatabasesState switch
                {
                    LinkedLoadState.Ready => Loc.Instance.Format("L_0_N0_database_1_5c7da426", ls.Databases.Count, Plural(ls.Databases.Count)),
                    LinkedLoadState.Loading => Loc.Instance["L_loading_fd3e3d92"],
                    LinkedLoadState.Failed => Loc.Instance["L_failed_5f5f8758"],
                    _ => Loc.Instance["L_name_only_95650822"]
                },
                Databases = ls.Databases.Select(d => new LinkedDatabaseNode
                {
                    ConnectionKey = connectionKey,
                    ServerName = ls.Server.Name,
                    Name = d.Name,
                    Key = $"{connectionKey}|{ls.Server.Name}|{d.Name}",
                    StateBrush = BrushFor(d.ObjectsState),
                    StateText = d.ObjectsState switch
                    {
                        LinkedLoadState.Ready => Loc.Instance["L_Tables_and_views_read_b3cac098"],
                        LinkedLoadState.Loading => Loc.Instance["L_Reading_tables_and_views_d6ec9bba"],
                        LinkedLoadState.Failed => Loc.Instance.Format("L_Could_not_read_tables_and_views_0_a05caefc", d.ObjectsError),
                        _ => Loc.Instance["L_Tables_not_read_right_click_to_load_c34b08e0"]
                    },
                    Detail = d.ObjectsState switch
                    {
                        LinkedLoadState.Ready => LinkedObjectSummary(d),
                        LinkedLoadState.Loading => Loc.Instance["L_loading_fd3e3d92"],
                        LinkedLoadState.Failed => Loc.Instance["L_failed_5f5f8758"],
                        _ => ""
                    }
                }).ToList()
            };
            return server;
        }).ToList();

        group.Servers = servers;
        group.Summary = state switch
        {
            LinkedLoadState.Ready => servers.Count == 0 ? Loc.Instance["L_none_71f8e797"] : $"{servers.Count}",
            LinkedLoadState.Loading => Loc.Instance["L_reading_a21aea0e"],
            LinkedLoadState.Failed => Loc.Instance["L_could_not_be_read_455c8aeb"],
            _ => Loc.Instance["L_not_read_yet_15c59711"]
        };
        group.StateText = state == LinkedLoadState.Failed
            ? Loc.Instance.Format("L_Could_not_read_sys_servers_0_4b8a2be2", error)
            : state == LinkedLoadState.NotLoaded ? Loc.Instance["L_Right_click_to_read_this_server_s_linked_s_d8dda743"] : null;

        foreach (var node in group.AllNodes())
        {
            node.IsExpanded = _expandedLinked.Contains(node.Key);
            node.IsSelected = _selectedKey == "l|" + node.Key;
        }

        return group;
    }

    private static string LinkedObjectSummary(LinkedDatabaseSnapshot d)
    {
        var parts = new List<string> { Loc.Instance.Format("L_0_N0_table_1_48e6eecc", d.TableCount, Plural(d.TableCount)), Loc.Instance.Format("L_0_N0_view_1_b1767e6a", d.ViewCount, Plural(d.ViewCount)) };
        if (d.OtherCount > 0) parts.Add(Loc.Instance.Format("L_0_N0_synonym_1_b86fd7d7", d.OtherCount, Plural(d.OtherCount)));
        if (d.TablesWithColumns > 0) parts.Add(Loc.Instance.Format("L_columns_for_0_N0_45b49fe5", d.TablesWithColumns));
        return string.Join(" · ", parts);
    }

    private static Brush BrushFor(LinkedLoadState state) => state switch
    {
        LinkedLoadState.Ready => ReadyBrush,
        LinkedLoadState.Loading => LoadingBrush,
        LinkedLoadState.Failed => ErrorBrush,
        _ => NotLoadedBrush
    };

    /// <summary>
    /// A connection to the local server, for a load started from here: the one IntelliSense last used, any cached
    /// database's, or the active editor's. Null with the status line saying why.
    /// </summary>
    private string LinkedConnectionFor(string connectionKey)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        string cs = LinkedServerCache.Instance.GetConnectionString(connectionKey)
                    ?? SchemaCache.Instance.GetCacheSnapshot().Where(e => string.Equals(e.ConnectionKey, connectionKey, StringComparison.OrdinalIgnoreCase))
                                                             .Select(e => e.ConnectionString).FirstOrDefault(c => !string.IsNullOrEmpty(c))
                    ?? TryActiveConnectionFor(connectionKey);
        if (string.IsNullOrEmpty(cs))
            SetStatus(Loc.Instance.Format("L_No_connection_available_to_0_open_a_query_d9ee2c37", connectionKey), sticky: true);
        return cs;
    }

    private void RefreshLinkedList_Click(object sender, RoutedEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if ((sender as MenuItem)?.DataContext is not LinkedGroupNode node || LinkedConnectionFor(node.ConnectionKey) is not { } cs)
            return;
        LinkedServerCache.Instance.Refresh(node.ConnectionKey, server: null, reloadDatabases: false, connectionString: cs);
        SetStatus(Loc.Instance.Format("L_Reading_the_linked_servers_of_0_1bdfd98f", node.ConnectionKey));
    }

    private void RefreshLinkedServer_Click(object sender, RoutedEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if ((sender as MenuItem)?.DataContext is not LinkedServerNode node || LinkedConnectionFor(node.ConnectionKey) is not { } cs)
            return;
        _expandedLinked.Add(node.Key);
        LinkedServerCache.Instance.Refresh(node.ConnectionKey, node.Name, reloadDatabases: true, connectionString: cs);
        SetStatus(Loc.Instance.Format("L_Reading_the_databases_on_linked_server_0_bb9fb9ea", node.Name));
    }

    private void RefreshLinkedDatabase_Click(object sender, RoutedEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if ((sender as MenuItem)?.DataContext is not LinkedDatabaseNode node || LinkedConnectionFor(node.ConnectionKey) is not { } cs)
            return;
        LinkedServerCache.Instance.RefreshDatabase(node.ConnectionKey, node.ServerName, node.Name, connectionString: cs);
        SetStatus(Loc.Instance.Format("L_Reading_the_tables_and_views_in_0_1_3f467ef6", node.ServerName, node.Name));
    }

    private void CopyLinkedName_Click(object sender, RoutedEventArgs e)
    {
        switch ((sender as MenuItem)?.DataContext)
        {
            case LinkedServerNode server: TrySetClipboard(server.Name); break;
            case LinkedDatabaseNode db: TrySetClipboard($"{db.ServerName}.{db.Name}"); break;
        }
    }

    // --- Export to folder ---

    /// <summary>
    /// Toolbar button. Doubles as the cancel button while an export is running — an export of a whole
    /// server is minutes of work, so there has to be a way to stop it that isn't closing the window.
    /// </summary>
    private void Export_Click(object sender, RoutedEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        if (_exporting)
        {
            _exportCts?.Cancel();
            StatusText.Text = Loc.Instance["L_Cancelling_export_23533fa5"];
            return;
        }

        switch (CacheTree.SelectedItem)
        {
            case DatabaseNode db:
                StartExport(db.ConnectionKey, new List<DatabaseNode> { db }, folderPerDatabase: false);
                break;
            case TypeCountNode type when type.Owner != null:
                StartExport(type.Owner.ConnectionKey, new List<DatabaseNode> { type.Owner }, folderPerDatabase: false);
                break;
            case ServerNode server:
                StartExport(server.ConnectionKey, server.Databases, folderPerDatabase: true);
                break;
            default:
                SetStatus(Loc.Instance["L_Select_a_server_or_a_database_in_the_tree_fa8df588"], sticky: true);
                break;
        }
    }

    private void ExportDatabase_Click(object sender, RoutedEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if ((sender as MenuItem)?.DataContext is DatabaseNode node)
            StartExport(node.ConnectionKey, new List<DatabaseNode> { node }, folderPerDatabase: false);
    }

    private void ExportServer_Click(object sender, RoutedEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if ((sender as MenuItem)?.DataContext is ServerNode node)
            StartExport(node.ConnectionKey, node.Databases, folderPerDatabase: true);
    }

    /// <summary>
    /// Prompts for a target folder and starts the export on a background thread.
    ///
    /// <paramref name="folderPerDatabase"/> decides the shape of the tree, and the two cases are not
    /// interchangeable: exporting one database puts the type folders straight under the chosen folder, so
    /// two exports of the same database from two servers line up file-for-file in a folder compare. Only
    /// a whole-server export, where several databases have to coexist, inserts a database level.
    /// </summary>
    private void StartExport(string connectionKey, IReadOnlyList<DatabaseNode> nodes, bool folderPerDatabase)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        // One at a time: a second export would fight the first over the cancellation source and the
        // button caption, and both would be writing into the same tree.
        if (_exporting)
        {
            SetStatus(Loc.Instance["L_An_export_is_already_running_wait_for_it_t_a397a433"], sticky: true);
            return;
        }

        var databases = (nodes ?? Array.Empty<DatabaseNode>())
            .Select(n => n.Name)
            .Where(n => !string.IsNullOrEmpty(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (databases.Count == 0)
        {
            SetStatus(Loc.Instance.Format("L_Nothing_is_cached_for_0_to_export_67acd93e", connectionKey), sticky: true);
            return;
        }

        // The export reads live schema out of SQL Server, so it needs a real connection — a database the
        // cache only knows from disk has none until something reconnects to that server.
        string connStr = nodes.Select(n => n.ConnectionString).FirstOrDefault(s => !string.IsNullOrEmpty(s))
                         ?? TryActiveConnectionFor(connectionKey);

        if (string.IsNullOrEmpty(connStr))
        {
            SetStatus(Loc.Instance.Format("L_No_connection_available_to_export_0_open_a_4c364afc", connectionKey), sticky: true);
            return;
        }

        var settings = SQLExtendedSettings.Load();
        var layout = settings.SchemaExportLayout;
        string layoutNote = layout == Export.ExportLayout.MssqlDump ? Loc.Instance["L_MSSQLDump_compatible_layout_a73ca6f0"] : "";

        string folder = PromptForFolder(
            folderPerDatabase
                ? Loc.Instance.Format("L_Export_0_cached_database_1_from_2_one_sql_cdf883a7", databases.Count, Plural(databases.Count), connectionKey, layoutNote)
                : Loc.Instance.Format("L_Export_0_1_one_sql_file_per_object_in_a_fo_1a6a57b0", connectionKey, databases[0], layoutNote),
            settings.LastSchemaExportFolder);

        if (string.IsNullOrEmpty(folder)) return;

        bool clean = false;
        int existing;
        try { existing = SchemaExportService.CountExistingScripts(folder, layout); }
        catch { existing = 0; }

        if (existing > 0)
        {
            // Re-exporting over the top would leave the scripts of dropped objects in place, and the next
            // folder compare would report them as present on both servers.
            var answer = MessageBox.Show(
                Loc.Instance.Format("Msg_SchemaCache_OverwriteConfirm", folder, existing, Plural(existing)),
                Loc.Instance["MsgTitle_SchemaCache_ExportToFolder"], MessageBoxButton.YesNo, MessageBoxImage.Warning);

            if (answer != MessageBoxResult.Yes) return;
            clean = true;
        }

        settings.LastSchemaExportFolder = folder;
        settings.Save();

        _exportCts = new CancellationTokenSource();
        var ct = _exportCts.Token;
        _exporting = true;
        StatusFooter.SetBusy(StatusText, true);
        _statusSticky = false;
        ExportButton.Content = Loc.Instance["L_Cancel_export_aefe7294"];
        StatusText.Text = Loc.Instance.Format("L_Exporting_to_0_6c2dad9c", folder);

        _ = Task.Run(() =>
        {
            SchemaFolderExportResult result = null;
            Exception failure = null;

            try
            {
                if (clean) SchemaExportService.DeleteExistingScripts(folder, layout);

                result = SchemaExportService.ExportToFolder(
                    connStr, databases, folder, folderPerDatabase,
                    message => Dispatcher.BeginInvoke(new Action(() => { if (_exporting) StatusText.Text = message; })),
                    ct, layout);
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            Dispatcher.BeginInvoke(new Action(() => FinishExport(folder, result, failure)));
        });
    }

    private void FinishExport(string folder, SchemaFolderExportResult result, Exception failure)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        _exporting = false;
        StatusFooter.SetBusy(StatusText, false);
        ExportButton.Content = Loc.Instance["L_Export_0a116345"];
        _exportCts?.Dispose();
        _exportCts = null;

        if (failure != null)
        {
            SetStatus(Loc.Instance.Format("L_Export_failed_0_d5aaea95", failure.Message), sticky: true);
            MessageBox.Show(Loc.Instance.Format("Msg_SchemaCache_ExportFailed", failure.Message), Loc.Instance["MsgTitle_SchemaCache_ExportToFolder"],
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        if (result == null)
        {
            SetStatus(Loc.Instance["L_Export_produced_no_result_3939cf68"], sticky: true);
            return;
        }

        string summary = Loc.Instance.Format("L_0_N0_object_script_1_written_to_2_111584ee", result.FilesWritten, Plural(result.FilesWritten), folder);
        if (result.Failed > 0) summary += Loc.Instance.Format("L_0_N0_could_not_be_scripted_4a114a96", result.Failed);
        SetStatus(result.Cancelled ? Loc.Instance["L_Export_cancelled_17bdfc18"] + summary : summary, sticky: true);

        var message = new StringBuilder();
        message.AppendLine(result.Cancelled ? Loc.Instance["Msg_SchemaCache_ExportCancelledPartWay"] : Loc.Instance["Msg_SchemaCache_ExportComplete"]);
        message.AppendLine();
        message.AppendLine(Loc.Instance.Format("Msg_SchemaCache_ExportFilesWritten", result.FilesWritten, Plural(result.FilesWritten)));
        message.AppendLine(folder);

        if (result.Warnings.Count > 0)
        {
            message.AppendLine();
            message.AppendLine(Loc.Instance.Format("Msg_SchemaCache_ExportWarnings", result.Warnings.Count, Plural(result.Warnings.Count)));
            foreach (string warning in result.Warnings.Take(12))
                message.AppendLine("  • " + warning);
            if (result.Warnings.Count > 12)
                message.AppendLine(Loc.Instance.Format("Msg_SchemaCache_ExportMoreWarnings", result.Warnings.Count - 12));
        }

        message.AppendLine();
        message.Append(Loc.Instance["Msg_SchemaCache_ExportOpenFolder"]);

        var icon = result.Warnings.Count > 0 || result.Failed > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information;
        if (MessageBox.Show(message.ToString(), Loc.Instance["MsgTitle_SchemaCache_ExportToFolder"], MessageBoxButton.YesNo, icon) == MessageBoxResult.Yes)
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true }); }
            catch (Exception ex) { SetStatus(Loc.Instance.Format("L_Could_not_open_the_folder_0_f7f871b4", ex.Message), sticky: true); }
        }
    }

    /// <summary>Shows a folder picker. Returns the chosen path, or null if cancelled. UI thread only.</summary>
    private static string PromptForFolder(string description, string initialPath)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = description,
            ShowNewFolderButton = true
        };

        try
        {
            if (!string.IsNullOrEmpty(initialPath) && Directory.Exists(initialPath))
                dialog.SelectedPath = initialPath;
        }
        catch { /* a remembered path on a disconnected drive just means no starting point */ }

        return dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK ? dialog.SelectedPath : null;
    }

    // --- Helpers ---

    /// <summary>
    /// Kicks off a forced refresh for a database. Uses the connection string the cache last saw;
    /// falls back to the active editor connection when it targets the same server. Returns false
    /// when no usable connection is available.
    /// </summary>
    private bool RefreshDatabase(DatabaseNode node, bool silent = false)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        string connStr = node.ConnectionString;
        if (string.IsNullOrEmpty(connStr))
            connStr = TryActiveConnectionFor(node.ConnectionKey);

        if (string.IsNullOrEmpty(connStr))
        {
            if (!silent)
                StatusText.Text = Loc.Instance.Format("L_No_connection_available_to_refresh_0_open_7ee120e2", node.Name, node.ConnectionKey);
            return false;
        }

        if (!silent)
            StatusText.Text = Loc.Instance.Format("L_Refreshing_0_07e934da", node.Name);

        string database = node.Name;
        _ = Task.Run(() => SchemaCache.Instance.LoadDatabaseAsync(connStr, database, forceFullRefresh: true));
        return true;
    }

    private static string TryActiveConnectionFor(string connectionKey)
    {
        try
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string active = ConnectionHelper.GetActiveConnectionString();
            if (!string.IsNullOrEmpty(active) &&
                string.Equals(SchemaCache.Instance.GetConnectionKey(active), connectionKey, StringComparison.OrdinalIgnoreCase))
                return active;
        }
        catch { }
        return null;
    }

    private static void TrySetClipboard(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        try { Clipboard.SetText(text); } catch { }
    }

    private void CacheTree_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var item = VisualUpwardSearch<TreeViewItem>(e.OriginalSource as DependencyObject);
        if (item != null)
            item.IsSelected = true;
    }

    private static T VisualUpwardSearch<T>(DependencyObject source) where T : DependencyObject
    {
        while (source != null && source is not T)
            source = VisualTreeHelper.GetParent(source);
        return source as T;
    }

    private static string RelativeTime(DateTime utc)
    {
        var span = DateTime.UtcNow - utc;
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        if (span.TotalSeconds < 45) return Loc.Instance["L_just_now_a7f8e7cc"];
        if (span.TotalMinutes < 60) return Loc.Instance.Format("L_0_m_ago_207d06d5", (int)span.TotalMinutes);
        if (span.TotalHours < 24) return Loc.Instance.Format("L_0_h_ago_f7ce37d5", (int)span.TotalHours);
        return Loc.Instance.Format("L_0_d_ago_b1f5b994", (int)span.TotalDays);
    }

    // --- View-model node types (referenced by the XAML DataTemplates) ---

    public sealed class ServerNode
    {
        public string Name { get; set; }
        public string ConnectionKey { get; set; }
        public string Summary { get; set; }
        public List<DatabaseNode> Databases { get; set; }
        public LinkedGroupNode Linked { get; set; }

        /// <summary>What the tree shows beneath the server: its databases, then the linked-server branch.</summary>
        public List<object> Children { get; set; }
        public bool IsExpanded { get; set; } = true;
        public bool IsSelected { get; set; }
    }

    public sealed class DatabaseNode
    {
        public string Name { get; set; }
        public string ConnectionKey { get; set; }
        public string ConnectionString { get; set; }
        public Brush StateBrush { get; set; }
        public string StateText { get; set; }
        public string Detail { get; set; }
        public string LastRefreshText { get; set; }
        public List<TypeCountNode> TypeCounts { get; set; }
        public bool IsExpanded { get; set; } // collapsed by default; expands to show the type breakdown
        public bool IsSelected { get; set; }

        internal static DatabaseNode From(CacheSnapshotEntry e)
        {
            var node = new DatabaseNode
            {
                Name = e.Database,
                ConnectionKey = e.ConnectionKey,
                ConnectionString = e.ConnectionString,
                StateBrush = BrushFor(e.State),
                StateText = StateTextFor(e),
                Detail = DetailFor(e),
                LastRefreshText = e.FromDiskOnly
                    ? Loc.Instance["L_from_disk_23e949cc"]
                    : e.LastRefreshUtc.HasValue ? RelativeTime(e.LastRefreshUtc.Value) : "",
                TypeCounts = e.ObjectTypeCounts
                    .Select(t => new TypeCountNode { Label = t.Label, Count = t.Count })
                    .ToList()
            };

            // Back-reference so a selected type row still identifies the database it belongs to.
            foreach (var t in node.TypeCounts) t.Owner = node;

            return node;
        }

        private static Brush BrushFor(CacheState state) => state switch
        {
            CacheState.Ready => ReadyBrush,
            CacheState.Stale => StaleBrush,
            CacheState.Loading => LoadingBrush,
            CacheState.Error => ErrorBrush,
            _ => NotLoadedBrush
        };

        private static string StateTextFor(CacheSnapshotEntry e) => e.State switch
        {
            CacheState.Ready => Loc.Instance["L_Ready_20c7c552"],
            CacheState.Stale => e.FromDiskOnly ? Loc.Instance["L_Stale_loaded_from_disk_5b9da854"] : Loc.Instance["L_Stale_189cc40c"],
            CacheState.Loading => Loc.Instance["L_Loading_33ce4174"],
            CacheState.Error => Loc.Instance["L_Error_loading_schema_3cd722ea"],
            _ => Loc.Instance["L_Not_loaded_45096619"]
        };

        private static string DetailFor(CacheSnapshotEntry e) => e.State switch
        {
            CacheState.Loading => Loc.Instance["L_loading_fd3e3d92"],
            CacheState.Error => Loc.Instance["L_error_11f9578d"],
            CacheState.NotLoaded => Loc.Instance["L_not_loaded_1412fc6c"],
            _ => Loc.Instance.Format("L_0_N0_object_1_61c500da", e.ObjectCount, Plural(e.ObjectCount))
        };
    }

    /// <summary>Common to the three linked-server node types, so expansion and selection survive the rebuild.</summary>
    public abstract class LinkedNode
    {
        public string ConnectionKey { get; set; }
        public string Name { get; set; }
        internal string Key { get; set; }
        public string Detail { get; set; }
        public Brush StateBrush { get; set; }
        public string StateText { get; set; }
        public bool IsExpanded { get; set; }
        public bool IsSelected { get; set; }
    }

    public sealed class LinkedGroupNode : LinkedNode
    {
        public string Summary { get; set; }
        public List<LinkedServerNode> Servers { get; set; } = new();

        internal IEnumerable<LinkedNode> AllNodes()
        {
            yield return this;
            foreach (var server in Servers)
            {
                yield return server;
                foreach (var db in server.Databases)
                    yield return db;
            }
        }
    }

    public sealed class LinkedServerNode : LinkedNode
    {
        public string Product { get; set; }
        public List<LinkedDatabaseNode> Databases { get; set; } = new();
    }

    public sealed class LinkedDatabaseNode : LinkedNode
    {
        public string ServerName { get; set; }
    }

    public sealed class TypeCountNode
    {
        public string Label { get; set; }
        public int Count { get; set; }
        public string CountText => $"{Count:N0}";
        public bool IsExpanded { get; set; } // leaf; present only so the shared item style's binding resolves
        public bool IsSelected { get; set; }

        /// <summary>The database this count belongs to, so selecting a type row still names a database.</summary>
        internal DatabaseNode Owner { get; set; }
    }
}
