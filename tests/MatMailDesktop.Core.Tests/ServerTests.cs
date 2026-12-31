using MatMailDesktop.Core.Business;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Sources;
using static MatMailDesktop.Core.Tests.TestPlace;

namespace MatMailDesktop.Core.Tests;

/// <summary>A MatMail server as the source.</summary>
public sealed class ServerTests : IAsyncLifetime
{
    private readonly TestPlace _place = new();
    private MatMailApp _app = null!;
    private MailAccount _account = null!;

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _place.DisposeAsync();

    private async Task ConnectAsync()
    {
        _app = _place.Start();
        DeviceStart? shown = null;
        var accounts = await _app.ConnectServerAsync("Mail.Example.Test/", start => shown = start, default);
        Assert.Equal("ABCD-1234", shown!.UserCode);
        _account = accounts[0];
        await Until(() => accounts.All(account => _app.Status(account) is { State: SourceState.Connected, LastRound: not null }));
    }

    private IReadOnlyList<Message> In(FolderKind kind) => _app.Store.Messages(new MailView { Kinds = [kind], Accounts = [_account.Id] });
    private Letter Written(string to = "ben@example.test") => _app.Writer.New(_app.Senders.First(sender => sender.Account == _account.Id), _app.SignatureOf(_account.Id, false), [to]) with { Subject = "Angebot" };

    [Fact]
    public async Task Every_company_is_an_account_and_its_mail_is_here()
    {
        for (var i = 0; i < 620; i++) _place.Server.Put(Mail($"Nachricht {i}", at: DateTimeOffset.Now.AddMinutes(-i)), isRead: i > 2);
        _place.Server.Put(Mail("Vereinsabend"), company: 2);
        await ConnectAsync();
        Assert.Equal(["Beispiel GmbH", "Verein"], _app.Accounts.Select(account => account.Title));
        Assert.Equal(620, In(FolderKind.Inbox).Count);
        Assert.Equal(3, _app.Store.Folders(_account.Id).First(folder => folder.Kind == FolderKind.Inbox).Unread);
        Assert.Single(_app.Store.Messages(new MailView { Kinds = [FolderKind.Inbox], Accounts = [_app.Accounts[1].Id] }));
        Assert.Contains("Viele Grüße", _app.SignatureOf(_account.Id, false));
        // Something new is told through the open line.
        IReadOnlyList<Message> fresh = [];
        _app.FreshMail += messages => fresh = messages;
        _place.Server.Put(Mail("Ganz neu"));
        await Until(() => fresh.Count == 1 && fresh[0].Subject == "Ganz neu");
    }

    [Fact]
    public async Task What_the_person_does_shows_at_once_and_reaches_the_server()
    {
        var mail = _place.Server.Put(Mail("Rechnung"));
        var other = _place.Server.Put(Mail("Werbung"));
        await ConnectAsync();
        var message = In(FolderKind.Inbox).First(one => one.Subject == "Rechnung");
        _app.MarkRead([message], true);
        _app.Star([message], true);
        Assert.True(_app.Store.Message(message.Id) is { IsRead: true, IsStarred: true });
        await Until(() => mail is { IsRead: true, IsStarred: true });
        var back = _app.Archive([message]);
        Assert.Equal(FolderKind.Archive, _app.Store.Message(message.Id)!.FolderKind);
        await Until(() => mail.Folder == _place.Server.FolderOf("Archive"));
        back!();
        await Until(() => mail.Folder == _place.Server.FolderOf("Inbox"));
        _app.Spam([In(FolderKind.Inbox).First(one => one.Subject == "Werbung")]);
        await Until(() => other.Folder == _place.Server.FolderOf("Junk"));
        _app.Delete([message]);
        await Until(() => mail.Folder == _place.Server.FolderOf("Trash"));
        _app.Erase(In(FolderKind.Trash));
        await Until(() => !_place.Server.Mails.Contains(mail) && In(FolderKind.Trash).Count == 0);
        _app.MakeFolder(_account.Id, "1", null, "Projekte");
        await Until(() => _app.Store.Folders(_account.Id).Any(folder => folder.Name == "Projekte"));
    }

    [Fact]
    public async Task Without_a_server_everything_goes_on_and_is_told_later_also_after_a_restart()
    {
        var mail = _place.Server.Put(Mail("Bericht", text: "Der Umsatz ist gestiegen"));
        await ConnectAsync();
        await Until(() => In(FolderKind.Inbox)[0].IsKept);
        _place.Server.IsAway = true;
        _app.Archive(In(FolderKind.Inbox));
        await Until(() => _app.Status(_account).State == SourceState.Away);
        _app.Send(Written());
        await _place.EndAsync(_app);
        _app = _place.Start();
        Assert.Equal("Bericht", Assert.Single(In(FolderKind.Archive)).Subject);
        Assert.Single(_app.Store.Messages(new MailView { Query = "umsatz" }));
        Assert.NotEmpty(await _app.RawAsync(In(FolderKind.Archive)[0], default));
        // The program that has just started tries at once: for a moment the letter is on its way again.
        Assert.True(Assert.Single(_app.Store.Letters()).State is LetterState.Waiting or LetterState.Sending);
        await Until(() => _app.Status(_account).State == SourceState.Away);
        _place.Server.IsAway = false;
        _app.Refresh();
        await Until(() => mail.Folder == _place.Server.FolderOf("Archive"));
        await Until(() => _app.Store.Letters().Count == 0 && _place.Server.SentCount == 1, 30);
    }

