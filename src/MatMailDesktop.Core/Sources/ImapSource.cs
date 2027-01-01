using System.Globalization;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Search;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Store;
using MatMailDesktop.Core.Writing;
using MimeKit;
using MailStore = MatMailDesktop.Core.Store.MailStore;

namespace MatMailDesktop.Core.Sources;

/// <summary>
/// A mailbox straight at its provider. One line follows the mailbox (and waits in it for new mail), a second one fetches what the person opens and files what was sent, so nobody waits for a long round.
/// A message is called "uidvalidity:uid:folder" here.
/// </summary>
public sealed class ImapSource(MailStore store, MailAccount account, ImapSecret secret) : MailSource(store, account)
{
    private const int Piece = 200;
    private const MessageSummaryItems Lines = MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags | MessageSummaryItems.Size | MessageSummaryItems.BodyStructure | MessageSummaryItems.References
        | MessageSummaryItems.PreviewText | MessageSummaryItems.InternalDate;
    private readonly SemaphoreSlim _second = new(1);
    private ImapClient? _line, _helper;

    /// <param name="Next">The first number that was never looked at.</param>
    /// <param name="Low">The first time: down to here the old messages are loaded; 0 = all.</param>
    private sealed record Mark(uint Validity, uint Next, ulong Changes, int Count, int Unread, uint Low);

    public override IReadOnlyList<Sender> Senders { get; } = [new Sender(account.Id, account.Address, account.SenderName, account.Title, IsPrimary: true)];

    // ------------------------------------------------------------------------------------------------ lines and names

    private async Task<ImapClient> LineAsync(CancellationToken cancellationToken)
    {
        if (_line is { IsConnected: true, IsAuthenticated: true }) return _line;
        _line?.Dispose();
        return _line = await ImapLink.OpenAsync(Account.Imap!, secret, cancellationToken);
    }

    private async Task<T> SecondAsync<T>(Func<ImapClient, Task<T>> work, CancellationToken cancellationToken)
    {
        await _second.WaitAsync(cancellationToken);
        try
        {
            // The provider ends a line nobody uses; the first try finds out.
            for (var round = 0; ; round++)
            {
                try
                {
                    if (_helper is not { IsConnected: true, IsAuthenticated: true })
                    {
                        _helper?.Dispose();
                        _helper = await ImapLink.OpenAsync(Account.Imap!, secret, cancellationToken);
                    }
                    return await work(_helper);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    var trouble = ImapLink.Translate(exception);
                    if (trouble.Trouble == Trouble.Away || _helper is { IsConnected: false }) { _helper?.Dispose(); _helper = null; }
                    if (trouble.Trouble != Trouble.Away || round > 0) throw trouble;
                }
            }
        }
        finally { _second.Release(); }
    }

    private static string NameOf(uint validity, uint uid, string folder) => string.Create(CultureInfo.InvariantCulture, $"{validity}:{uid}:{folder}");

    private static (uint Validity, uint Uid, string Folder) Split(string remote)
    {
        var parts = remote.Split(':', 3);
        return parts.Length == 3 && uint.TryParse(parts[0], CultureInfo.InvariantCulture, out var validity) && uint.TryParse(parts[1], CultureInfo.InvariantCulture, out var uid)
            ? (validity, uid, parts[2]) : throw new SourceException(Trouble.Missing, T("Das gibt es nicht mehr.", "This does not exist any more."));
    }

    private static async Task<IMailFolder> OpenAsync(ImapClient client, string path, FolderAccess access, CancellationToken cancellationToken)
    {
        var folder = path.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? client.Inbox : await client.GetFolderAsync(path, cancellationToken);
        if (!folder.IsOpen || (access == FolderAccess.ReadWrite && folder.Access != FolderAccess.ReadWrite)) await folder.OpenAsync(access, cancellationToken);
        return folder;
    }

    // ------------------------------------------------------------------------------------------------ the mailbox, here

