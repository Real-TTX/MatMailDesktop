using System.Text.Json;

namespace MatMailDesktop.Tests;

/// <summary>tests/local.json, which git leaves alone: the real test servers of LiveTests, and where pictures of the pages go. Nothing of it is needed.</summary>
internal sealed record Local
{
    /// <summary>A folder: every page is kept there as a picture.</summary>
    public string? Shots { get; init; }
    /// <summary>"dark" for the pictures.</summary>
    public string? Theme { get; init; }
    public string? Server { get; init; }
    public string? Token { get; init; }

    public static Local Read { get; } = Find();

    private static Local Find()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (Path.Combine(folder.FullName, "tests", "local.json") is var file && File.Exists(file)) return JsonSerializer.Deserialize<Local>(File.ReadAllText(file), JsonSerializerOptions.Web) ?? new Local();
        return new Local();
    }
}
