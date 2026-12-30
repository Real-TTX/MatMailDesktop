using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using MatMailDesktop.Core.Infrastructure;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Reading;
using MatMailDesktop.Core.Store;
using MimeKit;

namespace MatMailDesktop.Core.Writing;

/// <summary>Begins letters: empty, as an answer, from a draft of the source, from a template or a link (mailto:).</summary>
public sealed partial class Writer(MailStore store)
{
    /// <summary>The space for the text, and below it the signature.</summary>
    public static string WithSignature(string signature) => "<div><br></div>" + (string.IsNullOrWhiteSpace(signature) ? "" : $"<div class=\"{SafeHtml.SignatureClass}\">{SafeHtml.CleanText(signature)}</div>");

    public Letter New(Sender from, string signature, IEnumerable<string>? to = null) =>
        new() { Account = from.Account, From = from.Address, FromName = from.Name, Html = WithSignature(signature), To = [.. to ?? []] };

    public async Task<Letter> AnswerAsync(Message original, byte[] raw, AnswerMode mode, Sender from, IReadOnlyCollection<string> mine, string signature, CancellationToken cancellationToken)
    {
        var message = MimeText.Load(raw);
        var isForward = mode == AnswerMode.Forward;
        var letter = new Letter
        {
            Account = from.Account, From = from.Address, FromName = from.Name, Mode = mode, Original = original.Id, OriginalRemote = original.Account == from.Account ? original.Remote : "",
            Subject = (isForward ? "Fwd: " : "Re: ") + Prefixes().Replace(message.Subject ?? "", "").Trim()
        };
        if (!isForward)
        {
            List<MailboxAddress> to = [.. message.ReplyTo.Mailboxes.Any() ? message.ReplyTo.Mailboxes : message.From.Mailboxes];
            // An answer to what one has written oneself goes to the others again.
            if (to.All(one => IsMine(one))) to = [.. message.To.Mailboxes];
            var others = mode != AnswerMode.ReplyAll ? [] : message.To.Mailboxes.Concat(message.Cc.Mailboxes).Where(one => !IsMine(one) && !to.Any(known => Same(known.Address, one.Address))).DistinctBy(one => one.Address.ToLowerInvariant());
            letter = letter with
            {
                To = [.. to.Select(MimeText.Format)], Cc = [.. others.Select(MimeText.Format)], InReplyTo = message.MessageId is { Length: > 0 } id ? $"<{id}>" : null,
                References = string.Join(' ', message.References.Append(message.MessageId ?? "").Where(one => one.Length > 0).Distinct().Select(one => $"<{one}>"))
            };
        }
        else letter = letter with { Files = await CopyFilesAsync(letter.ClientId, message, cancellationToken) };
        return letter with { Html = WithSignature(signature) + (isForward ? Forwarded(message) : Quoted(message)) };

        bool IsMine(MailboxAddress one) => mine.Any(address => Same(address, one.Address));
    }

    private static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Goes on with a draft that lies at the source, also one another program has begun.</summary>
    public async Task<Letter> FromDraftAsync(Message draft, byte[] raw, Sender from, CancellationToken cancellationToken)
    {
        var message = MimeText.Load(raw);
        var letter = new Letter
        {
            Account = from.Account, From = from.Address, FromName = from.Name, RemoteDraft = draft.Remote, To = Shown(message.To), Cc = Shown(message.Cc), Bcc = Shown(message.Bcc), Subject = message.Subject ?? "",
            InReplyTo = message.InReplyTo is { Length: > 0 } parent ? $"<{parent}>" : null, References = message.References.Count == 0 ? null : string.Join(' ', message.References.Select(one => $"<{one}>")),
            Html = SafeHtml.CleanLetter(BodyOf(message), id => PictureOf(message, id))
        };
        if (letter.InReplyTo is { } name && store.Named(draft.Account, name.Trim('<', '>')).FirstOrDefault() is { } original) letter = letter with { Mode = AnswerMode.Reply, Original = original.Id, OriginalRemote = original.Remote };
        return letter with { Files = await CopyFilesAsync(letter.ClientId, message, cancellationToken) };
    }

    private static List<string> Shown(InternetAddressList people) => [.. people.SelectMany(one => one switch
    {
        MailboxAddress mailbox => [MimeText.Format(mailbox)],
        GroupAddress { Members.Count: 0, Name: null or "" or "undisclosed-recipients" } => Array.Empty<string>(),
        GroupAddress { Members.Count: 0 } group => [group.Name ?? ""],
        GroupAddress group => [.. group.Members.Mailboxes.Select(MimeText.Format)],
        _ => []
    })];

    public Letter FromTemplate(Template template, Sender from, string signature) => New(from, signature) with
    {
        Subject = template.Subject, To = [.. template.To.Select(one => MimeText.Format(one.Name, one.Address))], Cc = [.. template.Cc.Select(one => MimeText.Format(one.Name, one.Address))],
        Html = SafeHtml.CleanText(template.Html) + WithSignature(signature)
    };

