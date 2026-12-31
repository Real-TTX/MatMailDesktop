using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MatDesktop;
using MatMailDesktop.Core.Business;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Sources;
using MatMailDesktop.Dialogs;
using MatMailDesktop.Pages;

namespace MatMailDesktop.Mail;

/// <summary>The conversations of a place, and beside them the one that is chosen.</summary>
internal sealed class MailPage : WindowPage
{
    private const int Step = 100;
    private readonly TextBlock _title = Ui.Text("", "MatText.PageTitle", wraps: false), _count = Ui.Text("", "MatText.Muted", wraps: false), _said = Ui.Text("");
    private readonly ObservableCollection<Conversation> _rows = [];
    private readonly ListBox _list = new() { SelectionMode = SelectionMode.Multiple };
    private readonly ContentControl _empty = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly ToggleButton _all, _unread;
    private readonly Button _keep, _undo;
    private readonly Border _note;
    private readonly DispatcherTimer _noteEnds = new();
    private readonly ReaderView _reader;
    private Action? _back, _lastBack;
    private string? _wanted;
    private int _shown = Step, _round;
    private bool _isShowing, _onlyUnread;

    public MailPage(MainWindow window, MailPlace place) : base(window)
    {
        Place = place;
        _reader = new ReaderView(window.Shell, this);
        _all = MatOptions.Segment(T("Alle", "All"));
        _unread = MatOptions.Segment(T("Ungelesen", "Unread"));
        _all.Click += (_, _) => Filter(false);
        _unread.Click += (_, _) => Filter(true);
        _all.IsChecked = true;
        _keep = Ui.Icon("plus", T("Suche merken", "Save this search"), () => window.Open(MainWindow.Search, () => new ViewPage(window, new SavedView { Query = Place.View.Query })));
        var more = new Button { Content = new MatIcon { Icon = "more-horizontal", Size = 18 }, Flyout = new MatFreshMenu(PlaceMenu) { Placement = PlacementMode.BottomEdgeAlignedRight } }.Themed("MatButton.Icon").Named(T("Mehr", "More"));
        ToolTip.SetTip(more, T("Mehr", "More"));
        var head = new StackPanel
        {
            Margin = new Thickness(18, 16, 12, 10), Spacing = 10,
            Children =
            {
                new DockPanel { Children = { more.Docked(Dock.Right), _keep.Docked(Dock.Right), new StackPanel { Children = { _title, _count } } } },
                new Panel { HorizontalAlignment = HorizontalAlignment.Left, Children = { MatOptions.Segments(T("Anzeigen", "Show"), _all, _unread) } }
            }
        };

        _list.Themed("MatList").Named(T("Unterhaltungen", "Conversations"));
        _list.ItemContainerTheme = Ui.Theme("MatChoiceRow");
        _list.Padding = new Thickness(10, 0, 10, 10);
        _list.ItemsSource = _rows;
        // A reader of the screen reads the name of the row, not what the program calls it.
        _list.ContainerPrepared += (_, e) => { if (e.Container.DataContext is Conversation one) Avalonia.Automation.AutomationProperties.SetName(e.Container, ConversationRow.NameOf(one, Place.Kind)); };
        _list.ItemTemplate = new FuncDataTemplate<Conversation>((one, _) => one is null ? null : ConversationRow.Draw(one, Place.Kind, IsMixed ? Core.Account(one.Account)?.Title : null), supportsRecycling: false);
        _list.SelectionChanged += (_, _) => { if (!_isShowing) ShowChosen(); };
        _list.DoubleTapped += (_, _) => _ = ContinueAsync();
        _list.AddHandler(ContextRequestedEvent, OnMenu, RoutingStrategies.Bubble, handledEventsToo: true);
        _list.AddHandler(ScrollViewer.ScrollChangedEvent, OnScroll);

        _undo = Ui.Link(T("Rückgängig", "Undo"), Undo);
        _note = new Border { Margin = new Thickness(12, 0, 12, 12), Padding = new Thickness(14, 9), IsVisible = false, Child = new DockPanel { Children = { Ui.Icon("x", T("Ausblenden", "Hide"), HideNote).Docked(Dock.Right), _undo.Docked(Dock.Right), _said } } }
            .Use(Border.BackgroundProperty, "Mat.Surface3").Use(Border.CornerRadiusProperty, "Mat.RadiusLg");
        _said.VerticalAlignment = VerticalAlignment.Center;
        _noteEnds.Tick += (_, _) => HideNote();

        var left = new Border { Child = new DockPanel { Children = { head.Docked(Dock.Top), _note.Docked(Dock.Bottom), new Panel { Children = { _list, _empty } } } } }.Use(Border.BackgroundProperty, "Mat.Surface");
        // A thin line; what the mouse takes is wider.
        (left.BorderThickness, left.ClipToBounds) = (new Thickness(0, 0, 1, 0), true);
        left.Use(Border.BorderBrushProperty, "Mat.Border");
        var splitter = new GridSplitter { Width = 9, MinWidth = 0, ZIndex = 1, Background = Brushes.Transparent, ResizeDirection = GridResizeDirection.Columns, Cursor = new Cursor(StandardCursorType.SizeWestEast), Focusable = false };
        splitter.Named(T("Breite der Liste", "Width of the list"));
        splitter.Margin = new Thickness(-4, 0);
        var grid = new Grid { ColumnDefinitions = { new ColumnDefinition(Math.Clamp(Core.Settings.Read().ListWidth, 300, 700), GridUnitType.Pixel) { MinWidth = 300, MaxWidth = 700 }, new ColumnDefinition(GridLength.Auto), new ColumnDefinition(1, GridUnitType.Star) { MinWidth = 340 } }, Children = { left, splitter, _reader } };
        Grid.SetColumn(splitter, 1);
        Grid.SetColumn(_reader, 2);
        splitter.DragCompleted += (_, _) => Core.Settings.Update(settings => settings with { ListWidth = Math.Round(grid.ColumnDefinitions[0].ActualWidth) });
        // In a narrow window the message has the first right to the room.
        void Fit() => grid.ColumnDefinitions[0].Width = new GridLength(Math.Clamp(Math.Min(Core.Settings.Read().ListWidth, Bounds.Width - 510), 300, 700));
        SizeChanged += (_, _) => Fit();
        Content = grid;
        Show(place);
    }

