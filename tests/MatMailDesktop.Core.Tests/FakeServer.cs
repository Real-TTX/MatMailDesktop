using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MatMailDesktop.Core.Writing;
using MimeKit;

namespace MatMailDesktop.Core.Tests;

/// <summary>A small MatMail in memory: what docs/APP-API.md of MatMail says, with two companies. It answers MatCloud's sync as well (<see cref="Cloud"/>).</summary>
public sealed class FakeServer : HttpMessageHandler
{
    public sealed class Mail
    {
        public long Id { get; init; }
        public long Folder { get; set; }
        public required byte[] Raw { get; init; }
        public required MimeMessage Message { get; init; }
        public DateTime Came { get; init; }
        public bool IsRead { get; set; }
        public bool IsStarred { get; set; }
        public bool IsAnswered { get; set; }
        public bool IsDraft { get; set; }
        public long Change { get; set; }
        public string Thread { get; init; } = "";
        public string Key { get; init; } = "";
    }

    public sealed class Place { public long Id; public string Name = "", Kind = ""; public long Company; }

    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _listeners = [];
    private readonly Dictionary<string, (string Name, byte[] Data)> _uploads = [];
    private long _number = 100, _change = 1;
    private int _line;

    public const string Url = "https://mail.example.test";
    public FakeCloud Cloud { get; } = new();
    public string Token { get; set; } = "mdk_one";
    public List<Place> Folders { get; } = [];
    public List<Mail> Mails { get; } = [];
    public List<string> Asked { get; } = [];
    public bool IsAway { get; set; }
    public bool IsConfirmed { get; set; } = true;
    /// <summary>The answer to this gets lost once, after it was done.</summary>
    public string LosesAnswerOf { get; set; } = "\0";
    public (string Path, int Status, string Message)? Refuses { get; set; }
    /// <summary>The backup: every cursor from before is worth nothing.</summary>
    public int Epoch { get; set; } = 1;
    /// <summary>False: a server from before the names of attachments.</summary>
    public bool KnowsNames { get; set; } = true;
    public int SentCount { get; private set; }

    public FakeServer()
    {
        var id = 1L;
        foreach (var company in new[] { 1L, 2L })
            foreach (var kind in new[] { "Inbox", "Drafts", "Sent", "Archive", "Junk", "Trash" }) Folders.Add(new Place { Id = id++, Name = kind, Kind = kind, Company = company });
    }

    public long FolderOf(string kind, long company = 1) => Folders.First(folder => folder.Kind == kind && folder.Company == company).Id;

    public Mail Put(MimeMessage message, string kind = "Inbox", long company = 1, bool isRead = false, string key = "", bool isDraft = false)
    {
        using var stream = new MemoryStream();
        message.WriteTo(stream);
        Mail mail;
        lock (_gate)
        {
            var parent = Mails.FirstOrDefault(one => message.InReplyTo is not null && one.Message.MessageId == message.InReplyTo);
            mail = new Mail { Id = ++_number, Folder = FolderOf(kind, company), Raw = stream.ToArray(), Message = message, Came = message.Date.UtcDateTime, IsRead = isRead, Change = ++_change, Thread = parent?.Thread ?? "t" + _number, Key = key, IsDraft = isDraft };
            Mails.Add(mail);
        }
        Tell();
        return mail;
    }

    public void Change(Mail mail, Action<Mail> change)
    {
        lock (_gate) { change(mail); mail.Change = ++_change; }
        Tell();
    }

    public void Remove(Mail mail)
    {
        lock (_gate) { Mails.Remove(mail); _change++; }
        Tell();
    }

    private void Tell() { foreach (var one in _listeners.Values) one.Release(); }

