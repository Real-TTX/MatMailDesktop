using MatMailDesktop.Core.Business;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Sources;
using MatMailDesktop.Core.Writing;
using static MatMailDesktop.Core.Tests.TestPlace;

namespace MatMailDesktop.Core.Tests;

/// <summary>A mailbox straight at a provider.</summary>
public sealed class ImapTests : IAsyncLifetime
{
    private readonly TestPlace _place = new();
    private MatMailApp _app = null!;
    private MailAccount _account = null!;

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _place.DisposeAsync();

    private async Task ConnectAsync()
    {
        _app = _place.Start();
        _account = await _place.AddImapAsync(_app);
    }

    private IReadOnlyList<Message> In(FolderKind kind) => _app.Store.Messages(new MailView { Kinds = [kind], Accounts = [_account.Id] });
    private Letter Written(string to = "ben@example.test") => _app.Writer.New(_app.DefaultSender!, "<p>Anna</p>", [to]) with { Subject = "Angebot für Köln" };

    [Fact]
    public async Task Folders_and_messages_come_with_what_a_list_shows()
    {
        var first = Mail("Grüße aus Köln", "Jörg Müller <joerg@example.test>", "Schön war es", at: DateTimeOffset.Now.AddHours(-3));
        _place.Imap.Put("INBOX", first, "\\Seen");
        _place.Imap.Put("INBOX", Mail("Re: Grüße aus Köln", answers: first.MessageId, files: ("plan.pdf", [1, 2, 3])), "\\Flagged");
        for (var i = 0; i < 450; i++) _place.Imap.Put("Projekte/Haus", Mail($"Bau {i}", at: DateTimeOffset.Now.AddDays(-200)));
        await ConnectAsync();
        var inbox = _app.Store.Conversations(new MailView { Kinds = [FolderKind.Inbox] });
        var one = Assert.Single(inbox);
        Assert.Equal((2, 1), (one.Count, one.Unread));
        Assert.True(one.IsStarred && one.HasAttachments);
        var old = In(FolderKind.Inbox).First(message => message.IsRead);
        Assert.Equal(("Grüße aus Köln", "Jörg Müller", "Schön war es"), (old.Subject, old.FromName, old.Preview));
        var house = _app.Store.Folders(_account.Id).Single(folder => folder.Path == "Projekte/Haus");
        Assert.Equal((450, 1, FolderKind.Custom), (house.Total, house.Depth, house.Kind));
        Assert.Equal(FolderKind.Sent, _app.Store.Folders(_account.Id).Single(folder => folder.Name == "Sent").Kind);
    }

