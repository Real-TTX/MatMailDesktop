using MatMailDesktop.Core.Business;
using MatMailDesktop.Core.Infrastructure;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Store;
using Microsoft.Data.Sqlite;
using static MatMailDesktop.Core.Tests.TestPlace;

namespace MatMailDesktop.Core.Tests;

/// <summary>The fields of the search panel, and the names of attachments with everything that brings them.</summary>
public sealed class SearchFilterTests
{
    private static readonly string[] Folders = ["Projekte", "Projekte/Haus am See"];

    [Fact]
    public void The_fields_become_the_text_of_a_search()
    {
        Assert.Equal("", new SearchFilter().Compose());
        Assert.Equal("""from:anna to:"Ben Muster" subject:(angebot OR rechnung) filename:pdf haus -garten -"kleines haus" in:"Projekte/Haus am See" newer_than:1w after:2026-12-01 before:2026-12-31 larger:1.5M smaller:20M has:attachment is:unread is:starred""",
            new SearchFilter
            {
                From = "anna", To = "Ben Muster", Subject = "angebot OR rechnung", FileName = "pdf", Words = "haus", Without = "garten \"kleines haus\"", Folder = "Projekte/Haus am See", Within = "1w", After = new DateOnly(2026, 12, 1),
                Before = new DateOnly(2026, 12, 31), Larger = 1.5, Smaller = 20, HasAttachment = true, IsUnread = true, IsStarred = true
            }.Compose());
        // The sender narrows both alternatives.
        Assert.Equal("from:anna (haus OR garten)", new SearchFilter { From = "anna", Words = "haus OR garten" }.Compose());
        Assert.Equal("haus OR garten", new SearchFilter { Words = "haus OR garten" }.Compose());
        Assert.Equal("""haus "a OR b" is:unread""", new SearchFilter { Words = "haus \"a OR b\"", IsUnread = true }.Compose());
    }

    [Fact]
    public void A_text_fills_the_fields_also_a_german_one()
    {
        Assert.Equal(new SearchFilter { From = "anna", To = "Ben Muster", Subject = "angebot", FileName = "pdf", Words = "haus", Without = "garten", Folder = "inbox", Within = "7d", After = new DateOnly(2026, 12, 1), Larger = 5, HasAttachment = true, IsUnread = true, IsStarred = true },
            SearchFilter.Parse("""von:anna an:"Ben Muster" betreff:angebot datei:pdf haus -garten ordner:Posteingang neuer_als:7D nach:01.12.2026 größer:5MB hat:anhang ist:ungelesen is:starred"""));
        Assert.Equal("projekte/haus am see", SearchFilter.Parse("in:\"projekte/haus am see\"", Folders).Folder, ignoreCase: true);
        Assert.Equal("anna OR ben", SearchFilter.Parse("from:(anna OR ben)").From);
    }

    [Theory]
    [InlineData("from:anna from:ben", "from:ben")] // one field, two of them
    [InlineData("haus -from:ben", "haus -from:ben")]
    [InlineData("is:read in:Fremd larger:300", "is:read in:Fremd larger:300")]
    [InlineData("after:2026-02-31 foo:bar", "after:2026-02-31 foo:bar")]
    [InlineData("anna OR from:ben", "anna OR from:ben")]
    [InlineData("from:anna (haus OR garten)", "from:anna (haus OR garten)")]
    [InlineData("from:(a b) from:", "from:(a b) from:")]
    public void What_has_no_field_stays_with_the_words(string text, string words) => Assert.Equal(words, SearchFilter.Parse(text, Folders).Words);

    [Theory]
    [InlineData("from:anna haus -garten in:inbox newer_than:7d larger:0.5M is:unread")]
    [InlineData("subject:\"ein haus\" filename:(pdf OR xlsx) has:attachment")]
    [InlineData("from:anna (haus OR garten) is:starred")]
    [InlineData("{a b} -(c OR d)")]
    public void There_and_back_is_the_same(string text) => Assert.Equal(text, SearchFilter.Parse(text, Folders).Compose());

