using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using MatDesktop;
using MatMailDesktop.Core.Business;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Store;

namespace MatMailDesktop.Dialogs;

/// <summary>The fields of the search. It reads them from what stands in the search box and gives back what is to stand there.</summary>
internal sealed class FilterDialog : AskDialog
{
    private readonly MatFormFields _fields = new();
    private readonly TextBox _from = new(), _to = new(), _subject = new(), _words = new(), _without = new(), _file = new(), _larger = new(), _smaller = new();
    private readonly MatChoiceBox _place, _within;
    private readonly MatDateField _after, _before;
    private readonly CheckBox _has = new() { Content = T("Mit Anhang", "With an attachment") }, _unread = new() { Content = T("Ungelesen", "Unread") }, _starred = new() { Content = T("Markiert", "Starred") };
    private string _placeValue = "", _withinValue = "";

    internal FilterDialog(MatMailApp core, SearchFilter filter) : base(T("Suche filtern", "Filter the search"), 640, T("Suchen", "Search"), () => { })
    {
        _place = new MatChoiceBox(T("Wo", "Where")) { HorizontalAlignment = HorizontalAlignment.Stretch };
        _within = new MatChoiceBox(T("Zeitraum", "Period")) { HorizontalAlignment = HorizontalAlignment.Stretch };
        var any = T("Beliebig", "Any day");
        (_after, _before) = (new MatDateField(T("Ab", "From day"), any) { HorizontalAlignment = HorizontalAlignment.Stretch }, new MatDateField(T("Vor", "Before day"), any) { HorizontalAlignment = HorizontalAlignment.Stretch });
        foreach (var box in new[] { _place, _within }) box.Use(MinHeightProperty, "Mat.ControlHeight");
        _place.Chosen += value => _placeValue = value;
        _within.Chosen += value => _withinValue = value;
        _place.Fill(SearchWords.Places(core).Select(one => new MatChoice(one.Value, one.Text)));
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,16,*"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto,Auto") };
        void Add(string key, string label, Control control, int row, int column) => grid.Children.Add(_fields.Add(key, label, control).Cell(row, column * 2));
        Add("from", T("Von", "From"), _from, 0, 0);
        Add("to", T("An", "To"), _to, 0, 1);
        Add("subject", T("Betreff", "Subject"), _subject, 1, 0);
        Add("filename", T("Name des Anhangs", "Name of the attachment"), _file, 1, 1);
        Add("words", T("Enthält", "Contains"), _words, 2, 0);
        Add("without", T("Ohne", "Without"), _without, 2, 1);
        Add("in", T("Wo", "Where"), _place, 3, 0);
        Add("within", T("Zeitraum", "Period"), _within, 3, 1);
        Add("after", T("Ab", "From day"), _after, 4, 0);
        Add("before", T("Vor", "Before day"), _before, 4, 1);
        Add("larger", T("Größer als (MB)", "Larger than (MB)"), _larger, 5, 0);
        Add("smaller", T("Kleiner als (MB)", "Smaller than (MB)"), _smaller, 5, 1);
        foreach (var field in grid.Children) field.Margin = new Thickness(0, 0, 0, 10);
        Put(filter);
        var reset = new Button { Content = T("Zurücksetzen", "Reset") }.Themed("MatButton.Ghost");
        reset.Click += (_, _) => { Put(new SearchFilter()); _from.Focus(); };
        Buttons.Children.Insert(0, reset);
        Yes.Click += (_, _) => Take();
        Show(grid, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 20, Children = { _has, _unread, _starred } });
        Opened += (_, _) => _from.Focus();
    }

    private void Put(SearchFilter filter)
    {
        (_from.Text, _to.Text, _subject.Text, _file.Text, _words.Text, _without.Text) = (filter.From, filter.To, filter.Subject, filter.FileName, filter.Words, filter.Without);
        (_larger.Text, _smaller.Text) = (Shown(filter.Larger), Shown(filter.Smaller));
        (_has.IsChecked, _unread.IsChecked, _starred.IsChecked) = (filter.HasAttachment, filter.IsUnread, filter.IsStarred);
        _after.Show(filter.After);
        _before.Show(filter.Before);
        // A period somebody has typed (7d) is one to choose as well.
        _within.Fill(new[] { "" }.Concat(SearchFilter.Periods).Append(filter.Within).Distinct().Select(value => new MatChoice(value, SearchWords.Period(value))));
        _place.Show(_placeValue = filter.Folder);
        _within.Show(_withinValue = filter.Within);
        _fields.Clear();
    }

    private static string Shown(double? size) => size?.ToString("0.##", Culture) ?? "";

    /// <returns>False when it is no number.</returns>
    private bool Size(TextBox box, string field, out double? size)
    {
        size = null;
        if (box.Text?.Trim() is not { Length: > 0 } text) return true;
        if (double.TryParse(text.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) && number is >= 0.01 and < 100_000)
        {
            size = number;
            return true;
        }
        _fields.ShowError(field, T("Gib eine Zahl ein, zum Beispiel 5.", "Enter a number, for example 5."));
        return false;
    }

    private void Take()
    {
        if (!Size(_larger, "larger", out var larger) || !Size(_smaller, "smaller", out var smaller)) return;
        Close(new SearchFilter
        {
            From = _from.Text ?? "", To = _to.Text ?? "", Subject = _subject.Text ?? "", FileName = _file.Text ?? "", Words = _words.Text ?? "", Without = _without.Text ?? "", Folder = _placeValue, Within = _withinValue,
            After = _after.Value, Before = _before.Value, Larger = larger, Smaller = smaller, HasAttachment = _has.IsChecked == true, IsUnread = _unread.IsChecked == true, IsStarred = _starred.IsChecked == true
        });
    }

    public static Task<SearchFilter?> AskAsync(Window owner, MatMailApp core, SearchFilter filter) => new FilterDialog(core, filter).ShowDialog<SearchFilter?>(owner);
}

