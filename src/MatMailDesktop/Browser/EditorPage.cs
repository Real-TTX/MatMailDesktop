using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using MatDesktop;
using MatMailDesktop.Core.Writing;

namespace MatMailDesktop.Browser;

/// <summary>The editor for a message, a signature or a template: a page with a script of its own that nothing else may run beside. What it sends is cleaned before anybody uses it.</summary>
internal sealed class EditorPage : ContentControl, IDisposable
{
    private readonly LocalPages _pages;
    private readonly string _hint, _dataFolder;
    private readonly Uri _place;
    private readonly IBrowser _browser = Browsers.Make();
    private readonly ConcurrentDictionary<int, TaskCompletionSource> _waiting = new();
    private readonly TaskCompletionSource _isReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string _html, _variables = "";
    private int _number;
    private bool _isStarted;

    /// <param name="hint">What stands in the empty text.</param>
    public EditorPage(LocalPages pages, string dataFolder, string html, string hint)
    {
        (_pages, _dataFolder, _html, _hint) = (pages, dataFolder, SafeHtml.CleanLetter(html), hint);
        _place = pages.Add(AnswerAsync);
        Content = _browser.Control;
        AttachedToVisualTree += (_, _) => _ = StartAsync();
        ActualThemeVariantChanged += (_, _) => _browser.Run($"document.getElementById('look').textContent={System.Text.Json.JsonSerializer.Serialize(Look.Variables())}");
    }

    protected override Type StyleKeyOverride => typeof(ContentControl);

    /// <summary>The text as it was last sent; ask <see cref="FlushAsync"/> before it is used for good.</summary>
    public string Html => _html;
    /// <summary>The person has typed into it.</summary>
    public bool HasOwnWords { get; private set; }

    /// <summary>All of them come on the thread of the window.</summary>
    public event Action? Changed;
    public event Action? SendWanted;
    public event Action? PictureWanted;
    public event Action<string, string, byte[]>? FileDropped;
    public event Action<string>? Failed;
    public Func<Key, KeyModifiers, bool>? KeyPressed { get => _browser.KeyPressed; set => _browser.KeyPressed = value; }
    internal Uri Place => _place;

    private async Task StartAsync()
    {
        if (_isStarted) return;
        _isStarted = true;
        _variables = Look.Variables();
        try
        {
            await _browser.StartAsync(new BrowserOptions(_dataFolder, HasScripts: true) { Opens = Opens });
            _browser.Navigate(_place);
        }
        catch (BrowserMissingException exception) { Failed?.Invoke(exception.Message); }
    }

    private bool Opens(Uri address)
    {
        if (address.Authority == _place.Authority) return address.AbsolutePath == _place.AbsolutePath;
        if (address.Scheme is "https" or "http") Ui.Post(() => Ui.OpenPage(address.AbsoluteUri));
        return address.AbsoluteUri == "about:blank";
    }

    private Task<Answer> AnswerAsync(string path, Asked asked)
    {
        var isPost = asked.Method == "POST";
        switch (path)
        {
            case "": return Task.FromResult(Page());
            case "text" when !isPost: return Task.FromResult(new Answer("text/html; charset=utf-8", Encoding.UTF8.GetBytes(_html)));
            case "text":
                _html = SafeHtml.CleanLetter(Encoding.UTF8.GetString(asked.Body));
                HasOwnWords |= asked.Query.GetValueOrDefault("own") == "1";
                if (int.TryParse(asked.Query.GetValueOrDefault("n"), CultureInfo.InvariantCulture, out var number) && _waiting.TryRemove(number, out var waiting)) waiting.TrySetResult();
                Ui.Post(() => Changed?.Invoke());
                break;
            case "ready" when isPost: _isReady.TrySetResult(); break;
            case "send" when isPost: Ui.Post(() => SendWanted?.Invoke()); break;
            case "picture" when isPost: Ui.Post(() => PictureWanted?.Invoke()); break;
            case "file" when isPost:
                var name = asked.Query.GetValueOrDefault("name") is { Length: > 0 } given ? Path.GetFileName(given) : "file";
                Ui.Post(() => FileDropped?.Invoke(name, MimeKit.MimeTypes.GetMimeType(name), asked.Body));
                break;
            default: return Task.FromResult(Answer.Missing);
        }
        return Task.FromResult(Answer.Done);
    }

