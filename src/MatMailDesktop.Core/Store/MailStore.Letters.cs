using System.Text.Json;
using MatMailDesktop.Core.Models;
using Microsoft.Data.Sqlite;

namespace MatMailDesktop.Core.Store;

/// <summary>A record of a collection of MatCloud as it lies here.</summary>
public sealed record StoredRecord(string Collection, string Key, string Data, DateTimeOffset UpdatedAt, bool IsDirty, bool IsDeleted);

public sealed partial class MailStore
{
    // ------------------------------------------------------------------------------------------------ letters

    public Letter? Letter(string clientId) => Read(connection => List(connection, row => RecordJson.Read<Letter>(row.GetString(0)), "SELECT data FROM letter WHERE id = $i", ("$i", clientId)).FirstOrDefault());

    public IReadOnlyList<Letter> Letters(string? account = null) => Read(connection => List(connection, row => RecordJson.Read<Letter>(row.GetString(0))!, "SELECT data FROM letter WHERE $a IS NULL OR account = $a ORDER BY updated", ("$a", account)));

    public void Save(Letter letter) => Write(connection => Execute(connection, """
        INSERT INTO letter (id, account, state, updated, data) VALUES ($i, $a, $s, $u, $d)
        ON CONFLICT (id) DO UPDATE SET account = excluded.account, state = excluded.state, updated = excluded.updated, data = excluded.data
        """, ("$i", letter.ClientId), ("$a", letter.Account), ("$s", (int)letter.State), ("$u", letter.UpdatedAt.ToUnixTimeMilliseconds()), ("$d", RecordJson.Write(letter))));

    /// <summary>Changes a letter only as long as it is in one of these states: the window and the runner both work on it.</summary>
    public Letter? Change(string clientId, Func<Letter, Letter> change, params LetterState[] from) => Write(connection =>
    {
        var letter = List(connection, row => RecordJson.Read<Letter>(row.GetString(0)), "SELECT data FROM letter WHERE id = $i", ("$i", clientId)).FirstOrDefault();
        if (letter is null || (from.Length > 0 && !from.Contains(letter.State))) return null;
        letter = change(letter);
        Execute(connection, "UPDATE letter SET account = $a, state = $s, updated = $u, data = $d WHERE id = $i", ("$i", clientId), ("$a", letter.Account), ("$s", (int)letter.State), ("$u", letter.UpdatedAt.ToUnixTimeMilliseconds()), ("$d", RecordJson.Write(letter)));
        return letter;
    });

