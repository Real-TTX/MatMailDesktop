using System.Globalization;
using MatMailDesktop.Core.Models;
using Microsoft.Data.Sqlite;

namespace MatMailDesktop.Core.Store;

public sealed partial class MailStore
{
    private const string MessageColumns = """
        m.id, m.account, m.folder, f.kind, m.remote, m.messageId, m.thread, m.subject, m.fromName, m.fromAddress, m.recipients, m.preview, m.date, m.size, m.isRead, m.isStarred, m.isAnswered, m.isForwarded, m.isDraft, m.hasAttachments, m.isKept
        """;

    private static Message MessageOf(SqliteDataReader row) => new(row.GetInt64(0), row.GetString(1), row.GetInt64(2), (FolderKind)row.GetInt32(3), row.GetString(4), row.GetString(5), row.GetString(6), row.GetString(7), row.GetString(8),
        row.GetString(9), row.GetString(10), row.GetString(11), DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(12)), row.GetInt64(13), row.GetBoolean(14), row.GetBoolean(15), row.GetBoolean(16), row.GetBoolean(17),
        row.GetBoolean(18), row.GetBoolean(19), row.GetBoolean(20));

    // ------------------------------------------------------------------------------------------------ what a source says

    /// <summary>
    /// Takes over what the source says of messages in a folder. What the person has done meanwhile and the source does not know yet stays: such a message keeps its marks and its place.
    /// </summary>
    /// <returns>The messages that were not here before.</returns>
    public IReadOnlyList<long> Put(long folder, IReadOnlyList<MessageNews> news) => Write(connection =>
    {
        var added = new List<long>();
        var account = (string?)Scalar(connection, "SELECT account FROM folder WHERE id = $i", ("$i", folder));
        if (account is null) return added;
        // Deleted here for good and not told yet: it must not come back for a moment.
        var erased = List(connection, row => RecordJson.Read<Operation>(row.GetString(0)), "SELECT data FROM operation WHERE account = $a AND data LIKE '%\"kind\":' || $k || ',%'", ("$a", account), ("$k", (int)OperationKind.Erase))
            .SelectMany(one => one?.Messages ?? []).ToHashSet(StringComparer.Ordinal);
        using var find = Command(connection, "SELECT id, (SELECT COUNT(*) FROM touched t WHERE t.message = message.id) FROM message WHERE account = $a AND remote = $r", ("$a", account), ("$r", ""));
        foreach (var one in news)
        {
            if (erased.Contains(one.Remote)) continue;
            find.Parameters["$r"].Value = one.Remote;
            long? known = null;
            var isTouched = false;
            using (var row = find.ExecuteReader())
                if (row.Read()) (known, isTouched) = (row.GetInt64(0), row.GetInt64(1) > 0);
            (string, object?)[] values =
            [
                ("$a", account), ("$f", folder), ("$r", one.Remote), ("$mid", one.MessageId), ("$t", one.Thread.Length > 0 ? one.Thread : ThreadOf(connection, account, one)), ("$s", one.Subject), ("$fn", one.FromName), ("$fa", one.FromAddress),
                ("$to", one.To), ("$p", one.Preview), ("$d", one.Date.ToUnixTimeMilliseconds()), ("$z", one.Size), ("$ir", one.IsRead), ("$is", one.IsStarred), ("$ia", one.IsAnswered), ("$if", one.IsForwarded), ("$id", one.IsDraft),
                ("$h", one.HasAttachments), ("$an", one.AttachmentNames is { } names ? Names(names) : null), ("$i", known ?? 0)
            ];
            if (known is null)
            {
                Execute(connection, """
                    INSERT INTO message (account, folder, remote, messageId, thread, subject, fromName, fromAddress, recipients, preview, date, size, isRead, isStarred, isAnswered, isForwarded, isDraft, hasAttachments, attachmentNames)
                    VALUES ($a, $f, $r, $mid, $t, $s, $fn, $fa, $to, $p, $d, $z, $ir, $is, $ia, $if, $id, $h, COALESCE($an, ''))
                    """, values);
                var id = (long)Scalar(connection, "SELECT last_insert_rowid()")!;
                Index(connection, id, one.Subject, one.FromName + " " + one.FromAddress, one.To, one.Preview);
                Remember(connection, one.FromName, one.FromAddress, 0, one.Date.ToUnixTimeMilliseconds());
                added.Add(id);
            }
            else if (isTouched) Execute(connection, "UPDATE message SET isAnswered = $ia, isForwarded = $if, attachmentNames = COALESCE($an, attachmentNames) WHERE id = $i", values);
            else
                Execute(connection, """
                    UPDATE message SET folder = $f, subject = $s, fromName = $fn, fromAddress = $fa, recipients = $to, preview = CASE WHEN $p = '' THEN preview ELSE $p END, date = $d, size = $z, isRead = $ir, isStarred = $is,
                        isAnswered = $ia, isForwarded = $if, isDraft = $id, hasAttachments = $h, attachmentNames = COALESCE($an, attachmentNames) WHERE id = $i
                    """, values);
        }
        return added;
    });

    /// <summary>One name a line.</summary>
    private static string Names(IEnumerable<string> names) => string.Join('\n', names.Select(name => name.ReplaceLineEndings(" ").Trim()).Where(name => name.Length > 0));

    /// <summary>Messages of a folder with attachments nobody knows the names of.</summary>
    public IReadOnlyList<(long Id, string Remote)> Nameless(long folder) => Read(connection => List(connection, row => (row.GetInt64(0), row.GetString(1)),
        "SELECT id, remote FROM message WHERE folder = $f AND hasAttachments = 1 AND attachmentNames = '' ORDER BY date DESC", ("$f", folder)));

    public void PutNames(IEnumerable<(long Id, IEnumerable<string> Names)> known) => Write(connection =>
    {
        foreach (var (id, names) in known) Execute(connection, "UPDATE message SET attachmentNames = $n WHERE id = $i", ("$n", Names(names)), ("$i", id));
    });

    /// <summary>The conversation of a message whose source knows none: that of a message it refers to, else the oldest one it names, else its own.</summary>
    private static string ThreadOf(SqliteConnection connection, string account, MessageNews one)
    {
        foreach (var name in one.References.Reverse().Take(20))
            if (Scalar(connection, "SELECT thread FROM message WHERE account = $a AND messageId = $m LIMIT 1", ("$a", account), ("$m", name)) is string thread) return thread;
        if (one.References.Count > 0) return one.References[0];
        if (one.MessageId.Length == 0) return "remote:" + one.Remote;
        // Filed in two folders, or already in "Sent".
        return Scalar(connection, "SELECT thread FROM message WHERE account = $a AND messageId = $m LIMIT 1", ("$a", account), ("$m", one.MessageId)) as string ?? one.MessageId;
    }

    /// <summary>Marks alone, as IMAP tells them.</summary>
    /// <returns>How many were different.</returns>
    public int PutMarks(string account, IEnumerable<(string Remote, bool IsRead, bool IsStarred, bool IsAnswered, bool IsForwarded)> marks) => Write(connection =>
    {
        var changed = 0;
        using var command = Command(connection, """
            UPDATE message SET isRead = $ir, isStarred = $is, isAnswered = $ia, isForwarded = $if WHERE account = $a AND remote = $r AND (isRead, isStarred, isAnswered, isForwarded) IS NOT ($ir, $is, $ia, $if)
                AND NOT EXISTS (SELECT 1 FROM touched t WHERE t.message = message.id)
            """, ("$a", account), ("$r", ""), ("$ir", false), ("$is", false), ("$ia", false), ("$if", false));
        foreach (var one in marks)
        {
            (command.Parameters["$r"].Value, command.Parameters["$ir"].Value, command.Parameters["$is"].Value, command.Parameters["$ia"].Value, command.Parameters["$if"].Value) = (one.Remote, one.IsRead, one.IsStarred, one.IsAnswered, one.IsForwarded);
            changed += command.ExecuteNonQuery();
        }
        return changed;
    });

    /// <summary>What is not among them has left the folder. A message the person has just moved in here stays: the source does not know it yet.</summary>
    public int KeepOnly(long folder, IReadOnlySet<string> remotes) => Write(connection =>
    {
        var gone = List(connection, row => (Id: row.GetInt64(0), Remote: row.GetString(1)),
            "SELECT id, remote FROM message m WHERE folder = $f AND NOT EXISTS (SELECT 1 FROM touched t WHERE t.message = m.id)", ("$f", folder)).Where(row => !remotes.Contains(row.Remote)).Select(row => row.Id).ToList();
        foreach (var some in gone.Chunk(500)) Forget(connection, "id IN " + In(some));
        return gone.Count;
    });

    public void Drop(string account, IEnumerable<string> remotes) => Write(connection =>
    {
        foreach (var remote in remotes)
            if (Scalar(connection, "SELECT id FROM message WHERE account = $a AND remote = $r", ("$a", account), ("$r", remote)) is long id) Forget(connection, "id = " + id.ToString(CultureInfo.InvariantCulture));
    });

    /// <summary>A message has another name at its source: IMAP gives a moved one a new number.</summary>
    public void Rename(long message, string remote) => Write(connection =>
    {
        // The next look at the folder may have been faster.
        if (Scalar(connection, "SELECT id FROM message WHERE remote = $r AND account = (SELECT account FROM message WHERE id = $i) AND id <> $i", ("$r", remote), ("$i", message)) is long twin) Forget(connection, "id = " + twin.ToString(CultureInfo.InvariantCulture));
        Execute(connection, "UPDATE message SET remote = $r WHERE id = $i", ("$r", remote), ("$i", message));
    });

    public IReadOnlySet<string> Remotes(long folder) => Read(connection => List(connection, row => row.GetString(0), "SELECT remote FROM message WHERE folder = $f", ("$f", folder)).ToHashSet(StringComparer.Ordinal));

    /// <summary>How many the source should have in the folder: without what was moved or deleted here and is still to be told.</summary>
    public int CountKnown(long folder) => Read(connection => Convert.ToInt32(Scalar(connection, "SELECT COUNT(*) FROM message WHERE folder = $f", ("$f", folder)), CultureInfo.InvariantCulture));

    private void Forget(SqliteConnection connection, string where)
    {
        foreach (var id in List(connection, row => row.GetInt64(0), $"SELECT id FROM message WHERE isKept = 1 AND {where}"))
            try { File.Delete(FileOf(id)); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.IO.DirectoryNotFoundException) { }
        Execute(connection, $"DELETE FROM message WHERE {where}");
    }

    // ------------------------------------------------------------------------------------------------ the message itself

    private string FileOf(long id) => Path.Combine(_paths.MailFolder, (id / 1000).ToString(CultureInfo.InvariantCulture), id.ToString(CultureInfo.InvariantCulture) + ".eml");

    private static void Index(SqliteConnection connection, long id, string subject, string sender, string recipients, string body)
    {
        Execute(connection, "DELETE FROM words WHERE rowid = $i", ("$i", id));
        Execute(connection, "INSERT INTO words (rowid, subject, sender, recipients, body) VALUES ($i, $s, $f, $t, $b)", ("$i", id), ("$s", subject), ("$f", sender), ("$t", recipients), ("$b", body));
    }

    /// <summary>Keeps a message as it came and makes its text searchable.</summary>
    /// <param name="raw">null: only the text; the message lies in an archive already.</param>
    public void Keep(long message, byte[]? raw, string text, string? preview = null, IReadOnlyList<string>? attachmentNames = null)
    {
        // A number is never used again and a message never changes: what is there is right. Two may fetch the same one at once.
        if (raw is not null && !File.Exists(FileOf(message)))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FileOf(message))!);
            var fresh = FileOf(message) + "." + Guid.NewGuid().ToString("N")[..8] + ".new";
            File.WriteAllBytes(fresh, raw);
            try { File.Move(fresh, FileOf(message)); }
            catch (IOException) when (File.Exists(FileOf(message))) { File.Delete(fresh); }
        }
        Write(connection =>
        {
            var line = List(connection, row => (row.GetString(0), row.GetString(1), row.GetString(2)), "SELECT subject, fromName || ' ' || fromAddress, recipients FROM message WHERE id = $i", ("$i", message));
            if (line.Count == 0) return;
            Execute(connection, "UPDATE message SET isKept = CASE WHEN $k THEN 1 ELSE isKept END, preview = CASE WHEN preview = '' THEN $p ELSE preview END, hasAttachments = COALESCE($h, hasAttachments), attachmentNames = COALESCE($an, attachmentNames) WHERE id = $i",
                ("$k", raw is not null), ("$p", preview ?? ""), ("$h", attachmentNames is null ? null : attachmentNames.Count > 0), ("$an", attachmentNames is null ? null : Names(attachmentNames)), ("$i", message));
            Index(connection, message, line[0].Item1, line[0].Item2, line[0].Item3, text.Length > 400_000 ? text[..400_000] : text);
        });
    }

    public byte[]? Kept(long message)
    {
        try { return File.Exists(FileOf(message)) ? File.ReadAllBytes(FileOf(message)) : null; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Messages of the last days whose text is not here yet, the newest first.</summary>
    public IReadOnlyList<Message> Unkept(string account, DateTimeOffset since, int count) => Read(connection => List(connection, MessageOf,
        $"SELECT {MessageColumns} FROM message m JOIN folder f ON f.id = m.folder WHERE m.account = $a AND m.isKept = 0 AND m.date >= $d AND f.kind NOT IN ({(int)FolderKind.Trash}, {(int)FolderKind.Junk}) AND m.size < 26214400 ORDER BY m.date DESC LIMIT $c",
        ("$a", account), ("$d", since.ToUnixTimeMilliseconds()), ("$c", count)));

    /// <summary>Lets go of the texts of old messages; their lines stay, and so do their words in the search.</summary>
    public void ForgetTexts(string account, DateTimeOffset before) => Write(connection =>
    {
        var old = List(connection, row => row.GetInt64(0), "SELECT id FROM message WHERE account = $a AND isKept = 1 AND date < $d AND isStarred = 0", ("$a", account), ("$d", before.ToUnixTimeMilliseconds()));
        foreach (var id in old) File.Delete(FileOf(id));
        foreach (var some in old.Chunk(500)) Execute(connection, "UPDATE message SET isKept = 0 WHERE id IN " + In(some));
    });

    // ------------------------------------------------------------------------------------------------ lists

    private string Where(MailView view, SqlCondition values)
    {
        var parts = new List<string>();
        var search = SearchText.Parse(view.Query, _time.GetUtcNow());
        if (view.Accounts.Count > 0) parts.Add("m.account IN (" + string.Join(", ", view.Accounts.Select(values.Add)) + ")");
        if (!search.NamesFolder)
        {
            if (view.Folders.Count > 0) parts.Add("m.folder IN " + In(view.Folders));
            else if (view.Kinds.Count > 0) parts.Add("f.kind IN " + In(view.Kinds.Select(kind => (long)kind)));
            else parts.Add($"f.kind NOT IN ({(int)FolderKind.Trash}, {(int)FolderKind.Junk})");
        }
        if (search.ToSql(values) is { } asked) parts.Add(asked);
        return parts.Count == 0 ? "1" : string.Join(" AND ", parts);
    }

    /// <summary>Conversations with a message in the view, the one with the newest message first.</summary>
    public IReadOnlyList<Conversation> Conversations(MailView view, int skip = 0, int count = 100) => Read(connection =>
    {
        var values = new SqlCondition();
        var where = Where(view, values);
        var parameters = values.Values.Select((value, i) => ("$q" + i.ToString(CultureInfo.InvariantCulture), (object?)value)).ToArray();
        // SQLite takes the other columns of a group from the row with the greatest date.
        var groups = List(connection, row => (Newest: MessageOf(row), Count: row.GetInt32(21), Unread: row.GetInt32(22), IsStarred: row.GetBoolean(23), HasFiles: row.GetBoolean(24), Ids: row.GetString(25)),
            $"""
            SELECT {MessageColumns}, COUNT(*), SUM(m.isRead = 0), MAX(m.isStarred), MAX(m.hasAttachments), GROUP_CONCAT(m.id), MAX(m.date)
            FROM message m JOIN folder f ON f.id = m.folder WHERE {where} GROUP BY m.account, m.thread ORDER BY MAX(m.date) DESC, m.id DESC LIMIT {count} OFFSET {skip}
            """, parameters);
        var several = groups.Where(group => group.Count > 1).SelectMany(group => group.Ids.Split(',').Select(id => long.Parse(id, CultureInfo.InvariantCulture))).ToList();
        var people = several.Count == 0 ? [] : List(connection, row => (Id: row.GetInt64(0), Name: row.GetString(1).Length > 0 ? row.GetString(1) : row.GetString(2)), "SELECT id, fromName, fromAddress FROM message WHERE id IN " + In(several) + " ORDER BY date");
        var names = people.ToDictionary(row => row.Id, row => row.Name);
        return (IReadOnlyList<Conversation>)[.. groups.Select(group => new Conversation(group.Newest, group.Count, group.Unread, group.IsStarred, group.HasFiles,
            group.Count == 1 ? [group.Newest.From] : [.. people.Where(row => group.Ids.Split(',').Contains(row.Id.ToString(CultureInfo.InvariantCulture))).Select(row => row.Name).Distinct()]))];
    });

    /// <summary>How many conversations and unread messages a view has.</summary>
    public (int Conversations, int Unread) Count(MailView view) => Read(connection =>
    {
        var values = new SqlCondition();
        var where = Where(view, values);
        var parameters = values.Values.Select((value, i) => ("$q" + i.ToString(CultureInfo.InvariantCulture), (object?)value)).ToArray();
        return List(connection, row => (row.GetInt32(0), row.GetInt32(1)), $"SELECT COUNT(DISTINCT m.account || char(10) || m.thread), COALESCE(SUM(m.isRead = 0), 0) FROM message m JOIN folder f ON f.id = m.folder WHERE {where}", parameters)[0];
    });

    /// <summary>The messages of a view, for "all of them".</summary>
    public IReadOnlyList<Message> Messages(MailView view, int count = 5000) => Read(connection =>
    {
        var values = new SqlCondition();
        var where = Where(view, values);
        return List(connection, MessageOf, $"SELECT {MessageColumns} FROM message m JOIN folder f ON f.id = m.folder WHERE {where} ORDER BY m.date DESC LIMIT {count}",
            [.. values.Values.Select((value, i) => ("$q" + i.ToString(CultureInfo.InvariantCulture), (object?)value))]);
    });

    /// <summary>A whole conversation, the oldest message first: what lies in the trash or in spam only when the view is there.</summary>
    public IReadOnlyList<Message> Thread(string account, string thread, FolderKind shownIn = FolderKind.Inbox) => Read(connection =>
    {
        var all = List(connection, MessageOf, $"SELECT {MessageColumns} FROM message m JOIN folder f ON f.id = m.folder WHERE m.account = $a AND m.thread = $t ORDER BY m.date, m.id", ("$a", account), ("$t", thread));
        var shown = all.Where(message => shownIn is FolderKind.Trash or FolderKind.Junk ? message.FolderKind == shownIn : message.FolderKind is not (FolderKind.Trash or FolderKind.Junk)).ToList();
        // The same message in two folders is shown once.
        return (IReadOnlyList<Message>)[.. (shown.Count > 0 ? shown : all).GroupBy(message => message.MessageId.Length > 0 ? message.MessageId : message.Remote).Select(twins => twins.OrderBy(message => message.FolderKind == shownIn ? 0 : 1).First())];
    });

    /// <summary>What has come into the inbox since the message with this number, unread and of the last day.</summary>
    public IReadOnlyList<Message> Fresh(string account, long after) => Read(connection => List(connection, MessageOf,
        $"SELECT {MessageColumns} FROM message m JOIN folder f ON f.id = m.folder WHERE m.account = $a AND m.id > $i AND f.kind = {(int)FolderKind.Inbox} AND m.isRead = 0 AND m.date > $d ORDER BY m.date DESC LIMIT 100",
        ("$a", account), ("$i", after), ("$d", _time.GetUtcNow().AddDays(-1).ToUnixTimeMilliseconds())));

    public long LastNumber() => Read(connection => Convert.ToInt64(Scalar(connection, "SELECT seq FROM sqlite_sequence WHERE name = 'message'"), CultureInfo.InvariantCulture));

    public Message? Message(long id) => Read(connection => List(connection, MessageOf, $"SELECT {MessageColumns} FROM message m JOIN folder f ON f.id = m.folder WHERE m.id = $i", ("$i", id)).FirstOrDefault());

    public IReadOnlyList<Message> Messages(IEnumerable<long> ids) => Read(connection => List(connection, MessageOf, $"SELECT {MessageColumns} FROM message m JOIN folder f ON f.id = m.folder WHERE m.id IN {In(ids)}"));

    /// <summary>The copies of a message by its Message-ID.</summary>
    public IReadOnlyList<Message> Named(string account, string messageId) => Read(connection => List(connection, MessageOf, $"SELECT {MessageColumns} FROM message m JOIN folder f ON f.id = m.folder WHERE m.account = $a AND m.messageId = $m", ("$a", account), ("$m", messageId)));

    // ------------------------------------------------------------------------------------------------ what the person does

    /// <summary>Shows at once what the person did, and keeps it for the source in the same step.</summary>
    /// <param name="change">What is different here: a piece of SQL for the messages; null = they are gone here.</param>
    private long Do(Operation operation, string? change, params (string Name, object? Value)[] values) => Write(connection =>
    {
        Execute(connection, "INSERT INTO operation (account, data) VALUES ($a, $d)", ("$a", operation.Account), ("$d", RecordJson.Write(operation)));
        var id = (long)Scalar(connection, "SELECT last_insert_rowid()")!;
        foreach (var message in operation.Ids) Execute(connection, "INSERT INTO touched (operation, message) VALUES ($o, $m)", ("$o", id), ("$m", message));
        if (change is null) Forget(connection, "id IN " + In(operation.Ids));
        else if (change.Length > 0) Execute(connection, $"UPDATE message SET {change} WHERE id IN {In(operation.Ids)}", values);
        return id;
    });

    public void Mark(IEnumerable<Message> messages, bool? isRead = null, bool? isStarred = null)
    {
        foreach (var some in ByFolder(messages.Where(message => (isRead is not null && message.IsRead != isRead) || (isStarred is not null && message.IsStarred != isStarred))))
        {
            if (isRead is { } read) Do(some with { Kind = read ? OperationKind.Read : OperationKind.Unread }, "isRead = $v", ("$v", read));
            if (isStarred is { } starred) Do(some with { Kind = starred ? OperationKind.Star : OperationKind.Unstar }, "isStarred = $v", ("$v", starred));
        }
    }

    /// <summary>Into another folder of the same account.</summary>
    public void Move(IEnumerable<Message> messages, Folder target, OperationKind kind = OperationKind.Move)
    {
        foreach (var some in ByFolder(messages.Where(message => message.Folder != target.Id && message.Account == target.Account)))
            Do(some with { Kind = kind, Target = target.Remote }, "folder = $v", ("$v", target.Id));
    }

    /// <summary>For good.</summary>
    public void Erase(IEnumerable<Message> messages)
    {
        foreach (var some in ByFolder(messages)) Do(some with { Kind = OperationKind.Erase }, null);
    }

    public long Add(Operation operation) => Do(operation, "");

    private IEnumerable<Operation> ByFolder(IEnumerable<Message> messages) => messages.ToList().GroupBy(message => (message.Account, message.Folder)).SelectMany(group => group.Chunk(500).Select(some => new Operation
    {
        Account = group.Key.Account, Folder = Folder(group.Key.Folder)?.Remote ?? "", Ids = [.. some.Select(message => message.Id)], Messages = [.. some.Select(message => message.Remote)]
    }));

    /// <summary>The oldest thing the source does not know yet.</summary>
    public Operation? NextOperation(string account) => Read(connection => List(connection, row => (RecordJson.Read<Operation>(row.GetString(1)) ?? new Operation()) with { Id = row.GetInt64(0) },
        "SELECT id, data FROM operation WHERE account = $a ORDER BY id LIMIT 1", ("$a", account)).FirstOrDefault());

    /// <summary>The names the messages of an operation have now: an earlier one may have given them others.</summary>
    public IReadOnlyList<(long Id, string Remote)> NamesOf(Operation operation) => Read(connection =>
    {
        var now = List(connection, row => (row.GetInt64(0), row.GetString(1)), "SELECT id, remote FROM message WHERE id IN " + In(operation.Ids)).ToDictionary(row => row.Item1, row => row.Item2);
        return (IReadOnlyList<(long, string)>)[.. operation.Ids.Select((id, i) => (id, now.GetValueOrDefault(id, i < operation.Messages.Count ? operation.Messages[i] : "")))];
    });

    public void Finish(Operation operation) => Write(connection => Execute(connection, "DELETE FROM operation WHERE id = $i", ("$i", operation.Id)));

    public void Update(Operation operation) => Write(connection => Execute(connection, "UPDATE operation SET data = $d WHERE id = $i", ("$d", RecordJson.Write(operation)), ("$i", operation.Id)));

    public int OpenOperations(string? account = null) => Read(connection => Convert.ToInt32(Scalar(connection, "SELECT COUNT(*) FROM operation WHERE $a IS NULL OR account = $a", ("$a", account)), CultureInfo.InvariantCulture));
}
