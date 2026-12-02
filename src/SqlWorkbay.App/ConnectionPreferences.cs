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
    internal static ConnectionPreferences FromConnection(MySqlConnectionOptions options) =>
        new(options.Host, options.Port, options.User, options.Database, options.TlsMode, options.CaCertificateFile);

    internal string Endpoint => DriverConnectionId?.ToString("N") ?? FilePath ?? (Port == 0 ? Host : $"{Host}:{Port}");
    internal string EngineName => DatabaseProviders.NameFor(Engine);
    internal string TargetName => DriverConnectionId is not null ? Name ?? "Driver connection" :
        Name is { Length: > 0 } ? $"{Name} · {Endpoint}" : Endpoint;
    internal string ConnectionLabel(string account) => FilePath is null && DriverConnectionId is null ? $"{account}@{TargetName}" : TargetName;
}

internal sealed class ConnectionPreferencesFile(string path)
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter<MySqlTlsMode>(), new JsonStringEnumConverter<DatabaseEngine>() }
    };

    private readonly LocalJsonFile<ConnectionPreferences> _file = new(path, JsonOptions);

    internal ConnectionPreferences? Load()
    {
        var settings = _file.Load();
        if (settings is null)
        {
            return null;
        }
        if (!IsValid(settings))
        {
            throw new JsonException("The connection settings file is incomplete or invalid.");
        }

        return settings with { Database = settings.Database ?? "", CaCertificateFile = settings.CaCertificateFile ?? "" };
    }

    internal static bool IsValid(ConnectionPreferences settings)
    {
        if (!DatabaseProviders.TryGet(settings.Engine, out var provider) || !Enum.IsDefined(settings.TlsMode) ||
            settings.DisableTls && !provider.AllowsDisabledTls)
        {
            return false;
        }
        if (provider.UsesConnectionString)
        {
            return settings.DriverConnectionId is { } id && id != Guid.Empty && settings.FilePath is null;
        }
        return settings.DriverConnectionId is null && (provider.IsFile
            ? !string.IsNullOrWhiteSpace(settings.FilePath)
            : settings.FilePath is null && !string.IsNullOrWhiteSpace(settings.Host) &&
                (provider.DefaultPort == 0 || settings.Port > 0) &&
                (provider.WindowsAuthentication && settings.IntegratedSecurity || !string.IsNullOrWhiteSpace(settings.User)));
    }

    internal Task SaveAsync(ConnectionPreferences settings, CancellationToken cancellationToken) =>
        _file.SaveAsync(settings, cancellationToken);
}
