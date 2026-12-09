using System.Text.Json.Serialization;
using SqlWorkbay.Core;

namespace SqlWorkbay.Providers;

internal enum ConnectionTlsMode { VerifyIdentity, RequireEncryption }

internal sealed record ConnectionPreferences(
    string Host, ushort Port, string User, string Database, ConnectionTlsMode TlsMode, string CaCertificateFile,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] DatabaseEngine Engine = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IntegratedSecurity = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CertificateHostName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ProfileId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool RememberPassword = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FilePath = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? DriverConnectionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DisableTls = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ScopedCredential = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RdsDataSettings? RdsData = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ReadOnly = false,
    [property: JsonPropertyName("environment"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EnvironmentId = null)
{
    internal string Endpoint => RdsData?.ClusterArn ?? DriverConnectionId?.ToString("N") ?? FilePath ?? (Port == 0 ? Host : $"{Host}:{Port}");
}

internal sealed record ConnectionRequest(ConnectionPreferences Preferences, string Secret)
{
    public override string ToString() => $"Connection request for {Preferences.Engine}";
}
