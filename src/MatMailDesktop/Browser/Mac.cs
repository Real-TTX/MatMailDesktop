using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using static MatMailDesktop.Browser.ObjectiveC;

namespace MatMailDesktop.Browser;

/// <summary>What a program with a browser in it needs on macOS: the menu "Edit" (without it Cmd+C and Cmd+V reach no web page) and the print window for a PDF.</summary>
internal static class Mac
{
    /// <param name="isEditing">True while the keys go to the editor and not to a field of the program.</param>
    public static void AddEditMenu(Window window, Func<bool> isEditing)
    {
        var edit = new NativeMenu();
        void Add(string text, Key key, string action, Action<TextBox> own, KeyModifiers more = KeyModifiers.None)
        {
            var item = new NativeMenuItem(text) { Gesture = new KeyGesture(key, KeyModifiers.Meta | more) };
            item.Click += (_, _) =>
            {
                if (isEditing()) SendBool(Send(Class("NSApplication"), Selector("sharedApplication")), Selector("sendAction:to:from:"), Selector(action), IntPtr.Zero, IntPtr.Zero);
                else if (window.FocusManager?.GetFocusedElement() is TextBox box) own(box);
            };
            edit.Add(item);
        }
        Add(T("Widerrufen", "Undo"), Key.Z, "undo:", box => box.Undo());
        Add(T("Wiederholen", "Redo"), Key.Z, "redo:", box => box.Redo(), KeyModifiers.Shift);
        edit.Add(new NativeMenuItemSeparator());
        Add(T("Ausschneiden", "Cut"), Key.X, "cut:", box => box.Cut());
        Add(T("Kopieren", "Copy"), Key.C, "copy:", box => box.Copy());
        Add(T("Einsetzen", "Paste"), Key.V, "paste:", box => box.Paste());
        Add(T("Alles auswählen", "Select All"), Key.A, "selectAll:", box => box.SelectAll());
        NativeMenu.SetMenu(window, new NativeMenu { new NativeMenuItem(T("Bearbeiten", "Edit")) { Menu = edit } });
    }

    /// <summary>The window has the keys, not the page in it.</summary>
    public static bool HasKeys(Window window) =>
        window.TryGetPlatformHandle() is Avalonia.Platform.IMacOSTopLevelPlatformHandle handle && Send(handle.NSWindow, Selector("firstResponder")) == handle.NSView;

    /// <summary>The print window of macOS for a PDF, each page as large as it is.</summary>
    public static unsafe void Print(byte[] pdf)
    {
        Load("/System/Library/Frameworks/Quartz.framework/Quartz");
        IntPtr data;
        fixed (byte* bytes = pdf) data = Send(Class("NSData"), Selector("dataWithBytes:length:"), (IntPtr)bytes, (nuint)pdf.Length);
        var document = Send(Send(Class("PDFDocument"), Selector("alloc")), Selector("initWithData:"), data);
        if (document == IntPtr.Zero) throw new IOException(T("Das PDF ist beschädigt.", "The PDF is damaged."));
        // 0 = as large as it is; each page turned the way it fits.
        var printing = Send(document, Selector("printOperationForPrintInfo:scalingMode:autoRotate:"), Send(Class("NSPrintInfo"), Selector("sharedPrintInfo")), 0, true);
        if (printing != IntPtr.Zero) SendBool(printing, Selector("runOperation"));
        Send(document, Selector("release"));
    }
}
