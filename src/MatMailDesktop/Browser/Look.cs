using System.Globalization;
using System.Net;
using System.Text;
using MatDesktop;

namespace MatMailDesktop.Browser;

/// <summary>The pages look like the window around them: the colours, the font and the pictures of MatDesktop.</summary>
internal static class Look
{
    private static readonly string[] Tokens = ["accent", "accent-soft", "accent-text", "on-accent", "bg", "border", "border-strong", "surface", "surface-2", "surface-3", "text", "text-muted", "text-faint", "warning-bg", "warning-text", "focus-ring", "scroll-thumb", "selection"];

    public static bool IsDark => Avalonia.Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;

    /// <summary>Only on the thread of the window.</summary>
    public static string Variables()
    {
        var css = new StringBuilder(":root{color-scheme:").Append(IsDark ? "dark;--tone:28% 28%;--on-tone:55% 84%;--paper-space:16px" : "light;--tone:45% 88%;--on-tone:50% 28%;--paper-space:0").Append(';');
        foreach (var token in Tokens)
        {
            var colour = MatTheme.ColorOf("--mat-" + token, IsDark);
            css.Append(CultureInfo.InvariantCulture, $"--{token}:rgba({colour.R8},{colour.G8},{colour.B8},{colour.A8 / 255.0:0.###});");
        }
        return css.Append('}').ToString();
    }

    public static string File(string name)
    {
        using var stream = typeof(Look).Assembly.GetManifestResourceStream("Web." + name) ?? throw new FileNotFoundException(name);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static readonly Dictionary<string, string> Own = new()
    {
        ["reply"] = "m9 17-5-5 5-5M20 18v-2a4 4 0 0 0-4-4H4"
    };

    /// <summary>A picture of the sprite as SVG.</summary>
    public static string Icon(string name, int size = 16)
    {
        var path = new StringBuilder();
        if (Own.TryGetValue(name, out var own)) path.Append(own);
        else
            foreach (var one in MatIconPaths.Find(name)?.Stroke ?? [])
                path.Append(CultureInfo.InvariantCulture, $"{one.Verb switch
                {
                    MatPathVerb.MoveTo => string.Create(CultureInfo.InvariantCulture, $"M{one.X:0.##} {one.Y:0.##}"),
                    MatPathVerb.LineTo => string.Create(CultureInfo.InvariantCulture, $"L{one.X:0.##} {one.Y:0.##}"),
                    MatPathVerb.CubicTo => string.Create(CultureInfo.InvariantCulture, $"C{one.X1:0.##} {one.Y1:0.##} {one.X2:0.##} {one.Y2:0.##} {one.X:0.##} {one.Y:0.##}"),
                    _ => "Z"
                }}");
        return $"<svg width=\"{size}\" height=\"{size}\" viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\" stroke-linecap=\"round\" stroke-linejoin=\"round\" aria-hidden=\"true\"><path d=\"{path}\"/></svg>";
    }

    public static string Encode(string? text) => WebUtility.HtmlEncode(text ?? "");
}
