using System.Text;

namespace LMonitor;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("--statusline")) return ClaudeProvider.RunStatusLineHook();
        if (args.Contains("--dump")) return Dump(args.Contains("--verbose")).GetAwaiter().GetResult();
        bool quiet = args.Contains("--quiet");
        if (args.Contains("--install"))
        {
            ApplicationConfiguration.Initialize();
            if (!quiet) return RunInstallerUi();
            foreach (var line in Installer.Install(new Installer.Options(Launch: !args.Contains("--no-launch")))) Print(line);
            return 0;
        }
        if (args.Contains("--uninstall"))
        {
            ApplicationConfiguration.Initialize();
            if (!quiet && MessageBox.Show(
                    "Удалить LMonitor?\n\nБудут убраны: программа, ярлык, автозапуск, строка состояния Claude Code и мод для Claude.\n" +
                    $"Настройки в {AppPaths.DataDir} останутся.",
                    "Удаление LMonitor", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return 1;
            var log = Installer.Uninstall();
            if (quiet) foreach (var line in log) Print(line);
            else MessageBox.Show(string.Join("\n", log), "Удаление LMonitor", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }
        if (Array.IndexOf(args, "--render-installer") is int ii and >= 0 && ii + 1 < args.Length)
        {
            ApplicationConfiguration.Initialize();
            using var form = new InstallerForm();
            form.RenderTo(args[ii + 1]);
            return 0;
        }
        if (Array.IndexOf(args, "--make-icon") is int mi and >= 0 && mi + 1 < args.Length)
        {
            DemoData.WriteIco(args[mi + 1]);
            return 0;
        }
        if (Array.IndexOf(args, "--render-docs") is int di and >= 0 && di + 1 < args.Length)
        {
            // Pictures for the documentation, drawn from made-up data.
            ApplicationConfiguration.Initialize();
            DemoData.RenderDocs(args[di + 1]);
            return 0;
        }

        if (Array.IndexOf(args, "--guard-selftest") is int gi and >= 0)
        {
            ApplicationConfiguration.Initialize();
            var outDir = gi + 1 < args.Length ? args[gi + 1] : Path.Combine(Path.GetTempPath(), "lmonitor-selftest");
            return GuardSelfTest.Run(outDir);
        }
        if (Array.IndexOf(args, "--kill-test") is int ki and >= 0 && ki + 1 < args.Length)
        {
            // Closes every process with this name the way the guard does (for checking access rights).
            Print($"Закрыто процессов «{args[ki + 1]}»: {LeakGuard.KillByName(new[] { args[ki + 1] })}");
            return 0;
        }

        if (Array.IndexOf(args, "--render") is int ri and >= 0 && ri + 1 < args.Length)
        {
            // Dev aid: draw the popup and the tray icon to PNG files without showing anything.
            ApplicationConfiguration.Initialize();
            return RenderPreview(args[ri + 1]).GetAwaiter().GetResult();
        }
        if (Array.IndexOf(args, "--render-strips") is int si and >= 0 && si + 1 < args.Length)
        {
            // Dev aid: every taskbar-strip style, normal and leaking, on one PNG (optional scale after the path;
            // "--demo" for made-up data, "--limits <both|short|long|tightest>" to override the config).
            ApplicationConfiguration.Initialize();
            float scale = si + 2 < args.Length && float.TryParse(args[si + 2], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var sc) ? sc : 1f;
            bool demo = args.Contains("--demo");
            var snaps = demo ? DemoData.Snapshots() : new List<ProviderSnapshot> { ClaudeProvider.Read(), CodexProvider.Read(),
                Task.Run(() => AntigravityProvider.ReadAsync()).GetAwaiter().GetResult() };
            var egress = demo ? DemoData.Egress() : Task.Run(() => Egress.CheckAsync()).GetAwaiter().GetResult();
            var cfg = demo ? new AppConfig() : AppConfig.Load();
            if (Array.IndexOf(args, "--limits") is int li and >= 0 && li + 1 < args.Length) cfg.StripLimits = args[li + 1];
            TaskbarStrip.RenderStyleSheet(args[si + 1], snaps, egress, scale, cfg);
            return 0;
        }
        if (Array.IndexOf(args, "--render-picker") is int pi and >= 0 && pi + 1 < args.Length)
        {
            // Dev aid: the style picker window as a PNG.
            ApplicationConfiguration.Initialize();
            var snaps = new List<ProviderSnapshot> { ClaudeProvider.Read(), CodexProvider.Read(),
                Task.Run(() => AntigravityProvider.ReadAsync()).GetAwaiter().GetResult() };
            var egress = Task.Run(() => Egress.CheckAsync()).GetAwaiter().GetResult();
            var cfg = AppConfig.Load();
            using var picker = new StylePickerForm(
                () => new StylePickerForm.PickerData(snaps, egress, cfg, LeakGuard.GuardState.Ok, Color.FromArgb(32, 32, 32)), _ => { });
            picker.RenderTo(args[pi + 1]);
            return 0;
        }

        // Started from the download folder: this exe is the installer. (--tray runs in place, for development.)
        if (!Installer.RunningInstalled && !args.Contains("--tray"))
        {
            ApplicationConfiguration.Initialize();
            return RunInstallerUi();
        }

        using var mutex = new Mutex(true, @"Local\LMonitor.Tray", out bool first);
        if (!first) return 0;

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApp());
        return 0;
    }

    private static int RunInstallerUi()
    {
        using var form = new InstallerForm();
        return form.ShowDialog() == DialogResult.OK ? 0 : 1;
    }

    internal static void Print(string text)
    {
        try
        {
            using var o = Console.OpenStandardOutput();
            var b = new UTF8Encoding(false).GetBytes(text + Environment.NewLine);
            o.Write(b, 0, b.Length);
        }
        catch { }
    }

    private static async Task<int> RenderPreview(string pngPath)
    {
        var snaps = new List<ProviderSnapshot> { ClaudeProvider.Read(), CodexProvider.Read(), await AntigravityProvider.ReadAsync() };
        var egress = await Egress.CheckAsync();
        using var form = new PopupForm();
        form.RenderTo(pngPath, snaps, egress, AppConfig.Load());
        return 0;
    }

    /// <summary>Prints every provider's data as text (for checking without the tray UI).</summary>
    private static async Task<int> Dump(bool verbose)
    {
        var now = DateTimeOffset.Now;
        var snaps = new List<ProviderSnapshot>
        {
            ClaudeProvider.Read(),
            CodexProvider.Read(),
            await AntigravityProvider.ReadAsync(verbose, verbose ? s => Print("  [agy] " + s) : null),
        };
        foreach (var s in snaps)
        {
            Print($"== {s.Title}: {s.Status}" + (s.Plan is null ? "" : $" ({s.Plan})") +
                  (s.MeasuredAt is { } m ? $", обновлено {Fmt.Ago(m, now)}" : ""));
            if (s.Message is not null) Print("   " + s.Message);
            foreach (var w in s.Windows)
                Print($"   {w.Label}: осталось {w.RemainingPercent:0}%" +
                      (w.ResetsAt is { } r ? $", сброс через {Fmt.Until(r, now)} ({Fmt.ResetClock(r, now)})" : ""));
        }

        var cfg = AppConfig.Load();
        var e = await Egress.CheckAsync();
        foreach (var p in e.All)
            Print($"== {p.Service} видит: " + (p.Ok ? $"{p.Country} ({Egress.CountryName(p.Country!)})" +
                  (cfg.IsBlocked(p.Country) ? " — ЗАБЛОКИРОВАННАЯ СТРАНА" : " — ок") : "ошибка: " + p.Error));
        Print("== VPN-адаптеры: " + (e.VpnAdapters.Count == 0 ? "не найдены" : string.Join("; ", e.VpnAdapters)));
        Print("== Claude Code hook: " + Setup.ClaudeHookState(out var foreign) + (foreign is null ? "" : $" ({foreign})"));
        return 0;
    }
}

