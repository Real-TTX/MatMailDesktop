using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MatDesktop;
using MatMailDesktop.Browser;
using MatMailDesktop.Core.Business;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Writing;
using MatMailDesktop.Dialogs;
using MatMailDesktop.Pages;

namespace MatMailDesktop.Writing;

/// <summary>A letter is written. Everything typed is kept after a second; closing the window leaves a draft.</summary>
internal sealed partial class ComposeWindow : MatWindow
{
    private static readonly Size Default = new(860, 720);
    private readonly Shell _shell;
    private readonly PeopleField _to, _cc, _bcc;
    private readonly TextBox _subject;
    private readonly ComboBox _from = new() { HorizontalAlignment = HorizontalAlignment.Stretch, BorderThickness = default, Background = Brushes.Transparent };
    private readonly Control _ccRow, _bccRow;
    private readonly Button _more;
    private readonly WrapPanel _files = new() { Margin = new Thickness(18, 8, 18, 4) };
    private readonly MatInfoBar _message = new() { Margin = new Thickness(18, 10, 18, 0) };
    private readonly EditorPage _editor;
    private readonly DispatcherTimer _later = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly TextBlock _saved = Ui.Text("", "MatText.Faint", wraps: false);
    private bool _isClosing, _isDone, _isBusy, _isRefused;

    public ComposeWindow(Shell shell, Letter letter)
    {
        (_shell, Letter) = (shell, letter);
        (Width, Height, MinWidth, MinHeight) = (Default.Width, Default.Height, 620, 460);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _to = new PeopleField(Core.Store, T("An", "To"), letter.To);
        _cc = new PeopleField(Core.Store, T("Kopie", "Cc"), letter.Cc);
        _bcc = new PeopleField(Core.Store, T("Blindkopie", "Bcc"), letter.Bcc);
        _subject = new TextBox { Text = letter.Subject, BorderThickness = default, Background = Brushes.Transparent, Padding = new Thickness(4, 0), Height = 38, VerticalContentAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold }.Named(T("Betreff", "Subject"));
        _subject.Resources["TextControlBackgroundFocused"] = _subject.Resources["TextControlBackgroundPointerOver"] = _subject.Resources["TextControlBorderBrushFocused"] = _subject.Resources["TextControlBorderBrushPointerOver"] = Brushes.Transparent;
        foreach (var field in new[] { _to, _cc, _bcc }) field.Changed += Changed;
        _subject.TextChanged += (_, _) => { ShowTitle(); Changed(); };

        var senders = Core.Senders;
        foreach (var sender in senders) _from.Items.Add(new ComboBoxItem { Content = sender.Shown, Tag = sender });
        _from.SelectedItem = _from.Items.OfType<ComboBoxItem>().FirstOrDefault(item => item.Tag is Sender one && one.Account == letter.Account && one.Address.Equals(letter.From, StringComparison.OrdinalIgnoreCase));
        _from.Padding = new Thickness(4, 0);
        _from.Named(T("Von", "From"));
        _from.SelectionChanged += (_, _) => { if ((_from.SelectedItem as ComboBoxItem)?.Tag is Sender sender) _ = ChangeSenderAsync(sender); };

        _more = Ui.Link(T("Kopie", "Cc"), ShowMore);
        _more.Margin = new Thickness(8, 0, 0, 0);
        _more.VerticalAlignment = VerticalAlignment.Top;
        _more.Height = 34;
        var toLine = new DockPanel { Children = { _more.Docked(Dock.Right), _to } };
        (_ccRow, _bccRow) = (Row(T("Kopie", "Cc"), _cc), Row(T("Blindkopie", "Bcc"), _bcc));
        _ccRow.IsVisible = _bccRow.IsVisible = letter.Cc.Count + letter.Bcc.Count > 0;
        _more.IsVisible = !_ccRow.IsVisible;
        var subject = Row(T("Betreff", "Subject"), _subject);
        subject.BorderThickness = default;
        var head = new StackPanel { Margin = new Thickness(18, 6, 18, 0) };
        if (senders.Count > 1) head.Children.Add(Row(T("Von", "From"), _from));
        head.Children.AddRange([Row(T("An", "To"), toLine), _ccRow, _bccRow, subject]);

        _editor = new EditorPage(shell.Pages, Core.Paths.BrowserFolder, letter.Html, T("Deine Nachricht", "Your message"));
        _editor.Changed += Changed;
        _editor.SendWanted += () => _ = SendAsync();
        _editor.PictureWanted += () => _ = AddPictureAsync();
        _editor.FileDropped += (name, type, data) => _ = AddAsync([(name, type, new MemoryStream(data))]);
        _editor.Failed += words => _message.Show(words, MatInfoSeverity.Error);
        _editor.KeyPressed = Press;

        var send = Ui.Button("send", T("Senden", "Send"), () => _ = SendAsync(), isPrimary: true);
        ToolTip.SetTip(send, (OperatingSystem.IsMacOS() ? "⌘" : T("Strg+", "Ctrl+")) + T("Eingabe", "Enter"));
        var later = Menu("clock", T("Später senden", "Send later"), LaterMenu);
        var attach = Ui.Icon("paperclip", T("Datei anhängen", "Attach a file"), () => _ = PickFilesAsync());
        var sign = Menu("edit", T("Signatur", "Signature"), SignatureMenu);
        var template = Menu("template", T("Vorlage", "Template"), TemplateMenu);
        var discard = Ui.Icon("trash", T("Verwerfen", "Discard"), () => _ = DiscardAsync());
        _saved.VerticalAlignment = VerticalAlignment.Center;
        _saved.Margin = new Thickness(0, 0, 10, 0);
        var foot = new Border
        {
            Padding = new Thickness(18, 12), BorderThickness = new Thickness(0, 1, 0, 0),
            Child = new DockPanel { Children = { discard.Docked(Dock.Right), _saved.Docked(Dock.Right), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Left, Children = { send, later, attach, sign, template } } } }
        }.Use(Border.BorderBrushProperty, "Mat.Border");
        var top = new StackPanel { Children = { _message, head, _files, new Border { Height = 1 }.Use(Border.BackgroundProperty, "Mat.Border") } };
        Content = new Border { Child = new DockPanel { Children = { top.Docked(Dock.Top), foot.Docked(Dock.Bottom), _editor } } }.Use(Border.BackgroundProperty, "Mat.Surface");
        DrawFiles();
        ShowTitle();
        if (letter.Problem.Length > 0) _message.Show(letter.Problem, MatInfoSeverity.Warning);

