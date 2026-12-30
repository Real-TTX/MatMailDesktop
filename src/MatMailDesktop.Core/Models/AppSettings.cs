namespace MatMailDesktop.Core.Models;

/// <summary>What the person has set on this computer.</summary>
public sealed record AppSettings
{
    /// <summary>"de", "en" or empty for the language of the system.</summary>
    public string Language { get; init; } = "";
    /// <summary>"light", "dark" or empty for the one of the system.</summary>
    public string Theme { get; init; } = "";
    public bool TellsMail { get; init; } = true;
    public bool UpdatesItself { get; init; } = true;
    public bool IsMenuFolded { get; init; }
    public WindowPlace? Window { get; init; }
    public double ListWidth { get; init; } = 380;
    /// <summary>How many days of mail are kept with their text, so they can be read and searched without a connection. The others have their first words.</summary>
    public int KeptDays { get; init; } = 90;
    /// <summary>Seconds in which a sent message can be taken back.</summary>
    public int UndoSeconds { get; init; } = 8;
    public bool MarksRead { get; init; } = true;
    public List<ArchivePlace> Archives { get; init; } = [];
    /// <summary>The address of MatCloud; empty while this computer is not connected to it.</summary>
    public string Cloud { get; init; } = "";
    public string CloudAccount { get; init; } = "";
    /// <summary>The account a new message is written with.</summary>
    public string DefaultSender { get; init; } = "";
}

/// <summary>An archive on this device (docs/FORMAT.md).</summary>
public sealed record ArchivePlace(string Id, string Name, string Folder);

/// <summary>Where the window was, in the words of MatDesktop.</summary>
public sealed record WindowPlace(int? X, int? Y, double Width, double Height, string Mode = "Normal");
