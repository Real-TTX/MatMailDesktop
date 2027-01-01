using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MatDesktop;
using MatMailDesktop.Core.Business;
using MatMailDesktop.Core.Cloud;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Store;
using MatMailDesktop.Dialogs;
using MatMailDesktop.Mail;
using MatMailDesktop.Pages;

namespace MatMailDesktop;

/// <summary>Something of the menu that shows mail.</summary>
/// <param name="Folder">null for what goes over several folders.</param>
internal sealed record MailPlace(string Key, string Title, MailView View, FolderKind Kind, Folder? Folder = null);

/// <summary>The menu and one page beside it. Closing it leaves MatMail next to the clock.</summary>
internal sealed class MainWindow : MatWindow
{
    public const string Compose = "compose", Inbox = "inbox", Starred = "starred", Drafts = "drafts", Sent = "sent", Outbox = "outbox", Settings = "settings", About = "about", Search = "search";
    private static readonly Size Default = new(1360, 860);
    private readonly MatNav _nav = new() { AppName = App.ProductName, Version = App.ShortVersion, Channel = App.Channel };
    private readonly ContentControl _host = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly StateLine _state;
    private readonly DispatcherTimer _later = new() { Interval = TimeSpan.FromMilliseconds(150) }, _typing = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly string _command = OperatingSystem.IsMacOS() ? "⌘" : T("Strg+", "Ctrl+");
    private Dictionary<string, MailPlace> _places = [];
    private readonly Button _filter;
    private string _drawn = "";
    private WindowPage? _page;
    private bool _isEmptying, _isNarrow, _isFitting;

