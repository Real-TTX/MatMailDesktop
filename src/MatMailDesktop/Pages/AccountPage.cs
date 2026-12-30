using Avalonia.Controls;
using MatDesktop;
using MatMailDesktop.Core.Models;

namespace MatMailDesktop.Pages;

/// <summary>A company of a MatMail server, or an archive on this device: its name, and the way to take it off.</summary>
internal sealed class AccountPage : Page
{
    private readonly TextBox _name = new();

    public AccountPage(MainWindow window, MailAccount account) : base(window, account.Title)
    {
        _name.Text = account.Name;
        var form = new StackPanel { Spacing = 14, Children = { Fields.Add("name", T("Name", "Name"), _name) } };
        form.Children.Add(Ui.Card(new MatFacts { LabelWidth = 120, Facts = account.IsArchive ? [new MatFact(T("Ordner", "Folder"), account.Place ?? "")] : [new MatFact("Server", account.Server!.Url), new MatFact(T("Firma", "Company"), account.Server.CompanyName), new MatFact(T("Adresse", "Address"), account.Address)] }));
        if (!account.IsArchive) form.Children.Add(Ui.Text(T("Signaturen änderst du in MatMail im Browser.", "You change signatures in MatMail in the browser."), "MatText.Muted"));
        void Back_() => window.ShowSettings(SettingsTab.Accounts);
        Frame.Body = MatPage.FormBody(form, 640);
        var more = account.IsArchive ? Ui.Button("folder-open", T("Ordner öffnen", "Open the folder"), () => Ui.OpenExternal(account.Place!)) : Ui.Button("external", T("Im Browser öffnen", "Open in the browser"), () => Ui.OpenPage(account.Server!.Url));
        var status = Core.Status(account);
        var remove = account.IsArchive ? Delete(T("Archiv entfernen", "Remove the archive"), T("Die Dateien bleiben im Ordner. MatMail zeigt sie nur nicht mehr.", "The files stay in the folder. MatMail just does not show them any more."), () => Core.RemoveAsync(account, default), Back_, T("Entfernen", "Remove"))
            : Delete(T("Konto trennen", "Disconnect the account"), ServerQuestion, () => Core.RemoveAsync(account, default), Back_, T("Trennen", "Disconnect"));
        Frame.SetFooter(MatPage.FormActions(Save(() =>
        {
            Core.Save(account with { Name = (_name.Text ?? "").Trim() });
            return Task.CompletedTask;
        }, Back_), Back(Back_), remove, status.NeedsSignIn && !account.IsArchive ? [Ui.Button("plug", T("Neu anmelden", "Sign in again"), () => window.Open(MainWindow.Settings, () => new ConnectPage(window, isCloud: false, isFirst: false, account.Server!.Url))), more] : [more]));
        if (status.Problem.Length > 0) Frame.Message.Show(status.Problem, status.NeedsSignIn ? MatInfoSeverity.Warning : MatInfoSeverity.Info);
    }

    private static string ServerQuestion => T("Alles bleibt auf dem Server. Was noch im Postausgang liegt, geht verloren.", "Everything stays on the server. What is still in the outbox is lost.");
}
