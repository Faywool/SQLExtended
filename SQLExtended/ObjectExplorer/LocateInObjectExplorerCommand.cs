using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using SQLExtended.Localization;
using System;
using System.ComponentModel.Design;
using Task = System.Threading.Tasks.Task;

namespace SQLExtended.ObjectExplorer;

/// <summary>
/// "Locate in Object Explorer" (issue #7) — expands Object Explorer to the object under the cursor, selects it and gives
/// the tree the focus. Bound to SQL Prompt's chord for Select in Object Explorer (Ctrl+F12).
///
/// <para>The name is resolved against the server first (<see cref="SchemaQueryService.ResolveObject"/>), for three things
/// the tree cannot tell us: which schema an unqualified name means, what kind of object it is — which decides the folder
/// it lives in — and, for a trigger, which table it hangs off. It also means "not found" is answered by the server rather
/// than by a tree walk timing out. The walk itself is <see cref="ObjectExplorerHelper.RevealAsync"/>, shared with the
/// validation window.</para>
/// </summary>
internal sealed class LocateInObjectExplorerCommand
{
    public const int CommandId = 0x0120;
    private static readonly string Title = Loc.Instance["Menu_LocateInObjectExplorer"];

    private readonly AsyncPackage _package;

    private LocateInObjectExplorerCommand(AsyncPackage package, OleMenuCommandService commandService)
    {
        _package = package;
        commandService.AddCommand(LocalizedCommand.Create(Execute, new CommandID(SchemaViewerCommand.CommandSet, CommandId), "Menu_LocateInObjectExplorer"));
    }

    public static async Task InitializeAsync(AsyncPackage package)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (await package.GetServiceAsync(typeof(IMenuCommandService)) is OleMenuCommandService commandService)
            _ = new LocateInObjectExplorerCommand(package, commandService);
    }

    private void Execute(object sender, EventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            string objectName = EditorHelper.GetObjectNameAtCursor(_package);
            if (string.IsNullOrWhiteSpace(objectName))
            {
                ShowMessage(Loc.Instance["L_Place_your_cursor_on_a_table_view_procedur_e7164837"]);
                return;
            }

            string connectionString = ConnectionHelper.GetActiveConnectionString();
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                ShowMessage(Loc.Instance["L_No_active_database_connection_found_Open_a_44085bea"]);
                return;
            }

            // The window's own UIConnectionInfo, to connect Object Explorer with if the server is not in it yet.
            object uiConnectionInfo = ServiceCacheProxy.GetActiveUIConnectionInfo();
            string server;
            try { server = ConnectionHelper.NormalizeHarvestedDataSource(new SqlConnectionStringBuilder(connectionString).DataSource); }
            catch { server = ""; }

            _ = _package.JoinableTaskFactory.RunAsync(async () =>
            {
                SchemaQueryService.ResolvedObject resolved = null;
                Exception failure = null;
                try
                {
                    resolved = await Task.Run(() => SchemaQueryService.ResolveObject(connectionString, objectName));
                }
                catch (Exception ex)
                {
                    failure = ex;
                }

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

                if (failure != null)
                {
                    ShowMessage(Loc.Instance.Format("L_Could_not_look_up_0_1_55ab5c50", objectName, failure.Message));
                    return;
                }
                if (resolved == null)
                {
                    ShowMessage(Loc.Instance.Format("L_0_was_not_found_on_1_or_you_do_not_have_pe_6b4a1dc6", objectName, server));
                    return;
                }

                string label = resolved.Type == "TR" ? $"trigger {resolved.Name} on {resolved.ParentSchema}.{resolved.ParentName}" : $"{resolved.Schema}.{resolved.Name}";
            SetStatusBar(Loc.Instance.Format("L_Locating_0_in_Object_Explorer_57bcfd91", label));

                var outcome = await ObjectExplorerHelper.RevealAsync(server, resolved, uiConnectionInfo, strictServer: true, activate: true);
                switch (outcome)
                {
                    case ObjectExplorerHelper.RevealOutcome.Found:
            SetStatusBar(Loc.Instance.Format("L_Located_0_in_Object_Explorer_5c07ecd3", label));
                        break;
                    case ObjectExplorerHelper.RevealOutcome.Partial:
            SetStatusBar(Loc.Instance.Format("L_Could_not_find_0_in_Object_Explorer_select_1d269488", label));
                        break;
                    case ObjectExplorerHelper.RevealOutcome.DatabaseNotFound:
                        ShowMessage(Loc.Instance.Format("L_Database_0_was_not_found_under_1_in_Object_ba6b5992", resolved.Database, server));
                        break;
                    case ObjectExplorerHelper.RevealOutcome.ServerNotConnected:
                        ShowMessage(Loc.Instance.Format("L_0_is_not_connected_in_Object_Explorer_and_40d85474", server));
                        break;
                    default:
                        ShowMessage(Loc.Instance["L_Object_Explorer_is_not_available_90f6ce73"]);
                        break;
                }
            });
        }
        catch (Exception ex)
        {
            ShowMessage(ex.Message);
        }
    }

    private static void SetStatusBar(string text)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try { if (Package.GetGlobalService(typeof(SDTE)) is EnvDTE.DTE dte) dte.StatusBar.Text = text; } catch { }
    }

    private void ShowMessage(string message)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        VsShellUtilities.ShowMessageBox(_package, message, Title,
            OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
    }
}
