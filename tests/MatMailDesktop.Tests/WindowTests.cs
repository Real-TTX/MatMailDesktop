using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using MatMailDesktop.Browser;
using MatMailDesktop.Core.Business;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Tests;
using MatMailDesktop.Mail;
using MatMailDesktop.Pages;
using MatMailDesktop.Writing;
using MimeKit;

namespace MatMailDesktop.Tests;

/// <summary>The whole way through the windows without a screen. tests/local.json keeps pictures of every page (see tests/README.md).</summary>
public sealed class WindowTests
{
    private static readonly DateTime Now = new(2026, 12, 29, 10, 24, 0);
    private static readonly List<FakeBrowser> Opened = [];

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    [Theory]
    [InlineData("de"), InlineData("en")]
    public Task Mail_is_read_and_nothing_is_cut_off(string language) => Run(language, async (place, app, window) =>
    {
        await Says(window, "Angebot Relaunch", "Winterfest am 9. Januar");
        await Shot(window, "10-inbox");
        var page = Assert.IsType<MailPage>(window.Current);
        page.Choose(page.Rows.First(row => row.Newest.Subject.Contains("Relaunch")).Key);
        await Until(() => Shown.Page.Contains("Ich freue mich auf eure Rückmeldung"));
        await Shot(window, "11-conversation");
        Assert.Contains("angebot-relaunch.pdf", Shown.Page);
        Assert.False(Shown.HasScripts);
        await page.Reader.DoAsync("open", page.Reader.Messages[0].Id, 0);
        await Until(() => Shown.Page.Contains("Könnt ihr uns ein Angebot"));

        foreach (var key in new[] { MainWindow.Starred, MainWindow.Drafts, MainWindow.Sent })
        {
            window.Go(key);
            await Shot(window, "12-" + key);
        }
        window.SearchBox.Text = "winterfest";
        await Until(() => window.Where == MainWindow.Search && window.Current is MailPage { Rows.Count: 1 });
        await Shot(window, "13-search");
        window.SearchBox.Text = "gibtesnicht";
        await Says(window, language == "de" ? "Nichts gefunden" : "Nothing found");
        await Shot(window, "14-nothing");

        // The narrowest window.
        (window.Width, window.Height) = (window.MinWidth, window.MinHeight);
        window.Go(MainWindow.Inbox);
        await Until(() => window.Current is MailPage { Rows.Count: > 4 });
        page = (MailPage)window.Current!;
        page.Choose(page.Rows[0].Key);
        await Until(() => page.Reader.Messages.Count > 0);
        await Shot(window, "15-narrow");
    });

    [Theory]
    [InlineData("de"), InlineData("en")]
    public Task Settings_and_forms_open_and_nothing_is_cut_off(string language) => Run(language, async (place, app, window) =>
    {
        app.Store.Save(new Signature { Name = "Kurz", Html = "<p>Viele Grüße<br>Anna</p>" });
        app.Store.Save(new Template { Name = "Rechnung schicken", Subject = "Rechnung", Html = "<p>Anbei die Rechnung.</p>" });
        foreach (var isNarrow in new[] { false, true })
        {
            var size = isNarrow ? "-narrow" : "";
            if (isNarrow) (window.Width, window.Height) = (window.MinWidth, window.MinHeight);
            window.Go(MainWindow.Settings);
            foreach (var tab in Enum.GetValues<SettingsTab>())
            {
                Assert.IsType<SettingsPage>(window.Current).Choose(tab);
                await Shot(window, $"20-settings-{tab.ToString().ToLowerInvariant()}{size}");
            }
            window.Open(MainWindow.Settings, () => new AddAccountPage(window));
            await Shot(window, "21-add" + size);
            window.Open(MainWindow.Settings, () => new ConnectPage(window, isCloud: false, isFirst: false));
            await Shot(window, "22-connect" + size);
            window.Open(MainWindow.Settings, () => new ConnectPage(window, isCloud: true, isFirst: false));
            await Shot(window, "23-cloud" + size);
            window.Open(MainWindow.Settings, () => new ImapPage(window, app.Accounts.First(account => account.IsImap)));
            await Shot(window, "24-imap" + size);
            window.Open(MainWindow.Settings, () => new AccountPage(window, app.Accounts.First(account => account.IsServer)));
            await Shot(window, "25-server" + size);
            window.Open(MainWindow.Settings, () => new SignaturePage(window, null));
            await Shot(window, "26-signature" + size);
            window.Open(MainWindow.Settings, () => new TemplatePage(window, app.Store.Records<Template>()[0]));
            await Shot(window, "27-template" + size);
            window.Open(MainWindow.Inbox, () => new ViewPage(window, new SavedView { Query = "von:ben" }));
            await Shot(window, "28-view" + size);
            window.Press(Key.F1, KeyModifiers.None);
            Assert.IsType<ShortcutsPage>(window.Current);
            await Shot(window, "29-shortcuts" + size);
            window.Go(MainWindow.About);
            await Shot(window, "30-about" + size);
        }
    });

