using System.Globalization;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Store;

namespace MatMailDesktop.Core.Sources;

/// <summary>One company of a person at a MatMail server: every mailbox they may see there, kept here through the cursors of its API.</summary>
public sealed class ServerSource(MailStore store, MailAccount account, ServerClient client) : MailSource(store, account)
{
    private const int Page = 500;
    private IReadOnlyList<Sender>? _senders;
    private string _state = "";

    /// <summary>How far a folder is known.</summary>
    /// <param name="Changes">The cursor of the changes.</param>
    /// <param name="Before">The first time: how far down the old messages are loaded; null = all.</param>
    private sealed record Mark(string Changes, string? Before, bool IsLoading);

    private string SendersKey => "senders:" + Account.Id;
    private string SignaturesKey => "signatures:" + Account.Id;

    public override IReadOnlyList<Sender> Senders => _senders ??= RecordJson.Read<List<Sender>>(Store.Meta(SendersKey) ?? "") is { } known ? known : [];

    /// <summary>The signatures of the server; they stay there.</summary>
    public IReadOnlyList<ServerSignature> Signatures => RecordJson.Read<List<ServerSignature>>(Store.Meta(SignaturesKey) ?? "") ?? [];

    private static string Text(long id) => id.ToString(CultureInfo.InvariantCulture);

    public override async Task PullAsync(Func<Task> between, CancellationToken cancellationToken)
    {
        var start = await client.GetAsync<ServerBootstrap>("mail/bootstrap", cancellationToken);
        Take(start);
        await between();
        var state = await client.GetAsync<StateAnswer>("sync/state", cancellationToken);
        var words = Words(state);
        // The server has learned the names of old attachments: they come once, with everything else.
        if (state.HasAttachmentNames && !KnowsNames) Store.RecheckOnce(Account.Id, NamesKey);
        var folders = Store.Folders(Account.Id).ToDictionary(folder => folder.Remote);
        // The inbox first: that is what somebody waits for.
        var asked = state.Folders.Where(one => folders.ContainsKey(Text(one.Id))).OrderBy(one => folders[Text(one.Id)].Kind switch { FolderKind.Inbox => 0, FolderKind.Drafts or FolderKind.Sent => 1, FolderKind.Junk or FolderKind.Trash => 3, _ => 2 }).ToList();
        var totals = new List<(Folder Folder, int Total)>();
        foreach (var one in asked)
        {
            var folder = folders[Text(one.Id)];
            var mark = RecordJson.Read<Mark>(folder.Cursor);
            if (mark is { IsLoading: false } && mark.Changes == one.Cursor && folder.Total == one.Total) continue;
            totals.Add((folder, await PullAsync(folder, mark, between, cancellationToken)));
            await between();
        }
        // Only now, when every folder is known: a message that moved has shown up in its new one.
        foreach (var (folder, total) in totals)
        {
            if (Store.CountKnown(folder.Id) == total) continue;
            var ids = await client.GetAsync<IdsAnswer>($"sync/folders/{folder.Remote}/ids", cancellationToken);
            Store.KeepOnly(folder.Id, ids.Ids.Select(Text).ToHashSet(StringComparer.Ordinal));
        }
        _state = words;
        await between();
    }

    private static string Words(StateAnswer state) => string.Join(";", state.Folders.Select(folder => $"{folder.Id}:{folder.Cursor}:{folder.Total}:{folder.Unread}"));

