using System.Text.Json;
using System.Text.Json.Serialization;
using SqlWorkbay.Core;
using SqlWorkbay.MySql;

namespace SqlWorkbay.App;

internal sealed record ConnectionPreferences(
    string Host, ushort Port, string User, string Database, MySqlTlsMode TlsMode, string CaCertificateFile,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] DatabaseEngine Engine = DatabaseEngine.MySql,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IntegratedSecurity = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CertificateHostName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ProfileId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool RememberPassword = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FilePath = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? DriverConnectionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DisableTls = false)
{
    internal static ConnectionPreferences FromConnection(MySqlConnectionOptions Options) =>
        new(Options.Host, Options.Port, Options.User, Options.Database, Options.TlsMode, Options.CaCertificateFile);

    internal string Endpoint => DriverConnectionId?.ToString("N") ?? FilePath ?? (Port == 0 ? Host : $"{Host}:{Port}");
    internal string EngineName => DatabaseProviders.NameFor(Engine);
    internal string TargetName => DriverConnectionId is not null ? Name ?? DatabaseProviders.Get(Engine).ConnectionStringTargetName :
        Name is { Length: > 0 } ? $"{Name} · {Endpoint}" : Endpoint;
    internal string ConnectionLabel(string Account) => FilePath is null && DriverConnectionId is null ? $"{Account}@{TargetName}" : TargetName;
}

internal sealed class ConnectionPreferencesFile(string Path)
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter<MySqlTlsMode>(), new JsonStringEnumConverter<DatabaseEngine>() }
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