    [Fact]
    public Task What_is_done_in_the_list_reaches_the_server_and_can_be_undone() => Run("de", async (place, app, window) =>
    {
        await Says(window, "Winterfest am 9. Januar");
        var page = (MailPage)window.Current!;
        var mail = place.Server.Mails.Single(one => one.Message.Subject == "Winterfest am 9. Januar");
        page.Choose(page.Rows.First(row => row.Newest.Subject == mail.Message.Subject).Key);
        // Read, because it was open.
        await Until(() => mail.IsRead);
        window.Press(Key.S, KeyModifiers.None);
        await Until(() => mail.IsStarred);
        window.Press(Key.U, KeyModifiers.None);
        await Until(() => !mail.IsRead);
        window.Press(Key.E, KeyModifiers.None);
        await Until(() => mail.Folder == place.Server.FolderOf("Archive", 2));
        Assert.Equal("Archiviert", page.Said);
        await Until(() => page.Rows.All(row => row.Newest.Subject != mail.Message.Subject) && page.Chosen.Count == 1);
        await PressAsync(window, "Rückgängig");
        await Until(() => mail.Folder == place.Server.FolderOf("Inbox", 2));
        await Says(window, "Winterfest am 9. Januar");

        page.Choose(page.Rows.First(row => row.Newest.Subject == mail.Message.Subject).Key);
        await Until(() => page.Chosen is [var one] && one.Newest.Subject == mail.Message.Subject);
        window.Press(Key.Delete, KeyModifiers.None);
        await Until(() => mail.Folder == place.Server.FolderOf("Trash", 2));

        await PressAsync(window, "Ungelesen");
        await Until(() => page.Rows.Count > 0 && page.Rows.All(row => row.Unread > 0));

        // Something arrives while the window is open.
        place.Server.Put(TestPlace.Mail("Gerade eben", "Cleo Muster <cleo@example.test>", at: Now));
        await Says(window, "Gerade eben");
        window.Refresh();
        await Shot(window, "40-new");
    });

    [Fact]
    public Task Pictures_of_the_internet_and_links_ask_first() => Run("de", async (place, app, window) =>
    {
        await Says(window, "Unser Newsletter");
        var page = (MailPage)window.Current!;
        page.Choose(page.Rows.First(row => row.Newest.Subject == "Unser Newsletter").Key);
        await Until(() => Shown.Page.Contains("Neues im Januar"));
        Assert.DoesNotContain("https:", Shown.Policy);
        Assert.DoesNotContain("src=\"https://track.example.test", Shown.Page);
        Assert.DoesNotContain("<script", Shown.Page);
        Assert.Contains("Bilder laden", Shown.Page);
        await Shot(window, "41-newsletter");
        await page.Reader.DoAsync("pictures", page.Reader.Messages[0].Id, 0);
        await Until(() => Shown.Page.Contains("src=\"https://track.example.test"));
        Assert.Contains("img-src 'self' data: https:", Shown.Policy);
        Assert.False(page.Reader.Opens(new Uri("file:///C:/Windows/notepad.exe")));
        Assert.False(page.Reader.Opens(new Uri("ms-settings:")));
        Assert.False(page.Reader.Opens(new Uri(page.Reader.Place, "../other/1")));
        Assert.True(page.Reader.Opens(new Uri(page.Reader.Place, "1")));
    });

