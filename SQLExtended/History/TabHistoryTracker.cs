using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio.Shell;
using SQLExtended.History.Models;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace SQLExtended.History;

/// <summary>
/// Snapshots every open query window whose text changed, once every <see cref="HistoryService.SnapshotIntervalMs"/>.
/// </summary>
/// <remarks>
/// The timer never touches a buffer itself: it marshals to the UI thread for the reads, because EnvDTE is
/// apartment-bound, and then hashes and writes on a pool thread. An idle window costs one buffer read and one hash per
/// tick and writes nothing — <see cref="HistoryService.Capture"/> compares the hash against the newest revision the
/// store already holds. One scan is in flight at a time, so a slow disk cannot stack ticks into duplicate captures.
/// </remarks>
internal sealed class TabHistoryTracker : IDisposable
{
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(3);

    /// <summary>
    /// What the active window was connected to when it was last sampled, remembered against that window's script key.
    /// <see cref="ConnectionHelper"/> can only report the connection of the active query window, so this is the only way
    /// a background tab keeps a server — the same approach Environment Tabs takes.
    /// </summary>
    private readonly Dictionary<string, TabConnection> _connectionByScript = new(StringComparer.OrdinalIgnoreCase);

    private Timer _timer;
    private int _scanning;

    private sealed class TabConnection
    {
        public string ConnectionKey { get; set; }
        public string DatabaseName { get; set; }
        public string ServerName { get; set; }
    }

    private sealed class CaptureRequest
    {
        public string DocumentPath { get; set; }
        public string DocumentTitle { get; set; }
        public string Text { get; set; }
        public string ConnectionKey { get; set; }
        public string DatabaseName { get; set; }
        public string ServerName { get; set; }
    }

    public void Start()
    {
        _timer ??= new Timer(Tick, null, StartDelay, TimeSpan.FromMilliseconds(HistoryService.SnapshotIntervalMs));
    }

    /// <summary>
    /// One tick: read the open windows on the UI thread, hand the changed text to a pool thread. The guard stays held
    /// until that thread is done, so a tick that outruns the interval is dropped rather than queued.
    /// </summary>
    private void Tick(object state)
    {
        if (Interlocked.CompareExchange(ref _scanning, 1, 0) != 0) return;

        bool handedOff = false;
        try
        {
            HistoryService service = HistoryService.Instance;
            if (!service.IsInitialized || !service.Settings.HistoryEnabled) return;

            var batch = new List<CaptureRequest>();
            ThreadHelper.JoinableTaskFactory.Run(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                CollectOnUiThread(batch);
            });

            if (batch.Count > 0)
            {
                // CaptureAll owns the guard from here: it hashes and writes off the UI thread and releases it when done.
                handedOff = true;
                Task.Run(() => CaptureAll(batch));
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SQLExtended] TabHistoryTracker tick failed: {ex.Message}");
        }
        finally
        {
            // Every exit that does not hand the batch to CaptureAll must release the guard, or the next tick is dropped
            // for the rest of the session and history silently stops recording.
            if (!handedOff) Interlocked.Exchange(ref _scanning, 0);
        }
    }

    /// <summary>Hashes and writes one tick's captures. Runs on a pool thread; releases the scan guard when it is done.</summary>
    private void CaptureAll(List<CaptureRequest> batch)
    {
        try
        {
            HistoryService service = HistoryService.Instance;
            foreach (CaptureRequest request in batch)
            {
                service.Capture(request.DocumentPath, request.DocumentTitle, request.Text,
                    request.ConnectionKey, request.DatabaseName, request.ServerName, HistorySnapshotKind.Edit);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SQLExtended] TabHistoryTracker capture failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _scanning, 0);
        }
    }

    /// <summary>UI thread only: reads every SQL window's buffer and remembers the active window's connection.</summary>
    private void CollectOnUiThread(List<CaptureRequest> batch)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var dte = (DTE2)Package.GetGlobalService(typeof(DTE));
        if (dte?.Documents == null) return;

        SampleActiveConnection(dte);

        var open = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Document document in dte.Documents)
        {
            if (!DocumentText.IsSqlDocument(document)) continue;

            string documentPath = document.FullName;
            string documentTitle = document.Name;
            string scriptKey = ScriptIdentity.Key(documentPath, documentTitle);
            open.Add(scriptKey);

            if (!DocumentText.TryRead(document, out string text) || string.IsNullOrWhiteSpace(text)) continue;

            _connectionByScript.TryGetValue(scriptKey, out TabConnection connection);
            batch.Add(new CaptureRequest
            {
                DocumentPath = documentPath,
                DocumentTitle = documentTitle,
                Text = text,
                ConnectionKey = connection?.ConnectionKey,
                DatabaseName = connection?.DatabaseName,
                ServerName = connection?.ServerName
            });
        }

        // Only a window that is really gone loses its server. A tab that is merely not active must keep the one it was
        // last seen on, or the column empties for every background tab — exactly when it is worth reading.
        foreach (string scriptKey in new List<string>(_connectionByScript.Keys))
        {
            if (!open.Contains(scriptKey)) _connectionByScript.Remove(scriptKey);
        }
    }

    /// <summary>
    /// Remembers what the active window is connected to. Called once per tick: a window's connection changes with no
    /// document event at all when another database is picked from the toolbar, so it has to be sampled, not subscribed to.
    /// </summary>
    private void SampleActiveConnection(DTE2 dte)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        Document active;
        string scriptKey;
        try
        {
            active = dte.ActiveDocument;
            if (active == null) return;
            scriptKey = ScriptIdentity.Key(active.FullName, active.Name);
        }
        catch (COMException)
        {
            return;
        }
        catch (ArgumentException)
        {
            return;
        }

        string connectionKey = null;
        string databaseName = null;
        try { connectionKey = ConnectionHelper.GetActiveConnectionString(); }
        catch (Exception) { }
        try { databaseName = ConnectionHelper.GetCurrentDatabaseName(); }
        catch (Exception) { }

        string serverName = ScriptIdentity.ServerFromConnectionString(connectionKey);
        if (connectionKey == null && databaseName == null && serverName == null) return;

        _connectionByScript[scriptKey] = new TabConnection
        {
            ConnectionKey = connectionKey,
            DatabaseName = databaseName,
            ServerName = serverName
        };
    }

    public void Dispose()
    {
        Timer timer = _timer;
        _timer = null;
        timer?.Dispose();
        _connectionByScript.Clear();
    }
}