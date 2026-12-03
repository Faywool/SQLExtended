using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using SQLExtended.Diagnostics;

namespace SQLExtended.IntelliSense;

/// <summary>
/// The disk half of <see cref="CompletionUsageStore"/>, and the one place that decides whether a pick is
/// remembered at all: the <c>CompletionUsage</c> setting is Off, Session (in memory for this SSMS run) or
/// Persistent (<c>%APPDATA%\SQLExtended\SSMS\completion-usage.json</c>).
///
/// <para><b>Writes are batched.</b> A completion is accepted several times a minute while someone types a
/// query, and a JSON file rewritten on each is a disk write per keystroke for a ranking hint. The flush is
/// armed for 30 seconds after the first dirty pick, so a burst of picks costs one write and a session that
/// ends inside the window loses at most half a minute of history — which is a ranking hint, not data.</para>
///
/// <para><b>Nothing here may throw into a commit.</b> A completion that cannot be recorded still has to
/// insert its text, so every file operation is caught and logged; a broken JSON file is replaced on the
/// next flush rather than blocking the list.</para>
/// </summary>
internal static class CompletionUsagePersistence
{
    private static readonly object Gate = new();
    private static readonly TimeSpan FlushDelay = TimeSpan.FromSeconds(30);

    private static bool _loaded;
    private static bool _dirtyArmed;
    private static Timer _flushTimer;

    internal static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "SQLExtended",
        "SSMS",
        "completion-usage.json");

    /// <summary>Reads the file once, and only when the mode keeps it — Session and Off never read it.</summary>
    internal static void EnsureLoaded(Settings.CompletionUsageMode mode)
    {
        if (mode != Settings.CompletionUsageMode.Persistent)
            return;

        lock (Gate)
        {
            if (_loaded)
                return;

            _loaded = true;
            try
            {
                if (!File.Exists(FilePath))
                    return;

                var entries = JsonConvert.DeserializeObject<List<string>>(File.ReadAllText(FilePath, Encoding.UTF8));
                if (entries == null)
                    return;

                CompletionUsageStore.Instance.Deserialize(entries);
                CompletionUsageStore.Instance.Prune(DateTime.UtcNow);
            }
            catch (Exception ex)
            {
                SQLExtendedLog.Warning("IntelliSense", "The completion usage history could not be read; ranking starts empty", ex);
            }
        }
    }

    /// <summary>Remembers one accepted completion, if the setting says history is kept at all.</summary>
    internal static void Record(string server, string database, string objectName)
    {
        var settings = Settings.SQLExtendedSettings.Current;
        var mode = settings == null ? Settings.CompletionUsageMode.Session : settings.CompletionUsage;
        if (mode == Settings.CompletionUsageMode.Off || string.IsNullOrEmpty(objectName))
            return;

        EnsureLoaded(mode);
        CompletionUsageStore.Instance.Record(server, database, objectName, DateTime.UtcNow);

        if (mode == Settings.CompletionUsageMode.Persistent)
            ArmFlush();
    }

    /// <summary>Drops the history everywhere — the settings dialog's Clear action.</summary>
    internal static void Clear()
    {
        lock (Gate)
        {
            CompletionUsageStore.Instance.Clear();
            try
            {
                if (File.Exists(FilePath))
                    File.Delete(FilePath);
            }
            catch (Exception ex)
            {
                SQLExtendedLog.Warning("IntelliSense", "The completion usage history file could not be deleted", ex);
            }
        }
    }

    private static void ArmFlush()
    {
        lock (Gate)
        {
            if (_flushTimer == null)
                _flushTimer = new Timer(Flush, null, FlushDelay, Timeout.InfiniteTimeSpan);
            else
                _flushTimer.Change(FlushDelay, Timeout.InfiniteTimeSpan);

            _dirtyArmed = true;
        }
    }

    private static void Flush(object state)
    {
        lock (Gate)
        {
            if (!_dirtyArmed)
                return;

            _dirtyArmed = false;
            try
            {
                string directory = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                var lines = new List<string>(CompletionUsageStore.Instance.Serialize());
                string json = JsonConvert.SerializeObject(lines, Newtonsoft.Json.Formatting.Indented);

                string temporary = FilePath + ".tmp";
                File.WriteAllText(temporary, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

                if (File.Exists(FilePath))
                    File.Replace(temporary, FilePath, null);
                else
                    File.Move(temporary, FilePath);
            }
            catch (Exception ex)
            {
                SQLExtendedLog.Warning("IntelliSense", "The completion usage history could not be written", ex);
            }
        }
    }
}