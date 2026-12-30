using Avalonia;
using Avalonia.Controls;
using MatDesktop;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Sources;
using MatMailDesktop.Dialogs;

namespace MatMailDesktop.Pages;

/// <summary>A mailbox straight at its provider. A new one needs address and password; its servers are looked for and shown before the password goes anywhere.</summary>
internal sealed class ImapPage : Page
{
    private static readonly string[] Kinds = [Security.Tls, Security.StartTls, Security.None];
    private readonly MailAccount? _known;
    private readonly bool _isFirst;
    private readonly TextBox _address = new(), _password = new() { PasswordChar = '●' }, _name = new(), _sender = new();
    private readonly TextBox _imapHost = new(), _imapPort = new(), _imapUser = new(), _smtpHost = new(), _smtpPort = new(), _smtpUser = new(), _smtpPassword = new() { PasswordChar = '●' };
    private readonly ComboBox _imapKind = Choice(), _smtpKind = Choice();
    private readonly ToggleSwitch _savesSent = new();
    private readonly StackPanel _servers = new() { Spacing = 14 };
    private readonly TextBlock _hint = Ui.Text("", "MatText.Muted");
    private readonly Dictionary<FolderKind, ComboBox> _folders = [];
    private string? _provider;
    private string _found = "";
    private List<string> _certificates;

    public ImapPage(MainWindow window, MailAccount? known, bool isFirst = false) : base(window, known?.Title ?? T("Postfach hinzufügen", "Add a mailbox"), known is null ? null : known.Address)
    {
        (_known, _isFirst) = (known, isFirst);
        var secret = known is null ? null : Core.SecretFor(known);
        _certificates = [.. secret?.Certificates ?? []];
        var form = new StackPanel { Spacing = 14 };
        form.Children.Add(Fields.Add("address", T("E-Mail-Adresse", "Email address"), _address));
        var password = Fields.Add("password", T("Passwort", "Password"), _password, known is not null && secret is not null ? T("Leer lassen, um es zu behalten.", "Leave empty to keep it.") : null);
        form.Children.Add(password);
        form.Children.Add(MatFormFields.Pair(Fields.Add("sender", T("Dein Name", "Your name"), _sender), Fields.Add("name", T("Name des Kontos", "Name of the account"), _name)));
        form.Children.Add(_hint);

        _servers.Children.Add(MatFormFields.Section(T("Empfang (IMAP)", "Incoming (IMAP)")));
        _servers.Children.Add(Line("imapHost", _imapHost, "imapPort", _imapPort, _imapKind));
        _servers.Children.Add(Fields.Add("imapUser", T("Benutzername", "User name"), _imapUser));
        _servers.Children.Add(MatFormFields.Section(T("Versand (SMTP)", "Outgoing (SMTP)")));
        _servers.Children.Add(Line("smtpHost", _smtpHost, "smtpPort", _smtpPort, _smtpKind));
        _servers.Children.Add(MatFormFields.Pair(Fields.Add("smtpUser", T("Benutzername", "User name"), _smtpUser), Fields.Add("smtpPassword", T("Eigenes Passwort", "Own password"), _smtpPassword, T("Nur wenn es ein anderes ist.", "Only if it is another one."))));
        _servers.Children.Add(MatFormFields.SwitchRow(T("Der Anbieter legt Gesendetes selbst ab", "The provider files sent mail itself"), T("So ist es zum Beispiel bei Gmail.", "Gmail does it, for example."), _savesSent, isLast: true));
        form.Children.Add(_servers);

        if (known is not null)
        {
            var folders = Core.Store.Folders(known.Id).Where(folder => folder.CanSelect).ToList();
            if (folders.Count > 0) form.Children.Add(MatFormFields.Section(T("Ordner", "Folders")));
            foreach (var (kind, title, chosen) in new[] { (FolderKind.Sent, T("Gesendet", "Sent"), known.Folders?.Sent), (FolderKind.Drafts, T("Entwürfe", "Drafts"), known.Folders?.Drafts), (FolderKind.Archive, T("Archiv", "Archive"), known.Folders?.Archive), (FolderKind.Trash, T("Papierkorb", "Trash"), known.Folders?.Trash), (FolderKind.Junk, "Spam", known.Folders?.Junk) })
            {
                if (folders.Count == 0) break;
                var box = new ComboBox { MinWidth = 260, ItemsSource = new[] { T("Automatisch", "Automatic") }.Concat(folders.Select(folder => folder.Path)).ToList(), SelectedIndex = chosen is null ? 0 : folders.FindIndex(folder => folder.Remote == chosen) + 1, Tag = folders };
                box.Named(title);
                _folders[kind] = box;
                form.Children.Add(MatFormFields.Row(title, null, box));
            }
            (_address.Text, _name.Text, _sender.Text, _provider) = (known.Address, known.Name, known.SenderName, known.Provider);
            Put(known.Imap!, known.Smtp ?? new Endpoint { Port = 587, Security = Security.StartTls }, known.ServerSavesSent);
            _found = known.Address;
        }
        else _servers.IsVisible = _hint.IsVisible = false;

        Frame.Body = MatPage.FormBody(form, 640);
        Action back = isFirst ? () => window.Go(MainWindow.Inbox) : () => window.ShowSettings(SettingsTab.Accounts);
        Frame.SetFooter(MatPage.FormActions(Save(SaveAsync, () => { }, known is null ? T("Weiter", "Continue") : null), Back(back), known is null ? null : Delete(T("Konto entfernen", "Remove the account"), RemoveQuestion, () => Core.RemoveAsync(known, default), back, T("Entfernen", "Remove"))));
        if (known is not null && Core.Status(known) is { Problem.Length: > 0 } status) Frame.Message.Show(status.Problem, status.NeedsSignIn ? MatInfoSeverity.Warning : MatInfoSeverity.Info);
    }

