using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SQLExtended.Localization;

namespace SQLExtended.ScriptCast;

/// <summary>One server in a Cast List and the databases ticked on it.</summary>
internal sealed class CastListServer(string server, List<string> databases)
{
    public string Server { get; } = server;
    public List<string> Databases { get; } = databases;
}

/// <summary>
/// A named target list, stored as a hand-editable JSON file (issue #13's format). Never holds credentials: the
/// writer has nowhere to put them, and the reader ignores any it finds and says so.
/// </summary>
internal sealed class CastList
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public List<CastListServer> Servers { get; } = new();

    /// <summary>What the reader skipped or merged. The rest of the list still loads; these are shown, not thrown.</summary>
    public List<string> Issues { get; } = new();

    public int DatabaseCount => Servers.Sum(s => s.Databases.Count);
}

/// <summary>A file that isn't a Cast List at all (bad JSON, or no <c>servers</c> array). Per-entry problems are <see cref="CastList.Issues"/> instead.</summary>
internal sealed class CastListFormatException(string message) : Exception(message);

/// <summary>Reads and writes Cast List JSON. Pure; linked into the tests.</summary>
internal static class CastListSerializer
{
    // Keys that would carry a credential if someone added one by hand. Ignored with an issue, never read.
    private static readonly string[] CredentialKeys = { "password", "pwd", "user", "userid", "user id", "uid", "login", "connectionstring", "accesstoken", "token" };

    public static CastList Parse(string json, string fallbackName = "")
    {
        JToken root;
        try
        {
            root = JToken.Parse(json ?? "");
        }
        catch (JsonReaderException ex)
        {
            throw new CastListFormatException(Loc.Instance.Format("L_Not_valid_JSON_0_f93893f6", ex.Message));
        }

        if (root is not JObject obj)
            throw new CastListFormatException(Loc.Instance["L_A_Cast_List_must_be_a_JSON_object_with_a_s_bba8f5f3"]);

        var list = new CastList
        {
            Name = StringValue(obj, "name") ?? fallbackName ?? "",
            Description = StringValue(obj, "description") ?? "",
        };
        if (string.IsNullOrWhiteSpace(list.Name)) list.Name = fallbackName ?? "";

        if (Property(obj, "servers")?.Value is not JArray servers)
            throw new CastListFormatException(Loc.Instance["L_A_Cast_List_must_have_a_servers_array_2ec070fd"]);

        var byServer = new Dictionary<string, CastListServer>(StringComparer.Ordinal);

        for (int i = 0; i < servers.Count; i++)
        {
            string where = $"servers[{i}]";
            if (servers[i] is not JObject entry)
            {
                list.Issues.Add(Loc.Instance.Format("L_0_not_an_object_skipped_989d9a0d", where));
                continue;
            }

            string server = StringValue(entry, "server")?.Trim();
            if (string.IsNullOrEmpty(server))
            {
                list.Issues.Add(Loc.Instance.Format("L_0_no_server_name_skipped_e278ed58", where));
                continue;
            }
            where = $"{where} ({server})";

            foreach (var p in entry.Properties())
                if (CredentialKeys.Contains(p.Name.Trim().ToLowerInvariant()))
                    list.Issues.Add(Loc.Instance.Format("L_0_1_ignored_Cast_Lists_never_carry_credent_234e9f1c", where, p.Name));

            string key = CastServerName.Normalize(server);
            if (!byServer.TryGetValue(key, out var target))
            {
                target = new CastListServer(server, new List<string>());
                byServer.Add(key, target);
                list.Servers.Add(target);
            }
            else
            {
                list.Issues.Add(Loc.Instance.Format("L_0_server_listed_more_than_once_its_databas_330e496b", where));
            }

            var dbProp = Property(entry, "databases");
            if (dbProp == null)
            {
                list.Issues.Add(Loc.Instance.Format("L_0_no_databases_array_nothing_selected_on_i_26cfbf29", where));
                continue;
            }
            if (dbProp.Value is not JArray dbs)
            {
                list.Issues.Add(Loc.Instance.Format("L_0_databases_is_not_an_array_skipped_f3e483f5", where));
                continue;
            }

            for (int d = 0; d < dbs.Count; d++)
            {
                if (dbs[d].Type != JTokenType.String || string.IsNullOrWhiteSpace((string)dbs[d]))
                {
                    list.Issues.Add(Loc.Instance.Format("L_0_databases_1_is_not_a_database_name_skipp_797988c5", where, d));
                    continue;
                }

                string db = ((string)dbs[d]).Trim();
                if (target.Databases.Any(x => string.Equals(x, db, StringComparison.OrdinalIgnoreCase)))
                {
                    list.Issues.Add(Loc.Instance.Format("L_0_database_1_listed_more_than_once_f4b2ad81", where, db));
                    continue;
                }
                target.Databases.Add(db);
            }
        }

        return list;
    }

    public static string Serialize(CastList list)
    {
        var root = new JObject
        {
            ["name"] = list.Name ?? "",
            ["description"] = list.Description ?? "",
            ["servers"] = new JArray(list.Servers.Select(s => new JObject
            {
                ["server"] = s.Server,
                ["databases"] = new JArray(s.Databases.Cast<object>().ToArray()),
            })),
        };
        return root.ToString(Newtonsoft.Json.Formatting.Indented);
    }

    // JSON written by hand gets the case wrong; "Servers" is as clearly meant as "servers".
    private static JProperty Property(JObject obj, string name)
        => obj.Properties().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    private static string StringValue(JObject obj, string name)
        => Property(obj, name)?.Value is JValue { Type: JTokenType.String } v ? (string)v : null;
}

/// <summary>
/// Matches a Cast List's server against Object Explorer's. A list written on one machine says
/// <c>tcp:sql-eu-01,1433</c> where another's Object Explorer shows <c>SQL-EU-01</c>; and <c>.</c>, <c>(local)</c>,
/// <c>localhost</c> and <c>127.0.0.1</c> are one server. Anything subtler (a CNAME, an AG listener vs a node) is a
/// different name and stays different.
/// </summary>
internal static class CastServerName
{
    public static string Normalize(string server)
    {
        string s = (server ?? "").Trim().ToLowerInvariant();
        foreach (var prefix in new[] { "tcp:", "np:", "lpc:" })
            if (s.StartsWith(prefix, StringComparison.Ordinal)) s = s.Substring(prefix.Length);

        if (s.EndsWith(",1433", StringComparison.Ordinal)) s = s.Substring(0, s.Length - 5);

        string host = s, instance = "";
        int slash = s.IndexOf('\\');
        if (slash >= 0) { host = s.Substring(0, slash); instance = s.Substring(slash); }

        if (host is "." or "(local)" or "localhost" or "127.0.0.1" or "(localdb)") host = host == "(localdb)" ? host : "(local)";
        return host + instance;
    }

    public static bool Same(string a, string b) => Normalize(a) == Normalize(b);
}
