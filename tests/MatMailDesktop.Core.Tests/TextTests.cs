using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Reading;
using MatMailDesktop.Core.Store;
using MatMailDesktop.Core.Writing;
using MimeKit;
using static MatMailDesktop.Core.Tests.TestPlace;

namespace MatMailDesktop.Core.Tests;

/// <summary>What is shown of a message, what goes into the editor, the search language.</summary>
public sealed class TextTests : IAsyncLifetime
{
    private readonly TestPlace _place = new();
    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _place.DisposeAsync();

    private static RenderedBody Show(string html, bool showsRemote = false) => MailRenderer.Render(Mail("x", html: html), "/m/1/cid/", showsRemote);

    [Theory]
    [InlineData("<script>alert(1)</script><p onclick=\"x()\">Hallo</p>", "script|onclick")]
    [InlineData("<iframe src=\"https://b.test\"></iframe><form action=\"https://b.test\"><input name=a></form>", "iframe|form|input")]
    [InlineData("<a href=\"javascript:alert(1)\">x</a><a href=\"data:text/html,x\">y</a>", "javascript:|data:text")]
    [InlineData("<div style=\"position:fixed;top:0;z-index:9\">x</div>", "position|z-index")]
    [InlineData("<svg onload=\"x()\"><circle/></svg><object data=\"x\"></object><embed src=x><meta http-equiv=refresh content=0>", "svg|object|embed|meta")]
    [InlineData("<link rel=stylesheet href=\"https://b.test/a.css\"><base href=\"https://b.test/\">", "link|base")]
    [InlineData("<style>@import url(https://b.test/a.css); p{background:url(https://b.test/x.png)}</style><p>x</p>", "b.test")]
    [InlineData("<p style=\"background:url('https://b.test/x.png')\">x</p><table background=\"https://b.test/x.png\"><tr><td>x</td></tr></table>", "b.test")]
    [InlineData("<img src=\"https://b.test/pixel.gif\" srcset=\"https://b.test/2.gif 2x\">", "b.test")]
    [InlineData("<img src=\"//b.test/pixel.gif\">", "b.test")]
    public void Nothing_active_and_nothing_from_outside(string html, string gone)
    {
        var shown = Show(html).Html;
        foreach (var one in gone.Split('|')) Assert.DoesNotContain(one, shown, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Pictures_of_the_internet_come_when_they_are_asked_for()
    {
        const string html = "<p>x</p><img src=\"https://b.test/bild.png\"><img src=\"cid:logo@b\">";
        Assert.True(Show(html).HasRemote);
        Assert.Contains("/m/1/cid/logo%40b", Show(html).Html);
        Assert.Contains("https://b.test/bild.png", Show(html, showsRemote: true).Html);
        Assert.False(Show("<p>nur Text</p>").HasRemote);
    }

    [Fact]
    public void An_older_message_below_an_answer_is_folded_away()
    {
        var shown = Show("<p>Ja gern.</p><div>Am Montag schrieb Anna:</div><blockquote><p>Kommst du?</p></blockquote>");
        Assert.DoesNotContain("Kommst", shown.Html);
        Assert.Contains("Am Montag schrieb Anna:", shown.Quote);
        // An answer between the lines stays as it is.
        Assert.Contains("Kommst", Show("<blockquote>Kommst du?</blockquote><p>Ja</p>").Html);
        Assert.Empty(Show("<blockquote>Nur ein Zitat</blockquote>").Quote);
        var plain = MailRenderer.Render(Mail("x", text: "Siehe www.example.test/a.\n> alt"), "/", false);
        Assert.Contains("href=\"https://www.example.test/a\"", plain.Html);
        Assert.True(plain.IsPlain && plain.Quote.Contains("alt"));
    }

    [Fact]
    public void Colours_of_the_sender_are_noticed()
    {
        Assert.True(Show("<body bgcolor=\"#ffffff\"><p>x</p></body>").HasColours);
        Assert.True(Show("<p style=\"color:#222\">x</p>").HasColours);
        Assert.False(Show("<p>x</p>").HasColours);
    }

    [Fact]
    public async Task Writing_keeps_the_signature_apart_and_the_original_harmless()
    {
        var app = _place.Start(isIdle: true);
        var from = new Sender("a", "anna@example.test", "Anna", "", true);
        var raw = LetterBuilder.Bytes(Mail("AW: Re: Haus", html: "<p onclick=x>Hallo</p><img src=\"https://b.test/p.gif\"><script>1</script>", files: ("a.txt", [65])));
        var message = new Message(1, "a", 1, FolderKind.Inbox, "r", "m", "t", "", "", "", "", "", default, 0, true, false, false, false, false, false, false);
        var letter = await app.Writer.AnswerAsync(message, raw, AnswerMode.Forward, from, ["anna@example.test"], "<p>Gruß</p>", default);
        Assert.Equal("Fwd: Haus", letter.Subject);
        Assert.Equal("a.txt", Assert.Single(letter.Files).Name);
        Assert.DoesNotContain("b.test", letter.Html);
        Assert.DoesNotContain("onclick", letter.Html);
        var changed = Writer.ExchangeSignature(letter.Html, "<p>Neu</p>");
        Assert.Contains("Neu", changed);
        Assert.DoesNotContain("Gruß", changed);
        Assert.DoesNotContain("Neu", Writer.ExchangeSignature(changed, ""));
        var link = app.Writer.FromLink("mailto:ben@example.test?subject=Hallo%20du&body=Zeile%201%0D%0AZeile%202&attach=c:/geheim.txt", from, "");
        Assert.Equal(["ben@example.test"], link.To);
        Assert.Equal("Hallo du", link.Subject);
        Assert.Empty(link.Files);
        Assert.Contains("Zeile 2", link.Html);
    }

    [Theory]
    [InlineData("von:ben betreff:haus", 1)]
    [InlineData("from:ben", 2)]
    [InlineData("rech", 1)]
    [InlineData("haus ODER garten", 2)]
    [InlineData("ben -garten", 1)]
    [InlineData("ist:ungelesen", 1)]
    [InlineData("hat:anhang", 1)]
    [InlineData("\"grosses haus\"", 0)]
    [InlineData("filename:pdf", 1)]
    [InlineData("datei:\"angebot 2026\"", 1)]
    [InlineData("dateiname:(xlsx ODER pdf)", 1)]
    [InlineData("anhang:ics", 0)]
    [InlineData("-filename:pdf", 1)]
    [InlineData("angebot", 1)]
    [InlineData("20", 1)]
    public async Task Search_finds_what_the_language_says(string text, int count)
    {
        await using var other = new TestPlace();
        var app = other.Start(isIdle: true);
        app.Store.SetFolders("a", [new FolderNews("1", "Inbox", "Inbox", FolderKind.Inbox)]);
        app.Store.Put(app.Store.Folders("a")[0].Id,
        [
            new MessageNews { Remote = "1", Subject = "Haus und Rechnung", FromName = "Ben", FromAddress = "ben@example.test", Date = DateTimeOffset.Now, IsRead = true, HasAttachments = true, AttachmentNames = ["Angebot 2026.PDF", "foto.png"] },
            new MessageNews { Remote = "2", Subject = "Garten", FromName = "Ben", FromAddress = "ben@example.test", Date = DateTimeOffset.Now }
        ]);
        Assert.Equal(count, app.Store.Messages(new MailView { Query = text }).Count);
    }
}
