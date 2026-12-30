using System.Runtime.Versioning;
using MatMailDesktop.Core.Business;
using MatMailDesktop.Core.Infrastructure;
using MatDesktop;

namespace MatMailDesktop.Setup;

/// <summary>Install, update and remove in MatDesktop's setup window. The downloaded program is its own setup.</summary>
[SupportedOSPlatform("windows")]
internal static class SetupWindow
{
    public static MatSetupWindow Create(MatSetupMode mode, string folder, string? installed, Func<MatSetupRun, Task> work)
    {
        IReadOnlyList<MatSetupStep> steps = mode switch
        {
            MatSetupMode.Uninstall => [MatSetupStep.Uninstall(T("MatMail wird von diesem Computer entfernt. Alles auf dem Server bleibt.", "MatMail is removed from this computer. Everything on the server stays."))],
            MatSetupMode.Update => [MatSetupStep.Welcome(T("Ein laufendes MatMail wird beendet und danach wieder gestartet.", "A running MatMail is closed and started again afterwards."))],
            _ =>
            [
                MatSetupStep.Welcome(T("E-Mail in Ruhe, mit deinem Server, deinem Anbieter oder ganz lokal.", "Email, calmly: with your server, your provider or all on your own."), Ui.Text(F("Für dein Benutzerkonto, ohne Administratorrechte, nach\n{0}", "For your user account, without administrator rights, to\n{0}", folder), "MatText.Muted")),
                MatSetupStep.WithOptions(null,
                    MatSetupOption.Autostart(T("Im Infobereich, ohne Fenster. So meldet MatMail neue Nachrichten.", "Next to the clock, without a window. That way MatMail tells you about new messages.")) with { IsOn = true },
                    MatSetupOption.DesktopShortcut(T("Im Startmenü steht MatMail immer.", "MatMail is always in the Start menu.")) with { IsOn = true })
            ]
        };
        return new MatSetupWindow(new MatSetup(App.ProductName, App.Version, App.Channel, mode, steps, work)
        {
            Logo = Ui.Logo, WordMark = Ui.WordMark(), InstalledVersion = installed,
            Finish = mode == MatSetupMode.Uninstall ? MatSetupStep.Finish(T("MatMail wurde entfernt.", "MatMail was removed."), offersStart: false) : MatSetupStep.Finish(T("MatMail ist installiert. Als Nächstes richtest du dein Konto ein.", "MatMail is installed. Next you set up your account.")),
            DeleteDataText = T("Auch Konten, Einstellungen und den Postausgang löschen", "Also delete accounts, settings and the outbox"),
            DeleteDataDescription = T("Alles auf dem Server bleibt.", "Everything on the server stays.")
        });
    }

    public static void Show(Installation installation, AppPaths paths, bool isUninstall, Action done)
    {
        var installed = installation.InstalledVersion;
        MatSetupWindow window = null!;
        window = Create(isUninstall ? MatSetupMode.Uninstall : installed is null ? MatSetupMode.Setup : MatSetupMode.Update, installation.ProgramFolder, installed, run => Task.Run(() =>
        {
            void Report(string step) => run.Progress.Report(new MatSetupReport(step, MatSetupStepState.Done));
            if (isUninstall) installation.Remove(run.DeleteData ? new MatMailApp(paths, App.Version) : null, Report);
            else installation.Install(Environment.ProcessPath!, installed is null ? new InstallChoices(run.Options.GetValueOrDefault("shortcut"), run.Options.GetValueOrDefault("autostart")) : new InstallChoices(), Report);
        }));
        var isDone = false;
        void End()
        {
            if (isDone) return;
            isDone = true;
            if (window.StartNow) installation.StartInstalled();
            done();
        }
        window.Finished += (_, _) => End();
        window.Closed += (_, _) => End();
        window.Show();
        window.Activate();
    }
}
