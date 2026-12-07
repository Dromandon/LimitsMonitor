using System.Text;
using System.Text.Json.Nodes;

namespace LMonitor;

/// <summary>
/// Codex (CLI or the desktop app) logs every session to ~/.codex/sessions/**/*.jsonl.
/// "token_count" events carry rate_limits.primary/secondary with used_percent,
/// window_minutes and resets_at. We read the newest one. Paid plans have primary = 5 hours and
/// secondary = week; the free plan has a single 30-day primary window.
/// </summary>
public static class CodexProvider
{
    public static ProviderSnapshot Read()
    {
        var snap = new ProviderSnapshot { Id = "codex", Title = "OpenAI Codex" };
        var sessions = Path.Combine(AppPaths.CodexHome, "sessions");
        if (!Directory.Exists(AppPaths.CodexHome))
        {
            snap.Status = ProviderStatus.NotInstalled;
            return snap;
        }
        if (!Directory.Exists(sessions))
        {
            snap.Message = "Пока нет сессий Codex.";
            return snap;
        }

        IEnumerable<FileInfo> files;
        try
        {
            files = new DirectoryInfo(sessions)
                .EnumerateFiles("*.jsonl", SearchOption.AllDirectories)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(8)
                .ToList();
        }
        catch (Exception ex)
        {
            snap.Status = ProviderStatus.Error;
            snap.Message = ex.Message;
            return snap;
        }

        foreach (var f in files)
        {
            var evt = FindLastRateLimits(f.FullName);
            if (evt is null) continue;
            Fill(snap, evt.Value.limits, evt.Value.timestamp ?? new DateTimeOffset(f.LastWriteTimeUtc));
            return snap;
        }

        snap.Message = "В журналах Codex пока нет данных о лимитах — отправьте Codex хотя бы один запрос.";
        return snap;
    }

    private static (JsonNode limits, DateTimeOffset? timestamp)? FindLastRateLimits(string path)
    {
        const int tailBytes = 4 * 1024 * 1024;
        string text;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > tailBytes) fs.Seek(-tailBytes, SeekOrigin.End);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            text = sr.ReadToEnd();
        }
        catch { return null; }

        var lines = text.Split('\n');
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i];
            if (!line.Contains("\"rate_limits\"", StringComparison.Ordinal)) continue;
            var node = J.Parse(line);
            var rl = node?["payload"]?["rate_limits"] ?? node?["rate_limits"];
            if (rl is not JsonObject) continue;
            if (rl["primary"] is null && rl["secondary"] is null) continue;
            return (rl, J.Time(node?["timestamp"]));
        }
        return null;
    }

    private static void Fill(ProviderSnapshot snap, JsonNode rl, DateTimeOffset measured)
    {
        var now = DateTimeOffset.Now;
        snap.MeasuredAt = measured;
        if (J.Str(rl["plan_type"]) is string plan) snap.Plan = "тариф " + plan;

        foreach (var key in new[] { "primary", "secondary" })
        {
            if (rl[key] is not JsonObject w || J.Num(w["used_percent"]) is not double used) continue;
            var reset = J.Time(w["resets_at"]);
            double remaining = reset is { } r && r <= now ? 100 : Math.Clamp(100 - used, 0, 100);
            var minutes = J.Num(w["window_minutes"]);
            snap.Windows.Add(new QuotaWindow(Fmt.WindowLabel(minutes), remaining,
                reset is { } rr && rr > now ? rr : null, minutes));
        }

        if (J.Str(rl["rate_limit_reached_type"]) is string reached)
            snap.Message = "Лимит исчерпан: " + reached;

        snap.Status = snap.Windows.Count > 0 ? ProviderStatus.Ready : ProviderStatus.NoData;
    }
}
