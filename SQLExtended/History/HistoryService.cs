using SQLExtended.History.Models;
using SQLExtended.Settings;
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace SQLExtended.History;

/// <summary>
/// Process-wide history service. Owns the SQLite store, coordinates dedupe + retention,
/// and exposes the API the tracker, the execution capture and the tool window use.
/// </summary>
internal sealed class HistoryService : IDisposable
{
    private static readonly Lazy<HistoryService> _instance = new(() => new HistoryService());
    public static HistoryService Instance => _instance.Value;

    private HistoryStore _store;
    private SQLExtendedSettings _settings;
    private DateTime _lastPurgeUtc = DateTime.MinValue;

    public event EventHandler<HistorySnapshot> SnapshotAdded;

    private HistoryService() { }

    public bool IsInitialized => _store != null;

    public string DatabasePath => _store?.DatabasePath;

    public SQLExtendedSettings Settings => _settings ??= SQLExtendedSettings.Load();

    public void ReloadSettings()
    {
        _settings = SQLExtendedSettings.Load();
    }

    public void Initialize()
    {
        if (_store != null) return;
        _settings = SQLExtendedSettings.Load();

        try
        {
            _store = new HistoryStore();
            _store.Initialize();

            // Best-effort startup purge.
            try { _store.Purge(Settings.HistoryRetentionDays, Settings.HistoryMaxPerDocument); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[SQLExtended] history purge failed: {ex.Message}"); }

            _lastPurgeUtc = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SQLExtended] HistoryStore init failed: {ex}");
            _store = null;
        }
    }

