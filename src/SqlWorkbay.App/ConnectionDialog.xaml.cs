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
    private bool Initializing;
    private ushort PreviousServerDefaultPort;
    private readonly string? ReconnectTarget;
    private ConnectionPreferences? LoadedPreferences;
    private CancellationTokenSource? ConnectionAttempt;

    internal ConnectionDialog(ConnectionPreferences? Previous, IReadOnlyList<ConnectionPreferences>? Profiles = null,
        DatabaseEngine? SelectedEngine = null, string? ReconnectTargetArgument = null, string? StartupError = null)
    {
        ReconnectTarget = ReconnectTargetArgument;
        Initializing = true;
        InitializeComponent();
        EngineInput.ItemsSource = DatabaseProviders.All;
        ProfileInput.ItemsSource = Profiles ?? [];
        if (Previous?.ProfileId is { } Id && Profiles?.FirstOrDefault(Profile => Profile.ProfileId == Id) is { } Saved)
        {
            ProfileInput.SelectedItem = Saved;
        }
        var ProviderValue = DatabaseProviders.Get(SelectedEngine ?? DatabaseEngine.MySql);
        Load(Previous ?? new ConnectionPreferences("localhost", ProviderValue.DefaultPort,
            "", "", MySqlTlsMode.VerifyIdentity, "", ProviderValue.Engine));
        Initializing = false;
        UpdateFields();
        if (StartupError is not null)
        {
            DisplayStatus(StartupError);
        }

        UIElement InitialField = Provider.UsesConnectionString ? ConnectionStringInput :
            Provider.IsFile ? FileInput : Previous is null || Integrated ? HostInput : PasswordInput;
        FocusManager.SetFocusedElement(this, InitialField);
        ContentRendered += (_, _) => Keyboard.Focus(InitialField);
        Closed += (_, _) => { ConnectionAttempt?.Cancel(); PasswordInput.Clear(); ConnectionStringInput.Clear(); };
    }

    internal (ConnectionRequest Request, WorkbayServer Server, IDatabaseSession Session)? Connection { get; private set; }
    private DatabaseProvider Provider => (DatabaseProvider)EngineInput.SelectedItem;
    private bool Integrated => Provider.WindowsAuthentication && AuthenticationInput.SelectedIndex == 1;

    private void Load(ConnectionPreferences Preferences)
    {
        LoadedPreferences = Preferences;
        ProfileNameInput.Text = Preferences.Name ?? "";
        var Provider = DatabaseProviders.Get(Preferences.Engine);
        EngineInput.SelectedItem = Provider;
        PreviousServerDefaultPort = Provider.DefaultPort;
        FileInput.Text = Preferences.FilePath ?? "";
        HostInput.Text = Preferences.Host;
        PortInput.Text = Preferences.Port == 0 ? "" : Preferences.Port.ToString(CultureInfo.InvariantCulture);
        UserInput.Text = Preferences.User;
        string Secret = Preferences is { RememberPassword: true, ProfileId: { } Id } ? WindowsCredentials.Read(Id) ?? "" : "";
        PasswordInput.Password = Provider.UsesConnectionString ? "" : Secret;
        ConnectionStringInput.Password = Provider.UsesConnectionString ? Secret : "";
        DatabaseInput.Text = Preferences.Database;
        CaInput.Text = Preferences.CaCertificateFile;
        CertificateNameInput.Text = Preferences.CertificateHostName ?? "";
        AuthenticationInput.SelectedIndex = Preferences.IntegratedSecurity ? 1 : 0;
        TlsInput.SelectedIndex = Preferences.DisableTls ? 2 : Preferences.TlsMode == MySqlTlsMode.VerifyIdentity ? 0 : 1;
        RememberPasswordInput.IsChecked = Preferences.RememberPassword;
    }

    private void ChangeProfile(object Sender, SelectionChangedEventArgs E)
    {
        if (!Initializing && ProfileInput.SelectedItem is ConnectionPreferences Preferences)
        {
            Initializing = true;
            Load(Preferences);
            Initializing = false;
            UpdateFields();
        }
    }

    private void ChangeEngine(object Sender, SelectionChangedEventArgs E)
    {
        if (!Initializing)
        {
            DatabaseInput.Clear();
            if (Provider.UsesConnectionString || E.RemovedItems.OfType<DatabaseProvider>().Any(Item => Item.UsesConnectionString))
            {
                ConnectionStringInput.Clear();
                RememberPasswordInput.IsChecked = false;
            }
            if (Provider.HasServerFields)
            {
                if (PortInput.Text.Length == 0 || (PreviousServerDefaultPort > 0 &&
                    PortInput.Text == PreviousServerDefaultPort.ToString(CultureInfo.InvariantCulture)))
                {
                    PortInput.Text = Provider.DefaultPort == 0 ? "" : Provider.DefaultPort.ToString(CultureInfo.InvariantCulture);
                }
                PreviousServerDefaultPort = Provider.DefaultPort;
            }
            UpdateFields();
        }
    }

    private void ChangeAuthentication(object Sender, SelectionChangedEventArgs E)
    {
        if (!Initializing)
        {
            UpdateFields();
        }
    }

    private void UpdateFields()
    {
        bool File = Provider.IsFile;
        bool ConnectionString = Provider.UsesConnectionString;
        bool ServerFields = Provider.HasServerFields;
        bool SqlServer = Provider.WindowsAuthentication;
        HostLabel.Content = SqlServer ? "_Host or named instance" : "_Host";
        PortLabel.Content = Provider.DefaultPort == 0 ? "_TCP port (optional)" : "_Port";
        HostInput.Visibility = HostLabel.Visibility = PortInput.Visibility = PortLabel.Visibility =
            DatabaseLabel.Visibility = DatabaseInput.Visibility = TlsLabel.Visibility = TlsInput.Visibility = Show(ServerFields);
        FileLabel.Visibility = FilePanel.Visibility = Show(File);
        ConnectionStringLabel.Visibility = ConnectionStringInput.Visibility = ConnectionStringHint.Visibility = Show(ConnectionString);
        ConnectionStringLabel.Content = Provider.Engine == DatabaseEngine.MongoDb ? "Connection _URI" : "Connection _string";
        ConnectionStringHint.Text = Provider.ConnectionStringHint;
        AuthenticationLabel.Visibility = AuthenticationInput.Visibility = SqlServer ? Visibility.Visible : Visibility.Collapsed;
        CertificateNameLabel.Visibility = CertificateNameInput.Visibility = SqlServer ? Visibility.Visible : Visibility.Collapsed;
        DisableTlsOption.Visibility = Show(Provider.AllowsDisabledTls);
        if (!Provider.AllowsDisabledTls && TlsInput.SelectedIndex == 2)
        {
            TlsInput.SelectedIndex = 0;
        }
        CaLabel.Visibility = CaPanel.Visibility = Show(ServerFields && !SqlServer);
        UserInput.Visibility = UserLabel.Visibility = PasswordInput.Visibility = PasswordLabel.Visibility = Show(ServerFields && !Integrated);
        RememberPasswordInput.Visibility = Show(ConnectionString || (ServerFields && !Integrated));
        RememberPasswordInput.Content = ConnectionString ? "Save connection string in Windows Credential Manager" :
            "Save password in Windows Credential Manager";
        WindowsAccountHint.Visibility = Integrated ? Visibility.Visible : Visibility.Collapsed;
        SubmitButton.Content = File ? "Open" : "Connect";
        TestButton.Visibility = Show(!File);
    }

    private static Visibility Show(bool Visible) => Visible ? Visibility.Visible : Visibility.Collapsed;

    private void BrowseDatabaseFile(object Sender, RoutedEventArgs E)
    {
        var Picker = new OpenFileDialog { Filter = Provider.FileFilter!, CheckFileExists = true };
        if (Picker.ShowDialog(this) == true)
        {
            FileInput.Text = Picker.FileName;
        }
    }

    private void BrowseCaFile(object Sender, RoutedEventArgs E)
    {
        var Picker = new OpenFileDialog { Filter = "Certificate files (*.pem;*.crt)|*.pem;*.crt|All files (*.*)|*.*" };
        if (Picker.ShowDialog(this) == true)
        {
            CaInput.Text = Picker.FileName;
        }
    }

    private async void SubmitAsync(object Sender, RoutedEventArgs E) => await ConnectAsync(TestOnly: false);

    private async void TestConnectionAsync(object Sender, RoutedEventArgs E) => await ConnectAsync(TestOnly: true);

    private async Task ConnectAsync(bool TestOnly)
    {
        if (ConnectionAttempt is not null || ReadRequest() is not { } Request)
        {
            return;
        }

        using var Attempt = new CancellationTokenSource();
        ConnectionAttempt = Attempt;
        ConnectionFields.IsEnabled = SubmitButton.IsEnabled = TestButton.IsEnabled = false;
        DisplayStatus(TestOnly ? "Testing connection…" : "Connecting…", IsError: false);
        WorkbayServer? Server = null;
        try
        {
            Server = new WorkbayServer(Request);
            var Session = await Server.ConnectAsync(null, Attempt.Token);
            if (!TestOnly && !Attempt.IsCancellationRequested)
            {
                Connection = (Request, Server, Session);
            }
            else
            {
                string? Version;
                await using (Session)
                {
                    Version = Attempt.IsCancellationRequested ? null : Session.ServerVersion;
                }
                if (!Attempt.IsCancellationRequested)
                {
                    DisplayStatus($"Connected to {Server.NameWithVersion(Version)}.", IsError: false);
                }
            }
        }
        catch (Exception Error)
        {
            if (!Attempt.IsCancellationRequested)
            {
                DisplayStatus($"Connection failed. {Error.Message}");
            }
        }
        finally
        {
            if (Connection is null)
            {
                Server?.DisposeConnection();
            }
            ConnectionAttempt = null;
            ConnectionFields.IsEnabled = SubmitButton.IsEnabled = TestButton.IsEnabled = true;
        }

        if (Connection is not null)
        {
            DialogResult = true;
        }
    }

    internal ConnectionRequest? ReadRequest()
    {
        string Name = ProfileNameInput.Text.Trim();
        string? ProfileName = Name.Length == 0 ? null : Name;
        Guid? ProfileId = ProfileName is null ? null : ProfileInput.SelectedItem is ConnectionPreferences Saved &&
            !Saved.Name!.Equals(Name, StringComparison.Ordinal) ? Guid.NewGuid() : LoadedPreferences?.ProfileId ?? Guid.NewGuid();

        if (Provider.UsesConnectionString)
        {
            string ConnectionString = ConnectionStringInput.Password;
            if (string.IsNullOrWhiteSpace(ConnectionString) || ConnectionString.Contains('\0'))
            {
                ShowValidation("Enter a valid connection string.", ConnectionStringInput);
                return null;
            }

            bool SaveString = RememberPasswordInput.IsChecked == true;
            if (SaveString && ProfileName is null)
            {
                ShowValidation("Enter a profile name to save the connection string.", ProfileNameInput);
                return null;
            }
            if (SaveString && ConnectionString.Length > WindowsCredentials.MaxSecretLength)
            {
                ShowValidation("This connection string is too long to save in Windows Credential Manager. Clear the save checkbox to connect.", ConnectionStringInput);
                return null;
            }

            Guid ConnectionId = Guid.NewGuid();
            if (LoadedPreferences is { DriverConnectionId: { } PreviousId } Previous &&
                Previous.Engine == Provider.Engine && Previous.ProfileId == ProfileId)
            {
                string? SavedString = Previous is { RememberPassword: true, ProfileId: { } SavedId }
                    ? WindowsCredentials.Read(SavedId) : null;
                if (SavedString is null ? Previous.Endpoint == ReconnectTarget : SavedString == ConnectionString)
                {
                    ConnectionId = PreviousId;
                }
            }
            return new ConnectionRequest(new ConnectionPreferences("", 0, "", "", MySqlTlsMode.VerifyIdentity, "",
                Provider.Engine, Name: ProfileName, ProfileId: ProfileId, RememberPassword: SaveString,
                DriverConnectionId: ConnectionId), ConnectionString);
        }

        if (Provider.IsFile)
        {
            string FilePath = FileInput.Text.Trim();
            if (!File.Exists(FilePath))
            {
                ShowValidation("Choose an existing database file.", FileInput);
                return null;
            }
            return new ConnectionRequest(new ConnectionPreferences("", 0, "", "", MySqlTlsMode.VerifyIdentity, "",
                Provider.Engine, Name: ProfileName, ProfileId: ProfileId, FilePath: Path.GetFullPath(FilePath)), "");
        }

        bool SqlServer = Provider.WindowsAuthentication;
        string Host = HostInput.Text.Trim();
        if (Host.Length == 0 || Host.Contains(','))
        {
            ShowValidation(SqlServer ? "Enter a SQL Server host or named instance." : $"Enter a single {Provider.Name} host name or IP address.", HostInput);
            return null;
        }

        string PortText = PortInput.Text.Trim();
        ushort Port = 0;
        if ((Provider.DefaultPort > 0 || PortText.Length > 0) &&
            (!ushort.TryParse(PortText, NumberStyles.None, CultureInfo.InvariantCulture, out Port) || Port == 0))
        {
            ShowValidation("Enter a port between 1 and 65535.", PortInput);
            return null;
        }

        if (SqlServer && Port > 0 && (Host.Contains('\\') || Host.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)))
        {
            ShowValidation("With an explicit TCP port, enter the host name by itself.", HostInput);
            return null;
        }

        string User = Integrated ? "" : UserInput.Text;
        if (!Integrated && string.IsNullOrWhiteSpace(User))
        {
            ShowValidation($"Enter the {Provider.Name} account name.", UserInput);
            return null;
        }

        bool DisableTls = Provider.AllowsDisabledTls && TlsInput.SelectedIndex == 2;
        bool VerifyIdentity = TlsInput.SelectedIndex == 0;
        string CaFile = VerifyIdentity && !SqlServer ? CaInput.Text.Trim() : "";
        if (CaFile.Length > 0 && !File.Exists(CaFile))
        {
            ShowValidation("Choose an existing CA certificate file.", CaInput);
            return null;
        }

        bool Remember = !Integrated && RememberPasswordInput.IsChecked == true;
        if (Remember && Name.Length == 0)
        {
            ShowValidation("Enter a profile name to save a password.", ProfileNameInput);
            return null;
        }
        var Preferences = new ConnectionPreferences(Host, Port, User, DatabaseInput.Text,
            VerifyIdentity || DisableTls ? MySqlTlsMode.VerifyIdentity : MySqlTlsMode.RequireEncryption, CaFile,
            Provider.Engine, Integrated,
            VerifyIdentity && SqlServer && CertificateNameInput.Text.Trim() is { Length: > 0 } CertificateName ? CertificateName : null,
            ProfileName, ProfileId, Remember, DisableTls: DisableTls);
        return new ConnectionRequest(Preferences, Integrated ? "" : PasswordInput.Password);
    }

    private void ShowValidation(string Message, UIElement Input)
    {
        DisplayStatus(Message);
        Input.Focus();
    }

    private void DisplayStatus(string Message, bool IsError = true)
    {
        ValidationText.SetResourceReference(TextBlock.ForegroundProperty, IsError ? "Danger" : "SecondaryInk");
        ValidationText.Text = Message;
        ValidationText.Visibility = Visibility.Visible;
    }
}