    [Fact]
    public Task An_answer_is_written_taken_back_and_sent() => Run("de", async (place, app, window) =>
    {
        app.Settings.Update(settings => settings with { UndoSeconds = 30 });
        await Says(window, "Angebot Relaunch");
        var page = (MailPage)window.Current!;
        page.Choose(page.Rows.First(row => row.Newest.Subject == "Re: Angebot Relaunch").Key);
        await Until(() => page.Reader.Last is not null);
        await PressAsync(window, "Antworten");
        await Until(() => window.Shell.Windows.Count == 1);
        var letter = window.Shell.Windows[0];
        await Shot(letter, "50-answer");
        Assert.Equal("Re: Angebot Relaunch", letter.Subject.Text);
        Assert.Contains("Viele Grüße", letter.Editor.Html);
        await Until(() => Opened[^1].Page.Length > 0);
        await Opened[^1].TypeAsync("<div>Passt, danke!</div>");
        await letter.AddAsync([("plan.txt", "text/plain", new MemoryStream("Plan"u8.ToArray()))]);
        await Shot(letter, "51-file");
        await letter.SendAsync();
        await Until(() => window.Shell.Windows.Count == 0);
        await Until(() => page.Said == "Wird gesendet …");
        Assert.Equal(0, place.Server.SentCount);
        await Shot(window, "52-sending");
        await PressAsync(window, "Rückgängig");
        await Until(() => window.Shell.Windows.Count == 1);
        letter = window.Shell.Windows[0];
        Assert.Contains("Passt, danke!", letter.Editor.Html);
        app.Settings.Update(settings => settings with { UndoSeconds = 0 });
        await letter.SendAsync();
        await Until(() => place.Server.SentCount == 1);
        var sent = place.Server.Mails.Last(mail => mail.Folder == place.Server.FolderOf("Sent"));
        Assert.Contains("Passt, danke!", sent.Message.HtmlBody);
        Assert.Single(sent.Message.Attachments);
        await Until(() => app.Store.Letters().Count == 0);
    });

    [Fact]
    public Task A_letter_that_is_closed_is_a_draft_and_goes_on() => Run("de", async (place, app, window) =>
    {
        window.Go(MainWindow.Compose);
        var letter = Assert.Single(window.Shell.Windows);
        letter.Close();
        await Until(() => window.Shell.Windows.Count == 0);
        Assert.Empty(app.Store.Letters());

        window.Go(MainWindow.Compose);
        letter = window.Shell.Windows[0];
        await letter.SendAsync();
        Assert.Equal("An wen soll die Nachricht gehen?", letter.Said);
        letter.To.Box.Text = "nur ein name";
        await letter.SendAsync();
        Assert.Contains("keine E-Mail-Adresse", letter.Said);
        await Shot(letter, "53-problem");
        letter.To.Show([]);
        letter.To.Box.Text = "ben";
        await Shot(letter, "54-people");
        letter.To.Box.Text = "Ben Muster <ben@example.test>, cleo@example.test";
        letter.To.Take();
        Assert.Equal(2, letter.To.People.Count);
        letter.Subject.Text = "Noch nicht fertig";
        letter.Close();
        await Until(() => window.Shell.Windows.Count == 0);
        await Until(() => place.Server.Mails.Any(mail => mail.IsDraft && mail.Message.Subject == "Noch nicht fertig"));
        window.Go(MainWindow.Drafts);
        await Says(window, "Noch nicht fertig");
        var page = (MailPage)window.Current!;
        page.Choose(page.Rows.First(row => row.Newest.Subject == "Noch nicht fertig").Key);
        await PressAsync(window, "Weiterschreiben");
        await Until(() => window.Shell.Windows.Count == 1);
        Assert.Equal("Noch nicht fertig", window.Shell.Windows[0].Subject.Text);
        Assert.Equal(2, window.Shell.Windows[0].To.People.Count);
    });