    /// <summary>A link that writes a message; of what it asks for only people, subject and text are taken, never a file.</summary>
    public Letter FromLink(string link, Sender from, string signature)
    {
        var letter = New(from, signature);
        if (!link.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) return letter;
        var parts = link[7..].Split('?', 2);
        letter.To.AddRange(People(parts[0]));
        foreach (var pair in (parts.Length > 1 ? parts[1] : "").Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var (name, value) = pair.Split('=', 2) is [var key, var text] ? (key.ToLowerInvariant(), text) : (pair, "");
            if (name == "to") letter.To.AddRange(People(value));
            else if (name == "cc") letter.Cc.AddRange(People(value));
            else if (name == "bcc") letter.Bcc.AddRange(People(value));
            else if (name == "subject") letter = letter with { Subject = Uri.UnescapeDataString(value).ReplaceLineEndings(" ") };
            else if (name == "body") letter = letter with { Html = MimeText.ToHtml(Uri.UnescapeDataString(value)) + letter.Html };
        }
        return letter;

        static IEnumerable<string> People(string text) => text.Split(',').Select(one => Uri.UnescapeDataString(one).Trim()).Where(one => one.Length > 0);
    }

    /// <summary>Puts another signature where the one before was.</summary>
    public static string ExchangeSignature(string html, string signature)
    {
        var document = new AngleSharp.Html.Parser.HtmlParser().ParseDocument("<body>" + html);
        var clean = string.IsNullOrWhiteSpace(signature) ? "" : SafeHtml.CleanText(signature);
        // The first one is the own; one inside the quote belongs to an older message.
        if (document.QuerySelectorAll("." + SafeHtml.SignatureClass).FirstOrDefault(one => !IsQuoted(one)) is { } old)
        {
            if (clean.Length == 0) old.Remove();
            else old.InnerHtml = clean;
        }
        else if (clean.Length > 0)
        {
            var added = document.CreateElement("div");
            (added.ClassName, added.InnerHtml) = (SafeHtml.SignatureClass, clean);
            if (document.QuerySelector($".{SafeHtml.QuoteHeadClass}, .{SafeHtml.ForwardHeadClass}") is { } quote) quote.Parent!.InsertBefore(added, quote);
            else document.Body!.AppendChild(added);
        }
        return document.Body!.InnerHtml;

        static bool IsQuoted(AngleSharp.Dom.IElement one)
        {
            for (var parent = one.ParentElement; parent is not null; parent = parent.ParentElement) if (parent.ClassList.Contains(SafeHtml.QuoteClass)) return true;
            return false;
        }
    }

    private async Task<List<LetterFile>> CopyFilesAsync(string clientId, MimeMessage message, CancellationToken cancellationToken)
    {
        var files = new List<LetterFile>();
        foreach (var file in MailRenderer.Attachments(message))
        {
            using var content = new MemoryStream(MailRenderer.Content(message, file.Index) ?? []);
            files.Add(await store.AddFileAsync(clientId, file.Name, file.Type, content, cancellationToken));
        }
        return files;
    }

    private static string BodyOf(MimeMessage message) => message.HtmlBody is { Length: > 0 } html && !string.IsNullOrWhiteSpace(html) ? html : MimeText.ToHtml(message.TextBody ?? "");

    private static string? PictureOf(MimeMessage message, string id) => MailRenderer.Picture(message, id) is { } part ? $"data:{part.Type};base64,{Convert.ToBase64String(part.Data)}" : null;

    private static string Quoted(MimeMessage message)
    {
        var head = string.Format(T("Am {0} schrieb {1}:", "On {0}, {1} wrote:"), message.Date.LocalDateTime.ToString("f", CoreLanguage.Culture), Named(message.From.Mailboxes.FirstOrDefault()));
        return $"<div class=\"{SafeHtml.QuoteHeadClass}\">{WebUtility.HtmlEncode(head)}</div><blockquote class=\"{SafeHtml.QuoteClass}\">{SafeHtml.CleanLetter(BodyOf(message))}</blockquote>";
    }

    private static string Forwarded(MimeMessage message)
    {
        string Row(string name, string value) => string.IsNullOrWhiteSpace(value) ? "" : $"<div><b>{WebUtility.HtmlEncode(name)}:</b> {WebUtility.HtmlEncode(value)}</div>";
        return $"<div class=\"{SafeHtml.ForwardHeadClass}\">{WebUtility.HtmlEncode(T("---------- Weitergeleitete Nachricht ----------", "---------- Forwarded message ----------"))}"
            + Row(T("Von", "From"), string.Join(", ", message.From.Mailboxes.Select(Named))) + Row(T("Datum", "Date"), message.Date.LocalDateTime.ToString("f", CoreLanguage.Culture)) + Row(T("Betreff", "Subject"), message.Subject ?? "")
            + Row(T("An", "To"), string.Join(", ", message.To.Mailboxes.Select(Named))) + "</div><div>" + SafeHtml.CleanLetter(BodyOf(message), id => PictureOf(message, id)) + "</div>";
    }

    private static string Named(MailboxAddress? one) => one is null ? "" : string.IsNullOrWhiteSpace(one.Name) ? one.Address : $"{one.Name} <{one.Address}>";

    [GeneratedRegex(@"^(\s*(re|aw|fwd?|wg|antw)(\[\d+\])?\s*:\s*)+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex Prefixes();
}
