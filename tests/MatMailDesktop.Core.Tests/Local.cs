using System.Text.Json;

namespace MatMailDesktop.Core.Tests;

/// <summary>tests/local.json, which git leaves alone: the real test servers of LiveTests, and where pictures of the pages go. Nothing of it is needed.</summary>
public sealed record Local
{
    /// <summary>A folder: every page is kept there as a picture.</summary>
    public string? Shots { get; init; }
    /// <summary>"dark" for the pictures.</summary>
    public string? Theme { get; init; }
    /// <summary>A trial MatMail, its person and their password. Never a real one.</summary>
    public Place? Server { get; init; }
    /// <summary>A trial mail server: IMAP and SMTP with TLS from the first byte.</summary>
    public Place? Mail { get; init; }
    /// <summary>A trial MatCloud.</summary>
    public Place? Cloud { get; init; }

    public sealed record Place(string Url, string User, string Password, string? Other = null, int Imap = 993, int Smtp = 465);

    public static Local Read { get; } = Find();

    private static Local Find()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (Path.Combine(folder.FullName, "tests", "local.json") is var file && File.Exists(file)) return JsonSerializer.Deserialize<Local>(File.ReadAllText(file), JsonSerializerOptions.Web) ?? new Local();
        return new Local();
    }
}