    public MailPlace Place { get; set; }
    public IReadOnlyList<Conversation> Rows => _rows;
    internal ReaderView Reader => _reader;
    internal string Said => _note.IsVisible ? _said.Text ?? "" : "";
    /// <summary>Ends when what was asked for last is on the screen (tests).</summary>
    internal Task Shown { get; private set; } = Task.CompletedTask;

    /// <summary>Mail of more than one account.</summary>
    private bool IsMixed => Place.Folder is null && Core.Accounts.Count > 1;

    private MailView View => Place.View with { Query = _onlyUnread ? (Place.View.Query + " is:unread").Trim() : Place.View.Query };

    public void Show(MailPlace place)
    {
        Place = place;
        _shown = Step;
        _isShowing = true;
        _list.SelectedItems?.Clear();
        _isShowing = false;
        _reader.Show(null, place.Kind);
        _keep.IsVisible = place.Key == MainWindow.Search;
        Refresh();
    }

    private void Filter(bool isUnread)
    {
        (_onlyUnread, _all.IsChecked, _unread.IsChecked, _shown) = (isUnread, !isUnread, isUnread, Step);
        Refresh();
    }

    public override void Refresh() => Shown = RefreshAsync();

    private async Task RefreshAsync()
    {
        var round = ++_round;
        var (view, count) = (View, _shown);
        _title.Text = Place.Title;
        try
        {
            var (rows, sum) = await Task.Run(() => (Core.Store.Conversations(view, 0, count), Core.Store.Count(view)), Left);
            if (round != _round || Left.IsCancellationRequested) return;
            Put(rows);
            _count.Text = Words.Count(sum.Conversations, T("1 Unterhaltung", "1 conversation"), T("{0:N0} Unterhaltungen", "{0:N0} conversations")) + (sum.Unread > 0 && !_onlyUnread ? " · " + F("{0:N0} ungelesen", "{0:N0} unread", sum.Unread) : "");
            _empty.Content = rows.Count > 0 ? null : Empty();
            _empty.IsVisible = rows.Count == 0;
        }
        catch (OperationCanceledException) { }
    }

