using System.Text;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Reading;

namespace MatMailDesktop.Browser;

/// <summary>A message of the conversation as the page shows it.</summary>
/// <param name="Body">null while it is folded, or loading, or cannot be loaded (then <paramref name="Problem"/> says why).</param>
internal sealed record ShownMessage(Message Message, bool IsOpen, RenderedBody? Body, IReadOnlyList<AttachmentInfo> Files, IReadOnlyList<Person> To, IReadOnlyList<Person> Cc, bool ShowsRemote = false, string Problem = "");

/// <summary>Writes the page of a conversation. It has no script; what one can press are links that the program catches before they open.</summary>
internal static class MessagePage
{
    /// <summary>The program catches what stands below this in the address of the page.</summary>
    public const string Action = "do/";

    /// <param name="remote">True when pictures of the internet may be loaded: only then the browser is allowed to.</param>
    public static string Policy(bool remote) => "default-src 'none'; style-src 'unsafe-inline'; img-src 'self' data:" + (remote ? " https: http:" : "") + "; font-src data:; form-action 'none'; base-uri 'none'; frame-ancestors 'none'";

    public static string Write(string subject, IReadOnlyList<ShownMessage> messages, string place, string variables)
    {
        var page = new StringBuilder("<!doctype html><html lang=\"").Append(IsGerman ? "de" : "en").Append("\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width\"><title>").Append(Look.Encode(subject)).Append("</title><style>").Append(variables).Append(Look.File("message.css"))
            .Append("</style></head><body><main><h1>").Append(Look.Encode(subject)).Append("</h1>");
        foreach (var one in messages) Write(page, one, place + Action);
        return page.Append("</main></body></html>").ToString();
    }

    private static void Write(StringBuilder page, ShownMessage one, string action)
    {
        var message = one.Message;
        var id = message.Id;
        page.Append($"<article id=\"m{id}\" class=\"{(one.IsOpen ? "open" : "folded")}\"><a class=\"head\" href=\"{action}{(one.IsOpen ? "fold" : "open")}?m={id}\">").Append(Avatar(message))
            .Append("<span class=\"who\"><span class=\"line\"><b>").Append(Look.Encode(message.From)).Append("</b>");
        if (one.IsOpen && message.FromName.Length > 0) page.Append(" <span class=\"address\">").Append(Look.Encode(message.FromAddress)).Append("</span>");
        page.Append("</span><span class=\"sub\">").Append(Look.Encode(one.IsOpen ? ToWords(one) : message.Preview)).Append("</span></span><time>");
        if (message.HasAttachments && !one.IsOpen) page.Append(Look.Icon("paperclip", 14));
        page.Append(Look.Encode(one.IsOpen ? Words.When(message.Date) : Words.Brief(message.Date))).Append("</time></a>");
        if (one.IsOpen)
        {
            if (one.Problem.Length > 0) page.Append("<p class=\"note\">").Append(Look.Encode(one.Problem)).Append($" <a href=\"{action}again?m={id}\">").Append(Look.Encode(T("Noch einmal", "Try again"))).Append("</a></p>");
            else if (one.Body is null) page.Append("<p class=\"loading\">").Append(Look.Encode(T("Wird geladen …", "Loading …"))).Append("</p>");
            else
            {
                if (one.Body.HasRemote && !one.ShowsRemote)
                    page.Append("<p class=\"note\">").Append(Look.Icon("image")).Append("<span>").Append(Look.Encode(T("Bilder aus dem Internet sind ausgeblendet.", "Pictures from the internet are hidden."))).Append($"</span> <a href=\"{action}pictures?m={id}\">").Append(Look.Encode(T("Bilder laden", "Load pictures"))).Append("</a></p>");
                Files(page, one, action);
                // A tree of its own: the styles of the message end at its edge, and those of the page do not reach into it.
                page.Append(one.Body.HasColours ? "<div class=\"body paper\">" : "<div class=\"body\">").Append("<template shadowrootmode=\"open\"><style>").Append(Look.File("body.css")).Append("</style><div class=\"mm-text\">").Append(one.Body.Html);
                if (one.Body.Quote.Length > 0) page.Append("<details class=\"mm-older\"><summary title=\"").Append(Look.Encode(T("Frühere Nachricht", "Earlier message"))).Append("\">•••</summary>").Append(one.Body.Quote).Append("</details>");
                page.Append("</div></template></div>");
            }
        }
        page.Append("</article>");
    }

    private static string ToWords(ShownMessage one)
    {
        static string Name(Person person) => person.Name.Length > 0 ? person.Name : person.Address;
        if (one.Body is null) return one.Message.To.Length > 0 ? F("an {0}", "to {0}", one.Message.To) : "";
        var words = one.To.Count == 0 ? "" : F("an {0}", "to {0}", string.Join(", ", one.To.Select(Name)));
        return one.Cc.Count == 0 ? words : $"{words}{(words.Length > 0 ? " · " : "")}{T("Kopie", "Cc")} {string.Join(", ", one.Cc.Select(Name))}";
    }

    private static void Files(StringBuilder page, ShownMessage one, string action)
    {
        if (one.Files.Count == 0) return;
        page.Append("<ul class=\"files\">");
        foreach (var file in one.Files)
            page.Append($"<li><a class=\"file\" href=\"{action}file?m={one.Message.Id}&amp;i={file.Index}\" title=\"").Append(Look.Encode(F("{0} öffnen", "Open {0}", file.Name))).Append("\">").Append(Look.Icon(IconOf(file.Type))).Append("<span class=\"name\">").Append(Look.Encode(file.Name))
                .Append("</span><small>").Append(Look.Encode(Words.Size(file.Size))).Append($"</small></a><a class=\"save\" href=\"{action}save?m={one.Message.Id}&amp;i={file.Index}\" title=\"").Append(Look.Encode(F("{0} speichern", "Save {0}", file.Name))).Append("\">").Append(Look.Icon("download")).Append("</a></li>");
        if (one.Files.Count > 1) page.Append($"<li><a class=\"all\" href=\"{action}saveall?m={one.Message.Id}\">").Append(Look.Encode(T("Alle speichern", "Save all"))).Append("</a></li>");
        page.Append("</ul>");
    }

    private static string IconOf(string type) => type.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? "image" : type.StartsWith("message/", StringComparison.OrdinalIgnoreCase) ? "mail" : "file-text";

    private static string Avatar(Message message) => $"<span class=\"avatar\" style=\"--hue:{Words.Hue(message.FromAddress)}\">{Look.Encode(Words.Initials(message.From))}</span>";
}
