using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using MatDesktop;
using MatMailDesktop.Browser;
using MatMailDesktop.Core.Business;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Reading;
using MatMailDesktop.Core.Writing;
using MatMailDesktop.Pages;

namespace MatMailDesktop.Mail;

/// <summary>One conversation: the buttons above, below them the messages in the browser.</summary>
internal sealed class ReaderView : UserControl, IDisposable
{
    private readonly Shell _shell;
    private readonly MailPage _page;
    private readonly Uri _place;
    private readonly MatActionBar _bar = new();
    private readonly ContentControl _host = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch }, _empty = new() { VerticalContentAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly Border _top;
    private readonly HashSet<long> _open = [], _pictures = [], _known = [];
    private readonly ConcurrentDictionary<long, MimeKit.MimeMessage> _parsed = new();
    private readonly Dictionary<long, string> _problems = [];
    private readonly HashSet<string> _marked = [];
    private readonly CancellationTokenSource _left = new();
    private IBrowser? _browser;
    private bool _isBrowserReady, _isRemote;
    private string _key = "", _shownKey = "", _drawnBar = "", _html = "";
    private int _number, _round, _load;
    private Conversation? _conversation;
    private FolderKind _kind;
    private IReadOnlyList<Message> _messages = [];

    public ReaderView(Shell shell, MailPage page)
    {
        (_shell, _page) = (shell, page);
        _place = shell.Pages.Add(AnswerAsync);
        _top = new Border { Padding = new Thickness(16, 12), BorderThickness = new Thickness(0, 0, 0, 1), Child = _bar, IsVisible = false }.Use(Border.BorderBrushProperty, "Mat.Border");
        Content = new Border { Child = new DockPanel { Children = { _top.Docked(Dock.Top), new Panel { Children = { _host, _empty } } } } }.Use(Border.BackgroundProperty, "Mat.Surface");
        _host.IsVisible = false;
        ShowMany(0);
        ActualThemeVariantChanged += (_, _) => { if (_conversation is not null) _ = DrawAsync(); };
    }

    protected override Type StyleKeyOverride => typeof(UserControl);
    private MatMailApp Core => _shell.Core;
    /// <summary>The message an answer goes to: the newest that is no draft, else the draft.</summary>
    public Message? Last => _messages.LastOrDefault(message => !message.IsDraft && message.FolderKind != FolderKind.Drafts) ?? _messages.LastOrDefault();
    public IReadOnlyList<Message> Messages => _messages;
    /// <summary>The page as the browser gets it, and what the browser may load for it (tests).</summary>
    internal string Html => _html;
    internal Uri Place => _place;
    internal Task Shown { get; private set; } = Task.CompletedTask;

    // ------------------------------------------------------------------------------------------------ what is shown

    public void ShowMany(int count)
    {
        (_conversation, _key, _shownKey, _messages) = (null, "", "", []);
        _round++;
        _host.IsVisible = false;
        _empty.IsVisible = true;
        _empty.Content = count == 0 ? new MatEmptyState("mail-open", T("Keine Nachricht gewählt", "No message chosen"), T("Wähle links eine Unterhaltung.", "Choose a conversation on the left."))
            : ActionsFor(count);
        DrawBar(0);
    }

    /// <summary>What can be done with all that is chosen.</summary>
    private StackPanel ActionsFor(int count)
    {
        var (kind, chosen) = (_page.Place.Kind, _page.Chosen);
        List<Button> all = [];
        if (kind is not (FolderKind.Archive or FolderKind.Trash or FolderKind.Sent or FolderKind.Drafts)) all.Add(Ui.Button("archive", T("Archivieren", "Archive"), _page.Archive));
        all.Add(Ui.Button("folder-move", T("Verschieben", "Move"), _page.Move));
        all.Add(Ui.Button("trash", T("Löschen", "Delete"), _page.Delete));
        all.Add(chosen.Any(one => one.Unread > 0) ? Ui.Button("mail-open", T("Gelesen", "Read"), _page.ToggleRead) : Ui.Button("mail", T("Ungelesen", "Unread"), _page.ToggleRead));
        all.Add(Ui.Button("star", chosen.All(one => one.IsStarred) ? T("Markierung entfernen", "Remove the star") : T("Markieren", "Star"), _page.ToggleStar));
        if (kind is not (FolderKind.Sent or FolderKind.Drafts)) all.Add(Ui.Button("spam", kind == FolderKind.Junk ? T("Kein Spam", "Not spam") : "Spam", _page.Spam));
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 440, ItemsAlignment = WrapPanelItemsAlignment.Center };
        foreach (var one in all) one.Margin = new Thickness(4);
        buttons.Children.AddRange(all);
        var last = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center };
        if (_page.More is > 0 and var more) last.Children.Add(Ui.Link(F("Alle {0:N0} auswählen", "Choose all {0:N0}", more), () => _ = _page.ChooseMoreAsync()));
        last.Children.Add(Ui.Button("x", T("Auswahl aufheben", "Clear the selection"), _page.ChooseNone).Themed("MatButton.Ghost"));
        return new StackPanel { Spacing = 14, Margin = new Thickness(16), Children = { new MatEmptyState("check", MatMailDesktop.Words.Count(count, T("1 Unterhaltung gewählt", "1 conversation chosen"), T("{0:N0} Unterhaltungen gewählt", "{0:N0} conversations chosen")), T("Nimm einen Knopf, oder zieh sie in einen Ordner.", "Take a button, or drag them to a folder.")), buttons, last } };
    }

    public void Show(Conversation? conversation, FolderKind kind, bool isRefresh = false)
    {
        if (conversation is null) { ShowMany(0); return; }
        var isNew = conversation.Key != _key || kind != _kind;
        (_conversation, _kind, _key) = (conversation, kind, conversation.Key);
        if (isNew)
        {
            _open.Clear();
            _pictures.Clear();
            _known.Clear();
            _parsed.Clear();
            _problems.Clear();
            _marked.Clear();
        }
        if (isNew) _round++;
        if (isNew || isRefresh) Shown = LoadAsync(isNew);
    }

    /// <summary>The person has marked it unread: opening it again only counts when they choose it again.</summary>
    public void Forget() => _marked.Add(_key);

    private async Task LoadAsync(bool isNew)
    {
        // A newer look at the same conversation replaces an older one, and never what is just being drawn (_round: another conversation).
        var (round, load) = (_round, ++_load);
        var (conversation, kind) = (_conversation!, _kind);
        try
        {
            var messages = await Task.Run(() => Core.Store.Thread(conversation.Account, conversation.Thread, kind), _left.Token);
            if (round != _round || load != _load || messages.Count == 0) return;
            var isSame = messages.Select(message => message.Id).SequenceEqual(_messages.Select(message => message.Id));
            _messages = messages;
            // The newest and what is new to the person are open.
            foreach (var message in messages)
                if (_known.Add(message.Id) && (!message.IsRead || message == messages[^1])) _open.Add(message.Id);
            DrawBar(1);
            if (!isNew && isSame && _shownKey == _key) { MarkRead(); return; }
            await DrawAsync(isNew ? messages.FirstOrDefault(message => _open.Contains(message.Id))?.Id : null);
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Fetches what is open and not here yet, then shows the page; what takes longer comes afterwards.</summary>
    private async Task DrawAsync(long? at = null)
    {
        var round = _round;
        var missing = _messages.Where(message => _open.Contains(message.Id) && !_parsed.ContainsKey(message.Id) && !_problems.ContainsKey(message.Id)).ToList();
        if (missing.Count > 0)
        {
            var fetching = Task.WhenAll(missing.Select(FetchAsync));
            if (await Task.WhenAny(fetching, Task.Delay(400, _left.Token)) != fetching)
            {
                if (round == _round) await ShowPageAsync(at);
                await fetching;
            }
        }
        if (round != _round || _left.IsCancellationRequested) return;
        await ShowPageAsync(at);
        MarkRead();
    }

    private async Task FetchAsync(Message message)
    {
        try
        {
            var raw = await Core.RawAsync(message, _left.Token);
            _parsed[message.Id] = await Task.Run(() => MimeText.Load(raw), _left.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { _problems[message.Id] = WindowPage.WordsOf(exception) ?? ""; }
    }

    private void MarkRead()
    {
        if (!Core.Settings.Read().MarksRead || _marked.Contains(_key)) return;
        var unread = _messages.Where(message => !message.IsRead && _open.Contains(message.Id) && _parsed.ContainsKey(message.Id)).ToList();
        if (unread.Count > 0) Core.MarkRead(unread, isRead: true);
    }

    private async Task ShowPageAsync(long? at)
    {
        var (messages, variables, place, page) = (_messages, Look.Variables(), _place.AbsoluteUri, ++_number);
        var (open, pictures, problems) = (_open.ToHashSet(), _pictures.ToHashSet(), new Dictionary<long, string>(_problems));
        var (html, isRemote) = await Task.Run(() =>
        {
            var shown = messages.Select(message =>
            {
                var isRemote = pictures.Contains(message.Id);
                if (!open.Contains(message.Id) || !_parsed.TryGetValue(message.Id, out var parsed)) return new ShownMessage(message, open.Contains(message.Id), null, [], [], [], Problem: problems.GetValueOrDefault(message.Id, ""));
                // The parsed message is read by one at a time.
                lock (parsed)
                    return new ShownMessage(message, true, MailRenderer.Render(parsed, $"{place}cid/{message.Id}/", isRemote), MailRenderer.Attachments(parsed), PeopleOf(parsed.To), PeopleOf(parsed.Cc), isRemote);
            }).ToList();
            var subject = messages[0].Subject.Length > 0 ? messages[0].Subject : T("(kein Betreff)", "(no subject)");
            return (MessagePage.Write(subject, shown, place, variables), shown.Any(one => one.ShowsRemote));
        }, _left.Token);
        if (page != _number || _left.IsCancellationRequested) return;
        (_html, _isRemote, _shownKey) = (html, isRemote, _key);
        await StartBrowserAsync();
        if (page != _number || !_isBrowserReady || _conversation is null) return;
        _empty.IsVisible = false;
        _host.IsVisible = true;
        _browser!.Navigate(new Uri(_place, page.ToString(System.Globalization.CultureInfo.InvariantCulture) + (at is { } id && messages.Count > 1 && id != messages[0].Id ? "#m" + id : "")));
    }

    private static List<Person> PeopleOf(MimeKit.InternetAddressList list) => [.. list.Mailboxes.Select(one => new Person(one.Name ?? "", one.Address))];

    private async Task StartBrowserAsync()
    {
        if (_browser is not null) return;
        _browser = Browsers.Make();
        _browser.KeyPressed = (key, held) => Host?.Press(key, held) == true;
        _host.Content = _browser.Control;
        _host.IsVisible = true;
        try
        {
            await _browser.StartAsync(new BrowserOptions(Core.Paths.BrowserFolder, HasScripts: false) { Opens = Opens });
            _isBrowserReady = true;
        }
        catch (BrowserMissingException exception)
        {
            _host.IsVisible = false;
            _empty.IsVisible = true;
            _empty.Content = new MatEmptyState("alert", T("Der Browser des Systems fehlt", "The browser of the system is missing"), exception.Message);
        }
    }

    private MainWindow? Host => TopLevel.GetTopLevel(this) as MainWindow;

    // ------------------------------------------------------------------------------------------------ what the browser asks

    private Task<Answer> AnswerAsync(string path, Asked asked)
    {
        if (asked.Method != "GET") return Task.FromResult(Answer.Missing);
        if (path == _number.ToString(System.Globalization.CultureInfo.InvariantCulture)) return Task.FromResult(Answer.Html(_html, MessagePage.Policy(_isRemote)));
        if (path.Split('/', 3) is ["cid", var id, var content] && long.TryParse(id, out var number) && _parsed.TryGetValue(number, out var message))
            lock (message)
                if (MailRenderer.Picture(message, content) is { } picture && picture.Type.StartsWith("image/", StringComparison.OrdinalIgnoreCase) && !picture.Type.Contains("svg", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new Answer(picture.Type, picture.Data));
        return Task.FromResult(Answer.Missing);
    }

    /// <summary>Every address the browser wants to go to. Only the page itself opens in here; a link opens in the browser of the person, a letter link here.</summary>
    internal bool Opens(Uri address)
    {
        if (address.AbsoluteUri == "about:blank") return true;
        if (address.Authority == _place.Authority)
        {
            if (!address.AbsolutePath.StartsWith(_place.AbsolutePath, StringComparison.Ordinal)) return false;
            var path = address.AbsolutePath[_place.AbsolutePath.Length..];
            if (!path.StartsWith(MessagePage.Action, StringComparison.Ordinal)) return path.All(char.IsAsciiDigit) && path.Length > 0;
            var query = System.Web.HttpUtility.ParseQueryString(address.Query);
            Ui.Post(() => _ = _page.TryAsync(() => DoAsync(path[MessagePage.Action.Length..], long.TryParse(query["m"], out var message) ? message : 0, int.TryParse(query["i"], out var file) ? file : 0)));
            return false;
        }
        if (address.Scheme == Uri.UriSchemeMailto) Ui.Post(() => _shell.FromLink(address.OriginalString));
        else if (address.Scheme is "https" or "http") Ui.Post(() => Ui.OpenPage(address.AbsoluteUri));
        return false;
    }

    internal async Task DoAsync(string what, long id, int file)
    {
        if (_messages.FirstOrDefault(one => one.Id == id) is not { } message) return;
        switch (what)
        {
            case "open":
                _open.Add(id);
                await DrawAsync(id);
                break;
            case "fold":
                // The only message of a conversation stays open.
                if (_messages.Count < 2) return;
                _open.Remove(id);
                await DrawAsync(id);
                break;
            case "again":
                _problems.Remove(id);
                await DrawAsync(id);
                break;
            case "pictures":
                _pictures.Add(id);
                await DrawAsync(id);
                break;
            case "file": await OpenFileAsync(message, file); break;
            case "save": await SaveFileAsync(message, file); break;
            case "saveall": await SaveAllAsync(message); break;
        }
    }

    // ------------------------------------------------------------------------------------------------ attachments

    // What a double click would run: it is only saved, on purpose, never opened from here.
    private static readonly HashSet<string> Programs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".scr", ".pif", ".bat", ".cmd", ".msi", ".msp", ".msix", ".appx", ".appinstaller", ".application", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta", ".lnk", ".url", ".reg", ".cpl", ".jar", ".chm", ".scf", ".inf",
        ".iso", ".img", ".vhd", ".vhdx", ".library-ms", ".search-ms", ".settingcontent-ms", ".app", ".command", ".tool", ".workflow", ".pkg", ".dmg", ".scpt", ".terminal", ".webloc", ".fileloc", ".inetloc", ".sh", ".run", ".desktop", ".appimage", ".deb", ".rpm", ".py", ".pl", ".rb"
    };

    private (string Name, byte[] Data)? FileOf(Message message, int index)
    {
        if (!_parsed.TryGetValue(message.Id, out var parsed)) return null;
        lock (parsed)
            return MailRenderer.Attachments(parsed).FirstOrDefault(one => one.Index == index) is { } file && MailRenderer.Content(parsed, index) is { } data ? (SafeName(file.Name), data) : null;
    }

    internal static string SafeName(string name)
    {
        var clean = new string([.. name.Select(letter => letter < ' ' || "\\/:*?\"<>|".Contains(letter) || char.GetUnicodeCategory(letter) == System.Globalization.UnicodeCategory.Format ? '_' : letter)]).Trim().TrimEnd('.');
        if (clean.Length > 120) clean = clean[..80].TrimEnd() + Path.GetExtension(clean);
        return clean.Trim('_', '.', ' ').Length == 0 ? "file" : clean.TrimStart('.');
    }

    private async Task OpenFileAsync(Message message, int index)
    {
        if (await Task.Run(() => FileOf(message, index)) is not var (name, data)) return;
        if (Programs.Contains(Path.GetExtension(name)))
        {
            _page.Say(T("Diese Datei könnte ein Programm starten. Speichere sie nur, wenn du sie erwartest.", "This file could start a program. Save it only if you expect it."), isProblem: true);
            return;
        }
        var folder = Path.Combine(Core.Paths.OpenedFolder, Guid.NewGuid().ToString("N")[..8]);
        var path = Path.Combine(folder, name);
        await Task.Run(() =>
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(path, data);
            Mark(path);
            // A change in it would be lost: it is a copy.
            File.SetAttributes(path, FileAttributes.ReadOnly);
        });
        Ui.OpenExternal(path);
    }

    /// <summary>Tells the system that the file came by mail: Office opens it protected, and Windows and macOS ask before anything runs.</summary>
    private static void Mark(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows()) File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
            else if (OperatingSystem.IsMacOS()) MatMailDesktop.Core.Business.MacFile.Quarantine(path);
        }
        // A disk without such marks.
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { }
    }

    private async Task SaveAsync(string name, byte[] data)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage || await storage.SaveFilePickerAsync(new FilePickerSaveOptions { SuggestedFileName = name, DefaultExtension = Path.GetExtension(name).TrimStart('.'), ShowOverwritePrompt = true }) is not { } target) return;
        await using (var stream = await target.OpenWriteAsync()) await stream.WriteAsync(data);
        if (target.TryGetLocalPath() is { } path) Mark(path);
        _page.Say(F("Gespeichert: {0}", "Saved: {0}", target.Name));
    }

    private async Task SaveFileAsync(Message message, int index)
    {
        if (await Task.Run(() => FileOf(message, index)) is var (name, data)) await SaveAsync(name, data);
    }

    private async Task SaveAllAsync(Message message)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage || !_parsed.TryGetValue(message.Id, out var parsed) || await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = T("Wohin?", "Where to?") }) is not [var folder] || folder.TryGetLocalPath() is not { } path) return;
        var count = 0;
        await Task.Run(() =>
        {
            int files;
            lock (parsed) files = MailRenderer.Attachments(parsed).Count;
            for (var i = 0; i < files; i++)
                if (FileOf(message, i) is var (name, data))
                {
                    var target = FreeName(path, name);
                    File.WriteAllBytes(target, data);
                    Mark(target);
                    count++;
                }
        });
        _page.Say(Words.Count(count, T("Eine Datei gespeichert", "One file saved"), T("{0} Dateien gespeichert", "{0} files saved")));
    }

    /// <summary>Nothing that is there is overwritten.</summary>
    internal static string FreeName(string folder, string name)
    {
        var target = Path.Combine(folder, name);
        for (var i = 2; File.Exists(target); i++) target = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}");
        return target;
    }

    public Task SaveMessageAsync(Message message) => _page.TryAsync(async () => await SaveAsync(SafeName((message.Subject.Length > 0 ? message.Subject : "MatMail") + ".eml"), await Core.RawAsync(message, _left.Token)));

    // ------------------------------------------------------------------------------------------------ the buttons

    private void DrawBar(int count)
    {
        var last = Last;
        var canAnswer = count == 1 && last is { IsDraft: false };
        var isDraft = count == 1 && last is { IsDraft: true };
        var isStarred = _messages.Any(message => message.IsStarred);
        var drawn = $"{count > 0}|{canAnswer}|{isDraft}|{isStarred}|{_page.Place?.Kind}";
        if (drawn == _drawnBar) return;
        _drawnBar = drawn;
        _bar.Children.Clear();
        _top.IsVisible = count > 0;
        if (count == 0) return;
        if (isDraft) _bar.Children.Add(Ui.Button("edit", T("Weiterschreiben", "Continue writing"), () => _ = _page.ContinueAsync(), isPrimary: true));
        if (canAnswer)
        {
            _bar.Children.Add(Ui.Button("reply", T("Antworten", "Reply"), () => _ = _page.AnswerAsync(AnswerMode.Reply)));
            _bar.Children.Add(Ui.Icon("reply-all", T("Allen antworten", "Reply to all"), () => _ = _page.AnswerAsync(AnswerMode.ReplyAll)));
            _bar.Children.Add(Ui.Icon("forward", T("Weiterleiten", "Forward"), () => _ = _page.AnswerAsync(AnswerMode.Forward)));
        }
        List<Control> right = [];
        var kind = _page.Place?.Kind;
        if (kind is not (FolderKind.Archive or FolderKind.Trash or FolderKind.Sent or FolderKind.Drafts)) right.Add(Ui.Icon("archive", T("Archivieren (E)", "Archive (E)"), _page.Archive));
        right.Add(Ui.Icon("trash", kind is FolderKind.Trash or FolderKind.Junk ? T("Endgültig löschen (Entf)", "Delete for good (Del)") : T("Löschen (Entf)", "Delete (Del)"), _page.Delete));
        right.Add(Ui.Icon("folder-move", T("Verschieben (V)", "Move (V)"), _page.Move));
        var star = Ui.Icon("star", isStarred ? T("Markierung entfernen (S)", "Remove the star (S)") : T("Markieren (S)", "Star (S)"), _page.ToggleStar);
        if (isStarred && star.Content is MatIcon icon) { icon.IsFilled = true; icon.Use(MatIcon.ForegroundProperty, "Mat.Warning"); }
        right.Add(star);
        var more = new Button { Content = new MatIcon { Icon = "more-horizontal", Size = 18 }, Flyout = new MatFreshMenu(() => _page.MessageMenu(isWhole: false)) { Placement = PlacementMode.BottomEdgeAlignedRight } }.Themed("MatButton.Icon").Named(T("Mehr", "More"));
        ToolTip.SetTip(more, T("Mehr", "More"));
        right.Add(more);
        if (_bar.Children.Count > 0) MatActionBar.SetSeparated(right[0], true);
        _bar.Children.AddRange(right);
    }

    public void Dispose()
    {
        _left.Cancel();
        _shell.Pages.Remove(_place);
    }
}
