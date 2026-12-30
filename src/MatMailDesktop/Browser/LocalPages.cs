using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace MatMailDesktop.Browser;

/// <summary>What a page answers.</summary>
internal sealed record Answer(string Type, byte[] Body, int Status = 200, string Policy = "default-src 'none'")
{
    public static Answer Html(string text, string policy) => new("text/html; charset=utf-8", Encoding.UTF8.GetBytes(text), Policy: policy);
    public static Answer Missing { get; } = new("text/plain", [], 404);
    public static Answer Done { get; } = new("text/plain", [], 204);
}

internal sealed record Asked(string Method, IReadOnlyDictionary<string, string> Query, byte[] Body);

/// <summary>
/// The pages the browser in the window shows, served on this computer only. Every page has an address nobody can guess: a message does not know it, nor does another program of this computer, and it is gone with its
/// view. (The three browsers take HTML from memory only up to some size, and each in another way.)
/// </summary>
internal sealed class LocalPages : IDisposable
{
    private const int LargestHead = 16 * 1024, LargestBody = 60 * 1024 * 1024;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<string, Func<string, Asked, Task<Answer>>> _pages = new();
    private readonly string _host;

    public LocalPages()
    {
        _listener.Start();
        _host = "127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
        _ = AcceptAsync();
    }

    /// <summary>Adds a place for pages.</summary>
    /// <param name="answer">Gets what stands behind the address of the place ("cid/12/logo") and gives the page.</param>
    /// <returns>Its address, with a slash at the end.</returns>
    public Uri Add(Func<string, Asked, Task<Answer>> answer)
    {
        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(20));
        _pages[secret] = answer;
        return new Uri($"http://{_host}/{secret}/");
    }

    public void Remove(Uri place) => _pages.TryRemove(place.AbsolutePath.Trim('/'), out _);

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = Task.Run(() => ServeAsync(client));
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException) { return; }
            catch (SocketException) { }
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            using var _ = client;
            client.NoDelay = true;
            await using var stream = client.GetStream();
            while (await ReadAsync(stream) is { } request)
            {
                var answer = await AnswerAsync(request);
                var head = $"HTTP/1.1 {answer.Status} {(HttpStatusCode)answer.Status}\r\nContent-Type: {answer.Type}\r\nContent-Length: {answer.Body.Length}\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nX-Content-Type-Options: nosniff\r\n"
                    + $"Content-Security-Policy: {answer.Policy}\r\nCross-Origin-Resource-Policy: same-origin\r\nX-Frame-Options: DENY\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head), _stop.Token);
                await stream.WriteAsync(answer.Body, _stop.Token);
            }
        }
        catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException or FormatException) { }
    }

    private async Task<Answer> AnswerAsync((string Method, string Path, string Host, string Origin, byte[] Body) request)
    {
        // Only under its own name: a page of the internet whose name leads to this computer gets nothing. And only its own pages may send something.
        if (request.Host != _host || (request.Method != "GET" && request.Origin.Length > 0 && request.Origin != "http://" + _host)) return Answer.Missing;
        var (path, query) = request.Path.Split('?', 2) is [var before, var after] ? (before, after) : (request.Path, "");
        if (path.TrimStart('/').Split('/', 2) is not [var secret, var rest] || !_pages.TryGetValue(secret, out var page)) return Answer.Missing;
        var values = query.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(pair => pair.Split('=', 2)).GroupBy(pair => pair[0]).ToDictionary(pair => pair.Key, pair => pair.First().Length > 1 ? Uri.UnescapeDataString(pair.First()[1]) : "");
        try { return await page(Uri.UnescapeDataString(rest), new Asked(request.Method, values, request.Body)); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { return new Answer("text/plain", [], 500); }
    }

    private async Task<(string Method, string Path, string Host, string Origin, byte[] Body)?> ReadAsync(NetworkStream stream)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(LargestHead);
        try
        {
            var (length, end) = (0, -1);
            while (end < 0)
            {
                if (length == LargestHead) return null;
                var read = await stream.ReadAsync(buffer.AsMemory(length, LargestHead - length), _stop.Token);
                if (read == 0) return null;
                length += read;
                end = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
            }
            var lines = Encoding.ASCII.GetString(buffer, 0, end).Split("\r\n");
            if (lines[0].Split(' ') is not [var method, var path, _]) return null;
            string Header(string name) => lines.Skip(1).FirstOrDefault(line => line.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))?[(name.Length + 1)..].Trim() ?? "";
            var size = Header("Content-Length") is { Length: > 0 } text ? int.Parse(text, CultureInfo.InvariantCulture) : 0;
            if (size is < 0 or > LargestBody) return null;
            var body = new byte[size];
            var known = Math.Min(size, length - end - 4);
            buffer.AsSpan(end + 4, known).CopyTo(body);
            if (known < size) await stream.ReadExactlyAsync(body.AsMemory(known), _stop.Token);
            return (method, path, Header("Host"), Header("Origin"), body);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Dispose();
        _pages.Clear();
    }
}