    private static HttpResponseMessage Json(object? value, int status = 200) => new((HttpStatusCode)status) { Content = new StringContent(JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)), Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (IsAway) throw new HttpRequestException("away");
        if (request.RequestUri!.Host == FakeCloud.Host) return await Cloud.AnswerAsync(request, cancellationToken);
        var path = request.RequestUri.AbsolutePath["/api/apps/v1/".Length..];
        lock (_gate) Asked.Add($"{request.Method} {path}");
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
        if (path == "device/start") return Json(new { deviceCode = "dc", userCode = "ABCD-1234", verificationUrl = Url + "/Connect?code=ABCD-1234", interval = 1, expiresIn = 600 });
        if (path == "device/poll") return IsConfirmed ? Json(new { token = Token, accountName = "anna", email = "anna@example.test" }) : new HttpResponseMessage(HttpStatusCode.Accepted);
        if (request.Headers.Authorization?.Parameter != Token) return Json(new { message = "nein" }, 401);
        if (Refuses is { } no && path.StartsWith(no.Path, StringComparison.Ordinal)) return Json(new { message = no.Message }, no.Status);
        var company = request.Headers.TryGetValues("X-MatMail-Company", out var values) ? long.Parse(values.First(), System.Globalization.CultureInfo.InvariantCulture) : 1;
        if (path == "mail/events") return Events();
        var body = path == "mail/attachments" || request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        var upload = path == "mail/attachments" ? await request.Content!.ReadAsMultipartOrBytesAsync(cancellationToken) : default;
        HttpResponseMessage answer;
        lock (_gate) answer = Answer(request.Method.Method, path, query, body, company, upload);
        if (request.Method != HttpMethod.Get) Tell();
        if (!path.StartsWith(LosesAnswerOf, StringComparison.Ordinal)) return answer;
        LosesAnswerOf = "\0";
        throw new HttpRequestException("lost");
    }

    private HttpResponseMessage Events()
    {
        var (number, signal) = (Interlocked.Increment(ref _line), new SemaphoreSlim(0));
        _listeners[number] = signal;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Line(signal, () => _listeners.TryRemove(number, out _))) };
    }

    private string Cursor(long change) => $"{Epoch}.{change}";
    private object Shown(Mail mail) => new
    {
        id = mail.Id, mailboxId = 1, folderId = mail.Folder, messageId = mail.Message.MessageId, threadKey = mail.Thread, subject = mail.Message.Subject, fromName = mail.Message.From.Mailboxes.FirstOrDefault()?.Name, fromAddress = mail.Message.From.Mailboxes.FirstOrDefault()?.Address,
        toSummary = string.Join(", ", mail.Message.To.Mailboxes.Select(one => one.Name ?? one.Address)), preview = (mail.Message.TextBody ?? "").Trim(), receivedDate = mail.Came, sizeBytes = mail.Raw.Length, isRead = mail.IsRead, isStarred = mail.IsStarred, isAnswered = mail.IsAnswered,
        isForwarded = false, isDraft = mail.IsDraft, isDeleted = false, hasAttachments = mail.Message.Attachments.Any(), somethingNew = 1,
        attachmentNames = KnowsNames ? mail.Message.Attachments.OfType<MimePart>().Select(part => part.FileName) : null
    };

    private HttpResponseMessage Answer(string method, string path, System.Collections.Specialized.NameValueCollection query, JsonNode? body, long company, (string Name, byte[] Data) upload)
    {
        var folders = Folders.Where(folder => folder.Company == company).ToList();
        IEnumerable<Mail> Of(long folder) => Mails.Where(mail => mail.Folder == folder);
        List<Mail> Named() => [.. body!["ids"]!.AsArray().Select(id => Mails.FirstOrDefault(mail => mail.Id == (long)id!)).OfType<Mail>()];
        void Touch(IEnumerable<Mail> some, Action<Mail> change) { foreach (var mail in some.ToList()) { change(mail); mail.Change = ++_change; } }
        switch (method, path)
        {
            case (_, "device/logout"): Token = "gone"; return new HttpResponseMessage(HttpStatusCode.NoContent);
            case (_, "me"):
                return Json(new { api = 1, version = "1", user = new { id = 5, displayName = "Anna Beispiel", accountName = "anna", email = "anna@example.test" }, company = (object?)null, canUseMail = true, blocked = (string?)null, maxUploadMb = 25,
                    companies = new[] { new { id = 1, name = "Beispiel GmbH", isHome = true, address = "anna@example.test" }, new { id = 2, name = "Verein", isHome = false, address = "anna@verein.test" } } });
            case (_, "mail/bootstrap"):
                return Json(new
                {
                    user = new { id = 5, name = "Anna Beispiel" }, settings = new { maxUploadMb = 25 },
                    mailboxes = new[] { new { id = company, name = "Anna", isOwn = true, canEdit = true, canSend = true, canManage = true, address = "anna@example.test", folders = folders.Select(folder => new { id = folder.Id, name = folder.Name, path = folder.Name, kind = folder.Kind, depth = 0 }) } },
                    identities = new[] { new { address = company == 1 ? "anna@example.test" : "anna@verein.test", label = "Anna", mailboxId = company, isPrimary = true, isOwn = true } },
                    signatures = new[] { new { id = 1, name = "Büro", html = "<p>Viele Grüße<br>Anna</p>", isDefault = true, scope = "User", mailboxId = (long?)null } }
                });
            case (_, "sync/state"):
                return Json(new { hasAttachmentNames = KnowsNames, folders = folders.Select(folder => new { id = folder.Id, mailboxId = company, cursor = Cursor(Of(folder.Id).Select(mail => mail.Change).DefaultIfEmpty(0).Max()), total = Of(folder.Id).Count(), unread = Of(folder.Id).Count(mail => !mail.IsRead) }) });
            case (_, "mail/messages/flags"):
                Touch(Named(), mail =>
                {
                    if (body!["isRead"] is { } read) mail.IsRead = (bool)read;
                    if (body["isStarred"] is { } star) mail.IsStarred = (bool)star;
                });
                return Json(new { ok = true });
            case (_, "mail/messages/move"): Touch(Named(), mail => mail.Folder = (long)body!["folderId"]!); return Json(new { ok = true });
            case (_, "mail/messages/spam"): Touch(Named(), mail => mail.Folder = FolderOf((bool)body!["notSpam"]! ? "Inbox" : "Junk", company)); return Json(new { ok = true });
            case (_, "mail/messages/delete"):
                if ((bool)body!["permanent"]!) foreach (var mail in Named()) Mails.Remove(mail);
                else Touch(Named(), mail => mail.Folder = FolderOf("Trash", company));
                return Json(new { ok = true });
            case (_, "mail/attachments"): _uploads["u" + ++_number] = upload; return Json(new { id = "u" + _number });
            case ("POST", "mail/drafts"): return Json(new { ok = true, draftId = Write(body!, company, "Drafts").Id });
            case ("POST", "mail/send"):
                if (Mails.Any(mail => mail.Key == (string)body!["key"]! && mail.Folder == FolderOf("Sent", company))) return Json(new { ok = true });
                Write(body!, company, "Sent");
                SentCount++;
                if (Mails.FirstOrDefault(mail => mail.Id == (long?)body!["replyToMessageId"]) is { } original) Touch([original], mail => mail.IsAnswered = true);
                return Json(new { ok = true });
        }
        if (Regex.Match(path, @"^sync/folders/(\d+)/(\w+)$") is { Success: true } sync)
        {
            var folder = long.Parse(sync.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            var size = int.Parse(query["size"] ?? "200", System.Globalization.CultureInfo.InvariantCulture);
            if (sync.Groups[2].Value == "ids") return Json(new { ids = Of(folder).Select(mail => mail.Id) });
            if (sync.Groups[2].Value == "messages")
            {
                var some = Of(folder).Where(mail => query["before"] is not { } before || mail.Id < long.Parse(before, System.Globalization.CultureInfo.InvariantCulture)).OrderByDescending(mail => mail.Id).ToList();
                return Json(new { messages = some.Take(size).Select(Shown), next = some.Count > size ? some[size - 1].Id.ToString(System.Globalization.CultureInfo.InvariantCulture) : null });
            }
            if (query["since"] is not { } since) return Json(new { reset = false, messages = Array.Empty<object>(), cursor = Cursor(Of(folder).Select(mail => mail.Change).DefaultIfEmpty(0).Max()), more = false, total = Of(folder).Count() });
            if (!since.StartsWith(Epoch + ".", StringComparison.Ordinal)) return Json(new { reset = true, cursor = "", more = false, total = 0 });
            var known = long.Parse(since.Split('.')[1], System.Globalization.CultureInfo.InvariantCulture);
            var news = Of(folder).Where(mail => mail.Change > known).OrderBy(mail => mail.Change).ToList();
            return Json(new { reset = false, messages = news.Take(size).Select(Shown), cursor = Cursor(news.Take(size).Select(mail => mail.Change).DefaultIfEmpty(known).Max()), more = news.Count > size, total = Of(folder).Count() });
        }
        if (Regex.Match(path, @"^mail/messages/(\d+)/raw$") is { Success: true } raw)
            return Mails.FirstOrDefault(mail => mail.Id == long.Parse(raw.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)) is { } mail ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(mail.Raw) } : Json(new { message = "weg" }, 404);
        if (Regex.Match(path, @"^mail/drafts/(\d+)$") is { Success: true } draft)
        {
            Mails.RemoveAll(one => one.Id == long.Parse(draft.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) && one.IsDraft);
            return Json(new { ok = true });
        }
        if (path == "mail/folders") { Folders.Add(new Place { Id = ++_number, Name = (string)body!["path"]!, Kind = "Custom", Company = company }); return Json(new { ok = true }); }
        if (Regex.Match(path, @"^mail/folders/(\d+)(/empty)?$") is { Success: true } one2)
        {
            var folder = Folders.First(one => one.Id == long.Parse(one2.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
            if (method == "PATCH") folder.Name = (string)body!["path"]!;
            else if (method == "DELETE") Folders.Remove(folder);
            else Mails.RemoveAll(mail => mail.Folder == folder.Id);
            return Json(new { ok = true });
        }
        return Json(new { message = "Das kenne ich nicht: " + path }, 404);
    }

    private Mail Write(JsonNode body, long company, string kind)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress("Anna Beispiel", (string)body["from"]!));
        foreach (var one in body["to"]!.AsArray()) if (MimeText.Parse((string)one!) is { } person) message.To.Add(person);
        foreach (var one in body["bcc"]!.AsArray()) if (MimeText.Parse((string)one!) is { } person) message.Bcc.Add(person);
        message.Subject = (string)body["subject"]!;
        if ((string?)body["inReplyTo"] is { } parent) message.InReplyTo = parent.Trim('<', '>');
        var text = new BodyBuilder { HtmlBody = (string)body["html"]!, TextBody = MimeText.PlainText((string)body["html"]!) };
        foreach (var file in body["attachmentIds"]!.AsArray()) text.Attachments.Add(_uploads[(string)file!].Name, _uploads[(string)file!].Data);
        message.Body = text.ToMessageBody();
        using var stream = new MemoryStream();
        message.WriteTo(stream);
        if ((long?)body["draftId"] is { } old) Mails.RemoveAll(mail => mail.Id == old && mail.IsDraft);
        Mails.RemoveAll(mail => mail.IsDraft && mail.Key == (string)body["key"]!);
        var made = new Mail { Id = ++_number, Folder = FolderOf(kind, company), Raw = stream.ToArray(), Message = message, Came = DateTime.UtcNow, IsRead = true, Change = ++_change, Thread = Mails.FirstOrDefault(mail => mail.Id == (long?)body["replyToMessageId"])?.Thread ?? "t" + _number, Key = (string)body["key"]!, IsDraft = kind == "Drafts" };
        Mails.Add(made);
        return made;
    }

    /// <summary>The stream that says that something has happened.</summary>
    private sealed class Line(SemaphoreSlim signal, Action end) : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await signal.WaitAsync(cancellationToken);
            return Encoding.UTF8.GetBytes("event: change\ndata: 1\n\n", buffer.Span);
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { end(); base.Dispose(disposing); }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

