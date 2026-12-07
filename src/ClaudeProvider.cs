using System.Text;
using System.Text.Json.Nodes;

namespace LMonitor;

/// <summary>
/// Claude Code passes a JSON blob to the statusLine command on every refresh. It contains
/// rate_limits.five_hour / seven_day with used_percentage and resets_at. The hook below stores
/// them in a cache file, and the tray app reads that file. No tokens or network calls needed.
/// </summary>
public static class ClaudeProvider
{
    /// <summary>Entry point for "LMonitor.exe --statusline" (called by Claude Code).</summary>
    public static int RunStatusLineHook()
    {
        string raw;
        try
        {
            using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            raw = stdin.ReadToEnd();
        }
        catch { return 0; }

        var data = J.Parse(raw);
        string line = "Claude";
        if (data is not null)
        {
            var model = J.Str(data["model"]?["display_name"]) ?? "Claude";
            line = model;
            var rl = data["rate_limits"];
            var five = rl?["five_hour"];
            var seven = rl?["seven_day"];
            if (five is not null || seven is not null)
            {
                var payload = new JsonObject
                {
                    ["recordedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                    ["model"] = model,
                    ["fiveHour"] = WindowJson(five),
                    ["sevenDay"] = WindowJson(seven),
                };
                try { J.WriteAtomic(AppPaths.ClaudeCache, payload.ToJsonString()); } catch { /* never break Claude's UI */ }

                var parts = new List<string> { model };
                if (J.Num(five?["used_percentage"]) is double u5) parts.Add($"5ч: осталось {100 - u5:0}%");
                if (J.Num(seven?["used_percentage"]) is double u7) parts.Add($"неделя: {100 - u7:0}%");
                line = string.Join(" · ", parts);
            }
        }

        try
        {
            using var stdout = Console.OpenStandardOutput();
            var bytes = new UTF8Encoding(false).GetBytes(line);
            stdout.Write(bytes, 0, bytes.Length);
        }
        catch { }
        return 0;
    }

    private static JsonObject? WindowJson(JsonNode? w)
    {
        if (w is null) return null;
        var o = new JsonObject { ["usedPercentage"] = J.Num(w["used_percentage"]) };
        if (J.Time(w["resets_at"]) is DateTimeOffset t) o["resetsAt"] = t.ToUnixTimeSeconds();
        return o;
    }

    public static ProviderSnapshot Read()
    {
        var snap = new ProviderSnapshot { Id = "claude", Title = "Claude Code" };
        var path = AppPaths.ClaudeCache;
        if (!File.Exists(path))
        {
            snap.Status = ProviderStatus.NoData;
            snap.Message = "Пока нет данных. Они появятся после первого ответа Claude Code " +
                           "(нужна строка состояния — меню «Подключить Claude Code»).";
            return snap;
        }

        JsonNode? node;
        try { node = J.Parse(File.ReadAllText(path)); } catch { node = null; }
        if (node is null)
        {
            snap.Status = ProviderStatus.Error;
            snap.Message = "Не удалось прочитать кэш.";
            return snap;
        }

        var now = DateTimeOffset.Now;
        snap.MeasuredAt = J.Time(node["recordedAt"]);
        snap.Plan = J.Str(node["model"]);
        AddWindow(snap, "5 часов", 300, node["fiveHour"], now);
        AddWindow(snap, "Неделя", 10080, node["sevenDay"], now);
        snap.Status = snap.Windows.Count > 0 ? ProviderStatus.Ready : ProviderStatus.NoData;
        if (snap.Windows.Count == 0) snap.Message = "В кэше нет лимитов.";
        return snap;
    }

    private static void AddWindow(ProviderSnapshot snap, string label, double minutes, JsonNode? w, DateTimeOffset now)
    {
        if (w is null || J.Num(w["usedPercentage"]) is not double used) return;
        var reset = J.Time(w["resetsAt"]);
        // The window has already rolled over since the last measurement: the full quota is back.
        double remaining = reset is { } r && r <= now ? 100 : Math.Clamp(100 - used, 0, 100);
        snap.Windows.Add(new QuotaWindow(label, remaining, reset is { } rr && rr > now ? rr : null, minutes));
    }
}
