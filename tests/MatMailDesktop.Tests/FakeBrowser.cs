using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Input;
using MatMailDesktop.Browser;

namespace MatMailDesktop.Tests;

/// <summary>Without a screen there is no native view: it asks for the page as a browser does, and does by hand what the script of the editor does.</summary>
internal sealed partial class FakeBrowser : IBrowser
{
    private static readonly HttpClient Http = new();
    private BrowserOptions _options = null!;
    private Uri? _at;
    private string _text = "";

    public Control Control { get; } = new Border { Background = Avalonia.Media.Brushes.Transparent };
    public string Page { get; private set; } = "";
    /// <summary>The editor has its text and takes what is typed.</summary>
    public bool IsReady { get; private set; }
    public string Policy { get; private set; } = "";
    public bool HasScripts => _options.HasScripts;
    public bool IsReader => _options is { HasScripts: false };
    public Func<Key, KeyModifiers, bool>? KeyPressed { get; set; }

    public Task StartAsync(BrowserOptions options)
    {
        _options = options;
        return Task.CompletedTask;
    }

    public void Navigate(Uri address)
    {
        Assert.True(_options.Opens(address), $"it does not open its own page {address}");
        _ = LoadAsync(address);
    }

    private async Task LoadAsync(Uri address)
    {
        _at = address;
        using var answer = await Http.GetAsync(address);
        Policy = answer.Headers.GetValues("Content-Security-Policy").Single();
        Page = await answer.Content.ReadAsStringAsync();
        if (!_options.HasScripts) return;
        _text = await Http.GetStringAsync(new Uri(address, "text"));
        await PostAsync("ready", "");
        IsReady = true;
    }

    private async Task PostAsync(string path, string body)
    {
        using var content = new StringContent(body, Encoding.UTF8, new MediaTypeHeaderValue("text/html"));
        using var _ = await Http.PostAsync(new Uri(_at!, path), content);
    }

    /// <summary>Somebody types at the beginning.</summary>
    public Task TypeAsync(string html)
    {
        _text = html + _text;
        return PostAsync("text?n=0&own=1", _text);
    }

    public Task PressAsync(string path) => PostAsync(path, "");

    public void Run(string script)
    {
        if (Flush().Match(script) is { Success: true } flush) _ = PostAsync($"text?n={flush.Groups[1].Value}&own=0", _text);
        else if (script == "mm.load()") _ = Task.Run(async () => _text = await Http.GetStringAsync(new Uri(_at!, "text")));
        else if (script.StartsWith("mm.insert(", StringComparison.Ordinal)) _ = TypeAsync(System.Text.Json.JsonSerializer.Deserialize<string>(script[10..^1])!);
    }

    public void TakeFocus() { }
    public void GiveFocus() { }
    [GeneratedRegex(@"^mm\.flush\((\d+)\)$")] private static partial Regex Flush();
}
