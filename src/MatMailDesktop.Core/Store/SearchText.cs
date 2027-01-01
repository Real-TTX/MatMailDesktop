using System.Globalization;
using System.Text.RegularExpressions;
using MatMailDesktop.Core.Models;

namespace MatMailDesktop.Core.Store;

/// <summary>A condition of SQL and the values it needs.</summary>
internal sealed class SqlCondition
{
    private readonly List<object> _values = [];
    public IReadOnlyList<object> Values => _values;

    public string Add(object value)
    {
        _values.Add(value);
        return "$q" + (_values.Count - 1).ToString(CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// The search language of docs/FORMAT.md, section 3 (that of MatMail's Messaging/MailQuery.cs), as a condition for the store. The messages are called <c>m</c>, their folders <c>f</c>.
/// </summary>
internal sealed partial class SearchText
{
    private const int MaxLength = 1000, MaxTokens = 120;
    private readonly Node? _root;

    private SearchText(Node? root, bool names) => (_root, NamesFolder) = (root, names);

    /// <summary>It says itself where to look (<c>in:</c>).</summary>
    public bool NamesFolder { get; }
    public bool IsEmpty => _root is null;

    public static SearchText Parse(string? text, DateTimeOffset now)
    {
        var source = text ?? "";
        var parser = new Parser(Scan(source.Length > MaxLength ? source[..MaxLength] : source), now);
        var root = parser.ParseAll();
        return new SearchText(root, parser.NamesFolder);
    }

    /// <summary>null when it asks for nothing.</summary>
    public string? ToSql(SqlCondition values) => _root is null ? null : Sql(_root, values);

    // ------------------------------------------------------------------------------------------------ the tree

    private abstract record Node;
    private sealed record All(IReadOnlyList<Node> Parts) : Node;
    private sealed record Either(IReadOnlyList<Node> Parts) : Node;
    private sealed record Not(Node Inner) : Node;
    private sealed record Term(string Key, string Text, long Number = 0) : Node;

    public override string ToString() => Describe(_root);

    private static string Describe(Node? node) => node switch
    {
        All all => "AND(" + string.Join(", ", all.Parts.Select(Describe)) + ")",
        Either either => "OR(" + string.Join(", ", either.Parts.Select(Describe)) + ")",
        Not not => "NOT(" + Describe(not.Inner) + ")",
        Term term => term.Key + ":" + term.Text,
        _ => ""
    };

    private static string Sql(Node node, SqlCondition values) => node switch
    {
        All all => "(" + string.Join(" AND ", all.Parts.Select(part => Sql(part, values))) + ")",
        Either either => "(" + string.Join(" OR ", either.Parts.Select(part => Sql(part, values))) + ")",
        Not not => "NOT " + Sql(not.Inner, values),
        Term term => SqlOf(term, values),
        _ => "1"
    };

    private static string SqlOf(Term term, SqlCondition values)
    {
        switch (term.Key)
        {
            case "word":
                // The index knows groups of three letters; what is shorter is looked for in the lines of the list.
                if (term.Text.EnumerateRunes().Count() >= 3) return $"(m.id IN (SELECT rowid FROM words WHERE words MATCH {values.Add("\"" + term.Text.Replace("\"", "\"\"") + "\"")}) OR {HasFile(values.Add(term.Text))})";
                var short_ = values.Add(term.Text);
                return $"(has(m.subject, {short_}) OR has(m.fromName, {short_}) OR has(m.fromAddress, {short_}) OR has(m.recipients, {short_}) OR has(m.preview, {short_}) OR {HasFile(short_)})";
            case "from":
                var from = values.Add(term.Text);
                return $"(has(m.fromName, {from}) OR has(m.fromAddress, {from}))";
            case "to": return $"has(m.recipients, {values.Add(term.Text)})";
            case "subject": return $"has(m.subject, {values.Add(term.Text)})";
            case "filename": return HasFile(values.Add(term.Text));
            case "attachment": return "m.hasAttachments = 1";
            case "unread": return "m.isRead = 0";
            case "read": return "m.isRead = 1";
            case "starred": return "m.isStarred = 1";
            case "answered": return "m.isAnswered = 1";
            case "draft": return "m.isDraft = 1";
            case "before": return $"m.date < {values.Add(term.Number)}";
            case "after": return $"m.date >= {values.Add(term.Number)}";
            case "larger": return $"m.size > {values.Add(term.Number)}";
            case "smaller": return $"m.size < {values.Add(term.Number)}";
            case "in":
                if (Places.TryGetValue(term.Text, out var kind)) return kind is null ? "1" : $"f.kind = {values.Add((long)kind.Value)}";
                var name = values.Add(term.Text);
                return $"(same(f.path, {name}) OR same(f.name, {name}))";
            default: return "1";
        }
    }

    private static string HasFile(string value) => $"(m.attachmentNames <> '' AND has(m.attachmentNames, {value}))";

    /// <summary>The folders that <c>in:</c> knows by name in both languages; null = everywhere.</summary>
    private static readonly Dictionary<string, FolderKind?> Places = new(StringComparer.OrdinalIgnoreCase)
    {
        ["inbox"] = FolderKind.Inbox, ["posteingang"] = FolderKind.Inbox, ["sent"] = FolderKind.Sent, ["gesendet"] = FolderKind.Sent,
        ["drafts"] = FolderKind.Drafts, ["draft"] = FolderKind.Drafts, ["entwürfe"] = FolderKind.Drafts, ["entwuerfe"] = FolderKind.Drafts, ["entwurf"] = FolderKind.Drafts,
        ["archive"] = FolderKind.Archive, ["archiv"] = FolderKind.Archive, ["trash"] = FolderKind.Trash, ["bin"] = FolderKind.Trash, ["papierkorb"] = FolderKind.Trash,
        ["spam"] = FolderKind.Junk, ["junk"] = FolderKind.Junk, ["anywhere"] = null, ["all"] = null, ["überall"] = null, ["ueberall"] = null
    };

    // ------------------------------------------------------------------------------------------------ the text, split

    private enum Kind { Word, Phrase, Key, Open, Close, OpenBrace, CloseBrace, Or, Not }

    private readonly record struct Token(Kind Kind, string Text);

    private static List<Token> Scan(string text)
    {
        var tokens = new List<Token>();
        for (var i = 0; i < text.Length && tokens.Count < MaxTokens;)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            Kind? sign = c switch { '(' => Kind.Open, ')' => Kind.Close, '{' => Kind.OpenBrace, '}' => Kind.CloseBrace, '|' => Kind.Or, '-' when i + 1 < text.Length && !char.IsWhiteSpace(text[i + 1]) => Kind.Not, _ => null };
            if (sign is { } known) { tokens.Add(new Token(known, c.ToString())); i++; continue; }
            if (c == '"')
            {
                var end = text.IndexOf('"', i + 1);
                tokens.Add(new Token(Kind.Phrase, end < 0 ? text[(i + 1)..] : text[(i + 1)..end]));
                i = end < 0 ? text.Length : end + 1;
                continue;
            }
            var start = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]) && !"(){}\"|".Contains(text[i])) i++;
            var word = text[start..i];
            if (word.Length > 1 && word[^1] == ':' && i < text.Length && text[i] is '"' or '(') tokens.Add(new Token(Kind.Key, word[..^1]));
            else tokens.Add(new Token(word is "OR" or "ODER" ? Kind.Or : Kind.Word, word));
        }
        return tokens;
    }

    /// <summary>OR binds weaker than the blank between terms.</summary>
    private sealed class Parser(List<Token> tokens, DateTimeOffset now)
    {
        private int _at, _nots;
        private string? _key;

        public bool NamesFolder { get; private set; }
        private Kind? Next => _at < tokens.Count ? tokens[_at].Kind : null;

        public Node? ParseAll()
        {
            var parts = new List<Node>();
            while (_at < tokens.Count)
            {
                if (ParseOr() is { } part) parts.Add(part);
                // A closing bracket without an opening one.
                if (_at < tokens.Count) _at++;
            }
            return Join(parts, isEither: false);
        }

        private static Node? Join(List<Node> parts, bool isEither) => parts.Count switch { 0 => null, 1 => parts[0], _ => isEither ? new Either(parts) : new All(parts) };

        private Node? ParseOr()
        {
            var parts = new List<Node>();
            do
            {
                if (Next == Kind.Or) _at++;
                if (ParseAnd() is { } part) parts.Add(part);
            }
            while (Next == Kind.Or);
            return Join(parts, isEither: true);
        }

        private Node? ParseAnd()
        {
            var parts = new List<Node>();
            while (Next is not (null or Kind.Or or Kind.Close or Kind.CloseBrace))
                if (ParseOne() is { } part) parts.Add(part);
            return Join(parts, isEither: false);
        }

        private Node? ParseOne()
        {
            if (Next is null) return null;
            var token = tokens[_at++];
            switch (token.Kind)
            {
                case Kind.Not:
                    _nots++;
                    var inner = ParseOne();
                    _nots--;
                    return inner is null ? null : new Not(inner);
                case Kind.Open:
                    var group = ParseOr();
                    if (Next == Kind.Close) _at++;
                    return group;
                case Kind.OpenBrace:
                    var parts = new List<Node>();
                    while (Next is not (null or Kind.CloseBrace))
                    {
                        if (Next is Kind.Or or Kind.Close) { _at++; continue; }
                        if (ParseOne() is { } part) parts.Add(part);
                    }
                    if (Next == Kind.CloseBrace) _at++;
                    return Join(parts, isEither: true);
                case Kind.Key:
                    if (Next == Kind.Phrase)
                    {
                        var phrase = tokens[_at++].Text;
                        return Keyed(token.Text, phrase) ?? Word(token.Text + ":" + phrase);
                    }
                    if (Next != Kind.Open) return null;
                    _at++;
                    var before = _key;
                    _key = Operators.ContainsKey(token.Text) ? token.Text : null;
                    var many = ParseOr();
                    _key = before;
                    if (Next == Kind.Close) _at++;
                    return many;
                case Kind.Phrase: return Leaf(token.Text);
                case Kind.Word:
                    if (token.Text == "-") return null;
                    if (_key is not null) return Leaf(token.Text);
                    var colon = token.Text.IndexOf(':');
                    if (colon > 0 && colon < token.Text.Length - 1 && Keyed(token.Text[..colon], token.Text[(colon + 1)..]) is { } keyed) return keyed;
                    // "from:" while somebody is still typing: nothing to look for yet.
                    return colon > 0 && colon == token.Text.Length - 1 && Operators.ContainsKey(token.Text[..colon]) ? null : Word(token.Text);
                default: return null;
            }
        }

        private Node? Leaf(string text) => text.Trim().Length == 0 ? null : _key is { } key && Keyed(key, text) is { } keyed ? keyed : Word(text);
        private static Node? Word(string text) => text.Trim().Length == 0 ? null : new Term("word", text.Trim());

        /// <summary>null when the key is no operator or the value makes no sense for it.</summary>
        private Node? Keyed(string key, string rawValue)
        {
            var value = rawValue.Trim().Trim('"').Trim();
            if (value.Length == 0 || !Operators.TryGetValue(key, out var name)) return null;
            switch (name)
            {
                case "from" or "to" or "subject" or "filename": return new Term(name, value);
                case "has": return IsAttachment(value) ? new Term("attachment", "attachment") : null;
                case "is":
                    var state = value.ToLowerInvariant() switch
                    {
                        "unread" or "ungelesen" => "unread", "read" or "gelesen" => "read", "starred" or "markiert" or "stern" => "starred", "answered" or "beantwortet" => "answered", "draft" or "entwurf" => "draft", _ => null
                    };
                    return state is null ? null : new Term(state, state);
                case "in":
                    // Trash and spam are searched when somebody asks for them, not when they are left out.
                    NamesFolder |= _nots == 0;
                    return new Term("in", value);
                case "before" or "after": return TryDate(value, out var day) ? new Term(name, value, day.ToUnixTimeMilliseconds()) : null;
                case "older_than": return TryAgo(value, now, out var older) ? new Term("before", value, older.ToUnixTimeMilliseconds()) : null;
                case "newer_than": return TryAgo(value, now, out var newer) ? new Term("after", value, newer.ToUnixTimeMilliseconds()) : null;
                default: return TryBytes(value, out var bytes) ? new Term(name, value, bytes) : null;
            }
        }
    }

    internal static bool IsAttachment(string value) => value.ToLowerInvariant() is "attachment" or "attachments" or "attach" or "anhang" or "anhänge" or "anhaenge";

    internal static readonly Dictionary<string, string> Operators = new(StringComparer.OrdinalIgnoreCase)
    {
        ["from"] = "from", ["von"] = "from", ["to"] = "to", ["an"] = "to", ["subject"] = "subject", ["betreff"] = "subject", ["filename"] = "filename", ["datei"] = "filename", ["dateiname"] = "filename", ["anhang"] = "filename", ["has"] = "has", ["hat"] = "has", ["is"] = "is", ["ist"] = "is",
        ["in"] = "in", ["ordner"] = "in", ["before"] = "before", ["vor"] = "before", ["after"] = "after", ["nach"] = "after",
        ["older_than"] = "older_than", ["älter_als"] = "older_than", ["aelter_als"] = "older_than", ["newer_than"] = "newer_than", ["neuer_als"] = "newer_than",
        ["larger"] = "larger", ["größer"] = "larger", ["groesser"] = "larger", ["grösser"] = "larger", ["smaller"] = "smaller", ["kleiner"] = "smaller"
    };

    internal static bool TryDate(string value, out DateTimeOffset date) =>
        DateTimeOffset.TryParseExact(value, ["yyyy-MM-dd", "yyyy/MM/dd", "dd.MM.yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out date);

    /// <summary>"7d", "2w", "3m", "1y"; a bare number is days.</summary>
    private static bool TryAgo(string value, DateTimeOffset now, out DateTimeOffset moment)
    {
        moment = now;
        var match = Ago().Match(value);
        if (!match.Success) return false;
        var amount = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        try { moment = match.Groups[2].Value.ToLowerInvariant() switch { "w" => now.AddDays(-7.0 * amount), "m" => now.AddMonths(-amount), "y" => now.AddYears(-amount), _ => now.AddDays(-amount) }; }
        catch (ArgumentOutOfRangeException) { return false; }
        return true;
    }

    /// <summary>"500k", "5M", "1.5G", "2000000"; units are 1024 based.</summary>
    internal static bool TryBytes(string value, out long bytes)
    {
        bytes = 0;
        var match = Bytes().Match(value);
        if (!match.Success || !double.TryParse(match.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return false;
        var factor = match.Groups[2].Value.ToLowerInvariant() switch { "k" or "kb" => 1024.0, "m" or "mb" => 1048576.0, "g" or "gb" => 1073741824.0, _ => 1.0 };
        bytes = (long)Math.Min(number * factor, long.MaxValue / 2.0);
        return true;
    }

    [GeneratedRegex(@"^(\d{1,4})\s*([dwmy]?)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Ago();

    [GeneratedRegex(@"^(\d+(?:[.,]\d+)?)\s*(k|kb|m|mb|g|gb)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Bytes();
}
