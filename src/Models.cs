using System.Globalization;
using System.Text.Json.Nodes;

namespace LMonitor;

/// <summary>One quota window, e.g. "5 hours" or "week". <paramref name="Minutes"/> is the window length when known.</summary>
public sealed record QuotaWindow(string Label, double? RemainingPercent, DateTimeOffset? ResetsAt, double? Minutes = null)
{
    /// <summary>Windows longer than a day (week, 30 days) are "long"; the rest, and unknown ones, are "short".</summary>
    public bool IsLong => Minutes > 1440;
}

public enum ProviderStatus { Ready, NoData, NotInstalled, Error }

public sealed class ProviderSnapshot
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public ProviderStatus Status { get; set; } = ProviderStatus.NoData;
    public string? Message { get; set; }
    public string? Plan { get; set; }
    public DateTimeOffset? MeasuredAt { get; set; }
    public List<QuotaWindow> Windows { get; set; } = new();

    /// <summary>Lowest remaining percent among windows that are still active.</summary>
    public double? MinRemaining =>
        Windows.Where(w => w.RemainingPercent.HasValue).Select(w => w.RemainingPercent!.Value)
               .DefaultIfEmpty(double.NaN).Min() is var m && !double.IsNaN(m) ? m : null;

    /// <summary>The tightest short window (5 hours; or a model's quota when the length is unknown).</summary>
    public QuotaWindow? ShortWindow => Tightest(Windows.Where(w => !w.IsLong));

    /// <summary>The tightest long window (week, 30 days).</summary>
    public QuotaWindow? LongWindow => Tightest(Windows.Where(w => w.IsLong));

    private static QuotaWindow? Tightest(IEnumerable<QuotaWindow> ws) => ws.MinBy(w => w.RemainingPercent ?? 101);
}

public static class AppPaths
{
    public static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>
    /// %USERPROFILE%\.lmonitor — deliberately not under AppData: Claude Desktop is an MSIX package,
    /// and anything it (or its mods and child processes) writes into AppData is redirected to
    /// %LOCALAPPDATA%\Packages\Claude_*\LocalCache, invisible to the tray app.
    /// </summary>
    public static string DataDir
    {
        get
        {
            var dir = Path.Combine(Home, ".lmonitor");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string ClaudeCache => Path.Combine(DataDir, "claude-usage.json");
    public static string AntigravityCache => Path.Combine(DataDir, "antigravity-usage.json");
    public static string ConfigFile => Path.Combine(DataDir, "config.json");
    public static string ClaudeSettings => Path.Combine(Home, ".claude", "settings.json");

    public static string CodexHome =>
        Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } ch ? ch : Path.Combine(Home, ".codex");
}

/// <summary>Small helpers for reading loosely typed JSON.</summary>
public static class J
{
    public static double? Num(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<string>(out var s) &&
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
        return null;
    }

    public static string? Str(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;

    /// <summary>Accepts epoch seconds, epoch milliseconds or an ISO-8601 string.</summary>
    public static DateTimeOffset? Time(JsonNode? n)
    {
        if (Num(n) is double d && Str(n) is null)
        {
            if (d <= 0) return null;
            return d > 1e12 ? DateTimeOffset.FromUnixTimeMilliseconds((long)d) : DateTimeOffset.FromUnixTimeSeconds((long)d);
        }
        if (Str(n) is string s)
        {
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var e) && e > 1e8)
                return e > 1e12 ? DateTimeOffset.FromUnixTimeMilliseconds((long)e) : DateTimeOffset.FromUnixTimeSeconds((long)e);
            if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)) return t;
        }
        return null;
    }

    public static JsonNode? Parse(string text)
    {
        try { return JsonNode.Parse(text); } catch { return null; }
    }

    /// <summary>Writes a file atomically (temp file + rename).</summary>
    public static void WriteAtomic(string path, string content)
    {
        var tmp = path + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(tmp, content, new System.Text.UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }
}

public static class Fmt
{
    public static string Until(DateTimeOffset when, DateTimeOffset now)
    {
        var d = when - now;
        if (d <= TimeSpan.Zero) return "уже сброшен";
        if (d.TotalMinutes < 1) return "меньше минуты";
        if (d.TotalHours < 1) return $"{(int)d.TotalMinutes} мин";
        if (d.TotalDays < 1) return $"{(int)d.TotalHours} ч {d.Minutes} мин";
        return $"{(int)d.TotalDays} дн {d.Hours} ч";
    }

    public static string Ago(DateTimeOffset when, DateTimeOffset now)
    {
        var d = now - when;
        if (d.TotalMinutes < 1) return "только что";
        if (d.TotalHours < 1) return $"{(int)d.TotalMinutes} мин назад";
        if (d.TotalDays < 1) return $"{(int)d.TotalHours} ч назад";
        return $"{(int)d.TotalDays} дн назад";
    }

    public static string ResetClock(DateTimeOffset when, DateTimeOffset now)
    {
        var local = when.ToLocalTime();
        return (local.Date == now.ToLocalTime().Date)
            ? local.ToString("HH:mm", CultureInfo.InvariantCulture)
            : local.ToString("dd.MM HH:mm", CultureInfo.InvariantCulture);
    }

    public static string WindowLabel(double? minutes) => minutes switch
    {
        null => "Лимит",
        300 => "5 часов",
        1440 => "Сутки",
        10080 => "Неделя",
        43200 => "30 дней",
        < 60 => $"{minutes} мин",
        < 1440 => $"{minutes / 60:0.#} ч",
        _ => $"{minutes / 1440:0.#} дн",
    };

    /// <summary>Short caption for a meter on the taskbar strip.</summary>
    public static string MeterLabel(double? minutes) => minutes switch
    {
        null => "",
        300 => "5 ч",
        1440 => "сутки",
        10080 => "неделя",
        43200 => "30 дн",
        < 60 => $"{minutes} мин",
        < 1440 => $"{minutes / 60:0.#} ч",
        _ => $"{minutes / 1440:0.#} дн",
    };
}
