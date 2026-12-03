using SQLExtended.History.Models;
using SQLExtended.Localization;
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
    /// <summary>
    /// How often <see cref="TabHistoryTracker"/> looks at the open tabs, and the point below which a revision is too
    /// recent to capture another one. Snapshots are taken on this cadence rather than when typing pauses, so a long
    /// uninterrupted edit is not one revision but many.
    /// </summary>
    public const int SnapshotIntervalMs = 5000;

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
    /// <param name="kind">
    /// <see cref="HistorySnapshotKind.Edit"/> for a timer capture, <see cref="HistorySnapshotKind.Execution"/> for a run.
    /// An edit that repeats the newest text is always skipped; an execution is skipped only when the newest revision is
    /// itself an execution of the same text on the same server and database.
    /// </param>
    /// <returns>The inserted revision, or null when it was a duplicate, disabled, too large, or held back by the spacing.</returns>
    public HistorySnapshot Capture(string documentPath, string documentTitle, string text, string connectionKey,
        string databaseName, string serverName, HistorySnapshotKind kind)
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

            // The tick is the cadence; HistoryDebounceMs can only make it slower, so raising it still means fewer
            // snapshots (the setting predates the 5 s timer and the dialog above it describes exactly that).
            if (kind == HistorySnapshotKind.Edit && latest != null && settings.HistoryDebounceMs > SnapshotIntervalMs)
            {
                if (DateTime.UtcNow - latest.CapturedAtUtc.ToUniversalTime() < TimeSpan.FromMilliseconds(settings.HistoryDebounceMs)) return null;
            }

            var snap = new HistorySnapshot
            {
                ScriptKey = scriptKey,
                CapturedAtUtc = DateTime.UtcNow,
                DocumentPath = documentPath,
                DocumentTitle = documentTitle ?? Loc.Instance["L_untitled_df31b6c2"],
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

    public HistorySnapshot GetById(long id) => _store?.GetById(id);

    public void DeleteById(long id) => _store?.DeleteById(id);

    public void ClearAll() => _store?.ClearAll();

    public long RowCount => _store?.GetRowCount() ?? 0;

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