    public MainWindow(Shell shell)
    {
        Shell = shell;
        (Title, MinWidth, MinHeight) = (App.ProductName, 900, 560);
        var saved = Core.Settings.Read();
        RestorePlacement(saved.Window is { } at ? new MatWindowPlacement(at.X, at.Y, at.Width, at.Height, MatWindowPlacement.ParseMode(at.Mode)) : new MatWindowPlacement(null, null, Default.Width, Default.Height), Default);
        PlacementChanged += (_, now) => Core.Settings.Update(settings => settings with { Window = new WindowPlace(now.X, now.Y, now.Width, now.Height, now.Mode.ToString()) });
        UseOwnTitleBar();

        _state = new StateLine(() => ShowSettings(SettingsTab.Accounts)) { IsFolded = saved.IsMenuFolded };
        SearchBox = new TextBox { Watermark = T("E-Mails durchsuchen", "Search mail"), MaxWidth = 520, MinWidth = 220, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center }.Themed("MatSearchBox").Named(T("E-Mails durchsuchen", "Search mail"));
        ToolTip.SetTip(SearchBox, T("Zum Beispiel: von:anna datei:pdf größer:5M", "For example: from:anna filename:pdf larger:5M"));
        SearchBox.TextChanged += (_, _) => { _typing.Stop(); if (!_isEmptying) _typing.Start(); };
        SearchBox.AddHandler(KeyDownEvent, OnSearchKey, RoutingStrategies.Tunnel);
        _filter = Ui.Icon("sliders", T("Suche filtern", "Filter the search"), () => _ = FilterAsync());
        (_filter.Width, _filter.Height, _filter.MinHeight, _filter.Padding, _filter.Margin) = (30, 30, 0, default, new Thickness(0, 0, 3, 0));
        SearchBox.InnerRightContent = _filter;
        _typing.Tick += (_, _) => { _typing.Stop(); SearchNow(); };
        var bar = new MatTitleBar { AppName = App.ProductName, Logo = Ui.Logo, WordMark = Ui.WordMark(), Center = SearchBox };
        _nav.TitleBar = bar;
        _nav.FoldShortcut = _command + "B";
        _nav.Foot = new Border { Margin = new Thickness(0, 10, 0, 8), Child = _state };
        _nav.EntryInvoked += (_, key) => Go(key);
        _nav.AboutRequested += (_, _) => Go(About);
        _nav.UpdateRequested += (_, _) => ShowSettings(SettingsTab.Updates);
        _nav.IsFolded = saved.IsMenuFolded;
        _nav.FoldChanged += (_, isFolded) =>
        {
            _state.IsFolded = isFolded;
            // What a narrow window does by itself is no wish for the next start.
            if (!_isNarrow && !_isFitting) Core.Settings.Update(settings => settings with { IsMenuFolded = isFolded });
        };

        Grid.SetColumn(_host, 1);
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Children = { _nav, _host } };
        Grid.SetRow(body, 1);
        Content = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Children = { bar, body } };

        SizeChanged += (_, e) => Fit(e.NewSize.Width);

        _later.Tick += (_, _) => { _later.Stop(); Refresh(); };
        Core.MailChanged += Later;
        Core.StateChanged += Later;
        Core.LettersChanged += Later;
        Core.Refused += OnRefused;
        shell.LetterSent += OnSent;
        if (Updater is not null) Updater.Changed += Later;
        Closed += (_, _) =>
        {
            Core.MailChanged -= Later;
            Core.StateChanged -= Later;
            Core.LettersChanged -= Later;
            Core.Refused -= OnRefused;
            shell.LetterSent -= OnSent;
            if (Updater is not null) Updater.Changed -= Later;
            _later.Stop();
            _typing.Stop();
            _page?.Leave();
        };
        DrawMenu();
        Go(Inbox);
    }

    /// <summary>In a narrow window the menu folds, so list and message have room; the person can open it all the same.</summary>
    private void Fit(double width)
    {
        if (width < 1100 == _isNarrow) return;
        (_isNarrow, _isFitting) = (width < 1100, true);
        _nav.IsFolded = _isNarrow || Core.Settings.Read().IsMenuFolded;
        _isFitting = false;
    }

    public Shell Shell { get; }
    public MatMailApp Core => Shell.Core;
    public Updater? Updater => Shell.Updater;
    public WindowPage? Current => _page;
    /// <summary>The key of the entry that is shown.</summary>
    public string Where { get; private set; } = Inbox;
    public TextBox SearchBox { get; }
    internal MatNav Nav => _nav;
    internal IReadOnlyDictionary<string, MailPlace> Places => _places;

    // ------------------------------------------------------------------------------------------------ going somewhere

    public void Go(string key)
    {
        if (key == Compose)
        {
            // The entry is an action: the place stays.
            _nav.CurrentKey = Where;
            New();
            return;
        }
        if (key != Search) EmptySearch();
        switch (key)
        {
            case Settings: Open(key, () => new SettingsPage(this)); break;
            case About: Open(key, () => new AboutPage(this)); break;
            case Outbox: Open(key, () => new OutboxPage(this)); break;
            default:
                if (Core.Accounts.Count == 0) { Open(Inbox, () => new AddAccountPage(this, isFirst: true)); break; }
                if (!_places.TryGetValue(key, out var place)) place = _places[Inbox];
                ShowMail(place);
                break;
        }
    }

    private void ShowMail(MailPlace place)
    {
        if (_page is MailPage mail)
        {
            Where = place.Key;
            _nav.CurrentKey = place.Key;
            mail.Show(place);
        }
        else Open(place.Key, () => new MailPage(this, place));
    }

    /// <summary>Shows a page under an entry of the menu.</summary>
    public void Open(string key, Func<WindowPage> make)
    {
        Where = key;
        _page?.Leave();
        _page = make();
        _host.Content = _page;
        _nav.CurrentKey = key == About ? null : key;
        _page.Refresh();
    }

    public void ShowSettings(SettingsTab tab)
    {
        Go(Settings);
        (_page as SettingsPage)?.Choose(tab);
    }

    /// <summary>A message somebody has clicked in a notification.</summary>
    public void ShowMessage(Message message)
    {
        Go(Inbox);
        (_page as MailPage)?.Choose(message.Account + "\n" + message.Thread);
    }

    private void New()
    {
        if (Shell.New() is null) Go(Core.Accounts.Count == 0 ? Inbox : Settings);
    }

    // ------------------------------------------------------------------------------------------------ searching

    private void SearchNow()
    {
        var text = (SearchBox.Text ?? "").Trim();
        if (text.Length == 0)
        {
            if (Where == Search) Go(Inbox);
            return;
        }
        // Said already: what is chosen there stays.
        if (_page is MailPage { Place: { Key: Search } place } && place.View.Query == text) return;
        if (Core.Accounts.Count > 0) ShowMail(new MailPlace(Search, T("Suche", "Search"), new MailView { Query = text }, FolderKind.Custom));
    }

    /// <summary>Searches for a text at once, as if somebody had typed it.</summary>
    public void Find(string text)
    {
        _isEmptying = true;
        SearchBox.Text = text;
        SearchBox.CaretIndex = text.Length;
        _typing.Stop();
        Ui.Post(() => _isEmptying = false);
        SearchNow();
    }

    private async Task FilterAsync()
    {
        if (await FilterDialog.AskAsync(this, Core, SearchFilter.Parse(SearchBox.Text, SearchWords.Folders(Core))) is { } filter) Find(filter.Compose());
    }

    private void EmptySearch()
    {
        if (string.IsNullOrEmpty(SearchBox.Text)) return;
        _isEmptying = true;
        SearchBox.Text = "";
        _typing.Stop();
        Ui.Post(() => _isEmptying = false);
    }

    private void OnSearchKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { EmptySearch(); if (Where == Search) Go(Inbox); (_page as MailPage)?.TakeFocus(); }
        else if (e.Key == Key.Enter) { _typing.Stop(); SearchNow(); }
        else if (e.Key == Key.Down) (_page as MailPage)?.TakeFocus();
        else return;
        e.Handled = true;
    }

    // ------------------------------------------------------------------------------------------------ the menu

    /// <summary>The folder mail is dropped into at an entry of the menu. Those above stand for a folder only when the account of the mail has just one of the kind.</summary>
    /// <returns>null when the entry does not take these messages.</returns>
    internal Folder? FolderOf(string key, IReadOnlyList<Message> messages)
    {
        if (messages.Count == 0 || !_places.TryGetValue(key, out var place)) return null;
        var folder = place.Folder;
        if (folder is null && key is Inbox or Sent && messages.Select(message => message.Account).Distinct().Count() == 1
            && Core.Store.Folders(messages[0].Account).Where(one => one.Kind == place.Kind).ToList() is [var only]) folder = only;
        return folder is not null && Core.CanMove(messages, folder) ? folder : null;
    }

    private static string IconOf(FolderKind kind) => kind switch { FolderKind.Inbox => "inbox", FolderKind.Sent => "send", FolderKind.Drafts => "file", FolderKind.Trash => "trash", FolderKind.Junk => "spam", FolderKind.Archive => "archive", _ => "folder" };

    private static MatNavEntry EntryOf(Folder folder, string key) => new(key, IconOf(folder.Kind), new string('\u2003', Math.Min(folder.Depth, 4)) + folder.Title,
        Badge: folder.Kind switch { FolderKind.Drafts => folder.Total, FolderKind.Sent or FolderKind.Trash or FolderKind.Junk => null, _ => folder.Unread });

    private void DrawMenu()
    {
        var accounts = Core.Accounts;
        var folders = Core.Store.Folders();
        var places = new Dictionary<string, MailPlace>();
        MatNavEntry Over(string key, string icon, string title, FolderKind kind, string? shortcut, int? badge, string query = "")
        {
            places[key] = new MailPlace(key, title, new MailView { Kinds = query.Length > 0 ? [] : [kind], Query = query }, query.Length > 0 ? FolderKind.Custom : kind);
            return new MatNavEntry(key, icon, title, _command + shortcut, badge);
        }
        int Sum(FolderKind kind, Func<Folder, int> of) => folders.Where(folder => folder.Kind == kind).Sum(of);
        List<MatNavEntry> top =
        [
            new(Compose, "edit", T("Neue Nachricht", "New message"), _command + "N", IsPrimaryAction: true),
            Over(Inbox, "inbox", accounts.Count > 1 ? T("Alle Posteingänge", "All inboxes") : T("Posteingang", "Inbox"), FolderKind.Inbox, "1", Sum(FolderKind.Inbox, folder => folder.Unread)),
            Over(Starred, "star", T("Markiert", "Starred"), FolderKind.Custom, "2", null, "is:starred"),
            Over(Drafts, "file", T("Entwürfe", "Drafts"), FolderKind.Drafts, "3", Sum(FolderKind.Drafts, folder => folder.Total)),
            Over(Sent, "send", T("Gesendet", "Sent"), FolderKind.Sent, "4", null)
        ];
        var waiting = OutboxPage.Shown(Core).ToList();
        if (waiting.Count > 0) top.Add(new MatNavEntry(Outbox, "clock", T("Postausgang", "Outbox"), null, waiting.Count, waiting.Any(letter => letter.State is LetterState.Failed or LetterState.Unclear) ? MatTone.Danger : MatTone.Muted));
        List<MatNavSection> sections = [new(null, top)];
        var views = Core.Store.Records<SavedView>().OrderBy(view => view.Order).ThenBy(view => view.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        foreach (var view in views) places["view:" + view.Id] = new MailPlace("view:" + view.Id, view.Name, new MailView { Query = view.Query, Accounts = view.Accounts }, FolderKind.Custom);
        if (views.Count > 0) sections.Add(new(T("Gemerkte Suchen", "Saved searches"), [.. views.Select(view => new MatNavEntry("view:" + view.Id, "search", view.Name))]));
        foreach (var account in accounts)
        {
            var own = folders.Where(folder => folder.Account == account.Id && folder.CanSelect).ToList();
            foreach (var folder in own) places["folder:" + folder.Id] = new MailPlace("folder:" + folder.Id, folder.Title, new MailView { Folders = [folder.Id] }, folder.Kind, folder);
            // With one account the four above are its folders already.
            var shown = accounts.Count == 1 ? own.Where(folder => folder.Kind is not (FolderKind.Inbox or FolderKind.Drafts or FolderKind.Sent)).ToList() : own;
            foreach (var mailbox in shown.GroupBy(folder => folder.Mailbox))
                sections.Add(new(shown.Select(folder => folder.Mailbox).Distinct().Count() > 1 && mailbox.First().MailboxName.Length > 0 ? mailbox.First().MailboxName : accounts.Count == 1 ? T("Ordner", "Folders") : account.Title,
                    [.. mailbox.Select(folder => EntryOf(folder, "folder:" + folder.Id))]));
        }
        _places = places;
        var model = new MatNavModel(accounts.Count == 0 ? [new(null, [new(Inbox, "mail", T("Willkommen", "Welcome"))])] : sections) { Bottom = [new(Settings, "settings", T("Einstellungen", "Settings"), _command + ",")] };
        var drawn = string.Join('|', model.Sections.Select(section => section.Title + ":" + string.Join(';', section.Items)));
        if (drawn == _drawn) return;
        _drawn = drawn;
        _nav.Model = model;
        _nav.CurrentKey = Where == About ? null : Where;
    }

    // ------------------------------------------------------------------------------------------------ what happens

    private void Later() => Ui.Post(() => { if (!_later.IsEnabled) _later.Start(); });

    private void OnRefused(string words) => Ui.Post(() => (_page as MailPage)?.Say(words, isProblem: true));

    private void OnSent(Letter letter)
    {
        if (letter.SendAt is not { } at || _page is not MailPage mail) return;
        var isLater = at > Core.Time.GetUtcNow().AddMinutes(1);
        void TakeBack()
        {
            if (Core.TakeBack(letter.ClientId) is { } back) Shell.Show(back);
            else mail.Say(T("Die Nachricht ist schon unterwegs.", "The message is on its way already."));
        }
        mail.Say(isLater ? F("Wird gesendet: {0}", "Goes out: {0}", Words.When(at)) : T("Wird gesendet …", "Sending …"), TakeBack, isLater ? null : at - Core.Time.GetUtcNow());
    }

    internal void Refresh()
    {
        DrawMenu();
        _state.Show(Core);
        _nav.UpdateVersion = Updater?.Found?.Version;
        SearchBox.IsVisible = Core.Accounts.Count > 0;
        // The first account is there, or the last one gone.
        if (_page is MailPage && Core.Accounts.Count == 0) { Go(Inbox); return; }
        if (_page is MailPage mail && _places.TryGetValue(Where, out var place)) mail.Place = place;
        _page?.Refresh();
    }

    /// <summary>Also asked by the browser when the keys are there.</summary>
    internal bool Press(Key key, KeyModifiers held)
    {
        if (held == KeyModifiers.None && key is Key.F5 or Key.F1)
        {
            if (key == Key.F5) Core.Refresh();
            else ShortcutsPage.Show(this);
            return true;
        }
        var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (held == command)
        {
            var place = key switch { Key.D1 => Inbox, Key.D2 => Starred, Key.D3 => Drafts, Key.D4 => Sent, Key.OemComma => Settings, Key.N => Compose, _ => null };
            if (place is not null) { Go(place); return true; }
            if (key == Key.B) { _nav.IsFolded = !_nav.IsFolded; return true; }
            if (key is Key.F or Key.E) { SearchBox.Focus(); SearchBox.SelectAll(); return true; }
        }
        return _page is MailPage mail && mail.Press(key, held, command);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        // In a message the same keys mean its text: only the window itself takes them, never the browser.
        if (!e.Handled && e.Key == Key.A && e.KeyModifiers == (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control) && _page is MailPage mail && FocusManager?.GetFocusedElement() is not TextBox) { mail.ChooseAll(); e.Handled = true; }
        if (!e.Handled) e.Handled = !(FocusManager?.GetFocusedElement() is TextBox && (e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift) && e.Key is not (Key.F1 or Key.F5)) && Press(e.Key, e.KeyModifiers);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        _nav.ApplyWindowWidth(e.NewSize.Width);
    }
}

