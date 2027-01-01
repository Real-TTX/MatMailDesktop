using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Sources;

namespace MatMailDesktop.Core.Business;

public sealed partial class MatMailApp
{
    // ------------------------------------------------------------------------------------------------ what the person does with messages

    private void Told(IEnumerable<string> accounts)
    {
        foreach (var account in accounts.Distinct())
            if (TryRunner(account, out var runner)) runner.Kick();
        TellMail();
    }

    public void MarkRead(IReadOnlyList<Message> messages, bool isRead)
    {
        if (messages.All(message => message.IsRead == isRead)) return;
        Store.Mark(messages, isRead: isRead);
        Told(messages.Select(message => message.Account));
    }

    public void Star(IReadOnlyList<Message> messages, bool isStarred)
    {
        Store.Mark(messages, isStarred: isStarred);
        Told(messages.Select(message => message.Account));
    }

    /// <summary>The folder of this kind in the mailbox a message lies in.</summary>
    public Folder? FolderFor(Message message, FolderKind kind)
    {
        var folders = Store.Folders(message.Account);
        var mailbox = folders.FirstOrDefault(folder => folder.Id == message.Folder)?.Mailbox;
        return folders.FirstOrDefault(folder => folder.Kind == kind && folder.Mailbox == mailbox && folder.CanEdit) ?? folders.FirstOrDefault(folder => folder.Kind == kind && folder.CanEdit);
    }

    public bool CanEdit(Message message) => Store.Folder(message.Folder)?.CanEdit ?? true;

    /// <summary>Moves messages into the folder of a kind that each of them has.</summary>
    /// <returns>The way back; null when nothing could be moved.</returns>
    private Action? MoveTo(IReadOnlyList<Message> messages, FolderKind kind, OperationKind operation)
    {
        var moved = new List<(Message Message, Folder From)>();
        foreach (var some in messages.Where(message => message.FolderKind != kind && CanEdit(message)).GroupBy(message => FolderFor(message, kind)?.Id))
        {
            if (some.Key is not { } id || Store.Folder(id) is not { } target) continue;
            moved.AddRange(some.Select(message => (message, Store.Folder(message.Folder)!)).Where(one => one.Item2 is not null));
            Store.Move(some, target, operation);
        }
        if (moved.Count == 0) return null;
        Told(moved.Select(one => one.Message.Account));
        return () => Back(moved);
    }

    private void Back(List<(Message Message, Folder From)> moved)
    {
        foreach (var some in moved.GroupBy(one => one.From.Id))
            Store.Move(Store.Messages(some.Select(one => one.Message.Id)), some.First().From, some.First().Message.FolderKind != FolderKind.Junk && FolderKindNow(some.First().Message.Id) == FolderKind.Junk ? OperationKind.NotSpam : OperationKind.Move);
        Told(moved.Select(one => one.Message.Account));
    }

    private FolderKind? FolderKindNow(long message) => Store.Message(message)?.FolderKind;

    public Action? Archive(IReadOnlyList<Message> messages) => MoveTo([.. messages.Where(message => message.FolderKind is not (FolderKind.Drafts or FolderKind.Sent or FolderKind.Trash))], FolderKind.Archive, OperationKind.Move);
    public Action? Delete(IReadOnlyList<Message> messages) => MoveTo(messages, FolderKind.Trash, OperationKind.Delete);
    public Action? Spam(IReadOnlyList<Message> messages) => MoveTo(messages, FolderKind.Junk, OperationKind.Spam);
    public Action? NotSpam(IReadOnlyList<Message> messages) => MoveTo([.. messages.Where(message => message.FolderKind == FolderKind.Junk)], FolderKind.Inbox, OperationKind.NotSpam);

    /// <summary>For good, after the person was asked.</summary>
    public void Erase(IReadOnlyList<Message> messages)
    {
        var own = messages.Where(CanEdit).ToList();
        Store.Erase(own);
        Told(own.Select(message => message.Account));
    }

