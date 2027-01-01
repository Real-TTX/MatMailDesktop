using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Store;
using MatMailDesktop.Core.Writing;

namespace MatMailDesktop.Core.Sources;

/// <summary>"On this device": a folder with one .eml file per message (docs/FORMAT.md, section 1). A message is called by its path in the archive here; the index in the store is only a cache.</summary>
public sealed partial class ArchiveSource(MailStore store, MailAccount account) : MailSource(store, account)
{
    private const string Head = "matmail-archive.json", Own = ".matmail";
    /// <summary>How the trash is called among the folders.</summary>
    public const string Trash = ".matmail/trash";
    private readonly string _root = Path.GetFullPath(account.Place!);
    private FileSystemWatcher? _watcher;
    private TaskCompletionSource _heard = new();

    private sealed record ArchiveHead(string Format, int FormatVersion, string Id, string Name, DateTime CreatedAt);

    private sealed record State
    {
        public int FormatVersion { get; init; } = 1;
        public bool IsRead { get; init; } = true;
        public bool IsStarred { get; init; }
        public DateTime UpdatedAt { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public string? TrashedFrom { get; init; }
        [System.Text.Json.Serialization.JsonExtensionData] public Dictionary<string, System.Text.Json.JsonElement>? More { get; init; }
    }

    /// <summary>What the index knows of a file: as long as size and time are the same, it is not read again.</summary>
    private sealed record Known(long Size, long Time, string Sha);

