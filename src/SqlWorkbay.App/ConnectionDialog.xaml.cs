using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using SqlWorkbay.Core;
using SqlWorkbay.MySql;

namespace SqlWorkbay.App;

public partial class ConnectionDialog : Window
{
    private bool _initializing;
    private ushort _previousServerDefaultPort;
    private readonly string? _reconnectTarget;
    private ConnectionPreferences? _loadedPreferences;
    private CancellationTokenSource? _connectionAttempt;

    internal ConnectionDialog(ConnectionPreferences? previous, IReadOnlyList<ConnectionPreferences>? profiles = null,
        DatabaseEngine? selectedEngine = null, string? reconnectTarget = null, string? startupError = null)
    {
        _reconnectTarget = reconnectTarget;
        _initializing = true;
        InitializeComponent();
        EngineInput.ItemsSource = DatabaseProviders.All;
        ProfileInput.ItemsSource = profiles ?? [];
        if (previous?.ProfileId is { } id && profiles?.FirstOrDefault(profile => profile.ProfileId == id) is { } saved)
        {
            ProfileInput.SelectedItem = saved;
        }
        var provider = DatabaseProviders.Get(selectedEngine ?? DatabaseEngine.MySql);
        Load(previous ?? new ConnectionPreferences("localhost", provider.DefaultPort,
            "", "", MySqlTlsMode.VerifyIdentity, "", provider.Engine));
        _initializing = false;
        UpdateFields();
        if (startupError is not null)
        {
            DisplayStatus(startupError);
        }

        UIElement initialField = Provider.UsesConnectionString ? ConnectionStringInput :
            Provider.IsFile ? FileInput : previous is null || Integrated ? HostInput : PasswordInput;
        FocusManager.SetFocusedElement(this, initialField);
        ContentRendered += (_, _) => Keyboard.Focus(initialField);
        Closed += (_, _) => { _connectionAttempt?.Cancel(); PasswordInput.Clear(); ConnectionStringInput.Clear(); };
    }

    internal (ConnectionRequest Request, WorkbayServer Server, IDatabaseSession Session)? Connection { get; private set; }
    private DatabaseProvider Provider => (DatabaseProvider)EngineInput.SelectedItem;
    private bool Integrated => Provider.WindowsAuthentication && AuthenticationInput.SelectedIndex == 1;

    private void Load(ConnectionPreferences preferences)
    {
        _loadedPreferences = preferences;
        ProfileNameInput.Text = preferences.Name ?? "";
        var provider = DatabaseProviders.Get(preferences.Engine);
        EngineInput.SelectedItem = provider;
        _previousServerDefaultPort = provider.DefaultPort;
        FileInput.Text = preferences.FilePath ?? "";
        HostInput.Text = preferences.Host;
        PortInput.Text = preferences.Port == 0 ? "" : preferences.Port.ToString(CultureInfo.InvariantCulture);
        UserInput.Text = preferences.User;
        string secret = preferences is { RememberPassword: true, ProfileId: { } id } ? WindowsCredentials.Read(id) ?? "" : "";
        PasswordInput.Password = provider.UsesConnectionString ? "" : secret;
        ConnectionStringInput.Password = provider.UsesConnectionString ? secret : "";
        DatabaseInput.Text = preferences.Database;
        CaInput.Text = preferences.CaCertificateFile;
        CertificateNameInput.Text = preferences.CertificateHostName ?? "";
        AuthenticationInput.SelectedIndex = preferences.IntegratedSecurity ? 1 : 0;
        TlsInput.SelectedIndex = preferences.DisableTls ? 2 : preferences.TlsMode == MySqlTlsMode.VerifyIdentity ? 0 : 1;
        RememberPasswordInput.IsChecked = preferences.RememberPassword;
    }

    private void ChangeProfile(object sender, SelectionChangedEventArgs e)
    {
        if (!_initializing && ProfileInput.SelectedItem is ConnectionPreferences preferences)
        {
            _initializing = true;
            Load(preferences);
            _initializing = false;
            UpdateFields();
        }
    }

    private void ChangeEngine(object sender, SelectionChangedEventArgs e)
    {
        if (!_initializing)
        {
            DatabaseInput.Clear();
            if (Provider.UsesConnectionString || e.RemovedItems.OfType<DatabaseProvider>().Any(item => item.UsesConnectionString))
            {
                ConnectionStringInput.Clear();
                RememberPasswordInput.IsChecked = false;
            }
            if (Provider.HasServerFields)
            {
                if (PortInput.Text.Length == 0 || _previousServerDefaultPort > 0 &&
                    PortInput.Text == _previousServerDefaultPort.ToString(CultureInfo.InvariantCulture))
                {
                    PortInput.Text = Provider.DefaultPort == 0 ? "" : Provider.DefaultPort.ToString(CultureInfo.InvariantCulture);
                }
                _previousServerDefaultPort = Provider.DefaultPort;
            }
            UpdateFields();
        }
    }

