using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using MatDesktop;
using MatMailDesktop.Core.Business;
using MatMailDesktop.Core.Models;

namespace MatMailDesktop.Dialogs;

/// <summary>A small window that asks for something: a title, the field, two buttons.</summary>
internal abstract class AskDialog : MatWindow
{
    protected AskDialog(string title, double width, string confirm, Action take)
    {
        (Title, Width, SizeToContent, CanResize, ShowInTaskbar) = (title, width, SizeToContent.Height, false, false);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Yes = new Button { Content = confirm, IsDefault = true, Theme = Ui.Theme("MatButton.Primary") };
        var no = new Button { Content = T("Abbrechen", "Cancel"), IsCancel = true };
        Yes.Click += (_, _) => take();
        no.Click += (_, _) => Close();
        Buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0), Children = { no, Yes } };
    }

    protected Button Yes { get; }
    protected StackPanel Buttons { get; }
    protected void Show(params Control[] content)
    {
        var column = new StackPanel { Margin = new Thickness(24, 22), Spacing = 12, Children = { Ui.Text(Title ?? "", "MatText.SectionTitle") } };
        column.Children.AddRange(content);
        column.Children.Add(Buttons);
        Content = column;
    }
}

/// <summary>Asks for a name.</summary>
internal sealed class NameDialog : AskDialog
{
    private readonly TextBox _box;

    private NameDialog(string title, string label, string value) : base(title, 420, T("Speichern", "Save"), () => { })
    {
        _box = new TextBox { Text = value, MaxLength = 100 }.Named(label);
        Yes.Click += (_, _) => { if (_box.Text?.Trim() is { Length: > 0 } name) Close(name); };
        Show(_box);
        Opened += (_, _) => { _box.Focus(); _box.SelectAll(); };
    }

    public static Task<string?> AskAsync(Window owner, string title, string label, string value) => new NameDialog(title, label, value).ShowDialog<string?>(owner);
}

/// <summary>Asks for a day and a time.</summary>
internal sealed class TimeDialog : AskDialog
{
    private TimeDialog() : base(T("Später senden", "Send later"), 420, T("Senden", "Send"), () => { })
    {
        var start = Words.Now.AddHours(1);
        var day = new MatDateField(T("Tag", "Day"));
        day.Show(DateOnly.FromDateTime(start));
        var time = new TextBox { Text = new DateTime(1, 1, 1, start.Hour, 0, 0).ToString("t", Culture), MinWidth = 110 }.Named(T("Uhrzeit", "Time"));
        var wrong = Ui.Text("").Use(TextBlock.ForegroundProperty, "Mat.Danger");
        wrong.IsVisible = false;
        Yes.Click += (_, _) =>
        {
            wrong.IsVisible = true;
            if (day.Value is not { } on || !TimeOnly.TryParse(time.Text, Culture, out var at)) wrong.Text = T("Schreib die Uhrzeit wie 8:30.", "Write the time like 8:30.");
            else if (on.ToDateTime(at) <= Words.Now) wrong.Text = T("Diese Zeit ist schon vorbei.", "That time has passed already.");
            else Close(new DateTimeOffset(on.ToDateTime(at)));
        };
        Show(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { day, time } }, wrong);
    }

    public static Task<DateTimeOffset?> AskAsync(Window owner) => new TimeDialog().ShowDialog<DateTimeOffset?>(owner);
}

internal sealed record MoveChoice(Folder Folder, bool KeepsOriginal);

/// <summary>Where to? The folders of the account, and the archives on this device.</summary>
internal sealed class MoveDialog : AskDialog
{
    private readonly IReadOnlyList<(Folder Folder, string Account, bool IsArchive)> _all;
    private readonly TextBox _search = new TextBox { Watermark = T("Ordner suchen", "Search folders") }.Themed("MatSearchBox").Named(T("Ordner suchen", "Search folders"));
    private readonly ListBox _list = new ListBox { Height = 340 }.Themed("MatList").Named(T("Ordner", "Folders"));
    private readonly CheckBox _copies = new() { Content = T("Original im Konto behalten", "Keep the original in the account"), IsVisible = false };

    internal MoveDialog(MatMailApp core, IReadOnlyList<Message> messages) : base(T("Verschieben", "Move"), 460, T("Verschieben", "Move"), () => { })
    {
        var account = messages.Select(message => message.Account).Distinct().ToList();
        var here = messages.Select(message => message.Folder).Distinct().ToList();
        // Between two accounts nothing is moved: out of several only an archive is left.
        _all = [.. from one in core.Accounts where one.IsArchive || account.Count == 1 && one.Id == account[0]
            from folder in core.Store.Folders(one.Id) where folder is { CanEdit: true, CanSelect: true } && folder.Kind != FolderKind.Drafts && !(here.Count == 1 && here[0] == folder.Id)
            select (folder, one.Title, one.IsArchive && !account.Contains(one.Id))];
        _list.ItemContainerTheme = Ui.Theme("MatChoiceRow");
        _search.TextChanged += (_, _) => Fill();
        _search.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is not (Key.Down or Key.Up) || _list.ItemCount == 0) return;
            _list.SelectedIndex = Math.Clamp(_list.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, _list.ItemCount - 1);
            _list.ScrollIntoView(_list.SelectedIndex);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        _list.SelectionChanged += (_, _) =>
        {
            Yes.IsEnabled = Chosen is not null;
            _copies.IsVisible = Chosen is { IsArchive: true };
        };
        _list.DoubleTapped += (_, _) => Take();
        Yes.Click += (_, _) => Take();
        Fill();
        Show(_search, _list, _copies);
        Opened += (_, _) => _search.Focus();
    }

    private (Folder Folder, string Account, bool IsArchive)? Chosen => (_list.SelectedItem as ListBoxItem)?.Tag is ValueTuple<Folder, string, bool> one ? one : null;

    private void Fill()
    {
        var text = (_search.Text ?? "").Trim();
        var many = _all.Select(one => one.Account).Distinct().Count() > 1;
        _list.ItemsSource = _all.Where(one => text.Length == 0 || one.Folder.Title.Contains(text, StringComparison.CurrentCultureIgnoreCase) || one.Folder.Path.Contains(text, StringComparison.CurrentCultureIgnoreCase)).Select(one =>
        {
            var row = new DockPanel();
            if (many) row.Children.Add(Ui.Text(one.Account, "MatText.Faint", wraps: false).Docked(Dock.Right));
            row.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(text.Length > 0 ? 0 : one.Folder.Depth * 16, 0, 0, 0), Children = { new MatIcon { Icon = one.IsArchive ? "hard-drive" : "folder", Size = 16 }, Ui.Text(one.Folder.Title, wraps: false) } });
            return new ListBoxItem { Tag = one, Content = row, Theme = Ui.Theme("MatChoiceRow") };
        }).ToList();
        _list.SelectedIndex = _list.ItemCount > 0 && text.Length > 0 ? 0 : -1;
        Yes.IsEnabled = Chosen is not null;
    }

    private void Take()
    {
        if (Chosen is { } one) Close(new MoveChoice(one.Folder, _copies.IsVisible && _copies.IsChecked == true));
    }

    public static Task<MoveChoice?> AskAsync(Window owner, MatMailApp core, IReadOnlyList<Message> messages) => new MoveDialog(core, messages).ShowDialog<MoveChoice?>(owner);
}
