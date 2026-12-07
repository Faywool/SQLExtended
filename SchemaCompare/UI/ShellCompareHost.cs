using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using Microsoft.Data.SqlClient;
using SQLExtended.Localization;
using SQLExtended.SchemaCompare.UI;

namespace SQLExtended.SchemaCompare.Shell;

/// <summary>
/// The standalone app's side of <see cref="ICompareHost"/>: its own theme switch (<see cref="AppTheme"/>), its own saved
/// sign-ins (<see cref="ShellSettings.Servers"/>), and files open in whatever Windows associates with them. The connect
/// dialog is the extension's <see cref="ConnectDatabaseWindow"/>, so both hosts look and behave the same; the shell
/// adds "Remember password", encrypted per Windows user by <see cref="ServerLogin"/>. Plain SqlClient connections:
/// there's no SSMS to borrow a token from.
/// </summary>
internal sealed class ShellCompareHost : ICompareHost
{
    private readonly ShellSettings _settings;

    public ShellCompareHost(ShellSettings settings)
    {
        _settings = settings;
        AppTheme.Changed += (s, e) => ThemeChanged?.Invoke(s, e);
    }

    public bool IsDark => AppTheme.IsDark;

    public event EventHandler ThemeChanged;

    public Brush GetBrush(string key) => AppTheme.Get(key);

    public bool HasThemeSwitch => true;

    public string ThemeMode
    {
        get => AppTheme.Mode switch { AppThemeMode.Light => "light", AppThemeMode.Dark => "dark", _ => "ssms" };
        set
        {
            var mode = value == "light" ? AppThemeMode.Light : value == "dark" ? AppThemeMode.Dark : AppThemeMode.MatchSsms;
            if (mode == AppTheme.Mode) return;
            _settings.Theme = mode;
            AppTheme.SetMode(mode);
            _settings.Save();
        }
    }

    public string ThemeSource => AppTheme.Source;

    public CompareSettings Settings => _settings;

    public string ChooseDatabase(Window owner, string current)
    {
        var dialog = new ConnectDatabaseWindow(Request(current)) { Owner = owner };
        if (dialog.ShowDialog() != true) return null;

        Remember(dialog.Result);
        return DatabaseSide.Format(dialog.Result.Server, dialog.Result.Database);
    }

    /// <summary>A SQL login whose password isn't remembered is asked for here, through the same dialog.</summary>
    public bool PrepareDatabase(Window owner, string source, string server, out string message)
    {
        message = null;
        if (!_settings.LoginFor(server).NeedsPassword) return true;

        var request = Request(source);
        request.LockServer = true;
        request.Message = Loc.Instance.Format("L_Enter_the_password_for_0_4699a9f6", server);
        var dialog = new ConnectDatabaseWindow(request) { Owner = owner };
        if (dialog.ShowDialog() == true)
        {
            Remember(dialog.Result);
            return true;
        }

        message = Loc.Instance["L_Compare_cancelled_no_password_given_4395beb6"];
        return false;
    }

    public string ConnectionStringFor(string server, string database) => _settings.LoginFor(server).ConnectionString(database);

    public void OpenFile(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    private ConnectDatabaseRequest Request(string current)
    {
        var servers = _settings.Servers
            .Select(s => ServerName.Canonicalize(s.Server))
            .Where(s => !string.IsNullOrEmpty(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new ConnectDatabaseRequest
        {
            CurrentSource = current,
            KnownServers = servers,
            AllowRememberPassword = true,
            SavedLoginFor = SavedLoginFor,
            ConnectionStringForKnownServer = server => ConnectionStringFor(server, null),
            OpenConnection = connectionString => new SqlConnection(connectionString),
        };
    }

    private ConnectSavedLogin SavedLoginFor(string server)
    {
        var login = Find(server);
        if (login == null) return null;
        return new ConnectSavedLogin
        {
            SqlAuthentication = login.Authentication == DbAuthentication.SqlServer,
            User = login.User,
            Password = login.Password,
            RememberPassword = login.RememberPassword,
            TrustServerCertificate = login.TrustServerCertificate,
        };
    }

    /// <summary>
    /// Saves the dialog's choice per server. Picking only a database through an existing Entra sign-in keeps that
    /// sign-in: the dialog offers Windows and SQL Server authentication, and Entra was already working here.
    /// </summary>
    private void Remember(ConnectDatabaseResult result)
    {
        var existing = Find(result.Server);
        bool keepEntra = existing != null
            && existing.Authentication is DbAuthentication.EntraMfa or DbAuthentication.EntraIntegrated
            && ServerName.Same(existing.Server, result.Server)
            && !result.SqlAuthentication
            && string.IsNullOrEmpty(result.User);
        if (keepEntra) return;

        var login = new ServerLogin
        {
            Server = result.Server,
            Authentication = result.SqlAuthentication ? DbAuthentication.SqlServer : DbAuthentication.Windows,
            TrustServerCertificate = result.TrustServerCertificate,
        };
        if (result.SqlAuthentication)
        {
            login.User = result.User;
            login.RememberPassword = result.RememberPassword; // Before Password: the setter decides whether to protect it.
            login.Password = result.Password;
        }

        _settings.Remember(login);
        _settings.Save();
    }

    private ServerLogin Find(string server) => _settings.Servers.FirstOrDefault(s => ServerName.Same(s.Server, server));
}