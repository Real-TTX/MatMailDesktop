using Avalonia;
using Avalonia.Controls;
using MatMailDesktop.Core.Business;
using MatMailDesktop.Core.Cloud;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Dialogs;
using MatDesktop;

namespace MatMailDesktop.Pages;

internal enum SettingsTab { General, Accounts, Writing, Notifications, Updates, Advanced }

/// <summary>Everything here is in force at once.</summary>
internal sealed class SettingsPage : Page
{
    private static readonly string[] Themes = ["", "light", "dark"];
    private readonly TabControl _tabs = new();
    private readonly StackPanel _accounts = new(), _writing = new();
    private readonly TextBlock _checked = Ui.Text("");
    private readonly Button _check, _install;
    private string? _shown;
    private bool _isInstalling;

    public SettingsPage(MainWindow window) : base(window, T("Einstellungen", "Settings"), T("Die Einstellungen dieses Computers.", "The settings of this computer."))
    {
        var settings = window.Core.Settings.Read();
        var theme = new ComboBox { MinWidth = 220, ItemsSource = new[] { T("Wie das System", "Like the system"), T("Hell", "Light"), T("Dunkel", "Dark") }, SelectedIndex = Math.Max(0, Array.IndexOf(Themes, settings.Theme)) }.Named(T("Erscheinungsbild", "Appearance"));
        theme.SelectionChanged += (_, _) =>
        {
            var chosen = Themes[Math.Max(0, theme.SelectedIndex)];
            window.Core.Settings.Update(item => item with { Theme = chosen });
            App.UseTheme(chosen);
        };
        var language = new MatLanguageRow();
        language.Show(settings.Language.Length > 0 ? settings.Language : null);
        language.LanguageChanged += (_, value) => window.Core.Settings.Update(item => item with { Language = value ?? "" });
        language.RestartRequested += (_, _) => { if (MatRestart.Start()) (Application.Current as App)?.Quit(); };
        List<Control> general = [new MatSettingRow { Title = T("Erscheinungsbild", "Appearance"), Content = theme }, language];
        if (App.StartsWithComputer is { } autostart)
        {
            var start = new ToggleSwitch { IsChecked = autostart.IsOn };
            start.IsCheckedChanged += (_, _) => _ = TryAsync(() => { autostart.Set(start.IsChecked == true); return Task.CompletedTask; });
            general.Add(MatFormFields.SwitchRow(T("Bei der Anmeldung starten", "Start at sign-in"), T("Nur so meldet MatMail neue Nachrichten.", "Only then MatMail tells you about new messages."), start));
        }
        var reads = new ToggleSwitch { IsChecked = settings.MarksRead };
        reads.IsCheckedChanged += (_, _) => window.Core.Settings.Update(item => item with { MarksRead = reads.IsChecked == true });
        general.Add(MatFormFields.SwitchRow(T("Geöffnete Nachrichten als gelesen markieren", "Mark opened messages as read"), null, reads));
        int[] days = [30, 90, 365, 3650];
        var kept = new ComboBox { MinWidth = 220, ItemsSource = new[] { T("30 Tage", "30 days"), T("90 Tage", "90 days"), T("1 Jahr", "1 year"), T("Alle", "All") }, SelectedIndex = Math.Max(0, Array.IndexOf(days, settings.KeptDays)) }.Named(T("Offline lesen", "Read offline"));
        kept.SelectionChanged += (_, _) => { if (kept.SelectedIndex >= 0) window.Core.Settings.Update(item => item with { KeptDays = days[kept.SelectedIndex] }); };
        general.Add(MatFormFields.Row(T("Offline lesen", "Read offline"), T("So lange liegen ganze Nachrichten auf diesem Computer.", "Whole messages stay on this computer that long."), kept));
        Add(SettingsTab.General, T("Allgemein", "General"), [.. general]);
        Add(SettingsTab.Accounts, T("Konten", "Accounts"), _accounts);
        Add(SettingsTab.Writing, T("Schreiben", "Writing"), _writing);
        var tells = new ToggleSwitch { IsChecked = settings.TellsMail };
        tells.IsCheckedChanged += (_, _) => window.Core.Settings.Update(item => item with { TellsMail = tells.IsChecked == true });
        Add(SettingsTab.Notifications, T("Benachrichtigungen", "Notifications"), MatFormFields.SwitchRow(T("Neue Nachrichten", "New messages"), T("Mit Absender und Betreff, wenn etwas im Posteingang ankommt.", "With sender and subject, when something arrives in the inbox."), tells, isLast: true));

        _check = Ui.Button("refresh", T("Nach Updates suchen", "Check for updates"), () => _ = CheckAsync());
        _install = Ui.Button("download", T("Update installieren", "Install update"), () => _ = InstallAsync(), isPrimary: true);
        Add(SettingsTab.Updates, "Updates", [.. UpdateRows()]);
        Add(SettingsTab.Advanced, T("Erweitert", "Advanced"),
            new MatSettingRow { Title = T("Datenordner", "Data folder"), Description = window.Core.Paths.DataFolder, Content = Ui.Button("folder-open", T("Öffnen", "Open"), () => Ui.OpenExternal(window.Core.Paths.DataFolder)) },
            new MatSettingRow { Title = T("Problembericht", "Problem report"), Description = T("Schick das Protokoll mit, wenn du ein Problem meldest.", "Send the log along when you report a problem."), Content = Ui.Button("file-text", T("Log-Ordner öffnen", "Open log folder"), () => Ui.OpenExternal(window.Core.Paths.LogFolder)) });
        Frame.Body = _tabs;
    }

