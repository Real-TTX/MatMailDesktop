namespace MatMailDesktop.Core.Infrastructure;

/// <summary>
/// Where MatMail keeps its own files: settings, the mail for the time without a connection, what waits to be sent and the logs.
///   Windows: %LocalAppData%\MatMail
///   macOS:   ~/Library/Application Support/MatMail
///   Linux:   ~/.local/share/MatMail
/// </summary>
public sealed class AppPaths(string dataFolder)
{
    /// <summary>Points MatMail to a folder of its own (tests, trying it out): <c>--data-dir &lt;folder&gt;</c>.</summary>
    public const string DataArgument = "--data-dir";

    public string DataFolder { get; } = Path.GetFullPath(dataFolder);
    public string SettingsFile => Path.Combine(DataFolder, "settings.json");
    public string LogFolder => Path.Combine(DataFolder, "logs");
    public string StoreFile => Path.Combine(DataFolder, "mail.db");
    /// <summary>The messages as they came, one file each.</summary>
    public string MailFolder => Path.Combine(DataFolder, "mail");
    /// <summary>What is being written or waits to go out.</summary>
    public string LettersFolder => Path.Combine(DataFolder, "letters");
    /// <summary>Attachments that were opened; emptied at every start.</summary>
    public string OpenedFolder => Path.Combine(DataFolder, "opened");
    public string BrowserFolder => Path.Combine(DataFolder, "browser");

    /// <summary>True when somebody pointed MatMail to a folder of its own: its keys and passwords lie there as well.</summary>
    public bool IsSeparate { get; init; }

    public static AppPaths Find(IReadOnlyList<string> args)
    {
        for (var i = 0; i + 1 < args.Count; i++)
            if (args[i] == DataArgument) return new AppPaths(args[i + 1]) { IsSeparate = true };
        var folder = OperatingSystem.IsMacOS()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "MatMail")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "MatMail");
        // Only the person may look into it: what others make is open to everybody.
        if (!OperatingSystem.IsWindows()) Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return new AppPaths(folder);
    }
}
