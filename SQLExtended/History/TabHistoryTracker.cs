using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio.Shell;
using SQLExtended.History.Models;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace SQLExtended.History;

/// <summary>
/// Records a revision at the three moments Redgate's SQL History uses, rather than on a fixed capture cadence: when a
/// batch is executed (<see cref="ExecutionCapture"/>), around a document's lifecycle (tab closed, connection or document
/// switched, SSMS shutting down), and — for a script somebody changed but never ran — once its buffer has been left
/// alone for <c>SQLExtendedSettings.HistoryIdleCaptureSeconds</c>.
///
/// <para>The timer below is a <em>poll</em>, not a capture cadence. Every few seconds it reads the open buffers, and only
/// the idle rule can turn that reading into a revision. A script typed for ten minutes therefore produces no revision
/// while it is being typed, no matter how many times the timer fires.</para>
///
/// <para>Every write goes through one FIFO chain (<see cref="Enqueue"/>), so a close cannot lose the final text to an idle
/// scan that read the same buffer moments earlier: the close work item is queued after the scan's and writes after it.
/// The hash dedupe in <see cref="HistoryService.Capture"/> collapses the case where both read the same text, and
/// <see cref="Dispose"/> waits for the chain then records every still-open buffer synchronously before the store is
/// disposed — the shutdown path never leaves a write to a thread that outlives the database.</para>
/// </summary>
internal sealed class TabHistoryTracker : IDisposable
{
    /// <summary>How often the buffers are read. This is not how often anything is captured.</summary>
    private const int ScanIntervalMs = 5000;

    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan PendingWorkTimeout = TimeSpan.FromSeconds(5);

    private readonly object _workLock = new object();
    private readonly Dictionary<string, TabConnection> _connectionByScript = new Dictionary<string, TabConnection>(StringComparer.OrdinalIgnoreCase);

    // Worker-thread state: only touched from work items on the FIFO chain, so it needs no lock.
    private readonly Dictionary<string, IdleState> _idleByScript = new Dictionary<string, IdleState>(StringComparer.OrdinalIgnoreCase);

    private Timer _timer;
    private Task _workTail = Task.CompletedTask;
    private DocumentEvents _documentEvents;   // held: an unreferenced DTE event source is collected and stops firing
    private WindowEvents _windowEvents;       // held for the same reason
    private int _scanning;
    private int _stopped;

    // The scratch path a tab carries while it has no file, keyed by the Document itself: the save event reports only the
    // new name, so this is the only way back to the key its history was written under. Weak, so a tab that is closed
    // instead of saved does not keep its document alive.
    private readonly ConditionalWeakTable<object, ScratchDocument> _scratchByDocument = new ConditionalWeakTable<object, ScratchDocument>();

    public void Start()
    {
        if (Volatile.Read(ref _stopped) != 0) return;

        RunOnMainThread(() =>
        {
            EnsureLifecycleEvents(GetDte());
            return true;
        });

        _timer ??= new Timer(Tick, null, StartDelay, TimeSpan.FromMilliseconds(ScanIntervalMs));
    }

