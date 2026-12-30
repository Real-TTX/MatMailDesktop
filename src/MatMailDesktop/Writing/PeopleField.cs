using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using MatDesktop;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Store;
using MatMailDesktop.Core.Writing;

namespace MatMailDesktop.Writing;

/// <summary>The people of a letter: each a small button that goes away with a click, and the place to type the next one, with those one knows.</summary>
internal sealed class PeopleField : UserControl
{
    private readonly MailStore _store;
    private readonly List<string> _people;
    private readonly WrapPanel _panel = new();
    private readonly TextBox _box = new() { MinWidth = 160, BorderThickness = default, Background = Brushes.Transparent, Padding = new Thickness(4, 0), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly ListBox _found = new() { MaxHeight = 320 };
    private readonly Popup _popup;
    private int _round;

    public PeopleField(MailStore store, string name, IEnumerable<string> people)
    {
        (_store, _people) = (store, [.. people]);
        this.Named(name);
        _box.Named(name);
        // The box is part of the line: no frame of its own, in no state.
        _box.Resources["TextControlBackgroundFocused"] = _box.Resources["TextControlBackgroundPointerOver"] = _box.Resources["TextControlBorderBrushFocused"] = _box.Resources["TextControlBorderBrushPointerOver"] = Brushes.Transparent;
        _box.TextChanged += (_, _) => _ = LookAsync();
        _box.AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        _box.LostFocus += (_, _) => { if (!_found.IsKeyboardFocusWithin && !_found.IsPointerOver) Take(); };
        _found.Themed("MatList").Named(T("Bekannte Adressen", "Known addresses"));
        _found.ItemContainerTheme = Ui.Theme("MatChoiceRow");
        _found.AddHandler(PointerReleasedEvent, (_, _) => TakeFound(), RoutingStrategies.Bubble, handledEventsToo: true);
        _popup = new Popup { PlacementTarget = _box, Placement = PlacementMode.BottomEdgeAlignedLeft, IsLightDismissEnabled = false, Child = new Border { Padding = new Thickness(6, 6, 6, 2), MinWidth = 340, MaxWidth = 460, BorderThickness = new Thickness(1), Child = _found }
            .Use(Border.BackgroundProperty, "Mat.Surface").Use(Border.BorderBrushProperty, "Mat.Border").Use(Border.CornerRadiusProperty, "Mat.Radius") };
        Content = new Panel { Background = Brushes.Transparent, Children = { _panel, _popup } };
        PointerPressed += (_, _) => _box.Focus();
        Draw();
    }

    protected override Type StyleKeyOverride => typeof(UserControl);
    public event Action? Changed;
    public IReadOnlyList<string> People => _people;
    public TextBox Box => _box;

    public void Show(IEnumerable<string> people)
    {
        _people.Clear();
        _people.AddRange(people);
        Draw();
    }

    public static bool IsAddress(string person) => MimeText.Parse(person) is { } one && one.Address.Split('@') is [{ Length: > 0 }, { Length: > 0 } domain] && !domain.Contains(' ');

    /// <summary>What stands in the box becomes people; several at once when a list was pasted.</summary>
    public void Take()
    {
        _popup.IsOpen = false;
        var text = (_box.Text ?? "").Trim().Trim(',', ';').Trim();
        if (text.Length == 0) return;
        _box.Text = "";
        Add(MimeText.Split(text));
    }

    private void Add(IEnumerable<string> people)
    {
        var before = _people.Count;
        foreach (var one in people.Select(one => one.Trim()).Where(one => one.Length > 0))
            if (!_people.Any(known => AddressOf(known).Equals(AddressOf(one), StringComparison.OrdinalIgnoreCase))) _people.Add(one);
        if (_people.Count == before) return;
        Draw();
        Changed?.Invoke();
    }

    private static string AddressOf(string person) => MimeText.Parse(person)?.Address ?? person;

    private void Draw()
    {
        var hadFocus = _box.IsFocused;
        _panel.Children.Clear();
        foreach (var person in _people)
        {
            var isRight = IsAddress(person);
            var name = MimeText.Parse(person) is { Name.Length: > 0 } one ? one.Name : AddressOf(person);
            var chip = new Button
            {
                Margin = new Thickness(0, 3, 6, 3), Padding = new Thickness(10, 0, 7, 0), Height = 28, MinHeight = 28,
                Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new TextBlock { Text = name, MaxWidth = 260, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center }, new MatIcon { Icon = "x", Size = 12 } } }
            };
            if (!isRight) chip.Use(ForegroundProperty, "Mat.Danger");
            chip.Named(F("{0} entfernen", "Remove {0}", person));
            ToolTip.SetTip(chip, isRight ? person : F("{0} ist keine E-Mail-Adresse.", "{0} is not an email address.", person));
            chip.Click += (_, _) => Remove(person);
            _panel.Children.Add(chip);
        }
        _box.Height = 34;
        _panel.Children.Add(_box);
        if (hadFocus) _box.Focus();
    }

    private void Remove(string person)
    {
        _people.Remove(person);
        Draw();
        _box.Focus();
        Changed?.Invoke();
    }

    private async Task LookAsync()
    {
        var (round, text) = (++_round, (_box.Text ?? "").Trim());
        if (text.Contains(',') || text.Contains(';')) { if (IsAddress(text.Trim(',', ';').Split(',', ';')[0])) Take(); return; }
        var found = text.Length == 0 ? [] : await Task.Run(() => _store.Contacts(text));
        if (round != _round) return;
        _found.ItemsSource = found.Where(one => !_people.Any(known => AddressOf(known).Equals(one.Address, StringComparison.OrdinalIgnoreCase))).Select(one => new ListBoxItem
        {
            Tag = one, Theme = Ui.Theme("MatChoiceRow"),
            Content = new StackPanel { Margin = new Thickness(0, 5), Children = { Ui.Text(one.Name.Length > 0 ? one.Name : one.Address, wraps: false), Ui.Text(one.Name.Length > 0 ? one.Address : "", "MatText.Muted", wraps: false) } }
        }).ToList();
        _popup.IsOpen = _box.IsFocused && _found.ItemCount > 0;
        if (_popup.IsOpen) _found.SelectedIndex = 0;
    }

    private void TakeFound()
    {
        if ((_found.SelectedItem as ListBoxItem)?.Tag is not Person person) return;
        _popup.IsOpen = false;
        _round++;
        _box.Text = "";
        Add([MimeText.Format(person.Name, person.Address)]);
        _box.Focus();
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down or Key.Up when _popup.IsOpen:
                _found.SelectedIndex = Math.Clamp(_found.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, _found.ItemCount - 1);
                _found.ScrollIntoView(_found.SelectedIndex);
                break;
            case Key.Enter or Key.Tab when _popup.IsOpen && _found.SelectedItem is not null && e.KeyModifiers == KeyModifiers.None: TakeFound(); break;
            case Key.Enter when !string.IsNullOrWhiteSpace(_box.Text) && e.KeyModifiers == KeyModifiers.None: Take(); break;
            case Key.Escape when _popup.IsOpen: _popup.IsOpen = false; break;
            case Key.Back when string.IsNullOrEmpty(_box.Text) && _people.Count > 0: Remove(_people[^1]); break;
            default: return;
        }
        e.Handled = true;
    }
}