    private Answer Page()
    {
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        var command = OperatingSystem.IsMacOS() ? "⌘" : T("Strg+", "Ctrl+");
        string Button(string what, string icon, string name, bool hasState = false) => $"<button type=\"button\" data-do=\"{what}\"{(hasState ? " data-state" : "")} title=\"{Look.Encode(name)}\" aria-label=\"{Look.Encode(name)}\">{Look.Icon(icon)}</button>";
        var bar = Button("bold", "bold", $"{T("Fett", "Bold")} ({command}B)", true) + Button("italic", "italic", $"{T("Kursiv", "Italic")} ({command}I)", true) + Button("underline", "underline", $"{T("Unterstrichen", "Underline")} ({command}U)", true)
            + Button("strikeThrough", "strikethrough", T("Durchgestrichen", "Strikethrough"), true) + "<i></i>" + Button("insertUnorderedList", "list", T("Aufzählung", "Bullets"), true) + Button("insertOrderedList", "list-ordered", T("Nummerierung", "Numbers"), true)
            + Button("quote", "indent", T("Zitat", "Quote")) + "<i></i>" + Button("link", "link", $"{T("Link", "Link")} ({command}K)") + Button("picture", "image", T("Bild einfügen", "Insert a picture")) + "<i></i>" + Button("removeFormat", "clear-format", T("Formatierung entfernen", "Clear formatting"));
        var html = $"<!doctype html><html lang=\"{(IsGerman ? "de" : "en")}\"><head><meta charset=\"utf-8\"><title>MatMail</title><style id=\"look\">{_variables}</style><style>{Look.File("editor.css")}</style></head><body><div id=\"bar\" role=\"toolbar\">{bar}</div>"
            + $"<form id=\"link\"><input id=\"address\" placeholder=\"https://\" aria-label=\"{Look.Encode(T("Adresse des Links", "Address of the link"))}\"><button>{Look.Encode(T("Übernehmen", "Apply"))}</button></form>"
            + $"<div id=\"page\"><div id=\"text\" contenteditable=\"true\" role=\"textbox\" aria-multiline=\"true\" spellcheck=\"true\" aria-label=\"{Look.Encode(_hint)}\" data-hint=\"{Look.Encode(_hint)}\"></div></div><script nonce=\"{nonce}\">{Look.File("editor.js")}</script></body></html>";
        return Answer.Html(html, $"default-src 'none'; script-src 'nonce-{nonce}'; style-src 'unsafe-inline'; img-src data:; connect-src 'self'; form-action 'none'; base-uri 'none'; frame-ancestors 'none'");
    }

    /// <summary>Gets the very last key. A page that does not answer keeps nobody waiting: then what it sent before counts.</summary>
    public async Task FlushAsync()
    {
        if (!_isReady.Task.IsCompleted) return;
        var number = Interlocked.Increment(ref _number);
        var waiting = _waiting[number] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _browser.Run($"mm.flush({number})");
        await Task.WhenAny(waiting.Task, Task.Delay(TimeSpan.FromSeconds(3)));
        _waiting.TryRemove(number, out _);
    }

    /// <summary>Puts another text into it (another signature).</summary>
    public void Show(string html)
    {
        _html = SafeHtml.CleanLetter(html);
        _browser.Run("mm.load()");
    }

    public void Insert(string html) => _browser.Run($"mm.insert({System.Text.Json.JsonSerializer.Serialize(html)})");

    public async Task WriteAsync()
    {
        if (await Task.WhenAny(_isReady.Task, Task.Delay(TimeSpan.FromSeconds(10))) != _isReady.Task) return;
        _browser.TakeFocus();
        _browser.Run("mm.focus()");
    }

    public void Dispose() => _pages.Remove(_place);
}
