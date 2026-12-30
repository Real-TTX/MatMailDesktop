using System.Text.RegularExpressions;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Store;
using MimeKit;
using MimeKit.Utils;

namespace MatMailDesktop.Core.Writing;

/// <summary>Makes the message of a letter for a provider; a MatMail server does it itself.</summary>
public static partial class LetterBuilder
{
    /// <summary>The same at every try: that is how a copy in "Sent" is found again.</summary>
    public static string MessageIdOf(Letter letter) => letter.ClientId + "@" + (letter.From.Split('@') is [_, { Length: > 0 } domain] ? domain.ToLowerInvariant() : "localhost");

    public static MimeMessage Build(Letter letter, MailStore store, bool isDraft = false)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(letter.FromName, letter.From));
        Add(message.To, letter.To);
        Add(message.Cc, letter.Cc);
        Add(message.Bcc, letter.Bcc);
        (message.Subject, message.Date, message.MessageId) = (letter.Subject.Trim(), DateTimeOffset.Now, MessageIdOf(letter));
        message.Headers.Add("X-Mailer", "MatMail");
        if (letter.InReplyTo is { Length: > 0 } parent) message.InReplyTo = parent.Trim('<', '>', ' ');
        foreach (var one in (letter.References ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)) message.References.Add(one.Trim('<', '>'));

        var body = new BodyBuilder();
        var html = Pictures().Replace(SafeHtml.CleanLetter(letter.Html), found =>
        {
            var type = found.Groups[1].Value;
            var picture = body.LinkedResources.Add($"image-{body.LinkedResources.Count + 1}.{type.Split('/')[1]}", Convert.FromBase64String(found.Groups[2].Value), ContentType.Parse(type));
            picture.ContentId = MimeUtils.GenerateMessageId("matmail");
            return $"src=\"cid:{picture.ContentId}\"";
        });
        body.HtmlBody = "<html><body style=\"font-family:Segoe UI,Arial,sans-serif;font-size:14px\">" + html + "</body></html>";
        body.TextBody = MimeText.PlainText(html);
        foreach (var file in letter.Files)
        {
            var part = new MimePart(ContentType.TryParse(file.Type, out var type) ? type : new ContentType("application", "octet-stream"))
            {
                Content = new MimeContent(new MemoryStream(File.ReadAllBytes(store.FileOf(letter, file)))), ContentDisposition = new ContentDisposition(ContentDisposition.Attachment), ContentTransferEncoding = ContentEncoding.Base64, FileName = file.Name
            };
            body.Attachments.Add(part);
        }
        message.Body = body.ToMessageBody();
        return message;

        // An address that cannot be read must not be gone from a draft: it is kept as a name without members.
        void Add(InternetAddressList list, IEnumerable<string> people)
        {
            foreach (var one in people)
                if (MimeText.Parse(one) is { } address) list.Add(address);
                else if (isDraft && one.Trim().Length > 0) list.Add(new GroupAddress(one.Trim()));
        }
    }

    public static byte[] Bytes(MimeMessage message)
    {
        using var stream = new MemoryStream();
        message.WriteTo(FormatOptions.Default, stream);
        return stream.ToArray();
    }

    [GeneratedRegex(@"src=""data:(image/[a-zA-Z0-9.+-]+);base64,([A-Za-z0-9+/=]+)""", RegexOptions.IgnoreCase)] private static partial Regex Pictures();
}
