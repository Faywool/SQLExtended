using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using System;
using System.ComponentModel.Design;
using System.Text;
using SQLExtended.Diagnostics;
using SQLExtended.Localization;
using Task = System.Threading.Tasks.Task;

namespace SQLExtended.Search;

/// <summary>
/// Command handler that opens the SQL Search tool window (Ctrl+Alt+F).
/// </summary>
internal sealed class SqlSearchCommand
{
    public static readonly Guid CommandSet = new("a1b2c3d4-e5f6-7890-abcd-123456789abc");
    private const int SqlSearchCommandId = 0x0400;

    private readonly AsyncPackage _package;
    private static SqlSearchCommand _instance;

    private SqlSearchCommand(AsyncPackage package, OleMenuCommandService commandService)
    {
        _package = package;
        commandService.AddCommand(LocalizedCommand.Create(Execute, new CommandID(CommandSet, SqlSearchCommandId), "Menu_SqlSearch"));
    }

    public static async Task InitializeAsync(AsyncPackage package)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        var commandService = await package.GetServiceAsync(typeof(IMenuCommandService)) as OleMenuCommandService;
        if (commandService != null)
            _instance = new SqlSearchCommand(package, commandService);
    }

    private void Execute(object sender, EventArgs e)
    {
        _ = _package.JoinableTaskFactory.RunAsync(async () =>
        {
            try
            {
                var window = await _package.ShowToolWindowAsync(
                    typeof(SqlSearchToolWindow),
                    0,
                    create: true,
                    _package.DisposalToken);

                await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (window?.Frame is IVsWindowFrame frame)
                {
                    Microsoft.VisualStudio.ErrorHandler.ThrowOnFailure(frame.Show());
                }
            }
            catch (Exception ex)
            {
                // The tool window constructs an AvalonEdit-based control; a missing/blocked
                // ICSharpCode.AvalonEdit.dll or System.Data.SQLite.dll throws here — and so does anything the
                // control's own XAML throws on the way up, which the shell wraps through
                // Activator.CreateInstance in a TargetInvocationException whose message is the same sentence for
                // every failure. So log the whole chain (ex.ToString(), and SQLExtendedLog records every inner
                // exception beside it) and put the chain in the dialog: the old dialog quoted ex.Message alone,
                // which for a TargetInvocationException reads "Exception has been thrown by the target of an
                // invocation." and names nothing. Surface it instead of failing silently (this RunAsync is
                // fire-and-forget).
                await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
                SQLExtendedLog.Error("SQLExtended SQL Search", $"Failed to open the SQL Search window: {ex}", ex);
                ActivityLogHelper.LogError(_package, "SQLExtended SQL Search", $"Failed to open SQL Search window: {ex}");
                System.Windows.MessageBox.Show(
                    Loc.Instance.Format("Msg_SqlSearch_CouldNotOpen", DescribeChain(ex)),
                    Loc.Instance["MsgTitle_Common_SQLExtendedForSsms"],
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Error);
            }
        });
    }

    /// <summary>
    /// The exception chain as one multi-line string: type and message for the wrapping exception and every inner
    /// one. A tool window's pane is built by the shell through <c>Activator.CreateInstance</c>, so the exception
    /// the command sees is a <c>TargetInvocationException</c> whose own message is the same sentence whatever went
    /// wrong; the dialog has to show what is inside it or the report cannot say anything.
    /// </summary>
    private static string DescribeChain(Exception ex)
    {
        var text = new StringBuilder();
        for (var current = ex; current != null; current = current.InnerException)
        {
            if (text.Length > 0) text.AppendLine();
            text.Append(current.GetType().Name).Append(": ").Append(current.Message);
        }

        return text.ToString();
    }
}
