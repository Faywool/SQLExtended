using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using System;
using System.ComponentModel.Design;
using SQLExtended.Localization;
using Task = System.Threading.Tasks.Task;

namespace SQLExtended.History;

/// <summary>
/// Command handler that opens the SQL History tool window (Ctrl+Alt+H).
/// </summary>
internal sealed class SqlHistoryCommand
{
    public static readonly Guid CommandSet = new("a1b2c3d4-e5f6-7890-abcd-123456789abc");
    private const int SqlHistoryCommandId = 0x0700;

    private readonly AsyncPackage _package;
    private static SqlHistoryCommand _instance;

    private SqlHistoryCommand(AsyncPackage package, OleMenuCommandService commandService)
    {
        _package = package;
        commandService.AddCommand(LocalizedCommand.Create(Execute, new CommandID(CommandSet, SqlHistoryCommandId), "Menu_SqlHistory"));
    }

    public static async Task InitializeAsync(AsyncPackage package)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        var commandService = await package.GetServiceAsync(typeof(IMenuCommandService)) as OleMenuCommandService;
        if (commandService != null)
            _instance = new SqlHistoryCommand(package, commandService);
    }

    private void Execute(object sender, EventArgs e)
    {
        _ = _package.JoinableTaskFactory.RunAsync(async () =>
        {
            try
            {
                var window = await _package.ShowToolWindowAsync(
                    typeof(SqlHistoryToolWindow),
                    0,
                    create: true,
                    _package.DisposalToken);

                await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (window?.Frame is IVsWindowFrame frame)
                    Microsoft.VisualStudio.ErrorHandler.ThrowOnFailure(frame.Show());
            }
            catch (Exception ex)
            {
                // The tool window constructs an AvalonEdit-based control; a missing/blocked
                // ICSharpCode.AvalonEdit.dll or System.Data.SQLite.dll throws here. Surface it
                // instead of failing silently (this RunAsync is fire-and-forget).
                await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
                ActivityLogHelper.LogError(_package, "SQLExtended SQL History", $"Failed to open SQL History window: {ex}");
                System.Windows.MessageBox.Show(
                    Loc.Instance.Format("Msg_SqlHistory_CouldNotOpen", ex.Message),
                    Loc.Instance["MsgTitle_Common_SQLExtendedForSsms"],
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Error);
            }
        });
    }
}