    private void ChangeAuthentication(object sender, SelectionChangedEventArgs e)
    {
        if (!_initializing)
        {
            UpdateFields();
        }
    }

    private void UpdateFields()
    {
        bool file = Provider.IsFile;
        bool connectionString = Provider.UsesConnectionString;
        bool serverFields = Provider.HasServerFields;
        bool sqlServer = Provider.WindowsAuthentication;
        HostLabel.Content = sqlServer ? "_Host or named instance" : "_Host";
        PortLabel.Content = Provider.DefaultPort == 0 ? "_TCP port (optional)" : "_Port";
        HostInput.Visibility = HostLabel.Visibility = PortInput.Visibility = PortLabel.Visibility =
            DatabaseLabel.Visibility = DatabaseInput.Visibility = TlsLabel.Visibility = TlsInput.Visibility = Show(serverFields);
        FileLabel.Visibility = FilePanel.Visibility = Show(file);
        ConnectionStringLabel.Visibility = ConnectionStringInput.Visibility = ConnectionStringHint.Visibility = Show(connectionString);
        ConnectionStringHint.Text = Provider.ConnectionStringHint;
        AuthenticationLabel.Visibility = AuthenticationInput.Visibility = sqlServer ? Visibility.Visible : Visibility.Collapsed;
        CertificateNameLabel.Visibility = CertificateNameInput.Visibility = sqlServer ? Visibility.Visible : Visibility.Collapsed;
        DisableTlsOption.Visibility = Show(Provider.AllowsDisabledTls);
        if (!Provider.AllowsDisabledTls && TlsInput.SelectedIndex == 2)
        {
            TlsInput.SelectedIndex = 0;
        }
        CaLabel.Visibility = CaPanel.Visibility = Show(serverFields && !sqlServer);
        UserInput.Visibility = UserLabel.Visibility = PasswordInput.Visibility = PasswordLabel.Visibility = Show(serverFields && !Integrated);
        RememberPasswordInput.Visibility = Show(connectionString || serverFields && !Integrated);
        RememberPasswordInput.Content = connectionString ? "Save connection string in Windows Credential Manager" :
            "Save password in Windows Credential Manager";
        WindowsAccountHint.Visibility = Integrated ? Visibility.Visible : Visibility.Collapsed;
        SubmitButton.Content = file ? "Open" : "Connect";
        TestButton.Visibility = Show(!file);
    }

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void BrowseDatabaseFile(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Filter = Provider.FileFilter!, CheckFileExists = true };
        if (picker.ShowDialog(this) == true)
        {
            FileInput.Text = picker.FileName;
        }
    }

    private void BrowseCaFile(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Filter = "Certificate files (*.pem;*.crt)|*.pem;*.crt|All files (*.*)|*.*" };
        if (picker.ShowDialog(this) == true)
        {
            CaInput.Text = picker.FileName;
        }
    }

    private async void Submit(object sender, RoutedEventArgs e) => await ConnectAsync(testOnly: false);

    private async void TestConnection(object sender, RoutedEventArgs e) => await ConnectAsync(testOnly: true);

    private async Task ConnectAsync(bool testOnly)
    {
        if (_connectionAttempt is not null || ReadRequest() is not { } request)
        {
            return;
        }

        using var attempt = new CancellationTokenSource();
        _connectionAttempt = attempt;
        ConnectionFields.IsEnabled = SubmitButton.IsEnabled = TestButton.IsEnabled = false;
        DisplayStatus(testOnly ? "Testing connection…" : "Connecting…", isError: false);
        try
        {
            var server = new WorkbayServer(request);
            var session = await server.ConnectAsync(null, attempt.Token);
            if (!testOnly && !attempt.IsCancellationRequested)
            {
                Connection = (request, server, session);
            }
            else
            {
                string? version;
                await using (session)
                {
                    version = attempt.IsCancellationRequested ? null : session.ServerVersion;
                }
                if (!attempt.IsCancellationRequested)
                {
                    DisplayStatus($"Connected to {server.Name} {version}.", isError: false);
                }
            }
        }
        catch (Exception exception)
        {
            if (!attempt.IsCancellationRequested)
            {
                DisplayStatus($"Connection failed. {exception.Message}");
            }
        }
        finally
        {
            _connectionAttempt = null;
            ConnectionFields.IsEnabled = SubmitButton.IsEnabled = TestButton.IsEnabled = true;
        }

        if (Connection is not null)
        {
            DialogResult = true;
        }
    }

    internal ConnectionRequest? ReadRequest()
    {
        string name = ProfileNameInput.Text.Trim();
        string? profileName = name.Length == 0 ? null : name;
        Guid? profileId = profileName is null ? null : ProfileInput.SelectedItem is ConnectionPreferences saved &&
            !saved.Name!.Equals(name, StringComparison.Ordinal) ? Guid.NewGuid() : _loadedPreferences?.ProfileId ?? Guid.NewGuid();

        if (Provider.UsesConnectionString)
        {
            string connectionString = ConnectionStringInput.Password;
            if (string.IsNullOrWhiteSpace(connectionString) || connectionString.Contains('\0'))
            {
                ShowValidation("Enter a valid connection string.", ConnectionStringInput);
                return null;
            }

            bool saveString = RememberPasswordInput.IsChecked == true;
            if (saveString && profileName is null)
            {
                ShowValidation("Enter a profile name to save the connection string.", ProfileNameInput);
                return null;
            }
            if (saveString && connectionString.Length > WindowsCredentials.MaxSecretLength)
            {
                ShowValidation("This connection string is too long to save in Windows Credential Manager. Clear the save checkbox to connect.", ConnectionStringInput);
                return null;
            }

            Guid connectionId = Guid.NewGuid();
            if (_loadedPreferences is { DriverConnectionId: { } previousId } previous &&
                previous.Engine == Provider.Engine && previous.ProfileId == profileId)
            {
                string? savedString = previous is { RememberPassword: true, ProfileId: { } savedId }
                    ? WindowsCredentials.Read(savedId) : null;
                if (savedString is null ? previous.Endpoint == _reconnectTarget : savedString == connectionString)
                {
                    connectionId = previousId;
                }
            }
            return new ConnectionRequest(new ConnectionPreferences("", 0, "", "", MySqlTlsMode.VerifyIdentity, "",
                Provider.Engine, Name: profileName, ProfileId: profileId, RememberPassword: saveString,
                DriverConnectionId: connectionId), connectionString);
        }

        if (Provider.IsFile)
        {
            string path = FileInput.Text.Trim();
            if (!File.Exists(path))
            {
                ShowValidation("Choose an existing database file.", FileInput);
                return null;
            }
            return new ConnectionRequest(new ConnectionPreferences("", 0, "", "", MySqlTlsMode.VerifyIdentity, "",
                Provider.Engine, Name: profileName, ProfileId: profileId, FilePath: Path.GetFullPath(path)), "");
        }

        bool sqlServer = Provider.WindowsAuthentication;
        string host = HostInput.Text.Trim();
        if (host.Length == 0 || host.Contains(','))
        {
            ShowValidation(sqlServer ? "Enter a SQL Server host or named instance." : $"Enter a single {Provider.Name} host name or IP address.", HostInput);
            return null;
        }

        string portText = PortInput.Text.Trim();
        ushort port = 0;
        if ((Provider.DefaultPort > 0 || portText.Length > 0) &&
            (!ushort.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port == 0))
        {
            ShowValidation("Enter a port between 1 and 65535.", PortInput);
            return null;
        }

        if (sqlServer && port > 0 && (host.Contains('\\') || host.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)))
        {
            ShowValidation("With an explicit TCP port, enter the host name by itself.", HostInput);
            return null;
        }

        string user = Integrated ? "" : UserInput.Text;
        if (!Integrated && string.IsNullOrWhiteSpace(user))
        {
            ShowValidation($"Enter the {Provider.Name} account name.", UserInput);
            return null;
        }

        bool disableTls = Provider.AllowsDisabledTls && TlsInput.SelectedIndex == 2;
        bool verifyIdentity = TlsInput.SelectedIndex == 0;
        string caFile = verifyIdentity && !sqlServer ? CaInput.Text.Trim() : "";
        if (caFile.Length > 0 && !File.Exists(caFile))
        {
            ShowValidation("Choose an existing CA certificate file.", CaInput);
            return null;
        }

        bool remember = !Integrated && RememberPasswordInput.IsChecked == true;
        if (remember && name.Length == 0)
        {
            ShowValidation("Enter a profile name to save a password.", ProfileNameInput);
            return null;
        }
        var preferences = new ConnectionPreferences(host, port, user, DatabaseInput.Text,
            verifyIdentity || disableTls ? MySqlTlsMode.VerifyIdentity : MySqlTlsMode.RequireEncryption, caFile,
            Provider.Engine, Integrated,
            verifyIdentity && sqlServer && CertificateNameInput.Text.Trim() is { Length: > 0 } certificateName ? certificateName : null,
            profileName, profileId, remember, DisableTls: disableTls);
        return new ConnectionRequest(preferences, Integrated ? "" : PasswordInput.Password);
    }

    private void ShowValidation(string message, UIElement input)
    {
        DisplayStatus(message);
        input.Focus();
    }

    private void DisplayStatus(string message, bool isError = true)
    {
        ValidationText.SetResourceReference(TextBlock.ForegroundProperty, isError ? "Danger" : "SecondaryInk");
        ValidationText.Text = message;
        ValidationText.Visibility = Visibility.Visible;
    }
}
