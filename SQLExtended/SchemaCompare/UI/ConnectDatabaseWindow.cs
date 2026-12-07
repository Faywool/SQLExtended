using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Data.SqlClient;
using SQLExtended.Localization;
using SQLExtended.Theme;

namespace SQLExtended.SchemaCompare.UI;

/// <summary>What a <see cref="ConnectDatabaseWindow"/> starts from. Supplied by the host, so nothing in this folder needs its types.</summary>
public sealed class ConnectDatabaseRequest
{
    /// <summary>The side being edited (<c>mssql://server/database</c>), or null for a fresh one.</summary>
    public string CurrentSource { get; set; }

    /// <summary>A line shown under the fields, e.g. why the dialog opened.</summary>
    public string Message { get; set; }

    /// <summary>The server is already decided (preparing a side); only its sign-in can be chosen.</summary>
    public bool LockServer { get; set; }

    /// <summary>Show "Remember password". The shell persists it; inside SSMS it is false and nothing is written.</summary>
    public bool AllowRememberPassword { get; set; }

    /// <summary>Servers the host already knows, as canonical names. Listed in the server box.</summary>
    public IEnumerable<string> KnownServers { get; set; }

    /// <summary>A connection string the host already holds for a canonical server (credential-free harvest, or a saved login).</summary>
    public Func<string, string> ConnectionStringForKnownServer { get; set; }

    /// <summary>The sign-in the host has saved for a canonical server, or null.</summary>
    public Func<string, ConnectSavedLogin> SavedLoginFor { get; set; }

    /// <summary>How the host opens a SQL connection (inside SSMS this attaches a harvested Entra token).</summary>
    public Func<string, SqlConnection> OpenConnection { get; set; }
}

/// <summary>A saved sign-in as the dialog needs it; deliberately only Windows and SQL Server authentication.</summary>
public sealed class ConnectSavedLogin
{
    public bool SqlAuthentication { get; set; }
    public string User { get; set; }
    public string Password { get; set; }
    public bool RememberPassword { get; set; }
    public bool TrustServerCertificate { get; set; } = true;
}

/// <summary>What the user chose. <see cref="Server"/> is canonical; <see cref="ConnectionString"/> carries the sign-in.</summary>
public sealed class ConnectDatabaseResult
{
    public string Server { get; set; }
    public string Database { get; set; }
    public string ConnectionString { get; set; }
    public bool SqlAuthentication { get; set; }
    public string User { get; set; }
    public string Password { get; set; }
    public bool RememberPassword { get; set; }
    public bool TrustServerCertificate { get; set; }
}

/// <summary>
/// The one connect dialog, shared by both Schema Compare hosts. Server, authentication (Windows or SQL Server),
/// login and password, and a database listed from the chosen server; the result carries a connection string the
/// caller can keep per server. Built in code rather than XAML so the standalone shell can link it unchanged.
/// </summary>
public sealed class ConnectDatabaseWindow : Window
{
    private const string DatabaseQuery = "SELECT name FROM sys.databases WHERE database_id > 4 AND state = 0 AND HAS_DBACCESS(name) = 1 ORDER BY name;";