    private async Task<int> PullAsync(Folder folder, Mark? mark, Func<Task> between, CancellationToken cancellationToken)
    {
        var path = $"sync/folders/{folder.Remote}/";
        if (mark is null)
        {
            // First the place in time, then what lies there; what happens meanwhile comes with the changes.
            var now = await client.GetAsync<ChangesAnswer>(path + "changes", cancellationToken);
            Store.SetCursor(folder.Id, RecordJson.Write(mark = new Mark(now.Cursor, null, IsLoading: true)));
        }
        while (mark.IsLoading)
        {
            var some = await client.GetAsync<MessagesAnswer>($"{path}messages?size={Page}" + (mark.Before is null ? "" : "&before=" + Uri.EscapeDataString(mark.Before)), cancellationToken);
            Store.Put(folder.Id, [.. some.Messages.Select(News)]);
            Store.SetCursor(folder.Id, RecordJson.Write(mark = mark with { Before = some.Next, IsLoading = some.Next is not null }));
            await between();
        }
        while (true)
        {
            var news = await client.GetAsync<ChangesAnswer>($"{path}changes?size={Page}&since=" + Uri.EscapeDataString(mark.Changes), cancellationToken);
            if (news.Reset)
            {
                Store.ResetFolder(folder.Id);
                return await PullAsync(folder, null, between, cancellationToken);
            }
            Store.Put(folder.Id, [.. (news.Messages ?? []).Select(News)]);
            Store.SetCursor(folder.Id, RecordJson.Write(mark = mark with { Changes = news.Cursor }));
            if (!news.More) return news.Total;
        }
    }

    private static MessageNews News(ServerMessage one) => new()
    {
        Remote = Text(one.Id), MessageId = (one.MessageId ?? "").Trim('<', '>', ' '), Thread = $"{one.MailboxId}:{(one.ThreadKey is { Length: > 0 } key ? key : "m" + one.Id)}", Subject = one.Subject ?? "", FromName = one.FromName ?? "",
        FromAddress = one.FromAddress ?? "", To = one.ToSummary ?? "", Preview = one.Preview ?? "", Date = new DateTimeOffset(DateTime.SpecifyKind(one.ReceivedDate, DateTimeKind.Utc)), Size = one.SizeBytes,
        IsRead = one.IsRead || one.IsDeleted, IsStarred = one.IsStarred, IsAnswered = one.IsAnswered, IsForwarded = one.IsForwarded, IsDraft = one.IsDraft, HasAttachments = one.HasAttachments, AttachmentNames = one.AttachmentNames
    };

    private void Take(ServerBootstrap start)
    {
        var folders = new List<FolderNews>();
        foreach (var mailbox in start.Mailboxes.OrderByDescending(mailbox => mailbox.IsOwn))
            folders.AddRange(mailbox.Folders.Select(folder => new FolderNews(Text(folder.Id), folder.Name, folder.Path, Enum.TryParse<FolderKind>(folder.Kind, ignoreCase: true, out var kind) ? kind : FolderKind.Custom, folder.Depth,
                Text(mailbox.Id), mailbox.Name, mailbox.CanEdit)));
        Store.SetFolders(Account.Id, folders);
        List<Sender> senders = [.. start.Identities.OrderByDescending(one => one.IsPrimary).ThenByDescending(one => one.IsOwn).Select(one => new Sender(Account.Id, one.Address, one.IsOwn ? start.User.Name : NameOf(start, one), one.Label, one.IsPrimary))];
        var (now, signatures) = (RecordJson.Write(senders), RecordJson.Write(start.Signatures));
        if (now != Store.Meta(SendersKey)) Store.SetMeta(SendersKey, now);
        if (signatures != Store.Meta(SignaturesKey)) Store.SetMeta(SignaturesKey, signatures);
        _senders = senders;
    }

    private static string NameOf(ServerBootstrap start, ServerIdentity identity) => start.Mailboxes.FirstOrDefault(mailbox => mailbox.Id == identity.MailboxId)?.Name ?? "";

