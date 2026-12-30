using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Css.Dom;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Ganss.Xss;
using MimeKit;

namespace MatMailDesktop.Core.Reading;

/// <summary>A file of a message as the reader lists it.</summary>
public sealed record AttachmentInfo(int Index, string Name, string Type, long Size);

/// <summary>
/// The text of a message made safe to show: whether it wants to load things from the internet, and whether the sender chose its colours (then it is shown on a light page even in the dark appearance, because
/// its text assumes one).
/// </summary>
/// <param name="Quote">Where the quoted rest of the conversation begins; empty = nowhere.</param>
public sealed record RenderedBody(string Html, bool HasRemote, bool IsPlain, bool HasColours, string Quote = "");

/// <summary>
/// Turns a message into HTML that may be shown: scripts, forms, frames, handlers and everything that loads by itself are gone; pictures of the message come from the message, those of the internet only when the
/// person asks for them (they tell the sender that and when somebody reads). The same rules as MatMail's MailBodyRenderer. The page it is put into allows no scripts either.
/// </summary>
public static partial class MailRenderer
{
    public const string Blank = "data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7";

    private static readonly string[] ExtraTags = ["center", "font", "u", "s", "strike", "big", "small", "abbr", "address", "cite", "mark", "figure", "figcaption", "col", "colgroup", "caption", "thead", "tbody", "tfoot", "style"];
    private static readonly string[] GoneTags = ["form", "input", "button", "select", "option", "optgroup", "textarea", "fieldset", "legend", "label", "output", "meter", "progress", "datalist", "dialog", "menu", "menuitem", "details", "summary"];
    private static readonly string[] ExtraAttributes = ["bgcolor", "background", "align", "valign", "width", "height", "border", "cellpadding", "cellspacing", "color", "face", "size", "colspan", "rowspan", "dir", "lang", "nowrap", "hspace", "vspace", "bordercolor", "style", "class"];
    private static readonly string[] GoneStyles = ["position", "z-index", "top", "left", "right", "bottom", "inset", "transform", "content", "cursor", "pointer-events", "filter", "mask", "clip", "clip-path"];

    /// <param name="pictures">Below this address the reader serves the pictures of the message.</param>
    public static RenderedBody Render(MimeMessage message, string pictures, bool showsRemote)
    {
        var html = message.HtmlBody;
        var isPlain = string.IsNullOrWhiteSpace(html);
        html = isPlain ? PlainHtml(message.TextBody ?? "") : BodyWithLook(html!);
        var hasRemote = false;
        var clean = Sanitizer(pictures, showsRemote, () => hasRemote = true).Sanitize(html);
        var (text, quote) = SplitQuote(clean);
        return new RenderedBody(text, hasRemote, isPlain, !isPlain && Colours().IsMatch(clean), quote);
    }

