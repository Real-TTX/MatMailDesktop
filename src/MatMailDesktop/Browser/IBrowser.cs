using Avalonia.Controls;
using Avalonia.Input;

namespace MatMailDesktop.Browser;

/// <param name="HasScripts">False for the page that shows a message: not even its own scripts would run there.</param>
internal sealed record BrowserOptions(string DataFolder, bool HasScripts, bool IsDeveloper = false)
{
    /// <summary>Asked before a page opens, also for a link in a new window: false = not in here. It comes from any thread and may not wait.</summary>
    public required Func<Uri, bool> Opens { get; init; }
}

/// <summary>The browser of the system in a control: WebView2 (Windows), WKWebView (macOS), WebKitGTK (Linux). It shows a message and the editor.</summary>
internal interface IBrowser
{
    Control Control { get; }

    /// <summary>Throws a <see cref="BrowserMissingException"/> when the system has none.</summary>
    Task StartAsync(BrowserOptions options);

    void Navigate(Uri address);

    /// <summary>The keys go to the page.</summary>
    void TakeFocus();

    /// <summary>The keys go to the window around it.</summary>
    void GiveFocus();

    /// <summary>A script in the page of the editor.</summary>
    void Run(string script);

    /// <summary>A key with Ctrl, or one that writes nothing, pressed in the page: true when the window has taken it. Only where the system asks (Windows); on a Mac the menu bar takes them.</summary>
    Func<Key, KeyModifiers, bool>? KeyPressed { get; set; }
}

internal sealed class BrowserMissingException(string message, Exception? inner = null) : Exception(message, inner);

internal static class Browsers
{
    /// <summary>Tests give their own: without a screen there is no native view.</summary>
    public static Func<IBrowser> Make { get; set; } = () =>
#if WINDOWS
        new WebView2Browser();
#else
        OperatingSystem.IsMacOS() ? new WebKitBrowser() : OperatingSystem.IsLinux() ? new LinuxBrowser() : throw new BrowserMissingException("MatMail runs on Windows, macOS and Linux.");
#endif
}