    [Fact]
    public Task Without_a_connection_it_is_said_and_the_letter_waits() => Run("de", async (place, app, window) =>
    {
        await Says(window, "Winterfest am 9. Januar");
        place.Server.IsAway = true;
        app.Refresh();
        await Until(() => app.Accounts.Where(account => account.IsServer).All(account => app.Status(account).State == SourceState.Away));
        var letter = window.Shell.New("ben@example.test")!;
        letter.Subject.Text = "Später";
        await letter.SendAsync();
        await Until(() => window.Shell.Windows.Count == 0);
        await Until(() => window.Nav.Model!.Find(MainWindow.Outbox) is not null);
        window.Go(MainWindow.Outbox);
        await Says(window, "Später");
        await Shot(window, "60-outbox");
        place.Server.IsAway = false;
        app.Refresh();
        await Until(() => place.Server.SentCount == 1);
        await Says(window, "Alles ist unterwegs");
    });

    [Fact]
    public async Task The_first_start_signs_in_with_the_browser()
    {
        await using var place = new TestPlace();
        using var session = new TestSession();
        Assert.True(await session.Dispatch(async () =>
        {
            Prepare("de");
            place.Server.Put(TestPlace.Mail("Willkommen", at: Now));
            place.Server.IsConfirmed = false;
            var app = place.Start();
            using var shell = new Shell(app);
            var window = new MainWindow(shell);
            window.Show();
            Assert.IsType<AddAccountPage>(window.Current);
            await Shot(window, "00-welcome");
            await PressStartingAsync(window, "MatMail-Server");
            var page = Assert.IsType<ConnectPage>(window.Current);
            string? opened = null;
            page.OpensBrowser = address => opened = address;
            page.Address.Text = "mail.example.test";
            await PressAsync(window, "Im Browser anmelden");
            await Until(() => opened is not null);
            Assert.Equal(FakeServer.Url + "/Connect?code=ABCD-1234", opened);
            await Shot(window, "01-code");
            Assert.Contains(window.GetVisualDescendants().OfType<SelectableTextBlock>(), text => text.Text == "ABCD-1234");
            place.Server.IsConfirmed = true;
            await Until(() => window.Current is MailPage);
            await Says(window, "Willkommen");

            // A mailbox straight at its provider: first where the password goes, then the password.
            window.Open(MainWindow.Settings, () => new ImapPage(window, null));
            var imap = (ImapPage)window.Current!;
            imap.Address.Text = "anna@gmail.com";
            imap.Password.Text = "geheim-1";
            Assert.False(imap.Servers.IsVisible);
            await PressAsync(window, "Weiter");
            await Until(() => imap.Servers.IsVisible);
            await Shot(window, "02-imap");
            var account = place.ImapAccount();
            imap.Put(account.Imap!, account.Smtp!, savesSent: false);
            await PressAsync(window, "Anmelden");
            await Until(() => app.Accounts.Any(one => one.IsImap));
            if (OperatingSystem.IsWindows())
            {
                var setup = Setup.SetupWindow.Create(MatDesktop.MatSetupMode.Setup, @"C:\Users\Anna\AppData\Local\Programs\MatMail", null, _ => Task.CompletedTask);
                setup.Show();
                await Shot(setup, "03-setup");
                setup.Close();
            }
            window.Close();
            await app.StopAsync();
            return true;
        }, CancellationToken.None));
    }

    [Fact]
    public Task Dialogs_fit() => Run("de", async (place, app, window) =>
    {
        await Says(window, "Winterfest am 9. Januar");
        app.AddArchive(Path.Combine(place.Root, "Archiv"), "Archiv");
        await Until(() => app.Store.Folders(app.Accounts.First(account => account.IsArchive).Id).Count > 0);
        var message = app.Store.Conversations(new MailView { Kinds = [FolderKind.Inbox] })[0].Newest;
        var dialog = new Dialogs.MoveDialog(app, [message]);
        dialog.Show();
        await Says(dialog, "Archiv");
        await Shot(dialog, "70-move");
        dialog.Close();
        Assert.Equal("a b.pdf", ReaderView.SafeName("a b.pdf"));
        Assert.Equal("_.._rechnung_exe.pdf", ReaderView.SafeName("/../rechnung\u202Eexe.pdf"));
        Assert.Equal("file", ReaderView.SafeName(".."));
        var times = ComposeWindow.LaterTimes(new DateTime(2027, 1, 3, 10, 0, 0));
        Assert.Equal(2, times.Count);
        Assert.Equal(new DateTime(2027, 1, 4, 8, 0, 0), times[1].At.LocalDateTime);
        Assert.Equal(3, ComposeWindow.LaterTimes(new DateTime(2026, 12, 29, 10, 0, 0)).Count);
    });

