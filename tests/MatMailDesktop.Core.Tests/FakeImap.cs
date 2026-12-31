using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;

namespace MatMailDesktop.Core.Tests;

/// <summary>A small IMAP server on this computer, without encryption. It knows what a provider of today does (IDLE, MOVE, UIDPLUS, CONDSTORE); <see cref="Capabilities"/> makes it older.</summary>
public sealed partial class FakeImap : IDisposable
{
    private static readonly Encoding Bytes = Encoding.Latin1;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private readonly List<TcpClient> _lines = [];
    private ulong _changes = 1;

    public sealed class Mail
    {
        public required uint Uid { get; set; }
        public required byte[] Raw { get; init; }
        public HashSet<string> Flags { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ulong Change { get; set; }
        public DateTimeOffset Came { get; init; } = DateTimeOffset.UtcNow;
        public MimeMessage Message => MimeMessage.Load(new MemoryStream(Raw));
    }

    public sealed class Box(string name, string attribute)
    {
        public string Name { get; set; } = name;
        public string Attribute { get; } = attribute;
        public uint Validity { get; set; } = 7;
        public uint Next { get; set; } = 1;
        public List<Mail> Mails { get; } = [];
    }

    public FakeImap()
    {
        foreach (var (name, attribute) in new[] { ("INBOX", ""), ("Drafts", "\\Drafts"), ("Sent", "\\Sent"), ("Trash", "\\Trash"), ("Junk", "\\Junk"), ("Archive", "\\Archive"), ("Projekte", ""), ("Projekte/Haus", "") }) Boxes.Add(new Box(name, attribute));
        _listener.Start();
        _ = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public string Password { get; set; } = "geheim-1";
    public string Capabilities { get; set; } = "IMAP4rev1 IDLE UIDPLUS MOVE CONDSTORE SPECIAL-USE NAMESPACE PREVIEW LITERAL+";
    public List<Box> Boxes { get; } = [];
    public List<string> Commands { get; } = [];
    public Box this[string name] => Boxes.First(box => box.Name == name);
    /// <summary>Something happens in the mailbox at this command.</summary>
    public Action<string>? Hears { get; set; }
    /// <summary>Refuses to talk.</summary>
    public bool IsAway { get; set; }
    /// <summary>Said to a command that begins like this: NO.</summary>
    public string Refuses { get; set; } = "\0";
    /// <summary>The line breaks after this command was done, before the answer.</summary>
    public string DropsAfter { get; set; } = "\0";
    private event Action? Changed;

    public Mail Put(string box, MimeMessage message, params string[] flags)
    {
        using var stream = new MemoryStream();
        message.WriteTo(stream);
        return Put(box, stream.ToArray(), message.Date, flags);
    }

    private Mail Put(string name, byte[] raw, DateTimeOffset came, params string[] flags)
    {
        Mail mail;
        lock (_gate)
        {
            mail = new Mail { Uid = this[name].Next++, Raw = raw, Change = ++_changes, Came = came };
            mail.Flags.UnionWith(flags);
            this[name].Mails.Add(mail);
        }
        Changed?.Invoke();
        return mail;
    }

    public void Flag(string box, Mail mail, string flag, bool isOn)
    {
        lock (_gate)
        {
            if (isOn) mail.Flags.Add(flag);
            else mail.Flags.Remove(flag);
            mail.Change = ++_changes;
        }
        Changed?.Invoke();
    }

    public void Remove(string box, Mail mail)
    {
        lock (_gate) { this[box].Mails.Remove(mail); _changes++; }
        Changed?.Invoke();
    }

    public void DropLines()
    {
        lock (_gate)
        {
            foreach (var line in _lines) line.Dispose();
            _lines.Clear();
        }
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException) { return; }
            if (IsAway) { client.Dispose(); continue; }
            lock (_gate) _lines.Add(client);
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        Box? box = null;
        var told = 0;
        try
        {
            using var _ = client;
            var stream = new BufferedStream(client.GetStream(), 65536);
            var output = client.GetStream();
            async Task Say(string text) => await output.WriteAsync(Bytes.GetBytes(text + "\r\n"));
            await Say($"* OK [CAPABILITY {Capabilities}] ready");
            while (await ReadAsync(stream, Say) is { } command)
            {
                var parts = command.Split(' ', 3);
                var (tag, verb, rest) = (parts[0], parts[1].ToUpperInvariant(), parts.Length > 2 ? parts[2] : "");
                var isUid = verb == "UID";
                if (isUid) (verb, rest) = rest.Split(' ', 2) is [var inner, var more] ? (inner.ToUpperInvariant(), more) : (rest, "");
                lock (_gate) Commands.Add(verb is "LOGIN" or "AUTHENTICATE" ? verb : $"{verb} {rest}");
                Hears?.Invoke(verb is "LOGIN" or "AUTHENTICATE" ? verb : $"{verb} {rest}");
                if (IsAway) return;
                if (command[(tag.Length + 1)..].StartsWith(Refuses, StringComparison.OrdinalIgnoreCase)) { await Say(tag + " NO refused here"); continue; }
                var done = "OK done";
                switch (verb)
                {
                    case "CAPABILITY": await Say("* CAPABILITY " + Capabilities); break;
                    case "LOGIN": if (Words(rest)[1] != Password) done = "NO [AUTHENTICATIONFAILED] wrong"; break;
                    case "NAMESPACE": await Say("* NAMESPACE ((\"\" \"/\")) NIL NIL"); break;
                    case "LIST" or "LSUB":
                        if (rest.EndsWith("\"\" \"\"", StringComparison.Ordinal)) { await Say("* LIST (\\Noselect) \"/\" \"\""); break; }
                        var pattern = Words(rest[rest.IndexOf('"')..]) is [var root, var wild, ..] ? root + wild : "*";
                        var fits = new Regex("^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("%", "[^/]*") + "$", RegexOptions.IgnoreCase);
                        foreach (var one in Boxes.ToList().Where(one => fits.IsMatch(one.Name) && (!rest.StartsWith("(SPECIAL-USE)", StringComparison.Ordinal) || one.Attribute.Length > 0))) await Say($"* {verb} ({one.Attribute}) \"/\" \"{one.Name}\"");
                        break;
                    case "STATUS":
                        var asked = Find(rest);
                        if (asked is null) { done = "NO [NONEXISTENT] none"; break; }
                        lock (_gate) done = $"* STATUS \"{asked.Name}\" (MESSAGES {asked.Mails.Count} UNSEEN {asked.Mails.Count(mail => !mail.Flags.Contains("\\Seen"))} UIDNEXT {asked.Next} UIDVALIDITY {asked.Validity}{(Capabilities.Contains("CONDSTORE") ? $" HIGHESTMODSEQ {Highest(asked)}" : "")})";
                        await Say(done);
                        done = "OK done";
                        break;
                    case "SELECT" or "EXAMINE":
                        box = Find(rest);
                        if (box is null) { done = "NO [NONEXISTENT] none"; break; }
                        await Say("* FLAGS (\\Answered \\Flagged \\Deleted \\Seen \\Draft)");
                        await Say("* OK [PERMANENTFLAGS (\\Answered \\Flagged \\Deleted \\Seen \\Draft \\*)] ok");
                        await Say($"* {told = box.Mails.Count} EXISTS");
                        await Say("* 0 RECENT");
                        await Say($"* OK [UIDVALIDITY {box.Validity}] ok");
                        await Say($"* OK [UIDNEXT {box.Next}] ok");
                        if (Capabilities.Contains("CONDSTORE")) await Say($"* OK [HIGHESTMODSEQ {Highest(box)}] ok");
                        done = verb == "SELECT" ? "OK [READ-WRITE] done" : "OK [READ-ONLY] done";
                        break;
                    case "CLOSE" or "UNSELECT": box = null; break;
                    case "SEARCH":
                        var found = Search(box!, rest);
                        await Say("* SEARCH" + string.Concat(found.Select(mail => " " + (isUid ? mail.Uid : (uint)box!.Mails.IndexOf(mail) + 1))));
                        break;
                    case "FETCH":
                        foreach (var mail in Range(box!, rest.Split(' ')[0], isUid))
                            if (Since(rest) is not { } since || mail.Change > since) await output.WriteAsync(Fetched(box!, mail, rest));
                        break;
                    case "STORE":
                        var flags = FlagWords().Matches(rest[(rest.IndexOf("FLAGS", StringComparison.OrdinalIgnoreCase) + 5)..]).Select(one => one.Value).Where(one => one != ".SILENT").ToList();
                        lock (_gate)
                            foreach (var mail in Range(box!, rest.Split(' ')[0], isUid))
                            {
                                if (rest.Contains(" -FLAGS", StringComparison.OrdinalIgnoreCase)) mail.Flags.ExceptWith(flags);
                                else mail.Flags.UnionWith(flags);
                                mail.Change = ++_changes;
                            }
                        break;
                    case "EXPUNGE":
                        await ExpungeAsync(box!, isUid ? Range(box!, rest, true) : [.. box!.Mails], onlyDeleted: true, Say);
                        break;
                    case "COPY" or "MOVE":
                        var target = Find(rest[(rest.IndexOf(' ') + 1)..]);
                        if (target is null) { done = "NO [TRYCREATE] none"; break; }
                        var taken = Range(box!, rest.Split(' ')[0], isUid);
                        List<Mail> made = [.. taken.Select(mail => Put(target.Name, mail.Raw, mail.Came, [.. mail.Flags]))];
                        var names = taken.Count == 0 ? "" : $"[COPYUID {target.Validity} {string.Join(',', taken.Select(mail => mail.Uid))} {string.Join(',', made.Select(mail => mail.Uid))}] ";
                        if (verb == "MOVE")
                        {
                            if (names.Length > 0) await Say($"* OK {names}moved");
                            await ExpungeAsync(box!, taken, onlyDeleted: false, Say);
                        }
                        else if (Capabilities.Contains("UIDPLUS")) done = $"OK {names}done";
                        break;
                    case "APPEND":
                        var literal = Regex.Match(rest, @"\{(\d+)\+?\}\r\n");
                        var filed = Put(Words(rest)[0], Bytes.GetBytes(rest[(literal.Index + literal.Length)..][..int.Parse(literal.Groups[1].Value, CultureInfo.InvariantCulture)]), DateTimeOffset.UtcNow, [.. FlagWords().Matches(rest[..literal.Index]).Select(one => one.Value)]);
                        if (Capabilities.Contains("UIDPLUS")) done = $"OK [APPENDUID {this[Words(rest)[0]].Validity} {filed.Uid}] done";
                        break;
                    case "CREATE": Boxes.Add(new Box(Words(rest)[0], "")); break;
                    case "DELETE": Boxes.RemoveAll(one => one.Name == Words(rest)[0]); break;
                    case "RENAME": foreach (var one in Boxes.Where(one => one.Name == Words(rest)[0] || one.Name.StartsWith(Words(rest)[0] + "/", StringComparison.Ordinal))) one.Name = Words(rest)[1] + one.Name[Words(rest)[0].Length..]; break;
                    case "IDLE":
                        await Say("+ idling");
                        var heard = new SemaphoreSlim(0);
                        void Hear() => heard.Release();
                        Changed += Hear;
                        try
                        {
                            // What came before the waiting is said now, as a server does.
                            if (box!.Mails.Count > told) await Say($"* {told = box.Mails.Count} EXISTS");
                            var end = ReadLineAsync(stream);
                            while (await Task.WhenAny(end, heard.WaitAsync(_stop.Token)) != end) await Say($"* {told = box!.Mails.Count} EXISTS");
                        }
                        finally { Changed -= Hear; }
                        break;
                    case "LOGOUT": await Say("* BYE bye"); await Say(tag + " OK done"); return;
                }
                if (verb.StartsWith(DropsAfter, StringComparison.OrdinalIgnoreCase)) { DropsAfter = "\0"; return; }
                await Say($"{tag} {done}");
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException or SocketException) { }
    }

    private Box? Find(string rest) => Words(rest) is [var name, ..] ? Boxes.FirstOrDefault(box => box.Name.Equals(name, name.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) : null;
    private ulong Highest(Box box) => box.Mails.Count == 0 ? 1 : box.Mails.Max(mail => mail.Change);
    private static ulong? Since(string rest) => Regex.Match(rest, @"CHANGEDSINCE (\d+)") is { Success: true } found ? ulong.Parse(found.Groups[1].Value, CultureInfo.InvariantCulture) : null;
    private static List<string> Words(string text) => [.. WordsOf().Matches(text).Select(one => one.Groups[1].Success ? one.Groups[1].Value.Replace("\\\"", "\"").Replace("\\\\", "\\") : one.Groups[2].Value)];

    private async Task ExpungeAsync(Box box, List<Mail> some, bool onlyDeleted, Func<string, Task> say)
    {
        foreach (var mail in some.Where(mail => !onlyDeleted || mail.Flags.Contains("\\Deleted")))
        {
            int number;
            lock (_gate)
            {
                number = box.Mails.IndexOf(mail) + 1;
                box.Mails.Remove(mail);
            }
            await say($"* {number} EXPUNGE");
        }
    }

    private List<Mail> Range(Box box, string set, bool isUid)
    {
        lock (_gate)
        {
            uint Number(string text) => text == "*" ? isUid ? box.Mails.Select(mail => mail.Uid).DefaultIfEmpty(0u).Max() : (uint)box.Mails.Count : uint.Parse(text, CultureInfo.InvariantCulture);
            var ranges = set.Split(',').Select(one => one.Split(':')).Select(one => (A: Number(one[0]), B: Number(one[^1]))).ToList();
            return [.. box.Mails.Where((mail, i) => { var n = isUid ? mail.Uid : (uint)i + 1; return ranges.Any(one => n >= Math.Min(one.A, one.B) && n <= Math.Max(one.A, one.B)); })];
        }
    }

    private List<Mail> Search(Box box, string rest)
    {
        if (Regex.Match(rest, @"UID ([\d:,*]+)") is { Success: true } set) return Range(box, set.Groups[1].Value, true);
        if (rest.Contains("HEADER", StringComparison.OrdinalIgnoreCase))
        {
            var wanted = Words(rest)[^1];
            lock (_gate) return [.. box.Mails.Where(mail => (mail.Message.MessageId ?? "").Contains(wanted, StringComparison.OrdinalIgnoreCase))];
        }
        lock (_gate) return [.. box.Mails];
    }

    private static byte[] Fetched(Box box, Mail mail, string rest)
    {
        var message = mail.Message;
        var answer = new StringBuilder($"* {box.Mails.IndexOf(mail) + 1} FETCH (UID {mail.Uid} FLAGS ({string.Join(' ', mail.Flags)}) MODSEQ ({mail.Change})");
        if (rest.Contains("RFC822.SIZE")) answer.Append($" RFC822.SIZE {mail.Raw.Length}");
        if (rest.Contains("INTERNALDATE")) answer.Append($" INTERNALDATE \"{mail.Came.ToString("dd-MMM-yyyy HH:mm:ss ", CultureInfo.InvariantCulture)}{mail.Came.ToString("zzz", CultureInfo.InvariantCulture).Replace(":", "")}\"");
        if (rest.Contains("ENVELOPE"))
            answer.Append($" ENVELOPE ({Quoted(message.Headers[HeaderId.Date])} {Quoted(Encoded(message.Headers, HeaderId.Subject))} {People(message.From)} {People(message.From)} {People(message.From)} {People(message.To)} {People(message.Cc)} NIL {Quoted(message.InReplyTo is null ? null : $"<{message.InReplyTo}>")} {Quoted(message.MessageId is null ? null : $"<{message.MessageId}>")})");
        if (rest.Contains("BODYSTRUCTURE")) answer.Append(" BODYSTRUCTURE ").Append(Structure(message.Body));
        if (Regex.IsMatch(rest, @"\bPREVIEW\b")) answer.Append(" PREVIEW ").Append(Literal(Bytes.GetString(Encoding.UTF8.GetBytes(Regex.Replace(message.TextBody ?? "", @"\s+", " ")[..Math.Min(100, Regex.Replace(message.TextBody ?? "", @"\s+", " ").Length)]))));
        foreach (Match part in Regex.Matches(rest, @"BODY\.PEEK\[([^\]]*)\]|BODY\[([^\]]*)\]"))
        {
            var name = part.Groups[1].Success ? part.Groups[1].Value : part.Groups[2].Value;
            answer.Append($" BODY[{name}] ").Append(Literal(name.StartsWith("HEADER.FIELDS", StringComparison.Ordinal) ? string.Concat(message.Headers.Where(header => name.Contains(header.Field.ToUpperInvariant(), StringComparison.OrdinalIgnoreCase)).Select(header => $"{header.Field}:{Bytes.GetString(header.RawValue)}")) + "\r\n" : Bytes.GetString(mail.Raw)));
        }
        return Bytes.GetBytes(answer.Append(")\r\n").ToString());
    }

    private static string Literal(string text) => $"{{{text.Length}}}\r\n{text}";
    private static string? Encoded(HeaderList headers, HeaderId id) => headers.FirstOrDefault(header => header.Id == id) is { } header ? Bytes.GetString(header.RawValue).ReplaceLineEndings("").Trim() : null;
    private static string Quoted(string? text) => text is null ? "NIL" : $"\"{text.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";
    private static string People(InternetAddressList list) => !list.Mailboxes.Any() ? "NIL" : $"({string.Concat(list.Mailboxes.Select(one => $"({(string.IsNullOrEmpty(one.Name) ? "NIL" : Quoted(Bytes.GetString(MimeKit.Utils.Rfc2047.EncodePhrase(Encoding.UTF8, one.Name)).Trim('"')))} NIL {Quoted(one.Address.Split('@')[0])} {Quoted(one.Address.Split('@')[^1])})"))})";
    private static string Structure(MimeEntity? part) => part switch
    {
        Multipart many => $"({string.Concat(many.Select(Structure))} \"{many.ContentType.MediaSubtype.ToUpperInvariant()}\" (\"BOUNDARY\" \"{many.Boundary}\") NIL NIL)",
        TextPart text when text.ContentDisposition is null => $"(\"TEXT\" \"{text.ContentType.MediaSubtype.ToUpperInvariant()}\" (\"CHARSET\" \"utf-8\") NIL NIL \"7BIT\" 10 1 NIL NIL NIL)",
        null => "(\"TEXT\" \"PLAIN\" NIL NIL NIL \"7BIT\" 0 0 NIL NIL NIL)",
        _ => $"(\"{part.ContentType.MediaType.ToUpperInvariant()}\" \"{part.ContentType.MediaSubtype.ToUpperInvariant()}\" NIL {(part.ContentId is null ? "NIL" : $"\"<{part.ContentId}>\"")} NIL \"BASE64\" 10 NIL (\"{(part.ContentDisposition?.Disposition ?? "inline").ToUpperInvariant()}\" (\"FILENAME\" \"{part.ContentDisposition?.FileName ?? "x"}\")) NIL)"
    };

    /// <summary>One command with everything that belongs to it.</summary>
    private static async Task<string?> ReadAsync(Stream stream, Func<string, Task> say)
    {
        var command = new StringBuilder();
        while (true)
        {
            if (await ReadLineAsync(stream) is not { } line) return null;
            command.Append(line);
            var literal = Regex.Match(line, @"\{(\d+)(\+?)\}$");
            if (!literal.Success) return command.ToString();
            if (literal.Groups[2].Length == 0) await say("+ go on");
            var content = new byte[int.Parse(literal.Groups[1].Value, CultureInfo.InvariantCulture)];
            await stream.ReadExactlyAsync(content);
            command.Append("\r\n").Append(Bytes.GetString(content));
        }
    }

    internal static async Task<string?> ReadLineAsync(Stream stream)
    {
        var line = new List<byte>();
        var one = new byte[1];
        while (await stream.ReadAsync(one) == 1)
        {
            if (one[0] != '\n') { line.Add(one[0]); continue; }
            if (line is [.., (byte)'\r']) line.RemoveAt(line.Count - 1);
            return Bytes.GetString([.. line]);
        }
        return null;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Dispose();
        DropLines();
    }

    [GeneratedRegex(@"""((?:[^""\\]|\\.)*)""|([^\s()""]+)")] private static partial Regex WordsOf();
    [GeneratedRegex(@"[\\$][A-Za-z]+")] private static partial Regex FlagWords();
}

/// <summary>Takes messages and does with them what a test wants.</summary>
public sealed class FakeSmtp : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();

    public FakeSmtp()
    {
        _listener.Start();
        _ = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public string Password { get; set; } = "geheim-1";
    public List<MimeMessage> Mails { get; } = [];
    public List<string> People { get; } = [];
    public bool IsAway { get; set; }
    /// <summary>Takes the message and never says so.</summary>
    public bool BreaksAfterData { get; set; }
    public string RefusesPerson { get; set; } = "\0";
    /// <summary>What it says to a message instead of taking it.</summary>
    public string? Says { get; set; }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException) { return; }
            if (IsAway) client.Dispose();
            else _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            using var _ = client;
            var stream = new BufferedStream(client.GetStream(), 65536);
            var output = client.GetStream();
            async Task Say(string text) => await output.WriteAsync(Encoding.ASCII.GetBytes(text + "\r\n"));
            await Say("220 fake");
            var people = new List<string>();
            while (await FakeImap.ReadLineAsync(stream) is { } line)
            {
                var verb = line.Split(' ', ':')[0].ToUpperInvariant();
                if (verb == "EHLO") await Say("250-fake\r\n250-AUTH PLAIN\r\n250 8BITMIME");
                else if (verb == "AUTH")
                {
                    var secret = line.Split(' ') is [_, _, var given] ? given : null;
                    if (secret is null) { await Say("334 "); secret = await FakeImap.ReadLineAsync(stream) ?? ""; }
                    await Say(Encoding.UTF8.GetString(Convert.FromBase64String(secret)).EndsWith("\0" + Password, StringComparison.Ordinal) ? "235 ok" : "535 wrong");
                }
                else if (verb == "RCPT")
                {
                    if (line.Contains(RefusesPerson, StringComparison.Ordinal)) { await Say("550 no such person"); continue; }
                    people.Add(line[(line.IndexOf('<') + 1)..line.IndexOf('>')]);
                    await Say("250 ok");
                }
                else if (verb == "DATA")
                {
                    await Say("354 go on");
                    var message = new StringBuilder();
                    while (await FakeImap.ReadLineAsync(stream) is { } text && text != ".") message.Append(text.StartsWith("..", StringComparison.Ordinal) ? text[1..] : text).Append("\r\n");
                    if (Says is { } said) { await Say(said); continue; }
                    lock (Mails)
                    {
                        Mails.Add(MimeMessage.Load(new MemoryStream(Encoding.Latin1.GetBytes(message.ToString()))));
                        People.AddRange(people);
                    }
                    if (BreaksAfterData) return;
                    await Say("250 taken");
                }
                else if (verb == "QUIT") { await Say("221 bye"); return; }
                else await Say("250 ok");
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or SocketException) { }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Dispose();
    }
}