    private void Tick(object state)
    {
        if (Volatile.Read(ref _stopped) != 0) return;
        if (Interlocked.CompareExchange(ref _scanning, 1, 0) != 0) return;

        try
        {
            HistoryService service = HistoryService.Instance;
            if (!service.IsInitialized || !service.Settings.HistoryEnabled)
            {
                Interlocked.Exchange(ref _scanning, 0);
                return;
            }

            // Read the setting once when the scan is queued, so the whole scan applies the rule in force at that moment.
            int idleSeconds = service.Settings.HistoryIdleCaptureSeconds;

            // The buffers are read on the FIFO chain, not in this callback. That is what orders a scan's read against a
            // lifecycle event's read: both go through the chain, so a close can never let a scan that read older text
            // write after it.
            Enqueue(() => Scan(service, idleSeconds));
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _scanning, 0);
            System.Diagnostics.Debug.WriteLine($"[SQLExtended] history scan failed: {ex.Message}");
        }
    }

    /// <summary>
    /// One poll's work, on the FIFO chain: read the open buffers on the UI thread and apply the idle rule to them. The
    /// scan guard is held for the whole item, so a slow database makes the timer skip ticks instead of queueing them.
    /// </summary>
    private void Scan(HistoryService service, int idleSeconds)
    {
        try
        {
            if (Volatile.Read(ref _stopped) != 0) return;
            if (!service.IsInitialized || !service.Settings.HistoryEnabled) return;

            var batch = new List<CaptureRequest>();
            var open = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            bool read = RunOnMainThread(() =>
            {
                DTE2 dte = GetDte();
                if (dte == null) return false;
                EnsureLifecycleEvents(dte);

                // The connection is remembered even when idle capture is off: execution and close captures still need it.
                CollectOnUiThread(dte, batch, open, idleSeconds > 0);
                return true;
            });

            if (!read || Volatile.Read(ref _stopped) != 0) return;

            // Stamped after the read: measuring the idle period from before it would let a busy UI shorten the wait.
            DateTime scanUtc = DateTime.UtcNow;
            ProcessScan(service, batch, open, scanUtc, idleSeconds);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SQLExtended] history scan failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _scanning, 0);
        }
    }

    /// <summary>
    /// The idle rule, on the worker thread. A script is captured when its buffer differs from the last reading, has then
    /// stayed byte-identical for the whole idle interval, and has not already produced an idle revision since it changed.
    /// "Unchanged" means the SHA-256 of the buffer text is the same on consecutive scans; the first reading of a script
    /// only establishes a baseline, so opening an unedited file does not create a revision.
    /// </summary>
    private void ProcessScan(HistoryService service, List<CaptureRequest> batch, HashSet<string> open, DateTime scanUtc, int idleSeconds)
    {
        try
        {
            if (Volatile.Read(ref _stopped) != 0) return;
            if (!service.IsInitialized || !service.Settings.HistoryEnabled) return;

            if (idleSeconds > 0)
            {
                foreach (CaptureRequest request in batch)
                {
                    string scriptKey = ScriptIdentity.Key(request.DocumentPath, request.DocumentTitle);
                    string hash = HistoryService.ComputeHash(request.Text);

                    if (!_idleByScript.TryGetValue(scriptKey, out IdleState state))
                    {
                        // First sight of the script: nothing here says it was edited, so it is not idle-due. A change
                        // seen by a later scan is what starts the idle clock.
                        _idleByScript[scriptKey] = new IdleState { Hash = hash, ChangedAtUtc = scanUtc, Captured = true };
                        continue;
                    }

                    if (!string.Equals(state.Hash, hash, StringComparison.Ordinal))
                    {
                        state.Hash = hash;
                        state.ChangedAtUtc = scanUtc;
                        state.Captured = false;
                        continue;
                    }

                    if (state.Captured) continue;
                    if ((scanUtc - state.ChangedAtUtc).TotalSeconds < idleSeconds) continue;

                    // One attempt per idle period. A capture suppressed by the debounce floor or the size cap is not
                    // retried every tick; the close/shutdown flush records the text regardless.
                    state.Captured = true;
                    Capture(service, request, force: false);
                }
            }

            // Forget the bookkeeping of windows that are gone; a reopened file starts a fresh idle period.
            var closed = new List<string>();
            foreach (string scriptKey in _idleByScript.Keys)
            {
                if (!open.Contains(scriptKey)) closed.Add(scriptKey);
            }
            foreach (string scriptKey in closed) _idleByScript.Remove(scriptKey);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SQLExtended] history idle scan failed: {ex.Message}");
        }
    }

    private void OnDocumentClosing(Document document)
    {
        if (document == null || Volatile.Read(ref _stopped) != 0) return;

        try
        {
            HistoryService service = HistoryService.Instance;
            if (!service.IsInitialized || !service.Settings.HistoryEnabled) return;

            CaptureRequest request = null;
            RunOnMainThread(() =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                request = BuildRequest(document);
                return request != null;
            });

            if (request == null) return;

            // Forced: a close must not be suppressed by the typing-pause floor. The hash dedupe still applies, which is
            // what makes a close after an idle capture of identical text a no-op rather than a duplicate revision.
            Enqueue(() =>
            {
                _idleByScript.Remove(ScriptIdentity.Key(request.DocumentPath, request.DocumentTitle));
                Capture(service, request, force: true);
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SQLExtended] history close capture failed: {ex.Message}");
        }
    }

    private void OnWindowActivated(Window gotFocus, Window lostFocus)
    {
        if (Volatile.Read(ref _stopped) != 0) return;

        try
        {
            Document document;
            try
            {
                // Only a move into another document window is a document switch. Activating Object Explorer or a tool
                // window mid-edit is not a reason to burn a revision; the idle rule and the close already cover it.
                if (!IsDocumentWindow(gotFocus)) return;
                document = lostFocus?.Document;
            }
            catch (Exception) { return; }
            if (document == null) return;

            HistoryService service = HistoryService.Instance;
            if (!service.IsInitialized || !service.Settings.HistoryEnabled) return;

            CaptureRequest request = null;
            RunOnMainThread(() =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                request = BuildRequest(document);
                return request != null;
            });

            if (request == null) return;
            Enqueue(() => Capture(service, request, force: false));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SQLExtended] history switch capture failed: {ex.Message}");
        }
    }

    /// <summary>
    /// A tab that had no file and now has one keeps its history. The save event reports only the new name, so the
    /// scratch path comes from the value <see cref="CollectOnUiThread"/> or <see cref="BuildRequest"/> remembered for
    /// this document; the revisions written under <c>U:&lt;hash of the scratch path&gt;</c> are then moved onto the
    /// <c>P:&lt;path&gt;</c> the saved file now is, instead of the next capture starting a second script.
    ///
    /// <para>A tab saved before the first poll saw it has no remembered path and starts a new script, which is the
    /// behaviour every save had before this hook existed; a Save As of a file that already had a path keeps a chain of
    /// its own for the same reason (it was never a scratch document, so there is nothing to carry over).</para>
    /// </summary>
    private void OnDocumentSaved(Document document)
    {
        if (document == null || Volatile.Read(ref _stopped) != 0) return;

        try
        {
            HistoryService service = HistoryService.Instance;
            if (!service.IsInitialized || !service.Settings.HistoryEnabled) return;

            string scratchPath = null;
            string savedPath = null;
            bool adopted = RunOnMainThread(() =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (!_scratchByDocument.TryGetValue(document, out ScratchDocument scratch)) return false;
                _scratchByDocument.Remove(document);

                string fullName;
                try { fullName = document.FullName; }
                catch (Exception) { return false; }

                if (string.IsNullOrEmpty(fullName) || string.IsNullOrEmpty(scratch.Path)) return false;
                if (!ScriptIdentity.IsTemporaryPath(scratch.Path) || ScriptIdentity.IsTemporaryPath(fullName)) return false;

                // The connection remembered for the scratch key is the saved script's connection now.
                string oldKey = ScriptIdentity.Key(scratch.Path, null);
                string newKey = ScriptIdentity.Key(fullName, null);
                if (_connectionByScript.TryGetValue(oldKey, out TabConnection connection)) _connectionByScript[newKey] = connection;
                _connectionByScript.Remove(oldKey);

                scratchPath = scratch.Path;
                savedPath = fullName;
                return true;
            });

            if (!adopted) return;

            // On the FIFO chain like every other write, so the move lands after the captures already queued for the old key.
            Enqueue(() =>
            {
                _idleByScript.Remove(ScriptIdentity.Key(scratchPath, null));
                service.AdoptScript(scratchPath, savedPath);
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SQLExtended] history save adoption failed: {ex.Message}");
        }
    }

    /// <summary>Remembers the scratch path of a tab that has no file, so <see cref="OnDocumentSaved"/> can find its chain.</summary>
    private void RememberScratch(Document document, string documentPath)
    {
        if (document == null || !ScriptIdentity.IsTemporaryPath(documentPath)) return;
        _scratchByDocument.Remove(document);
        _scratchByDocument.Add(document, new ScratchDocument { Path = documentPath });
    }

    /// <summary>
    /// Reads the open query windows, returning the buffer and the connection remembered for it. <paramref name="readText"/>
    /// is false when idle capture is off: the connection map is still maintained, but no buffer is read. UI thread only.
    /// </summary>
    private void CollectOnUiThread(DTE2 dte, List<CaptureRequest> batch, HashSet<string> open, bool readText)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (dte?.Documents == null) return;

        SampleActiveConnection(dte);

        foreach (Document document in dte.Documents)
        {
            if (!DocumentText.IsSqlDocument(document)) continue;

            string documentPath;
            try { documentPath = document.FullName; }
            catch (Exception) { continue; }

            string documentTitle = DocumentText.Caption(document);
            string scriptKey = ScriptIdentity.Key(documentPath, documentTitle);
            open.Add(scriptKey);
            RememberScratch(document, documentPath);

            if (!readText) continue;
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

        // Connections are remembered per script, and a script that is no longer open is dropped here.
        var gone = new List<string>();
        foreach (string scriptKey in _connectionByScript.Keys)
        {
            if (!open.Contains(scriptKey)) gone.Add(scriptKey);
        }
        foreach (string scriptKey in gone) _connectionByScript.Remove(scriptKey);
    }

    private CaptureRequest BuildRequest(Document document)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            if (document == null || !DocumentText.IsSqlDocument(document)) return null;
            if (!DocumentText.TryRead(document, out string text) || string.IsNullOrWhiteSpace(text)) return null;

            string documentPath = document.FullName;
            string documentTitle = DocumentText.Caption(document);
            string scriptKey = ScriptIdentity.Key(documentPath, documentTitle);
            RememberScratch(document, documentPath);
            _connectionByScript.TryGetValue(scriptKey, out TabConnection connection);

            return new CaptureRequest
            {
                DocumentPath = documentPath,
                DocumentTitle = documentTitle,
                Text = text,
                ConnectionKey = connection?.ConnectionKey,
                DatabaseName = connection?.DatabaseName,
                ServerName = connection?.ServerName
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>True when a window hosts a document; tool windows, dialogs and a plain switch away do not.</summary>
    private static bool IsDocumentWindow(Window window)
    {
        if (window == null) return true;   // leaving for nothing (closing, minimise) is still the end of a document
        try { return window.Document != null; }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// The connection of the active query window, remembered against its script key. Only the active tab can be read, so
    /// a background tab keeps the connection it was last seen with rather than losing its server.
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
            scriptKey = ScriptIdentity.Key(active.FullName, DocumentText.Caption(active));
        }
        catch (Exception)
        {
            return;
        }

        try
        {
            string connectionKey = null;
            string databaseName = null;
            try { connectionKey = ConnectionHelper.GetActiveConnectionString(); }
            catch (Exception) { }
            try { databaseName = ConnectionHelper.GetCurrentDatabaseName(); }
            catch (Exception) { }

            string serverName = ScriptIdentity.ServerFromConnectionString(connectionKey);
            if (connectionKey == null && databaseName == null && serverName == null) return;

            _connectionByScript[scriptKey] = new TabConnection { ConnectionKey = connectionKey, DatabaseName = databaseName, ServerName = serverName };
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SQLExtended] history connection sample failed: {ex.Message}");
        }
    }

    /// <summary>The last write on the package's way out: every still-open buffer is captured before the store is closed.</summary>
    private void CaptureOpenDocuments(HistoryService service)
    {
        var requests = new List<CaptureRequest>();
        RunOnMainThread(() =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            DTE2 dte = GetDte();
            if (dte?.Documents == null) return false;
            foreach (Document document in dte.Documents)
            {
                CaptureRequest request = BuildRequest(document);
                if (request != null) requests.Add(request);
            }
            return true;
        });

        foreach (CaptureRequest request in requests)
        {
            _idleByScript.Remove(ScriptIdentity.Key(request.DocumentPath, request.DocumentTitle));
            Capture(service, request, force: true);
        }
    }

    private void Enqueue(Action work)
    {
        lock (_workLock)
        {
            _workTail = _workTail.ContinueWith(_ => RunWork(work), TaskScheduler.Default);
        }
    }

    private static void RunWork(Action work)
    {
        try
        {
            work();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SQLExtended] history work item failed: {ex.Message}");
        }
    }

    private void DrainWork(TimeSpan timeout)
    {
        Task tail;
        lock (_workLock) tail = _workTail;
        try
        {
            if (!tail.Wait(timeout)) System.Diagnostics.Debug.WriteLine("[SQLExtended] history final flush did not finish before shutdown");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SQLExtended] history final flush failed: {ex.Message}");
        }
    }

    private static void Capture(HistoryService service, CaptureRequest request, bool force)
    {
        service.Capture(request.DocumentPath, request.DocumentTitle, request.Text, request.ConnectionKey,
            request.DatabaseName, request.ServerName, HistorySnapshotKind.Edit, force);
    }

    private void EnsureLifecycleEvents(DTE2 dte)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_documentEvents != null || dte?.Events == null) return;
        try
        {
            // EnvDTE refuses DocumentEvents while no document is open; Start usually runs before the first tab, so the
            // poll retries until there is one.
            if (dte.Documents == null || dte.Documents.Count == 0) return;

            DocumentEvents documentEvents = dte.Events.DocumentEvents;
            if (documentEvents == null) return;

            WindowEvents windowEvents = dte.Events.WindowEvents;
            if (windowEvents == null) return;

            _documentEvents = documentEvents;
            _documentEvents.DocumentClosing += OnDocumentClosing;
            _documentEvents.DocumentSaved += OnDocumentSaved;
            _windowEvents = windowEvents;
            _windowEvents.WindowActivated += OnWindowActivated;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SQLExtended] history lifecycle hooks failed: {ex.Message}");
            UnhookLifecycleEvents();
        }
    }

    private void UnhookLifecycleEvents()
    {
        try
        {
            if (_documentEvents != null) _documentEvents.DocumentClosing -= OnDocumentClosing;
        }
        catch (Exception)
        {
        }

        try
        {
            if (_documentEvents != null) _documentEvents.DocumentSaved -= OnDocumentSaved;
        }
        catch (Exception)
        {
        }

        try
        {
            if (_windowEvents != null) _windowEvents.WindowActivated -= OnWindowActivated;
        }
        catch (Exception)
        {
        }

        _documentEvents = null;
        _windowEvents = null;
    }

    private static DTE2 GetDte()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return Package.GetGlobalService(typeof(DTE)) as DTE2;
    }

    private static bool RunOnMainThread(Func<bool> action)
    {
        if (ThreadHelper.CheckAccess()) return action();
        return ThreadHelper.JoinableTaskFactory.Run(async () =>
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            return action();
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;

        Timer timer = _timer;
        _timer = null;
        timer?.Dispose();

        UnhookLifecycleEvents();

        HistoryService service = HistoryService.Instance;
        try
        {
            // Close/switch work queued before the stop still lands, then the open buffers are written here, on the
            // disposing thread, so the last text is in the database before the package disposes the store.
            DrainWork(PendingWorkTimeout);
            if (service.IsInitialized && service.Settings.HistoryEnabled) CaptureOpenDocuments(service);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SQLExtended] history final capture failed: {ex.Message}");
        }
        finally
        {
            _connectionByScript.Clear();
            _idleByScript.Clear();
        }
    }

    private sealed class IdleState
    {
        public string Hash { get; set; }
        public DateTime ChangedAtUtc { get; set; }
        public bool Captured { get; set; }
    }

    private sealed class TabConnection
    {
        public string ConnectionKey { get; set; }
        public string DatabaseName { get; set; }
        public string ServerName { get; set; }
    }

    /// <summary>The scratch path a document carried while it was untitled, see <see cref="RememberScratch"/>.</summary>
    private sealed class ScratchDocument
    {
        public string Path { get; set; }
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
}