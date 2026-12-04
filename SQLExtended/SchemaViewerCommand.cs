using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using SQLExtended.Localization;
using System;
using System.ComponentModel.Design;
using Task = System.Threading.Tasks.Task;

namespace SQLExtended;

/// <summary>
/// Command handler for Ctrl+Shift+D — grabs the object name under the cursor,
/// queries the database for schema info, and shows it in a dialog.
/// </summary>
internal sealed class SchemaViewerCommand
{
    // Must match the .vsct command IDs (or use dynamic command registration)
    public const int CommandId = 0x0100;
    public static readonly Guid CommandSet = new Guid("a1b2c3d4-e5f6-7890-abcd-123456789abc");

    private readonly AsyncPackage _package;
    private static SchemaViewerCommand _instance;

    private SchemaViewerCommand(AsyncPackage package, OleMenuCommandService commandService)
    {
        _package = package ?? throw new ArgumentNullException(nameof(package));

        var menuCommandId = new CommandID(CommandSet, CommandId);
        var menuItem = LocalizedCommand.Create(Execute, menuCommandId, "Menu_ViewSchema");
        commandService.AddCommand(menuItem);
    }

    public static async Task InitializeAsync(AsyncPackage package)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

        if (await package.GetServiceAsync(typeof(IMenuCommandService)) is OleMenuCommandService commandService)
        {
            _instance = new SchemaViewerCommand(package, commandService);
        }
    }

    /// <summary>
    /// Main entry point when user presses Ctrl+Shift+D
    /// </summary>
    private void Execute(object sender, EventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        try
        {
            // 1. Get the word under the cursor (or selected text)
            string objectName = EditorHelper.GetObjectNameAtCursor(_package);
            if (string.IsNullOrWhiteSpace(objectName))
            {
                ShowMessage(Loc.Instance["MsgTitle_SchemaViewer"], Loc.Instance["L_Place_your_cursor_on_a_table_or_view_name_e1d2e805"]);
                return;
            }

            // 2. Get the active SQL connection from the current query window
            string connectionString = ConnectionHelper.GetActiveConnectionString();
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                ShowMessage(Loc.Instance["MsgTitle_SchemaViewer"], Loc.Instance["L_No_active_database_connection_found_Open_a_44085bea"]);
                return;
            }

            // 3. Query the schema on a background thread, then show the dialog back on the UI thread.
            //
            // Not an optimisation. Building the script can open a second connection — for a module defined
            // WITH ENCRYPTION it opens a dedicated administrator connection and briefly ALTERs the object
            // (see ModuleDecryptionService) — and doing that inline would freeze SSMS for as long as it
            // takes, with no window on screen to say why. The decryption service refuses to run on the UI
            // thread at all, so inline would also mean encrypted objects never decrypt here.
            _ = _package.JoinableTaskFactory.RunAsync(async () =>
            {
                string schemaScript = null;
                Exception failure = null;

                try
                {
                    schemaScript = await Task.Run(() => SchemaQueryService.GetSchemaScript(connectionString, objectName));
                }
                catch (Exception ex)
                {
                    failure = ex;
                }

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

                if (failure != null)
                    ShowMessage(Loc.Instance["L_Schema_Viewer_Error_27f728b5"], failure.Message);
                else if (string.IsNullOrWhiteSpace(schemaScript))
                    ShowMessage(Loc.Instance["MsgTitle_SchemaViewer"], Loc.Instance.Format("L_Object_0_not_found_in_the_current_database_0e026d69", objectName));
                else
                    new SchemaDialog(objectName, schemaScript, connectionString).ShowDialog();
            });
        }
        catch (Exception ex)
        {
            ShowMessage(Loc.Instance["L_Schema_Viewer_Error_27f728b5"], ex.Message);
        }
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
