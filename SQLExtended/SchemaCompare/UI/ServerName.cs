using System;

namespace SQLExtended.SchemaCompare.UI;

/// <summary>
/// One spelling for a SQL Server name, so <c>.</c>, <c>(local)</c>, <c>localhost</c> and <c>local</c> reach the same
/// instance — and so does the name SSMS harvested (<see cref="Environment.MachineName"/> or <c>(local)</c>). The
/// <c>\instance</c> suffix is kept exactly as typed: <c>.\SQLEXPRESS</c> is the local machine's SQLEXPRESS instance,
/// not its default one. A named server is only trimmed; case is ignored when two names are compared, never rewritten
/// in the name itself.
///
/// <para>Pure: no SqlClient, no WPF, no SSMS. The tests link this file directly.</para>
/// </summary>
public static class ServerName
{
    /// <summary>The forms SQL Server clients accept for the machine they are running on.</summary>
    private static readonly string[] LocalHosts = { ".", "(local)", "localhost", "local" };

    /// <summary>
    /// The name to connect to and to key a stored connection by: an alias becomes <see cref="Environment.MachineName"/>
    /// (keeping any instance suffix), everything else is trimmed unchanged.
    /// </summary>
    public static string Canonicalize(string server)
    {
        if (string.IsNullOrWhiteSpace(server)) return "";

        string text = server.Trim();

        // ConnectionHelper.NormalizeHarvestedDataSource's rule, repeated here so this file stays free of SSMS code:
        // a dedicated administrator connection is written with an ADMIN: prefix that is not part of the server's name.
        if (text.StartsWith("ADMIN:", StringComparison.OrdinalIgnoreCase)) text = text.Substring(6).Trim();

        int slash = text.IndexOf('\\');
        string host = slash < 0 ? text : text.Substring(0, slash);
        string instance = slash < 0 ? "" : text.Substring(slash);

        return IsLocalHost(host) ? Environment.MachineName + instance : text;
    }

    /// <summary>True when the name is this machine, under any of its aliases.</summary>
    public static bool IsLocal(string server)
    {
        string canonical = Canonicalize(server);
        int slash = canonical.IndexOf('\\');
        string host = slash < 0 ? canonical : canonical.Substring(0, slash);
        return string.Equals(host, Environment.MachineName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when both names reach the same instance, ignoring alias and case.</summary>
    public static bool Same(string left, string right)
        => string.Equals(Canonicalize(left), Canonicalize(right), StringComparison.OrdinalIgnoreCase);

    private static bool IsLocalHost(string host)
    {
        foreach (string alias in LocalHosts)
        {
            if (string.Equals(host, alias, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }
}