using System;
using System.ComponentModel.Design;
using SQLExtended.Cache;
using SQLExtended.Localization;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task = System.Threading.Tasks.Task;

namespace SQLExtended;

/// <summary>
/// Command handlers for schema cache operations:
///   - Refresh current database (Ctrl+Shift+R)
///   - Refresh all cached databases
///   - Clear all cache
/// </summary>
internal sealed class RefreshCacheCommand
{
    public static readonly Guid CommandSet = new("a1b2c3d4-e5f6-7890-abcd-123456789abc");

    private const int RefreshCurrentId = 0x0300;
    private const int RefreshAllId = 0x0310;
    private const int ClearCacheId = 0x0320;

    private readonly AsyncPackage _package;
    private static RefreshCacheCommand _instance;

    private RefreshCacheCommand(AsyncPackage package, OleMenuCommandService commandService)
    {
        _package = package;

        commandService.AddCommand(LocalizedCommand.Create(OnRefreshCurrent, new CommandID(CommandSet, RefreshCurrentId), "Menu_RefreshSchemaCache"));
        commandService.AddCommand(LocalizedCommand.Create(OnRefreshAll, new CommandID(CommandSet, RefreshAllId), "Menu_RefreshAllDatabases"));
        commandService.AddCommand(LocalizedCommand.Create(OnClearCache, new CommandID(CommandSet, ClearCacheId), "Menu_ClearSchemaCache"));
    }

    public static async Task InitializeAsync(AsyncPackage package)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        var commandService = await package.GetServiceAsync(typeof(IMenuCommandService)) as OleMenuCommandService;
        if (commandService != null)
            _instance = new RefreshCacheCommand(package, commandService);
    }

    private void OnRefreshCurrent(object sender, EventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        string connectionString = ConnectionHelper.GetActiveConnectionString();
        if (string.IsNullOrEmpty(connectionString))
        {
            ShowMessage(Loc.Instance["MsgTitle_Settings_RefreshCache"], Loc.Instance["L_No_active_database_connection_found_165e938a"]);
            return;
        }

        string database = ConnectionHelper.GetCurrentDatabaseName();
        if (string.IsNullOrEmpty(database))
        {
            ShowMessage(Loc.Instance["MsgTitle_Settings_RefreshCache"], Loc.Instance["L_Could_not_determine_the_current_database_65f0dc4a"]);
            return;
        }

        var cache = SchemaCache.Instance;
        CacheStatusBar.SetText(Loc.Instance.Format("L_Schema_Refreshing_0_f46e7c92", database));
        _ = Task.Run(async () =>
        {
            await cache.LoadDatabaseAsync(connectionString, database, forceFullRefresh: true);
        });
    }

    private void OnRefreshAll(object sender, EventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        var cache = SchemaCache.Instance;
        CacheStatusBar.SetText(Loc.Instance["L_Schema_Refreshing_all_databases_729af9d1"]);
        cache.RefreshAllAsync();
    }

    private void OnClearCache(object sender, EventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        SchemaCache.Instance.ClearAll();
        SchemaQueryService.ClearCache();
        CacheStatusBar.SetText(Loc.Instance["L_Schema_Cache_cleared_ea81ed79"]);
    }

    private void ShowMessage(string title, string message)
    {
        VsShellUtilities.ShowMessageBox(
            _package, message, title,
            OLEMSGICON.OLEMSGICON_INFO,
            OLEMSGBUTTON.OLEMSGBUTTON_OK,
            OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
    }
}