    internal static string RemoveQuestion => T("Die E-Mails bleiben beim Anbieter. Von diesem Computer verschwinden sie, auch was noch im Postausgang liegt.", "The mail stays at the provider. It disappears from this computer, also what is still in the outbox.");

    // For tests.
    internal TextBox Address => _address;
    internal TextBox Password => _password;
    internal StackPanel Servers => _servers;
    internal void Put(Endpoint imap, Endpoint smtp, bool savesSent)
    {
        (_imapHost.Text, _imapPort.Text, _imapUser.Text, _imapKind.SelectedIndex) = (imap.Host, Number(imap.Port), imap.User, Math.Max(0, Array.IndexOf(Kinds, imap.Security)));
        (_smtpHost.Text, _smtpPort.Text, _smtpUser.Text, _smtpKind.SelectedIndex) = (smtp.Host, Number(smtp.Port), smtp.User, Math.Max(0, Array.IndexOf(Kinds, smtp.Security)));
        _savesSent.IsChecked = savesSent;
    }

    private static string Number(int port) => port.ToString(System.Globalization.CultureInfo.InvariantCulture);
    private static ComboBox Choice() => new() { MinWidth = 150, ItemsSource = new[] { "TLS", "STARTTLS", T("Keine", "None") }, SelectedIndex = 0 };

    private Grid Line(string hostKey, TextBox host, string portKey, TextBox port, ComboBox kind)
    {
        var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,16,100,16,Auto") };
        var fields = new Control[] { Fields.Add(hostKey, "Server", host), Fields.Add(portKey, "Port", port), Fields.Add(hostKey + "Kind", T("Verschlüsselung", "Encryption"), kind) };
        for (var i = 0; i < fields.Length; i++)
        {
            fields[i].VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top;
            Grid.SetColumn(fields[i], i * 2);
            line.Children.Add(fields[i]);
        }
        return line;
    }