    private void Add(SettingsTab tab, string title, params Control[] rows)
    {
        if (rows[^1] is MatSettingRow last) last.BorderThickness = default;
        var column = new StackPanel();
        column.Children.AddRange(rows);
        _tabs.Items.Add(new TabItem { Tag = tab, Header = title, Content = MatPage.FormBody(column, 880) });
    }

    public void Choose(SettingsTab tab) => _tabs.SelectedItem = _tabs.Items.OfType<TabItem>().First(item => item.Tag is SettingsTab found && found == tab);

    public override void Refresh()
    {
        ShowUpdates();
        var settings = Core.Settings.Read();
        var now = string.Join('|', Core.Accounts.Select(account => $"{account.Id}{account.Title}{Core.Status(account).State}{Core.Status(account).Problem}{Words.When(Core.Status(account).LastRound ?? default)}")) + $"|{settings.Cloud}|{settings.CloudAccount}|{Core.Cloud.State}|{Core.Cloud.Problem}";
        if (now == _shown) return;
        _shown = now;
        ShowAccounts();
        ShowWriting();
    }

    // ---------------------------------------------------------------------------------------- accounts

    private void ShowAccounts()
    {
        _accounts.Children.Clear();
        _accounts.Children.Add(MatFormFields.Section(T("Konten", "Accounts"), isFirst: true));
        foreach (var account in Core.Accounts)
        {
            var status = Core.Status(account);
            void Edit() => Window.Open(MainWindow.Settings, () => account.IsImap ? new ImapPage(Window, account) : new AccountPage(Window, account));
            var detail = account.IsArchive ? account.Place! : account.IsServer ? $"{account.Address} · {account.Server!.Url}" : account.Address;
            var words = status.Problem.Length > 0 ? status.Problem : status.LastRound is { } last ? F("Zuletzt geprüft: {0}", "Last checked: {0}", Words.When(last)) : "";
            var row = new MatSettingRow { Title = account.Title, Description = words.Length > 0 ? detail + "\n" + words : detail, Content = status.NeedsSignIn ? Ui.Button("plug", T("Anmelden", "Sign in"), Edit, isPrimary: true) : Ui.Button("edit", T("Bearbeiten", "Edit"), Edit) };
            _accounts.Children.Add(row);
        }
        var add = Ui.Button("plus", T("Konto hinzufügen", "Add an account"), () => Window.Open(MainWindow.Settings, () => new AddAccountPage(Window)));
        add.Margin = new Thickness(0, 14, 0, 0);
        _accounts.Children.Add(add.AtLeft());

        _accounts.Children.Add(MatFormFields.Section("MatCloud"));
        var settings = Core.Settings.Read();
        void Connect() => Window.Open(MainWindow.Settings, () => new ConnectPage(Window, isCloud: true, isFirst: false, settings.Cloud.Length > 0 ? settings.Cloud : null));
        var cloud = Core.Cloud;
        _accounts.Children.Add(new MatSettingRow
        {
            Title = cloud.IsConnected ? settings.CloudAccount : T("Nicht verbunden", "Not connected"), BorderThickness = default,
            Description = !cloud.IsConnected ? T("Gleicht Konten (ohne Passwörter), Signaturen, Vorlagen und gemerkte Suchen zwischen deinen Geräten ab.", "Keeps accounts (without passwords), signatures, templates and saved searches the same on your devices.")
                : settings.Cloud + (cloud.Problem.Length > 0 ? "\n" + cloud.Problem : cloud.LastRound is { } round ? "\n" + F("Zuletzt abgeglichen: {0}", "Last synchronised: {0}", Words.When(round)) : ""),
            Content = !cloud.IsConnected ? Ui.Button("cloud", T("Verbinden", "Connect"), Connect)
                : cloud.State == CloudState.SignedOut ? new MatActionBar { Children = { Ui.Button("plug", T("Neu verbinden", "Connect again"), Connect, isPrimary: true), Ui.Button("x", T("Trennen", "Disconnect"), () => _ = DisconnectAsync()) } } : Ui.Button("x", T("Trennen", "Disconnect"), () => _ = DisconnectAsync())
        });
    }

