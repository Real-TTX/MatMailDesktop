using System.Globalization;
using MatMailDesktop.Core.Infrastructure;
using MatMailDesktop.Core.Models;
using Microsoft.Data.Sqlite;

namespace MatMailDesktop.Core.Store;

/// <summary>
/// Everything this computer knows: the records shared through MatCloud, folders and messages of every source, what the person did and the source does not know yet, and the letters. One SQLite file; the messages
/// themselves lie beside it, one file each. Every method can be called from any thread.
/// </summary>
public sealed partial class MailStore : IDisposable
{
    private const int Schema = 2;
    private readonly AppPaths _paths;
    private readonly string _connection;
    private readonly TimeProvider _time;
    private readonly SqliteConnection _writer;
    private readonly Lock _gate = new();

    public MailStore(AppPaths paths, TimeProvider? time = null)
    {
        (_paths, _time) = (paths, time ?? TimeProvider.System);
        Directory.CreateDirectory(paths.DataFolder);
        _connection = new SqliteConnectionStringBuilder { DataSource = paths.StoreFile, DefaultTimeout = 30 }.ToString();
        _writer = Open();
        try { Prepare(); }
        catch (SqliteException exception) when (exception.SqliteErrorCode is 11 or 26)
        {
            // Broken (a dead disk, a power cut in the wrong place): the mail comes again from its sources; the old file is kept for whoever wants to look.
            _writer.Dispose();
            SqliteConnection.ClearAllPools();
            File.Move(paths.StoreFile, paths.StoreFile + ".broken", overwrite: true);
            foreach (var rest in new[] { "-wal", "-shm" }) File.Delete(paths.StoreFile + rest);
            _writer = Open();
            Prepare();
        }
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connection);
        connection.Open();
        // SQLite itself knows upper and lower case only in English.
        connection.CreateFunction("has", (string? text, string? part) => text is not null && part is not null && CultureInfo.InvariantCulture.CompareInfo.IndexOf(text, part, CompareOptions.OrdinalIgnoreCase) >= 0, isDeterministic: true);
        connection.CreateFunction("same", (string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase), isDeterministic: true);
        return connection;
    }

    private void Prepare()
    {
        Execute(_writer, "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON;");
        var version = Convert.ToInt32(Scalar(_writer, "PRAGMA user_version"), CultureInfo.InvariantCulture);
        if (version > Schema) throw new InvalidOperationException(T("Diese Daten gehören zu einer neueren Version von MatMail.", "These data belong to a newer version of MatMail."));
        if (version == 1)
            // Since 2 a message knows the names of its attachments; the sources bring those of old ones (MailSource.KnowsNames).
            Execute(_writer, "BEGIN; ALTER TABLE message ADD COLUMN attachmentNames TEXT NOT NULL DEFAULT ''; PRAGMA user_version = 2; COMMIT;");
        if (version >= 1) return;
        Execute(_writer, """
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID;
            CREATE TABLE record (collection TEXT NOT NULL, key TEXT NOT NULL, data TEXT NOT NULL, updated INTEGER NOT NULL, isDirty INTEGER NOT NULL, isDeleted INTEGER NOT NULL, PRIMARY KEY (collection, key)) WITHOUT ROWID;
            CREATE TABLE folder (id INTEGER PRIMARY KEY AUTOINCREMENT, account TEXT NOT NULL, remote TEXT NOT NULL, mailbox TEXT NOT NULL, mailboxName TEXT NOT NULL, name TEXT NOT NULL, path TEXT NOT NULL,
                kind INTEGER NOT NULL, depth INTEGER NOT NULL, sort INTEGER NOT NULL, cursor TEXT NOT NULL DEFAULT '', canEdit INTEGER NOT NULL, canSelect INTEGER NOT NULL, UNIQUE (account, remote));
            CREATE TABLE message (id INTEGER PRIMARY KEY AUTOINCREMENT, account TEXT NOT NULL, folder INTEGER NOT NULL REFERENCES folder(id) ON DELETE CASCADE, remote TEXT NOT NULL, messageId TEXT NOT NULL, thread TEXT NOT NULL,
                subject TEXT NOT NULL, fromName TEXT NOT NULL, fromAddress TEXT NOT NULL, recipients TEXT NOT NULL, preview TEXT NOT NULL, date INTEGER NOT NULL, size INTEGER NOT NULL,
                isRead INTEGER NOT NULL, isStarred INTEGER NOT NULL, isAnswered INTEGER NOT NULL, isForwarded INTEGER NOT NULL, isDraft INTEGER NOT NULL, hasAttachments INTEGER NOT NULL, isKept INTEGER NOT NULL DEFAULT 0, attachmentNames TEXT NOT NULL DEFAULT '',
                UNIQUE (account, remote));
            CREATE INDEX message_folder ON message (folder, date);
            CREATE INDEX message_unread ON message (folder, isRead);
            CREATE INDEX message_thread ON message (account, thread);
            CREATE INDEX message_name ON message (account, messageId);
            CREATE VIRTUAL TABLE words USING fts5 (subject, sender, recipients, body, content = '', contentless_delete = 1, tokenize = 'trigram');
            CREATE TRIGGER message_gone AFTER DELETE ON message BEGIN DELETE FROM words WHERE rowid = old.id; END;
            CREATE TABLE operation (id INTEGER PRIMARY KEY AUTOINCREMENT, account TEXT NOT NULL, data TEXT NOT NULL);
            CREATE TABLE touched (operation INTEGER NOT NULL REFERENCES operation(id) ON DELETE CASCADE, message INTEGER NOT NULL, PRIMARY KEY (operation, message)) WITHOUT ROWID;
            CREATE INDEX touched_message ON touched (message);
            CREATE TABLE letter (id TEXT PRIMARY KEY, account TEXT NOT NULL, state INTEGER NOT NULL, updated INTEGER NOT NULL, data TEXT NOT NULL) WITHOUT ROWID;
            CREATE TABLE contact (address TEXT PRIMARY KEY, name TEXT NOT NULL, written INTEGER NOT NULL, seen INTEGER NOT NULL) WITHOUT ROWID;
            PRAGMA user_version = 2;
            """);
    }

    public void Dispose()
    {
        lock (_gate) _writer.Dispose();
        SqliteConnection.ClearPool(new SqliteConnection(_connection));
    }

    // ------------------------------------------------------------------------------------------------ small helpers

    private static SqliteCommand Command(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static int Execute(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        using var command = Command(connection, sql, values);
        return command.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        using var command = Command(connection, sql, values);
        return command.ExecuteScalar() is { } value and not DBNull ? value : null;
    }

    private static List<T> List<T>(SqliteConnection connection, Func<SqliteDataReader, T> read, string sql, params (string Name, object? Value)[] values)
    {
        using var command = Command(connection, sql, values);
        using var reader = command.ExecuteReader();
        var found = new List<T>();
        while (reader.Read()) found.Add(read(reader));
        return found;
    }

    /// <summary>Reading waits for nobody who writes.</summary>
    private T Read<T>(Func<SqliteConnection, T> work)
    {
        using var connection = Open();
        return work(connection);
    }

    /// <summary>All of it or nothing.</summary>
    private T Write<T>(Func<SqliteConnection, T> work)
    {
        lock (_gate)
        {
            using var transaction = _writer.BeginTransaction();
            var result = work(_writer);
            transaction.Commit();
            return result;
        }
    }

    private void Write(Action<SqliteConnection> work) => Write<object?>(connection =>
    {
        work(connection);
        return null;
    });

    private static string In(IEnumerable<long> numbers) => "(" + string.Join(",", numbers.Select(number => number.ToString(CultureInfo.InvariantCulture))) + ")";

    // ------------------------------------------------------------------------------------------------ small facts

    public string? Meta(string key) => Read(connection => (string?)Scalar(connection, "SELECT value FROM meta WHERE key = $k", ("$k", key)));

    public void SetMeta(string key, string? value) => Write(connection => value is null
        ? Execute(connection, "DELETE FROM meta WHERE key = $k", ("$k", key))
        : Execute(connection, "INSERT INTO meta (key, value) VALUES ($k, $v) ON CONFLICT (key) DO UPDATE SET value = excluded.value", ("$k", key), ("$v", value)));

    // ------------------------------------------------------------------------------------------------ folders

    private const string FolderColumns = "f.id, f.account, f.remote, f.mailbox, f.mailboxName, f.name, f.path, f.kind, f.depth, f.sort, f.cursor, f.canEdit, f.canSelect";

    private static Folder FolderOf(SqliteDataReader row, int total = 0, int unread = 0) => new(row.GetInt64(0), row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4), row.GetString(5), row.GetString(6),
        (FolderKind)row.GetInt32(7), row.GetInt32(8), row.GetInt32(9), total, unread, row.GetString(10), row.GetBoolean(11), row.GetBoolean(12));

    /// <summary>The folders of an account, or of all, in the order of their source, with what lies in them.</summary>
    public IReadOnlyList<Folder> Folders(string? account = null) => Read(connection => List(connection, row => FolderOf(row, row.GetInt32(13), row.GetInt32(14)),
        $"""
        SELECT {FolderColumns}, (SELECT COUNT(*) FROM message m WHERE m.folder = f.id), (SELECT COUNT(*) FROM message m WHERE m.folder = f.id AND m.isRead = 0)
        FROM folder f WHERE $a IS NULL OR f.account = $a ORDER BY f.account, f.sort
        """, ("$a", account)));

    public Folder? Folder(long id) => Read(connection => List(connection, row => FolderOf(row), $"SELECT {FolderColumns} FROM folder f WHERE f.id = $i", ("$i", id)).FirstOrDefault());

    /// <summary>Takes over what the source has: new folders come, the ones it no longer has go with their messages.</summary>
    /// <returns>True when something is different.</returns>
    public bool SetFolders(string account, IReadOnlyList<FolderNews> news) => Write(connection =>
    {
        var changed = 0;
        for (var i = 0; i < news.Count; i++)
        {
            var one = news[i];
            changed += Execute(connection, """
                INSERT INTO folder (account, remote, mailbox, mailboxName, name, path, kind, depth, sort, canEdit, canSelect) VALUES ($a, $r, $m, $mn, $n, $p, $k, $d, $s, $e, $c)
                ON CONFLICT (account, remote) DO UPDATE SET mailbox = excluded.mailbox, mailboxName = excluded.mailboxName, name = excluded.name, path = excluded.path, kind = excluded.kind, depth = excluded.depth,
                    sort = excluded.sort, canEdit = excluded.canEdit, canSelect = excluded.canSelect
                WHERE (mailbox, mailboxName, name, path, kind, depth, sort, canEdit, canSelect) IS NOT (excluded.mailbox, excluded.mailboxName, excluded.name, excluded.path, excluded.kind, excluded.depth, excluded.sort, excluded.canEdit, excluded.canSelect)
                """, ("$a", account), ("$r", one.Remote), ("$m", one.Mailbox), ("$mn", one.MailboxName), ("$n", one.Name), ("$p", one.Path), ("$k", (int)one.Kind), ("$d", one.Depth), ("$s", i), ("$e", one.CanEdit), ("$c", one.CanSelect));
        }
        var kept = news.Select(one => one.Remote).ToHashSet(StringComparer.Ordinal);
        foreach (var (id, _) in List(connection, row => (row.GetInt64(0), row.GetString(1)), "SELECT id, remote FROM folder WHERE account = $a", ("$a", account)).Where(row => !kept.Contains(row.Item2)))
        {
            Forget(connection, "folder = " + id.ToString(CultureInfo.InvariantCulture));
            changed += Execute(connection, "DELETE FROM folder WHERE id = $i", ("$i", id));
        }
        return changed > 0;
    });

    public void SetCursor(long folder, string cursor) => Write(connection => Execute(connection, "UPDATE folder SET cursor = $c WHERE id = $i", ("$c", cursor), ("$i", folder)));

    /// <summary>Forgets what is known of a folder, so that it is read anew.</summary>
    public void ResetFolder(long folder) => Write(connection =>
    {
        Forget(connection, "folder = " + folder.ToString(CultureInfo.InvariantCulture));
        Execute(connection, "UPDATE folder SET cursor = '' WHERE id = $i", ("$i", folder));
    });

    /// <summary>The next round asks for everything in these folders again; what is here stays until then.</summary>
    public void Recheck(string account, params string[] remotes) => Write(connection =>
    {
        foreach (var remote in remotes) Execute(connection, "UPDATE folder SET cursor = '' WHERE account = $a AND remote = $r", ("$a", account), ("$r", remote));
    });

    /// <summary>The next round asks for everything of an account again and writes down that it did; what is here stays, with its texts.</summary>
    public void RecheckOnce(string account, string key) => Write(connection =>
    {
        Execute(connection, "UPDATE folder SET cursor = '' WHERE account = $a", ("$a", account));
        Execute(connection, "INSERT OR REPLACE INTO meta (key, value) VALUES ($k, '1')", ("$k", key));
    });

    /// <summary>Everything of an account that came from its source, and what waited for it.</summary>
    public void DropAccount(string account) => Write(connection =>
    {
        foreach (var id in List(connection, row => row.GetInt64(0), "SELECT id FROM folder WHERE account = $a", ("$a", account))) Forget(connection, "folder = " + id.ToString(CultureInfo.InvariantCulture));
        Execute(connection, "DELETE FROM folder WHERE account = $a", ("$a", account));
        Execute(connection, "DELETE FROM operation WHERE account = $a", ("$a", account));
    });

    // ------------------------------------------------------------------------------------------------ contacts

    /// <summary>People whose name or address has the text in it, the ones written to most first.</summary>
    public IReadOnlyList<Person> Contacts(string text, int count = 8) => Read(connection => List(connection, row => new Person(row.GetString(1), row.GetString(0)),
        "SELECT address, name FROM contact WHERE has(address, $t) OR has(name, $t) ORDER BY written DESC, seen DESC LIMIT $c", ("$t", text.Trim()), ("$c", count)));

    public void Remember(IEnumerable<Person> people, bool isWrittenTo) => Write(connection =>
    {
        foreach (var person in people) Remember(connection, person.Name, person.Address, isWrittenTo ? 1 : 0, _time.GetUtcNow().ToUnixTimeMilliseconds());
    });

    private static void Remember(SqliteConnection connection, string name, string address, int written, long seen)
    {
        if (address.Length < 3 || !address.Contains('@') || address.Contains("noreply", StringComparison.OrdinalIgnoreCase) || address.Contains("no-reply", StringComparison.OrdinalIgnoreCase)) return;
        Execute(connection, """
            INSERT INTO contact (address, name, written, seen) VALUES ($a, $n, $w, $s)
            ON CONFLICT (address) DO UPDATE SET name = CASE WHEN excluded.name <> '' AND excluded.seen >= seen THEN excluded.name ELSE name END, written = written + excluded.written, seen = MAX(seen, excluded.seen)
            """, ("$a", address.ToLowerInvariant()), ("$n", name), ("$w", written), ("$s", seen));
    }
}
