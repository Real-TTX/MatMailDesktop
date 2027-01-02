using System.Net;
using System.Text.RegularExpressions;
using MatMailDesktop.Core.Business;
using MatMailDesktop.Core.Cloud;
using MatMailDesktop.Core.Infrastructure;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Sources;
using static MatMailDesktop.Core.Tests.TestPlace;

namespace MatMailDesktop.Core.Tests;

/// <summary>The same against real trial servers, when tests/local.json names them (tests/README.md). The small ones in memory only answer what we think a server says.</summary>
public sealed partial class LiveTests : IAsyncLifetime
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "matmail-live-" + Guid.NewGuid().ToString("N"))).FullName;
    private readonly Faults _line = new();
    private readonly List<MatMailApp> _apps = [];
    private readonly string _mark = Guid.NewGuid().ToString("N")[..8];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var app in _apps.ToList()) await EndAsync(app);
        _line.Really();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private MatMailApp Start(string data = "data")
    {
        var app = new MatMailApp(new AppPaths(Path.Combine(_root, data)) { IsSeparate = true }, "0.1.0", _line) { DeviceName = "Test " + data };
        app.Settings.Update(settings => settings with { UndoSeconds = 0 });
        _apps.Add(app);
        app.Start();
        return app;
    }

    private async Task EndAsync(MatMailApp app)
    {
        _apps.Remove(app);
        await app.StopAsync();
        app.Dispose();
    }

    private static IReadOnlyList<Message> In(MatMailApp app, MailAccount account, FolderKind kind, string subject) => [.. app.Store.Messages(new MailView { Kinds = [kind], Accounts = [account.Id] }).Where(message => message.Subject.Contains(subject, StringComparison.Ordinal))];
    private static Task Ready(MatMailApp app, MailAccount account) => Until(() => app.Status(account) is { State: SourceState.Connected, LastRound: not null }, 40);

    [LiveFact(nameof(Local.Server))]
    public async Task A_real_MatMail()
    {
        var place = Local.Read.Server!;
        var app = Start();
        await Assert.ThrowsAnyAsync<Exception>(() => app.ConnectServerAsync(place.Url + "/nothing-here", _ => { }, default));
        var accounts = await app.ConnectServerAsync(place.Url, start => _ = Web.ConfirmAsync(start.VerificationUrl, "Input.LoginName", "Input.Password", place), default);
        var account = accounts[0];
        await Task.WhenAll(accounts.Select(one => Ready(app, one)));
        await SendReadAndMoveAsync(app, account, place.User);

        // The answer to sending gets lost, and the program ends: after the next start it has gone out once.
        var lost = app.Writer.New(app.Senders.First(sender => sender.Account == account.Id), "", [place.User]) with { Subject = "Verloren " + _mark };
        _line.LosesAnswerOf = "mail/send";
        app.Send(lost);
        await Until(() => _line.LosesAnswerOf is null, 30);
        await EndAsync(app);
        app = Start();
        account = app.Account(account.Id)!;
        await Until(() => app.Store.Letters().Count == 0 && In(app, account, FolderKind.Sent, lost.Subject).Count > 0, 60);
        await Until(() => In(app, account, FolderKind.Inbox, lost.Subject).Count > 0, 40);
        await Task.Delay(1500);
        Assert.Single(In(app, account, FolderKind.Sent, lost.Subject));
        Assert.Single(In(app, account, FolderKind.Inbox, lost.Subject));

        // Without a connection: what is written and done waits, and goes out when the server is back.
        _line.IsAway = true;
        app.Refresh();
        await Until(() => app.Status(account).State == SourceState.Away, 40);
        var message = In(app, account, FolderKind.Inbox, lost.Subject)[0];
        app.Archive([message]);
        app.Send(app.Writer.New(app.Senders.First(sender => sender.Account == account.Id), "", [place.User]) with { Subject = "Unterwegs " + _mark });
        await Task.Delay(1000);
        Assert.Single(app.Store.Letters());
        _line.IsAway = false;
        app.Refresh();
        await Until(() => app.Store.Letters().Count == 0 && In(app, account, FolderKind.Inbox, "Unterwegs " + _mark).Count == 1 && In(app, account, FolderKind.Archive, lost.Subject).Count == 1, 60);

        // A second computer has the same picture.
        var other = Start("other");
        await other.ConnectServerAsync(place.Url, start => _ = Web.ConfirmAsync(start.VerificationUrl, "Input.LoginName", "Input.Password", place), default);
        await Ready(other, other.Account(account.Id)!);
        await Until(() => In(other, account, FolderKind.Archive, lost.Subject).Count == 1, 40);
        // It has loaded no text of it: the name of the file comes from the server.
        await Until(() => other.Store.Messages(new MailView { Query = "datei:märz", Accounts = [account.Id] }).Any(one => one.Subject == "Live " + _mark), 30);
        other.MarkRead(In(other, account, FolderKind.Inbox, "Unterwegs " + _mark), true);
        await Until(() => In(app, account, FolderKind.Inbox, "Unterwegs " + _mark)[0].IsRead, 40);
        foreach (var one in app.Accounts) await app.RemoveAsync(one, default);
        await other.SignOutAsync(default);
    }

    [LiveFact(nameof(Local.Mail))]
    public async Task A_real_mailbox_by_IMAP_and_SMTP()
    {
        var place = Local.Read.Mail!;
        var app = Start();
        var account = new MailAccount { Id = MailAccount.IdOfImap(place.Url, place.User), Address = place.User, SenderName = "Anna", Imap = new Endpoint { Host = place.Url, Port = place.Imap, Security = Security.Tls, User = place.User }, Smtp = new Endpoint { Host = place.Url, Port = place.Smtp, Security = Security.Tls, User = place.User } };
        // Its certificate is its own: nothing goes there until the person says so.
        List<string> trusted = [];
        while (true)
            try { await app.SaveImapAsync(account, new ImapSecret(place.Password, Certificates: trusted), default); break; }
            catch (SourceException exception) when (exception.Certificate is { } certificate && trusted.Count < 3) { trusted.Add(ImapLink.Accepted(certificate)); }
        Assert.NotEmpty(trusted);
        await Ready(app, account);
        await SendReadAndMoveAsync(app, account, place.User);
        await EndAsync(app);
        app = Start();
        await Ready(app, app.Account(account.Id)!);
        Assert.Single(In(app, account, FolderKind.Sent, "Live " + _mark), one => !one.Subject.StartsWith("Re:", StringComparison.Ordinal));
    }

    /// <summary>A letter with a signature and a file to oneself, a draft, an answer, and everything one does with a message.</summary>
    private async Task SendReadAndMoveAsync(MatMailApp app, MailAccount account, string address)
    {
        var sender = app.Senders.First(one => one.Account == account.Id);
        var letter = app.Writer.New(sender, "<p>Viele Grüße<br>Anna</p>", [address]) with { Subject = "Live " + _mark, HasOwnWords = true };
        letter = letter with { Html = "<div>Grüße aus <b>Köln</b> 🎄</div>" + letter.Html };
        letter = letter with { Files = [await app.Store.AddFileAsync(letter.ClientId, "Übersicht März.txt", "text/plain", new MemoryStream("Plan"u8.ToArray()), default)] };
        letter = app.Keep(letter);
        app.Close(letter.ClientId);
        await Until(() => In(app, account, FolderKind.Drafts, letter.Subject).Count == 1, 40);
        // On in the draft that lies at the source, as the window does.
        await Until(() => app.Store.Letters().Count == 0, 40);
        var draft = In(app, account, FolderKind.Drafts, letter.Subject)[0];
        letter = await app.Writer.FromDraftAsync(draft, await app.RawAsync(draft, default), sender, default);
        Assert.Equal("Übersicht März.txt", Assert.Single(letter.Files).Name);
        app.Send(letter);
        await Until(() => app.Store.Letters().Count == 0, 60);
        await Until(() => In(app, account, FolderKind.Inbox, letter.Subject).Count == 1 && In(app, account, FolderKind.Sent, letter.Subject).Count == 1 && In(app, account, FolderKind.Drafts, letter.Subject).Count == 0, 60);

        var message = In(app, account, FolderKind.Inbox, letter.Subject)[0];
        var raw = await app.RawAsync(message, default);
        var parsed = Core.Writing.MimeText.Load(raw);
        Assert.Contains("Grüße aus <b>Köln</b> 🎄", parsed.HtmlBody);
        Assert.Contains("Köln", parsed.TextBody);
        Assert.Equal("Übersicht März.txt", Assert.Single(parsed.Attachments).ContentDisposition!.FileName);
        Assert.True(message.HasAttachments);
        await Until(() => app.Store.Messages(new MailView { Query = "köln hat:anhang", Accounts = [account.Id] }).Any(one => one.Id == message.Id), 30);

        var answer = await app.Writer.AnswerAsync(message, raw, AnswerMode.Reply, sender, [address], "", default);
        app.Send(answer with { To = [address], Html = "<div>Passt!</div>" + answer.Html });
        await Until(() => app.Store.Letters().Count == 0 && In(app, account, FolderKind.Inbox, "Re: " + letter.Subject).Count == 1, 60);
        Assert.Equal(message.Thread, In(app, account, FolderKind.Inbox, "Re: " + letter.Subject)[0].Thread);
        await Until(() => In(app, account, FolderKind.Inbox, letter.Subject).First(one => !one.Subject.StartsWith("Re:", StringComparison.Ordinal)).IsAnswered, 40);

        message = In(app, account, FolderKind.Inbox, letter.Subject).First(one => !one.Subject.StartsWith("Re:", StringComparison.Ordinal));
        app.MarkRead([message], true);
        app.Star([message], true);
        app.MakeFolder(account.Id, app.Store.Folder(message.Folder)!.Mailbox, null, "Projekt " + _mark);
        await Until(() => app.Store.OpenOperations(account.Id) == 0 && app.Store.Folders(account.Id).Any(folder => folder.Name == "Projekt " + _mark), 40);
        await app.MoveAsync([message], app.Store.Folders(account.Id).First(folder => folder.Name == "Projekt " + _mark), false, default);
        await Until(() => app.Store.OpenOperations(account.Id) == 0, 40);
        app.Refresh();
        await Task.Delay(1500);
        var moved = Assert.Single(app.Store.Messages(new MailView { Query = letter.Subject, Accounts = [account.Id] }), one => one.FolderKind == FolderKind.Custom);
        Assert.True(moved is { IsRead: true, IsStarred: true });
        app.Archive([moved])!();
        app.Delete([moved]);
        await Until(() => app.Store.OpenOperations(account.Id) == 0, 40);
        await Until(() => In(app, account, FolderKind.Trash, letter.Subject).Count == 1, 40);
        app.Erase(In(app, account, FolderKind.Trash, letter.Subject));
        app.DeleteFolder(app.Store.Folders(account.Id).First(folder => folder.Name == "Projekt " + _mark));
        await Until(() => app.Store.OpenOperations(account.Id) == 0 && app.Store.Folders(account.Id).All(folder => folder.Name != "Projekt " + _mark), 40);
        app.Refresh();
        await Task.Delay(1500);
        Assert.Empty(In(app, account, FolderKind.Trash, letter.Subject));
    }

    [LiveFact(nameof(Local.Cloud))]
    public async Task A_real_MatCloud()
    {
        var place = Local.Read.Cloud!;
        Task Connect(MatMailApp app) => app.Cloud.ConnectAsync(place.Url, start => _ = Web.ConfirmAsync(start.VerificationUrl, "UserName", "Password", place), default);
        var (one, two) = (Start("one"), Start("two"));
        var signature = one.Store.Save(new Signature { Name = "Büro " + _mark, Html = "<p>Anna</p>", Text = "Anna" });
        await Connect(one);
        await Connect(two);
        await Until(() => two.Store.Records<Signature>().Any(record => record.Name == signature.Name), 60);
        two.Store.Save(two.Store.Records<Signature>().First(record => record.Id == signature.Id) with { Name = "Zuhause " + _mark });
        two.Store.Save(new SavedView { Name = "Rechnungen " + _mark, Query = "betreff:rechnung" });
        two.Cloud.Kick();
        await Until(() => one.Store.Records<Signature>().First(record => record.Id == signature.Id).Name == "Zuhause " + _mark && one.Store.Records<SavedView>().Any(view => view.Name == "Rechnungen " + _mark), 60);
        one.Store.Delete<Signature>(signature.Id);
        foreach (var view in one.Store.Records<SavedView>()) one.Store.Delete<SavedView>(view.Id);
        one.Cloud.Kick();
        await Until(() => two.Store.Records<Signature>().All(record => record.Id != signature.Id) && two.Store.Records<SavedView>().Count == 0, 60);
        await one.Cloud.DisconnectAsync(default);
        Assert.False(one.Cloud.IsConnected);
        await two.Cloud.DisconnectAsync(default);
    }

    /// <summary>What a person does in the browser: sign in, compare the code, confirm.</summary>
    private static partial class Web
    {
        public static async Task ConfirmAsync(string address, string user, string password, Local.Place place)
        {
            using var http = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() });
            var url = new Uri(new Uri(place.Url), new Uri(address).PathAndQuery);
            var (at, page) = await GetAsync(http, url);
            if (page.Contains($"name=\"{password}\"", StringComparison.Ordinal)) (at, page) = await PostAsync(http, at, page, "", new() { [user] = place.User, [password] = place.Password });
            await PostAsync(http, at, page, "Approve|Confirm|Allow|Connect", []);
        }

        private static async Task<(Uri, string)> GetAsync(HttpClient http, Uri url)
        {
            using var answer = await http.GetAsync(url);
            return (answer.RequestMessage!.RequestUri!, await answer.Content.ReadAsStringAsync());
        }

        /// <summary>Sends the first form that has such a button, with what is hidden in it.</summary>
        private static async Task<(Uri, string)> PostAsync(HttpClient http, Uri at, string page, string button, Dictionary<string, string> typed)
        {
            foreach (Match form in Form().Matches(page))
            {
                var action = Regex.Match(form.Value, $"formaction=\"([^\"]*({button})[^\"]*)\"|<form[^>]*action=\"([^\"]*)\"", RegexOptions.IgnoreCase);
                if (!form.Value.Contains("post", StringComparison.OrdinalIgnoreCase) || typed.Count > 0 && !typed.Keys.All(form.Value.Contains)) continue;
                Dictionary<string, string> values = [];
                foreach (Match input in Hidden().Matches(form.Value))
                    if (Regex.Match(input.Value, "name=\"([^\"]*)\"") is { Success: true } name) values.TryAdd(name.Groups[1].Value, WebUtility.HtmlDecode(Regex.Match(input.Value, "value=\"([^\"]*)\"").Groups[1].Value));
                if (Regex.Match(form.Value, $"<button[^>]*name=\"([^\"]+)\"[^>]*value=\"([^\"]*({button})[^\"]*)\"", RegexOptions.IgnoreCase) is { Success: true } pressed && button.Length > 0) values[pressed.Groups[1].Value] = pressed.Groups[2].Value;
                foreach (var (key, value) in typed) values[key] = value;
                var target = WebUtility.HtmlDecode(action.Groups[1].Length > 0 ? action.Groups[1].Value : action.Groups[3].Value);
                using var answer = await http.PostAsync(target.Length > 0 ? new Uri(at, target) : at, new FormUrlEncodedContent(values));
                return (answer.RequestMessage!.RequestUri!, await answer.Content.ReadAsStringAsync());
            }
            throw new InvalidOperationException($"no form at {at}: {Regex.Replace(page, "<[^>]+>|\\s+", " ")}");
        }

        [GeneratedRegex("<form.*?</form>", RegexOptions.Singleline)] private static partial Regex Form();
        [GeneratedRegex("<input[^>]*type=\"hidden\"[^>]*>")] private static partial Regex Hidden();
    }

    /// <summary>The line to the servers, with what goes wrong on lines.</summary>
    private sealed class Faults() : DelegatingHandler(new SocketsHttpHandler())
    {
        public bool IsAway { get; set; }
        public string? LosesAnswerOf { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (IsAway) throw new HttpRequestException("away");
            var answer = await base.SendAsync(request, cancellationToken);
            if (LosesAnswerOf is not { } path || !request.RequestUri!.AbsolutePath.EndsWith(path, StringComparison.Ordinal)) return answer;
            LosesAnswerOf = null;
            // Everything is gone, not only this one answer: the program has no second chance before it ends.
            IsAway = true;
            _ = Task.Delay(1500, CancellationToken.None).ContinueWith(_ => IsAway = false, TaskScheduler.Default);
            answer.Dispose();
            throw new HttpRequestException("lost");
        }

        // Several programs share it, one after the other.
        protected override void Dispose(bool disposing) { }
        public void Really() => base.Dispose(true);
    }
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute(string place)
    {
        if (typeof(Local).GetProperty(place)!.GetValue(Local.Read) is null) Skip = $"tests/local.json names no trial server ({place}).";
    }
}
