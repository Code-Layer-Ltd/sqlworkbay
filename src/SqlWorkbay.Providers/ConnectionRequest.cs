using System.Text.Json.Serialization;
using SqlWorkbay.Core;

namespace SqlWorkbay.Providers;

internal enum ConnectionTlsMode { VerifyIdentity, RequireEncryption }

internal sealed record ConnectionPreferences(
    string Host, ushort Port, string User, string Database, ConnectionTlsMode TlsMode, string CaCertificateFile,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] DatabaseEngine Engine = DatabaseProviders.DefaultEngine,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IntegratedSecurity = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CertificateHostName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ProfileId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool RememberPassword = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FilePath = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? DriverConnectionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DisableTls = false)
{
    internal string Endpoint => DriverConnectionId?.ToString("N") ?? FilePath ?? (Port == 0 ? Host : $"{Host}:{Port}");
    internal string EngineName => DatabaseProviders.NameFor(Engine);
    internal string TargetName => DriverConnectionId is not null ? Name ?? DatabaseProviders.Get(Engine).ConnectionStringTargetName :
        Name is { Length: > 0 } ? $"{Name} · {Endpoint}" : Endpoint;
    internal string ConnectionLabel(string Account) => FilePath is null && DriverConnectionId is null ? $"{Account}@{TargetName}" : TargetName;
}

internal sealed record ConnectionRequest(ConnectionPreferences Preferences, string Secret)
{
    public override string ToString() => $"Connection request for {Preferences.EngineName}";
}
