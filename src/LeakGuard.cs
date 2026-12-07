using System.Diagnostics;

namespace LMonitor;

/// <summary>
/// VPN leak guard. A leak is either
///  * Cloudflare reporting a blocked country for api.anthropic.com or claude.ai, or
///  * the VPN adapter disappearing (traffic falls back to the normal connection at that moment),
///    when <see cref="AppConfig.KillOnVpnDrop"/> is on.
/// On a leak it closes every process named in <see cref="AppConfig.GuardProcessNames"/> (Claude Desktop
/// and Claude Code are both "claude.exe") and keeps closing them every 1.5 s until both Anthropic
/// hosts report an allowed country again. A failed probe (no network, timeout, 429) never ends a leak.
///
/// No UI and no timers of its own besides the watchdog, so the whole state machine is covered by
/// "LMonitor.exe --guard-selftest". Events are raised on the caller's or a pool thread.
/// </summary>
public sealed class LeakGuard : IDisposable
{
    public enum GuardState { Unknown, Ok, Leak }

    private readonly Func<AppConfig> _config;
    private readonly Func<IReadOnlyList<string>, int> _kill;
    private readonly object _lock = new();
    private System.Threading.Timer? _watchdog;
    private bool _hadVpnAdapter;

    public GuardState State { get; private set; } = GuardState.Unknown;
    public string? Reason { get; private set; }
    public DateTimeOffset? LeakSince { get; private set; }
    public int KilledTotal => _killedTotal;
    private int _killedTotal;

    /// <summary>(reason, processes closed right away)</summary>
    public event Action<string, int>? LeakStarted;
    public event Action? LeakEnded;

    public LeakGuard(Func<AppConfig> config, Func<IReadOnlyList<string>, int> kill)
    {
        _config = config;
        _kill = kill;
    }

    /// <summary>Feed every egress report here.</summary>
    public void OnEgress(EgressReport r)
    {
        var cfg = _config();
        if (!cfg.LeakGuard) { Exit(); State = GuardState.Unknown; return; }

        var bad = r.Anthropic.FirstOrDefault(p => cfg.IsBlocked(p.Country));
        if (bad is not null)
        {
            Enter($"{bad.Service} видит вас из страны {Egress.CountryName(bad.Country!)} ({bad.Country})" +
                  (bad.Simulated ? " — ТЕСТ" : ""));
            return;
        }

        // Only a positive answer from BOTH Anthropic hosts ends a leak; an error proves nothing.
        if (r.Anthropic.All(p => p.Ok))
        {
            Exit();
            State = GuardState.Ok;
        }
        else if (State != GuardState.Leak)
        {
            State = GuardState.Unknown;
        }
    }

    /// <summary>Feed the current list of VPN adapters here (cheap; call it often and on network change).</summary>
    public void OnAdapters(IReadOnlyList<string> adapters)
    {
        var cfg = _config();
        bool has = adapters.Count > 0;
        bool dropped;
        lock (_lock)
        {
            dropped = _hadVpnAdapter && !has;
            _hadVpnAdapter = has;
        }
        if (dropped && cfg.LeakGuard && cfg.KillOnVpnDrop)
            Enter("VPN-адаптер пропал — трафик пошёл мимо VPN");
    }

    private void Enter(string reason)
    {
        bool first;
        lock (_lock)
        {
            first = State != GuardState.Leak;
            State = GuardState.Leak;
            Reason = reason;
            if (first) LeakSince = DateTimeOffset.Now;
            _watchdog ??= new System.Threading.Timer(_ => Sweep(), null, 1500, 1500);
        }
        int n = Sweep();
        if (first) LeakStarted?.Invoke(reason, n);
    }

    private void Exit()
    {
        bool was;
        lock (_lock)
        {
            was = State == GuardState.Leak;
            _watchdog?.Dispose();
            _watchdog = null;
            if (was) { State = GuardState.Ok; Reason = null; LeakSince = null; }
        }
        if (was) LeakEnded?.Invoke();
    }

    private int Sweep()
    {
        int n;
        try { n = _kill(_config().GuardProcessNames); } catch { n = 0; }
        Interlocked.Add(ref _killedTotal, n);
        return n;
    }

    /// <summary>Kills every process with one of the given names (and its child processes).</summary>
    public static int KillByName(IReadOnlyList<string> names)
    {
        int killed = 0, self = Environment.ProcessId;
        foreach (var raw in names)
        {
            var name = raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? raw[..^4] : raw;
            if (string.IsNullOrWhiteSpace(name)) continue;
            foreach (var p in Process.GetProcessesByName(name))
            {
                using (p)
                {
                    if (p.Id == self) continue;
                    try { p.Kill(entireProcessTree: true); killed++; } catch { /* already gone or no access */ }
                }
            }
        }
        return killed;
    }

    public void Dispose()
    {
        lock (_lock) { _watchdog?.Dispose(); _watchdog = null; }
    }
}
