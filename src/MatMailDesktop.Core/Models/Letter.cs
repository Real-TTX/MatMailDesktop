namespace MatMailDesktop.Core.Models;

/// <summary>docs/FORMAT.md, "The outbox".</summary>
public enum LetterState
{
    /// <summary>Still being written.</summary>
    Draft,
    Waiting,
    /// <summary>Stored before the first byte goes out.</summary>
    Sending,
    Failed,
    /// <summary>It may have gone out; it is never sent again by itself.</summary>
    Unclear
}

public enum AnswerMode { New, Reply, ReplyAll, Forward }

/// <summary>A file of a letter, copied into the store as soon as it is added.</summary>
public sealed record LetterFile(string Id, string Name, string Type, long Size);

/// <summary>A message being written or waiting to go out.</summary>
public sealed record Letter
{
    /// <summary>32 hexadecimal digits, the same at every try; written on after a try it gets a new one.</summary>
    public string ClientId { get; init; } = RecordJson.NewId();
    public string Account { get; init; } = "";
    /// <summary>The address it is sent from.</summary>
    public string From { get; init; } = "";
    public string FromName { get; init; } = "";
    public List<string> To { get; init; } = [];
    public List<string> Cc { get; init; } = [];
    public List<string> Bcc { get; init; } = [];
    public string Subject { get; init; } = "";
    public string Html { get; init; } = "";
    public string? InReplyTo { get; init; }
    public string? References { get; init; }
    public AnswerMode Mode { get; init; }
    /// <summary>The message it answers or forwards, as the store numbers it; 0 = none.</summary>
    public long Original { get; init; }
    public string OriginalRemote { get; init; } = "";
    /// <summary>The draft at the source it replaces.</summary>
    public string? RemoteDraft { get; init; }
    public List<LetterFile> Files { get; init; } = [];
    public LetterState State { get; init; }
    public DateTimeOffset? SendAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public string Problem { get; init; } = "";
    public int Tries { get; init; }
    /// <summary>Straight at the provider: it went out, only the copy in "Sent" is missing.</summary>
    public bool IsOut { get; init; }
    /// <summary>The draft at the source is older than the one here.</summary>
    public bool IsDraftDirty { get; init; }

    /// <summary>Nothing worth keeping: opened and closed again.</summary>
    public bool IsEmptyDraft => IsEmpty && !HasOwnWords;
    /// <summary>The person has written into the text.</summary>
    public bool HasOwnWords { get; init; }
    public bool IsEmpty => To.Count + Cc.Count + Bcc.Count + Files.Count == 0 && Subject.Trim().Length == 0;
    public IEnumerable<string> Everybody => To.Concat(Cc).Concat(Bcc);
}

/// <summary>An address one can send from.</summary>
public sealed record Sender(string Account, string Address, string Name, string Label, bool IsPrimary)
{
    public string Shown => Name.Length > 0 ? $"{Name} <{Address}>" : Address;
}