    private MatEmptyState Empty() => Place.Key == MainWindow.Search ? new("search", T("Nichts gefunden", "Nothing found"), T("Versuch es mit weniger Wörtern.", "Try fewer words."))
        : _onlyUnread ? new("check", T("Alles gelesen", "All read"), T("Hier ist nichts Ungelesenes.", "There is nothing unread here."))
        : Core.Accounts.Any(account => Core.Status(account).State == SourceState.Connecting) ? new("refresh", T("Wird geladen …", "Loading …"), T("Die ersten Nachrichten kommen gleich.", "The first messages come in a moment."))
        : new(Place.Kind == FolderKind.Inbox ? "inbox" : "mail", T("Hier ist nichts", "Nothing here"), Place.Kind == FolderKind.Inbox ? T("Dein Posteingang ist leer.", "Your inbox is empty.") : T("Dieser Ordner ist leer.", "This folder is empty."));

    /// <summary>Changes only the lines that are different: the place in the list and what is chosen stay.</summary>
    private void Put(IReadOnlyList<Conversation> rows)
    {
        List<string> chosen = [.. Chosen.Select(one => one.Key)];
        _isShowing = true;
        for (var i = 0; i < rows.Count; i++)
        {
            if (i < _rows.Count && _rows[i].Key == rows[i].Key)
            {
                if (!IsSame(_rows[i], rows[i])) _rows[i] = rows[i];
                continue;
            }
            for (var j = i + 1; j < _rows.Count; j++)
                if (_rows[j].Key == rows[i].Key) { _rows.RemoveAt(j); break; }
            _rows.Insert(i, rows[i]);
        }
        while (_rows.Count > rows.Count) _rows.RemoveAt(_rows.Count - 1);
        if (_wanted is not null && _rows.Any(one => one.Key == _wanted)) (chosen, _wanted) = ([_wanted], null);
        var now = _rows.Where(one => chosen.Contains(one.Key)).ToList();
        if (!now.SequenceEqual(Chosen))
        {
            _list.SelectedItems!.Clear();
            foreach (var one in now) _list.SelectedItems.Add(one);
        }
        _isShowing = false;
        ShowChosen(isRefresh: true);
    }

    private static bool IsSame(Conversation a, Conversation b) => a.Newest == b.Newest && a.Count == b.Count && a.Unread == b.Unread && a.IsStarred == b.IsStarred && a.HasAttachments == b.HasAttachments && a.People.SequenceEqual(b.People);

    public IReadOnlyList<Conversation> Chosen => [.. (_list.SelectedItems ?? Array.Empty<object>()).OfType<Conversation>()];

    /// <summary>Opens a conversation, also one that comes into the list only now.</summary>
    public void Choose(string key)
    {
        if (_rows.FirstOrDefault(one => one.Key == key) is { } known)
        {
            _list.SelectedItem = known;
            _list.ScrollIntoView(known);
        }
        else _wanted = key;
    }

    private void ShowChosen(bool isRefresh = false)
    {
        var chosen = Chosen;
        if (chosen.Count == 1) _reader.Show(chosen[0], Place.Kind, isRefresh);
        else _reader.ShowMany(chosen.Count);
    }

    public void TakeFocus()
    {
        if (_list.SelectedItem is null && _rows.Count > 0) _list.SelectedIndex = 0;
        if (_list.SelectedItem is { } item && _list.ContainerFromItem(item) is { } row) row.Focus(NavigationMethod.Directional);
        else _list.Focus();
    }

    private void OnScroll(object? sender, ScrollChangedEventArgs e)
    {
        if (e.Source is not ScrollViewer view || _rows.Count < _shown || view.Offset.Y + view.Viewport.Height < view.Extent.Height - 600) return;
        _shown += Step;
        Refresh();
    }

    // ------------------------------------------------------------------------------------------------ what one can do

    /// <summary>The messages of the chosen conversations that lie in this place; an answer in "Sent" stays there when its conversation is archived.</summary>
    internal IReadOnlyList<Message> Targets()
    {
        var all = Chosen.SelectMany(one => Core.Store.Thread(one.Account, one.Thread, Place.Kind)).ToList();
        var here = Place.View.Folders.Count > 0 ? all.Where(message => Place.View.Folders.Contains(message.Folder)).ToList() : Place.View.Kinds.Count > 0 ? all.Where(message => Place.View.Kinds.Contains(message.FolderKind)).ToList()
            : all.Where(message => message.FolderKind is not (FolderKind.Sent or FolderKind.Drafts)).ToList();
        return here.Count > 0 ? here : all;
    }