    public override async Task PullAsync(Func<Task> between, CancellationToken cancellationToken)
    {
        try
        {
            var client = await LineAsync(cancellationToken);
            var found = await FoldersAsync(client, cancellationToken);
            if (await MakeMissingAsync(client, found, cancellationToken)) found = await FoldersAsync(client, cancellationToken);
            Store.SetFolders(Account.Id, found);
            await between();
            foreach (var folder in Store.Folders(Account.Id).Where(folder => folder.CanSelect).OrderBy(folder => folder.Kind switch { FolderKind.Inbox => 0, FolderKind.Drafts or FolderKind.Sent => 1, FolderKind.Junk or FolderKind.Trash => 3, _ => 2 }))
            {
                try
                {
                    await PullAsync(client, folder, between, cancellationToken);
                    if (!KnowsNames) await FetchNamesAsync(client, folder, cancellationToken);
                }
                // One folder that is broken or not for us does not keep the others from coming.
                catch (Exception exception) when (exception is ImapCommandException or FolderNotFoundException) { }
                await between();
            }
            if (!KnowsNames) Store.SetMeta(NamesKey, "1");
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested) { throw ImapLink.Translate(exception); }
    }

    private bool _hasMade;
    /// <summary>What the inbox had when it was looked at once more: a server that counts in its own way does not keep us running.</summary>
    private (uint Next, int Count) _looked;

    /// <summary>A fresh mailbox often has an inbox only; without the others there is no place for what is sent, written, archived or deleted.</summary>
    private async Task<bool> MakeMissingAsync(ImapClient client, List<FolderNews> found, CancellationToken cancellationToken)
    {
        if (_hasMade) return false;
        _hasMade = true;
        var isMade = false;
        foreach (var (kind, name, special) in new[] { (FolderKind.Sent, "Sent", SpecialFolder.Sent), (FolderKind.Drafts, "Drafts", SpecialFolder.Drafts), (FolderKind.Trash, "Trash", SpecialFolder.Trash), (FolderKind.Archive, "Archive", SpecialFolder.Archive) })
        {
            if (found.Any(folder => folder.Kind == kind)) continue;
            try
            {
                var root = client.GetFolder(client.PersonalNamespaces[0]);
                var made = client.Capabilities.Contains(ImapCapability.CreateSpecialUse) ? await root.CreateAsync(name, special, cancellationToken) : await root.CreateAsync(name, true, cancellationToken);
                if (made is not null) await made.SubscribeAsync(cancellationToken);
                isMade = true;
            }
            // The server does not want it: what needs the folder says so.
            catch (ImapCommandException) { }
        }
        return isMade;
    }

    private async Task<List<FolderNews>> FoldersAsync(ImapClient client, CancellationToken cancellationToken)
    {
        var all = new List<IMailFolder> { client.Inbox };
        foreach (var space in client.PersonalNamespaces)
            foreach (var folder in await client.GetFoldersAsync(space, StatusItems.None, false, cancellationToken))
                if (folder.Exists && !folder.FullName.Equals(client.Inbox.FullName, StringComparison.OrdinalIgnoreCase)) all.Add(folder);
        // "All mail" and "Starred" of Google show every message a second time.
        all.RemoveAll(folder => folder.Attributes.HasFlag(FolderAttributes.All) || folder.Attributes.HasFlag(FolderAttributes.Flagged) || folder.Attributes.HasFlag(FolderAttributes.NonExistent));
        var kinds = new Dictionary<string, FolderKind>(StringComparer.Ordinal) { [client.Inbox.FullName] = FolderKind.Inbox };
        foreach (var (kind, chosen, attribute, names) in Special)
        {
            var one = chosen(Account.Folders) is { Length: > 0 } path ? all.FirstOrDefault(folder => folder.FullName == path) : null;
            one ??= all.FirstOrDefault(folder => folder.Attributes.HasFlag(attribute) && !kinds.ContainsKey(folder.FullName));
            one ??= names.Select(name => all.FirstOrDefault(folder => folder.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && !kinds.ContainsKey(folder.FullName) && Depth(folder) <= 1)).FirstOrDefault(folder => folder is not null);
            if (one is not null) kinds[one.FullName] = kind;
        }
        return [.. all.Select(folder => (Folder: folder, Kind: kinds.GetValueOrDefault(folder.FullName, FolderKind.Custom)))
            .OrderBy(one => one.Kind switch { FolderKind.Inbox => 0, FolderKind.Drafts => 1, FolderKind.Sent => 2, FolderKind.Archive => 3, FolderKind.Junk => 4, FolderKind.Trash => 5, _ => 6 }).ThenBy(one => PathOf(one.Folder), StringComparer.CurrentCultureIgnoreCase)
            .Select(one => new FolderNews(one.Folder.FullName, one.Folder.Name, PathOf(one.Folder), one.Kind, one.Kind == FolderKind.Custom ? Depth(one.Folder) : 0, CanSelect: !one.Folder.Attributes.HasFlag(FolderAttributes.NoSelect)))];
    }

