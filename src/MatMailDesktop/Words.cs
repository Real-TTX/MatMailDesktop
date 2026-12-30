using System.Globalization;
using MatDesktop;

namespace MatMailDesktop;

/// <summary>Days, times and sizes as words.</summary>
internal static class Words
{
    /// <summary>The day of a test.</summary>
    internal static DateTime? Fixed { get; set; }
    public static DateTime Now => Fixed ?? DateTime.Now;
    public static DateOnly Today => DateOnly.FromDateTime(Now);

    private static string Time(DateTime value) => value.ToString("t", Culture);
    private static string MonthDay => IsGerman ? "d. MMMM" : "d MMMM";

    /// <summary>In a list: the time of today, the day of this week, else the date.</summary>
    public static string Brief(DateTimeOffset when)
    {
        var value = when.LocalDateTime;
        var days = Today.DayNumber - DateOnly.FromDateTime(value).DayNumber;
        return days switch
        {
            0 => Time(value),
            1 => T("Gestern", "Yesterday"),
            > 1 and < 7 => value.ToString("dddd", Culture),
            _ => value.Year == Today.Year ? value.ToString(IsGerman ? "d. MMM" : "d MMM", Culture) : value.ToString("d", Culture)
        };
    }

    /// <summary>"Today, 10:30", "Tue, 5 January, 10:30".</summary>
    public static string When(DateTimeOffset when)
    {
        var value = when.LocalDateTime;
        var day = DateOnly.FromDateTime(value);
        var name = (day.DayNumber - Today.DayNumber) switch
        {
            0 => T("Heute", "Today"),
            1 => T("Morgen", "Tomorrow"),
            -1 => T("Gestern", "Yesterday"),
            _ => value.ToString("ddd", Culture).TrimEnd('.') + ", " + value.ToString(MonthDay + (day.Year == Today.Year ? "" : " yyyy"), Culture)
        };
        return $"{name}, {Time(value)}";
    }

    public static string Size(long bytes) => bytes switch
    {
        < 1000 => $"{bytes} B",
        < 1_000_000 => string.Create(Culture, $"{bytes / 1000.0:0} KB"),
        < 1_000_000_000 => string.Create(Culture, $"{bytes / 1_000_000.0:0.#} MB"),
        _ => string.Create(Culture, $"{bytes / 1_000_000_000.0:0.#} GB")
    };

    /// <summary>"Anna Beispiel" → "AB", "info@…" → "I".</summary>
    public static string Initials(string name)
    {
        var parts = name.Split([' ', '.', '-', '_', ','], StringSplitOptions.RemoveEmptyEntries).Where(part => char.IsLetterOrDigit(part[0])).ToList();
        if (parts.Count == 0) return "?";
        return name.Contains('@') || parts.Count == 1 ? parts[0][..1].ToUpper(Culture) : (parts[0][..1] + parts[^1][..1]).ToUpper(Culture);
    }

    /// <summary>A colour for an address, always the same one.</summary>
    public static int Hue(string address) => (int)(address.ToLowerInvariant().Aggregate(2166136261u, (hash, letter) => (hash ^ letter) * 16777619u) % 360);

    public static string Count(int count, string one, string many) => count == 1 ? one : string.Format(CultureInfo.CurrentCulture, many, count);
}
