using System.Globalization;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LMonitor;

public sealed record EgressProbe(string Service, string? Country, string? Ip, string? Error, bool Simulated = false)
{
    public bool Ok => Country is not null;
}

/// <summary>What Cloudflare reports for each host. ClaudeApi is api.anthropic.com, where Claude Code sends requests.</summary>
public sealed record EgressReport(EgressProbe Claude, EgressProbe ClaudeApi, EgressProbe ChatGpt, IReadOnlyList<string> VpnAdapters, DateTimeOffset CheckedAt)
{
    public IEnumerable<EgressProbe> All => new[] { ClaudeApi, Claude, ChatGpt };
    public IEnumerable<EgressProbe> Anthropic => new[] { ClaudeApi, Claude };
}

public sealed class AppConfig
{
    /// <summary>Countries from which Claude / ChatGPT are not available (ISO-3166 alpha-2).</summary>
    public List<string> BlockedCountries { get; set; } = new() { "RU", "BY", "CN", "HK", "MO", "IR", "KP", "SY", "CU" };
    public bool EgressCheck { get; set; } = true;
    public int RefreshSeconds { get; set; } = 60;
    public int EgressSeconds { get; set; } = 120;
    /// <summary>Start with Windows. The tray app enforces it itself (see TrayApp).</summary>
    public bool Autostart { get; set; } = true;
    /// <summary>Show the strip embedded in the Windows taskbar.</summary>
    public bool TaskbarStrip { get; set; } = true;
    /// <summary>Strip look: table, rings, pills, numbers, minimal (see TaskbarStrip.Styles).</summary>
    public string StripStyle { get; set; } = "table";
    /// <summary>
    /// Which limits the strip shows for each service: "both" (5 hours and week), "short" (5 hours),
    /// "long" (week, or 30 days on Codex Free) or "tightest" (whichever of the two has less left).
    /// A service that has only one of them shows that one.
    /// </summary>
    public string StripLimits { get; set; } = "both";
    /// <summary>Services hidden from the strip, the popup and the tray tooltip: claude, codex, antigravity.</summary>
    public List<string> HiddenProviders { get; set; } = new();

    /// <summary>Limit choices for <see cref="StripLimits"/>, with their menu names.</summary>
    public static readonly (string Id, string Name)[] LimitModes =
    {
        ("both", "5 часов и неделя"),
        ("short", "Только 5-часовые"),
        ("long", "Только недельные"),
        ("tightest", "Самый жёсткий из двух"),
    };

    public bool IsShown(string providerId) =>
        !HiddenProviders.Any(h => string.Equals(h, providerId, StringComparison.OrdinalIgnoreCase));

    public List<ProviderSnapshot> Shown(IEnumerable<ProviderSnapshot> snaps) => snaps.Where(s => IsShown(s.Id)).ToList();

    /// <summary>A copy with another strip style (for previews).</summary>
    public AppConfig WithStyle(string style)
    {
        var c = (AppConfig)MemberwiseClone();
        c.StripStyle = style;
        return c;
    }

    /// <summary>Close Claude when Anthropic sees us from a blocked country (or the VPN adapter disappears).</summary>
    public bool LeakGuard { get; set; } = true;
    /// <summary>Treat the VPN adapter disappearing as a leak right away, before any probe confirms it.</summary>
    public bool KillOnVpnDrop { get; set; } = true;
    /// <summary>How often the guard asks Cloudflare which country it sees, in seconds.</summary>
    public int GuardSeconds { get; set; } = 15;
    /// <summary>Process names (without .exe) the guard closes. "claude" = Claude Desktop and Claude Code CLI.</summary>
    public List<string> GuardProcessNames { get; set; } = new() { "claude" };

