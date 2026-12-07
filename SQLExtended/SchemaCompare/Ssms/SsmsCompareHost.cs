using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.Shell;
using SQLExtended.Cache;
using SQLExtended.Localization;
using SQLExtended.SchemaCompare.UI;
using SQLExtended.Theme;

namespace SQLExtended.SchemaCompare.Ssms;

/// <summary>
/// The extension's side of <see cref="ICompareHost"/>. Colours are SSMS's (<see cref="ThemeManager"/>, no switch),
/// and a database side signs in with <see cref="ConnectDatabaseWindow"/>: a connection SSMS already has is offered
/// first, and a server SSMS has never connected to can still be reached with Windows or a SQL Server login. Nothing
/// is saved to disk here; a SQL password lives only in this session's <see cref="_connections"/>. Files open in an
/// SSMS editor tab.
/// </summary>
internal sealed class SsmsCompareHost : ICompareHost
{
    private static SsmsCompareHost _instance;

    /// <summary>Canonical server name → the connection string the connect dialog returned (credential-free for a harvested connection).</summary>
    private readonly Dictionary<string, string> _connections = new(StringComparer.OrdinalIgnoreCase);

    private SsmsCompareHost()
    {
        Settings = CompareSettings.Load<CompareSettings>();
        ThemeManager.Changed += (s, e) => ThemeChanged?.Invoke(s, e);
    }

    /// <summary>Installs the host on first use. UI thread.</summary>
    public static void EnsureInstalled()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_instance != null) return;
        _instance = new SsmsCompareHost();
        CompareHost.Current = _instance;
    }

    public bool IsDark => ThemeManager.IsDark;

    public event EventHandler ThemeChanged;

    public Brush GetBrush(string key) => ThemeManager.Get(key);

    public bool HasThemeSwitch => false;

    public string ThemeMode { get => "ssms"; set { } }

    public string ThemeSource => "SSMS";

    public CompareSettings Settings { get; }

    public string ChooseDatabase(Window owner, string current)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var servers = AllServers();
        var dialog = new ConnectDatabaseWindow(Request(current, servers)) { Owner = owner };
        if (dialog.ShowDialog() != true) return null;

        _connections[dialog.Result.Server] = dialog.Result.ConnectionString;
        return DatabaseSide.Format(dialog.Result.Server, dialog.Result.Database);
    }

    /// <summary>
    /// A side already has a connection here, or SSMS has one for the same canonical server, and nothing is asked.
    /// Otherwise the connect dialog is offered; it can sign in to a server SSMS has never seen. Returns false when
    /// the user cancels.
    /// </summary>
    public bool PrepareDatabase(Window owner, string source, string server, out string message)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        message = null;
        string key = ServerName.Canonicalize(server);

        if (_connections.ContainsKey(key)) return true;

        // A source from the history: find this session's connection to the same server, aliases included.
        var servers = KnownServers();
        if (servers.TryGetValue(key, out string connection))
        {
            _connections[key] = connection;
            return true;
        }

        var request = Request(source, servers);
        request.LockServer = true; // the side names the server; only how to sign in is still open
        var dialog = new ConnectDatabaseWindow(request) { Owner = owner };
        if (dialog.ShowDialog() != true)
        {
            message = Loc.Instance["L_Compare_cancelled_58680ac7"];
            return false;
        }

        _connections[ServerName.Canonicalize(dialog.Result.Server)] = dialog.Result.ConnectionString;
        return true;
    }

    public string ConnectionStringFor(string server, string database)
        => ConnectionHelper.GetConnectionStringForDatabase(_connections[ServerName.Canonicalize(server)], database);

    public void OpenFile(string path) => VsShellUtilities.OpenDocument(ServiceProvider.GlobalProvider, path);

    private static ConnectDatabaseRequest Request(string current, Dictionary<string, string> servers) => new()
    {
        CurrentSource = current,
        KnownServers = servers.Keys,
        ConnectionStringForKnownServer = server => servers.TryGetValue(ServerName.Canonicalize(server), out string connection) ? connection : null,
        SavedLoginFor = server => SavedLoginFrom(servers, server),
        AllowRememberPassword = false, // no SQL password is written by the extension
        OpenConnection = SqlConnectionFactory.Create,
    };

    /// <summary>
    /// SSMS's own connections plus the ones this session's dialog made, so a server the user connected to with a
    /// SQL login is still offered on the other side.
    /// </summary>
    private Dictionary<string, string> AllServers()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var servers = KnownServers();
        foreach (var pair in _connections) servers[pair.Key] = pair.Value;
        return servers;
    }

    /// <summary>
    /// A connection string the host already holds, as a login the dialog can prefill. A SQL login's password is
    /// only in this process's memory; nothing is written by this host. An integrated or Entra string is reported as
    /// Windows, because the dialog can only choose between Windows and SQL Server.
    /// </summary>
    private static ConnectSavedLogin SavedLoginFrom(Dictionary<string, string> servers, string server)
    {
        if (!servers.TryGetValue(ServerName.Canonicalize(server), out string connection) || string.IsNullOrEmpty(connection)) return null;
        try
        {
            var builder = new SqlConnectionStringBuilder(connection);
            bool sql = !builder.IntegratedSecurity && builder.Authentication == SqlAuthenticationMethod.NotSpecified && !string.IsNullOrEmpty(builder.UserID);
            return new ConnectSavedLogin
            {
                SqlAuthentication = sql,
                User = sql ? builder.UserID : null,
                Password = sql ? builder.Password : null,
                TrustServerCertificate = builder.TrustServerCertificate,
            };
        }
        catch
        {
            return null; // A string we cannot read is no help as a prefill.
        }
    }

    /// <summary>Every server SSMS has a connection to that we can see: the active window's first, then the schema cache's.</summary>
    private static Dictionary<string, string> KnownServers()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var servers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void Add(string connectionString)
        {
            if (string.IsNullOrEmpty(connectionString)) return;
            try
            {
                string server = ServerName.Canonicalize(ConnectionHelper.NormalizeHarvestedDataSource(new SqlConnectionStringBuilder(connectionString).DataSource));
                if (!string.IsNullOrEmpty(server) && server.IndexOf('/') < 0 && !servers.ContainsKey(server)) servers[server] = connectionString;
            }
            catch
            {
                // Not a connection string we can read: not a server we can offer.
            }
        }

        try { Add(ConnectionHelper.GetActiveConnectionString()); }
        catch (Exception ex) { Diagnostics.SQLExtendedLog.Warning("SchemaCompare", "Reading the active connection failed", ex); }

        try
        {
            foreach (var (_, connectionString) in SchemaCache.Instance.GetKnownConnectionKeys()) Add(connectionString);
        }
        catch (Exception ex)
        {
            Diagnostics.SQLExtendedLog.Warning("SchemaCompare", "Reading the schema cache's connections failed", ex);
        }

        return servers;
    }
}