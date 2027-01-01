using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MatMailDesktop.Core.Store;

/// <summary>
/// The fields of the search panel. They are written as text of the search language (<see cref="Compose"/>, the English operators) and read back from it (<see cref="Parse"/>), as MatMail's <c>mail-search.js</c> does:
/// what the panel makes can be typed, and the other way round.
/// </summary>
public sealed partial record SearchFilter
{
    public string From { get; init; } = "";
    public string To { get; init; } = "";
    public string Subject { get; init; } = "";
    /// <summary>Everything the fields have no place for.</summary>
    public string Words { get; init; } = "";
    public string Without { get; init; } = "";
    public string FileName { get; init; } = "";
    /// <summary>A word of <see cref="Places"/>, or the path of a folder; empty = everywhere but the trash and spam.</summary>
    public string Folder { get; init; } = "";
    /// <summary>"7d", "2w", "3m", "1y".</summary>
    public string Within { get; init; } = "";
    public DateOnly? After { get; init; }
    public DateOnly? Before { get; init; }
    /// <summary>In megabytes.</summary>
    public double? Larger { get; init; }
    public double? Smaller { get; init; }
    public bool HasAttachment { get; init; }
    public bool IsUnread { get; init; }
    public bool IsStarred { get; init; }

    public static readonly IReadOnlyList<string> Places = ["inbox", "sent", "drafts", "archive", "spam", "trash", "anywhere"];
    public static readonly IReadOnlyList<string> Periods = ["1d", "3d", "1w", "2w", "1m", "2m", "6m", "1y"];

    private static readonly Dictionary<string, string> OtherPlaces = new(StringComparer.OrdinalIgnoreCase)
    {
        ["posteingang"] = "inbox", ["gesendet"] = "sent", ["draft"] = "drafts", ["entwürfe"] = "drafts", ["entwuerfe"] = "drafts", ["entwurf"] = "drafts", ["archiv"] = "archive",
        ["bin"] = "trash", ["papierkorb"] = "trash", ["junk"] = "spam", ["all"] = "anywhere", ["überall"] = "anywhere", ["ueberall"] = "anywhere"
    };

    // ------------------------------------------------------------------------------------------------ writing