    private static string PathOf(IMailFolder folder) => folder.DirectorySeparator is '\0' or '/' ? folder.FullName : folder.FullName.Replace(folder.DirectorySeparator, '/');

    /// <summary>Folders below the inbox (as some servers keep all of them) begin at the edge as well.</summary>
    private static int Depth(IMailFolder folder)
    {
        var parts = PathOf(folder).Split('/');
        return parts.Length - 1 - (parts.Length > 1 && parts[0].Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? 1 : 0);
    }

    private static readonly (FolderKind Kind, Func<FolderChoice?, string?> Chosen, FolderAttributes Attribute, string[] Names)[] Special =
    [
        (FolderKind.Sent, choice => choice?.Sent, FolderAttributes.Sent, ["Sent", "Gesendet", "Sent Items", "Sent Messages", "Gesendete Elemente", "Gesendete Objekte"]),
        (FolderKind.Drafts, choice => choice?.Drafts, FolderAttributes.Drafts, ["Drafts", "Entwürfe", "Entwurf"]),
        (FolderKind.Trash, choice => choice?.Trash, FolderAttributes.Trash, ["Trash", "Papierkorb", "Deleted Items", "Deleted Messages", "Gelöschte Elemente", "Gelöscht"]),
        (FolderKind.Junk, choice => choice?.Junk, FolderAttributes.Junk, ["Junk", "Spam", "Spamverdacht", "Junk-E-Mail", "Junk E-mail"]),
        (FolderKind.Archive, choice => choice?.Archive, FolderAttributes.Archive, ["Archive", "Archiv", "Archives"])
    ];

