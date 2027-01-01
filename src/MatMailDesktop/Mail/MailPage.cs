using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Selection;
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
using MatMailDesktop.Core.Store;
using MatMailDesktop.Dialogs;
using MatMailDesktop.Pages;

namespace MatMailDesktop.Mail;

/// <summary>The conversations of a place, and beside them the one that is chosen.</summary>
internal sealed class MailPage : WindowPage
{
    private const int Step = 100, Most = 2000;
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
    private bool _isShowing, _onlyUnread, _isChoosing;
    private int _total;
    private readonly WrapPanel _filters = new() { IsVisible = false };
    private (Conversation One, Point At, bool IsPick, IPointer Pointer)? _press;
    private MailDrag? _drag;
    /// <summary>Where a range begins.</summary>
    private string? _anchor;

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
                new Panel { HorizontalAlignment = HorizontalAlignment.Left, Children = { MatOptions.Segments(T("Anzeigen", "Show"), _all, _unread) } },
                _filters
            }
        };

        _list.Themed("MatList").Named(T("Unterhaltungen", "Conversations"));
        _list.ItemContainerTheme = Ui.Theme("MatChoiceRow");
        _list.Padding = new Thickness(10, 0, 10, 10);
        _list.ItemsSource = _rows;
        // A reader of the screen reads the name of the row, not what the program calls it.
        _list.ContainerPrepared += (_, e) => { if (e.Container.DataContext is Conversation one) Avalonia.Automation.AutomationProperties.SetName(e.Container, ConversationRow.NameOf(one, Place.Kind)); };
        _list.ItemTemplate = new FuncDataTemplate<Conversation>((one, _) => one is null ? null : ConversationRow.Draw(this, one, Place.Kind, IsMixed ? Core.Account(one.Account)?.Title : null), supportsRecycling: false);
        _list.SelectionChanged += (_, _) => { if (!_isShowing) { IsChoosing = Chosen.Count > 1; ShowChosen(); } };
        _list.DoubleTapped += (_, e) => { if (!IsPick(e.Source)) _ = ContinueAsync(); };
        _list.AddHandler(PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel);
        _list.AddHandler(PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel);
        _list.AddHandler(PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel);
        _list.PointerCaptureLost += (_, _) => EndDrag();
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
        (IsChoosing, _anchor) = (false, null);
        EndDrag();
        _reader.Show(null, place.Kind);
        DrawFilters();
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
            _total = sum.Conversations;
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
        var chosen = Chosen.Select(one => one.Key).ToHashSet(StringComparer.Ordinal);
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
        if (_wanted is not null && _rows.Any(one => one.Key == _wanted)) (chosen, _wanted, IsChoosing) = ([_wanted], null, false);
        var now = _rows.Where(one => chosen.Contains(one.Key)).ToList();
        if (_list.SelectedItems!.Count != now.Count || !chosen.SetEquals(Chosen.Select(one => one.Key)))
        {
            _list.SelectedItems!.Clear();
            foreach (var one in now) _list.SelectedItems.Add(one);
        }
        _isShowing = false;
        IsChoosing = now.Count > (IsChoosing ? 0 : 1);
        ShowChosen(isRefresh: true);
    }

    private static bool IsSame(Conversation a, Conversation b) => a.Newest == b.Newest && a.Count == b.Count && a.Unread == b.Unread && a.IsStarred == b.IsStarred && a.HasAttachments == b.HasAttachments && a.People.SequenceEqual(b.People);

    public IReadOnlyList<Conversation> Chosen => [.. (_list.SelectedItems ?? Array.Empty<object>()).OfType<Conversation>()];

    /// <summary>Opens a conversation, also one that comes into the list only now.</summary>
    public void Choose(string key)
    {
        if (_rows.FirstOrDefault(one => one.Key == key) is { } known)
        {
            ChooseOnly(known);
            _list.ScrollIntoView(known);
        }
        else _wanted = key;
    }

    /// <summary>Somebody is putting conversations together: none of them is opened meanwhile. Opening one with a click ends it.</summary>
    public bool IsChoosing
    {
        get => _isChoosing;
        private set
        {
            if (_isChoosing == value) return;
            _isChoosing = value;
            ChoosingChanged?.Invoke();
        }
    }

    internal event Action? ChoosingChanged;

    /// <summary>Changes what is chosen in one step.</summary>
    private void Choose(Action<ISelectionModel> change, bool isChoosing)
    {
        _isShowing = true;
        using (_list.Selection.BatchUpdate()) change(_list.Selection);
        _isShowing = false;
        IsChoosing = isChoosing && _list.Selection.Count > 0;
        ShowChosen();
    }

    private void ChooseOnly(Conversation one)
    {
        var at = _rows.IndexOf(one);
        if (at < 0) return;
        _anchor = one.Key;
        Choose(selection => { selection.Clear(); selection.Select(at); }, isChoosing: false);
    }

    /// <summary>The check box of a row: in or out, the others stay. What was only open is not one of them.</summary>
    internal void Pick(string key, bool isRange = false)
    {
        int At(string? wanted) => wanted is null ? -1 : _rows.ToList().FindIndex(row => row.Key == wanted);
        var (at, from) = (At(key), isRange ? At(_anchor) : -1);
        if (at < 0) return;
        Choose(selection =>
        {
            if (!IsChoosing) selection.Clear();
            if (from >= 0) selection.SelectRange(Math.Min(from, at), Math.Max(from, at));
            else if (IsChoosing && selection.IsSelected(at)) selection.Deselect(at);
            else selection.Select(at);
        }, isChoosing: true);
        _anchor = key;
    }

    public void ChooseAll() => Choose(selection => selection.SelectAll(), isChoosing: true);
    public void ChooseNone() => Choose(selection => selection.Clear(), isChoosing: false);

    /// <summary>How many there are, when everything in the list is chosen and the list shows only the first ones; else 0.</summary>
    internal int More => _rows.Count < _total && _total <= Most && _list.Selection.Count == _rows.Count ? _total : 0;

    internal async Task ChooseMoreAsync()
    {
        _shown = Most;
        await (Shown = RefreshAsync());
        ChooseAll();
    }

    private void ShowChosen(bool isRefresh = false)
    {
        var chosen = Chosen;
        if (chosen.Count == 1 && !IsChoosing) _reader.Show(chosen[0], Place.Kind, isRefresh);
        else _reader.ShowMany(chosen.Count);
    }

    public void TakeFocus()
    {
        if (_list.SelectedItem is null && _rows.Count > 0) ChooseOnly(_rows[0]);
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
    internal IReadOnlyList<Message> Targets(IReadOnlyList<Conversation>? of = null)
    {
        var all = (of ?? Chosen).SelectMany(one => Core.Store.Thread(one.Account, one.Thread, Place.Kind)).ToList();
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
        if (chosen.Count == 1 && !IsChoosing) _wanted = next?.Key;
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
        if (targets.Count > 0 && await MoveDialog.AskAsync(Window, Core, targets) is { } choice) await MoveAsync(targets, choice);
    }

    private async Task MoveAsync(IReadOnlyList<Message> targets, MoveChoice choice)
    {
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

    // ------------------------------------------------------------------------------------------------ the filters of a search

    private void DrawFilters()
    {
        _filters.Children.Clear();
        if (Place.Key == MainWindow.Search)
            foreach (var (text, rest) in SearchWords.Parts(Core, SearchFilter.Parse(Place.View.Query, SearchWords.Folders(Core))))
            {
                var words = Ui.Text(text, wraps: false);
                (words.MaxWidth, words.VerticalAlignment) = (200, VerticalAlignment.Center);
                var chip = new Button { Height = 28, MinHeight = 0, Padding = new Thickness(10, 0), Margin = new Thickness(0, 0, 6, 6), CornerRadius = new CornerRadius(14), Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { words, new MatIcon { Icon = "x", Size = 12 } } } }
                    .Named(F("Filter entfernen: {0}", "Remove the filter: {0}", text));
                chip.Use(FontSizeProperty, "Mat.FontSizeSm");
                ToolTip.SetTip(chip, T("Filter entfernen", "Remove the filter"));
                chip.Click += (_, _) => Window.Find(rest.Compose());
                _filters.Children.Add(chip);
            }
        _filters.IsVisible = _filters.Children.Count > 0;
    }

    // ------------------------------------------------------------------------------------------------ the mouse

    private static bool IsPick(object? source) => (source as Visual)?.FindAncestorOfType<PickArea>(includeSelf: true) is not null;

    /// <summary>A click counts when the button goes up again: until then it may become a drag, and a drag opens nothing and keeps what is chosen. With a key held down the list decides, as ever.</summary>
    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        _press = null;
        if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not { DataContext: Conversation one } || !e.GetCurrentPoint(_list).Properties.IsLeftButtonPressed) return;
        var (isPick, isMouse) = (IsPick(e.Source), e.Pointer.Type == PointerType.Mouse);
        if (!isPick && (!isMouse || e.KeyModifiers != KeyModifiers.None)) return;
        _press = (one, e.GetPosition(Window), isPick, e.Pointer);
        // A finger may want to scroll.
        if (isMouse) e.Pointer.Capture(_list);
        e.Handled = true;
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_press is not { } press || press.Pointer != e.Pointer) return;
        var at = e.GetPosition(Window);
        if (_drag is null)
        {
            if (Distance(at, press.At) < 6) return;
            if (e.Pointer.Type != PointerType.Mouse) { _press = null; return; }
            IReadOnlyList<Conversation> some = Chosen.Any(one => one.Key == press.One.Key) ? Chosen : [press.One];
            var targets = Targets(some);
            if (targets.Count == 0) { _press = null; return; }
            _drag = new MailDrag(Window, targets, some.Count > 1 ? T("Unterhaltungen", "Conversations") : press.One.Newest.Subject is { Length: > 0 } subject ? subject : T("(kein Betreff)", "(no subject)"), some.Count);
        }
        _drag.Move(at, e.KeyModifiers);
        _list.Cursor = _drag.Target is not null ? new Cursor(_drag.KeepsOriginal ? StandardCursorType.DragCopy : StandardCursorType.DragMove) : Cursor.Default;
        e.Handled = true;
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_press is not { } press || press.Pointer != e.Pointer) return;
        e.Handled = true;
        var at = e.GetPosition(Window);
        if (_drag is { } drag)
        {
            drag.Move(at, e.KeyModifiers);
            var (target, keeps, messages) = (drag.Target, drag.KeepsOriginal, drag.Messages);
            EndDrag();
            e.Pointer.Capture(null);
            if (target is not null) _ = MoveAsync(messages, new MoveChoice(target, keeps));
            return;
        }
        _press = null;
        e.Pointer.Capture(null);
        if (Distance(at, press.At) > 8) return;
        if (press.IsPick) { Pick(press.One.Key, e.KeyModifiers.HasFlag(KeyModifiers.Shift)); return; }
        // The line may have been drawn anew since.
        if (_rows.FirstOrDefault(row => row.Key == press.One.Key) is not { } one) return;
        ChooseOnly(one);
        _list.ContainerFromItem(one)?.Focus(NavigationMethod.Pointer);
    }

    private static double Distance(Point a, Point b) => Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));

    private void EndDrag()
    {
        _press = null;
        if (_drag is not { } drag) return;
        _drag = null;
        drag.Dispose();
        _list.Cursor = Cursor.Default;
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
            case Key.Escape when _drag is not null: EndDrag(); return true;
            case Key.Escape when IsChoosing: ChooseNone(); return true;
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
        ChooseOnly(_rows[Math.Clamp((_list.SelectedItem is null ? by > 0 ? -1 : _rows.Count : _list.SelectedIndex) + by, 0, _rows.Count - 1)]);
        _list.ScrollIntoView(_list.SelectedIndex);
        TakeFocus();
    }

    public override void Leave()
    {
        base.Leave();
        EndDrag();
        _noteEnds.Stop();
        _reader.Dispose();
    }
}