    /// <summary>Runs an action that takes the conversations out of the list; the next one is chosen then.</summary>
    private void Take(Func<IReadOnlyList<Message>, Action?> act, string one, string many)
    {
        var (chosen, targets) = (Chosen, Targets());
        if (targets.Count == 0) return;
        var last = _rows.IndexOf(chosen[^1]);
        var next = _rows.Skip(last + 1).Concat(_rows.Take(last).Reverse()).FirstOrDefault(row => !chosen.Contains(row));
        if (act(targets) is not { } back)
        {
            Say(T("Das geht hier nicht.", "That does not work here."), isProblem: true);
            return;
        }
        if (chosen.Count == 1) _wanted = next?.Key;
        Say(Words.Count(chosen.Count, one, many), _lastBack = back, TimeSpan.FromSeconds(10));
        Refresh();
    }

    public void Archive() => Take(Core.Archive, T("Archiviert", "Archived"), T("{0} Unterhaltungen archiviert", "{0} conversations archived"));

    public async void Delete()
    {
        if (Place.Kind is not (FolderKind.Trash or FolderKind.Junk)) { Take(Core.Delete, T("In den Papierkorb gelegt", "Moved to the trash"), T("{0} Unterhaltungen in den Papierkorb gelegt", "{0} conversations moved to the trash")); return; }
        var targets = Targets();
        if (targets.Count == 0 || !await ConfirmDialog.AskAsync(Window, T("Endgültig löschen?", "Delete for good?"), Words.Count(targets.Count, T("Diese Nachricht ist dann weg.", "This message is gone then."), T("{0} Nachrichten sind dann weg.", "{0} messages are gone then.")), T("Löschen", "Delete"), isDestructive: true)) return;
        Core.Erase(targets);
        Refresh();
    }

    public void Spam()
    {
        if (Place.Kind == FolderKind.Junk) Take(Core.NotSpam, T("In den Posteingang gelegt", "Moved to the inbox"), T("{0} Unterhaltungen in den Posteingang gelegt", "{0} conversations moved to the inbox"));
        else Take(Core.Spam, T("Als Spam gemeldet", "Reported as spam"), T("{0} Unterhaltungen als Spam gemeldet", "{0} conversations reported as spam"));
    }

    public void ToggleRead()
    {
        var targets = Targets();
        if (targets.Count == 0) return;
        var isRead = targets.Any(message => !message.IsRead);
        _reader.Forget();
        Core.MarkRead(isRead ? targets : Chosen.Count == 1 ? [targets[^1]] : targets, isRead);
    }

    public void ToggleStar()
    {
        var targets = Targets();
        if (targets.Count == 0) return;
        var isStarred = !targets.Any(message => message.IsStarred);
        Core.Star(isStarred && Chosen.Count == 1 ? [targets[^1]] : targets, isStarred);
    }

    public async void Move()
    {
        var targets = Targets();
        if (targets.Count == 0 || await MoveDialog.AskAsync(Window, Core, targets) is not { } choice) return;
        try
        {
            var back = await Core.MoveAsync(targets, choice.Folder, choice.KeepsOriginal, Left);
            Say(choice.KeepsOriginal ? F("Kopiert nach {0}", "Copied to {0}", choice.Folder.Title) : F("Verschoben nach {0}", "Moved to {0}", choice.Folder.Title), _lastBack = back, TimeSpan.FromSeconds(10));
            Refresh();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (WordsOf(exception) is { } words) Say(words, isProblem: true);
        }
    }

    public Task AnswerAsync(AnswerMode mode) => _reader.Last is { } message ? AnswerAsync(message, mode) : Task.CompletedTask;

    public Task AnswerAsync(Message message, AnswerMode mode) => TryAsync(() => Window.Shell.AnswerAsync(message, mode, Left));

    /// <summary>A draft is written on.</summary>
    public Task ContinueAsync() => _reader.Last is { IsDraft: true } draft ? TryAsync(() => Window.Shell.ContinueAsync(draft, Left)) : Task.CompletedTask;

    internal async Task TryAsync(Func<Task> work)
    {
        try { await work(); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (WordsOf(exception) is { } words && !Left.IsCancellationRequested) Say(words, isProblem: true);
        }
    }

