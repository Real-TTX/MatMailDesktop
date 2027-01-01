using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using MatMailDesktop.Core.Models;
using MimeKit;

namespace MatMailDesktop.Core.Writing;

/// <summary>Small things of messages: reading them, their addresses, their text.</summary>
public static partial class MimeText
{
    public static MimeMessage Load(byte[] raw)
    {
        using var stream = new MemoryStream(raw, writable: false);
        return MimeMessage.Load(stream);
    }

    /// <summary>"Anna Berger, ben@example.com", for a line of the list and the search.</summary>
    public static string Names(IEnumerable<MailboxAddress> people) => string.Join(", ", people.Select(one => string.IsNullOrWhiteSpace(one.Name) ? one.Address : $"{one.Name} <{one.Address}>"));

    public static string Format(string name, string address)
    {
        name = name.Trim();
        if (name.IndexOfAny(['"', '\\', '<', '>', '(', ')', '[', ']', ':', ';', '@', ',']) >= 0) name = "\"" + name.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        return name.Length == 0 ? address : $"{name} <{address}>";
    }

    public static string Format(MailboxAddress one) => Format(one.Name ?? "", one.Address);

    /// <summary>
    /// The one address a value stands for, with or without a name in front. Never a list: a sender can call themself "boss@example.com, Bob", and the answer would go to both.
    /// </summary>
    public static MailboxAddress? Parse(string value)
    {
        var text = value.Trim();
        var open = text.EndsWith('>') ? text.LastIndexOf('<') : -1;
        var (name, address) = open < 0 ? ("", text) : (text[..open].Trim(), text[(open + 1)..^1].Trim());
        if (address.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) address = address[7..];
        if (name.Length > 1 && name.StartsWith('"') && name.EndsWith('"')) name = Escaped().Replace(name[1..^1], "$1");
        return AddressShape().IsMatch(address) ? new MailboxAddress(name, address) : null;
    }

    /// <summary>What somebody types or pastes, split into single addresses: commas and semicolons, but not those in quotes.</summary>
    public static IReadOnlyList<string> Split(string text)
    {
        var (parts, part, isQuoted) = (new List<string>(), new StringBuilder(), false);
        foreach (var c in text)
        {
            if (c == '"') isQuoted = !isQuoted;
            if (!isQuoted && c is ',' or ';' or '\n' or '\r' or '\t') { parts.Add(part.ToString()); part.Clear(); }
            else part.Append(c);
        }
        parts.Add(part.ToString());
        return [.. parts.Select(one => one.Trim()).Where(one => one.Length > 0)];
    }

    /// <summary>The words of a message, for the search and the first lines in the list.</summary>
    public static string PlainText(MimeMessage message) => message.TextBody is { Length: > 0 } text && !string.IsNullOrWhiteSpace(text) ? text : message.HtmlBody is { } html ? PlainText(html) : "";

    public static string PlainText(string html)
    {
        var document = new HtmlParser().ParseDocument(html);
        foreach (var one in document.QuerySelectorAll("style, script, head, title").ToList()) one.Remove();
        var text = new StringBuilder();
        if (document.Body is { } body) Write(body, text);
        return Blanks().Replace(text.ToString().Replace('\u00a0', ' '), "\n\n").Trim();
    }

    private static void Write(INode node, StringBuilder text)
    {
        foreach (var child in node.ChildNodes)
        {
            if (child is IText words)
            {
                var one = Spaces().Replace(words.Data, " ");
                text.Append(text.Length == 0 || text[^1] == '\n' ? one.TrimStart() : one);
                continue;
            }
            if (child is not IElement element) continue;
            var name = element.LocalName;
            if (name == "br") { text.Append('\n'); continue; }
            var isBlock = name is "p" or "div" or "h1" or "h2" or "h3" or "h4" or "li" or "tr" or "blockquote" or "pre" or "ul" or "ol" or "table" or "hr";
            if (isBlock && text.Length > 0 && text[^1] != '\n') text.Append('\n');
            if (name == "li") text.Append("- ");
            var from = text.Length;
            Write(element, text);
            if (name == "blockquote")
            {
                var quoted = text.ToString(from, text.Length - from).Trim('\n');
                text.Length = from;
                text.Append(string.Join('\n', quoted.Split('\n').Select(line => "> " + line)));
            }
            if (name == "a" && element.GetAttribute("href") is { } link && link.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !element.TextContent.Contains(link.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) text.Append(" <").Append(link).Append('>');
            if (isBlock) text.Append(name is "p" or "h1" or "h2" or "h3" ? "\n\n" : "\n");
            else if (name is "td" or "th") text.Append(' ');
        }
    }

    public static string Preview(string text)
    {
        var line = Spaces().Replace(text, " ").Trim();
        return line.Length > 200 ? line[..200] : line;
    }

    public static string ToHtml(string text) => string.Concat(text.ReplaceLineEndings("\n").Split('\n').Select(line => $"<div>{(line.Length == 0 ? "<br>" : WebUtility.HtmlEncode(line))}</div>"));

    /// <summary>What a source says of a message, read from its bytes: for an archive.</summary>
    public static MessageNews News(MimeMessage message, string remote, long size, DateTimeOffset otherwise)
    {
        var from = message.From.Mailboxes.FirstOrDefault();
        List<string> files = [.. Reading.MailRenderer.Attachments(message).Select(file => file.Name)];
        List<string> references = [.. message.References];
        if (message.InReplyTo is { Length: > 0 } parent && !references.Contains(parent)) references.Add(parent);
        return new MessageNews
        {
            Remote = remote, MessageId = message.MessageId ?? "", References = references, Subject = message.Subject ?? "", FromName = from?.Name ?? "", FromAddress = from?.Address ?? "", To = Names(message.To.Mailboxes.Concat(message.Cc.Mailboxes)),
            Preview = Preview(PlainText(message)), Date = message.Headers.Contains(HeaderId.Date) && message.Date != DateTimeOffset.MinValue ? message.Date : otherwise, Size = size, HasAttachments = files.Count > 0, AttachmentNames = files
        };
    }

    [GeneratedRegex(@"^[^\s@<>,;""]+@[^\s@<>,;""]+$")] private static partial Regex AddressShape();
    [GeneratedRegex(@"\\(.)")] private static partial Regex Escaped();
    [GeneratedRegex(@"[ \t\r\n\f]+")] private static partial Regex Spaces();
    [GeneratedRegex(@"\n[ \t]*(\n[ \t]*)+\n")] private static partial Regex Blanks();
}
