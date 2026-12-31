using System.Security.Cryptography;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Sources;
using static MatMailDesktop.Core.Tests.TestPlace;

namespace MatMailDesktop.Core.Tests;

/// <summary>"On this device": docs/FORMAT.md, section 1.</summary>
public sealed class ArchiveTests : IAsyncLifetime
{
    private readonly TestPlace _place = new();
    private string Folder => Path.Combine(_place.Root, "Archiv");
    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _place.DisposeAsync();

    [Fact]
    public async Task A_message_is_filed_read_back_and_only_then_leaves_its_account()
    {
        var mail = _place.Imap.Put("INBOX", Mail("Vertrag: Haus/Hof?", at: new DateTimeOffset(2026, 12, 29, 8, 5, 9, TimeSpan.Zero)));
        var app = _place.Start();
        await _place.AddImapAsync(app);
        var archive = app.AddArchive(Folder, "Mein Archiv");
        await Until(() => app.Store.Folders(archive.Id).Count > 0);
        app.MakeFolder(archive.Id, "", app.Store.Folders(archive.Id).First(folder => folder.Remote == ""), "Verträge");
        await Until(() => app.Store.Folders(archive.Id).Any(folder => folder.Remote == "Verträge"));
        var target = app.Store.Folders(archive.Id).First(folder => folder.Remote == "Verträge");
        var message = app.Store.Messages(new MailView { Kinds = [FolderKind.Inbox] });
        await app.MoveAsync(message, target, keepsOriginal: false, default);
        await app.MoveAsync(app.Store.Messages(message.Select(one => one.Id)), target, keepsOriginal: true, default); // a second time: no second file
        var sha = Convert.ToHexStringLower(SHA256.HashData(mail.Raw));
        var file = Assert.Single(Directory.GetFiles(Path.Combine(Folder, "Verträge")));
        Assert.Equal($"2026-12-29 080509 Vertrag_ Haus_Hof_ {sha[..8]}.eml", Path.GetFileName(file));
        Assert.Equal(mail.Raw, File.ReadAllBytes(file));
        await Until(() => _place.Imap["Trash"].Mails.Count == 1 && _place.Imap["INBOX"].Mails.Count == 0);
        await Until(() => app.Store.Messages(new MailView { Folders = [target.Id] }).Count == 1);

        // Read, trash, back, for good.
        IReadOnlyList<Message> There() => app.Store.Messages(new MailView { Accounts = [archive.Id], Kinds = [FolderKind.Archive, FolderKind.Custom, FolderKind.Trash] });
        Assert.False(There()[0].IsRead);
        app.MarkRead(There(), true);
        var state = Path.Combine(Folder, ".matmail", "state", sha[..2], sha + ".json");
        await Until(() => File.Exists(state) && File.ReadAllText(state).Contains("\"isRead\":true"));
        var back = app.Delete(There());
        var trash = Directory.CreateDirectory(Path.Combine(Folder, ".matmail", "trash")).FullName;
        await Until(() => Directory.GetFiles(trash).Length == 1 && File.ReadAllText(state).Contains("\"trashedFrom\":\"Verträge\""));
        back!();
        await Until(() => File.Exists(file) && !File.ReadAllText(state).Contains("trashedFrom"));
        app.Delete(There());
        await Until(() => !File.Exists(file) && app.Store.OpenOperations() == 0);
        app.Erase(There());
        await Until(() => Directory.GetFiles(trash).Length == 0 && !File.Exists(state));
    }

    [Fact]
    public async Task Files_of_others_show_up_and_an_absent_drive_deletes_nothing()
    {
        var app = _place.Start();
        var archive = app.AddArchive(Folder, "Mein Archiv");
        Directory.CreateDirectory(Path.Combine(Folder, "Alt", "2019"));
        await File.WriteAllTextAsync(Path.Combine(Folder, "Alt", "2019", "von hand.eml"), "From: Ben <ben@example.test>\r\nSubject: Von Hand\r\nDate: Tue, 01 Jan 2019 10:00:00 +0000\r\n\r\nEin Fahrrad");
        await File.WriteAllTextAsync(Path.Combine(Folder, "notiz.txt"), "bleibt");
        await Until(() => app.Store.Messages(new MailView { Query = "fahrrad" }).Count == 1);
        var message = app.Store.Messages(new MailView { Query = "fahrrad" })[0];
        Assert.True(message.IsRead);
        // The same archive on another computer has the same id.
        Assert.Equal(archive.Id, ArchiveSource.Open(Folder, "anders").Id);
        Directory.Move(Folder, Folder + " weg");
        app.Refresh();
        await Until(() => app.Status(archive).State == SourceState.Away);
        Assert.Single(app.Store.Messages(new MailView { Query = "fahrrad" }));
        Directory.Move(Folder + " weg", Folder);
        app.Refresh();
        await Until(() => app.Status(archive).State == SourceState.Connected);
        app.DeleteFolder(app.Store.Folders(archive.Id).First(folder => folder.Name == "2019"));
        await Until(() => app.Store.OpenOperations() == 0);
        Assert.True(File.Exists(Path.Combine(Folder, "Alt", "2019", "von hand.eml")));
        await app.RemoveAsync(archive, default);
        Assert.True(File.Exists(Path.Combine(Folder, "notiz.txt")));
    }

    [Fact]
    public async Task What_comes_between_reading_and_waiting_is_heard()
    {
        var app = _place.Start();
        await using var source = new ArchiveSource(app.Store, app.AddArchive(Folder, "Mein Archiv"));
        await source.PullAsync(() => Task.CompletedTask, default);
        await File.WriteAllTextAsync(Path.Combine(Folder, "gleich danach.eml"), "Subject: Gleich danach\r\n\r\nText");
        await Task.Delay(1000);
        await source.WaitAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("  Hallo   Welt. ", "Hallo Welt")]
    [InlineData("AUX", "AUX_")]
    [InlineData("a\tb\u0001|c", "a_b__c")]
    public void Names_every_system_takes(string subject, string name) => Assert.Equal(name, ArchiveSource.SafeName(subject));
}
