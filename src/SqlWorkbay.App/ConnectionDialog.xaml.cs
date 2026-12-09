using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class ConnectionDialog : Window
{
    private sealed record ProfileChoice(string Name, ConnectionPreferences? Preferences, bool IsSaved = false);

    private readonly ProfileChoice NewProfile = new("New profile", null);
    private readonly ProfileChoice? PreviousProfile;
    private bool Initializing;
    private ushort PreviousServerDefaultPort;
    private readonly string? ReconnectTarget;
    private readonly ConnectionPreferences DefaultPreferences;
    private ConnectionPreferences? LoadedPreferences;
    private CancellationTokenSource? ConnectionAttempt;
    private bool PasswordFromProfile;

    internal ConnectionDialog(ConnectionPreferences? Previous, IReadOnlyList<ConnectionPreferences>? Profiles = null,
        DatabaseEngine? SelectedEngine = null, string? ReconnectTargetArgument = null, string? StartupError = null)
    {
        ReconnectTarget = ReconnectTargetArgument;
        Initializing = true;
        InitializeComponent();
        EngineInput.ItemsSource = DatabaseProviders.All;
        var ProviderValue = DatabaseProviders.Get(SelectedEngine ?? DatabaseProviders.DefaultEngine);
        DefaultPreferences = new ConnectionPreferences("localhost", ProviderValue.DefaultPort,
            "", "", ConnectionTlsMode.VerifyIdentity, "", ProviderValue.Engine);
        var Saved = Previous?.ProfileId is { } Id ? Profiles?.FirstOrDefault(Profile => Profile.ProfileId == Id) : null;
        if (Saved is null && Previous is not null)
        {
            PreviousProfile = new("Previous connection", Previous);
        }
        var Choices = BuildProfileChoices(Profiles ?? []);
        ProfileInput.ItemsSource = Choices;
        ProfileInput.SelectedItem = Saved is null ? PreviousProfile ?? NewProfile : Choices.First(Choice => Choice.Preferences == Saved);
        var Prefill = Previous ?? DefaultPreferences;
        Load(Saved is not null && Prefill.MatchesProfileTarget(Saved) ? Prefill.WithProfileDetails(Saved) : Prefill, Saved);
        Initializing = false;
        UpdateFields();
        PasswordInput.PasswordChanged += (_, _) =>
        {
            if (!Initializing)
            {
                PasswordFromProfile = false;
            }
        };
        foreach (var Field in new[] { HostInput, PortInput, UserInput })
        {
            Field.TextChanged += (_, _) => InvalidatePassword();
        }
        foreach (var Field in new[] { CaInput, CertificateNameInput })
        {
            Field.TextChanged += (_, _) => InvalidateSavedPassword();
        }
        TlsInput.SelectionChanged += (_, _) => InvalidateSavedPassword();
        if (StartupError is not null)
        {
            DisplayStatus(StartupError);
        }

        UIElement InitialField = Provider.UsesRdsData ? RdsClusterInput : Provider.UsesConnectionString ? ConnectionStringInput :
            Provider.IsFile ? FileInput : Previous is null || Integrated ? HostInput : PasswordInput;
        FocusManager.SetFocusedElement(this, InitialField);
        ContentRendered += (_, _) => Keyboard.Focus(InitialField);
        Closed += (_, _) => { ConnectionAttempt?.Cancel(); PasswordInput.Clear(); ConnectionStringInput.Clear(); };
    }

    internal (ConnectionRequest Request, WorkbayServer Server, IDatabaseSession Session)? Connection { get; private set; }
    internal Guid? SelectedSavedProfileId => ProfileInput.SelectedItem is ProfileChoice { IsSaved: true } Choice ? Choice.Preferences?.ProfileId : null;

    private DatabaseProvider Provider => (DatabaseProvider)EngineInput.SelectedItem;
    private bool Integrated => Provider.WindowsAuthentication && AuthenticationInput.SelectedIndex == 1;

    private List<ProfileChoice> BuildProfileChoices(IReadOnlyList<ConnectionPreferences> Profiles)
    {
        var Choices = new List<ProfileChoice> { NewProfile };
        if (PreviousProfile is not null)
        {
            Choices.Add(PreviousProfile);
        }
        Choices.AddRange(Profiles.Select(Profile => new ProfileChoice(Profile.Name!, Profile, IsSaved: true)));
        return Choices;
    }

    internal void RefreshProfiles(IReadOnlyList<ConnectionPreferences> Profiles)
    {
        var Current = (ProfileChoice)ProfileInput.SelectedItem;
        var Choices = BuildProfileChoices(Profiles);
        Initializing = true;
        ProfileInput.ItemsSource = Choices;
        if (Current is { IsSaved: true, Preferences: { } Previous })
        {
            var Saved = Choices.FirstOrDefault(Choice => Choice.IsSaved && Choice.Preferences?.ProfileId == Previous.ProfileId);
            ProfileInput.SelectedItem = Saved ?? NewProfile;
            if (Saved?.Preferences is not { } Updated || !Updated.MatchesProfileTarget(Previous))
            {
                Load(Saved?.Preferences ?? DefaultPreferences);
                ValidationText.Visibility = Visibility.Collapsed;
            }
            else if (LoadedPreferences is { } Loaded)
            {
                if (ProfileNameInput.Text == Loaded.Name)
                {
                    ProfileNameInput.Text = Saved.Name;
                }
                LoadedPreferences = Loaded.WithProfileDetails(Updated);
            }
        }
        else
        {
            ProfileInput.SelectedItem = Current;
        }
        Initializing = false;
        UpdateFields();
    }

    private async void ManageProfilesAsync(object Sender, RoutedEventArgs E)
    {
        if (Owner is not MainWindow Window)
        {
            return;
        }

        ConnectionFields.IsEnabled = SubmitButton.IsEnabled = TestButton.IsEnabled = false;
        try
        {
            await Window.ManageSavedProfilesAsync(this);
        }
        finally
        {
            ConnectionFields.IsEnabled = SubmitButton.IsEnabled = TestButton.IsEnabled = true;
        }
    }

    private void Load(ConnectionPreferences Preferences, ConnectionPreferences? Saved = null)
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
        RdsClusterInput.Text = Preferences.RdsData?.ClusterArn ?? "";
        RdsSecretInput.Text = Preferences.RdsData?.SecretArn ?? "";
        RdsProfileInput.Text = Preferences.RdsData?.AwsProfile ?? "";
        string Secret = WindowsCredentials.Read(Preferences,
            AllowLegacy: Saved is null || WindowsCredentials.SameTarget(Saved, Preferences)) ?? "";
        PasswordInput.Password = Provider.UsesConnectionString ? "" : Secret;
        PasswordFromProfile = !Provider.UsesConnectionString && Secret.Length > 0;
        ConnectionStringInput.Password = Provider.UsesConnectionString ? Secret : "";
        DatabaseInput.Text = Preferences.Database;
        CaInput.Text = Preferences.CaCertificateFile;
        CertificateNameInput.Text = Preferences.CertificateHostName ?? "";
        AuthenticationInput.SelectedIndex = Preferences.IntegratedSecurity ? 1 : 0;
        TlsInput.SelectedIndex = Preferences.DisableTls ? 2 : Preferences.TlsMode == ConnectionTlsMode.VerifyIdentity ? 0 : 1;
        RememberPasswordInput.IsChecked = Preferences.RememberPassword;
        ReadOnlyInput.IsChecked = Preferences.ReadOnly;
    }

    private void ChangeProfile(object Sender, SelectionChangedEventArgs E)
    {
        if (!Initializing && ProfileInput.SelectedItem is ProfileChoice Choice)
        {
            Initializing = true;
            Load(Choice.Preferences ?? DefaultPreferences);
            Initializing = false;
            UpdateFields();
            ValidationText.Text = "";
            ValidationText.Visibility = Visibility.Collapsed;
        }
    }

    private void ChangeEngine(object Sender, SelectionChangedEventArgs E)
    {
        if (!Initializing)
        {
            InvalidatePassword();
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
            InvalidatePassword();
            UpdateFields();
        }
    }

    private void InvalidatePassword()
    {
        if (!Initializing && PasswordInput.Password.Length > 0)
        {
            PasswordInput.Clear();
            DisplayStatus("The connection settings changed. Enter the password for this connection.", IsError: false);
        }
    }

    private void InvalidateSavedPassword()
    {
        if (PasswordFromProfile)
        {
            InvalidatePassword();
        }
    }

    private void UpdateFields()
    {
        bool File = Provider.IsFile;
        bool ConnectionString = Provider.UsesConnectionString;
        bool ServerFields = Provider.HasServerFields;
        bool RdsData = Provider.UsesRdsData;
        HostLabel.Content = Provider.HostOptions?.Label ?? "_Host";
        PortLabel.Content = Provider.DefaultPort == 0 ? "_TCP port (optional)" : "_Port";
        HostInput.Visibility = HostLabel.Visibility = PortInput.Visibility = PortLabel.Visibility =
            TlsLabel.Visibility = TlsInput.Visibility = Show(ServerFields);
        DatabaseLabel.Visibility = DatabaseInput.Visibility = Show(ServerFields || RdsData);
        DatabaseLabel.Content = RdsData ? "_Database" : "_Database (optional)";
        RdsClusterInput.Visibility = RdsClusterLabel.Visibility = RdsSecretInput.Visibility = RdsSecretLabel.Visibility =
            RdsProfileInput.Visibility = RdsProfileLabel.Visibility = RdsProfileHint.Visibility = Show(RdsData);
        FileLabel.Visibility = FilePanel.Visibility = Show(File);
        ConnectionStringLabel.Visibility = ConnectionStringInput.Visibility = ConnectionStringHint.Visibility = Show(ConnectionString);
        ConnectionStringLabel.Content = Provider.ConnectionStringLabel;
        ConnectionStringHint.Text = Provider.ConnectionStringHint;
        AccountAuthenticationItem.Content = $"{Provider.Name} login";
        AuthenticationLabel.Visibility = AuthenticationInput.Visibility = Show(Provider.WindowsAuthentication);
        CertificateNameLabel.Visibility = CertificateNameInput.Visibility = Show(Provider.SupportsCertificateName);
        DisableTlsOption.Visibility = Show(Provider.AllowsDisabledTls);
        if (!Provider.AllowsDisabledTls && TlsInput.SelectedIndex == 2)
        {
            TlsInput.SelectedIndex = 0;
        }
        CaLabel.Visibility = CaPanel.Visibility = Show(ServerFields && !Provider.SupportsCertificateName);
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
        bool ReadOnly = ReadOnlyInput.IsChecked == true;
        Guid? ProfileId = ProfileName is null ? null : ProfileInput.SelectedItem is ProfileChoice { IsSaved: true } Saved &&
            !Saved.Name.Equals(Name, StringComparison.Ordinal) ? Guid.NewGuid() : LoadedPreferences?.ProfileId ?? Guid.NewGuid();
        string? EnvironmentId = ProfileId is not null && LoadedPreferences?.ProfileId == ProfileId ? LoadedPreferences.EnvironmentId : null;

        if (Provider.UsesRdsData)
        {
            return ReadRdsDataRequest(ProfileName, ProfileId, ReadOnly, EnvironmentId);
        }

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
                string? SavedString = WindowsCredentials.Read(Previous);
                if (SavedString is null ? Previous.Endpoint == ReconnectTarget : SavedString == ConnectionString)
                {
                    ConnectionId = PreviousId;
                }
            }
            return new ConnectionRequest(new ConnectionPreferences("", 0, "", "", ConnectionTlsMode.VerifyIdentity, "",
                Provider.Engine, Name: ProfileName, ProfileId: ProfileId, RememberPassword: SaveString,
                DriverConnectionId: ConnectionId, ScopedCredential: SaveString, ReadOnly: ReadOnly, EnvironmentId: EnvironmentId), ConnectionString);
        }

        if (Provider.IsFile)
        {
            string FilePath = FileInput.Text.Trim();
            if (!File.Exists(FilePath))
            {
                ShowValidation("Choose an existing database file.", FileInput);
                return null;
            }
            return new ConnectionRequest(new ConnectionPreferences("", 0, "", "", ConnectionTlsMode.VerifyIdentity, "",
                Provider.Engine, Name: ProfileName, ProfileId: ProfileId, FilePath: Path.GetFullPath(FilePath), ReadOnly: ReadOnly,
                EnvironmentId: EnvironmentId), "");
        }

        string Host = HostInput.Text.Trim();
        if (Host.Length == 0 || Host.Contains(','))
        {
            ShowValidation(Provider.HostOptions?.InvalidHostMessage ?? $"Enter a single {Provider.Name} host name or IP address.", HostInput);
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

        if (Provider.HostOptions?.ValidateHostAndPort(Host, Port) is { } HostError)
        {
            ShowValidation(HostError, HostInput);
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
        string CaFile = VerifyIdentity && !Provider.SupportsCertificateName ? CaInput.Text.Trim() : "";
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
        if (Remember && PasswordInput.Password.Length > WindowsCredentials.MaxSecretLength)
        {
            ShowValidation("This password is too long to save in Windows Credential Manager.", PasswordInput);
            return null;
        }
        var Preferences = new ConnectionPreferences(Host, Port, User, DatabaseInput.Text,
            VerifyIdentity || DisableTls ? ConnectionTlsMode.VerifyIdentity : ConnectionTlsMode.RequireEncryption, CaFile,
            Provider.Engine, Integrated,
            VerifyIdentity && Provider.SupportsCertificateName && CertificateNameInput.Text.Trim() is { Length: > 0 } CertificateName ? CertificateName : null,
            ProfileName, ProfileId, Remember, DisableTls: DisableTls, ScopedCredential: Remember, ReadOnly: ReadOnly, EnvironmentId: EnvironmentId);
        return new ConnectionRequest(Preferences, Integrated ? "" : PasswordInput.Password);
    }

    private ConnectionRequest? ReadRdsDataRequest(string? ProfileName, Guid? ProfileId, bool ReadOnly, string? EnvironmentId)
    {
        string ClusterArn = RdsClusterInput.Text.Trim();
        if (!RdsDataSettings.ValidClusterArn(ClusterArn))
        {
            ShowValidation("Enter a valid Aurora DB cluster ARN.", RdsClusterInput);
            return null;
        }
        string SecretArn = RdsSecretInput.Text.Trim();
        if (!RdsDataSettings.ValidSecretArn(ClusterArn, SecretArn))
        {
            ShowValidation("Enter a Secrets Manager secret ARN in the same AWS partition and region as the cluster.", RdsSecretInput);
            return null;
        }
        string Database = DatabaseInput.Text.Trim();
        if (!RdsDataSettings.ValidDatabase(Database))
        {
            ShowValidation("Enter the database name (up to 64 characters).", DatabaseInput);
            return null;
        }
        string AwsProfile = RdsProfileInput.Text.Trim();
        if (!RdsDataSettings.ValidProfile(AwsProfile))
        {
            ShowValidation("Enter a valid AWS profile name.", RdsProfileInput);
            return null;
        }
        var Settings = new RdsDataSettings(ClusterArn, SecretArn, AwsProfile.Length == 0 ? null : AwsProfile);
        return new ConnectionRequest(new ConnectionPreferences("", 0, "", Database, ConnectionTlsMode.VerifyIdentity, "",
            Provider.Engine, Name: ProfileName, ProfileId: ProfileId, RdsData: Settings, ReadOnly: ReadOnly, EnvironmentId: EnvironmentId), "");
    }

    private void ShowValidation(string Message, UIElement Input)
    {
        DisplayStatus(Message);
        Input.Focus();
    }

    internal void DisplayStatus(string Message, bool IsError = true)
    {
        ValidationText.SetResourceReference(TextBlock.ForegroundProperty, IsError ? "Danger" : "SecondaryInk");
        ValidationText.Text = Message;
        ValidationText.Visibility = Visibility.Visible;
    }
}