    private async Task PullAsync(ImapClient client, Folder here, Func<Task> between, CancellationToken cancellationToken)
    {
        var mark = RecordJson.Read<Mark>(here.Cursor);
        var hasChanges = client.Capabilities.Contains(ImapCapability.CondStore);
        var there = here.Remote.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? client.Inbox : await client.GetFolderAsync(here.Remote, cancellationToken);
        if (mark is { Low: 0 } && !there.IsOpen)
        {
            await there.StatusAsync(StatusItems.Count | StatusItems.Unread | StatusItems.UidNext | StatusItems.UidValidity | (hasChanges ? StatusItems.HighestModSeq : 0), cancellationToken);
            var isSame = there.UidValidity == mark.Validity && there.UidNext?.Id == mark.Next && there.Count == mark.Count && there.Unread == mark.Unread && here.Total == mark.Count;
            if (isSame && hasChanges && there.HighestModSeq == mark.Changes) return;
            // Without the numbers of changes a star set elsewhere is only seen by looking.
            if (isSame && !hasChanges && here.Kind != FolderKind.Inbox) return;
        }
        // Opened anew: numbers and counts are those of now.
        if (there.IsOpen) await there.CloseAsync(false, cancellationToken);
        await there.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        if (mark is not null && mark.Validity != there.UidValidity)
        {
            Store.ResetFolder(here.Id);
            mark = null;
        }
        var next = there.UidNext?.Id ?? 0;
        var changes = hasChanges ? there.HighestModSeq : 0;
        mark ??= new Mark(there.UidValidity, 0, changes, 0, 0, uint.MaxValue);

        // New ones.
        if (mark.Next > 0)
        {
            var fresh = next > 0 && next <= mark.Next ? [] : await there.SearchAsync(SearchQuery.Uids(new UniqueIdRange(new UniqueId(there.UidValidity, mark.Next), UniqueId.MaxValue)), cancellationToken);
            foreach (var some in fresh.Where(uid => uid.Id >= mark.Next).OrderByDescending(uid => uid.Id).Chunk(Piece)) await LoadAsync(there, here, some, cancellationToken);
            if (fresh.Count > 0) next = Math.Max(next, fresh.Max(uid => uid.Id) + 1);
        }
        else if (there.Count > 0 && next == 0) next = (await there.SearchAsync(SearchQuery.All, cancellationToken)).Max(uid => uid.Id) + 1;
        if (next == 0) next = 1;
        Store.SetCursor(here.Id, RecordJson.Write(mark = mark with { Next = next }));

        // The old ones, the newest first; an interrupted load goes on where it was.
        if (mark.Low > 0)
        {
            var old = (await there.SearchAsync(SearchQuery.All, cancellationToken)).Where(uid => uid.Id < mark.Low && uid.Id < next).OrderByDescending(uid => uid.Id).ToList();
            foreach (var some in old.Chunk(Piece))
            {
                await LoadAsync(there, here, some, cancellationToken);
                Store.SetCursor(here.Id, RecordJson.Write(mark = mark with { Low = some[^1].Id }));
                await between();
                // What the person did may have closed the folder or opened it for writing.
                if (!there.IsOpen) await there.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
            }
            mark = mark with { Low = 0 };
        }
        // Read, starred, answered.
        else if (here.Total > 0 && (!hasChanges || changes != mark.Changes))
        {
            var marks = hasChanges && mark.Changes > 0 ? await there.FetchAsync(0, -1, mark.Changes, MessageSummaryItems.UniqueId | MessageSummaryItems.Flags, cancellationToken)
                : there.Count == 0 ? [] : await there.FetchAsync(0, -1, MessageSummaryItems.UniqueId | MessageSummaryItems.Flags, cancellationToken);
            Store.PutMarks(Account.Id, marks.Select(one => (NameOf(there.UidValidity, one.UniqueId.Id, here.Remote), Has(one, MessageFlags.Seen), Has(one, MessageFlags.Flagged), Has(one, MessageFlags.Answered), IsForwarded(one))));
        }
        if (Store.CountKnown(here.Id) != there.Count)
            Store.KeepOnly(here.Id, (await there.SearchAsync(SearchQuery.All, cancellationToken)).Select(uid => NameOf(there.UidValidity, uid.Id, here.Remote)).ToHashSet(StringComparer.Ordinal));
        Store.SetCursor(here.Id, RecordJson.Write(mark with { Changes = changes, Count = there.Count, Unread = Store.Folders(Account.Id).FirstOrDefault(folder => folder.Id == here.Id)?.Unread ?? 0 }));
    }

    private static bool Has(IMessageSummary one, MessageFlags flag) => one.Flags?.HasFlag(flag) == true;
    private static bool IsForwarded(IMessageSummary one) => one.Keywords is { } words && (words.Contains("$Forwarded") || words.Contains("Forwarded"));