    /// <summary>Whether <see cref="MoveAsync"/> would put any of them into the folder.</summary>
    public bool CanMove(IReadOnlyList<Message> messages, Folder target) => target is { CanEdit: true, CanSelect: true } && target.Kind != FolderKind.Drafts && messages.Any(message => message.Folder != target.Id && CanEdit(message))
        && (messages.All(message => message.Account == target.Account) || (Account(target.Account) is { IsArchive: true } && target.Kind != FolderKind.Trash));

    /// <summary>Within an account the source moves them; into an archive each is written, read back and only then put into the trash of its account.</summary>
    /// <param name="keepsOriginal">A copy: the account keeps its own.</param>
    public async Task<Action?> MoveAsync(IReadOnlyList<Message> messages, Folder target, bool keepsOriginal, CancellationToken cancellationToken)
    {
        var inside = messages.Where(message => message.Account == target.Account && message.Folder != target.Id && CanEdit(message)).ToList();
        var from = inside.Select(message => (message, Store.Folder(message.Folder)!)).ToList();
        if (inside.Count > 0)
        {
            Store.Move(inside, target, target.Kind == FolderKind.Junk ? OperationKind.Spam : target.Kind == FolderKind.Trash ? OperationKind.Delete : OperationKind.Move);
            Told([target.Account]);
        }
        var outside = messages.Where(message => message.Account != target.Account).ToList();
        if (outside.Count == 0) return from.Count == 0 ? null : () => Back(from);
        if (Account(target.Account) is not { IsArchive: true, Place: { } place }) throw new SourceException(Trouble.Refused, T("Zwischen zwei Konten verschiebt MatMail nichts. Nimm ein Archiv auf diesem Gerät.", "MatMail does not move anything between two accounts. Take an archive on this device."));
        foreach (var message in outside)
        {
            var raw = await RawAsync(message, cancellationToken);
            await Task.Run(() => ArchiveSource.Add(place, target.Remote == ArchiveSource.Trash ? "" : target.Remote, raw, message.IsRead, message.IsStarred, Time.GetUtcNow()), cancellationToken);
            if (!keepsOriginal) Delete([message]);
        }
        Told([target.Account]);
        return null;
    }

    public void MakeFolder(string account, string mailbox, Folder? parent, string name) => Do(new Operation { Account = account, Kind = OperationKind.MakeFolder, Mailbox = mailbox, Folder = parent?.Remote ?? "", Name = name.Trim() });
    public void RenameFolder(Folder folder, string name) => Do(new Operation { Account = folder.Account, Kind = OperationKind.RenameFolder, Mailbox = folder.Mailbox, Folder = folder.Remote, Name = name.Trim() });
    public void DeleteFolder(Folder folder) => Do(new Operation { Account = folder.Account, Kind = OperationKind.DeleteFolder, Mailbox = folder.Mailbox, Folder = folder.Remote });

    /// <summary>Only the trash and spam, after the person was asked.</summary>
    public void EmptyFolder(Folder folder)
    {
        if (folder.Kind is not (FolderKind.Trash or FolderKind.Junk)) throw new InvalidOperationException("Only the trash and spam can be emptied.");
        Do(new Operation { Account = folder.Account, Kind = OperationKind.EmptyFolder, Mailbox = folder.Mailbox, Folder = folder.Remote });
    }

    private void Do(Operation operation)
    {
        Store.Add(operation);
        Told([operation.Account]);
    }

    // ------------------------------------------------------------------------------------------------ letters

    /// <summary>A window writes this letter: its draft waits for pauses, and nobody takes it away.</summary>
    public void Open(string clientId) { lock (_gate) _open.Add(clientId); }

    public void Close(string clientId)
    {
        lock (_gate) _open.Remove(clientId);
        if (Store.Letter(clientId) is not { State: LetterState.Draft } letter) return;
        if (letter.IsEmptyDraft && letter.RemoteDraft is null) Store.DropLetter(clientId);
        else if (!letter.IsDraftDirty && letter.RemoteDraft is not null) Store.DropLetter(clientId);
        KickLetters(letter.Account);
        TellLetters();
    }