        _later.Tick += (_, _) => Keep();
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(DragDrop.DragOverEvent, (_, e) => e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None);
        Opened += (_, _) =>
        {
            if (letter.To.Count == 0) _to.Box.Focus();
            else if (letter.Subject.Length == 0) _subject.Focus();
            else _ = _editor.WriteAsync();
        };
    }

    public Letter Letter { get; private set; }
    private MatMailApp Core => _shell.Core;
    internal EditorPage Editor => _editor;
    internal PeopleField To => _to;
    internal TextBox Subject => _subject;
    internal string Said => _message.Text ?? "";

    private static Border Row(string name, Control field)
    {
        var label = Ui.Text(name, "MatText.Muted", wraps: false);
        (label.Width, label.VerticalAlignment, label.Margin) = (84, VerticalAlignment.Top, new Thickness(0, 9, 0, 0));
        return new Border { MinHeight = 40, Padding = new Thickness(0, 2), BorderThickness = new Thickness(0, 0, 0, 1), Child = new DockPanel { Children = { label.Docked(Dock.Left), field } } }.Use(Border.BorderBrushProperty, "Mat.Border");
    }

    private static Button Menu(string icon, string name, Func<IEnumerable<Control>> entries)
    {
        var button = new Button { Content = new MatIcon { Icon = icon, Size = 18 }, VerticalAlignment = VerticalAlignment.Center, Flyout = new MatFreshMenu(entries) { Placement = PlacementMode.TopEdgeAlignedLeft } }.Themed("MatButton.Icon").Named(name);
        ToolTip.SetTip(button, name);
        return button;
    }

    private void ShowTitle() => Title = string.IsNullOrWhiteSpace(_subject.Text) ? T("Neue Nachricht", "New message") : _subject.Text;

    private void ShowMore()
    {
        _ccRow.IsVisible = _bccRow.IsVisible = true;
        _more.IsVisible = false;
        _cc.Box.Focus();
    }

    // ------------------------------------------------------------------------------------------------ keeping

    private void Changed()
    {
        if (_isDone) return;
        // What was wrong is being put right.
        if (_isRefused) _message.Hide();
        _isRefused = false;
        _saved.Text = "";
        _later.Stop();
        _later.Start();
    }

    private Letter Written => Letter with { To = [.. _to.People], Cc = [.. _cc.People], Bcc = [.. _bcc.People], Subject = (_subject.Text ?? "").Trim(), Html = _editor.Html, HasOwnWords = Letter.HasOwnWords || _editor.HasOwnWords };

    private void Keep()
    {
        _later.Stop();
        if (_isDone) return;
        var written = Written;
        if (written.IsEmptyDraft && written.RemoteDraft is null) return;
        Letter = Core.Keep(written);
        _saved.Text = T("Entwurf gespeichert", "Draft saved");
    }

    private async Task ChangeSenderAsync(Sender sender)
    {
        if (sender.Account == Letter.Account && sender.Address == Letter.From) return;
        await _editor.FlushAsync();
        var isOther = sender.Account != Letter.Account;
        if (isOther) Core.DropDraftOf(Letter);
        Letter = Written with { Account = sender.Account, From = sender.Address, FromName = sender.Name, RemoteDraft = isOther ? null : Letter.RemoteDraft, OriginalRemote = isOther ? "" : Letter.OriginalRemote };
        if (isOther) UseSignature(Core.SignatureOf(sender.Account, Letter.Mode != AnswerMode.New));
        Changed();
    }

    // ------------------------------------------------------------------------------------------------ files

    private void DrawFiles()
    {
        _files.Children.Clear();
        _files.IsVisible = Letter.Files.Count > 0;
        foreach (var file in Letter.Files)
        {
            var chip = new Button
            {
                Margin = new Thickness(0, 0, 8, 6), Padding = new Thickness(10, 0),
                Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { new MatIcon { Icon = "paperclip", Size = 14 }, new TextBlock { Text = file.Name, MaxWidth = 240, TextTrimming = TextTrimming.CharacterEllipsis }, Ui.Text(Words.Size(file.Size), "MatText.Muted"), new MatIcon { Icon = "x", Size = 12 } } }
            }.Named(F("{0} entfernen", "Remove {0}", file.Name));
            ToolTip.SetTip(chip, F("{0} entfernen", "Remove {0}", file.Name));
            chip.Click += (_, _) =>
            {
                Core.Store.DropFile(Letter.ClientId, file);
                Letter = Letter with { Files = [.. Letter.Files.Where(one => one != file)] };
                DrawFiles();
                Changed();
            };
            _files.Children.Add(chip);
        }
    }

    internal async Task AddAsync(IReadOnlyList<(string Name, string Type, Stream Content)> files)
    {
        try
        {
            foreach (var (name, type, content) in files)
                await using (content)
                {
                    var file = await Core.Store.AddFileAsync(Letter.ClientId, name, type, content, default);
                    Letter = Letter with { Files = [.. Letter.Files, file] };
                }
            var size = Letter.Files.Sum(file => file.Size);
            if (size > 20_000_000) _message.Show(F("Die Anhänge sind zusammen {0} groß. Viele Postfächer nehmen das nicht an.", "The attachments are {0} together. Many mailboxes do not accept that.", Words.Size(size)), MatInfoSeverity.Warning);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { _message.Show(exception.Message, MatInfoSeverity.Error); }
        DrawFiles();
        Changed();
    }

    private async Task PickFilesAsync()
    {
        var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = true, Title = T("Datei anhängen", "Attach a file") });
        await AddFilesAsync(picked);
    }

    private async Task AddFilesAsync(IEnumerable<IStorageFile> picked)
    {
        var files = new List<(string, string, Stream)>();
        foreach (var file in picked)
            try { files.Add((file.Name, MimeKit.MimeTypes.GetMimeType(file.Name), await file.OpenReadAsync())); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { _message.Show(exception.Message, MatInfoSeverity.Error); }
        if (files.Count > 0) await AddAsync(files);
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.TryGetFiles() is not { } dropped) return;
        e.Handled = true;
        _ = AddFilesAsync(dropped.OfType<IStorageFile>().ToList());
    }

    private async Task AddPictureAsync()
    {
        if (await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = T("Bild einfügen", "Insert a picture"), FileTypeFilter = [FilePickerFileTypes.ImageAll] }) is not [var file]) return;
        await using var stream = await file.OpenReadAsync();
        using var data = new MemoryStream();
        await stream.CopyToAsync(data);
        var type = MimeKit.MimeTypes.GetMimeType(file.Name);
        if (data.Length > 8_000_000 || type is not ("image/png" or "image/jpeg" or "image/gif" or "image/webp" or "image/bmp"))
        {
            data.Position = 0;
            await AddAsync([(file.Name, type, new MemoryStream(data.ToArray()))]);
            return;
        }
        _editor.Insert($"<img src=\"data:{type};base64,{Convert.ToBase64String(data.ToArray())}\">");
    }

    // ------------------------------------------------------------------------------------------------ signature, template

    private void UseSignature(string html) => _editor.Show(Writer.ExchangeSignature(_editor.Html, html));

    private IEnumerable<Control> SignatureMenu()
    {
        async void Use(string html)
        {
            await _editor.FlushAsync();
            UseSignature(html);
            Changed();
        }
        foreach (var (_, name, html) in Core.SignaturesFor(Letter.Account)) yield return Ui.MenuItem("edit", name, () => Use(html));
        yield return Ui.MenuItem("x", T("Keine Signatur", "No signature"), () => Use(""));
    }

    private IEnumerable<Control> TemplateMenu()
    {
        var all = Core.Store.Records<Template>().OrderBy(one => one.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (all.Count == 0) yield return new MenuItem { Header = T("Vorlagen legst du in den Einstellungen an.", "You make templates in the settings."), IsEnabled = false };
        foreach (var template in all) yield return Ui.MenuItem("template", template.Name, () =>
        {
            if (string.IsNullOrWhiteSpace(_subject.Text)) _subject.Text = template.Subject;
            if (_to.People.Count == 0) _to.Show(template.To.Select(one => MimeText.Format(one.Name, one.Address)));
            if (_cc.People.Count == 0 && template.Cc.Count > 0)
            {
                _cc.Show(template.Cc.Select(one => MimeText.Format(one.Name, one.Address)));
                _ccRow.IsVisible = _bccRow.IsVisible = true;
                _more.IsVisible = false;
            }
            _editor.Insert(SafeHtml.CleanText(template.Html));
            Changed();
        });
    }

    // ------------------------------------------------------------------------------------------------ sending

    /// <summary>Times somebody wants a letter to go out.</summary>
    internal static IReadOnlyList<(string Name, DateTimeOffset At)> LaterTimes(DateTime now)
    {
        var evening = now.Date.AddHours(18);
        var tomorrow = now.Date.AddDays(1).AddHours(8);
        var monday = now.Date.AddDays(((int)DayOfWeek.Monday - (int)now.DayOfWeek + 7) % 7 is 0 ? 7 : ((int)DayOfWeek.Monday - (int)now.DayOfWeek + 7) % 7).AddHours(8);
        List<(string, DateTimeOffset)> times = [];
        if (evening - now > TimeSpan.FromMinutes(30)) times.Add((T("Heute Abend", "This evening"), new DateTimeOffset(evening)));
        times.Add((T("Morgen früh", "Tomorrow morning"), new DateTimeOffset(tomorrow)));
        if (monday != tomorrow) times.Add((T("Montag früh", "Monday morning"), new DateTimeOffset(monday)));
        return times;
    }

    private IEnumerable<Control> LaterMenu()
    {
        foreach (var (name, at) in LaterTimes(Words.Now)) yield return Ui.MenuItem("clock", $"{name} ({at.LocalDateTime.ToString("t", Culture)})", () => _ = SendAsync(at));
        yield return Ui.MenuItem("calendar", T("Zeit wählen …", "Choose a time …"), async () => { if (await TimeDialog.AskAsync(this) is { } at) await SendAsync(at); });
        yield return new Separator();
        yield return new MenuItem { Header = T("MatMail muss dann laufen.", "MatMail has to run then."), IsEnabled = false };
    }

    [GeneratedRegex(@"\b(anhang|anhänge|angehängt|im anhang|beigefügt|anbei|attached|attachment|enclosed)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SpeaksOfFiles();

    internal async Task SendAsync(DateTimeOffset? at = null)
    {
        if (_isBusy || _isDone) return;
        _isBusy = true;
        try
        {
            _message.Hide();
            foreach (var field in new[] { _to, _cc, _bcc }) field.Take();
            await _editor.FlushAsync();
            var written = Written;
            if (!written.Everybody.Any())
            {
                _isRefused = true;
                _message.Show(T("An wen soll die Nachricht gehen?", "Who is the message for?"), MatInfoSeverity.Error);
                _to.Box.Focus();
                return;
            }
            if (written.Everybody.FirstOrDefault(person => !PeopleField.IsAddress(person)) is { } wrong)
            {
                _isRefused = true;
                _message.Show(F("„{0}“ ist keine E-Mail-Adresse.", "“{0}” is not an email address.", wrong), MatInfoSeverity.Error);
                return;
            }
            if (written.Files.Count == 0 && _editor.HasOwnWords && SpeaksOfFiles().IsMatch(OwnWords(written.Html))
                && !await ConfirmDialog.AskAsync(this, T("Ohne Anhang senden?", "Send without an attachment?"), T("Du schreibst von einem Anhang, es ist aber keiner dabei.", "You write about an attachment, but there is none."), T("Trotzdem senden", "Send anyway"))) return;
            _isDone = true;
            _later.Stop();
            var sent = await Task.Run(() => Core.Send(written, at));
            Core.Close(sent.ClientId);
            _shell.TellSent(sent);
            Close();
        }
        finally { _isBusy = false; }
    }

    /// <summary>Without what is quoted.</summary>
    private static string OwnWords(string html)
    {
        var quote = html.IndexOf("class=\"" + SafeHtml.QuoteHeadClass, StringComparison.Ordinal);
        var forward = html.IndexOf("class=\"" + SafeHtml.ForwardHeadClass, StringComparison.Ordinal);
        var end = quote < 0 ? forward : forward < 0 ? quote : Math.Min(quote, forward);
        return MimeText.PlainText(end < 0 ? html : html[..html.LastIndexOf('<', end)]);
    }

    private async Task DiscardAsync()
    {
        await _editor.FlushAsync();
        if (!Written.IsEmptyDraft && !await ConfirmDialog.AskAsync(this, T("Entwurf verwerfen?", "Discard the draft?"), T("Was du geschrieben hast, ist dann weg.", "What you have written is gone then."), T("Verwerfen", "Discard"), isDestructive: true)) return;
        _isDone = true;
        _later.Stop();
        Core.Close(Letter.ClientId);
        Core.Discard(Letter.ClientId);
        // Kept only as files so far.
        Core.Store.DropLetter(Letter.ClientId);
        Close();
    }

    /// <summary>Keeps the last words and closes.</summary>
    public async Task CloseAsync()
    {
        if (_isClosing) return;
        _isClosing = true;
        if (!_isDone)
        {
            foreach (var field in new[] { _to, _cc, _bcc }) field.Take();
            await _editor.FlushAsync();
            Keep();
            _isDone = true;
            if (Core.Store.Letter(Letter.ClientId) is null) Core.Store.DropLetter(Letter.ClientId);
            Core.Close(Letter.ClientId);
        }
        Close();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_isClosing || _isDone) return;
        e.Cancel = true;
        _ = CloseAsync();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _later.Stop();
        _editor.Dispose();
    }

    private bool Press(Key key, KeyModifiers held)
    {
        var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (held == command && key == Key.Enter) _ = SendAsync();
        else if (held == command && key == Key.S) Keep();
        else if (held == command && key == Key.W || held == KeyModifiers.None && key == Key.Escape) _ = CloseAsync();
        else return false;
        return true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled) e.Handled = Press(e.Key, e.KeyModifiers);
    }
}
