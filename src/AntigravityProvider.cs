using System.Management;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LMonitor;

/// <summary>
/// Antigravity runs a local "language_server.exe" that serves a Connect/JSON API on 127.0.0.1.
/// RetrieveUserQuotaSummary returns the account's quota buckets: per model group a 5-hour and a
/// weekly limit (window "5h" / "weekly", remainingFraction, resetTime). Older builds lack it; then
/// GetUserStatus gives per-model quota info (5-hour only). GetUserStatus also has the plan name.
/// The server needs the CSRF token it was launched with (discovery file or command line). Works
/// only while Antigravity is running, so the last good result is cached on disk.
/// </summary>
public static partial class AntigravityProvider
{
    private const string StatusMethod = "/exa.language_server_pb.LanguageServerService/GetUserStatus";
    private const string SummaryMethod = "/exa.language_server_pb.LanguageServerService/RetrieveUserQuotaSummary";

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(2),
        UseProxy = false,
        UseCookies = false,
        AllowAutoRedirect = false,
        // The language server uses a self-signed certificate. We only ever talk to 127.0.0.1.
        SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
    })
    { Timeout = TimeSpan.FromSeconds(4) };

    public static bool IsInstalled =>
        Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Antigravity")) ||
        Directory.Exists(Path.Combine(AppPaths.Home, ".gemini", "antigravity"));

    public static async Task<ProviderSnapshot> ReadAsync(bool verbose = false, Action<string>? log = null)
    {
        var snap = new ProviderSnapshot { Id = "antigravity", Title = "Antigravity" };
        if (!IsInstalled)
        {
            snap.Status = ProviderStatus.NotInstalled;
            return snap;
        }

        var servers = FindServers();
        log?.Invoke($"language servers: {servers.Count}");
        string? lastError = null;
        foreach (var (token, urls) in servers)
        {
            foreach (var baseUrl in urls)
            {
                try
                {
                    var summaryJson = await CallAsync(baseUrl + SummaryMethod, token);
                    log?.Invoke($"{baseUrl} summary -> {(summaryJson is null ? "no json" : summaryJson.Length + " chars")}");
                    if (verbose && summaryJson is not null) log?.Invoke("summary raw: " + Truncate(summaryJson, 1200));
                    var statusJson = await CallAsync(baseUrl + StatusMethod, token);
                    log?.Invoke($"{baseUrl} status -> {(statusJson is null ? "no json" : statusJson.Length + " chars")}");
                    if (summaryJson is null && statusJson is null) continue;

                    var summary = summaryJson is null ? null : ParseSummary(summaryJson);
                    var status = statusJson is null ? null : Parse(statusJson);
                    var parsed = summary is { Windows.Count: > 0 } ? summary : status;
                    if (parsed is null || parsed.Windows.Count == 0) { lastError = "Ответ без квот"; continue; }
                    parsed.Plan ??= status?.Plan;
                    SaveCache(parsed);
                    return parsed;
                }
                catch (Exception ex) { lastError = ex.Message; log?.Invoke($"{baseUrl} -> {ex.GetType().Name}: {ex.Message}"); }
            }
        }

        var cached = LoadCache();
        if (cached is not null)
        {
            cached.Message = servers.Count == 0
                ? "Antigravity не запущен — показаны последние известные данные."
                : "Не удалось обновить — показаны последние известные данные.";
            return cached;
        }

        snap.Status = servers.Count == 0 ? ProviderStatus.NoData : ProviderStatus.Error;
        snap.Message = servers.Count == 0
            ? "Запустите Antigravity — квоты читаются из его локального сервера."
            : "Не удалось получить квоты" + (lastError is null ? "." : $": {lastError}");
        return snap;
    }

    private static async Task<string?> CallAsync(string url, string token)
    {
        // Antigravity 2.x takes an empty request; older builds wanted IDE metadata.
        string[] bodies = { "{}", """{"metadata":{"ideName":"antigravity","extensionName":"antigravity","locale":"en"}}""" };
        foreach (var body in bodies)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.Add("X-Codeium-Csrf-Token", token);
            req.Headers.Add("Connect-Protocol-Version", "1");
            req.Content = new StringContent(body, Encoding.UTF8);
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var resp = await Http.SendAsync(req);
            var text = await resp.Content.ReadAsStringAsync();
            if (resp.IsSuccessStatusCode && text.TrimStart().StartsWith('{')) return text;
            if ((int)resp.StatusCode != 400) return null; // 400 = wrong body shape, try the other one
        }
        return null;
    }

    /// <summary>
    /// RetrieveUserQuotaSummary: { response: { groups: [{ displayName, buckets: [{ bucketId, window,
    /// remainingFraction, resetTime, disabled }] }], buckets: [...] } }.
    /// </summary>
    public static ProviderSnapshot ParseSummary(string json)
    {
        var snap = new ProviderSnapshot { Id = "antigravity", Title = "Antigravity", MeasuredAt = DateTimeOffset.Now };
        var root = J.Parse(json);
        var resp = root?["response"] ?? root;
        var sets = new List<(string? group, JsonArray buckets)>();
        if (resp?["groups"] is JsonArray groups)
            foreach (var g in groups)
                if (g?["buckets"] is JsonArray b && b.Count > 0) sets.Add((J.Str(g["displayName"]), b));
        if (resp?["buckets"] is JsonArray top && top.Count > 0) sets.Add((null, top));
        bool manyGroups = sets.Count(s => s.group is not null) > 1;

        var now = DateTimeOffset.Now;
        var seen = new HashSet<string>();
        foreach (var (group, buckets) in sets)
        {
            foreach (var b in buckets.OfType<JsonObject>())
            {
                if (b["disabled"] is JsonValue dv && dv.TryGetValue<bool>(out var disabled) && disabled) continue;
                // Top-level buckets may repeat the ones inside groups.
                if (J.Str(b["bucketId"]) is string id && !seen.Add(id)) continue;
                var minutes = WindowMinutes(J.Str(b["window"]));
                var label = minutes is not null ? Fmt.WindowLabel(minutes)
                          : J.Str(b["displayName"]) ?? J.Str(b["window"]) ?? "Лимит";
                if (manyGroups && group is not null) label = $"{ShortGroup(group)} · {label}";
                // proto3 JSON omits zero values: no remainingFraction means 0 left, unless the bucket
                // counts an absolute amount instead (no percentage then).
                double? pct = J.Num(b["remainingFraction"]) is double f ? f * 100
                            : b["remainingAmount"] is null ? 0 : null;
                var reset = J.Time(b["resetTime"]);
                snap.Windows.Add(new QuotaWindow(label, pct is double p ? Math.Clamp(p, 0, 100) : null,
                    reset is { } r && r > now ? r : null, minutes));
            }
        }
        snap.Windows = snap.Windows.OrderBy(w => w.Minutes ?? double.MaxValue).ThenBy(w => w.Label).ToList();
        snap.Status = snap.Windows.Count > 0 ? ProviderStatus.Ready : ProviderStatus.NoData;
        return snap;
    }

    [GeneratedRegex(@"^(\d+)\s*(m|min|h|d|w)$", RegexOptions.IgnoreCase)]
    private static partial Regex WindowRegex();

    /// <summary>"5h" → 300, "weekly" → 10080 and so on; null when unknown.</summary>
    private static double? WindowMinutes(string? window)
    {
        if (window is null) return null;
        switch (window.Trim().ToLowerInvariant())
        {
            case "hourly": return 60;
            case "daily": return 1440;
            case "weekly": return 10080;
            case "monthly": return 43200;
        }
        var m = WindowRegex().Match(window.Trim());
        if (!m.Success) return null;
        double n = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        return m.Groups[2].Value.ToLowerInvariant() switch { "h" => n * 60, "d" => n * 1440, "w" => n * 10080, _ => n };
    }

    /// <summary>"Gemini Models" → "Gemini".</summary>
    private static string ShortGroup(string group)
    {
        var s = Regex.Replace(group, @"\s+models?$", "", RegexOptions.IgnoreCase).Trim();
        return s.Length > 0 ? s : group;
    }

    /// <summary>GetUserStatus: per-model quotaInfo (older builds; also the plan name).</summary>
    public static ProviderSnapshot Parse(string json)
    {
        var snap = new ProviderSnapshot { Id = "antigravity", Title = "Antigravity", MeasuredAt = DateTimeOffset.Now };
        var root = J.Parse(json);
        var found = new List<(string label, double frac, DateTimeOffset? reset)>();
        Walk(root, found);
        snap.Plan = FindString(root, "planName");

        var now = DateTimeOffset.Now;
        // Variants of one model ("Gemini 4 Hydrogen (High)", "(Low)", ...) share a single quota:
        // collapse entries with identical fraction and reset time into one row.
        foreach (var g in found.DistinctBy(f => f.label).GroupBy(f => (f.frac, f.reset)))
        {
            var labels = g.Select(x => x.label).ToList();
            snap.Windows.Add(new QuotaWindow(GroupLabel(labels), Math.Clamp(g.Key.frac * 100, 0, 100),
                g.Key.reset is { } r && r > now ? r : null));
        }
        // Most constrained first, then by name.
        snap.Windows = snap.Windows.OrderBy(w => w.RemainingPercent).ThenBy(w => w.Label).ToList();
        snap.Status = snap.Windows.Count > 0 ? ProviderStatus.Ready : ProviderStatus.NoData;
        return snap;
    }

    private static void Walk(JsonNode? n, List<(string, double, DateTimeOffset?)> acc)
    {
        switch (n)
        {
            case JsonObject o:
                // Skip models that are disabled on this plan (they come with an empty quotaInfo).
                if (o["quotaInfo"] is JsonObject q && q.Count > 0 &&
                    !(o["disabled"] is JsonValue dv && dv.TryGetValue<bool>(out var disabled) && disabled))
                {
                    var label = J.Str(o["label"]) ?? J.Str(o["displayName"]) ??
                                J.Str(o["modelOrAlias"]?["model"]) ?? J.Str(o["model"]) ?? "Модель";
                    // proto3 JSON omits zero values: quotaInfo without remainingFraction means 0 left.
                    var frac = J.Num(q["remainingFraction"]) ?? 0;
                    acc.Add((label, frac, J.Time(q["resetTime"])));
                }
                foreach (var kv in o) Walk(kv.Value, acc);
                break;
            case JsonArray a:
                foreach (var item in a) Walk(item, acc);
                break;
        }
    }

    private static string? FindString(JsonNode? n, string key)
    {
        switch (n)
        {
            case JsonObject o:
                if (J.Str(o[key]) is string s) return s;
                foreach (var kv in o) if (FindString(kv.Value, key) is string r) return r;
                break;
            case JsonArray a:
                foreach (var item in a) if (FindString(item, key) is string r) return r;
                break;
        }
        return null;
    }

    // ---- cache -------------------------------------------------------------------------------

    private sealed record CacheDto(string? Plan, DateTimeOffset? MeasuredAt, List<QuotaWindow> Windows);

    private static void SaveCache(ProviderSnapshot s)
    {
        try { J.WriteAtomic(AppPaths.AntigravityCache, JsonSerializer.Serialize(new CacheDto(s.Plan, s.MeasuredAt, s.Windows))); }
        catch { }
    }

    private static ProviderSnapshot? LoadCache()
    {
        try
        {
            if (!File.Exists(AppPaths.AntigravityCache)) return null;
            var dto = JsonSerializer.Deserialize<CacheDto>(File.ReadAllText(AppPaths.AntigravityCache));
            if (dto is null || dto.Windows.Count == 0) return null;
            var now = DateTimeOffset.Now;
            return new ProviderSnapshot
            {
                Id = "antigravity", Title = "Antigravity", Plan = dto.Plan, MeasuredAt = dto.MeasuredAt,
                Status = ProviderStatus.Ready,
                // A window whose reset time has passed is full again.
                Windows = dto.Windows.Select(w => w.ResetsAt is { } r && r <= now ? w with { RemainingPercent = 100, ResetsAt = null } : w).ToList(),
            };
        }
        catch { return null; }
    }

    private static string GroupLabel(List<string> labels)
    {
        if (labels.Count == 1) return labels[0];
        var prefix = labels.Aggregate((a, b) =>
        {
            int i = 0;
            while (i < a.Length && i < b.Length && a[i] == b[i]) i++;
            return a[..i];
        }).TrimEnd(' ', '(', '-', '·');
        return prefix.Length >= 4 ? prefix : string.Join(", ", labels.Take(3)) + (labels.Count > 3 ? "…" : "");
    }

    // ---- server discovery --------------------------------------------------------------------

    /// <summary>Returns (csrf token, candidate base URLs) for each running language server.</summary>
    private static List<(string token, List<string> urls)> FindServers()
    {
        var result = new List<(string, List<string>)>();

        // Antigravity 2.x: the token arrives over stdin, but the server writes a discovery file
        // ~/.gemini/antigravity/daemon/hub_*.json = { pid, httpsPort, httpPort, lsVersion, csrfToken }.
        var daemonDir = Path.Combine(AppPaths.Home, ".gemini", "antigravity", "daemon");
        try
        {
            if (Directory.Exists(daemonDir))
            {
                var files = new DirectoryInfo(daemonDir).GetFiles("hub_*.json")
                    .OrderByDescending(f => f.LastWriteTimeUtc).Take(10);
                foreach (var f in files)
                {
                    var n = J.Parse(File.ReadAllText(f.FullName));
                    var token = J.Str(n?["csrfToken"]);
                    if (token is null || J.Num(n?["pid"]) is not double pid || !IsLanguageServer((int)pid)) continue;
                    var urls = new List<string>();
                    if (J.Num(n?["httpPort"]) is double hp && hp > 0) urls.Add($"http://127.0.0.1:{(int)hp}");
                    if (J.Num(n?["httpsPort"]) is double sp && sp > 0) urls.Add($"https://127.0.0.1:{(int)sp}");
                    if (urls.Count > 0) result.Add((token, urls));
                }
            }
        }
        catch { }
        if (result.Count > 0) return result;

        // Older builds: --csrf_token on the command line, port found from the TCP table.
        foreach (var (pid, token) in FindLanguageServersByCommandLine())
        {
            var urls = ListeningPorts(pid).SelectMany(p => new[] { $"https://127.0.0.1:{p}", $"http://127.0.0.1:{p}" }).ToList();
            if (urls.Count > 0) result.Add((token, urls));
        }
        return result;
    }

    private static bool IsLanguageServer(int pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return p.ProcessName.StartsWith("language_server", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    [GeneratedRegex(@"--csrf_token[=\s]+""?([A-Za-z0-9_\-]+)")]
    private static partial Regex CsrfRegex();

    private static List<(int pid, string token)> FindLanguageServersByCommandLine()
    {
        var result = new List<(int, string)>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name LIKE 'language_server%'");
            foreach (ManagementObject mo in searcher.Get())
            {
                var cmd = mo["CommandLine"] as string ?? "";
                if (!cmd.Contains("antigravity", StringComparison.OrdinalIgnoreCase)) continue;
                var m = CsrfRegex().Match(cmd);
                if (m.Success) result.Add((Convert.ToInt32(mo["ProcessId"]), m.Groups[1].Value));
            }
        }
        catch { }
        return result;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int af, int tableClass, uint reserved);

    /// <summary>TCP ports in LISTEN state owned by the given process (IPv4).</summary>
    private static List<int> ListeningPorts(int pid)
    {
        const int AF_INET = 2, TCP_TABLE_OWNER_PID_LISTENER = 3;
        var ports = new List<int>();
        int size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_LISTENER, 0);
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buf, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_LISTENER, 0) != 0) return ports;
            int count = Marshal.ReadInt32(buf);
            const int rowSize = 24; // 6 DWORDs: state, localAddr, localPort, remoteAddr, remotePort, pid
            for (int i = 0; i < count; i++)
            {
                var row = buf + 4 + i * rowSize;
                int owner = Marshal.ReadInt32(row, 20);
                if (owner != pid) continue;
                int raw = Marshal.ReadInt32(row, 8);
                ports.Add(((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF));
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return ports.Distinct().ToList();
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