    private async Task LoadAsync(IMailFolder there, Folder here, IList<UniqueId> uids, CancellationToken cancellationToken)
    {
        if (uids.Count == 0) return;
        var lines = await there.FetchAsync(uids, Lines, cancellationToken);
        Store.Put(here.Id, [.. lines.OrderBy(line => line.UniqueId.Id).Select(line => News(there.UidValidity, here, line))]);
    }

    private static MessageNews News(uint validity, Folder here, IMessageSummary line)
    {
        var from = line.Envelope?.From.Mailboxes.FirstOrDefault();
        List<string> references = [.. line.References ?? []];
        if (line.Envelope?.InReplyTo is { Length: > 0 } parent && !references.Contains(parent)) references.Add(parent);
        return new MessageNews
        {
            Remote = NameOf(validity, line.UniqueId.Id, here.Remote), MessageId = line.Envelope?.MessageId ?? "", References = references, Subject = line.Envelope?.Subject ?? "", FromName = from?.Name ?? "", FromAddress = from?.Address ?? "",
            To = MimeText.Names((line.Envelope?.To.Mailboxes ?? []).Concat(line.Envelope?.Cc.Mailboxes ?? [])), Preview = (line.PreviewText ?? "").Trim(), Date = line.InternalDate ?? line.Envelope?.Date ?? DateTimeOffset.UnixEpoch, Size = line.Size ?? 0,
            IsRead = Has(line, MessageFlags.Seen), IsStarred = Has(line, MessageFlags.Flagged), IsAnswered = Has(line, MessageFlags.Answered), IsForwarded = IsForwarded(line), IsDraft = Has(line, MessageFlags.Draft) || here.Kind == FolderKind.Drafts,
            HasAttachments = line.Attachments.Any(), AttachmentNames = NamesOf(line)
        };
    }

    private static List<string> NamesOf(IMessageSummary line) => [.. line.Attachments.Select(part => part.FileName is { Length: > 0 } name ? name : part is BodyPartMessage { Envelope.Subject: { Length: > 0 } subject } ? subject + ".eml" : "").Where(name => name.Length > 0)];

    /// <summary>Mail from before MatMail knew the names of attachments: only their lines are asked for, once.</summary>
    private async Task FetchNamesAsync(ImapClient client, Folder here, CancellationToken cancellationToken)
    {
        var missing = Store.Nameless(here.Id);
        if (missing.Count == 0) return;
        var there = await OpenAsync(client, here.Remote, FolderAccess.ReadOnly, cancellationToken);
        foreach (var some in missing.Select(one => (one.Id, Name: Split(one.Remote))).Where(one => one.Name.Validity == there.UidValidity).Chunk(Piece))
        {
            var ids = some.ToDictionary(one => one.Name.Uid, one => one.Id);
            var lines = await there.FetchAsync([.. ids.Keys.Order().Select(uid => new UniqueId(there.UidValidity, uid))], MessageSummaryItems.UniqueId | MessageSummaryItems.BodyStructure, cancellationToken);
            Store.PutNames(lines.Where(line => ids.ContainsKey(line.UniqueId.Id)).Select(line => (ids[line.UniqueId.Id], (IEnumerable<string>)NamesOf(line))));
        }
    }

