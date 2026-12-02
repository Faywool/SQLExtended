using System;
using System.IO;
using System.Linq;
using System.Threading;
using SQLExtended.Export;
using SQLExtended.SchemaCompare.Engine;
using SQLExtended.Localization;

namespace SQLExtended.SchemaCompare.UI;

/// <summary>
/// A live database as one side of a compare. It is written in the source box as <c>mssql://server/database</c>, and
/// read by scripting it with the extension's own folder export into a cache folder, then reading that folder like
/// any other export. So comparing against the server and against an export of it can't disagree. How to sign in is
/// the host's business (<see cref="ICompareHost.ConnectionStringFor"/>).
/// </summary>
public static class DatabaseSide
{
    public const string Prefix = "mssql://";

    private static readonly string CacheRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SQLExtended", "SchemaCompare", "Databases");

    public static bool IsDatabase(string text) => text != null && text.Trim().StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    public static string Format(string server, string database) => Prefix + server.Trim() + "/" + database.Trim();

    /// <summary>A server name can't hold '/', so the first one after the prefix splits it from the database (which can).</summary>
    public static bool TryParse(string text, out string server, out string database)
    {
        server = database = null;
        if (!IsDatabase(text)) return false;
        string rest = text.Trim().Substring(Prefix.Length);
        int slash = rest.IndexOf('/');
        if (slash <= 0 || slash == rest.Length - 1) return false;
        server = rest.Substring(0, slash);
        database = rest.Substring(slash + 1);
        return true;
    }

    /// <summary>
    /// Scripts the database into <paramref name="side"/>'s cache folder and reads it. The folder is emptied first: a
    /// script left from an earlier run would read as an object the database still has. Anything the export couldn't
    /// write becomes a warning on the set, because an object missing from it reads as "only on the other side".
    /// Blocking: call from a background thread.
    /// </summary>
    public static SchemaSet Load(string text, string connectionString, string side, Action<string> progress, CancellationToken ct = default)
    {
        if (!TryParse(text, out string server, out string database)) throw new ArgumentException(Loc.Instance.Format("L_0_is_not_1_server_database_9cfffd9d", text, Prefix));

        string sideFolder = Path.Combine(CacheRoot, side);
        if (Directory.Exists(sideFolder)) Directory.Delete(sideFolder, recursive: true);
        string folder = Path.Combine(sideFolder, ExportFileNaming.SanitizeFileName(server), ExportFileNaming.SanitizeFileName(database));

        progress?.Invoke(Loc.Instance.Format("L_Scripting_0_on_1_10fb8099", database, server));
        var result = SchemaExportService.ExportToFolder(connectionString, new[] { database }, folder, folderPerDatabase: false, m => progress?.Invoke($"{server}/{database}: {m}"), ct);
        if (result.FailedDatabases.Count > 0) throw new InvalidOperationException(result.Warnings.FirstOrDefault() ?? Loc.Instance.Format("L_0_on_1_couldn_t_be_scripted_fabf7edc", database, server));

        var set = ObjectExtractor.Load(folder, progress, ct);
        set.Kind = SourceKind.Database;
        foreach (var (_, type) in result.UnreadFolders) set.Warnings.Add(Loc.Instance.Format("L_0_couldn_t_be_read_from_the_server_so_none_177505a6", type));
        foreach (string file in result.UnwrittenFiles) set.Warnings.Add(Loc.Instance.Format("L_Not_scripted_so_missing_from_this_side_0_579fac51", SourceLoader.MakeRelative(folder, file)));
        set.Warnings.AddRange(result.Warnings);
        return set;
    }
}