    public void DropLetter(string clientId)
    {
        Write(connection => Execute(connection, "DELETE FROM letter WHERE id = $i", ("$i", clientId)));
        try { Directory.Delete(LetterFolder(clientId), recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private string LetterFolder(string clientId) => Path.Combine(_paths.LettersFolder, clientId);
    public string FileOf(Letter letter, LetterFile file) => Path.Combine(LetterFolder(letter.ClientId), file.Id);

    public async Task<LetterFile> AddFileAsync(string clientId, string name, string type, Stream content, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(LetterFolder(clientId));
        var id = RecordJson.NewId();
        await using var target = File.Create(Path.Combine(LetterFolder(clientId), id));
        await content.CopyToAsync(target, cancellationToken);
        return new LetterFile(id, name, type, target.Length);
    }

    public void DropFile(string clientId, LetterFile file)
    {
        try { File.Delete(Path.Combine(LetterFolder(clientId), file.Id)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A letter written on after a try gets a new name, and its files go with it.</summary>
    public void MoveFiles(string from, string to)
    {
        if (!Directory.Exists(LetterFolder(from))) return;
        File.Delete(BuiltFile(from));
        Directory.Move(LetterFolder(from), LetterFolder(to));
    }

    /// <summary>Straight at the provider a message is built once and kept as bytes: every try sends the same.</summary>
    private string BuiltFile(string clientId) => Path.Combine(LetterFolder(clientId), "message.eml");
    public byte[]? Built(string clientId) => File.Exists(BuiltFile(clientId)) ? File.ReadAllBytes(BuiltFile(clientId)) : null;

    public void KeepBuilt(string clientId, byte[] message)
    {
        Directory.CreateDirectory(LetterFolder(clientId));
        using (var stream = new FileStream(BuiltFile(clientId) + ".new", FileMode.Create, FileAccess.Write))
        {
            stream.Write(message);
            stream.Flush(flushToDisk: true);
        }
        File.Move(BuiltFile(clientId) + ".new", BuiltFile(clientId), overwrite: true);
    }

    // ------------------------------------------------------------------------------------------------ records

    private static StoredRecord RecordOf(SqliteDataReader row) => new(row.GetString(0), row.GetString(1), row.GetString(2), DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(3)), row.GetBoolean(4), row.GetBoolean(5));
    private const string RecordColumns = "collection, key, data, updated, isDirty, isDeleted";

    public static string CollectionOf<T>() where T : CloudRecord => typeof(T) == typeof(MailAccount) ? "accounts" : typeof(T) == typeof(Signature) ? "signatures" : typeof(T) == typeof(Template) ? "templates" : "views";

    public IReadOnlyList<T> Records<T>() where T : CloudRecord => Read(connection =>
        (IReadOnlyList<T>)[.. List(connection, row => RecordJson.Read<T>(row.GetString(0)), "SELECT data FROM record WHERE collection = $c AND isDeleted = 0 ORDER BY key", ("$c", CollectionOf<T>())).OfType<T>()]);

    /// <summary>What the person has changed: with the time of now, and MatCloud hears of it.</summary>
    public TRecord Save<TRecord>(TRecord record) where TRecord : CloudRecord
    {
        if (record.IsNewer) throw new InvalidOperationException(T("Das hat eine neuere Version von MatMail geschrieben. Aktualisiere MatMail.", "A newer version of MatMail has written this. Update MatMail."));
        record = record with { UpdatedAt = Now };
        Put(new StoredRecord(CollectionOf<TRecord>(), record.Id, RecordJson.Write(record), record.UpdatedAt, IsDirty: true, IsDeleted: false));
        return record;
    }

    public void Delete<T>(string id) where T : CloudRecord => Put(new StoredRecord(CollectionOf<T>(), id, "", Now, IsDirty: true, IsDeleted: true));

    /// <summary>In whole milliseconds, as it is stored.</summary>
    private DateTime Now => DateTimeOffset.FromUnixTimeMilliseconds(_time.GetUtcNow().ToUnixTimeMilliseconds()).UtcDateTime;

    public void Put(StoredRecord record) => Write(connection => Put(connection, record));

    private static void Put(SqliteConnection connection, StoredRecord record) => Execute(connection, $"""
        INSERT INTO record ({RecordColumns}) VALUES ($c, $k, $d, $u, $y, $x)
        ON CONFLICT (collection, key) DO UPDATE SET data = excluded.data, updated = excluded.updated, isDirty = excluded.isDirty, isDeleted = excluded.isDeleted
        """, ("$c", record.Collection), ("$k", record.Key), ("$d", record.Data), ("$u", record.UpdatedAt.ToUnixTimeMilliseconds()), ("$y", record.IsDirty), ("$x", record.IsDeleted));

    /// <summary>What came from the cloud; a later change of this computer stays and goes up afterwards.</summary>
    public bool Take(StoredRecord news) => Write(connection =>
    {
        var known = List(connection, RecordOf, $"SELECT {RecordColumns} FROM record WHERE collection = $c AND key = $k", ("$c", news.Collection), ("$k", news.Key)).FirstOrDefault();
        if (known is { IsDirty: true } && known.UpdatedAt > news.UpdatedAt) return false;
        if (known is not null && known.IsDeleted == news.IsDeleted && known.Data == news.Data) { if (known.IsDirty) Put(connection, news); return false; }
        Put(connection, news);
        return true;
    });

    public IReadOnlyList<StoredRecord> DirtyRecords() => Read(connection => List(connection, RecordOf, $"SELECT {RecordColumns} FROM record WHERE isDirty = 1"));

    /// <summary>The cloud has it, unless the person changed it again meanwhile.</summary>
    public void Sent(StoredRecord record) => Write(connection =>
        Execute(connection, "UPDATE record SET isDirty = 0 WHERE collection = $c AND key = $k AND updated = $u", ("$c", record.Collection), ("$k", record.Key), ("$u", record.UpdatedAt.ToUnixTimeMilliseconds())));

    /// <summary>Another MatCloud: it has to hear of everything here.</summary>
    public void MarkAllDirty() => Write(connection => Execute(connection, "UPDATE record SET isDirty = 1 WHERE isDeleted = 0"));
}
