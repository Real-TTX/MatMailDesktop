using Avalonia.Controls;

namespace MatMailDesktop.Browser;

/// <summary>WebKitGTK (the engine of GNOME Web) for a message and the editor.</summary>
internal sealed class LinuxBrowser : IBrowser
{
    private readonly LinuxWebView _view = new();
    public Func<Avalonia.Input.Key, Avalonia.Input.KeyModifiers, bool>? KeyPressed { get; set; }

    public Control Control => _view;

    public async Task StartAsync(BrowserOptions options)
    {
        if (LinuxWebView.Missing is { } missing) throw new BrowserMissingException(missing);
        await _view.StartAsync(new LinuxWebOptions(options.DataFolder) { IsDeveloper = options.IsDeveloper, OpensOutside = address => !options.Opens(address) });
    }

    public void Navigate(Uri address) => _view.Navigate(address);

    public void TakeFocus() => _view.TakeFocus();

    public void GiveFocus() => _view.GiveFocus();

    public void Run(string script) => _view.Run(script);
}
