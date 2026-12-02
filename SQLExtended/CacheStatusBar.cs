using System;
using SQLExtended.Cache;
using SQLExtended.Cache.Models;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using SQLExtended.Localization;

namespace SQLExtended;

/// <summary>
/// Shows schema cache state in the VS/SSMS status bar.
/// Displays messages like "Schema: Loading AdventureWorks..." or "Schema: Ready (423 objects)".
/// </summary>
internal static class CacheStatusBar
{
    private static IVsStatusbar _statusBar;

    public static void Initialize(IServiceProvider serviceProvider)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _statusBar = serviceProvider.GetService(typeof(SVsStatusbar)) as IVsStatusbar;

        // Subscribe to cache events
        SchemaCache.Instance.CacheRefreshed += OnCacheRefreshed;
    }

    public static void SetText(string text)
    {
        try
        {
            ThreadHelper.JoinableTaskFactory.Run(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                _statusBar?.SetText(text);
            });
        }
        catch
        {
            // Status bar update failure is non-critical
        }
    }

    private static void OnCacheRefreshed(object sender, CacheRefreshEventArgs args)
    {
        string message = args.NewState switch
        {
            CacheState.Ready => Loc.Instance.Format("L_Schema_Ready_0_1_N0_objects_fdda8b7a", args.DatabaseName, args.ObjectCount),
            CacheState.Loading => Loc.Instance.Format("L_Schema_Loading_0_c7a4ac4a", args.DatabaseName),
            CacheState.Error => Loc.Instance.Format("L_Schema_Error_loading_0_ab2f3ed5", args.DatabaseName),
            CacheState.Stale => Loc.Instance.Format("L_Schema_0_stale_477800a3", args.DatabaseName),
            _ => Loc.Instance["L_Schema_Not_loaded_4627b855"]
        };

        SetText(message);
    }

    public static void Dispose()
    {
        SchemaCache.Instance.CacheRefreshed -= OnCacheRefreshed;
    }
}