    public string Compose()
    {
        var parts = new List<string>();
        foreach (var (key, value) in new[] { ("from", From), ("to", To), ("subject", Subject), ("filename", FileName) })
            if (Operator(key, value) is { } part) parts.Add(part);
        List<string> others = [.. Split(Without).Where(word => !IsOr(word) && word != "|").Select(word => word.StartsWith('-') ? word : "-" + word)];
        if (Folder.Length > 0) others.Add("in:" + Quoted(Folder));
        if (Within.Length > 0) others.Add("newer_than:" + Within);
        if (After is { } after) others.Add("after:" + after.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if (Before is { } before) others.Add("before:" + before.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if (Larger is >= 0.01) others.Add("larger:" + Size(Larger.Value));
        if (Smaller is >= 0.01) others.Add("smaller:" + Size(Smaller.Value));
        if (HasAttachment) others.Add("has:attachment");
        if (IsUnread) others.Add("is:unread");
        if (IsStarred) others.Add("is:starred");
        if (Words.Trim() is { Length: > 0 } words)
            // The fields narrow the words down; a text with OR in it must not swallow them.
            parts.Add(parts.Count + others.Count > 0 && Split(words).Any(word => IsOr(word) || Bare(word).Contains('|')) ? $"({words})" : words);
        return string.Join(' ', parts.Concat(others));
    }

    private static string Size(double megabytes) => megabytes.ToString("0.##", CultureInfo.InvariantCulture) + "M";

    /// <summary>Alternatives become <c>key:(a OR b)</c>, a value with blanks a phrase.</summary>
    private static string? Operator(string key, string text)
    {
        var value = text.Trim();
        if (value.Length > 1 && value[0] == '(' && value[^1] == ')') value = value[1..^1].Trim();
        return value.Length == 0 ? null : Alternatives().IsMatch(value) || value.Contains('|') ? $"{key}:({value})" : $"{key}:{Quoted(value)}";
    }

    private static string Quoted(string value) => value.Length > 1 && value[0] == '"' && value[^1] == '"' ? value : value.Any(c => char.IsWhiteSpace(c) || "(){}|\"".Contains(c)) ? "\"" + value.Replace("\"", "") + "\"" : value;

    // ------------------------------------------------------------------------------------------------ reading

    /// <param name="folders">The paths of the folders the panel offers.</param>
    public static SearchFilter Parse(string? text, IEnumerable<string>? folders = null)
    {
        var tokens = Split(text ?? "");
        // With OR or brackets between the pieces their order matters: everything stays one text then.
        if (tokens.Any(token => IsOr(token) || Tangled().IsMatch(Bare(token.StartsWith('-') ? token[1..] : token)))) return new SearchFilter { Words = text!.Trim() };
        List<string> paths = [.. folders ?? []], rest = [], without = [];
        var found = new SearchFilter();
        foreach (var token in tokens)
        {
            var isNot = token.Length > 1 && token[0] == '-';
            var body = isNot ? token[1..] : token;
            var match = Keyed().Match(body);
            if (!isNot && match.Success && SearchText.Operators.TryGetValue(match.Groups[1].Value, out var key) && found.With(key, match.Groups[2].Value, paths) is { } more) found = more;
            else if (isNot && !match.Success && !Bare(body).Any("(){}|".Contains)) without.Add(body);
            else rest.Add(token);
        }
        return found with { Words = string.Join(' ', rest), Without = string.Join(' ', without) };
    }

    /// <summary>null when the field is taken or the value does not fit it: then it stays with the words.</summary>
    private SearchFilter? With(string key, string raw, List<string> folders)
    {
        switch (key)
        {
            case "from": return From.Length == 0 && Plain(raw) is { } from ? this with { From = from } : null;
            case "to": return To.Length == 0 && Plain(raw) is { } to ? this with { To = to } : null;
            case "subject": return Subject.Length == 0 && Plain(raw) is { } subject ? this with { Subject = subject } : null;
            case "filename": return FileName.Length == 0 && Plain(raw) is { } file ? this with { FileName = file } : null;
            case "has": return !HasAttachment && SearchText.IsAttachment(raw) ? this with { HasAttachment = true } : null;
            case "is":
                return raw.ToLowerInvariant() switch
                {
                    "unread" or "ungelesen" when !IsUnread => this with { IsUnread = true },
                    "starred" or "markiert" or "stern" when !IsStarred => this with { IsStarred = true },
                    _ => null
                };
            case "in":
                var name = Unquoted(raw).Trim();
                var place = OtherPlaces.GetValueOrDefault(name) ?? Places.FirstOrDefault(one => one.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? folders.FirstOrDefault(one => one.Equals(name, StringComparison.OrdinalIgnoreCase));
                return Folder.Length == 0 && place is { Length: > 0 } ? this with { Folder = place } : null;
            case "newer_than": return Within.Length == 0 && Period().IsMatch(raw) ? this with { Within = raw.ToLowerInvariant() } : null;
            case "after": return After is null && SearchText.TryDate(raw, out var after) ? this with { After = DateOnly.FromDateTime(after.UtcDateTime) } : null;
            case "before": return Before is null && SearchText.TryDate(raw, out var before) ? this with { Before = DateOnly.FromDateTime(before.UtcDateTime) } : null;
            case "larger": return Larger is null && Megabytes(raw) is { } larger ? this with { Larger = larger } : null;
            case "smaller": return Smaller is null && Megabytes(raw) is { } smaller ? this with { Smaller = smaller } : null;
            default: return null;
        }
    }

    /// <summary>Only what the field can write again as it was: a size of 300 bytes stays text.</summary>
    private static double? Megabytes(string raw) => SearchText.TryBytes(raw, out var bytes) && Math.Round(bytes / 1048576.0, 2) is >= 0.01 and var size ? size : null;

    /// <summary>A word, a phrase, or alternatives with OR; else null.</summary>
    private static string? Plain(string raw)
    {
        if (raw.Length > 1 && raw[0] == '(' && raw[^1] == ')')
        {
            var tokens = Split(raw[1..^1]);
            if (tokens.Count < 3 || tokens.Count % 2 == 0) return null;
            for (var i = 0; i < tokens.Count; i++)
                if (i % 2 == 1 != IsOr(tokens[i]) || (i % 2 == 0 && Bare(tokens[i]).Any("(){}|".Contains))) return null;
            return string.Join(' ', tokens);
        }
        return Unquoted(raw) is var inner && inner.Length < raw.Length ? inner : raw.Any("()\"{}|".Contains) ? null : raw;
    }

    private static string Unquoted(string raw) => raw.Length > 1 && raw[0] == '"' && raw[^1] == '"' && !raw[1..^1].Contains('"') ? raw[1..^1] : raw;
    private static string Bare(string token) => Phrase().Replace(token, "");
    private static bool IsOr(string token) => token is "OR" or "ODER";

    /// <summary>Pieces between blanks; a phrase or a bracket belongs to its piece.</summary>
    private static List<string> Split(string text)
    {
        var (found, piece, depth, isPhrase) = (new List<string>(), new StringBuilder(), 0, false);
        foreach (var c in text)
        {
            if (c == '"') isPhrase = !isPhrase;
            else if (!isPhrase && c is '(' or '{') depth++;
            else if (!isPhrase && c is ')' or '}' && depth > 0) depth--;
            if (!isPhrase && depth == 0 && char.IsWhiteSpace(c))
            {
                if (piece.Length > 0) found.Add(piece.ToString());
                piece.Clear();
            }
            else piece.Append(c);
        }
        if (piece.Length > 0) found.Add(piece.ToString());
        return found;
    }

    [GeneratedRegex(@"\s(OR|ODER)\s")] private static partial Regex Alternatives();
    [GeneratedRegex(@"^[({]|^[^:]*\|")] private static partial Regex Tangled();
    [GeneratedRegex("""^([^\s:"(){}|]+):(.+)$""", RegexOptions.Singleline)] private static partial Regex Keyed();
    [GeneratedRegex(@"^\d{1,4}[dwmy]$", RegexOptions.IgnoreCase)] private static partial Regex Period();
    [GeneratedRegex("\"[^\"]*\"")] private static partial Regex Phrase();
}
