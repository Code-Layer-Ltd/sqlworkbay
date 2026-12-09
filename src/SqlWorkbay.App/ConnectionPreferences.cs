using System.Text.Json;
using System.Text.Json.Serialization;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal sealed class ConnectionPreferencesFile(string Path)
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter<ConnectionTlsMode>(), new JsonStringEnumConverter<DatabaseEngine>() }
    };

    private readonly LocalJsonFile<ConnectionPreferences> File = new(Path, JsonOptions);

    internal ConnectionPreferences? Load()
    {
        var Settings = File.Load();
        if (Settings is null)
        {
            return null;
        }
        if (!IsValid(Settings))
        {
            throw new JsonException("The connection settings file is incomplete or invalid.");
        }

        return Settings with { Database = Settings.Database ?? "", CaCertificateFile = Settings.CaCertificateFile ?? "" };
    }

    internal static bool IsValid(ConnectionPreferences Settings)
    {
        if (!DatabaseProviders.TryGet(Settings.Engine, out var Provider) || !Enum.IsDefined(Settings.TlsMode) ||
            (Settings.DisableTls && !Provider.AllowsDisabledTls))
        {
            return false;
        }
        if (Provider.UsesRdsData)
        {
            return Settings.DriverConnectionId is null && Settings.FilePath is null &&
                Settings.RdsData?.IsValid(Settings.Database) == true;
        }
        if (Settings.RdsData is not null)
        {
            return false;
        }
        if (Provider.UsesConnectionString)
        {
            return Settings.DriverConnectionId is { } Id && Id != Guid.Empty && Settings.FilePath is null;
        }
        return Settings.DriverConnectionId is null && (Provider.IsFile
            ? !string.IsNullOrWhiteSpace(Settings.FilePath)
            : Settings.FilePath is null && !string.IsNullOrWhiteSpace(Settings.Host) &&
                (Provider.DefaultPort == 0 || Settings.Port > 0) &&
                ((Provider.WindowsAuthentication && Settings.IntegratedSecurity) || !string.IsNullOrWhiteSpace(Settings.User)));
    }

    internal Task SaveAsync(ConnectionPreferences Settings, CancellationToken Token) =>
        File.SaveAsync(Settings, Token);
}

internal static class ConnectionPreferencePresentation
{
    extension(ConnectionPreferences Preferences)
    {
        internal string QueryTargetFingerprint => WindowsCredentials.TargetFingerprint(Preferences) +
            (Preferences.ReadOnly ? "/read-only" : "");

        internal string TargetName => Preferences.DriverConnectionId is not null
            ? Preferences.Name ?? DatabaseProviders.Get(Preferences.Engine).ConnectionStringTargetName
            : Preferences.Name is { Length: > 0 } ? $"{Preferences.Name} · {Preferences.Endpoint}" : Preferences.Endpoint;

        internal string ConnectionLabel(string Account) => Preferences.RdsData is { } Aws
            ? $"{Aws.AwsProfile ?? "AWS credentials"}@{Preferences.TargetName}/{Preferences.Database}"
            : Preferences.FilePath is null && Preferences.DriverConnectionId is null
                ? $"{Account}@{Preferences.TargetName}" : Preferences.TargetName;
    }
}
