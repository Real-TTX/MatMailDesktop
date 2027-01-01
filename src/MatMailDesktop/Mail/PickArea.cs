using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace MatMailDesktop.Mail;

/// <summary>The left end of a row: the circle of the person, and in its place a check box while the mouse is over the row or conversations are being chosen. What a click does is up to the page.</summary>
internal sealed class PickArea : Panel
{
    private readonly MailPage _page;
    private readonly Control _avatar;
    private readonly CheckBox _box = new() { IsVisible = false, IsHitTestVisible = false, Focusable = false, MinWidth = 0, MinHeight = 0, Padding = default, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private ListBoxItem? _row;

    public PickArea(MailPage page, Control avatar, Control? dot)
    {
        (_page, _avatar) = (page, avatar);
        // As high as the row: nobody has to aim.
        (Width, Background, Cursor) = (38, Brushes.Transparent, new Cursor(StandardCursorType.Hand));
        avatar.VerticalAlignment = VerticalAlignment.Center;
        // The row itself says that it is chosen.
        AutomationProperties.SetAccessibilityView(_box, AccessibilityView.Raw);
        Children.AddRange([avatar, _box]);
        if (dot is not null) Children.Add(dot);
    }

    internal CheckBox Box => _box;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _row = this.FindAncestorOfType<ListBoxItem>();
        if (_row is not null) _row.PropertyChanged += OnRow;
        _page.ChoosingChanged += Draw;
        Draw();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_row is not null) _row.PropertyChanged -= OnRow;
        _page.ChoosingChanged -= Draw;
        _row = null;
    }

    private void OnRow(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsPointerOverProperty || e.Property == ListBoxItem.IsSelectedProperty) Draw();
    }

    private void Draw()
    {
        if (_row is null) return;
        var isShown = _page.IsChoosing || _row.IsPointerOver;
        (_avatar.IsVisible, _box.IsVisible, _box.IsChecked) = (!isShown, isShown, _page.IsChoosing && _row.IsSelected);
    }
}