/// <summary>A search in the words of a person.</summary>
internal static class SearchWords
{
    /// <summary>Where one can look: what the search calls it, and how it is called here.</summary>
    public static IEnumerable<(string Value, string Text)> Places(MatMailApp core) =>
    [
        ("", T("Überall außer Papierkorb und Spam", "Everywhere but trash and spam")), ("anywhere", T("Überall", "Everywhere")), ("inbox", T("Posteingang", "Inbox")), ("sent", T("Gesendet", "Sent")), ("drafts", T("Entwürfe", "Drafts")),
        ("archive", T("Archiv", "Archive")), ("spam", "Spam"), ("trash", T("Papierkorb", "Trash")), .. Folders(core).Select(path => (path, path))
    ];

    /// <summary>The paths of the folders people have made.</summary>
    public static IEnumerable<string> Folders(MatMailApp core) => core.Store.Folders().Where(folder => folder is { Kind: FolderKind.Custom, CanSelect: true }).Select(folder => folder.Path).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase);

    public static string Period(string value) => value switch
    {
        "" => T("Jederzeit", "Any time"), "1d" => T("Letzter Tag", "Last day"), "3d" => T("Letzte 3 Tage", "Last 3 days"), "1w" => T("Letzte Woche", "Last week"), "2w" => T("Letzte 2 Wochen", "Last 2 weeks"),
        "1m" => T("Letzter Monat", "Last month"), "2m" => T("Letzte 2 Monate", "Last 2 months"), "6m" => T("Letzte 6 Monate", "Last 6 months"), "1y" => T("Letztes Jahr", "Last year"), _ => value
    };

    /// <summary>Every filter that is set, and the search without it.</summary>
    public static IEnumerable<(string Text, SearchFilter Without)> Parts(MatMailApp core, SearchFilter filter)
    {
        if (filter.From.Length > 0) yield return (F("Von: {0}", "From: {0}", filter.From), filter with { From = "" });
        if (filter.To.Length > 0) yield return (F("An: {0}", "To: {0}", filter.To), filter with { To = "" });
        if (filter.Subject.Length > 0) yield return (F("Betreff: {0}", "Subject: {0}", filter.Subject), filter with { Subject = "" });
        if (filter.FileName.Length > 0) yield return (F("Anhang: {0}", "Attachment: {0}", filter.FileName), filter with { FileName = "" });
        if (filter.Without.Length > 0) yield return (F("Ohne: {0}", "Without: {0}", filter.Without), filter with { Without = "" });
        if (filter.Folder.Length > 0) yield return (F("In: {0}", "In: {0}", Places(core).FirstOrDefault(place => place.Value == filter.Folder).Text ?? filter.Folder), filter with { Folder = "" });
        if (filter.Within.Length > 0) yield return (Period(filter.Within), filter with { Within = "" });
        if (filter.After is { } after) yield return (F("Ab {0:d}", "From {0:d}", after), filter with { After = null });
        if (filter.Before is { } before) yield return (F("Vor {0:d}", "Before {0:d}", before), filter with { Before = null });
        if (filter.Larger is { } larger) yield return (F("Größer als {0:0.##} MB", "Larger than {0:0.##} MB", larger), filter with { Larger = null });
        if (filter.Smaller is { } smaller) yield return (F("Kleiner als {0:0.##} MB", "Smaller than {0:0.##} MB", smaller), filter with { Smaller = null });
        if (filter.HasAttachment) yield return (T("Mit Anhang", "With an attachment"), filter with { HasAttachment = false });
        if (filter.IsUnread) yield return (T("Ungelesen", "Unread"), filter with { IsUnread = false });
        if (filter.IsStarred) yield return (T("Markiert", "Starred"), filter with { IsStarred = false });
    }
}
