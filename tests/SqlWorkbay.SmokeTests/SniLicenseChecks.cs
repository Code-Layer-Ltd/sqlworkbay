using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using SqlWorkbay.App;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
    private static void CheckSniLicense(string FixtureDirectory)
    {
        string AppFolder = Path.Combine(FixtureDirectory, "sni-app");
        string UserFolder = Path.Combine(FixtureDirectory, "sni-user");
        string LicenseFolder = Directory.CreateDirectory(Path.Combine(AppFolder, "licenses")).FullName;
        string TermsPath = Path.Combine(LicenseFolder, "Microsoft.Data.SqlClient.SNI.runtime.txt");
        const string Terms = "SNI license fixture";
        File.WriteAllText(TermsPath, Terms);

        var License = SniLicense.Load(AppFolder, UserFolder);
        Program.Check(!License.IsAccepted, "A new Windows user should have no recorded SNI license acceptance.");
        Program.Check(!RespondToSniLicense(Terms, "DeclineButton") && !License.IsAccepted,
            "Declining the SNI license must leave it unaccepted.");
        Program.Check(RespondToSniLicense(Terms, "AcceptButton"), "The Accept button must confirm the displayed terms.");
        License.Accept();
        Program.Check(SniLicense.Load(AppFolder, UserFolder).IsAccepted &&
            !SniLicense.Load(AppFolder, UserFolder + "-other").IsAccepted,
            "Acceptance must survive a relaunch and apply only to the same user's data folder.");

        File.WriteAllText(TermsPath, Terms + " (updated)");
        Program.Check(!SniLicense.Load(AppFolder, UserFolder).IsAccepted, "Changed license terms must require fresh acceptance.");
        Console.WriteLine("PASS first-launch SNI dialog and per-user acceptance of the displayed terms");
    }

    private static bool RespondToSniLicense(string Terms, string ButtonName)
    {
        var Dialog = new SniLicenseDialog(Terms);
        var TermsBox = Find<TextBox>(Dialog, "LicenseTerms");
        Program.Check(TermsBox.Text == Terms && TermsBox.IsReadOnly, "The dialog must show the bundled license text.");
        var ButtonValue = Find<Button>(Dialog, ButtonName);
        Dialog.Loaded += (_, _) =>
        {
            var Invoke = (IInvokeProvider)new ButtonAutomationPeer(ButtonValue).GetPattern(PatternInterface.Invoke);
            Invoke.Invoke();
        };
        return Dialog.ShowDialog() == true;
    }
}