internal static class Forms
{
    /// <summary>The one file of a form.</summary>
    public static async Task<(string Name, byte[] Data)> ReadAsMultipartOrBytesAsync(this HttpContent content, CancellationToken cancellationToken)
    {
        var part = ((MultipartFormDataContent)content).Single();
        return (part.Headers.ContentDisposition!.FileNameStar ?? part.Headers.ContentDisposition.FileName!.Trim('"'), await part.ReadAsByteArrayAsync(cancellationToken));
    }
}

/// <summary>The general sync of MatCloud in memory.</summary>
public sealed class FakeCloud
{
    public const string Host = "cloud.example.test";
    private readonly Lock _gate = new();
    private TaskCompletionSource _news = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _revision;
    public Dictionary<(string Collection, string Key), JsonObject> Items { get; } = [];
    public string Token { get; set; } = "ct_one";
    public string App { get; private set; } = "";

    public void Put(string collection, string key, string? data, DateTimeOffset at)
    {
        lock (_gate)
        {
            Items[(collection, key)] = new JsonObject { ["collection"] = collection, ["key"] = key, ["data"] = data, ["updatedAt"] = at, ["isDeleted"] = data is null, ["revision"] = ++_revision };
            _news.TrySetResult();
            _news = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath["/api/v1/".Length..];
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        static HttpResponseMessage Json(JsonNode? value, int status = 200) => new((HttpStatusCode)status) { Content = new StringContent(value?.ToJsonString() ?? "{}", Encoding.UTF8, "application/json") };
        if (path == "devices/link") { App = (string)body!["app"]!; return Json(new JsonObject { ["code"] = "WXYZ", ["verificationUrl"] = $"https://{Host}/Connect", ["pollToken"] = "pt", ["expiresInSeconds"] = 600, ["intervalSeconds"] = 1 }); }
        if (path == "devices/link/poll") return Json(new JsonObject { ["state"] = "Approved", ["login"] = new JsonObject { ["token"] = Token, ["deviceId"] = 1, ["account"] = new JsonObject { ["userName"] = "anna", ["displayName"] = "Anna" } } });
        if (request.Headers.Authorization?.Parameter != Token) return Json(new JsonObject { ["message"] = "nein" }, 401);
        if (path == "devices/logout") return new HttpResponseMessage(HttpStatusCode.NoContent);
        long Since() => long.Parse(query["since"]!, System.Globalization.CultureInfo.InvariantCulture);
        if (path == "sync/wait")
        {
            Task news;
            lock (_gate) { if (_revision > Since()) return Json(new JsonObject { ["latest"] = _revision }); news = _news.Task; }
            await Task.WhenAny(news, Task.Delay(25000, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            return Json(new JsonObject { ["latest"] = _revision });
        }
        lock (_gate)
        {
            if (path == "sync/changes") return Json(new JsonObject { ["items"] = new JsonArray([.. Items.Values.Where(item => (long)item["revision"]! > Since()).OrderBy(item => (long)item["revision"]!).Select(item => item.DeepClone())]), ["latest"] = _revision, ["hasMore"] = false });
            var results = new JsonArray();
            foreach (var item in body!["items"]!.AsArray())
            {
                var key = ((string)item!["collection"]!, (string)item["key"]!);
                var wins = !Items.TryGetValue(key, out var now) || (DateTimeOffset)item["updatedAt"]! > (DateTimeOffset)now["updatedAt"]!;
                if (wins)
                {
                    now = (JsonObject)item.DeepClone();
                    now["revision"] = ++_revision;
                    Items[key] = now;
                }
                results.Add(new JsonObject { ["collection"] = key.Item1, ["key"] = key.Item2, ["revision"] = (long)now!["revision"]!, ["applied"] = wins, ["current"] = wins ? null : now.DeepClone() });
            }
            // Whoever waits hears of it.
            _news.TrySetResult();
            _news = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return Json(new JsonObject { ["results"] = results, ["latest"] = _revision });
        }
    }
}
