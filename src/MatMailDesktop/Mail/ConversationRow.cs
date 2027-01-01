using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MatDesktop;
using MatMailDesktop.Core.Models;

namespace MatMailDesktop.Mail;

/// <summary>A conversation as three lines: who, what about, how it begins.</summary>
internal static class ConversationRow
{
    public const double Height = 80;

    // In "Sent" and "Drafts" the others count.
    private static bool IsOwn(FolderKind shownIn) => shownIn is FolderKind.Sent or FolderKind.Drafts;

    private static string WhoOf(Conversation one, FolderKind shownIn) => IsOwn(shownIn)
        ? one.Newest.To.Length > 0 ? F("An {0}", "To {0}", one.Newest.To) : T("Ohne Empfänger", "No recipient")
        : string.Join(", ", one.People.Select(name => one.People.Count > 1 ? name.Split(' ')[0] : name));

    /// <summary>What a reader of the screen says.</summary>
    public static string NameOf(Conversation one, FolderKind shownIn) => $"{(one.Unread > 0 ? T("Ungelesen", "Unread") + ", " : "")}{WhoOf(one, shownIn)}, {one.Newest.Subject}, {Words.Brief(one.Newest.Date)}";

    /// <param name="account">Its name, when mail of several accounts stands in the list.</param>
    public static Control Draw(MailPage page, Conversation one, FolderKind shownIn, string? account)
    {
        var newest = one.Newest;
        var isUnread = one.Unread > 0;
        var weight = isUnread ? FontWeight.SemiBold : FontWeight.Normal;
        var isOwn = IsOwn(shownIn);
        var who = WhoOf(one, shownIn);
        var name = Line(who, weight);
        var time = Line(Words.Brief(newest.Date), FontWeight.Normal, isUnread ? "Mat.AccentText" : "Mat.TextMuted", "Mat.FontSizeXs");
        time.Margin = new Thickness(8, 0, 0, 0);
        var first = new DockPanel { Children = { time.Docked(Dock.Right) } };
        if (one.Count > 1) first.Children.Add(Line(one.Count.ToString(CultureInfo.CurrentCulture), FontWeight.Normal, "Mat.TextMuted", "Mat.FontSizeXs").Docked(Dock.Right));
        first.Children.Add(name);
        var second = new DockPanel();
        void Mark(string icon, string colour, bool isFilled = false) => second.Children.Add(new MatIcon { Icon = icon, Size = 14, IsFilled = isFilled, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center }.Use(MatIcon.ForegroundProperty, colour).Docked(Dock.Right));
        if (one.IsStarred) Mark("star", "Mat.Warning", isFilled: true);
        if (one.HasAttachments) Mark("paperclip", "Mat.TextMuted");
        if (newest.IsAnswered) Mark("reply", "Mat.TextFaint");
        else if (newest.IsForwarded) Mark("forward", "Mat.TextFaint");
        second.Children.Add(Line(newest.Subject.Length > 0 ? newest.Subject : T("(kein Betreff)", "(no subject)"), weight));
        var third = new DockPanel();
        if (account is not null) third.Children.Add(Line(account, FontWeight.Normal, "Mat.TextFaint", "Mat.FontSizeXs", 110).Docked(Dock.Right));
        third.Children.Add(Line(newest.Preview, FontWeight.Normal, "Mat.TextMuted", "Mat.FontSizeSm"));
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0), Children = { first, second, third } };
        Grid.SetColumn(text, 1);
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Height = Height, Background = Brushes.Transparent, Children = { Lead(page, isOwn && newest.To.Length > 0 ? (newest.To, newest.To) : (newest.From, newest.FromAddress), isUnread), text } };
        return row;
    }

    private static TextBlock Line(string text, FontWeight weight, string colour = "Mat.Text", string size = "Mat.FontSize", double width = double.PositiveInfinity) =>
        new TextBlock { Text = text.ReplaceLineEndings(" "), FontWeight = weight, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1, MaxWidth = width, VerticalAlignment = VerticalAlignment.Center }.Use(TextBlock.ForegroundProperty, colour).Use(TextBlock.FontSizeProperty, size);

    /// <summary>The circle with the initials; unread mail has a dot at it.</summary>
    private static PickArea Lead(MailPage page, (string Name, string Address) person, bool isUnread)
    {
        var avatar = Avatar(person.Name, person.Address, 38);
        // At the upper right of the circle, which stands in the middle of the row.
        return new PickArea(page, avatar, !isUnread ? null : new Border { Width = 11, Height = 11, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(2), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, Margin = new Thickness(0, -29, -2, 0) }
            .Use(Border.BackgroundProperty, "Mat.Accent").Use(Border.BorderBrushProperty, "Mat.Surface"));
    }

    public static Border Avatar(string name, string address, double size)
    {
        var (hue, isDark) = (Words.Hue(address), Browser.Look.IsDark);
        return new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Background = new SolidColorBrush(new HslColor(1, hue, isDark ? .28 : .45, isDark ? .28 : .88).ToRgb()),
            Child = new TextBlock { Text = Words.Initials(name), FontSize = size * .36, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(new HslColor(1, hue, isDark ? .55 : .5, isDark ? .84 : .28).ToRgb()) }
        };
    }
}
