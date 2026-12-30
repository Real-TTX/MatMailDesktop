using MatMailDesktop.Core.Business;
using MatMailDesktop.Core.Infrastructure;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Sources;
using MimeKit;

namespace MatMailDesktop.Core.Tests;

/// <summary>A MatMail of its own on this computer.</summary>
public sealed class TestPlace : IAsyncDisposable
{
    private readonly List<MatMailApp> _apps = [];
    private FakeImap? _imap;
    private FakeSmtp? _smtp;

    public string Root { get; } = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "matmail-desktop-" + Guid.NewGuid().ToString("N"))).FullName;
    public FakeServer Server { get; } = new();
    public FakeImap Imap => _imap ??= new FakeImap();
    public FakeSmtp Smtp => _smtp ??= new FakeSmtp();

    public MatMailApp Start(string data = "data", bool isIdle = false)
    {
        var app = new MatMailApp(new AppPaths(Path.Combine(Root, data)) { IsSeparate = true }, "0.1.0", new Borrowed(Server), isIdle: isIdle);
        // Nothing to take back: a test does not want to wait for it.
        app.Settings.Update(settings => settings with { UndoSeconds = 0 });
        _apps.Add(app);
        app.Start();
        return app;
    }

    /// <summary>Ends the program as a person does.</summary>
    public async Task EndAsync(MatMailApp app)
    {
        _apps.Remove(app);
        await app.StopAsync();
        app.Dispose();
    }

    public MailAccount ImapAccount(string name = "Privat") => new()
    {
        Id = MailAccount.IdOfImap("127.0.0.1", "anna@example.test"), Name = name, Address = "anna@example.test", SenderName = "Anna Beispiel", Imap = new Endpoint { Host = "127.0.0.1", Port = Imap.Port, Security = Security.None, User = "anna@example.test" },
        Smtp = new Endpoint { Host = "127.0.0.1", Port = Smtp.Port, Security = Security.None, User = "anna@example.test" }
    };

    public async Task<MailAccount> AddImapAsync(MatMailApp app)
    {
        var account = ImapAccount();
        await app.SaveImapAsync(account, new ImapSecret("geheim-1"), default);
        await Until(() => app.Status(account) is { State: SourceState.Connected, LastRound: not null });
        return account;
    }

    public static MimeMessage Mail(string subject, string from = "Ben Muster <ben@example.test>", string text = "Hallo Anna", string to = "Anna Beispiel <anna@example.test>", string? answers = null, DateTimeOffset? at = null, string? html = null, params (string Name, byte[] Data)[] files)
    {
        var message = new MimeMessage { Subject = subject, Date = at ?? DateTimeOffset.Now, MessageId = Guid.NewGuid().ToString("N") + "@example.test" };
        message.From.Add(MailboxAddress.Parse(from));
        message.To.AddRange(InternetAddressList.Parse(to));
        if (answers is not null)
        {
            message.InReplyTo = answers;
            message.References.Add(answers);
        }
        var body = new BodyBuilder { TextBody = text, HtmlBody = html };
        foreach (var (name, data) in files) body.Attachments.Add(name, data);
        message.Body = body.ToMessageBody();
        return message;
    }

    public static async Task Until(Func<bool> isSo, int seconds = 15, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(isSo))] string what = "")
    {
        for (var round = 0; round < seconds * 40; round++)
        {
            if (isSo()) return;
            await Task.Delay(25);
        }
        Assert.Fail("Never so: " + what);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var app in _apps.ToList()) await EndAsync(app);
        _imap?.Dispose();
        _smtp?.Dispose();
        for (var round = 0; ; round++)
        {
            try { Directory.Delete(Root, recursive: true); return; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && round < 40) { await Task.Delay(50); }
        }
    }

    /// <summary>The app disposes of its handler; the server is still wanted for the next start.</summary>
    private sealed class Borrowed(HttpMessageHandler server) : DelegatingHandler(server)
    {
        protected override void Dispose(bool disposing) { }
    }
}
