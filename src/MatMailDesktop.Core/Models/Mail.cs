namespace MatMailDesktop.Core.Models;

public enum FolderKind { Custom, Inbox, Sent, Drafts, Trash, Junk, Archive }

/// <summary>A folder as the store knows it.</summary>
/// <param name="Remote">What the source calls it: the id at the server, the path of IMAP, the path in the archive.</param>
/// <param name="Mailbox">Server: the mailbox it belongs to (somebody can see several). Empty elsewhere.</param>
/// <param name="Cursor">How far it is known; the source reads it.</param>
public sealed record Folder(long Id, string Account, string Remote, string Mailbox, string MailboxName, string Name, string Path, FolderKind Kind, int Depth, int Sort, int Total, int Unread, string Cursor, bool CanEdit, bool CanSelect)
{
    /// <summary>Its name in the language of the person when it is one every mailbox has.</summary>
    public string Title => Kind switch
    {
        FolderKind.Inbox => T("Posteingang", "Inbox"),
        FolderKind.Sent => T("Gesendet", "Sent"),
        FolderKind.Drafts => T("Entwürfe", "Drafts"),
        FolderKind.Trash => T("Papierkorb", "Trash"),
        FolderKind.Junk => T("Spam", "Spam"),
        FolderKind.Archive => T("Archiv", "Archive"),
        _ => Name
    };
}

/// <summary>What a source says about a folder.</summary>
public sealed record FolderNews(string Remote, string Name, string Path, FolderKind Kind, int Depth = 0, string Mailbox = "", string MailboxName = "", bool CanEdit = true, bool CanSelect = true);

/// <summary>What a source says about a message: everything a list shows.</summary>
public sealed record MessageNews
{
    public required string Remote { get; init; }
    public string MessageId { get; init; } = "";
    /// <summary>The conversation, when the source knows it; else the store finds it through <see cref="References"/>.</summary>
    public string Thread { get; init; } = "";
    /// <summary>The Message-IDs it refers to, the oldest first.</summary>
    public IReadOnlyList<string> References { get; init; } = [];
    public string Subject { get; init; } = "";
    public string FromName { get; init; } = "";
    public string FromAddress { get; init; } = "";
    public string To { get; init; } = "";
    public string Preview { get; init; } = "";
    public DateTimeOffset Date { get; init; }
    public long Size { get; init; }
    public bool IsRead { get; init; }
    public bool IsStarred { get; init; }
    public bool IsAnswered { get; init; }
    public bool IsForwarded { get; init; }
    public bool IsDraft { get; init; }
    public bool HasAttachments { get; init; }
    /// <summary>null: the source does not say; what is known stays.</summary>
    public IReadOnlyList<string>? AttachmentNames { get; init; }
}

/// <summary>A message of a list.</summary>
public sealed record Message(long Id, string Account, long Folder, FolderKind FolderKind, string Remote, string MessageId, string Thread, string Subject, string FromName, string FromAddress, string To, string Preview,
    DateTimeOffset Date, long Size, bool IsRead, bool IsStarred, bool IsAnswered, bool IsForwarded, bool IsDraft, bool HasAttachments, bool IsKept)
{
    public string From => FromName.Length > 0 ? FromName : FromAddress;
}

/// <summary>A line of the list: the newest message of a conversation and what the others say.</summary>
public sealed record Conversation(Message Newest, int Count, int Unread, bool IsStarred, bool HasAttachments, IReadOnlyList<string> People)
{
    public string Account => Newest.Account;
    public string Thread => Newest.Thread;
    public string Key => Account + "\n" + Thread;
}

/// <summary>What is shown: folders or a search, over one or all accounts.</summary>
public sealed record MailView
{
    public IReadOnlyList<long> Folders { get; init; } = [];
    public IReadOnlyList<FolderKind> Kinds { get; init; } = [];
    public IReadOnlyList<string> Accounts { get; init; } = [];
    /// <summary>The search language of docs/FORMAT.md.</summary>
    public string Query { get; init; } = "";
}

public enum SourceState { Connecting, Connected, Away, SignedOut, Locked }

public enum OperationKind { Read, Unread, Star, Unstar, Move, Delete, Erase, Spam, NotSpam, MakeFolder, RenameFolder, DeleteFolder, EmptyFolder, DropDraft, Answered }

/// <summary>Something the person has done that the source does not know yet. It is kept until it does.</summary>
public sealed record Operation
{
    public long Id { get; init; }
    public string Account { get; init; } = "";
    public OperationKind Kind { get; init; }
    /// <summary>The messages, as the source calls them.</summary>
    public List<string> Messages { get; init; } = [];
    /// <summary>The numbers of the messages here.</summary>
    public List<long> Ids { get; init; } = [];
    /// <summary>Where the messages lie, or the folder itself.</summary>
    public string Folder { get; init; } = "";
    public string Target { get; init; } = "";
    public string Name { get; init; } = "";
    public string Mailbox { get; init; } = "";
    public int Tries { get; init; }
}