    private readonly ConnectDatabaseRequest _request;
    private readonly ComboBox _serverBox = new ComboBox { IsEditable = true };
    private readonly ComboBox _authBox = new ComboBox { IsEditable = false };
    private readonly TextBox _userBox = new TextBox();
    private readonly PasswordBox _passwordBox = new PasswordBox();
    private readonly CheckBox _rememberBox = new CheckBox();
    private readonly CheckBox _trustBox = new CheckBox();
    private readonly ComboBox _databaseBox = new ComboBox { IsEditable = true, MaxDropDownHeight = 320 };
    private readonly StackPanel _userPanel = new StackPanel();
    private readonly StackPanel _passwordPanel = new StackPanel();
    private readonly TextBlock _statusText = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 10, 0, 0) };
    private readonly Button _okButton = new Button();
    private bool _loading, _applying;
    private string _loginServer;

    public ConnectDatabaseWindow(ConnectDatabaseRequest request)
    {
        _request = request ?? throw new ArgumentNullException(nameof(request));

        Title = Loc.Instance["Connect_Title"];
        Width = 480;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 12.5;
        UseLayoutRounding = true;
        SetResourceReference(BackgroundProperty, "SqlxSurface");
        SetResourceReference(ForegroundProperty, "SqlxText");

        MergeTheme();
        Content = BuildContent();
        if (CompareHost.Current != null) WindowTitleBar.Follow(this);

        string server = Environment.MachineName;
        string database = null;
        if (DatabaseSide.TryParse(_request.CurrentSource, out string currentServer, out string currentDatabase))
        {
            server = ServerName.Canonicalize(currentServer);
            database = currentDatabase;
        }

        _serverBox.Text = server;
        _databaseBox.Text = database ?? "";
        LoadSavedLogin(server);
        if (!string.IsNullOrEmpty(_request.Message)) _statusText.Text = _request.Message;

        Loaded += (_, _) =>
        {
            if (_authBox.SelectedIndex == 0 || _passwordBox.Password.Length > 0) _ = ListDatabasesAsync();
            if (_authBox.SelectedIndex == 1 && _passwordBox.Password.Length == 0 && _userBox.Text.Length > 0) _passwordBox.Focus();
            else _serverBox.Focus();
        };
    }

    /// <summary>The chosen server, database and connection string; set when the dialog returns true.</summary>
    public ConnectDatabaseResult Result { get; private set; }

    private bool SqlAuthentication => _authBox.SelectedIndex == 1;

    private DockPanel BuildContent()
    {
        _serverBox.ToolTip = Loc.Instance["Connect_ServerTooltip"];
        _serverBox.ItemsSource = (_request.KnownServers ?? Array.Empty<string>())
            .Select(ServerName.Canonicalize)
            .Where(s => !string.IsNullOrEmpty(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        _serverBox.IsEnabled = !_request.LockServer;
        _serverBox.LostKeyboardFocus += (_, _) => NormalizeServerText();
        _serverBox.SelectionChanged += (_, _) =>
        {
            if (_applying || !(_serverBox.SelectedItem is string chosen)) return;
            LoadSavedLogin(chosen);
        };

        _authBox.ItemsSource = new[] { Loc.Instance["Connect_WindowsAuth"], Loc.Instance["Connect_SqlAuth"] };
        _authBox.SelectedIndex = 0;
        _authBox.SelectionChanged += (_, _) => ApplyAuthentication();

        _userPanel.Children.Add(MakeLabel("Connect_Login"));
        _userPanel.Children.Add(_userBox);

        _passwordPanel.Children.Add(MakeLabel("Connect_Password"));
        _passwordPanel.Children.Add(_passwordBox);
        _rememberBox.Content = Loc.Instance["Connect_RememberPassword"];
        _rememberBox.ToolTip = Loc.Instance["Connect_RememberTooltip"];
        _rememberBox.Margin = new Thickness(0, 8, 0, 0);
        _rememberBox.Visibility = _request.AllowRememberPassword ? Visibility.Visible : Visibility.Collapsed;
        _passwordPanel.Children.Add(_rememberBox);

        _trustBox.Content = Loc.Instance["Connect_TrustCertificate"];
        _trustBox.ToolTip = Loc.Instance["Connect_TrustTooltip"];
        _trustBox.Margin = new Thickness(0, 12, 0, 0);
        _trustBox.IsChecked = true;

        var databaseRow = new DockPanel();
        var listButton = new Button { Content = "\u2026", ToolTip = Loc.Instance["Connect_ListDatabasesTooltip"], Margin = new Thickness(4, 0, 0, 0), Padding = new Thickness(8, 0, 8, 0) };
        if (TryFindResource("GhostButton") is Style ghost) listButton.Style = ghost;
        listButton.Click += (_, _) => _ = ListDatabasesAsync();
        DockPanel.SetDock(listButton, Dock.Right);
        databaseRow.Children.Add(listButton);
        databaseRow.Children.Add(_databaseBox);
        _databaseBox.DropDownOpened += (_, _) =>
        {
            if (_databaseBox.Items.Count == 0) _ = ListDatabasesAsync();
        };

        var fields = new StackPanel { Margin = new Thickness(18, 6, 18, 16) };
        fields.Children.Add(MakeLabel("Connect_Server"));
        fields.Children.Add(_serverBox);
        fields.Children.Add(MakeLabel("Connect_Authentication"));
        fields.Children.Add(_authBox);
        fields.Children.Add(_userPanel);
        fields.Children.Add(_passwordPanel);
        fields.Children.Add(_trustBox);
        fields.Children.Add(MakeLabel("Connect_Database", 16));
        fields.Children.Add(databaseRow);
        _statusText.SetResourceReference(ForegroundProperty, "SqlxTextMuted");
        StatusFooter.SetTrack(_statusText, true);
        fields.Children.Add(_statusText);

        _okButton.Content = Loc.Instance["Connect_UseThisDatabase"];
        _okButton.IsDefault = true;
        _okButton.MinWidth = 120;
        if (TryFindResource("AccentButton") is Style accent) _okButton.Style = accent;
        _okButton.Click += (_, _) => OnOk();
        var cancelButton = new Button { Content = Loc.Instance["Connect_Cancel"], IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(_okButton);
        buttons.Children.Add(cancelButton);

        var footer = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(14, 10, 14, 10), Child = buttons };
        footer.SetResourceReference(BackgroundProperty, "SqlxSurfaceRaised");
        footer.SetResourceReference(BorderBrushProperty, "SqlxDivider");

        var root = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(fields);
        return root;
    }

    private static TextBlock MakeLabel(string key, double topMargin = 12)
    {
        var label = new TextBlock
        {
            Text = Loc.Instance[key],
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(2, topMargin, 0, 4),
        };
        label.SetResourceReference(ForegroundProperty, "SqlxTextSubtle");
        return label;
    }

    /// <summary>Inside SSMS the extension's Theme.xaml is merged per window; the shell merges it application-wide.</summary>
    private void MergeTheme()
    {
        try
        {
            Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/SQLExtended;component/SchemaCompare/UI/Theme.xaml", UriKind.Relative) });
        }
        catch (Exception)
        {
            // The standalone shell has no SQLExtended assembly; its App merges Theme.xaml for every window.
        }
    }

    private void NormalizeServerText()
    {
        string canonical = ServerName.Canonicalize(_serverBox.Text);
        if (!string.Equals(canonical, _serverBox.Text, StringComparison.Ordinal)) _serverBox.Text = canonical;
        if (!string.Equals(canonical, _loginServer, StringComparison.OrdinalIgnoreCase)) LoadSavedLogin(canonical);
    }

    /// <summary>Puts the host's saved sign-in for <paramref name="server"/> into the form; none means Windows authentication.</summary>
    private void LoadSavedLogin(string server)
    {
        string canonical = ServerName.Canonicalize(server);
        var saved = _request.SavedLoginFor?.Invoke(canonical);
        _applying = true;
        _loginServer = canonical;
        if (saved == null)
        {
            _authBox.SelectedIndex = 0;
            _userBox.Text = "";
            _passwordBox.Password = "";
            _rememberBox.IsChecked = false;
            _trustBox.IsChecked = true;
        }
        else
        {
            _authBox.SelectedIndex = saved.SqlAuthentication ? 1 : 0;
            _userBox.Text = saved.User ?? "";
            _passwordBox.Password = saved.Password ?? "";
            _rememberBox.IsChecked = _request.AllowRememberPassword && saved.RememberPassword;
            _trustBox.IsChecked = saved.TrustServerCertificate;
        }

        _applying = false;
        ApplyAuthentication();
    }

    private void ApplyAuthentication()
    {
        if (_userPanel == null) return;
        var visibility = SqlAuthentication ? Visibility.Visible : Visibility.Collapsed;
        _userPanel.Visibility = visibility;
        _passwordPanel.Visibility = visibility;
    }

    private async Task ListDatabasesAsync()
    {
        if (_loading) return;

        string server = ServerName.Canonicalize(_serverBox.Text);
        if (string.IsNullOrEmpty(server) || server.IndexOf('/') >= 0)
        {
            _statusText.Text = Loc.Instance["Connect_EnterServerFirst"];
            return;
        }

        _loading = true;
        _okButton.IsEnabled = false;
        _statusText.Text = Loc.Instance.Format("Connect_Connecting", server);
        try
        {
            string typed = _databaseBox.Text;
            var names = await Task.Run(() => ReadDatabases(BuildConnectionString("master")));
            _databaseBox.ItemsSource = names;
            _databaseBox.Text = typed;
            _statusText.Text = names.Count == 0
                ? Loc.Instance["Connect_NoDatabases"]
                : Loc.Instance.Format("Connect_DatabaseCount", names.Count, server);
        }
        catch (Exception ex)
        {
            _databaseBox.ItemsSource = null;
            _statusText.Text = Loc.Instance.Format("Connect_ConnectFailed", ex.Message);
        }
        finally
        {
            _loading = false;
            _okButton.IsEnabled = true;
        }
    }

    private List<string> ReadDatabases(string connectionString)
    {
        using var connection = _request.OpenConnection != null ? _request.OpenConnection(connectionString) : new SqlConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = DatabaseQuery;
        command.CommandTimeout = 30;
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }

    /// <summary>
    /// The string for a chosen server and database. For Windows authentication on a server the host already holds a
    /// connection for, that string is the base (an Entra token attaches later, inside SSMS); otherwise a fresh one is
    /// built, with <c>Encrypt=False</c> for a SQL login as the shell's existing dialog did.
    /// </summary>
    private string BuildConnectionString(string database)
    {
        string server = ServerName.Canonicalize(_serverBox.Text);
        bool trust = _trustBox.IsChecked == true;

        if (!SqlAuthentication && _request.ConnectionStringForKnownServer != null)
        {
            string known = _request.ConnectionStringForKnownServer(server);
            if (!string.IsNullOrWhiteSpace(known))
            {
                var harvested = new SqlConnectionStringBuilder(known);
                // Only an integrated or Entra string signs in as Windows; a SQL login must not be reused silently
                // after the user switched this server back to Windows.
                bool windows = harvested.IntegratedSecurity || harvested.Authentication != SqlAuthenticationMethod.NotSpecified;
                if (windows)
                {
                    harvested.InitialCatalog = database;
                    harvested.TrustServerCertificate = trust;
                    return harvested.ConnectionString;
                }
            }
        }

        var builder = new SqlConnectionStringBuilder
        {
            DataSource = server,
            InitialCatalog = database,
            TrustServerCertificate = trust,
            ApplicationName = "SQLExtended Schema Compare",
            ConnectTimeout = 15,
        };
        builder.Encrypt = SqlConnectionEncryptOption.Optional; // Encrypt=False, as the shell's string always did.
        if (SqlAuthentication)
        {
            builder.UserID = _userBox.Text.Trim();
            builder.Password = _passwordBox.Password;
        }
        else
        {
            builder.IntegratedSecurity = true;
        }

        return builder.ConnectionString;
    }

    private void OnOk()
    {
        string server = ServerName.Canonicalize(_serverBox.Text);
        string database = _databaseBox.Text.Trim();
        if (string.IsNullOrEmpty(server) || server.IndexOf('/') >= 0)
        {
            _statusText.Text = Loc.Instance["Connect_EnterServer"];
            return;
        }

        if (string.IsNullOrEmpty(database))
        {
            _statusText.Text = Loc.Instance["Connect_ChooseDatabase"];
            return;
        }

        if (SqlAuthentication && string.IsNullOrEmpty(_userBox.Text.Trim()))
        {
            _statusText.Text = Loc.Instance["Connect_EnterLogin"];
            return;
        }

        Result = new ConnectDatabaseResult
        {
            Server = server,
            Database = database,
            ConnectionString = BuildConnectionString(database),
            SqlAuthentication = SqlAuthentication,
            User = SqlAuthentication ? _userBox.Text.Trim() : null,
            Password = SqlAuthentication ? _passwordBox.Password : null,
            RememberPassword = SqlAuthentication && _request.AllowRememberPassword && _rememberBox.IsChecked == true,
            TrustServerCertificate = _trustBox.IsChecked == true,
        };
        DialogResult = true;
    }
}