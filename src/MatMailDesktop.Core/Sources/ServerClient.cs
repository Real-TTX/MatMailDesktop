using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MatMailDesktop.Core.Infrastructure;

namespace MatMailDesktop.Core.Sources;

// What the API for apps of MatMail answers (MatMail: docs/APP-API.md), as much of it as is used here.

public sealed record DeviceStart(string DeviceCode, string UserCode, string VerificationUrl, int Interval, int ExpiresIn);
public sealed record DeviceKey(string Token, string AccountName, string? Email);
public sealed record ServerMe(int Api, string Version, ServerUser User, ServerCompany? Company, List<ServerCompany> Companies, bool CanUseMail, string? Blocked, int MaxUploadMb);
public sealed record ServerUser(long Id, string DisplayName, string AccountName, string? Email);
public sealed record ServerCompany(long Id, string Name, bool IsHome, string? Address);

internal sealed record ServerFolder(long Id, string Name, string Path, string Kind, int Depth);
internal sealed record ServerMailbox(long Id, string Name, bool IsOwn, bool CanEdit, bool CanSend, bool CanManage, List<ServerFolder> Folders, string? Address);
internal sealed record ServerIdentity(string Address, string Label, long MailboxId, bool IsPrimary, bool IsOwn);
public sealed record ServerSignature(long Id, string Name, string Html, bool IsDefault, string Scope, long? MailboxId);
internal sealed record ServerSettings2(int MaxUploadMb);
internal sealed record ServerBootstrap(ServerBootstrapUser User, List<ServerMailbox> Mailboxes, List<ServerIdentity> Identities, List<ServerSignature> Signatures, ServerSettings2? Settings);
internal sealed record ServerBootstrapUser(long Id, string Name);

internal sealed record FolderState(long Id, long MailboxId, string Cursor, int Total, int Unread);
internal sealed record StateAnswer(List<FolderState> Folders, bool HasAttachmentNames = false);
internal sealed record ServerMessage(long Id, long MailboxId, long FolderId, string? MessageId, string? ThreadKey, string? Subject, string? FromName, string? FromAddress, string? ToSummary, string? Preview, DateTime ReceivedDate,
    long SizeBytes, bool IsRead, bool IsStarred, bool IsAnswered, bool IsForwarded, bool IsDraft, bool IsDeleted, bool HasAttachments, List<string>? AttachmentNames = null);
internal sealed record ChangesAnswer(bool Reset, List<ServerMessage>? Messages, string Cursor, bool More, int Total);
internal sealed record MessagesAnswer(List<ServerMessage> Messages, string? Next);
internal sealed record IdsAnswer(List<long> Ids);
internal sealed record UploadAnswer(string Id);
internal sealed record DraftAnswer(bool Ok, long? DraftId);
internal sealed record Refusal(string? Message, string? Error, string? Code);

