using SqlWorkbay.MySql;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
    private static ConnectionPreferences MySqlPreferences(MySqlConnectionOptions Options) =>
        new(Options.Host, Options.Port, Options.User, Options.Database,
            Options.TlsMode == MySqlTlsMode.VerifyIdentity ? ConnectionTlsMode.VerifyIdentity : ConnectionTlsMode.RequireEncryption,
            Options.CaCertificateFile);
}