    private Task DisconnectAsync() => TryAsync(async () =>
    {
        if (!await ConfirmDialog.AskAsync(Window, T("MatCloud trennen?", "Disconnect MatCloud?"), T("Deine Konten bleiben hier. Sie werden nur nicht mehr abgeglichen.", "Your accounts stay here. They are just not synchronised any more."), T("Trennen", "Disconnect"), isDestructive: true)) return;
        // Also when the page is left meanwhile: half a disconnecting would leave the key behind.
        await Core.Cloud.DisconnectAsync(default);
    });

    // ---------------------------------------------------------------------------------------- writing

    private void ShowWriting()
    {
        _writing.Children.Clear();
        var senders = Core.Senders;
        var settings = Core.Settings.Read();
        if (senders.Count > 1)
        {
            var box = new ComboBox { MinWidth = 260, ItemsSource = senders.Select(one => one.Shown).ToList(), SelectedIndex = Math.Max(0, senders.ToList().FindIndex(one => one == Core.DefaultSender)) }.Named(T("Absender", "Sender"));
            box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0) Core.Settings.Update(item => item with { DefaultSender = senders[box.SelectedIndex].Address }); };
            _writing.Children.Add(MatFormFields.Row(T("Absender neuer Nachrichten", "Sender of new messages"), null, box));
        }
        int[] seconds = [0, 5, 8, 15, 30];
        var undo = new ComboBox { MinWidth = 160, ItemsSource = seconds.Select(one => one == 0 ? T("Nie", "Never") : F("{0} Sekunden", "{0} seconds", one)).ToList(), SelectedIndex = Math.Max(0, Array.IndexOf(seconds, settings.UndoSeconds)) }.Named(T("Senden zurücknehmen", "Undo sending"));
        undo.SelectionChanged += (_, _) => { if (undo.SelectedIndex >= 0) Core.Settings.Update(item => item with { UndoSeconds = seconds[undo.SelectedIndex] }); };
        _writing.Children.Add(MatFormFields.Row(T("Senden zurücknehmen", "Undo sending"), T("So lange wartet eine Nachricht.", "A message waits that long."), undo));
        Group<Signature>(T("Signaturen", "Signatures"), T("Neue Signatur", "New signature"), one => one.Name, known => new SignaturePage(Window, known));
        Group<Template>(T("Vorlagen", "Templates"), T("Neue Vorlage", "New template"), one => one.Name, known => new TemplatePage(Window, known));
    }

    private void Group<T>(string title, string add, Func<T, string> name, Func<T?, Page> page) where T : CloudRecord
    {
        _writing.Children.Add(MatFormFields.Section(title));
        foreach (var one in Core.Store.Records<T>().OrderBy(name, StringComparer.CurrentCultureIgnoreCase))
            _writing.Children.Add(new MatSettingRow { Title = name(one), Content = Ui.Button("edit", MatLanguage.T("Bearbeiten", "Edit"), () => Window.Open(MainWindow.Settings, () => page(one))) });
        var button = Ui.Button("plus", add, () => Window.Open(MainWindow.Settings, () => page(null)));
        button.Margin = new Thickness(0, 10, 0, 0);
        _writing.Children.Add(button.AtLeft());
    }

    // ---------------------------------------------------------------------------------------- updates

    private IEnumerable<Control> UpdateRows()
    {
        var facts = new MatFacts { LabelWidth = 130, Facts = [new MatFact(T("Installiert", "Installed"), App.Version), new MatFact(T("Kanal", "Channel"), App.Channel switch { "release" => T("Release (stabil)", "Release (stable)"), "nightly" => T("Nightly (Vorschau)", "Nightly (preview)"), _ => T("Lokaler Build", "Local build") })] };
        _checked.Margin = new Thickness(0, 14, 0, 0);
        var buttons = new MatActionBar { Margin = new Thickness(0, 14, 0, 10) };
        yield return Ui.Card(facts);
        yield return _checked;
        yield return buttons;
        if (LauncherLink.IsManaged) buttons.Children.Add(Ui.Button("external", T("Im MatLauncher öffnen", "Open in MatLauncher"), () => LauncherLink.ShowInLauncher()));
        else if (Updater.CanUpdate) buttons.Children.AddRange([_install, _check]);
        buttons.Children.Add(Ui.Button("external", T("Versionen auf GitHub", "Versions on GitHub"), () => Ui.OpenExternal(AboutPage.Repository + "/releases")));
        if (!Updater.CanUpdate) yield break;
        var itself = new ToggleSwitch { IsChecked = Window.Core.Settings.Read().UpdatesItself };
        itself.IsCheckedChanged += (_, _) => Window.Core.Settings.Update(item => item with { UpdatesItself = itself.IsChecked == true });
        yield return MatFormFields.SwitchRow(T("Updates automatisch installieren", "Install updates automatically"), T("Nur bei geschlossenem Fenster.", "Only while the window is closed."), itself, isLast: true);
    }

    internal static string UpdateWords(Updater? updater) => LauncherLink.IsManaged ? T("MatLauncher hält MatMail aktuell.", "MatLauncher keeps MatMail up to date.")
        : !Updater.CanUpdate ? MatVersion.LocalNote(App.Channel) ?? T("Diese Kopie ist nicht installiert. Lade neue Versionen von GitHub.", "This copy is not installed. Get new versions from GitHub.")
        : updater?.Found is { } found ? F("Version {0} ist verfügbar.", "Version {0} is available.", found.Version)
        : updater?.LastCheck is { } last ? F("MatMail ist aktuell. Zuletzt geprüft: {0}.", "MatMail is up to date. Last checked: {0}.", Words.When(last))
        : T("Noch nicht geprüft.", "Not checked yet.");

    private void ShowUpdates()
    {
        if (_isInstalling) return;
        _checked.Text = UpdateWords(Window.Updater);
        _checked.IsVisible = _checked.Text.Length > 0;
        _install.IsVisible = Window.Updater?.Found is not null;
    }

    private Task CheckAsync() => TryAsync(async () =>
    {
        if (Window.Updater is not { } updater) return;
        _check.IsEnabled = false;
        try { await updater.CheckAsync(); }
        catch (HttpRequestException) { Frame.Message.Show(T("Das Internet ist gerade nicht erreichbar.", "The internet cannot be reached right now."), MatInfoSeverity.Error); }
        finally { _check.IsEnabled = true; }
        ShowUpdates();
    });

    private Task InstallAsync() => TryAsync(async () =>
    {
        if (Window.Updater is not { } updater || _isInstalling) return;
        _isInstalling = true;
        _checked.Text = T("Wird geladen, danach startet MatMail neu …", "Loading, then MatMail starts again …");
        _install.IsEnabled = _check.IsEnabled = false;
        try { await updater.InstallAsync(withWindow: true); }
        catch (HttpRequestException) { Frame.Message.Show(T("Das Internet ist gerade nicht erreichbar.", "The internet cannot be reached right now."), MatInfoSeverity.Error); }
        finally
        {
            _isInstalling = false;
            _install.IsEnabled = _check.IsEnabled = true;
            ShowUpdates();
        }
    });
}