    /// <summary>
    /// Appends a revision of a script unless the store already has that exact text as its newest revision, so an idle
    /// window writes nothing. Safe to call from any thread: the sleep is the database, not the caller.
    /// </summary>
    /// <param name="documentTitle">
    /// The window caption (<c>SQLQuery1.sql</c>). It becomes the stored, displayed name only when the path is a scratch
    /// path; for a saved file the path is both key and display name. See <see cref="ScriptIdentity.DisplayName"/>.
    /// </param>
    /// <param name="kind">
    /// <see cref="HistorySnapshotKind.Edit"/> for an idle or lifecycle capture, <see cref="HistorySnapshotKind.Execution"/>
    /// for a run. An edit that repeats the newest text is always skipped; an execution is skipped only when the newest
    /// revision is itself an execution of the same text on the same server and database.
    /// </param>
    /// <param name="force">
    /// Set by the document lifecycle paths (close, switch, shutdown). Those must record the final text even when a typing
    /// pause has just produced a revision, so they skip the <see cref="SQLExtendedSettings.HistoryDebounceMs"/> spacing.
    /// The hash dedupe above still applies: the same text is never stored twice at the head of a script.
    /// </param>
    /// <returns>The inserted revision, or null when it was a duplicate, disabled, too large, or held back by the spacing.</returns>
    public HistorySnapshot Capture(string documentPath, string documentTitle, string text, string connectionKey,
        string databaseName, string serverName, HistorySnapshotKind kind, bool force = false)
    {
        HistoryStore store = _store;
        if (store == null) return null;
        if (string.IsNullOrEmpty(text)) return null;

        SQLExtendedSettings settings = Settings;
        if (!settings.HistoryEnabled) return null;
        if (Encoding.UTF8.GetByteCount(text) > settings.HistoryMaxTextBytes) return null;

        try
        {
            string scriptKey = ScriptIdentity.Key(documentPath, documentTitle);
            string hash = ComputeHash(text);
            HistorySnapshot latest = store.GetLatestForScript(scriptKey);

            if (latest != null && string.Equals(latest.TextHash, hash, StringComparison.Ordinal))
            {
                // The store already ends with this text, so an idle window changes nothing.
                if (kind == HistorySnapshotKind.Edit) return null;

                // An execution of the same text against the same server+database is the same run recorded twice (a
                // double-raised BeforeExecute), not a new one. The same script run on another server is a different run,
                // which is how one script cast across databases stays readable in the list.
                if (latest.Kind == HistorySnapshotKind.Execution
                    && SameConnection(latest, serverName, databaseName)) return null;
            }

            // Typing-pause spacing. The idle scan itself already waits HistoryIdleCaptureSeconds, so this is the floor
            // that HistoryDebounceMs has always described; lifecycle captures pass force and are never held back.
            if (!force && kind == HistorySnapshotKind.Edit && latest != null && settings.HistoryDebounceMs > 0)
            {
                if (DateTime.UtcNow - latest.CapturedAtUtc.ToUniversalTime() < TimeSpan.FromMilliseconds(settings.HistoryDebounceMs)) return null;
            }

            string displayName = ScriptIdentity.DisplayName(documentPath, documentTitle);

            // A scratch path is the identity already — hashed into ScriptKey — and is deliberately not stored, so the
            // ~vs….sql name cannot leak into anything that reads document_path later.
            bool temporary = ScriptIdentity.IsTemporaryPath(documentPath);
            var snap = new HistorySnapshot
            {
                ScriptKey = scriptKey,
                CapturedAtUtc = DateTime.UtcNow,
                DocumentPath = temporary ? null : documentPath,
                // Empty rather than the localised "(untitled)": the read side renders an empty name as "Untitled query"
                // in the user's language, so a name captured today is not frozen in the language the app ran in then.
                DocumentTitle = displayName,
                ConnectionKey = connectionKey,
                DatabaseName = databaseName,
                ServerName = serverName,
                TextHash = hash,
                Text = text,
                TextLength = text.Length,
                Kind = kind
            };

            store.Insert(snap, settings.HistoryMaxPerDocument);

            // Opportunistic daily purge.
            if ((DateTime.UtcNow - _lastPurgeUtc).TotalHours >= 24)
            {
                try { store.Purge(settings.HistoryRetentionDays, settings.HistoryMaxPerDocument); }
                catch { }
                _lastPurgeUtc = DateTime.UtcNow;
            }

            SnapshotAdded?.Invoke(this, snap);
            return snap;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SQLExtended] Capture failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The revision list, ordered into chains: one script's revisions together, the script touched last first, and each
    /// chain newest-first. <see cref="RevisionChain"/> owns that rule.
    /// </summary>
    public List<HistorySnapshot> Query(string searchTerm, DateTime? sinceUtc, int maxResults)
    {
        return _store == null
            ? new List<HistorySnapshot>()
            : RevisionChain.Order(_store.Query(searchTerm, sinceUtc, maxResults));
    }

    /// <summary>
    /// The master list: one summary per script, newest activity first. The store aggregates in SQLite, so no revision
    /// text is read to build it.
    /// </summary>
    public List<HistoryScriptSummary> QueryScripts(string searchTerm, DateTime? sinceUtc, int maxResults)
    {
        return _store == null
            ? new List<HistoryScriptSummary>()
            : _store.GetScriptSummaries(searchTerm, sinceUtc, maxResults);
    }

    /// <summary>The revisions of the script selected in the master list, newest first and without their text.</summary>
    public List<HistorySnapshot> GetRevisions(string scriptKey, int maxResults)
    {
        return _store == null
            ? new List<HistorySnapshot>()
            : _store.GetRevisionsForScript(scriptKey, maxResults);
    }

    public HistorySnapshot GetById(long id) => _store?.GetById(id);

    public void DeleteById(long id) => _store?.DeleteById(id);

    public void ClearAll() => _store?.ClearAll();

    public long RowCount => _store?.GetRowCount() ?? 0;

    /// <summary>
    /// Carries every revision captured while a window had no file onto the script the window became when it was saved.
    /// The scratch path was hashed into <c>U:</c> and the saved file is <c>P:</c>, so without the move the tab would
    /// start a second, empty script beside the history it already had. Returns the number of rows moved.
    /// </summary>
    public int AdoptScript(string scratchPath, string savedPath)
    {
        HistoryStore store = _store;
        if (store == null || string.IsNullOrEmpty(scratchPath) || string.IsNullOrEmpty(savedPath)) return 0;

        try
        {
            string oldKey = ScriptIdentity.Key(scratchPath, null);
            string newKey = ScriptIdentity.Key(savedPath, null);
            return store.MoveScript(oldKey, newKey, savedPath);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SQLExtended] Could not adopt the scratch history: {ex.Message}");
            return 0;
        }
    }

    /// <summary>
    /// Whether <paramref name="latest"/> was recorded against the same server and database, so a repeat capture of the
    /// same text is the same run. Compared case-insensitively because a server name's casing is the server's, not ours.
    /// </summary>
    private static bool SameConnection(HistorySnapshot latest, string serverName, string databaseName)
    {
        return string.Equals(latest.ServerName ?? "", serverName ?? "", StringComparison.OrdinalIgnoreCase)
            && string.Equals(latest.DatabaseName ?? "", databaseName ?? "", StringComparison.OrdinalIgnoreCase);
    }

    public static string ComputeHash(string text)
    {
        using var sha = SHA256.Create();
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? ""));
        var sb = new StringBuilder(bytes.Length * 2);
        for (int i = 0; i < bytes.Length; i++) sb.Append(bytes[i].ToString("x2"));
        return sb.ToString();
    }

    public void Dispose()
    {
        _store?.Dispose();
        _store = null;
    }
}