/// <summary>Speaks with a MatMail server. Without a token only the sign-in works.</summary>
public sealed class ServerClient(HttpClient http, string url, string? token, long company = 0)
{
    public const string ClientName = "matmail-desktop";
    private const string Root = "/api/apps/v1/";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60), UploadLimit = TimeSpan.FromMinutes(20);

    /// <summary>What a person types, as docs/FORMAT.md writes it: with a scheme (https when there is none), host in lower case, no slash at the end.</summary>
    public static string Normalize(string address)
    {
        var text = address.Trim();
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        return Uri.TryCreate(text, UriKind.Absolute, out var parsed) && parsed.Scheme is "https" or "http" && parsed.Host.Length > 0 && parsed.UserInfo.Length == 0
            ? parsed.GetLeftPart(UriPartial.Path).TrimEnd('/') : throw new ArgumentException(T("Das ist keine gültige Adresse.", "This is not a valid address."), nameof(address));
    }

    public Task<DeviceStart> StartAsync(string deviceName, CancellationToken cancellationToken) => SendAsync<DeviceStart>(HttpMethod.Post, "device/start", new { client = ClientName, deviceName }, cancellationToken);

    /// <summary>null while the person has not answered yet.</summary>
    public async Task<DeviceKey?> PollAsync(string deviceCode, CancellationToken cancellationToken)
    {
        using var answer = await AskAsync(HttpMethod.Post, "device/poll", JsonContent.Create(new { deviceCode }), Limit, cancellationToken);
        return answer.StatusCode switch
        {
            HttpStatusCode.Accepted => null,
            HttpStatusCode.Forbidden => throw new SourceException(Trouble.Refused, T("Die Anmeldung wurde im Browser abgelehnt.", "The sign-in was refused in the browser.")),
            HttpStatusCode.Gone or HttpStatusCode.NotFound => throw new SourceException(Trouble.Refused, T("Die Zeit ist abgelaufen. Melde dich noch einmal an.", "The time is up. Sign in once more.")),
            _ => await ReadAsync<DeviceKey>(answer, cancellationToken)
        };
    }

    public Task<ServerMe> MeAsync(CancellationToken cancellationToken) => GetAsync<ServerMe>("me", cancellationToken);
    public Task LogoutAsync(CancellationToken cancellationToken) => DoAsync(HttpMethod.Post, "device/logout", null, cancellationToken);
    internal Task<T> GetAsync<T>(string path, CancellationToken cancellationToken) => SendAsync<T>(HttpMethod.Get, path, null, cancellationToken);

    internal async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var answer = await AskAsync(method, path, body is null ? null : JsonContent.Create(body, body.GetType()), Limit, cancellationToken);
        return await ReadAsync<T>(answer, cancellationToken);
    }

    internal async Task DoAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var answer = await AskAsync(method, path, body is null ? null : JsonContent.Create(body, body.GetType()), Limit, cancellationToken);
        await CheckAsync(answer, cancellationToken);
    }

    internal async Task<byte[]> BytesAsync(string path, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(UploadLimit);
        try
        {
            using var answer = await AskAsync(HttpMethod.Get, path, null, UploadLimit, limit.Token);
            await CheckAsync(answer, limit.Token);
            return await answer.Content.ReadAsByteArrayAsync(limit.Token);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && SourceException.IsNetwork(exception)) { throw Away(exception); }
    }

    internal async Task<string> UploadAsync(string file, string name, string type, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(file);
        using var part = new StreamContent(stream);
        part.Headers.ContentType = MediaTypeHeaderValue.TryParse(type, out var known) ? known : new MediaTypeHeaderValue("application/octet-stream");
        using var form = new MultipartFormDataContent { { part, "file", name } };
        using var answer = await AskAsync(HttpMethod.Post, "mail/attachments", form, UploadLimit, cancellationToken);
        return (await ReadAsync<UploadAnswer>(answer, cancellationToken)).Id;
    }

    /// <summary>The stream that says when something happened. It returns at the first word, and when the server ends it.</summary>
    /// <param name="onOpen">It is open: from here on nothing is missed.</param>
    /// <returns>True when something happened.</returns>
    internal async Task<bool> ListenAsync(Func<Task<bool>> onOpen, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Get, "mail/events", null);
        try
        {
            using var answer = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).WaitAsync(Limit, cancellationToken);
            await CheckAsync(answer, cancellationToken);
            using var reader = new StreamReader(await answer.Content.ReadAsStreamAsync(cancellationToken));
            if (await onOpen()) return true;
            // The server says something every 25 seconds; a line that is silent for longer is dead.
            while (await reader.ReadLineAsync(cancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(75), cancellationToken) is { } line)
                if (line.StartsWith("data:", StringComparison.Ordinal)) return true;
            return false;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && SourceException.IsNetwork(exception)) { throw Away(exception); }
    }

    private HttpRequestMessage Request(HttpMethod method, string path, HttpContent? content)
    {
        var request = new HttpRequestMessage(method, url + Root + path) { Content = content };
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (company > 0) request.Headers.Add("X-MatMail-Company", company.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.AcceptLanguage.ParseAdd(CoreLanguage.IsGerman ? "de" : "en");
        return request;
    }

    private async Task<HttpResponseMessage> AskAsync(HttpMethod method, string path, HttpContent? content, TimeSpan limit, CancellationToken cancellationToken)
    {
        using var request = Request(method, path, content);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);
        try { return await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token); }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && SourceException.IsNetwork(exception)) { throw Away(exception); }
    }

    private static SourceException Away(Exception inner) => new(Trouble.Away, T("Der Server ist nicht erreichbar.", "The server cannot be reached."), inner);

    private static async Task CheckAsync(HttpResponseMessage answer, CancellationToken cancellationToken)
    {
        if (answer.IsSuccessStatusCode) return;
        Refusal? said = null;
        try { said = await answer.Content.ReadFromJsonAsync<Refusal>(Json, cancellationToken); }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException) { }
        var words = said?.Message is { Length: > 0 } message ? message : said?.Error;
        throw (int)answer.StatusCode switch
        {
            401 => new SourceException(Trouble.SignedOut, T("Dieser Computer ist abgemeldet. Melde dich noch einmal an.", "This computer is signed out. Sign in once more.")),
            403 when said?.Code == "password" => new SourceException(Trouble.SignedOut, words ?? T("Setze zuerst im Browser ein neues Passwort.", "Set a new password in the browser first.")),
            403 when said?.Code == "twoFactor" => new SourceException(Trouble.SignedOut, words ?? T("Schalte zuerst im Browser den zweiten Faktor ein.", "Turn on the second factor in the browser first.")),
            404 when said is null => new SourceException(Trouble.Missing, T("Unter dieser Adresse antwortet kein MatMail, das Apps kennt.", "There is no MatMail that knows apps at this address.")),
            404 => new SourceException(Trouble.Missing, words ?? T("Das gibt es nicht mehr.", "This does not exist any more.")),
            408 or 429 or >= 500 => new SourceException(Trouble.Away, T("Der Server antwortet gerade nicht richtig.", "The server does not answer properly right now.")),
            _ => new SourceException(Trouble.Refused, words ?? $"HTTP {(int)answer.StatusCode}")
        };
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static async Task<TAnswer> ReadAsync<TAnswer>(HttpResponseMessage answer, CancellationToken cancellationToken)
    {
        await CheckAsync(answer, cancellationToken);
        try { return await answer.Content.ReadFromJsonAsync<TAnswer>(Json, cancellationToken) ?? throw new JsonException("empty"); }
        // A page of something else (a login of the hotel, a parked domain).
        catch (Exception exception) when (exception is JsonException or NotSupportedException) { throw new SourceException(Trouble.Missing, T("Unter dieser Adresse antwortet kein MatMail.", "There is no MatMail at this address."), exception); }
    }
}
