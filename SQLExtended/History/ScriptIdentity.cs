using System;
using System.Collections.Generic;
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
    /// <summary>
    /// How long a stored name may get. The list gives the name the middle column, and a caption or a deep path would
    /// otherwise be clipped by the column while the tooltip and the detail header carry the rest of it; cutting it here
    /// keeps every place that shows a name showing the same thing.
    /// </summary>
    public const int MaxDisplayNameLength = 120;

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
    /// The name to store for a revision. A saved window is its path — that is what the user sees in the title bar and
    /// what identifies the file after a restart. A temporary window is its caption (<c>SQLQuery1.sql</c>), never the
    /// <c>~vs….sql</c> scratch name SSMS put in <c>%TEMP%</c>; when nothing usable is left the name is empty, so the
    /// caller's "untitled" fallback applies rather than the scratch name leaking back in.
    /// </summary>
    public static string DisplayName(string documentPath, string documentTitle)
    {
        if (IsTemporaryPath(documentPath)) return CleanTitle(documentTitle);
        if (!string.IsNullOrEmpty(documentPath)) return documentPath;
        return CleanTitle(documentTitle);
    }

    /// <summary>
    /// The name to show for a revision that is already in the database. A history file written by an older build cannot
    /// be re-captured, so rows that carry the scratch name are repaired here, at read time: the stored title when it is
    /// usable, otherwise the file name of a saved path, otherwise empty — which the caller renders as "untitled". A
    /// <c>~vs….sql</c> title is never returned, however it got into the row.
    /// </summary>
    public static string StoredDisplayName(string documentPath, string documentTitle)
    {
        string title = CleanTitle(documentTitle);
        if (title.Length > 0) return title;
        if (string.IsNullOrEmpty(documentPath) || IsTemporaryPath(documentPath)) return string.Empty;

        try
        {
            return Cap(Path.GetFileName(documentPath) ?? string.Empty);
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// A caption, a file name or a bare title cut down to what belongs in the list: the SSMS suffix removed, the
    /// modified marker dropped, a scratch name refused and the length capped. The suffix is only cut when the value ends
    /// in the parenthesised group SSMS appends — <c>SERVER (login (spid))</c> or <c>(DB)</c> — so a file legitimately
    /// named <c>my - report.sql</c> survives the rule.
    /// </summary>
    private static string CleanTitle(string documentTitle)
    {
        if (string.IsNullOrWhiteSpace(documentTitle)) return string.Empty;

        string title = documentTitle.Trim();
        while (title.EndsWith("*", StringComparison.Ordinal)) title = title.Substring(0, title.Length - 1).TrimEnd();
        if (title.IndexOf(" - ", StringComparison.Ordinal) > 0 && title.EndsWith(")", StringComparison.Ordinal))
        {
            title = TitleFromCaption(title);
        }

        if (title.Length == 0 || IsTemporaryPath(title)) return string.Empty;
        return Cap(title);
    }

    /// <summary>A name longer than <see cref="MaxDisplayNameLength"/> is cut back with an ellipsis rather than left to the column.</summary>
    private static string Cap(string value)
    {
        if (value.Length <= MaxDisplayNameLength) return value;
        return value.Substring(0, MaxDisplayNameLength - 1).TrimEnd() + "…";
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
    /// Whether a path belongs to a document that has never been saved. Two shapes count, and either alone is enough:
    /// the file name starts with <c>~</c> — SSMS' scratch naming, and it holds even when the scratch file sits beside
    /// the user's own scripts instead of in the temp folder — or the directory lies under one of the process' temp
    /// directories, which catches anything else the shell parked there.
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

        try
        {
            directory = Path.GetFullPath(directory).TrimEnd(Separators);
        }
        catch (Exception)
        {
            return false;
        }

        char separator = Path.DirectorySeparatorChar;
        foreach (string temp in TempDirectories())
        {
            string root;
            try
            {
                root = Path.GetFullPath(temp).TrimEnd(Separators);
            }
            catch (Exception)
            {
                continue;
            }

            if (root.Length == 0) continue;
            if (directory.Equals(root, StringComparison.OrdinalIgnoreCase)
                || directory.StartsWith(root + separator, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    /// <summary>
    /// Every directory a scratch document may be parked in. <see cref="Path.GetTempPath"/> is the per-user temp the
    /// shell normally uses; <c>TEMP</c> and <c>TMP</c> are read too because a process can inherit a temp directory from a
    /// launcher that differs from the one the CLR resolves.
    /// </summary>
    private static IEnumerable<string> TempDirectories()
    {
        var directories = new List<string>(3);
        try
        {
            directories.Add(Path.GetTempPath());
        }
        catch (Exception)
        {
        }

        foreach (string variable in new[] { "TEMP", "TMP" })
        {
            try
            {
                string value = Environment.GetEnvironmentVariable(variable);
                if (!string.IsNullOrWhiteSpace(value)) directories.Add(value.Trim());
            }
            catch (Exception)
            {
            }
        }

        return directories;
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