    internal async Task SaveAsync()
    {
        var address = (_address.Text ?? "").Trim();
        if (!Writing.PeopleField.IsAddress(address)) throw new FormException("address", T("Das ist keine E-Mail-Adresse.", "This is not an email address."));
        // Another address: its servers first. The person sees where the password goes before it does.
        if (_found != address)
        {
            var found = await AutoConfig.DiscoverAsync(address, Left);
            Put(new Endpoint { Host = found.Imap.Host, Port = found.Imap.Port, Security = found.Imap.Security, User = found.ImapUser }, new Endpoint { Host = found.Smtp.Host, Port = found.Smtp.Port, Security = found.Smtp.Security, User = found.SmtpUser }, found.ServerSavesSent);
            (_found, _provider) = (address, found.ProviderName);
            _servers.IsVisible = true;
            _hint.Text = found.Hint ?? F("Gefunden: {0}. Mit „Anmelden“ geht dein Passwort an diese Server.", "Found: {0}. “Sign in” sends your password to these servers.", found.ProviderName ?? found.Imap.Host);
            _hint.IsVisible = true;
            if (Frame.GetLogicalDescendantsOf<Button>().FirstOrDefault(button => button.IsDefault) is { Content: MatIconLabel label } next)
            {
                label.Text = T("Anmelden", "Sign in");
                next.Named(label.Text);
            }
            return;
        }
        var old = _known is null ? null : Core.SecretFor(_known);
        var password = _password.Text is { Length: > 0 } typed ? typed : old?.Imap ?? throw new FormException("password", T("Gib dein Passwort ein.", "Enter your password."));
        var imap = Place("imap", _imapHost, _imapPort, _imapUser, _imapKind, address);
        var smtp = Place("smtp", _smtpHost, _smtpPort, _smtpUser, _smtpKind, address);
        var own = _smtpPassword.Text is { Length: > 0 } other ? other : old?.Smtp;
        // A saved password goes only to the servers it was typed for.
        if (_known is not null && old is not null && _password.Text is not { Length: > 0 } && (!imap.Host.Equals(_known.Imap!.Host, StringComparison.OrdinalIgnoreCase) || !smtp.Host.Equals(_known.Smtp?.Host ?? "", StringComparison.OrdinalIgnoreCase)))
            throw new FormException("password", T("Der Server ist ein anderer. Gib dein Passwort noch einmal ein.", "The server is another one. Enter your password again."));
        string? Chosen(FolderKind kind, string? before) => !_folders.TryGetValue(kind, out var box) ? before : box.SelectedIndex < 1 ? null : ((List<Folder>)box.Tag!)[box.SelectedIndex - 1].Remote;
        var account = (_known ?? new MailAccount { Id = MailAccount.IdOfImap(imap.Host, imap.User), Order = Core.Accounts.Count }) with
        {
            Address = address, Name = (_name.Text ?? "").Trim(), SenderName = (_sender.Text ?? "").Trim(), Imap = imap with { More = _known?.Imap?.More }, Smtp = smtp with { SameLogin = own is null, More = _known?.Smtp?.More }, Provider = _provider, ServerSavesSent = _savesSent.IsChecked == true,
            Folders = _known is null ? null : new FolderChoice { Sent = Chosen(FolderKind.Sent, _known.Folders?.Sent), Drafts = Chosen(FolderKind.Drafts, _known.Folders?.Drafts), Archive = Chosen(FolderKind.Archive, _known.Folders?.Archive), Trash = Chosen(FolderKind.Trash, _known.Folders?.Trash), Junk = Chosen(FolderKind.Junk, _known.Folders?.Junk) }
        };
        while (true)
            try
            {
                await Core.SaveImapAsync(account, new ImapSecret(password, own, _certificates.Count > 0 ? _certificates : null), Left);
                break;
            }
            catch (SourceException exception) when (exception.Certificate is { } certificate && !_certificates.Contains(ImapLink.Accepted(certificate)))
            {
                var words = $"{F("Der Server {0} weist sich mit einem Zertifikat aus, dem dieser Computer nicht traut.", "The server {0} shows a certificate this computer does not trust.", certificate.Host)} {certificate.Problem}\n\n{certificate.Subject}\nSHA-256: {string.Join(' ', certificate.Sha256.Chunk(4).Select(four => new string(four)))}\n\n{T("Vertraue ihm nur, wenn es dein eigener Server ist.", "Trust it only if it is your own server.")}";
                if (!await ConfirmDialog.AskAsync(Window, T("Diesem Zertifikat vertrauen?", "Trust this certificate?"), words, T("Vertrauen", "Trust"), isDestructive: true)) throw;
                _certificates.Add(ImapLink.Accepted(certificate));
            }
            catch (SourceException exception) when (exception.Trouble == Trouble.SignedOut) { throw new FormException("password", exception.Message); }
        if (_isFirst || _known is null) Window.Go(MainWindow.Inbox);
        else Window.ShowSettings(SettingsTab.Accounts);
    }

    private static Endpoint Place(string key, TextBox host, TextBox port, TextBox user, ComboBox kind, string address)
    {
        var name = (host.Text ?? "").Trim();
        if (Uri.CheckHostName(name) == UriHostNameType.Unknown) throw new FormException(key + "Host", T("Gib den Namen des Servers ein.", "Enter the name of the server."));
        if (!int.TryParse(port.Text, out var number) || number is < 1 or > 65535) throw new FormException(key + "Port", T("Zwischen 1 und 65535.", "Between 1 and 65535."));
        var place = new Endpoint { Host = name, Port = number, User = user.Text?.Trim() is { Length: > 0 } some ? some : address, Security = Kinds[Math.Max(0, kind.SelectedIndex)] };
        return place.IsAllowed ? place : throw new FormException(key + "Host", T("Ohne Verschlüsselung geht es nur auf diesem Computer.", "Without encryption it only works on this computer."));
    }
}