    public override async Task WaitAsync(CancellationToken cancellationToken)
    {
        try
        {
            var client = await LineAsync(cancellationToken);
            if (!client.Capabilities.Contains(ImapCapability.Idle))
            {
                await Task.Delay(TimeSpan.FromMinutes(2), cancellationToken);
                return;
            }
            var inbox = await OpenAsync(client, "INBOX", FolderAccess.ReadOnly, cancellationToken);
            // What came while the other folders were looked at is there already: nobody will tell of it any more.
            var mark = Store.Folders(Account.Id).FirstOrDefault(folder => folder.Kind == FolderKind.Inbox) is { } here ? RecordJson.Read<Mark>(here.Cursor) : null;
            var now = (inbox.UidNext?.Id ?? 0, inbox.Count);
            if (mark is not null && now != (mark.Next, mark.Count) && now != _looked)
            {
                _looked = now;
                return;
            }
            // Providers end a waiting line after half an hour, routers earlier. The other folders are looked at then, too.
            using var done = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            done.CancelAfter(TimeSpan.FromMinutes(5));
            void Hear(object? sender, EventArgs e) => done.CancelAfter(TimeSpan.FromMilliseconds(200));
            inbox.CountChanged += Hear;
            inbox.MessageFlagsChanged += Hear;
            inbox.MessageExpunged += Hear;
            try { await client.IdleAsync(done.Token, CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(6), CancellationToken.None); }
            finally
            {
                inbox.CountChanged -= Hear;
                inbox.MessageFlagsChanged -= Hear;
                inbox.MessageExpunged -= Hear;
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _line?.Dispose();
            _line = null;
            throw ImapLink.Translate(exception);
        }
    }

    public override Task<byte[]> FetchAsync(Message message, CancellationToken cancellationToken) => SecondAsync(async client =>
    {
        var (validity, uid, path) = Split(message.Remote);
        var folder = await OpenAsync(client, path, FolderAccess.ReadOnly, cancellationToken);
        if (folder.UidValidity != validity) throw new SourceException(Trouble.Missing, T("Das gibt es nicht mehr.", "This does not exist any more."));
        await using var stream = await folder.GetStreamAsync(new UniqueId(validity, uid), "", cancellationToken);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy, cancellationToken);
        return copy.Length == 0 ? throw new SourceException(Trouble.Missing, T("Das gibt es nicht mehr.", "This does not exist any more.")) : copy.ToArray();
    }, cancellationToken);

    // ------------------------------------------------------------------------------------------------ what the person does

