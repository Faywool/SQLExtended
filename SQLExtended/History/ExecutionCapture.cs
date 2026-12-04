using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio.Shell;
using SQLExtended.Diagnostics;
using SQLExtended.History.Models;
using System;
using System.Threading.Tasks;

namespace SQLExtended.History;

/// <summary>
/// Records the statement about to run as an <see cref="HistorySnapshotKind.Execution"/> revision of its script.
/// </summary>
/// <remarks>
/// Hung off <c>UnsafeDmlGuard</c>'s <c>Query.Execute</c> hook rather than a second interception point of its own: that
/// hook is already resolved by name at startup, held in a static so the COM event source is not collected, and it is
/// the one place behind F5, Ctrl+E, the toolbar's Execute and <c>dte.ExecuteCommand</c>. A second hook would drift.
/// </remarks>
internal static class ExecutionCapture
{
    private const string Source = "HistoryExecution";

    /// <summary>
    /// Called on the UI thread from <c>Query.Execute</c>'s <c>BeforeExecute</c>. Only the buffer read happens here: the
    /// hash and the write go to a pool thread, because <c>BeforeExecute</c> runs before SSMS starts the batch and every
    /// millisecond spent in it delays the user's own F5.
    /// </summary>
    public static void CaptureBeforeExecute()
    {
        try
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            HistoryService service = HistoryService.Instance;
            if (!service.IsInitialized || !service.Settings.HistoryEnabled) return;

            var dte = (DTE2)Package.GetGlobalService(typeof(DTE));
            Document document = dte?.ActiveDocument;
            if (!DocumentText.IsSqlDocument(document)) return;
            if (!DocumentText.TryReadForExecution(document, out string text) || string.IsNullOrWhiteSpace(text)) return;

            string documentPath = document.FullName;
            // The caption, not Document.Name: an unsaved tab's Name is the `~vs….sql` scratch file SSMS parked in %TEMP%,
            // and that is exactly the name the history list must never show.
            string documentTitle = DocumentText.Caption(document);
            string connectionKey = ConnectionHelper.GetActiveConnectionString();
            string databaseName = ConnectionHelper.GetCurrentDatabaseName();
            string serverName = ScriptIdentity.ServerFromConnectionString(connectionKey);

            Task.Run(() =>
            {
                try
                {
                    service.Capture(documentPath, documentTitle, text, connectionKey, databaseName, serverName, HistorySnapshotKind.Execution);
                }
                catch (Exception ex)
                {
                    SQLExtendedLog.Error(Source, "Could not write the execution snapshot.", ex);
                }
            });
        }
        catch (Exception ex)
        {
            // Fails open like the guard it rides on: history that cannot be written must never stop a query running.
            SQLExtendedLog.Warning(Source, "Could not capture the execution snapshot: " + SQLExtendedLog.Describe(ex));
        }
    }
}