    // ---------------------------------------------------------------------------------------- helpers

    /// <summary>What the reader shows.</summary>
    private static FakeBrowser Shown => Opened.LastOrDefault(browser => browser.IsReader) ?? new FakeBrowser();

    private static void Fill(TestPlace place)
    {
        MimeMessage Mail(string subject, string from, string text, DateTime at, string? answers = null, string? html = null, params (string, byte[])[] files) => TestPlace.Mail(subject, from, text, answers: answers, at: at, html: html, files: files);
        var first = Mail("Angebot Relaunch", "Ben Muster <ben@example.test>", "Hallo Anna,\n\nKönnt ihr uns ein Angebot für den Relaunch machen?\n\nBen", Now.AddDays(-1));
        place.Server.Put(first, isRead: true);
        var second = Mail("Re: Angebot Relaunch", "Cleo Sommer <cleo@example.test>", "Hallo zusammen,\n\nim Anhang das Angebot. Ich freue mich auf eure Rückmeldung.\n\nCleo", Now.AddMinutes(-38), first.MessageId, null, ("angebot-relaunch.pdf", new byte[184_000]), ("zeitplan.xlsx", new byte[23_000]));
        place.Server.Put(second);
        place.Server.Put(Mail("Protokoll vom Montag", "Dora Klein <dora@example.test>", "Hier das Protokoll. Offen sind noch die Punkte 3 und 5.", Now.AddHours(-3)), isRead: true);
        place.Server.Put(Mail("Unser Newsletter", "Gartenmarkt <news@garten.example.test>", "Neues im Januar", Now.AddHours(-5), html: "<body bgcolor=\"#eef7ee\"><h2 style=\"color:#2a7\">Neues im Januar</h2><p>Saatgut ist da.</p><img src=\"https://track.example.test/p.gif\"><script>alert(1)</script></body>"));
        place.Server.Put(Mail("Rechnung 2026-1184", "Stadtwerke <rechnung@stadtwerke.example.test>", "Deine Rechnung für Dezember liegt bei.", Now.AddDays(-4), null, null, ("rechnung.pdf", new byte[91_000])), isRead: true).IsStarred = true;
        place.Server.Put(Mail("Entwurf Einladung", "Anna Beispiel <anna@example.test>", "Liebe alle,", Now.AddHours(-2)), "Drafts", isRead: true, isDraft: true);
        place.Server.Put(Mail("Danke!", "Anna Beispiel <anna@example.test>", "Das hat gut geklappt.", Now.AddDays(-2)), "Sent", isRead: true);
        place.Server.Put(Mail("Winterfest am 9. Januar", "Emil Berg <emil@verein.test>", "Wer bringt Kuchen mit? Wir treffen uns um 15 Uhr am Vereinsheim.", Now.AddHours(-1)), company: 2);
        place.Imap.Put("INBOX", Mail("Fotos vom Wochenende", "Fritz Wald <fritz@example.test>", "Die besten zwölf habe ich ausgesucht.", Now.AddDays(-1).AddHours(-4)));
    }

    private static async Task Run(string language, Func<TestPlace, MatMailApp, MainWindow, Task> walk)
    {
        await using var place = new TestPlace();
        using var session = new TestSession();
        // With a result, or nobody waits for the end of it.
        Assert.True(await session.Dispatch(async () =>
        {
            Prepare(language);
            Fill(place);
            var app = place.Start();
            await app.ConnectServerAsync(FakeServer.Url, _ => { }, default);
            await place.AddImapAsync(app);
            await Until(() => app.Accounts.All(account => app.Status(account) is { State: SourceState.Connected, LastRound: not null }));
            using var shell = new Shell(app);
            var window = new MainWindow(shell);
            window.Show();
            await walk(place, app, window);
            await shell.CloseAsync();
            window.Close();
            await app.StopAsync();
            return true;
        }, CancellationToken.None));
    }