    public override bool CanSend => false;
    private string Full(string relative) => relative.Length == 0 ? _root : Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>Makes a folder an archive, or opens the one that is there.</summary>
    /// <returns>Its id and its name.</returns>
    public static (string Id, string Name) Open(string folder, string name)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, Head);
            if (File.Exists(file))
            {
                var head = RecordJson.Read<ArchiveHead>(File.ReadAllText(file));
                if (head is not { Format: "matmail-archive" }) throw new SourceException(Trouble.Refused, T("Die Datei matmail-archive.json in diesem Ordner ist beschädigt.", "The file matmail-archive.json in this folder is damaged."));
                if (head.FormatVersion > 1) throw new SourceException(Trouble.Refused, T("Dieses Archiv braucht eine neuere Version von MatMail.", "This archive needs a newer version of MatMail."));
                return (head.Id, head.Name);
            }
            var made = new ArchiveHead("matmail-archive", 1, RecordJson.NewId(), name, DateTime.UtcNow);
            WriteFile(file, Encoding.UTF8.GetBytes(RecordJson.Write(made)));
            return (made.Id, made.Name);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { throw Unreachable(exception); }
    }

    private static SourceException Unreachable(Exception inner) => new(Trouble.Away, T("Der Ordner des Archivs ist nicht erreichbar.", "The folder of the archive cannot be reached."), inner);

    public override async Task PullAsync(Func<Task> between, CancellationToken cancellationToken)
    {
        try
        {
            _watcher?.Dispose();
            _watcher = null;
            // A drive that is not there must not look like an archive without messages.
            if (!File.Exists(Path.Combine(_root, Head))) throw new DirectoryNotFoundException(_root);
            Listen();
            var found = new List<FolderNews> { new("", Account.Name, Account.Name, FolderKind.Archive) };
            Walk(_root, "", 1, found);
            found.Add(new FolderNews(Trash, "Trash", Trash, FolderKind.Trash));
            Store.SetFolders(Account.Id, found);
            await between();
            var states = States();
            foreach (var folder in Store.Folders(Account.Id))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await PullAsync(folder, states, between, cancellationToken);
                await between();
            }
            if (!KnowsNames) Store.SetMeta(NamesKey, "1");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { throw Unreachable(exception); }
    }

    private static void Walk(string path, string relative, int depth, List<FolderNews> found)
    {
        foreach (var folder in new DirectoryInfo(path).EnumerateDirectories().Where(one => !one.Name.StartsWith('.') && !one.Attributes.HasFlag(FileAttributes.ReparsePoint)).OrderBy(one => one.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var name = relative.Length == 0 ? folder.Name : relative + "/" + folder.Name;
            found.Add(new FolderNews(name, folder.Name, name, FolderKind.Custom, depth));
            Walk(folder.FullName, name, depth + 1, found);
        }
    }

    private async Task PullAsync(Folder folder, Dictionary<string, State> states, Func<Task> between, CancellationToken cancellationToken)
    {
        var known = RecordJson.Read<Dictionary<string, Known>>(folder.Cursor) ?? [];
        var now = new Dictionary<string, Known>();
        var fresh = new List<MessageNews>();
        var place = new DirectoryInfo(Full(folder.Remote));
        var prefix = folder.Remote.Length == 0 ? "" : folder.Remote + "/";
        if (place.Exists)
            foreach (var file in place.EnumerateFiles("*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (file.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1)) { file.Delete(); continue; }
                if (!file.Extension.Equals(".eml", StringComparison.OrdinalIgnoreCase)) continue;
                var time = file.LastWriteTimeUtc.Ticks;
                if (KnowsNames && known.TryGetValue(file.Name, out var before) && before.Size == file.Length && before.Time == time) { now[file.Name] = before; continue; }
                byte[] raw;
                // Another program is still writing it: the next look finds it.
                try { raw = await File.ReadAllBytesAsync(file.FullName, cancellationToken); }
                catch (IOException) { continue; }
                var sha = Convert.ToHexStringLower(SHA256.HashData(raw));
                now[file.Name] = new Known(file.Length, time, sha);
                try
                {
                    var state = states.GetValueOrDefault(sha) ?? new State();
                    var message = MimeText.Load(raw);
                    var news = MimeText.News(message, prefix + file.Name, raw.Length, file.LastWriteTimeUtc) with { IsRead = state.IsRead, IsStarred = state.IsStarred };
                    fresh.Add(news);
                    if (Store.Put(folder.Id, [news]) is [var id]) Store.Keep(id, null, MimeText.PlainText(message));
                }
                catch (FormatException) { } // no message at all, only the name of one
                if (fresh.Count % 100 == 99) await between();
            }
        Store.PutMarks(Account.Id, now.Select(one => (One: one, State: states.GetValueOrDefault(one.Value.Sha) ?? new State())).Select(one => (prefix + one.One.Key, one.State.IsRead, one.State.IsStarred, false, false)));
        Store.KeepOnly(folder.Id, now.Keys.Select(name => prefix + name).ToHashSet(StringComparer.Ordinal));
        if (fresh.Count > 0 || now.Count != known.Count) Store.SetCursor(folder.Id, RecordJson.Write(now));
    }

    /// <summary>Listens to the folder from before it is read: what comes while it is read, or right after, is heard as well.</summary>
    private void Listen()
    {
        var heard = _heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _watcher = new FileSystemWatcher(_root) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite };
            void Hear(object sender, FileSystemEventArgs e) { if (!e.FullPath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) heard.TrySetResult(); }
            _watcher.Created += Hear;
            _watcher.Changed += Hear;
            _watcher.Deleted += Hear;
            _watcher.Renamed += Hear;
            _watcher.Error += (_, _) => heard.TrySetResult();
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException) { }
    }

    /// <summary>Returns when something in the folder has changed since it was read; on a NAS nobody tells, so now and then as well.</summary>
    public override async Task WaitAsync(CancellationToken cancellationToken)
    {
        await Task.WhenAny(_heard.Task, Task.Delay(TimeSpan.FromMinutes(5), cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();
        await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
    }

    public override ValueTask DisposeAsync()
    {
        _watcher?.Dispose();
        return base.DisposeAsync();
    }

    public override async Task<byte[]> FetchAsync(Message message, CancellationToken cancellationToken)
    {
        try { return await File.ReadAllBytesAsync(Full(message.Remote), cancellationToken); }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { throw new SourceException(Trouble.Missing, T("Die Datei gibt es nicht mehr.", "The file does not exist any more."), exception); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { throw Unreachable(exception); }
    }

    // ------------------------------------------------------------------------------------------------ state

    private string StateFile(string sha) => Path.Combine(_root, Own, "state", sha[..2], sha + ".json");

    private Dictionary<string, State> States()
    {
        var all = new Dictionary<string, State>();
        var place = Path.Combine(_root, Own, "state");
        if (Directory.Exists(place))
            foreach (var file in Directory.EnumerateFiles(place, "*.json", SearchOption.AllDirectories))
                if (ReadState(file) is { } state) all[Path.GetFileNameWithoutExtension(file)] = state;
        return all;
    }

    private static State? ReadState(string file)
    {
        try { return File.Exists(file) ? RecordJson.Read<State>(File.ReadAllText(file)) : null; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    private void ChangeState(string sha, Func<State, State> change)
    {
        var before = ReadState(StateFile(sha));
        if (before is { FormatVersion: > 1 }) return;
        var state = change(before ?? new State()) with { UpdatedAt = DateTime.UtcNow };
        Directory.CreateDirectory(Path.GetDirectoryName(StateFile(sha))!);
        WriteFile(StateFile(sha), Encoding.UTF8.GetBytes(RecordJson.Write(state)));
    }

    private static string ShaOf(string file) { using var stream = File.OpenRead(file); return Convert.ToHexStringLower(SHA256.HashData(stream)); }

    /// <summary>Beside its place, to the disk, and then to its name: nobody ever reads half of it.</summary>
    private static void WriteFile(string file, byte[] content)
    {
        using (var stream = new FileStream(file + ".tmp", FileMode.Create, FileAccess.Write))
        {
            stream.Write(content);
            stream.Flush(flushToDisk: true);
        }
        File.Move(file + ".tmp", file, overwrite: true);
    }

    // ------------------------------------------------------------------------------------------------ filing, moving, deleting

    /// <summary>Files a message in a folder of the archive and reads it back. Only when this has returned may it go elsewhere.</summary>
    public static void Add(string root, string folder, byte[] raw, bool isRead, bool isStarred, DateTimeOffset now)
    {
        try
        {
            var archive = new ArchiveSource(null!, new MailAccount { Kind = AccountKinds.Archive, Place = root });
            var sha = Convert.ToHexStringLower(SHA256.HashData(raw));
            var place = archive.Full(folder);
            Directory.CreateDirectory(place);
            // In the folder already: it is not written again.
            var isThere = Directory.EnumerateFiles(place, "*.eml").Any(file => new FileInfo(file).Length == raw.Length && ShaOf(file) == sha);
            if (!isThere)
            {
                var file = archive.Free(place, NameFor(MimeText.Load(raw), sha, now));
                WriteFile(file, raw);
                if (ShaOf(file) != sha) throw new IOException("The file is not what was written.");
            }
            if (!isRead || isStarred || File.Exists(archive.StateFile(sha))) archive.ChangeState(sha, state => state with { IsRead = isRead, IsStarred = isStarred, TrashedFrom = null });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { throw Unreachable(exception); }
    }

    internal static string NameFor(MimeKit.MimeMessage message, string sha, DateTimeOffset now)
    {
        var date = message.Headers.Contains(MimeKit.HeaderId.Date) && message.Date.Year > 1900 ? message.Date : now;
        var subject = SafeName(message.Subject ?? "");
        if (subject.Length > 80) subject = subject[..(char.IsHighSurrogate(subject[79]) ? 79 : 80)].TrimEnd(' ', '.');
        return $"{date.UtcDateTime.ToString("yyyy-MM-dd HHmmss", CultureInfo.InvariantCulture)} {(subject.Length == 0 ? "Ohne Betreff" : subject)} {sha[..8]}.eml";
    }

    /// <summary>A name every system takes.</summary>
    internal static string SafeName(string name)
    {
        var text = Blanks().Replace(Forbidden().Replace(name.Normalize(NormalizationForm.FormC), "_"), " ").Trim(' ', '.');
        return Reserved().IsMatch(text) ? text + "_" : text;
    }

    private string Free(string folder, string name)
    {
        var file = Path.Combine(folder, name);
        for (var i = 2; File.Exists(file); i++) file = Path.Combine(folder, Path.GetFileNameWithoutExtension(name) + $" ({i}).eml");
        return file;
    }

    public override Task ApplyAsync(Operation operation, CancellationToken cancellationToken)
    {
        try { Apply(operation); }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException && File.Exists(Path.Combine(_root, Head))) { throw new SourceException(Trouble.Missing, T("Die Datei gibt es nicht mehr.", "The file does not exist any more."), exception); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { throw Unreachable(exception); }
        return Task.CompletedTask;
    }

    private void Apply(Operation operation)
    {
        var messages = Store.NamesOf(operation).Where(one => File.Exists(Full(one.Remote)));
        switch (operation.Kind)
        {
            case OperationKind.Read or OperationKind.Unread:
                foreach (var (_, name) in messages) ChangeState(ShaOf(Full(name)), state => state with { IsRead = operation.Kind == OperationKind.Read });
                break;
            case OperationKind.Star or OperationKind.Unstar:
                foreach (var (_, name) in messages) ChangeState(ShaOf(Full(name)), state => state with { IsStarred = operation.Kind == OperationKind.Star });
                break;
            case OperationKind.Move or OperationKind.Delete:
                var isTrash = operation.Target == Trash;
                Directory.CreateDirectory(Full(operation.Target));
                foreach (var (id, name) in messages)
                {
                    var from = name.Contains('/') ? name[..name.LastIndexOf('/')] : "";
                    if (from == operation.Target) continue;
                    var (file, sha) = (Free(Full(operation.Target), Path.GetFileName(Full(name))), ShaOf(Full(name)));
                    File.Move(Full(name), file);
                    if (isTrash || ReadState(StateFile(sha))?.TrashedFrom is not null) ChangeState(sha, state => state with { TrashedFrom = isTrash ? from : null });
                    Store.Rename(id, (operation.Target.Length == 0 ? "" : operation.Target + "/") + Path.GetFileName(file));
                }
                break;
            case OperationKind.Erase:
                foreach (var name in operation.Messages.Where(name => File.Exists(Full(name)))) Remove(Full(name));
                break;
            case OperationKind.EmptyFolder when operation.Folder == Trash:
                if (Directory.Exists(Full(Trash))) foreach (var file in Directory.EnumerateFiles(Full(Trash), "*.eml").ToList()) Remove(file);
                break;
            case OperationKind.MakeFolder:
                Directory.CreateDirectory(Path.Combine(Full(operation.Folder), SafeName(operation.Name)));
                break;
            case OperationKind.RenameFolder:
                var renamed = Path.Combine(Path.GetDirectoryName(Full(operation.Folder))!, SafeName(operation.Name));
                if (Directory.Exists(renamed) && !renamed.Equals(Full(operation.Folder), StringComparison.OrdinalIgnoreCase)) throw new SourceException(Trouble.Refused, T("Den Ordner gibt es schon.", "The folder exists already."));
                Directory.Move(Full(operation.Folder), renamed);
                break;
            case OperationKind.DeleteFolder:
                // Never with something in it that MatMail does not show.
                if (Directory.EnumerateFileSystemEntries(Full(operation.Folder)).Any()) throw new SourceException(Trouble.Refused, T("Der Ordner ist nicht leer.", "The folder is not empty."));
                Directory.Delete(Full(operation.Folder));
                break;
        }
    }

    /// <summary>The state goes with the last file of a message.</summary>
    private void Remove(string file)
    {
        var sha = ShaOf(file);
        File.Delete(file);
        var isElsewhere = Store.Folders(Account.Id).Any(folder => RecordJson.Read<Dictionary<string, Known>>(folder.Cursor)?.Any(one => one.Value.Sha == sha && File.Exists(Path.Combine(Full(folder.Remote), one.Key))) == true);
        if (!isElsewhere) File.Delete(StateFile(sha));
    }

    [GeneratedRegex(@"[/\\:*?""<>|\p{Cc}]")] private static partial Regex Forbidden();
    [GeneratedRegex(@"\s+")] private static partial Regex Blanks();
    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$", RegexOptions.IgnoreCase)] private static partial Regex Reserved();
}
