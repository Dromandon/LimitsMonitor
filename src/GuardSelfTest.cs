using System.Diagnostics;

namespace LMonitor;

/// <summary>
/// "LMonitor.exe --guard-selftest [outDir]": exercises the leak guard end to end without a real
/// leak. Logic with fake probe reports; real process killing on a throw-away copy of PING.EXE
/// (never on Claude); live probes of the real hosts; PNGs of the warning and the strip.
/// Exit code 0 only when every check passed.
/// </summary>
internal static class GuardSelfTest
{
    private static int _failed, _passed;

    private static void Check(bool ok, string what)
    {
        if (ok) _passed++; else _failed++;
        Program.Print((ok ? "  PASS  " : "  FAIL  ") + what);
    }

    private static EgressProbe P(string service, string? country, string? error = null) => new(service, country, null, country is null ? error ?? "таймаут" : null);
    private static EgressReport R(string? api, string? web) =>
        new(P("Claude", web), P("Claude API", api), P("ChatGPT", web ?? api), Array.Empty<string>(), DateTimeOffset.Now);

    public static int Run(string outDir)
    {
        Directory.CreateDirectory(outDir);

        Program.Print("1. Разбор ответа Cloudflare");
        const string sample = "fl=123f45\nh=api.anthropic.com\nip=203.0.113.7\nts=1796600000.1\nvisit_scheme=https\nuag=LMonitor/0.2\ncolo=DME\nsliver=none\nhttp=http/1.1\nloc=RU\ntls=TLSv1.3\nsni=plaintext\nwarp=off\ngateway=off\nrbi=off\nkex=X25519\n";
        Check(Egress.ParseTrace(sample) == ("RU", "203.0.113.7"), "loc=RU и ip из настоящего формата ответа");
        Check(Egress.ParseTrace(sample.Replace("loc=RU", "loc=fr")).loc == "FR", "регистр букв не важен");
        Check(Egress.ParseTrace("ip=1.2.3.4\n").loc is null, "нет loc — страна неизвестна, а не «разрешена»");
        Check(Egress.ParseTrace("loc=RUS\n").loc is null, "мусор в loc не принимается");

        Program.Print("2. Список заблокированных стран");
        var cfg = new AppConfig { GuardProcessNames = new() { "lmguard-dummy" } };
        Check(cfg.IsBlocked("RU") && cfg.IsBlocked("ru") && cfg.IsBlocked("BY"), "RU / ru / BY — заблокированы");
        Check(!cfg.IsBlocked("FR") && !cfg.IsBlocked(null), "FR и «неизвестно» — не считаются утечкой сами по себе");

        Program.Print("3. Логика защиты (поддельные ответы, без процессов)");
        int kills = 0, starts = 0, ends = 0;
        using (var g = new LeakGuard(() => cfg, _ => { Interlocked.Increment(ref kills); return 0; }))
        {
            g.LeakStarted += (_, _) => starts++;
            g.LeakEnded += () => ends++;

            g.OnEgress(R("FR", "FR"));
            Check(g.State == LeakGuard.GuardState.Ok && starts == 0 && kills == 0, "FR/FR → всё в порядке, ничего не закрыто");

            g.OnEgress(R("RU", "FR"));
            Check(g.State == LeakGuard.GuardState.Leak && starts == 1 && kills >= 1, "API видит RU (сайт — FR) → утечка, Claude закрыт сразу");

            g.OnEgress(R("FR", "RU"));
            Check(g.State == LeakGuard.GuardState.Leak && starts == 1, "сайт видит RU → утечка продолжается, повторной тревоги нет");

            g.OnEgress(R(null, null));
            Check(g.State == LeakGuard.GuardState.Leak && ends == 0, "сеть пропала (ошибки) → утечка НЕ снимается");

            g.OnEgress(R("FR", null));
            Check(g.State == LeakGuard.GuardState.Leak && ends == 0, "только один хост ответил FR → утечка НЕ снимается");

            int before = kills;
            Thread.Sleep(3300);
            Check(kills >= before + 2, $"сторож закрывает процессы каждые 1,5 с, пока идёт утечка (вызовов: {kills - before})");

            g.OnEgress(R("FR", "FR"));
            Check(g.State == LeakGuard.GuardState.Ok && ends == 1, "оба хоста видят FR → утечка снята, зелёное сообщение");
            before = kills;
            Thread.Sleep(2000);
            Check(kills == before, "после снятия утечки сторож остановлен");

            g.OnAdapters(new[] { "sing-tun Tunnel" });
            g.OnAdapters(Array.Empty<string>());
            Check(g.State == LeakGuard.GuardState.Leak && starts == 2, "VPN-адаптер пропал → утечка сразу, ещё до проверки страны");
            g.OnAdapters(Array.Empty<string>());
            Check(starts == 2, "адаптера по-прежнему нет → повторной тревоги нет");
            g.OnEgress(R("FR", "FR"));
            Check(g.State == LeakGuard.GuardState.Ok, "VPN снова работает (FR/FR) → снято");

            cfg.KillOnVpnDrop = false;
            g.OnAdapters(new[] { "sing-tun Tunnel" });
            g.OnAdapters(Array.Empty<string>());
            Check(g.State == LeakGuard.GuardState.Ok && starts == 2, "с KillOnVpnDrop=false пропажа адаптера сама по себе не тревога");
            cfg.KillOnVpnDrop = true;

            cfg.LeakGuard = false;
            g.OnEgress(R("RU", "RU"));
            Check(g.State != LeakGuard.GuardState.Leak && starts == 2, "защита выключена → ничего не закрывается");
            cfg.LeakGuard = true;

            Egress.SimulatedCountry = "RU";
            var sim = Egress.CheckAsync().GetAwaiter().GetResult();
            Egress.SimulatedCountry = null;
            Check(sim.ClaudeApi.Country == "RU" && sim.ClaudeApi.Simulated, "режим симуляции подставляет страну во все проверки");
            g.OnEgress(sim);
            Check(g.State == LeakGuard.GuardState.Leak && g.Reason!.Contains("ТЕСТ"), "симуляция проходит тем же путём и помечена как ТЕСТ");
            g.OnEgress(R("FR", "FR"));
        }

        Program.Print("4. Настоящее закрытие процессов (копия PING.EXE, не Claude)");
        var dummyDir = Path.Combine(Path.GetTempPath(), "lmguard-" + Environment.ProcessId);
        Directory.CreateDirectory(dummyDir);
        var dummy = Path.Combine(dummyDir, "lmguard-dummy.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), dummy, overwrite: true);
        Process Start() => Process.Start(new ProcessStartInfo(dummy, "-n 600 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false })!;
        int realStarts = 0;
        using (var g = new LeakGuard(() => cfg, LeakGuard.KillByName))
        {
            g.LeakStarted += (_, n) => realStarts += n;
            var p1 = Start();
            Thread.Sleep(300);
            g.OnEgress(R("RU", "RU"));
            Check(p1.WaitForExit(2000) && realStarts == 1, "запущенный процесс закрыт в момент утечки");

            var p2 = Start();
            Check(p2.WaitForExit(3500), "процесс, запущенный во время утечки, закрыт сторожем за ≤ 3,5 с");

            g.OnEgress(R("FR", "FR"));
            var p3 = Start();
            Check(!p3.WaitForExit(3000), "после снятия утечки процессы не трогаются");
            try { p3.Kill(); p3.WaitForExit(2000); } catch { }
            Check(!Process.GetProcessById(Environment.ProcessId).HasExited, "свой процесс LMonitor защита не закрывает");
        }
        try { Directory.Delete(dummyDir, true); } catch { }

        Program.Print("5. Настоящие проверки страны (сеть)");
        var live = Egress.CheckAsync().GetAwaiter().GetResult();
        foreach (var p in live.All)
            Check(p.Ok, $"{p.Service}: страна получена — {p.Country ?? p.Error}");
        Program.Print("     VPN-адаптеры: " + (live.VpnAdapters.Count == 0 ? "нет" : string.Join(", ", live.VpnAdapters)));

        Program.Print("6. Картинки");
        using (var o = new WarningOverlay()) o.RenderLeakTo(Path.Combine(outDir, "overlay-leak.png"));
        var snaps = new List<ProviderSnapshot> { ClaudeProvider.Read(), CodexProvider.Read(), Task.Run(() => AntigravityProvider.ReadAsync()).GetAwaiter().GetResult() };
        using (var s = new TaskbarStrip())
        {
            s.SetData(snaps, live, new AppConfig(), LeakGuard.GuardState.Ok);
            s.RenderTo(Path.Combine(outDir, "strip-ok.png"), 40, Color.FromArgb(16, 16, 16));
            var leaked = live with { ClaudeApi = live.ClaudeApi with { Country = "RU" } };
            s.SetData(snaps, leaked, new AppConfig(), LeakGuard.GuardState.Leak);
            s.RenderTo(Path.Combine(outDir, "strip-leak.png"), 40, Color.FromArgb(16, 16, 16));
        }
        Program.Print("     " + outDir);

        Program.Print($"\nИтого: {_passed} пройдено, {_failed} провалено");
        return _failed == 0 ? 0 : 1;
    }
}

