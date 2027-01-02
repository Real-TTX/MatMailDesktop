using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MatDesktop;
using MatMailDesktop.Core.Models;

namespace MatMailDesktop.Mail;

/// <summary>Conversations on their way to a folder of the menu: a small sign at the mouse, and a frame around the folder that would take them.</summary>
internal sealed class MailDrag : IDisposable
{
    private const double Edge = 32;
    private readonly MainWindow _window;
    private readonly IReadOnlyList<Message> _messages;
    private readonly string _what;
    private readonly TextBlock _words = Ui.Text("", wraps: false);
    private readonly MatIcon _icon = new() { Icon = "mail", Size = 16, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _ghost, _frame;
    private readonly Canvas _layer;
    private readonly DispatcherTimer _scrolling = new() { Interval = TimeSpan.FromMilliseconds(30) };
    private Point _at;
    private KeyModifiers _held;

    public MailDrag(MainWindow window, IReadOnlyList<Message> messages, string what, int count)
    {
        (_window, _messages, _what) = (window, messages, what);
        _words.MaxWidth = 300;
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _icon, _words } };
        // Over a folder its name stands there: how many it will be is said all the time.
        if (count > 1) content.Children.Add(new Border { Padding = new Thickness(7, 1), CornerRadius = new CornerRadius(10), VerticalAlignment = VerticalAlignment.Center, Child = new TextBlock { Text = count.ToString("N0", Culture) }.Use(TextBlock.ForegroundProperty, "Mat.OnAccent").Use(TextBlock.FontSizeProperty, "Mat.FontSizeXs") }.Use(Border.BackgroundProperty, "Mat.Accent"));
        _ghost = new Border
        {
            IsHitTestVisible = false, Padding = new Thickness(12, 8), BorderThickness = new Thickness(1), BoxShadow = BoxShadows.Parse("0 6 18 0 #40000000"),
            Child = content
        }.Use(Border.BackgroundProperty, "Mat.Surface").Use(Border.BorderBrushProperty, "Mat.Border").Use(Border.CornerRadiusProperty, "Mat.Radius");
        _frame = new Border { IsHitTestVisible = false, IsVisible = false, BorderThickness = new Thickness(2) }.Use(Border.BorderBrushProperty, "Mat.Accent").Use(Border.CornerRadiusProperty, "Mat.Radius");
        _layer = OverlayLayer.GetOverlayLayer(window) ?? throw new InvalidOperationException("The window has no layer above its page.");
        _layer.Children.Add(_frame);
        _layer.Children.Add(_ghost);
        // The menu may be drawn anew below a mouse that rests: a folder comes, a count changes.
        _scrolling.Tick += (_, _) => { Scroll(); Move(_at, _held); };
        _scrolling.Start();
    }

    public IReadOnlyList<Message> Messages => _messages;

    /// <summary>The folder below the mouse, if it takes the messages.</summary>
    public Folder? Target { get; private set; }

    /// <summary>Into an archive the original may stay in its account; inside an account mail is only moved.</summary>
    public bool KeepsOriginal => Target is { } target && (_held & (KeyModifiers.Control | KeyModifiers.Alt)) != 0 && _messages.All(message => message.Account != target.Account);

    public void Move(Point at, KeyModifiers held)
    {
        (_at, _held) = (at, held);
        var entry = (_window.InputHitTest(at) as Visual)?.FindAncestorOfType<MatNavItem>(includeSelf: true);
        Target = entry?.Key is { } key ? _window.FolderOf(key, _messages) : null;
        _frame.IsVisible = Target is not null;
        if (Target is not null && entry?.TranslatePoint(default, _layer) is { } corner)
        {
            (_frame.Width, _frame.Height) = (entry.Bounds.Width, entry.Bounds.Height);
            Canvas.SetLeft(_frame, corner.X);
            Canvas.SetTop(_frame, corner.Y);
        }
        _icon.Icon = Target is null ? "mail" : KeepsOriginal ? "copy" : "folder-move";
        _words.Text = Target is null ? _what : KeepsOriginal ? F("Kopieren nach {0}", "Copy to {0}", Target.Title) : F("Verschieben nach {0}", "Move to {0}", Target.Title);
        _ghost.Opacity = entry is null || Target is not null ? 1 : .6;
        _ghost.Measure(Size.Infinity);
        var place = _window.TranslatePoint(at, _layer) ?? at;
        Canvas.SetLeft(_ghost, Math.Max(0, Math.Min(place.X + 14, _window.Bounds.Width - _ghost.DesiredSize.Width - 8)));
        Canvas.SetTop(_ghost, Math.Max(0, Math.Min(place.Y + 12, _window.Bounds.Height - _ghost.DesiredSize.Height - 8)));
    }

    /// <summary>At the upper and the lower edge the folders move on.</summary>
    private void Scroll()
    {
        if (_window.Nav.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault(one => one.IsEffectivelyVisible) is not { } view || _window.TranslatePoint(_at, view) is not { } inside) return;
        if (inside.X < 0 || inside.X > view.Bounds.Width || inside.Y < -Edge || inside.Y > view.Bounds.Height + Edge) return;
        var by = inside.Y < Edge ? -9 : inside.Y > view.Bounds.Height - Edge ? 9 : 0;
        var to = Math.Clamp(view.Offset.Y + by, 0, Math.Max(0, view.Extent.Height - view.Viewport.Height));
        if (by == 0 || Math.Abs(to - view.Offset.Y) < .5) return;
        view.Offset = new Vector(view.Offset.X, to);
        Ui.Post(() => { if (_scrolling.IsEnabled) Move(_at, _held); });
    }

    public void Dispose()
    {
        _scrolling.Stop();
        _layer.Children.Remove(_ghost);
        _layer.Children.Remove(_frame);
    }
}