    public override async Task WaitAsync(CancellationToken cancellationToken)
    {
        if (await client.ListenAsync(async () => Words(await client.GetAsync<StateAnswer>("sync/state", cancellationToken)) != _state, cancellationToken))
            // Ten messages at once are ten words.
            await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken);
    }

    public override Task<byte[]> FetchAsync(Message message, CancellationToken cancellationToken) => client.BytesAsync($"mail/messages/{message.Remote}/raw", cancellationToken);

    public override async Task ApplyAsync(Operation operation, CancellationToken cancellationToken)
    {
        long[] ids = [.. Store.NamesOf(operation).Select(one => long.TryParse(one.Remote, CultureInfo.InvariantCulture, out var id) ? id : 0).Where(id => id > 0)];
        var folder = $"mail/folders/{operation.Folder}";
        await (operation.Kind switch
        {
            OperationKind.Read or OperationKind.Unread => Do("mail/messages/flags", new { ids, isRead = operation.Kind == OperationKind.Read }),
            OperationKind.Star or OperationKind.Unstar => Do("mail/messages/flags", new { ids, isStarred = operation.Kind == OperationKind.Star }),
            OperationKind.Move => Do("mail/messages/move", new { ids, folderId = long.Parse(operation.Target, CultureInfo.InvariantCulture) }),
            OperationKind.Delete => Do("mail/messages/delete", new { ids, permanent = false }),
            OperationKind.Erase => Do("mail/messages/delete", new { ids, permanent = true }),
            OperationKind.Spam or OperationKind.NotSpam => Do("mail/messages/spam", new { ids, notSpam = operation.Kind == OperationKind.NotSpam }),
            OperationKind.MakeFolder => Do("mail/folders", new { mailboxId = long.Parse(operation.Mailbox, CultureInfo.InvariantCulture), path = operation.Name, parentId = operation.Folder.Length > 0 ? long.Parse(operation.Folder, CultureInfo.InvariantCulture) : (long?)null }),
            OperationKind.RenameFolder => client.DoAsync(HttpMethod.Patch, folder, new { path = operation.Name }, cancellationToken),
            OperationKind.DeleteFolder => client.DoAsync(HttpMethod.Delete, folder, null, cancellationToken),
            OperationKind.EmptyFolder => client.DoAsync(HttpMethod.Post, folder + "/empty", null, cancellationToken),
            OperationKind.DropDraft => client.DoAsync(HttpMethod.Delete, "mail/drafts/" + operation.Target, null, cancellationToken),
            // The server marks the original itself when it sends.
            _ => Task.CompletedTask
        });

        Task Do(string path, object body) => ids.Length == 0 && path.StartsWith("mail/messages", StringComparison.Ordinal) ? Task.CompletedTask : client.DoAsync(HttpMethod.Post, path, body, cancellationToken);
    }

    private async Task<object> ModelAsync(Letter letter, CancellationToken cancellationToken)
    {
        var files = new List<string>();
        foreach (var file in letter.Files) files.Add(await client.UploadAsync(Store.FileOf(letter, file), file.Name, file.Type, cancellationToken));
        long? original = long.TryParse(letter.OriginalRemote, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;
        return new
        {
            key = letter.ClientId, draftId = long.TryParse(letter.RemoteDraft, CultureInfo.InvariantCulture, out var draft) ? draft : (long?)null, from = letter.From, to = letter.To, cc = letter.Cc, bcc = letter.Bcc, subject = letter.Subject,
            html = letter.Html, inReplyTo = letter.InReplyTo, references = letter.References, replyToMessageId = letter.Mode is AnswerMode.Reply or AnswerMode.ReplyAll ? original : null,
            forwardOfMessageId = letter.Mode == AnswerMode.Forward ? original : null, attachmentIds = files
        };
    }

    /// <summary>The server finds a letter it has sent already by its key: after a lost answer the same is simply sent again.</summary>
    public override async Task<SendResult> SendAsync(Letter letter, CancellationToken cancellationToken)
    {
        await client.DoAsync(HttpMethod.Post, "mail/send", await ModelAsync(letter, cancellationToken), cancellationToken);
        return SendResult.Sent;
    }

    public override async Task<string?> SaveDraftAsync(Letter letter, CancellationToken cancellationToken)
    {
        var answer = await client.SendAsync<DraftAnswer>(HttpMethod.Post, "mail/drafts", await ModelAsync(letter, cancellationToken), cancellationToken);
        return answer.DraftId is { } id ? Text(id) : null;
    }
}