/// <summary>At the foot of the menu: whether everything is up to date, and if not, what is missing.</summary>
internal sealed class StateLine : Button
{
    private readonly Ellipse _dot = new() { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 0) };
    private readonly TextBlock _words = new() { FontSize = MatTokens.Type.FsSm, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 180 };

    public StateLine(Action open)
    {
        this.Themed("MatButton.Ghost");
        (HorizontalAlignment, HorizontalContentAlignment, Padding) = (HorizontalAlignment.Stretch, HorizontalAlignment.Left, new Thickness(8, 0));
        Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9, Children = { _dot, _words } };
        Click += (_, _) => open();
    }

    protected override Type StyleKeyOverride => typeof(Button);
    public string Words => _words.Text ?? "";

    /// <summary>In the folded menu only the dot is left.</summary>
    public bool IsFolded
    {
        get => !_words.IsVisible;
        set
        {
            _words.IsVisible = !value;
            HorizontalContentAlignment = value ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        }
    }

    public void Show(MatMailApp core)
    {
        var (colour, words, more) = StateOf(core);
        _words.Text = words;
        _dot.Use(Shape.FillProperty, colour);
        IsVisible = core.Accounts.Count > 0;
        ToolTip.SetTip(this, more.Length > 0 ? more : words);
        this.Named(words);
    }

    /// <summary>The worst that is to say about all accounts.</summary>
    public static (string Colour, string Words, string More) StateOf(MatMailApp core)
    {
        var all = core.Accounts.Select(account => (Account: account, Status: core.Status(account))).ToList();
        if (all.Count == 0) return ("Mat.TextFaint", T("Kein Konto", "No account"), "");
        var bad = all.Where(one => one.Status.NeedsSignIn || one.Status.State == SourceState.Locked).ToList();
        if (bad.Count > 0) return ("Mat.Danger", bad.Count == 1 ? F("{0}: anmelden", "{0}: sign in", bad[0].Account.Title) : T("Konten brauchen dich", "Accounts need you"), string.Join('\n', bad.Select(one => $"{one.Account.Title}: {one.Status.Problem}")));
        if (core.Cloud.State == CloudState.SignedOut) return ("Mat.Danger", T("MatCloud: anmelden", "MatCloud: sign in"), core.Cloud.Problem);
        var away = all.Where(one => one.Status.State == SourceState.Away).ToList();
        if (away.Count > 0)
        {
            var open = core.Store.OpenOperations();
            return ("Mat.Warning", away.Count == all.Count ? T("Offline", "Offline") : F("{0} nicht erreichbar", "{0} not reachable", away[0].Account.Title),
                string.Join('\n', away.Select(one => $"{one.Account.Title}: {one.Status.Problem}")) + (open > 0 ? "\n" + Words_(open) : ""));
        }
        if (all.Any(one => one.Status.State == SourceState.Connecting)) return ("Mat.TextFaint", T("Verbindet …", "Connecting …"), "");
        var last = all.Max(one => one.Status.LastRound);
        return ("Mat.Success", T("Alles aktuell", "Up to date"), last is { } at ? F("Zuletzt geprüft: {0}", "Last checked: {0}", MatMailDesktop.Words.When(at)) : "");
    }

    private static string Words_(int open) => MatMailDesktop.Words.Count(open, T("Eine Änderung wartet auf die Verbindung.", "One change waits for the connection."), T("{0} Änderungen warten auf die Verbindung.", "{0} changes wait for the connection."));
}
