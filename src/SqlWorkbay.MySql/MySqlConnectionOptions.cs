namespace SqlWorkbay.MySql;

public sealed class MySqlConnectionOptions(string HostArgument, ushort PortArgument, string UserArgument, string PasswordArgument)
{
    public string Host { get; } = HostArgument;
    public ushort Port { get; } = PortArgument;
    public string User { get; } = UserArgument;
    public string Password { get; } = PasswordArgument;
    public string Database { get; init; } = "";
    public string CaCertificateFile { get; init; } = "";
    public MySqlTlsMode TlsMode { get; init; } = MySqlTlsMode.VerifyIdentity;
    internal bool ReadOnly { get; init; }
}

public enum MySqlTlsMode
{
    VerifyIdentity,
    RequireEncryption
}