    public void Save()
    {
        try { J.WriteAtomic(AppPaths.ConfigFile, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true })); } catch { }
    }

    public static AppConfig Load()
    {
        var path = AppPaths.ConfigFile;
        try
        {
            if (File.Exists(path))
            {
                var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path)) ?? new AppConfig();
                cfg.GuardSeconds = Math.Clamp(cfg.GuardSeconds, 5, 300);
                return cfg;
            }
        }
        catch { }
        var fresh = new AppConfig();
        fresh.Save();
        return fresh;
    }

    public bool IsBlocked(string? country) =>
        country is not null && BlockedCountries.Any(c => string.Equals(c, country, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Which country do Claude and ChatGPT see us from? All three hosts sit behind Cloudflare, and
/// /cdn-cgi/trace returns a plain-text "loc=XX" line. Also lists active VPN-like adapters.
/// </summary>
public static partial class Egress
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(4),
        // A fresh connection every time: a pooled connection opened through the VPN
        // would keep reporting the VPN's country after the route has changed.
        PooledConnectionLifetime = TimeSpan.Zero,
        PooledConnectionIdleTimeout = TimeSpan.FromMilliseconds(1),
    })
    { Timeout = TimeSpan.FromSeconds(6) };

    static Egress() => Http.DefaultRequestHeaders.UserAgent.ParseAdd("LMonitor/0.2");

    /// <summary>When set, every probe reports this country (used by the guard test).</summary>
    public static volatile string? SimulatedCountry;

    public static async Task<EgressReport> CheckAsync()
    {
        var api = Probe("Claude API", "https://api.anthropic.com/cdn-cgi/trace");
        var claude = Probe("Claude", "https://claude.ai/cdn-cgi/trace");
        var chatgpt = Probe("ChatGPT", "https://chatgpt.com/cdn-cgi/trace");
        await Task.WhenAll(api, claude, chatgpt);
        return new EgressReport(claude.Result, api.Result, chatgpt.Result, VpnAdapters(), DateTimeOffset.Now);
    }

    private static async Task<EgressProbe> Probe(string service, string url)
    {
        if (SimulatedCountry is { } sim) return new(service, sim, "симуляция", null, Simulated: true);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.ConnectionClose = true;
            using var resp = await Http.SendAsync(req);
            if ((int)resp.StatusCode == 429) return new(service, null, null, "слишком часто (429)");
            if (!resp.IsSuccessStatusCode) return new(service, null, null, $"HTTP {(int)resp.StatusCode}");
            var (loc, ip) = ParseTrace(await resp.Content.ReadAsStringAsync());
            return loc is null ? new(service, null, ip, "непонятный ответ") : new(service, loc, ip, null);
        }
        catch (TaskCanceledException) { return new(service, null, null, "таймаут"); }
        catch (HttpRequestException) { return new(service, null, null, "нет соединения"); }
        catch (Exception ex) { return new(service, null, null, ex.Message); }
    }

    /// <summary>Parses Cloudflare's /cdn-cgi/trace body: "key=value" lines, we need loc and ip.</summary>
    public static (string? loc, string? ip) ParseTrace(string text)
    {
        string? loc = null, ip = null;
        foreach (var line in text.Split('\n'))
        {
            var kv = line.Trim().Split('=', 2);
            if (kv.Length != 2) continue;
            if (kv[0] == "loc" && kv[1].Trim().Length == 2) loc = kv[1].Trim().ToUpperInvariant();
            if (kv[0] == "ip") ip = kv[1].Trim();
        }
        return (loc, ip);
    }

    [GeneratedRegex(@"vpn|tap-|\btun\b|wintun|wireguard|openvpn|browsec|outline|amnezia|v2ray|xray|hiddify|nekoray|nekobox|sing-?box|clash|warp|proton|nordlynx|nord|expressvpn|surfshark|windscribe|mullvad|tunnel|happ|karing|throne",
        RegexOptions.IgnoreCase)]
    private static partial Regex VpnNameRegex();

    public static List<string> VpnAdapters()
    {
        var list = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                bool vpn = ni.NetworkInterfaceType == NetworkInterfaceType.Ppp ||
                           VpnNameRegex().IsMatch(ni.Name) || VpnNameRegex().IsMatch(ni.Description);
                // Descriptions are readable ("sing-tun Tunnel #71"); names are often GUID-like.
                if (vpn) list.Add(string.IsNullOrWhiteSpace(ni.Description) ? ni.Name : ni.Description);
            }
        }
        catch { }
        return list;
    }

    public static string CountryName(string code)
    {
        try { return new RegionInfo(code).DisplayName; } catch { return code; }
    }
}