    [Fact]
    public async Task A_fresh_mailbox_gets_the_folders_it_needs()
    {
        _place.Imap.Boxes.RemoveAll(box => box.Name is not ("INBOX" or "Projekte"));
        await ConnectAsync();
        Assert.Equal([FolderKind.Inbox, FolderKind.Drafts, FolderKind.Sent, FolderKind.Archive, FolderKind.Trash, FolderKind.Custom], _app.Store.Folders(_account.Id).Select(folder => folder.Kind));
        Assert.Equal(["Archive", "Drafts", "INBOX", "Projekte", "Sent", "Trash"], _place.Imap.Boxes.Select(box => box.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Mail_that_comes_while_the_other_folders_are_looked_at_is_not_missed()
    {
        var isFirst = true;
        _place.Imap.Hears = line =>
        {
            if (!line.Contains("Trash", StringComparison.Ordinal) || line.Contains("LIST", StringComparison.Ordinal) || !isFirst) return;
            isFirst = false;
            _place.Imap.Put("INBOX", Mail("Dazwischen"));
        };
        await ConnectAsync();
        await Until(() => In(FolderKind.Inbox).Count == 1);
        Assert.False(isFirst);
    }

    [Theory]
    [InlineData("IMAP4rev1 IDLE UIDPLUS MOVE CONDSTORE SPECIAL-USE NAMESPACE PREVIEW LITERAL+")]
    [InlineData("IMAP4rev1 IDLE")]
    public async Task Both_sides_see_what_the_other_has_done(string capabilities)
    {
        _place.Imap.Capabilities = capabilities;
        var mail = _place.Imap.Put("INBOX", Mail("Rechnung"));
        var gone = _place.Imap.Put("INBOX", Mail("Wird gelöscht"));
        await ConnectAsync();
        var fresh = 0;
        _app.FreshMail += messages => fresh += messages.Count;
        _place.Imap.Put("INBOX", Mail("Neu"));
        await Until(() => fresh == 1 && In(FolderKind.Inbox).Count == 3);
        _place.Imap.Flag("INBOX", mail, "\\Seen", true);
        _place.Imap.Remove("INBOX", gone);
        _app.Refresh();
        await Until(() => In(FolderKind.Inbox) is { Count: 2 } two && two.First(message => message.Subject == "Rechnung").IsRead);

        var message = In(FolderKind.Inbox).First(one => one.Subject == "Rechnung");
        _app.Star([message], true);
        var back = _app.Archive([message]);
        await Until(() => _place.Imap["Archive"].Mails is [{ } moved] && moved.Flags.Contains("\\Flagged") && _app.Store.OpenOperations() == 0);
        await Until(() => In(FolderKind.Archive) is [{ IsStarred: true }]);
        if (capabilities.Contains("UIDPLUS"))
        {
            back!();
            await Until(() => _place.Imap["INBOX"].Mails.Count == 2 && _place.Imap["Archive"].Mails.Count == 0);
            message = In(FolderKind.Inbox).First(one => one.Subject == "Rechnung");
        }
        else message = In(FolderKind.Archive)[0];
        _app.Delete([message]);
        await Until(() => _place.Imap["Trash"].Mails.Count == 1 && In(FolderKind.Trash).Count == 1 && _app.Store.OpenOperations() == 0);
        _app.EmptyFolder(_app.Store.Folders(_account.Id).Single(folder => folder.Kind == FolderKind.Trash));
        await Until(() => _place.Imap["Trash"].Mails.Count == 0 && In(FolderKind.Trash).Count == 0);
    }

    [Fact]
    public async Task What_was_done_without_a_line_is_done_later_and_only_once()
    {
        _place.Imap.Put("INBOX", Mail("Eins"));
        _place.Imap.Put("INBOX", Mail("Zwei"));
        await ConnectAsync();
        // The answer to the moving gets lost.
        _place.Imap.DropsAfter = "MOVE";
        _app.Archive([In(FolderKind.Inbox).First(message => message.Subject == "Eins")]);
        await Until(() => _app.Store.OpenOperations() == 0 && In(FolderKind.Archive) is [{ Subject: "Eins" }] && In(FolderKind.Inbox).Count == 1, 30);
        Assert.Single(_place.Imap["Archive"].Mails);
        _place.Imap.IsAway = true;
        _place.Imap.DropLines();
        _app.MarkRead(In(FolderKind.Inbox), true);
        await _place.EndAsync(_app);
        _place.Imap.IsAway = false;
        _app = _place.Start();
        await Until(() => _place.Imap["INBOX"].Mails[0].Flags.Contains("\\Seen"));
    }

    [Fact]
    public async Task What_the_provider_refuses_is_undone_here_and_said()
    {
        _place.Imap.Put("INBOX", Mail("Eins"));
        await ConnectAsync();
        var said = "";
        _app.Refused += words => said = words;
        _place.Imap.Refuses = "UID MOVE";
        _app.Archive(In(FolderKind.Inbox));
        await Until(() => said.Length > 0 && In(FolderKind.Inbox).Count == 1 && In(FolderKind.Archive).Count == 0);
    }

    [Fact]
    public async Task A_letter_goes_out_once_with_its_files_and_lies_in_sent()
    {
        var question = Mail("Frage", to: "Anna Beispiel <anna@example.test>, Carla <carla@example.test>");
        _place.Imap.Put("INBOX", question);
        await ConnectAsync();
        var message = In(FolderKind.Inbox)[0];
        var letter = await _app.Writer.AnswerAsync(message, await _app.RawAsync(message, default), AnswerMode.ReplyAll, _app.DefaultSender!, ["anna@example.test"], "<p>Anna</p>", default);
        Assert.Equal(["Carla <carla@example.test>"], letter.Cc);
        letter = letter with { Bcc = ["geheim@example.test"], Html = "<p>Ja, passt.</p><img src=\"data:image/png;base64,iVBORw0KGgo=\">" + letter.Html };
        using (var file = new MemoryStream([1, 2, 3])) letter = letter with { Files = [await _app.Store.AddFileAsync(letter.ClientId, "Plan.pdf", "application/pdf", file, default)] };
        _app.Send(letter);
        await Until(() => _app.Store.Letters().Count == 0 && _place.Imap["Sent"].Mails.Count == 1);
        var sent = Assert.Single(_place.Smtp.Mails);
        Assert.Equal(["ben@example.test", "carla@example.test", "geheim@example.test"], _place.Smtp.People);
        Assert.Empty(sent.Bcc);
        Assert.Equal(question.MessageId, sent.InReplyTo);
        Assert.Equal(LetterBuilder.MessageIdOf(letter), sent.MessageId);
        Assert.Contains("Ja, passt.", sent.TextBody);
        Assert.Contains("src=\"cid:", sent.HtmlBody);
        Assert.Equal("Plan.pdf", ((MimeKit.MimePart)sent.Attachments.Single()).FileName);
        Assert.Equal("geheim@example.test", _place.Imap["Sent"].Mails[0].Message.Bcc.Mailboxes.Single().Address);
        await Until(() => _place.Imap["INBOX"].Mails[0].Flags.Contains("\\Answered"));
        Assert.Contains(_app.Store.Contacts("carl"), person => person.Address == "carla@example.test");
    }

    [Fact]
    public async Task When_nobody_knows_whether_it_went_out_the_person_decides()
    {
        await ConnectAsync();
        _place.Smtp.BreaksAfterData = true;
        var letter = _app.Send(Written());
        await Until(() => _app.Store.Letter(letter.ClientId)?.State == LetterState.Unclear);
        _place.Smtp.BreaksAfterData = false;
        await _place.EndAsync(_app);
        _app = _place.Start();
        await Until(() => _app.Status(_account).LastRound is not null);
        await Task.Delay(500);
        Assert.Equal(LetterState.Unclear, _app.Store.Letter(letter.ClientId)!.State);
        Assert.Single(_place.Smtp.Mails);
        _app.FileAsSent(letter.ClientId);
        await Until(() => _place.Imap["Sent"].Mails.Count == 1 && _app.Store.Letters().Count == 0);
        Assert.Single(_place.Smtp.Mails);
    }

    [Fact]
    public async Task Ended_while_sending_it_looks_into_sent_before_it_says_anything()
    {
        await ConnectAsync();
        await _place.EndAsync(_app);
        _app = _place.Start(isIdle: true);
        // Two letters were going out when the computer lost its power; one of them had arrived in "Sent".
        var (arrived, unknown) = (Written() with { State = LetterState.Sending }, Written() with { State = LetterState.Sending });
        foreach (var letter in new[] { arrived, unknown })
        {
            _app.Store.Save(letter);
            _app.Store.KeepBuilt(letter.ClientId, LetterBuilder.Bytes(LetterBuilder.Build(letter, _app.Store)));
        }
        _place.Imap.Put("Sent", LetterBuilder.Build(arrived, _app.Store), "\\Seen");
        await _place.EndAsync(_app);
        _app = _place.Start();
        await Until(() => _app.Store.Letter(arrived.ClientId) is null && _app.Store.Letter(unknown.ClientId)?.State == LetterState.Unclear);
        Assert.Empty(_place.Smtp.Mails);
    }

    [Fact]
    public async Task Refused_people_later_and_a_missing_copy()
    {
        await ConnectAsync();
        _place.Smtp.RefusesPerson = "niemand@";
        var letter = _app.Send(Written("niemand@example.test"));
        await Until(() => _app.Store.Letter(letter.ClientId)?.State == LetterState.Failed);
        Assert.Contains("niemand@example.test", _app.Store.Letter(letter.ClientId)!.Problem);
        var changed = _app.TakeBack(letter.ClientId)!;
        Assert.NotEqual(letter.ClientId, changed.ClientId); // another message has another name
        _place.Imap.Refuses = "APPEND";
        _app.Send(changed with { To = ["ben@example.test"] });
        await Until(() => _place.Smtp.Mails.Count == 1 && _app.Store.Letter(changed.ClientId) is { IsOut: true, State: LetterState.Waiting });
        Assert.Null(_app.TakeBack(changed.ClientId));
        _place.Imap.Refuses = "\0";
        _app.SendAgain(changed.ClientId);
        await Until(() => _place.Imap["Sent"].Mails.Count == 1 && _app.Store.Letters().Count == 0);
        Assert.Single(_place.Smtp.Mails);
    }

    [Fact]
    public async Task Drafts_are_replaced_and_go_when_the_letter_goes()
    {
        await ConnectAsync();
        var letter = _app.Keep(Written());
        await Until(() => _place.Imap["Drafts"].Mails.Count == 1 && _app.Store.Letters().Count == 0 && In(FolderKind.Drafts).Count == 1);
        var draft = In(FolderKind.Drafts)[0];
        var again = await _app.Writer.FromDraftAsync(draft, await _app.RawAsync(draft, default), _app.DefaultSender!, default);
        _app.Open(again.ClientId);
        again = _app.Keep(again with { Subject = "Neues Angebot" });
        await Until(() => _place.Imap["Drafts"].Mails is [{ } one] && one.Message.Subject == "Neues Angebot", 20);
        _app.Send(_app.Store.Letter(again.ClientId)!);
        await Until(() => _place.Smtp.Mails.Count == 1 && _place.Imap["Drafts"].Mails.Count == 0, 20);
        Assert.NotEqual(letter.ClientId, again.ClientId);
    }

    [Fact]
    public async Task A_wrong_password_is_tried_once_and_plain_text_only_on_this_computer()
    {
        _app = _place.Start();
        var account = _place.ImapAccount();
        var exception = await Assert.ThrowsAsync<SourceException>(() => _app.SaveImapAsync(account, new ImapSecret("falsch"), default));
        Assert.Equal(Trouble.SignedOut, exception.Trouble);
        Assert.Empty(_app.Accounts);
        exception = await Assert.ThrowsAsync<SourceException>(() => _app.SaveImapAsync(account with { Imap = account.Imap! with { Host = "imap.example.test" } }, new ImapSecret("x"), default));
        Assert.Equal(Trouble.Refused, exception.Trouble);
        _account = await _place.AddImapAsync(_app);
        _place.Imap.Password = "neu";
        _place.Imap.DropLines();
        await Until(() => _app.Status(_account).NeedsSignIn, 30);
        var tries = _place.Imap.Commands.Count(command => command is "LOGIN" or "AUTHENTICATE");
        await Task.Delay(1500);
        Assert.Equal(tries, _place.Imap.Commands.Count(command => command is "LOGIN" or "AUTHENTICATE"));
    }
}