    [ThreadStatic] private static string? _language;

    private static void Prepare(string language)
    {
        _language = language;
        Opened.Clear();
        Browsers.Make = () =>
        {
            var browser = new FakeBrowser();
            Opened.Add(browser);
            return browser;
        };
        App.UseLanguage(language);
        Words.Fixed = Now;
        if (Local.Read.Theme == "dark") Application.Current!.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
    }

    private static async Task Shot(Window window, string name)
    {
        for (var round = 0; round < 14; round++)
        {
            await Task.Delay(20);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (Local.Read.Shots is { Length: > 0 } folder) frame.Save(Path.Combine(Directory.CreateDirectory(folder).FullName, $"{_language ?? "de"}-{name}.png"));
        // What can be pressed is there as a whole, not cut off at the right.
        var cut = window.GetVisualDescendants().OfType<Button>().Where(item => item.IsEffectivelyVisible && item.TranslatePoint(new Point(item.Bounds.Width, 0), window) is { } end && end.X > window.Bounds.Width + 0.5).Select(Name).ToList();
        Assert.True(cut.Count == 0, $"{name}: cut off at the right: {string.Join(", ", cut)}");
        // Buttons whose words do not fit.
        var tight = window.GetVisualDescendants().OfType<Button>().Where(item => item.IsEffectivelyVisible && item.Classes.Count == 0).SelectMany(item => item.GetVisualDescendants().OfType<TextBlock>().Where(text => text.TextTrimming == Avalonia.Media.TextTrimming.None && text.TextWrapping == Avalonia.Media.TextWrapping.NoWrap && text.TextLayout.Width > text.Bounds.Width + 1)).Select(text => text.Text).ToList();
        Assert.True(tight.Count == 0, $"{name}: words that do not fit: {string.Join(", ", tight)}");
        Assert.Empty(window is MainWindow main ? main.Nav.Model!.Problems() : []);
        // Every picture has a drawing.
        Assert.Empty(window.GetVisualDescendants().OfType<MatDesktop.MatIcon>().Where(icon => icon.IsEffectivelyVisible && !icon.IsResolved).Select(icon => icon.Icon));
    }

    private static string? Name(Control control) => Avalonia.Automation.AutomationProperties.GetName(control) is { Length: > 0 } name ? name : control.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text).FirstOrDefault(text => text is { Length: > 0 });
    private static List<string?> Texts(Window window) => [.. window.GetVisualDescendants().OfType<TextBlock>().Where(item => item.IsEffectivelyVisible).Select(item => item.Text)];
    private static Task Says(Window window, params string[] words) => Until(() => words.All(word => Texts(window).Any(text => text?.Contains(word, StringComparison.Ordinal) == true)), () => $"missing: {string.Join(", ", words)}, there is: {string.Join(" | ", Texts(window))}");

    private static Task PressAsync(Window window, string name) => PressAsync(window, name, found => found == name);
    private static Task PressStartingAsync(Window window, string name) => PressAsync(window, name, found => found?.StartsWith(name, StringComparison.Ordinal) == true);

    private static async Task PressAsync(Window window, string name, Func<string?, bool> isIt)
    {
        List<Button> buttons = [];
        Button? button = null;
        await Until(() =>
        {
            buttons = [.. window.GetVisualDescendants().OfType<Button>().Where(item => item.IsEffectivelyVisible)];
            return (button = buttons.Find(item => isIt(Name(item)))) is not null;
        }, () => $"no button “{name}”, but {string.Join(" | ", buttons.Select(Name))}");
        button!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
    }

    private static async Task Until(Func<bool> isSo, Func<string>? why = null, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(isSo))] string what = "")
    {
        for (var round = 0; round < 250 && !isSo(); round++)
        {
            await Task.Delay(40);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        Assert.True(isSo(), why?.Invoke() ?? "Never so: " + what);
    }
}