    public override async Task ApplyAsync(Operation operation, CancellationToken cancellationToken)
    {
        try
        {
            var client = await LineAsync(cancellationToken);
            switch (operation.Kind)
            {
                case OperationKind.Read or OperationKind.Unread: await MarkAsync(client, operation, MessageFlags.Seen, operation.Kind == OperationKind.Read, cancellationToken); break;
                case OperationKind.Star or OperationKind.Unstar: await MarkAsync(client, operation, MessageFlags.Flagged, operation.Kind == OperationKind.Star, cancellationToken); break;
                case OperationKind.Answered: await MarkAsync(client, operation, MessageFlags.Answered, true, cancellationToken); break;
                case OperationKind.Move or OperationKind.Delete or OperationKind.Spam or OperationKind.NotSpam: await MoveAsync(client, operation, cancellationToken); break;
                case OperationKind.Erase: await EachFolderAsync(client, operation, (folder, some) => EraseAsync(client, folder, [.. some.Select(one => one.Uid)], cancellationToken), cancellationToken); break;
                case OperationKind.DropDraft:
                    var (validity, uid, path) = Split(operation.Target);
                    var drafts = await OpenAsync(client, path, FolderAccess.ReadWrite, cancellationToken);
                    if (drafts.UidValidity == validity) await EraseAsync(client, drafts, [new UniqueId(validity, uid)], cancellationToken);
                    break;
                case OperationKind.MakeFolder:
                    var parent = operation.Folder.Length > 0 ? await client.GetFolderAsync(operation.Folder, cancellationToken) : client.GetFolder(client.PersonalNamespaces[0]);
                    await parent.CreateAsync(operation.Name, true, cancellationToken);
                    break;
                case OperationKind.RenameFolder:
                    var renamed = await client.GetFolderAsync(operation.Folder, cancellationToken);
                    await renamed.RenameAsync(renamed.ParentFolder ?? client.GetFolder(client.PersonalNamespaces[0]), operation.Name, cancellationToken);
                    break;
                case OperationKind.DeleteFolder: await (await client.GetFolderAsync(operation.Folder, cancellationToken)).DeleteAsync(cancellationToken); break;
                case OperationKind.EmptyFolder:
                    var emptied = await OpenAsync(client, operation.Folder, FolderAccess.ReadWrite, cancellationToken);
                    await EraseAsync(client, emptied, await emptied.SearchAsync(SearchQuery.All, cancellationToken), cancellationToken);
                    break;
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested) { throw ImapLink.Translate(exception); }
    }

    private async Task EachFolderAsync(ImapClient client, Operation operation, Func<IMailFolder, List<(long Id, UniqueId Uid)>, Task> work, CancellationToken cancellationToken)
    {
        foreach (var some in Store.NamesOf(operation).Where(one => one.Remote.Length > 0).Select(one => (one.Id, Name: Split(one.Remote))).GroupBy(one => one.Name.Folder))
        {
            var folder = await OpenAsync(client, some.Key, FolderAccess.ReadWrite, cancellationToken);
            List<(long, UniqueId)> now = [.. some.Where(one => one.Name.Validity == folder.UidValidity).Select(one => (one.Id, new UniqueId(one.Name.Validity, one.Name.Uid)))];
            if (now.Count > 0) await work(folder, now);
        }
    }

    private Task MarkAsync(ImapClient client, Operation operation, MessageFlags flag, bool isOn, CancellationToken cancellationToken) => EachFolderAsync(client, operation,
        (folder, some) => folder.StoreAsync([.. some.Select(one => one.Uid)], new StoreFlagsRequest(isOn ? StoreAction.Add : StoreAction.Remove, flag) { Silent = true }, cancellationToken), cancellationToken);

    private Task MoveAsync(ImapClient client, Operation operation, CancellationToken cancellationToken) => EachFolderAsync(client, operation, async (folder, some) =>
    {
        // A second try after a lost answer: they are there already.
        if (folder.FullName == operation.Target) return;
        var target = await client.GetFolderAsync(operation.Target, cancellationToken);
        var names = await folder.MoveToAsync([.. some.Select(one => one.Uid)], target, cancellationToken);
        foreach (var (id, uid) in some)
        {
            // Without the new number (an old server) the line goes, and the next look at the target brings it again.
            if (names is not null && names.TryGetValue(uid, out var moved)) Store.Rename(id, NameOf(moved.Validity, moved.Id, operation.Target));
            else if (Store.Message(id) is { } gone && Split(gone.Remote).Uid == uid.Id) Store.Drop(Account.Id, [gone.Remote]);
        }
    }, cancellationToken);

    private static async Task EraseAsync(ImapClient client, IMailFolder folder, IList<UniqueId> uids, CancellationToken cancellationToken)
    {
        if (uids.Count == 0) return;
        await folder.StoreAsync(uids, new StoreFlagsRequest(StoreAction.Add, MessageFlags.Deleted) { Silent = true }, cancellationToken);
        if (client.Capabilities.Contains(ImapCapability.UidPlus)) await folder.ExpungeAsync(uids, cancellationToken);
        else await folder.ExpungeAsync(cancellationToken);
    }

    // ------------------------------------------------------------------------------------------------ sending

    /// <summary>Knows when the last byte is on its way: from then on a broken line says nothing.</summary>
    private sealed class Watch : ITransferProgress
    {
        public bool IsThrough { get; private set; }
        public void Report(long bytesTransferred, long totalSize) => IsThrough |= bytesTransferred >= totalSize;
        public void Report(long bytesTransferred) => IsThrough = true;
    }

    public override async Task<SendResult> SendAsync(Letter letter, CancellationToken cancellationToken)
    {
        var raw = Store.Built(letter.ClientId) ?? throw new InvalidOperationException("The letter was not built.");
        if (!letter.IsOut)
        {
            var message = MimeText.Load(raw);
            var watch = new Watch();
            using var smtp = await ImapLink.OpenSmtpAsync(Account, secret, cancellationToken);
            // From the first byte on it goes to its end, whatever the program wants.
            try { await smtp.SendAsync(message, CancellationToken.None, watch); }
            catch (Exception exception) when (exception is SmtpCommandException) { throw ImapLink.Translate(exception); }
            catch (Exception exception) when (watch.IsThrough) { throw new UnclearException(exception); }
            catch (Exception exception) { throw ImapLink.Translate(exception); }
            try { await smtp.DisconnectAsync(true, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { }
        }
        try
        {
            await FileAsync(letter, raw, cancellationToken);
            return SendResult.Sent;
        }
        catch (SourceException) { return SendResult.NotFiled; }
        catch (OperationCanceledException) { return SendResult.NotFiled; }
    }

    private Task<bool> FileAsync(Letter letter, byte[] raw, CancellationToken cancellationToken) => SecondAsync(async client =>
    {
        var path = Store.Folders(Account.Id).FirstOrDefault(folder => folder.Kind == FolderKind.Sent)?.Remote;
        if (Account.ServerSavesSent || path is null) return true;
        var message = MimeText.Load(raw);
        var sent = await OpenAsync(client, path, FolderAccess.ReadWrite, cancellationToken);
        if (letter.IsOut && (await sent.SearchAsync(SearchQuery.HeaderContains("Message-ID", message.MessageId!), cancellationToken)).Count > 0) return true;
        await sent.AppendAsync(new AppendRequest(message, MessageFlags.Seen), cancellationToken);
        return true;
    }, cancellationToken);

    public override async Task<bool?> FindSentAsync(Letter letter, CancellationToken cancellationToken)
    {
        if (letter.IsOut) return true;
        var path = Store.Folders(Account.Id).FirstOrDefault(folder => folder.Kind == FolderKind.Sent)?.Remote;
        if (path is null) return null;
        return await SecondAsync(async client =>
        {
            var sent = await OpenAsync(client, path, FolderAccess.ReadOnly, cancellationToken);
            await client.NoOpAsync(cancellationToken);
            return (await sent.SearchAsync(SearchQuery.HeaderContains("Message-ID", LetterBuilder.MessageIdOf(letter)), cancellationToken)).Count > 0 ? true : (bool?)null;
        }, cancellationToken);
    }

    public override Task<string?> SaveDraftAsync(Letter letter, CancellationToken cancellationToken) => SecondAsync(async client =>
    {
        if (Store.Folders(Account.Id).FirstOrDefault(folder => folder.Kind == FolderKind.Drafts)?.Remote is not { } path) return null;
        var drafts = await OpenAsync(client, path, FolderAccess.ReadWrite, cancellationToken);
        var message = LetterBuilder.Build(letter, Store, isDraft: true);
        var uid = await drafts.AppendAsync(new AppendRequest(message, MessageFlags.Draft | MessageFlags.Seen), cancellationToken);
        // The older versions, by the name of the letter: also one whose answer got lost.
        var old = (await drafts.SearchAsync(SearchQuery.HeaderContains("Message-ID", message.MessageId!), cancellationToken)).Where(one => uid is null || one.Id != uid.Value.Id).ToList();
        if (uid is null && old.Count > 0)
        {
            uid = old.MaxBy(one => one.Id);
            old.Remove(uid.Value);
        }
        if (letter.RemoteDraft is { Length: > 0 } before && Split(before) is var (validity, number, folder) && folder == path && validity == drafts.UidValidity && number != uid?.Id && old.All(one => one.Id != number)) old.Add(new UniqueId(validity, number));
        await EraseAsync(client, drafts, old, cancellationToken);
        return uid is { } saved ? NameOf(drafts.UidValidity, saved.Id, path) : null;
    }, cancellationToken);

    public override ValueTask DisposeAsync()
    {
        _line?.Dispose();
        _helper?.Dispose();
        return base.DisposeAsync();
    }
}
