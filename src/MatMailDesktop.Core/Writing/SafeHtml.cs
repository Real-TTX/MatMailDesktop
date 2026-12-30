using System.Text.RegularExpressions;
using AngleSharp.Html.Dom;
using Ganss.Xss;

namespace MatMailDesktop.Core.Writing;

/// <summary>
/// HTML that goes into the live page of the editor, where its script runs: a signature, a template, the quoted original, a draft from elsewhere. Nothing active, no forms, nothing that lies over the page.
/// </summary>
public static partial class SafeHtml
{
    private static readonly string[] TextTags = ["p", "br", "div", "span", "b", "strong", "i", "em", "u", "s", "a", "ul", "ol", "li", "blockquote", "pre", "h1", "h2", "h3", "img"];
    private static readonly string[] TextStyles = ["color", "background-color", "font-weight", "font-style", "text-decoration", "text-align"];
    private static readonly string[] Tags =
    [
        .. TextTags, "table", "thead", "tbody", "tfoot", "tr", "td", "th", "col", "colgroup", "caption", "font", "center", "small", "big", "sub", "sup", "hr", "code", "h4", "h5", "h6", "strike", "dl", "dt", "dd"
    ];
    private static readonly string[] Attributes = ["href", "src", "alt", "width", "height", "style", "class", "data-mm", "colspan", "rowspan", "align", "valign", "bgcolor", "border", "cellpadding", "cellspacing", "color", "face", "size", "dir", "lang", "start"];
    private static readonly string[] Styles =
    [
        .. TextStyles, "font", "font-family", "font-size", "line-height", "margin", "margin-top", "margin-bottom", "margin-left", "margin-right", "padding", "padding-top", "padding-bottom", "padding-left", "padding-right", "border", "border-top",
        "border-bottom", "border-left", "border-right", "border-collapse", "width", "max-width", "height", "vertical-align", "white-space", "text-indent", "list-style-type"
    ];
    /// <summary>What the editor marks its blocks with.</summary>
    public const string SignatureClass = "mm-signature", QuoteHeadClass = "mm-quote-header", QuoteClass = "mm-quote", ForwardHeadClass = "mm-forward-header";

    /// <summary>docs/FORMAT.md, "HTML of texts": what a signature or a template may have.</summary>
    public static string CleanText(string html)
    {
        var sanitizer = Make(TextTags, ["href", "src", "alt", "width", "height", "style"], TextStyles);
        return sanitizer.Sanitize(html);
    }

    /// <summary>What a letter may have: a quoted message brings tables along.</summary>
    /// <param name="picture">Turns the address of a picture of the original ("cid:…") into one the editor can show; null = it goes.</param>
    public static string CleanLetter(string html, Func<string, string?>? picture = null)
    {
        var sanitizer = Make(Tags, Attributes, Styles);
        sanitizer.AllowedClasses.UnionWith([SignatureClass, QuoteHeadClass, QuoteClass, ForwardHeadClass]);
        if (picture is not null)
        {
            sanitizer.AllowedSchemes.Add("cid");
            sanitizer.FilterUrl += (_, asked) =>
            {
                if (asked.OriginalUrl.StartsWith("cid:", StringComparison.OrdinalIgnoreCase)) asked.SanitizedUrl = picture(asked.OriginalUrl[4..]);
            };
        }
        return sanitizer.Sanitize(html);
    }

    private static HtmlSanitizer Make(string[] tags, string[] attributes, string[] styles)
    {
        var sanitizer = new HtmlSanitizer(new HtmlSanitizerOptions
        {
            AllowedTags = new HashSet<string>(tags, StringComparer.OrdinalIgnoreCase), AllowedAttributes = new HashSet<string>(attributes, StringComparer.OrdinalIgnoreCase), AllowedCssProperties = new HashSet<string>(styles, StringComparer.OrdinalIgnoreCase),
            AllowedSchemes = new HashSet<string>(["http", "https", "mailto", "data"], StringComparer.OrdinalIgnoreCase), UriAttributes = new HashSet<string>(["href", "src"], StringComparer.OrdinalIgnoreCase)
        })
        { AllowDataAttributes = false, DisallowCssPropertyValue = LoadingStyle() };
        sanitizer.PostProcessNode += (_, e) =>
        {
            // A picture of the internet would tell its sender that somebody answers; anything else as "data:" is no picture.
            if (e.Node is IHtmlImageElement image && !PictureData().IsMatch(image.GetAttribute("src") ?? "")) image.Remove();
            else if (e.Node is IHtmlAnchorElement link && link.GetAttribute("href")?.StartsWith("data:", StringComparison.OrdinalIgnoreCase) == true) link.RemoveAttribute("href");
        };
        return sanitizer;
    }

    [GeneratedRegex(@"^data:image/(png|jpeg|jpg|gif|webp|bmp);base64,", RegexOptions.IgnoreCase)] private static partial Regex PictureData();
    [GeneratedRegex(@"[<>]|url\s*\(|image-set\s*\(|expression\s*\(", RegexOptions.IgnoreCase)] private static partial Regex LoadingStyle();
}
