using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using MatDesktop;
using MatMailDesktop.Core.Cloud;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Sources;

namespace MatMailDesktop.Pages;

/// <summary>Where does the mail come from? The first thing one sees, and later the way to one more account.</summary>
internal sealed class AddAccountPage : Page
{
    private readonly bool _isFirst;

    public AddAccountPage(MainWindow window, bool isFirst = false) : base(window, isFirst ? T("Willkommen bei MatMail", "Welcome to MatMail") : T("Konto hinzufügen", "Add an account"), T("Woher kommen deine E-Mails?", "Where does your mail come from?"))
    {
        _isFirst = isFirst;
        void To(Func<WindowPage> page) => window.Open(isFirst ? MainWindow.Inbox : MainWindow.Settings, page);
        var ways = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                Way("server", T("MatMail-Server", "MatMail server"), T("Anmeldung im Browser. Alle Firmen deines Kontos sind dabei.", "You sign in in the browser. All companies of your account come along."), () => To(() => new ConnectPage(window, isCloud: false, isFirst))),
                Way("mail", T("Postfach bei einem Anbieter", "Mailbox at a provider"), T("Gmail, GMX, iCloud, eigene Domain und andere, direkt per IMAP.", "Gmail, GMX, iCloud, your own domain and others, straight by IMAP."), () => To(() => new ImapPage(window, null, isFirst))),
                Way("hard-drive", T("Auf diesem Gerät", "On this device"), T("Ein Archiv aus Dateien in einem Ordner, ohne Server.", "An archive of files in a folder, without a server."), () => _ = AddArchiveAsync())
            }
        };
        if (!Core.Cloud.IsConnected) ways.Children.Add(Way("cloud", "MatCloud", T("Holt deine Konten, Signaturen und Vorlagen von anderen Geräten.", "Brings your accounts, signatures and templates from other devices."), () => To(() => new ConnectPage(window, isCloud: true, isFirst))));
        Frame.Body = MatPage.FormBody(ways, 680);
        if (!isFirst) Frame.SetFooter(new MatActionBar { Children = { Back(() => window.ShowSettings(SettingsTab.Accounts)) } });
    }

    private static Button Way(string icon, string title, string text, Action open)
    {
        var row = Ui.Row(Ui.Glyph(icon, "Mat.AccentText", 24), title, text, Ui.Glyph("chevron-right", "Mat.TextFaint", 18), wraps: true);
        var button = new Button { Content = row, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Height = double.NaN, Padding = new Thickness(20, 10) }.Named($"{title}. {text}");
        button.Click += (_, _) => open();
        return button;
    }

    private async Task AddArchiveAsync()
    {
        if (await Window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = T("Ordner für das Archiv", "Folder for the archive") }) is not [var folder] || folder.TryGetLocalPath() is not { } path) return;
        await TryAsync(async () =>
        {
            await Task.Run(() => Core.AddArchive(path, folder.Name));
            Window.Go(MainWindow.Inbox);
        });
    }

    public override void Refresh()
    {
        // Another way brought one (the cloud, a sign-in left by MatLauncher).
        if (_isFirst && Core.Accounts.Count > 0) Window.Go(MainWindow.Inbox);
    }
}

/// <summary>The sign-in in the browser, at a MatMail server or at MatCloud: an address, then a code to compare.</summary>
internal sealed class ConnectPage : Page
{
    private readonly bool _isCloud;
    private readonly Action _back;
    private readonly TextBox _address;
    private readonly ContentControl _host = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private CancellationTokenSource? _waiting;

    public ConnectPage(MainWindow window, bool isCloud, bool isFirst, string? address = null)
        : base(window, isCloud ? T("Mit MatCloud verbinden", "Connect to MatCloud") : T("MatMail-Server verbinden", "Connect a MatMail server"), isCloud ? T("Deine E-Mails und Passwörter bleiben auf diesem Computer.", "Your mail and passwords stay on this computer.") : null)
    {
        _isCloud = isCloud;
        _back = isFirst ? () => window.Go(MainWindow.Inbox) : () => window.ShowSettings(SettingsTab.Accounts);
        _address = new TextBox { Text = address ?? (isCloud ? CloudSync.DefaultAddress : ""), Watermark = isCloud ? "https://matcloud.info" : "https://mail.example.com" };
        _host.Content = Fields.Add("address", T("Server", "Server"), _address);
        Frame.Body = MatPage.FormBody(_host, 520);
        ShowForm();
        AttachedToVisualTree += (_, _) => _address.Focus();
    }

    /// <summary>For tests: what is opened in the browser.</summary>
    internal Action<string> OpensBrowser { get; set; } = Ui.OpenPage;
    internal TextBox Address => _address;

    private void ShowForm() => Frame.SetFooter(MatPage.FormActions(Save(ConnectAsync, () => { }, T("Im Browser anmelden", "Sign in in the browser"), "external"), Back(_back)));

    internal async Task ConnectAsync()
    {
        var address = (_address.Text ?? "").Trim();
        if (address.Length == 0) throw new FormException("address", T("Gib die Adresse ein, unter der du MatMail im Browser öffnest.", "Enter the address at which you open MatMail in the browser."));
        _waiting = CancellationTokenSource.CreateLinkedTokenSource(Left);
        var form = _host.Content;
        try
        {
            void Show(DeviceStart start) => Ui.Post(() => ShowCode(start));
            if (_isCloud) await Core.Cloud.ConnectAsync(address, Show, _waiting.Token);
            else await Core.ConnectServerAsync(address, Show, _waiting.Token);
            if (_isCloud && Core.Accounts.Count > 0) Window.ShowSettings(SettingsTab.Accounts);
            else Window.Go(MainWindow.Inbox);
        }
        catch (Exception exception) when (exception is SourceException { Trouble: not Trouble.Refused } or ArgumentException or FormatException or HttpRequestException)
        {
            throw new FormException("address", WordsOf(exception) ?? "");
        }
        finally
        {
            if (!Left.IsCancellationRequested)
            {
                _host.Content = form;
                ShowForm();
            }
            _waiting.Dispose();
            _waiting = null;
        }
    }

    private void ShowCode(DeviceStart start)
    {
        if (Left.IsCancellationRequested || _waiting is null) return;
        // Only a page: what a server names could be anything.
        if (!Ui.IsPage(start.VerificationUrl)) { _waiting.Cancel(); return; }
        var code = new SelectableTextBlock { Text = start.UserCode, FontWeight = Avalonia.Media.FontWeight.SemiBold, LetterSpacing = 3 }.Use(TextBlock.FontSizeProperty, "Mat.FontSize3xl").Use(TextBlock.FontFamilyProperty, "Mat.Mono");
        _host.Content = Ui.Card(new StackPanel
        {
            Spacing = 14,
            Children = { Ui.Text(T("Vergleiche diesen Code im Browser und bestätige dort.", "Compare this code in the browser and confirm there.")), code, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { new MatSpinner { Width = 18, Height = 18 }, Ui.Text(T("Wartet auf dich …", "Waiting for you …"), "MatText.Muted") } } }
        }, 24);
        Frame.SetFooter(new MatActionBar { Children = { Ui.Button("external", T("Browser noch einmal öffnen", "Open the browser again"), () => OpensBrowser(start.VerificationUrl)), Ui.Button("x", T("Abbrechen", "Cancel"), () => _waiting?.Cancel()) } });
        OpensBrowser(start.VerificationUrl);
    }
}