    internal bool IsOpen(string clientId) { lock (_gate) return _open.Contains(clientId); }

    private void KickLetters(string account) { if (TryRunner(account, out var runner)) runner.KickLetters(); }

    /// <summary>Keeps what is written. It goes to the drafts of the account as well.</summary>
    public Letter Keep(Letter letter)
    {
        letter = letter with { State = LetterState.Draft, UpdatedAt = Time.GetUtcNow(), IsDraftDirty = true };
        // The runner may have saved the draft meanwhile: its name must not get lost.
        if (Store.Change(letter.ClientId, now => letter with { RemoteDraft = now.Account == letter.Account ? now.RemoteDraft ?? letter.RemoteDraft : null }, LetterState.Draft) is not { } kept) Store.Save(kept = letter);
        KickLetters(letter.Account);
        return kept;
    }

    /// <summary>Another sender: the draft of the one before goes from there.</summary>
    public void DropDraftOf(Letter letter)
    {
        if (letter.RemoteDraft is not { Length: > 0 } remote) return;
        Store.Add(new Operation { Account = letter.Account, Kind = OperationKind.DropDraft, Target = remote });
        Told([letter.Account]);
    }

    /// <summary>Puts a letter into the outbox. It can be taken back for some seconds.</summary>
    /// <param name="at">Later: on this computer, when MatMail runs then.</param>
    public Letter Send(Letter letter, DateTimeOffset? at = null)
    {
        var kept = Keep(letter);
        kept = Store.Change(kept.ClientId, now => now with { State = LetterState.Waiting, IsDraftDirty = false, SendAt = at ?? Time.GetUtcNow().AddSeconds(Settings.Read().UndoSeconds), Problem = "", Tries = 0 }, LetterState.Draft) ?? kept;
        KickLetters(kept.Account);
        TellLetters();
        return kept;
    }

    /// <summary>Back into the window, as long as it has not gone out.</summary>
    /// <returns>null when it is too late.</returns>
    public Letter? TakeBack(string clientId)
    {
        // It is out already, only its copy in "Sent" is missing.
        if (Store.Letter(clientId) is { IsOut: true }) return null;
        var letter = Store.Change(clientId, now => now with { State = LetterState.Draft, SendAt = null, Problem = "", IsDraftDirty = true, UpdatedAt = Time.GetUtcNow() }, LetterState.Waiting, LetterState.Failed, LetterState.Unclear);
        if (letter is null) return null;
        // After a try it is another message: with the old name the server would take it for the one it has.
        if (letter.Tries > 0 || Store.Built(clientId) is not null)
        {
            var renamed = letter with { ClientId = RecordJson.NewId(), Tries = 0 };
            Store.MoveFiles(clientId, renamed.ClientId);
            Store.Save(renamed);
            Store.DropLetter(clientId);
            letter = renamed;
        }
        TellLetters();
        return letter;
    }

    /// <summary>Failed or unclear: the person wants it to go out (again).</summary>
    public void SendAgain(string clientId)
    {
        if (Store.Change(clientId, now => now with { State = LetterState.Waiting, SendAt = null, Problem = "" }, LetterState.Failed, LetterState.Unclear, LetterState.Waiting) is { } letter) KickLetters(letter.Account);
        TellLetters();
    }

    /// <summary>Unclear, and the person knows that it arrived.</summary>
    public void FileAsSent(string clientId)
    {
        if (Store.Change(clientId, now => now with { State = LetterState.Waiting, IsOut = true, SendAt = null }, LetterState.Unclear) is { } letter) KickLetters(letter.Account);
        TellLetters();
    }

    public void Discard(string clientId)
    {
        if (Store.Letter(clientId) is not { } letter || letter.State == LetterState.Sending) return;
        DropDraftOf(letter);
        Store.DropLetter(clientId);
        TellLetters();
        TellMail();
    }
}
