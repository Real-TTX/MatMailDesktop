#if WINDOWS
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using MatDesktop;
using Microsoft.Web.WebView2.Core;

namespace MatMailDesktop.Browser;

/// <summary>WebView2 (Edge's engine, a part of Windows 10 and 11) in a child window.</summary>
internal sealed class WebView2Browser : NativeControlHost, IBrowser
{
    private const int WsChild = 0x40000000, WsVisible = 0x10000000, WsClipChildren = 0x02000000;
    private readonly TaskCompletionSource<IntPtr> _window = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IntPtr _hwnd;
    private CoreWebView2Controller? _controller;
    private TopLevel? _topLevel;
    public Func<Avalonia.Input.Key, Avalonia.Input.KeyModifiers, bool>? KeyPressed { get; set; }

    public WebView2Browser() => SizeChanged += (_, _) => Fit();

    public Control Control => this;

    public async Task StartAsync(BrowserOptions options)
    {
        var hwnd = await _window.Task;
        try
        {
            Directory.CreateDirectory(options.DataFolder);
            var environment = await CoreWebView2Environment.CreateAsync(null, options.DataFolder, new CoreWebView2EnvironmentOptions { Language = Code });
            _controller = await environment.CreateCoreWebView2ControllerAsync(hwnd);
        }
        catch (Exception exception) when (exception is WebView2RuntimeNotFoundException or COMException or ArgumentException or InvalidOperationException)
        {
            throw new BrowserMissingException(exception.Message, exception);
        }
        var core = _controller.CoreWebView2;
        core.Settings.IsStatusBarEnabled = core.Settings.IsZoomControlEnabled = core.Settings.IsPasswordAutosaveEnabled = core.Settings.IsGeneralAutofillEnabled = false;
        core.Settings.IsReputationCheckingRequired = false;
        core.Settings.IsScriptEnabled = options.HasScripts;
        // F5, Ctrl+P and the like belong to the program.
        core.Settings.AreBrowserAcceleratorKeysEnabled = core.Settings.AreDevToolsEnabled = options.IsDeveloper;
        core.Settings.AreDefaultScriptDialogsEnabled = false;
        // A page may ask for nothing: no camera, no place, no messages.
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.DownloadStarting += (_, e) => e.Cancel = true;
        core.NavigationStarting += (_, e) =>
        {
            if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var address) || !options.Opens(address)) e.Cancel = true;
        };
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var address)) options.Opens(address);
        };
        core.ProcessFailed += (_, e) =>
        {
            // The page asks the program again; what was typed up to half a second ago is there.
            if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive) core.Reload();
        };
        _controller.AcceleratorKeyPressed += (_, e) =>
        {
            if (e.KeyEventKind is not (CoreWebView2KeyEventKind.KeyDown or CoreWebView2KeyEventKind.SystemKeyDown) || KeyPressed is not { } pressed) return;
            var held = (GetKeyState(0x11) < 0 ? Avalonia.Input.KeyModifiers.Control : 0) | (GetKeyState(0x10) < 0 ? Avalonia.Input.KeyModifiers.Shift : 0) | (GetKeyState(0x12) < 0 ? Avalonia.Input.KeyModifiers.Alt : 0);
            var key = e.VirtualKey switch
            {
                >= 0x41 and <= 0x5A => Avalonia.Input.Key.A + (int)(e.VirtualKey - 0x41), >= 0x30 and <= 0x39 => Avalonia.Input.Key.D0 + (int)(e.VirtualKey - 0x30), >= 0x70 and <= 0x7B => Avalonia.Input.Key.F1 + (int)(e.VirtualKey - 0x70),
                0x0D => Avalonia.Input.Key.Enter, 0x1B => Avalonia.Input.Key.Escape, 0x2E => Avalonia.Input.Key.Delete, 0xBC => Avalonia.Input.Key.OemComma, _ => Avalonia.Input.Key.None
            };
            // AltGr is Ctrl and Alt: it writes a character.
            if (key != Avalonia.Input.Key.None && !(held.HasFlag(Avalonia.Input.KeyModifiers.Control) && held.HasFlag(Avalonia.Input.KeyModifiers.Alt))) e.Handled = pressed(key, held);
        };
        UseColours();
        ActualThemeVariantChanged += (_, _) => UseColours();
        Fit();
        _controller.IsVisible = IsEffectivelyVisible;
    }

    public void Navigate(Uri address) => _controller?.CoreWebView2.Navigate(address.AbsoluteUri);

    public void TakeFocus() => _controller?.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);

    public void GiveFocus()
    {
        if (_topLevel?.TryGetPlatformHandle() is { } window) SetFocus(window.Handle);
    }

    public void Run(string script) => _ = _controller?.CoreWebView2.ExecuteScriptAsync(script);

    private static Avalonia.Media.Color Surface => MatTheme.ToColor(MatTheme.ColorOf("--mat-surface"));
    private static WindowClass? _class;

    /// <summary>The engine takes seconds to start on a busy computer: until then its place has the colour of the window as well.</summary>
    private static string Coloured()
    {
        var brush = CreateSolidBrush(Surface.R | Surface.G << 8 | Surface.B << 16);
        if (_class is null)
        {
            var made = new WindowClass { Size = Marshal.SizeOf<WindowClass>(), Procedure = GetProcAddress(GetModuleHandle("user32.dll"), "DefWindowProcW"), Instance = GetModuleHandle(null), Background = brush, Name = "MatMailBrowser" };
            if (RegisterClassEx(ref made) == 0) return "Static";
            _class = made;
        }
        return _class.Value.Name;
    }

    /// <summary>Before a page has drawn anything it is as light or as dark as the window.</summary>
    private void UseColours()
    {
        if (_hwnd != IntPtr.Zero && _class is not null) SetClassLongPtr(_hwnd, -10, CreateSolidBrush(Surface.R | Surface.G << 8 | Surface.B << 16));
        if (_controller is null) return;
        var colour = Surface;
        _controller.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, colour.R, colour.G, colour.B);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel is Window window) window.PositionChanged += OnMoved;
        if (_topLevel is not null) _topLevel.ScalingChanged += OnScaled;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_topLevel is Window window) window.PositionChanged -= OnMoved;
        if (_topLevel is not null) _topLevel.ScalingChanged -= OnScaled;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && _controller is not null) _controller.IsVisible = IsVisible;
    }

    private void OnMoved(object? sender, PixelPointEventArgs e) => _controller?.NotifyParentWindowPositionChanged();
    private void OnScaled(object? sender, EventArgs e) => Fit();

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        _hwnd = CreateWindowEx(0, Coloured(), "", WsChild | WsVisible | WsClipChildren, 0, 0, 100, 100, parent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        _window.TrySetResult(_hwnd);
        return new PlatformHandle(_hwnd, "HWND");
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        _controller?.Close();
        _controller = null;
        DestroyWindow(control.Handle);
        _hwnd = IntPtr.Zero;
    }

    private void Fit()
    {
        if (_controller is null || _hwnd == IntPtr.Zero) return;
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        _controller.Bounds = new System.Drawing.Rectangle(0, 0, (int)Math.Round(Bounds.Width * scale), (int)Math.Round(Bounds.Height * scale));
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string windowName, int style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public int Size, Style;
        public IntPtr Procedure;
        public int ClassExtra, WindowExtra;
        public IntPtr Instance, Icon, Cursor, Background;
        public string? Menu;
        public string Name;
        public IntPtr SmallIcon;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegisterClassExW")]
    private static extern ushort RegisterClassEx(ref WindowClass one);

    [DllImport("user32.dll", EntryPoint = "SetClassLongPtrW")]
    private static extern IntPtr SetClassLongPtr(IntPtr hwnd, int index, IntPtr value);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(int colour);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetModuleHandleW")]
    private static extern IntPtr GetModuleHandle(string? name);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int key);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);
}
#endif
