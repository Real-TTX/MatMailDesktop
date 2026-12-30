using Avalonia.Media.Imaging;
using MatDesktop;
using MatMailDesktop.Core.Business;
using MatMailDesktop.Core.Models;

namespace MatMailDesktop;

/// <summary>The icon next to the clock or in the menu bar: how the accounts are, the window, a new message, and what has arrived.</summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly App _app;
    private readonly MatMailApp _core;
    private readonly MatTrayMenu _menu;
    private readonly MatTray _tray;

    public TrayIcon(App app, MatMailApp core)
    {
        (_app, _core) = (app, core);
        _menu = new MatTrayMenu(App.ProductName, App.Version, app.Quit)
        {
            Open = () => app.ShowWindow(),
            Info = () => app.ShowWindow(window => window.Go(MainWindow.About)),
            Settings = () => app.ShowWindow(window => window.Go(MainWindow.Settings)),
            LogFolder = () => Ui.OpenExternal(core.Paths.LogFolder)
        };
        Fill();
        _tray = new MatTray(app, _menu, new Bitmap(Ui.Open(OperatingSystem.IsMacOS() ? "tray-macos.png" : "logo-64.png")));
        core.StateChanged += OnChanged;
        core.FreshMail += OnFresh;
    }

    private void OnChanged() => Ui.Post(() =>
    {
        Fill();
        _tray.Refresh();
    });

    private void Fill()
    {
        var (colour, words, _) = StateLine.StateOf(_core);
        _menu.State = _core.Accounts.Count == 0 ? MatState.NotSetUp : colour switch
        {
            "Mat.Danger" => MatState.Custom(words, "--mat-danger", MatStateMark.Cross),
            "Mat.Warning" => MatState.Custom(words, "--mat-warning", MatStateMark.Ring),
            _ => MatState.Custom(words, "--mat-success", MatStateMark.None)
        };
        _menu.ClearOwn();
        if (_core.DefaultSender is not null) _menu.AddOwn(T("Neue Nachricht", "New message"), _app.Write);
    }

    private void OnFresh(IReadOnlyList<Message> messages) => Ui.Post(() =>
    {
        if (!_core.Settings.Read().TellsMail || messages.Count == 0) return;
        var (title, text) = WordsOf(messages);
        MatNotification.Show(title, text, isWarning: false, () => _app.ShowWindow(window => window.ShowMessage(messages[0])));
    });

    /// <summary>One message with what it is about; several as a number and who wrote.</summary>
    internal static (string Title, string Text) WordsOf(IReadOnlyList<Message> messages) => messages.Count == 1
        ? (messages[0].From, messages[0].Subject.Length > 0 ? messages[0].Subject : messages[0].Preview)
        : (F("{0} neue Nachrichten", "{0} new messages", messages.Count), string.Join(", ", messages.Select(message => message.From).Distinct().Take(4)));

    public void Dispose()
    {
        _core.StateChanged -= OnChanged;
        _core.FreshMail -= OnFresh;
        _tray.Dispose();
    }
}