    private static string PlainHtml(string text)
    {
        var html = new StringBuilder("<div style=\"white-space:pre-wrap\">");
        var isQuoted = false;
        foreach (var line in text.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n'))
        {
            var quoted = line.StartsWith('>');
            if (quoted != isQuoted) html.Append(quoted ? "<blockquote>" : "</blockquote>");
            isQuoted = quoted;
            var shown = quoted ? line[1..].TrimStart(' ') : line;
            html.Append(Links().Replace(WebUtility.HtmlEncode(shown), found => $"<a href=\"{(found.Value.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? "https://" : "")}{found.Value}\">{found.Value}</a>")).Append('\n');
        }
        return html.Append(isQuoted ? "</blockquote></div>" : "</div>").ToString();
    }

    /// <summary>Newsletters put their colours on the body, which goes with its element; the look moves to a block around the content, and so do the style sheets of the head.</summary>
    private static string BodyWithLook(string html)
    {
        if (!html.Contains("<body", StringComparison.OrdinalIgnoreCase)) return html;
        var document = new HtmlParser().ParseDocument(html);
        if (document.Body is not { } body) return html;
        var sheets = string.Concat(document.Head?.QuerySelectorAll("style").Select(one => one.OuterHtml) ?? []);
        var look = (body.GetAttribute("bgcolor") is { Length: > 0 } back ? $"background-color:{back};" : "") + (body.GetAttribute("text") is { Length: > 0 } text ? $"color:{text};" : "") + body.GetAttribute("style");
        return sheets + (look.Length == 0 ? body.InnerHtml : $"<div style=\"{WebUtility.HtmlEncode(look)}\">{body.InnerHtml}</div>");
    }

    private static HtmlSanitizer Sanitizer(string pictures, bool showsRemote, Action found)
    {
        var sanitizer = new HtmlSanitizer { AllowDataAttributes = false };
        foreach (var one in ExtraTags) sanitizer.AllowedTags.Add(one);
        foreach (var one in GoneTags) sanitizer.AllowedTags.Remove(one);
        foreach (var one in ExtraAttributes) sanitizer.AllowedAttributes.Add(one);
        foreach (var one in new[] { "name", "id", "tabindex", "accesskey", "contenteditable", "draggable", "autofocus" }) sanitizer.AllowedAttributes.Remove(one);
        foreach (var one in GoneStyles) sanitizer.AllowedCssProperties.Remove(one);
        foreach (var one in new[] { "cid", "mailto", "tel", "data" }) sanitizer.AllowedSchemes.Add(one);
        sanitizer.AllowedAtRules.Add(CssRuleType.Media);
        sanitizer.FilterUrl += (_, asked) =>
        {
            if (asked.OriginalUrl.StartsWith("cid:", StringComparison.OrdinalIgnoreCase)) asked.SanitizedUrl = pictures + Uri.EscapeDataString(asked.OriginalUrl[4..]);
            else if (!showsRemote && asked.Tag?.TagName == "STYLE" && IsRemote().IsMatch(asked.OriginalUrl))
            {
                asked.SanitizedUrl = null;
                found();
            }
        };
        sanitizer.PostProcessNode += (_, processed) =>
        {
            if (processed.Node is not IElement element) return;
            if (element.LocalName == "a") PrepareLink(element);
            else if (element.LocalName == "img") PreparePicture(element, showsRemote, found);
            if (showsRemote) return;
            if (element.GetAttribute("background") is { } background && IsRemote().IsMatch(background))
            {
                element.RemoveAttribute("background");
                found();
            }
            if (element.GetAttribute("style") is { } style && RemoteStyle().IsMatch(style))
            {
                element.SetAttribute("style", RemoteStyle().Replace(style, "none"));
                found();
            }
        };
        return sanitizer;
    }

    private static void PrepareLink(IElement link)
    {
        var target = link.GetAttribute("href");
        if (target?.StartsWith("data:", StringComparison.OrdinalIgnoreCase) == true || target?.StartsWith('#') == true || (target is not null && !target.Contains(':')))
        {
            link.RemoveAttribute("href");
            return;
        }
        link.RemoveAttribute("target");
        link.SetAttribute("rel", "noopener noreferrer nofollow");
        // The words of a link can say anything; this says where it leads.
        if (target is { Length: > 0 }) link.SetAttribute("title", target.Length > 300 ? target[..300] : target);
    }

    private static void PreparePicture(IElement picture, bool showsRemote, Action found)
    {
        picture.RemoveAttribute("srcset");
        var source = picture.GetAttribute("src");
        if (source is not null && IsRemote().IsMatch(source))
        {
            if (showsRemote)
            {
                if (source.StartsWith("//", StringComparison.Ordinal)) picture.SetAttribute("src", "https:" + source);
                return;
            }
            found();
            picture.SetAttribute("data-blocked", "1");
            picture.SetAttribute("src", Blank);
        }
        else if (string.IsNullOrEmpty(source)) picture.SetAttribute("src", Blank);
    }

    /// <summary>The older messages below an answer, folded away: a quote at the end with nothing of one's own behind it.</summary>
    private static (string Text, string Quote) SplitQuote(string html)
    {
        if (!html.Contains("<blockquote", StringComparison.OrdinalIgnoreCase) && !html.Contains("quote", StringComparison.OrdinalIgnoreCase)) return (html, "");
        var document = new HtmlParser().ParseDocument("<body>" + html);
        if (document.Body is not { } body) return (html, "");
        var quote = body.QuerySelectorAll("blockquote, .gmail_quote, .mm-quote").FirstOrDefault(one => !HasTextBehind(one, body));
        if (quote is null || !HasText(body, except: quote)) return (html, "");
        // "On … Anna wrote:" belongs to it.
        var head = quote.PreviousElementSibling is { } before && before.TextContent.Trim() is { Length: > 0 and < 300 } words && words.EndsWith(':') ? before : null;
        var folded = (head?.OuterHtml ?? "") + quote.OuterHtml;
        head?.Remove();
        quote.Remove();
        return HasText(body, except: null) ? (body.InnerHtml, folded) : (html, "");
    }

    private static bool HasText(INode node, INode? except) => node != except && (node is IText text ? !string.IsNullOrWhiteSpace(text.Data.Replace('\u00a0', ' ')) : node is IElement { LocalName: "img" } || node is not IElement { LocalName: "style" } && node.ChildNodes.Any(child => HasText(child, except)));

    private static bool HasTextBehind(INode node, INode root)
    {
        for (var at = node; at != root && at is not null; at = at.Parent)
            for (var next = at.NextSibling; next is not null; next = next.NextSibling)
                if (HasText(next, null)) return true;
        return false;
    }

    // ------------------------------------------------------------------------------------------------ files and pictures

    /// <summary>The files a reader can open; pictures the text shows are not among them.</summary>
    public static IReadOnlyList<AttachmentInfo> Attachments(MimeMessage message) => [.. Parts(message).Select((part, i) => new AttachmentInfo(i, NameOf(part, i + 1), part.ContentType.MimeType, SizeOf(part)))];

    public static byte[]? Content(MimeMessage message, int index)
    {
        using var stream = new MemoryStream();
        switch (Parts(message).Skip(index).FirstOrDefault())
        {
            case MimePart { Content: { } content }: content.DecodeTo(stream); break;
            case MessagePart { Message: { } inner }: inner.WriteTo(stream); break;
            default: return null;
        }
        return stream.ToArray();
    }

    /// <summary>A picture of the message by the name its text uses.</summary>
    public static (string Type, byte[] Data)? Picture(MimeMessage message, string contentId)
    {
        var wanted = contentId.Trim('<', '>');
        var part = Find(wanted) ?? Find(Uri.UnescapeDataString(wanted));
        if (part is not { Content: { } content } || !part.ContentType.IsMimeType("image", "*") || part.ContentType.MediaSubtype.Contains("svg", StringComparison.OrdinalIgnoreCase)) return null;
        using var stream = new MemoryStream();
        content.DecodeTo(stream);
        return (part.ContentType.MimeType, stream.ToArray());

        MimePart? Find(string id) => message.BodyParts.OfType<MimePart>().FirstOrDefault(one => string.Equals(one.ContentId?.Trim('<', '>'), id, StringComparison.OrdinalIgnoreCase));
    }

    private static string NameOf(MimeEntity part, int number) => ((part as MimePart)?.FileName ?? part.ContentDisposition?.FileName ?? part.ContentType.Name) is { } name && !string.IsNullOrWhiteSpace(name) ? name
        : part is MessagePart { Message.Subject: { Length: > 0 } subject } ? subject + ".eml" : part is MessagePart ? $"message-{number}.eml" : $"attachment-{number}";

    private static IEnumerable<MimeEntity> Parts(MimeMessage message)
    {
        var html = message.HtmlBody ?? "";
        foreach (var part in message.BodyParts)
        {
            if (part is Multipart) continue;
            var isFile = part.ContentDisposition?.IsAttachment == true;
            if (part is TextPart text && !isFile && string.IsNullOrEmpty(text.FileName) && (text.IsHtml || text.IsPlain)) continue;
            // One the text does not mention would be seen nowhere: that one is listed.
            if (part.ContentType.MediaType.Equals("image", StringComparison.OrdinalIgnoreCase) && !isFile && part.ContentId?.Trim('<', '>') is { Length: > 0 } id
                && (html.Contains("cid:" + id, StringComparison.OrdinalIgnoreCase) || html.Contains("cid:" + Uri.EscapeDataString(id), StringComparison.OrdinalIgnoreCase))) continue;
            yield return part;
        }
    }

    private static long SizeOf(MimeEntity part)
    {
        using var stream = new MimeKit.IO.MeasuringStream();
        if (part is MimePart { Content: { } content }) content.DecodeTo(stream);
        else if (part is MessagePart { Message: { } inner }) inner.WriteTo(stream);
        return stream.Length;
    }

    [GeneratedRegex(@"\b(bgcolor|background|background-color|color)\s*[=:]", RegexOptions.IgnoreCase)] private static partial Regex Colours();
    [GeneratedRegex(@"^\s*(https?:)?//", RegexOptions.IgnoreCase)] private static partial Regex IsRemote();
    [GeneratedRegex(@"url\(\s*['""]?\s*(https?:)?//[^)]*\)", RegexOptions.IgnoreCase)] private static partial Regex RemoteStyle();
    [GeneratedRegex(@"\b(https?://|www\.)[^\s<>""']+[^\s<>""'.,;:!?)\]}]", RegexOptions.IgnoreCase)] private static partial Regex Links();
}
