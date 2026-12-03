using System;
using Microsoft.Data.SqlClient;

namespace SQLExtended.History;

/// <summary>
/// How a script and the server behind it are identified. Deliberately free of VS, WPF and the database so the test
/// project links it and the rules are pinned without an SSMS.
/// </summary>
internal static class ScriptIdentity
{
    /// <summary>
    /// Identity of a script: its path when the window is backed by a file, its title when it is not.
    /// The path is what the RDT keys a saved window by, so two windows both called <c>SQLQuery1.sql</c> in different
    /// folders stay different scripts; an unsaved window has no path and is keyed by the title SSMS gave it.
    /// </summary>
    public static string Key(string documentPath, string documentTitle)
    {
        return !string.IsNullOrEmpty(documentPath) ? "P:" + documentPath : "T:" + (documentTitle ?? string.Empty);
    }

    /// <summary>
    /// The server in a harvested connection string, or null when there is none to read. <see cref="SqlConnectionStringBuilder"/>
    /// is used rather than a hand parse so <c>Data Source</c>, <c>Server</c>, <c>Addr</c> and <c>Network Address</c> all
    /// resolve; a string the builder rejects yields null instead of throwing into a timer tick or an F5.
    ///
    /// <para>A DAC window reports its server as <c>ADMIN:HOST</c> — the same wart <c>ConnectionHelper</c> strips, because
    /// that name is the one-slot admin connection and not a server the user would recognise in the list.</para>
    /// </summary>
    public static string ServerFromConnectionString(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString)) return null;
        try
        {
            string dataSource = new SqlConnectionStringBuilder(connectionString).DataSource;
            if (string.IsNullOrWhiteSpace(dataSource)) return null;
            dataSource = dataSource.Trim();
            const string dacPrefix = "ADMIN:";
            if (dataSource.StartsWith(dacPrefix, StringComparison.OrdinalIgnoreCase)) dataSource = dataSource.Substring(dacPrefix.Length).Trim();
            return dataSource.Length == 0 ? null : dataSource;
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}