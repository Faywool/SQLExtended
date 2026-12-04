using System;
using System.Collections.Generic;
using System.Globalization;

namespace SQLExtended.IntelliSense;

/// <summary>
/// How often, and how recently, each object was picked from the completion list — the one signal that is
/// about the user rather than about the name. It feeds <see cref="CompletionRanking.MaxContext"/> points,
/// which is deliberately less than one band: usage reorders objects inside the same kind of match, and
/// never lifts a name you half-typed above the name you typed in full.
///
/// <para><b>Scoped per server + database + object.</b> The same <c>dbo.Orders</c> exists in every database
/// on a server, and treating them as one entry would rank the one you use in another database. Nothing is
/// shared across databases, and nothing is shared across servers.</para>
///
/// <para><b>Session-scoped by default.</b> The entries live in memory and go away with SSMS; persisting
/// them is the <c>CompletionUsage</c> setting, and off/session/persistent are the three states it has. The
/// default keeps a work habit out of a file nobody asked for.</para>
///
/// <para>No VS assemblies here on purpose: the scan and the arithmetic are linked into the test project,
/// which pins the decay, the frequency cap and the cross-database isolation — all three are silent when
/// wrong (a table that never rises, or one that rises everywhere).</para>
/// </summary>
internal sealed class CompletionUsageStore
{
    /// <summary>Recency contributes at most this, reached at "just used".</summary>
    internal const int RecencyWeight = 40;

    /// <summary>Frequency contributes at most this, reached at <see cref="FrequencyCapUses"/> uses.</summary>
    internal const int FrequencyWeight = 30;

    /// <summary>Uses at which the frequency term is full; beyond it the extra uses change nothing.</summary>
    internal const int FrequencyCapUses = 32;

    /// <summary>A week: the point at which "recently used" stops being recent.</summary>
    internal static readonly TimeSpan RecencyWindow = TimeSpan.FromDays(7);

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public static CompletionUsageStore Instance { get; } = new();

    /// <summary>Number of remembered objects; for the diagnostics log and the tests.</summary>
    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    /// <summary>Records one accepted completion. Called only when the item was actually inserted.</summary>
    public void Record(string server, string database, string objectName, DateTime utcNow)
    {
        if (string.IsNullOrEmpty(objectName))
            return;

        string key = Key(server, database, objectName);
        lock (_gate)
        {
            _entries.TryGetValue(key, out var entry);
            _entries[key] = new Entry(entry.Count + 1, utcNow, server, database, objectName);
        }
    }

    /// <summary>
    /// The context bonus for one candidate: 0 (never used) to <see cref="RecencyWeight"/> +
    /// <see cref="FrequencyWeight"/>. Recency decays linearly to zero over <see cref="RecencyWindow"/>;
    /// frequency grows with the base-2 logarithm and tops out at <see cref="FrequencyCapUses"/> uses, so
    /// the tenth use still moves the item and the hundredth does not.
    /// </summary>
    public int Score(string server, string database, string objectName, DateTime utcNow)
    {
        if (string.IsNullOrEmpty(objectName))
            return 0;

        Entry entry;
        lock (_gate)
        {
            if (!_entries.TryGetValue(Key(server, database, objectName), out entry))
                return 0;
        }

        double age = (utcNow - entry.LastUsedUtc).TotalDays;
        double recency = 1.0 - (age / RecencyWindow.TotalDays);
        if (recency < 0)
            recency = 0;

        double frequency = entry.Count <= 0
            ? 0
            : Math.Log(1 + entry.Count, 2) / Math.Log(1 + FrequencyCapUses, 2);
        if (frequency > 1)
            frequency = 1;

        return (int)Math.Round(recency * RecencyWeight + frequency * FrequencyWeight);
    }

    public void Clear()
    {
        lock (_gate) _entries.Clear();
    }

    /// <summary>Drops entries older than <paramref name="maxAgeDays"/> and, if still over the cap, the oldest first.</summary>
    public void Prune(DateTime utcNow, int maxAgeDays = 30, int maxEntries = 5000)
    {
        lock (_gate)
        {
            var stale = new List<string>();
            foreach (var pair in _entries)
            {
                if ((utcNow - pair.Value.LastUsedUtc).TotalDays > maxAgeDays)
                    stale.Add(pair.Key);
            }

            foreach (string key in stale)
                _entries.Remove(key);

            if (_entries.Count <= maxEntries)
                return;

            var byAge = new List<KeyValuePair<string, Entry>>(_entries);
            byAge.Sort((left, right) => left.Value.LastUsedUtc.CompareTo(right.Value.LastUsedUtc));
            for (int i = 0; i < byAge.Count - maxEntries; i++)
                _entries.Remove(byAge[i].Key);
        }
    }

    /// <summary>
    /// One line per entry: <c>server|database|object|count|lastUsedUtc</c>, each name escaped so that a
    /// database or object whose own name contains the separator cannot shift the fields on the way back in.
    /// </summary>
    internal IReadOnlyList<string> Serialize()
    {
        var lines = new List<string>();
        lock (_gate)
        {
            foreach (var pair in _entries)
            {
                lines.Add(string.Join("|",
                    Escape(pair.Value.Server),
                    Escape(pair.Value.Database),
                    Escape(pair.Value.ObjectName),
                    pair.Value.Count.ToString(CultureInfo.InvariantCulture),
                    pair.Value.LastUsedUtc.ToString("o", CultureInfo.InvariantCulture)));
            }
        }

        return lines;
    }

    /// <summary>Reads what <see cref="Serialize"/> wrote; unreadable lines are skipped rather than failing the load.</summary>
    internal void Deserialize(IEnumerable<string> lines)
    {
        if (lines == null)
            return;

        lock (_gate)
        {
            foreach (string line in lines)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                string[] parts = line.Split('|');

                // server | database | object | count | lastUsed — the key itself already holds three fields,
                // so the line has five. Splitting into three silently dropped every line on load.
                if (parts.Length != 5)
                    continue;

                if (!int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int count))
                    continue;

                if (!DateTime.TryParse(parts[4], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime lastUsed))
                    continue;

                _entries[Key(Unescape(parts[0]), Unescape(parts[1]), Unescape(parts[2]))] =
                    new Entry(count, lastUsed, Unescape(parts[0]), Unescape(parts[1]), Unescape(parts[2]));
            }
        }
    }

    private static string Escape(string value) => (value ?? string.Empty).Replace("%", "%25").Replace("|", "%7C");

    private static string Unescape(string value) => (value ?? string.Empty).Replace("%7C", "|").Replace("%25", "%");

    internal static string Key(string server, string database, string objectName)
        => string.Concat(server ?? string.Empty, "|", database ?? string.Empty, "|", objectName ?? string.Empty);

    private readonly struct Entry
    {
        public Entry(int count, DateTime lastUsedUtc, string server, string database, string objectName)
        {
            Count = count;
            LastUsedUtc = lastUsedUtc;
            Server = server;
            Database = database;
            ObjectName = objectName;
        }

        public int Count { get; }

        public DateTime LastUsedUtc { get; }

        /// <summary>Kept so the file can be written without re-splitting the key it was built from.</summary>
        public string Server { get; }

        public string Database { get; }

        public string ObjectName { get; }
    }
}