    [Fact]
    public async Task An_answer_that_got_lost_sends_nothing_twice()
    {
        var original = _place.Server.Put(Mail("Frage"));
        await ConnectAsync();
        _place.Server.LosesAnswerOf = "mail/send";
        var message = In(FolderKind.Inbox)[0];
        var raw = await _app.RawAsync(message, default);
        var letter = await _app.Writer.AnswerAsync(message, raw, AnswerMode.Reply, _app.SenderFor(message, raw)!, [_account.Address], "", default);
        Assert.Equal("Re: Frage", letter.Subject);
        using (var file = new MemoryStream("Inhalt"u8.ToArray())) letter = letter with { Files = [await _app.Store.AddFileAsync(letter.ClientId, "Größe.txt", "text/plain", file, default)] };
        _app.Send(letter);
        await Until(() => _place.Server.SentCount == 1);
        await Until(() => _app.Store.Letters().Count == 0, 20);
        Assert.Equal(1, _place.Server.SentCount);
        var sent = _place.Server.Mails.Single(mail => mail.Folder == _place.Server.FolderOf("Sent"));
        Assert.Equal("Größe.txt", ((MimeKit.MimePart)sent.Message.Attachments.Single()).FileName);
        await Until(() => In(FolderKind.Sent).Count == 1 && _app.Store.Message(message.Id)!.IsAnswered);
        Assert.True(original.IsAnswered);
    }

    [Fact]
    public async Task A_draft_is_kept_at_the_server_and_goes_with_the_letter()
    {
        await ConnectAsync();
        var letter = Written();
        _app.Open(letter.ClientId);
        _app.Keep(letter);
        _app.Close(letter.ClientId);
        await Until(() => _place.Server.Mails.Any(mail => mail.IsDraft) && _app.Store.Letters().Count == 0 && In(FolderKind.Drafts).Count == 1);
        // Another window goes on with it.
        var draft = In(FolderKind.Drafts)[0];
        var again = await _app.Writer.FromDraftAsync(draft, await _app.RawAsync(draft, default), _app.DefaultSender!, default);
        Assert.Equal("Angebot", again.Subject);
        Assert.Equal(["ben@example.test"], again.To);
        _app.Send(again);
        await Until(() => _place.Server.SentCount == 1 && !_place.Server.Mails.Any(mail => mail.IsDraft) && In(FolderKind.Drafts).Count == 0);
    }

    [Fact]
    public async Task A_refused_letter_says_why_and_can_be_changed()
    {
        await ConnectAsync();
        _place.Server.Refuses = ("mail/send", 400, "Das Postfach ist voll.");
        var letter = _app.Send(Written());
        await Until(() => _app.Store.Letter(letter.ClientId)?.State == LetterState.Failed);
        Assert.Equal("Das Postfach ist voll.", _app.Store.Letter(letter.ClientId)!.Problem);
        _place.Server.Refuses = null;
        var again = _app.TakeBack(letter.ClientId)!;
        Assert.Equal(LetterState.Draft, again.State);
        _app.Send(again);
        await Until(() => _place.Server.SentCount == 1 && _app.Store.Letters().Count == 0);
    }

    [Fact]
    public async Task A_letter_can_be_taken_back_and_one_for_later_waits()
    {
        await ConnectAsync();
        _app.Settings.Update(settings => settings with { UndoSeconds = 60 });
        var letter = _app.Send(Written());
        await Task.Delay(300);
        Assert.Equal(letter.ClientId, _app.TakeBack(letter.ClientId)!.ClientId);
        _app.Discard(letter.ClientId);
        var later = _app.Send(Written(), DateTimeOffset.Now.AddHours(2));
        var soon = _app.Send(Written());
        // Ending the program sends what only waits to be taken back, not what is for later.
        await _place.EndAsync(_app);
        Assert.Equal(1, _place.Server.SentCount);
        _app = _place.Start(isIdle: true);
        Assert.Equal(later.ClientId, Assert.Single(_app.Store.Letters()).ClientId);
        Assert.NotEqual(later.ClientId, soon.ClientId);
    }

    [Fact]
    public async Task A_restored_server_is_read_anew()
    {
        _place.Server.Put(Mail("Alt"));
        _place.Server.Put(Mail("Bleibt"));
        await ConnectAsync();
        _place.Server.Epoch++;
        _place.Server.Mails.RemoveAll(mail => mail.Message.Subject == "Alt");
        _app.Refresh();
        await Until(() => In(FolderKind.Inbox) is [{ Subject: "Bleibt" }]);
    }

    [Fact]
    public async Task Signed_out_in_the_browser_it_asks_and_keeps_what_waits()
    {
        await ConnectAsync();
        _place.Server.Token = "mdk_two";
        var letter = _app.Send(Written());
        await Until(() => _app.Status(_account).NeedsSignIn);
        Assert.Equal(LetterState.Waiting, _app.Store.Letter(letter.ClientId)!.State);
        await _app.ConnectServerAsync(FakeServer.Url, _ => { }, default);
        await Until(() => _place.Server.SentCount == 1);
        await _app.RemoveAsync(_account, default);
        Assert.Equal("mdk_two", _place.Server.Token); // the other company still needs the key
        await _app.RemoveAsync(_app.Accounts[0], default);
        Assert.Equal("gone", _place.Server.Token);
        Assert.Empty(_app.Accounts);
    }
}