    [Fact]
    public async Task The_store_of_the_first_version_keeps_everything()
    {
        await using var place = new TestPlace();
        var app = place.Start(isIdle: true);
        app.Store.SetFolders("a", [new FolderNews("1", "Inbox", "Inbox", FolderKind.Inbox)]);
        var folder = app.Store.Folders("a")[0].Id;
        app.Store.Put(folder, [new MessageNews { Remote = "1", Subject = "Haus", Date = DateTimeOffset.Now, HasAttachments = true, AttachmentNames = ["plan.pdf"] }]);
        app.Store.SetCursor(folder, "weit");
        var id = app.Store.Messages(new MailView())[0].Id;
        app.Store.Keep(id, "Subject: Haus\r\n\r\nFahrrad"u8.ToArray(), "Fahrrad");
        app.Store.Mark(app.Store.Messages(new MailView()), isRead: true);
        app.Store.Save(new SavedView { Name = "Rechnungen", Query = "rechnung" });
        app.Store.Save(new Letter { ClientId = "brief", Account = "a", Subject = "Entwurf" });
        await place.EndAsync(app);
        var file = Assert.Single(Directory.GetFiles(place.Root, "*.db", SearchOption.AllDirectories));
        using (var connection = new SqliteConnection("Data Source=" + file + ";Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE message DROP COLUMN attachmentNames; PRAGMA user_version = 1;";
            command.ExecuteNonQuery();
        }

        app = place.Start(isIdle: true);
        var message = Assert.Single(app.Store.Messages(new MailView { Query = "fahrrad" }));
        Assert.True(message is { IsRead: true, IsKept: true, HasAttachments: true });
        Assert.NotNull(app.Store.Kept(message.Id));
        Assert.Equal("weit", app.Store.Folder(folder)!.Cursor);
        Assert.Equal(1, app.Store.OpenOperations());
        Assert.Equal("Entwurf", app.Store.Letter("brief")!.Subject);
        Assert.Equal("rechnung", Assert.Single(app.Store.Records<SavedView>()).Query);
        Assert.Empty(app.Store.Messages(new MailView { Query = "filename:plan" }));
        // A message with something open learns its names all the same; one whose source does not say keeps them.
        app.Store.Put(folder, [new MessageNews { Remote = "1", Subject = "Haus", HasAttachments = true, AttachmentNames = ["plan.pdf"] }]);
        app.Store.Put(folder, [new MessageNews { Remote = "1", Subject = "Haus", HasAttachments = true }]);
        Assert.Single(app.Store.Messages(new MailView { Query = "filename:plan" }));
    }

    private static int Found(MatMailApp app) => app.Store.Messages(new MailView { Query = "filename:plan" }).Count;

    [Fact]
    public async Task The_names_of_old_mail_come_once_the_server_knows_them()
    {
        await using var place = new TestPlace();
        place.Server.KnowsNames = false;
        // Too old for its text to be fetched, which would bring the name as well.
        place.Server.Put(Mail("Alt", at: DateTimeOffset.Now.AddYears(-3), files: ("plan.pdf", [1])));
        var app = place.Start();
        var accounts = await app.ConnectServerAsync(FakeServer.Url, _ => { }, default);
        await Until(() => accounts.All(account => app.Status(account) is { LastRound: not null }));
        Assert.Equal(0, Found(app));
        var number = app.Store.LastNumber();
        place.Server.KnowsNames = true;
        app.Refresh();
        await Until(() => Found(app) == 1);
        Assert.Equal(number, app.Store.LastNumber());
        int Loads() { lock (place.Server.Asked) return place.Server.Asked.ToArray().Count(path => path.EndsWith("/messages", StringComparison.Ordinal)); }
        await Until(() => accounts.All(account => app.Store.Meta("names:" + account.Id) == "1"));
        await Task.Delay(300);
        var loads = Loads();
        app.Refresh();
        await Task.Delay(500);
        Assert.Equal(loads, Loads());
    }

    /// <summary>As after the update: the rows are there, the names are not.</summary>
    private static void Forget(TestPlace place, string account)
    {
        using var connection = new SqliteConnection("Data Source=" + Directory.GetFiles(place.Root, "*.db", SearchOption.AllDirectories)[0] + ";Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE message SET attachmentNames = ''; DELETE FROM meta WHERE key = 'names:{account}';";
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task A_provider_and_an_archive_are_asked_for_the_names_of_old_mail()
    {
        await using var place = new TestPlace();
        place.Imap.Put("INBOX", Mail("Alt", at: DateTimeOffset.Now.AddYears(-3), files: ("plan.pdf", [1])));
        var app = place.Start();
        var account = await place.AddImapAsync(app);
        Assert.Equal(1, Found(app));
        var archive = app.AddArchive(Path.Combine(place.Root, "Archiv"), "Archiv");
        await Until(() => app.Store.Folders(archive.Id).Count > 0);
        await app.MoveAsync(app.Store.Messages(new MailView { Accounts = [account.Id] }), app.Store.Folders(archive.Id)[0], keepsOriginal: true, default);
        await Until(() => Found(app) == 2);
        await place.EndAsync(app);
        Forget(place, account.Id);
        Forget(place, archive.Id);
        app = place.Start();
        await Until(() => Found(app) == 2);
    }
}
