using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;

namespace SQLExtended.History;

/// <summary>
/// How a script and the server behind it are identified. Deliberately free of VS, WPF and the database so the test
/// project links it and the rules are pinned without an SSMS.
/// </summary>
internal static class ScriptIdentity
{
    private static readonly char[] Separators = { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };

    /// <summary>
    /// Identity of a script: its path when the window is backed by a saved file, a hash of the path when the window is
    /// only a scratch document, and the title when there is no path at all.
    ///
    /// <para>An unsaved query window has no file: SSMS parks it in <c>%TEMP%</c> as <c>~vswqvtdvrd.sql</c> and that is
    /// its <c>FullName</c>. Using the path verbatim would still keep two untitled windows apart, but the path would then
    /// also be what the history list shows. So a temporary path is hashed into the key — it stays unique per window
    /// (two tabs never share one) while the caption carries the name the user recognises.</para>
    /// </summary>
    public static string Key(string documentPath, string documentTitle)
    {
        if (string.IsNullOrEmpty(documentPath)) return "T:" + (documentTitle ?? string.Empty);
        return IsTemporaryPath(documentPath) ? "U:" + HashPath(documentPath) : "P:" + documentPath;
    }

    /// <summary>
    /// The name to store and show for a revision. A saved window is its path — that is what the user sees in the title
    /// bar and what identifies the file after a restart. A temporary window is its caption (<c>SQLQuery1.sql</c>), never
    /// the <c>~vs….sql</c> scratch name SSMS put in <c>%TEMP%</c>; an empty caption stays empty so the caller's
    /// "untitled" fallback applies rather than the scratch name leaking back in.
    /// </summary>
    public static string DisplayName(string documentPath, string documentTitle)
    {
        string title = documentTitle == null ? string.Empty : documentTitle.Trim();
        if (IsTemporaryPath(documentPath)) return title;
        if (!string.IsNullOrEmpty(documentPath)) return documentPath;
        return title;
    }

    /// <summary>
    /// The tab title at the head of a window caption. SSMS appends the server, database and login —
    /// <c>SQLQuery1.sql - SQL01 (sa (52))</c> — and a modified document may carry a trailing asterisk; only the part
    /// before the first <c> - </c> is the name that belongs in the list. Returns an empty string when there is no
    /// caption to read.
    /// </summary>
    public static string TitleFromCaption(string caption)
    {
        if (string.IsNullOrWhiteSpace(caption)) return string.Empty;

        string title = caption.Trim();
        int separator = title.IndexOf(" - ", StringComparison.Ordinal);
        if (separator > 0) title = title.Substring(0, separator);

        title = title.Trim();
        while (title.EndsWith("*", StringComparison.Ordinal)) title = title.Substring(0, title.Length - 1).TrimEnd();
        return title;
    }

    /// <summary>
    /// Whether a path belongs to a document that has never been saved. Two shapes count: the file name starts with
    /// <c>~</c> (SSMS' scratch naming) or the directory lies under <c>%TEMP%</c>. Both halves are needed — the prefix is
    /// SSMS's own convention while the directory catches anything else the shell parked in the temp folder.
    /// </summary>
    public static bool IsTemporaryPath(string documentPath)
    {
        if (string.IsNullOrEmpty(documentPath)) return false;

        string fileName;
        string directory;
        try
        {
            fileName = Path.GetFileName(documentPath);
            directory = Path.GetDirectoryName(documentPath);
        }
        catch (Exception)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(fileName) && fileName[0] == '~') return true;
        if (string.IsNullOrEmpty(directory)) return false;

        string temp;
        try
        {
            temp = Path.GetTempPath();
        }
        catch (Exception)
        {
            return false;
        }

        if (string.IsNullOrEmpty(temp)) return false;

        try
        {
            directory = Path.GetFullPath(directory).TrimEnd(Separators);
            temp = Path.GetFullPath(temp).TrimEnd(Separators);
        }
        catch (Exception)
        {
            return false;
        }

        if (temp.Length == 0) return false;
        char separator = Path.DirectorySeparatorChar;
        return directory.Equals(temp, StringComparison.OrdinalIgnoreCase)
            || directory.StartsWith(temp + separator, StringComparison.OrdinalIgnoreCase);
    }

    private static string HashPath(string documentPath)
    {
        string normalized;
        try
        {
            normalized = Path.GetFullPath(documentPath).Trim();
        }
        catch (Exception)
        {
            normalized = documentPath.Trim();
        }

        // Upper-cased so the same window is one key even if the shell reports the scratch path with different casing.
        byte[] bytes;
        using (SHA256 sha = SHA256.Create()) bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(normalized.ToUpperInvariant()));
        var builder = new StringBuilder(bytes.Length * 2);
        foreach (byte value in bytes) builder.Append(value.ToString("x2"));
        return builder.ToString();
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