    private void Undo()
    {
        var back = _back;
        HideNote();
        _lastBack = null;
        back?.Invoke();
    }

    /// <summary>A sentence below the list, with the way back if there is one.</summary>
    public void Say(string words, Action? back = null, TimeSpan? time = null, bool isProblem = false)
    {
        (_said.Text, _back, _undo.IsVisible, _note.IsVisible) = (words, back, back is not null, true);
        _said.Use(TextBlock.ForegroundProperty, isProblem ? "Mat.Danger" : "Mat.Text");
        _noteEnds.Stop();
        _noteEnds.Interval = time is { } some && some > TimeSpan.FromSeconds(1) ? some : TimeSpan.FromSeconds(8);
        _noteEnds.Start();
    }

    private void HideNote()
    {
        _noteEnds.Stop();
        (_note.IsVisible, _back) = (false, null);
    }

    // ------------------------------------------------------------------------------------------------ menus and keys

    private void OnMenu(object? sender, ContextRequestedEventArgs e)
    {
        if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not { DataContext: Conversation one } row) return;
        if (!Chosen.Contains(one)) _list.SelectedItem = one;
        new MatFreshMenu(() => MessageMenu(isWhole: true)).ShowAt(row, showAtPointer: e.TryGetPosition(row, out _));
        e.Handled = true;
    }

    /// <summary>What one can do with the chosen conversations.</summary>
    /// <param name="isWhole">False beside the buttons of the reader: only what they do not have.</param>
    internal IEnumerable<Control> MessageMenu(bool isWhole)
    {
        var targets = Targets();
        if (targets.Count == 0) yield break;
        if (isWhole)
        {
            if (Chosen.Count == 1 && _reader.Last is { IsDraft: false })
            {
                yield return Ui.MenuItem("reply", T("Antworten", "Reply"), () => _ = AnswerAsync(AnswerMode.Reply));
                yield return Ui.MenuItem("reply-all", T("Allen antworten", "Reply to all"), () => _ = AnswerAsync(AnswerMode.ReplyAll));
                yield return Ui.MenuItem("forward", T("Weiterleiten", "Forward"), () => _ = AnswerAsync(AnswerMode.Forward));
                yield return new Separator();
            }
            if (Place.Kind is not (FolderKind.Archive or FolderKind.Trash or FolderKind.Sent or FolderKind.Drafts)) yield return Ui.MenuItem("archive", T("Archivieren", "Archive"), Archive);
            yield return Ui.MenuItem("folder-move", T("Verschieben …", "Move …"), Move);
            yield return Ui.MenuItem("trash", Place.Kind is FolderKind.Trash or FolderKind.Junk ? T("Endgültig löschen …", "Delete for good …") : T("Löschen", "Delete"), Delete);
            yield return new Separator();
        }
        yield return targets.Any(message => !message.IsRead) ? Ui.MenuItem("mail-open", T("Als gelesen markieren", "Mark as read"), ToggleRead) : Ui.MenuItem("mail", T("Als ungelesen markieren", "Mark as unread"), ToggleRead);
        if (isWhole) yield return Ui.MenuItem("star", targets.Any(message => message.IsStarred) ? T("Markierung entfernen", "Remove the star") : T("Markieren", "Star"), ToggleStar);
        if (Place.Kind is not (FolderKind.Sent or FolderKind.Drafts)) yield return Ui.MenuItem("spam", Place.Kind == FolderKind.Junk ? T("Kein Spam", "Not spam") : T("Als Spam melden", "Report as spam"), Spam);
        if (Chosen.Count == 1 && _reader.Last is { } last)
        {
            yield return new Separator();
            yield return Ui.MenuItem("download", T("Als Datei speichern …", "Save as a file …"), () => _ = _reader.SaveMessageAsync(last));
        }
    }

    private IEnumerable<Control> PlaceMenu()
    {
        yield return Ui.MenuItem("mail-open", T("Alle als gelesen markieren", "Mark all as read"), () =>
        {
            var view = View;
            _ = TryAsync(async () => Core.MarkRead(await Task.Run(() => Core.Store.Messages(view with { Query = (view.Query + " is:unread").Trim() }), Left), isRead: true));
        });
        yield return Ui.MenuItem("refresh", T("Jetzt abrufen", "Check now"), Core.Refresh);
        if (Window.Where.StartsWith("view:", StringComparison.Ordinal) && Core.Store.Records<SavedView>().FirstOrDefault(view => "view:" + view.Id == Window.Where) is { } saved)
        {
            yield return new Separator();
            yield return Ui.MenuItem("edit", T("Suche bearbeiten …", "Edit the search …"), () => Window.Open(Window.Where, () => new ViewPage(Window, saved)));
        }
        if (Place.Folder is not { } folder) yield break;
        yield return new Separator();
        if (folder.Kind is FolderKind.Trash or FolderKind.Junk)
            yield return Ui.MenuItem("trash", folder.Kind == FolderKind.Trash ? T("Papierkorb leeren …", "Empty the trash …") : T("Spam leeren …", "Empty spam …"), async () =>
            {
                if (await ConfirmDialog.AskAsync(Window, F("{0} leeren?", "Empty {0}?", folder.Title), T("Alles darin wird endgültig gelöscht.", "Everything in it is deleted for good."), T("Leeren", "Empty"), isDestructive: true)) Core.EmptyFolder(folder);
            });
        if (!folder.CanEdit) yield break;
        yield return Ui.MenuItem("plus", folder.Kind == FolderKind.Custom ? T("Neuer Unterordner …", "New subfolder …") : T("Neuer Ordner …", "New folder …"), async () =>
        {
            if (await NameDialog.AskAsync(Window, T("Neuer Ordner", "New folder"), T("Name", "Name"), "") is { } name) Core.MakeFolder(folder.Account, folder.Mailbox, folder.Kind == FolderKind.Custom ? folder : null, name);
        });
        if (folder.Kind != FolderKind.Custom) yield break;
        yield return Ui.MenuItem("edit", T("Umbenennen …", "Rename …"), async () =>
        {
            if (await NameDialog.AskAsync(Window, T("Ordner umbenennen", "Rename the folder"), T("Name", "Name"), folder.Name) is { } name && name != folder.Name) Core.RenameFolder(folder, name);
        });
        yield return Ui.MenuItem("trash", T("Ordner löschen …", "Delete the folder …"), async () =>
        {
            if (!await ConfirmDialog.AskAsync(Window, F("„{0}“ löschen?", "Delete “{0}”?", folder.Name), T("Die Nachrichten darin werden mit gelöscht.", "The messages in it are deleted as well."), T("Löschen", "Delete"), isDestructive: true)) return;
            Core.DeleteFolder(folder);
            Window.Go(MainWindow.Inbox);
        });
    }

    internal bool Press(Key key, KeyModifiers held, KeyModifiers command)
    {
        if (held == command)
        {
            if (key == Key.R) _ = AnswerAsync(AnswerMode.Reply);
            else if (key == Key.Z && _lastBack is { } back) { HideNote(); _lastBack = null; back(); }
            else return false;
            return true;
        }
        if (held == (command | KeyModifiers.Shift))
        {
            if (key == Key.R) _ = AnswerAsync(AnswerMode.ReplyAll);
            else if (key == Key.F) _ = AnswerAsync(AnswerMode.Forward);
            else return false;
            return true;
        }
        if (held != KeyModifiers.None) return false;
        switch (key)
        {
            case Key.Delete or Key.Back: Delete(); return true;
            case Key.E: Archive(); return true;
            case Key.S: ToggleStar(); return true;
            case Key.U: ToggleRead(); return true;
            case Key.V: Move(); return true;
            case Key.J: GoOn(1); return true;
            case Key.K: GoOn(-1); return true;
            case Key.R: _ = AnswerAsync(AnswerMode.Reply); return true;
            case Key.A: _ = AnswerAsync(AnswerMode.ReplyAll); return true;
            case Key.F: _ = AnswerAsync(AnswerMode.Forward); return true;
            case Key.Enter: _ = ContinueAsync(); return true;
            default: return false;
        }
    }

    private void GoOn(int by)
    {
        if (_rows.Count == 0) return;
        _list.SelectedIndex = Math.Clamp((_list.SelectedItem is null ? by > 0 ? -1 : _rows.Count : _list.SelectedIndex) + by, 0, _rows.Count - 1);
        _list.ScrollIntoView(_list.SelectedIndex);
        TakeFocus();
    }

    public override void Leave()
    {
        base.Leave();
        _noteEnds.Stop();
        _reader.Dispose();
    }
}
