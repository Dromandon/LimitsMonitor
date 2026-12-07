using System.Diagnostics;
using System.Reflection;
using Microsoft.Win32;

namespace LMonitor;

/// <summary>
/// LMonitor.exe is its own installer. Started from anywhere but the install folder, it copies itself to
/// %LOCALAPPDATA%\Programs\LMonitor (no administrator rights needed), connects Claude, adds a Start menu
/// shortcut and an entry in "Apps &amp; features", then starts the installed copy.
/// </summary>
internal static class Installer
{
    public const string RepoUrl = "https://github.com/Dromandon/LimitsMonitor";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\LMonitor";
    private const string MarketplaceName = "lmonitor-local";
    private const string PluginId = "lmonitor-bridge@lmonitor-local";
    /// <summary>Signalled to ask a running LMonitor to quit cleanly (it gives the taskbar its space back).</summary>
    public const string QuitEventName = @"Local\LMonitor.Quit";

    public static string InstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "LMonitor");
    public static string InstalledExe => Path.Combine(InstallDir, "LMonitor.exe");
    private static string ModDir => Path.Combine(InstallDir, "claude-mod");
    private static string Shortcut =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "LMonitor.lnk");

    public static string Version =>
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            .Split('+')[0] ?? "0.0.0";

    public static bool RunningInstalled =>
        Environment.ProcessPath is { } p &&
        string.Equals(Path.GetFullPath(p), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase);

    public static bool IsInstalled => File.Exists(InstalledExe);

    public sealed record Options(bool Autostart = true, bool ClaudeHook = true, bool ClaudeMod = true, bool LeakGuard = true,
                                 bool Launch = true);

    // ---- install -----------------------------------------------------------------------------

    public static List<string> Install(Options o)
    {
        var log = new List<string>();
        StopRunning();

        Directory.CreateDirectory(InstallDir);
        if (!RunningInstalled) CopyWithRetry(Environment.ProcessPath!, InstalledExe);
        log.Add($"Программа: {InstalledExe}");

        Setup.ExePathOverride = InstalledExe;
        if (o.ClaudeHook)
        {
            try { log.Add(Setup.InstallClaudeHook()); }
            catch (Exception ex) { log.Add("Строка состояния Claude Code: " + ex.Message); }
        }
        ExtractMod();
        if (o.ClaudeMod) log.Add(InstallMod());

        var cfg = AppConfig.Load();
        cfg.Autostart = o.Autostart;
        cfg.LeakGuard = o.LeakGuard;
        cfg.Save();
        Setup.AutostartEnabled = o.Autostart;
        log.Add(o.Autostart ? "Автозапуск включён." : "Автозапуск выключен.");
        log.Add(o.LeakGuard ? "Защита от утечки VPN включена." : "Защита от утечки VPN выключена.");

        try { CreateShortcut(); } catch (Exception ex) { log.Add("Ярлык в меню Пуск: " + ex.Message); }
        RegisterUninstall();

        if (o.Launch)
            Process.Start(new ProcessStartInfo(InstalledExe) { UseShellExecute = true, WorkingDirectory = InstallDir });
        return log;
    }

    public static List<string> Uninstall()
    {
        var log = new List<string>();
        StopRunning();
        Setup.ExePathOverride = InstalledExe;
        try { log.Add(Setup.UninstallClaudeHook()); } catch (Exception ex) { log.Add(ex.Message); }
        Setup.AutostartEnabled = false;
        log.Add(UninstallMod());
        try { File.Delete(Shortcut); } catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false); } catch { }

        if (RunningInstalled)
        {
            // A running exe cannot delete itself: a hidden cmd removes the folder once we have exited.
            Process.Start(new ProcessStartInfo("cmd.exe",
                $"/c ping 127.0.0.1 -n 3 > nul & rd /s /q \"{InstallDir}\"")
                { CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden });
        }
        else
        {
            try { Directory.Delete(InstallDir, true); } catch (Exception ex) { log.Add("Папка программы: " + ex.Message); }
        }
        log.Add($"Программа удалена. Настройки и кэш остались в {AppPaths.DataDir} — эту папку можно удалить вручную.");
        return log;
    }

    // ---- pieces ------------------------------------------------------------------------------

    /// <summary>Asks other LMonitor instances to quit cleanly, then closes whatever is left.</summary>
    private static void StopRunning()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(QuitEventName, out var ev)) using (ev) ev.Set();
        }
        catch { }
        var deadline = DateTime.Now.AddSeconds(5);
        while (DateTime.Now < deadline && Others().Any()) Thread.Sleep(200);
        foreach (var p in Others())
        {
            try { p.Kill(); p.WaitForExit(3000); } catch { }
        }

        static IEnumerable<Process> Others() =>
            Process.GetProcessesByName("LMonitor").Where(p => p.Id != Environment.ProcessId);
    }

    private static void CopyWithRetry(string from, string to)
    {
        for (int i = 0; ; i++)
        {
            try { File.Copy(from, to, overwrite: true); return; }
            catch (IOException) when (i < 10) { Thread.Sleep(500); }
        }
    }

    /// <summary>The Claude mod ships inside the exe as resources named "claude-mod/...".</summary>
    private static void ExtractMod()
    {
        try { if (Directory.Exists(ModDir)) Directory.Delete(ModDir, true); } catch { }
        var asm = Assembly.GetExecutingAssembly();
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.StartsWith("claude-mod/", StringComparison.Ordinal)))
        {
            var rel = name.Replace('\\', '/').Substring("claude-mod/".Length).Replace('/', Path.DirectorySeparatorChar);
            var dest = Path.Combine(ModDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            using var src = asm.GetManifestResourceStream(name)!;
            using var dst = File.Create(dest);
            src.CopyTo(dst);
        }
    }

    private static string InstallMod()
    {
        var claude = FindClaude();
        if (claude is null)
            return "Claude Code не найден: мод для Claude Desktop не установлен. Установите Claude и запустите установку ещё раз.";
        var add = RunClaude(claude, $"plugin marketplace add \"{ModDir}\"");
        var inst = RunClaude(claude, $"plugin install {PluginId} --scope user");
        bool ok = inst.code == 0 || inst.output.Contains("already installed", StringComparison.OrdinalIgnoreCase);
        return ok
            ? "Мод lmonitor-bridge для Claude установлен (заработает в новых сессиях Claude)."
            : $"Мод для Claude установить не удалось:\n{add.output}\n{inst.output}".Trim();
    }

    private static string UninstallMod()
    {
        var claude = FindClaude();
        if (claude is null) return "Claude Code не найден: мод удалять не из чего.";
        RunClaude(claude, $"plugin uninstall {PluginId}");
        RunClaude(claude, $"plugin marketplace remove {MarketplaceName}");
        return "Мод lmonitor-bridge удалён из Claude.";
    }

    /// <summary>The Claude Code CLI: on PATH, from the native installer, or the copy bundled with Claude Desktop.</summary>
    public static string? FindClaude()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var name in new[] { "claude.exe", "claude.cmd" })
            {
                try
                {
                    var f = Path.Combine(dir.Trim('"'), name);
                    if (File.Exists(f)) return f;
                }
                catch { }
            }
        var local = Path.Combine(AppPaths.Home, ".local", "bin", "claude.exe");
        if (File.Exists(local)) return local;
        var bundled = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Claude", "claude-code");
        try
        {
            return Directory.Exists(bundled)
                ? new DirectoryInfo(bundled).EnumerateFiles("claude.exe", SearchOption.AllDirectories)
                    .OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()?.FullName
                : null;
        }
        catch { return null; }
    }

    private static (int code, string output) RunClaude(string claude, string args)
    {
        var psi = claude.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
            ? new ProcessStartInfo("cmd.exe", $"/c \"\"{claude}\" {args}\"")
            : new ProcessStartInfo(claude, args);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        try
        {
            using var p = Process.Start(psi)!;
            var so = p.StandardOutput.ReadToEndAsync();
            var se = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(90_000)) { try { p.Kill(true); } catch { } return (-1, "claude не ответил за 90 с"); }
            return (p.ExitCode, (so.Result + "\n" + se.Result).Trim());
        }
        catch (Exception ex) { return (-1, ex.Message); }
    }

    private static void CreateShortcut()
    {
        var type = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("WScript.Shell недоступен");
        dynamic shell = Activator.CreateInstance(type)!;
        try
        {
            dynamic lnk = shell.CreateShortcut(Shortcut);
            lnk.TargetPath = InstalledExe;
            lnk.WorkingDirectory = InstallDir;
            lnk.Description = "LMonitor — лимиты Claude, Codex, Antigravity и проверка VPN";
            lnk.IconLocation = InstalledExe + ",0";
            lnk.Save();
        }
        finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
    }

    /// <summary>
    /// Run by the installed tray app at start: re-creates the uninstall entry and the shortcut if they are
    /// missing or stale (e.g. when the installer ran inside Claude Desktop's MSIX container, where its
    /// registry writes were virtualised).
    /// </summary>
    public static void Repair()
    {
        using (var k = Registry.CurrentUser.OpenSubKey(UninstallKey))
            if (k?.GetValue("DisplayVersion") as string != Version) RegisterUninstall();
        if (!File.Exists(Shortcut)) CreateShortcut();
    }

    private static void RegisterUninstall()
    {
        using var k = Registry.CurrentUser.CreateSubKey(UninstallKey);
        k.SetValue("DisplayName", "LMonitor — лимиты ИИ и VPN");
        k.SetValue("DisplayVersion", Version);
        k.SetValue("Publisher", "LimitsMonitor");
        k.SetValue("DisplayIcon", InstalledExe + ",0");
        k.SetValue("InstallLocation", InstallDir);
        k.SetValue("UninstallString", $"\"{InstalledExe}\" --uninstall");
        k.SetValue("QuietUninstallString", $"\"{InstalledExe}\" --uninstall --quiet");
        k.SetValue("URLInfoAbout", RepoUrl);
        k.SetValue("NoModify", 1, RegistryValueKind.DWord);
        k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        try { k.SetValue("EstimatedSize", (int)(new FileInfo(InstalledExe).Length / 1024), RegistryValueKind.DWord); } catch { }
    }
}

/// <summary>The window shown when LMonitor.exe is started outside its install folder.</summary>
internal sealed class InstallerForm : Form
{
    private readonly CheckBox _autostart, _hook, _mod, _guard;
    private readonly Button _install, _cancel;
    private readonly Label _status;

    public InstallerForm()
    {
        bool update = Installer.IsInstalled;
        Text = update ? $"Обновление LMonitor {Installer.Version}" : $"Установка LMonitor {Installer.Version}";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 9.5f);
        Padding = new Padding(16);
        try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { }

        var layout = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
        };
        Label Text_(string t, bool bold = false, Color? c = null) => new()
        {
            Text = t, AutoSize = true, MaximumSize = new Size(460, 0), Margin = new Padding(0, 0, 0, 10),
            Font = bold ? new Font(Font.FontFamily, 12f, FontStyle.Bold) : Font, ForeColor = c ?? SystemColors.ControlText,
        };
        // A CheckBox does not wrap long text, so each option is a short checkbox plus a wrapping hint label.
        CheckBox Option(string title, string hint)
        {
            var box = new CheckBox { Text = title, Checked = true, AutoSize = true, Margin = new Padding(0, 4, 0, 0) };
            var note = new Label
            {
                Text = hint, AutoSize = true, MaximumSize = new Size(440, 0), Margin = new Padding(20, 0, 0, 8),
                ForeColor = SystemColors.GrayText,
            };
            note.Click += (_, _) => { if (box.Enabled) box.Checked = !box.Checked; };
            layout.Controls.Add(box);
            layout.Controls.Add(note);
            return box;
        }

        layout.Controls.Add(Text_("LMonitor — лимиты ИИ и проверка VPN", bold: true));
        layout.Controls.Add(Text_("Показывает остаток лимитов Claude Code, OpenAI Codex и Antigravity и страну, из которой " +
                                  "вас видят Claude и ChatGPT. Значок в трее и полоска на панели задач."));
        layout.Controls.Add(Text_($"Папка: {Installer.InstallDir}\nПрава администратора не нужны.", c: SystemColors.GrayText));

        _autostart = Option("Запускать вместе с Windows", "Можно изменить в меню значка.");
        _hook = Option("Подключить Claude Code в терминале",
            "Добавит строку состояния в ~/.claude/settings.json, только если там нет своей. Копия: settings.json.lmonitor-backup.");
        _mod = Option("Установить мод для Claude Desktop",
            "Без него лимиты Claude из вкладки Code в приложении не видны. Ставится командой claude plugin install.");
        _guard = Option("Защита от утечки VPN",
            "Если Anthropic видит вас из заблокированной страны или пропал VPN-адаптер, LMonitor закроет Claude и покажет предупреждение.");

        _status = Text_("", c: SystemColors.GrayText);
        layout.Controls.Add(_status);

        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft, AutoSize = false, Size = new Size(460, 34), Margin = new Padding(0, 6, 0, 0),
        };
        _cancel = new Button { Text = "Отмена", AutoSize = true, DialogResult = DialogResult.Cancel };
        _install = new Button { Text = update ? "Обновить" : "Установить", AutoSize = true };
        _install.Click += async (_, _) => await DoInstall();
        buttons.Controls.Add(_cancel);
        buttons.Controls.Add(_install);
        layout.Controls.Add(buttons);

        Controls.Add(layout);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        AcceptButton = _install;
        CancelButton = _cancel;
    }

    /// <summary>Dev aid: draw the window into a PNG without showing it.</summary>
    public void RenderTo(string path)
    {
        // Child controls only draw into a bitmap once shown, so show the window off-screen first.
        StartPosition = FormStartPosition.Manual;
        Location = new Point(-5000, -5000);
        ShowInTaskbar = false;
        Show();
        Application.DoEvents();
        using var bmp = new Bitmap(Width, Height);
        DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height));
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    private async Task DoInstall()
    {
        _install.Enabled = _cancel.Enabled = false;
        foreach (var c in new[] { _autostart, _hook, _mod, _guard }) c.Enabled = false;
        _status.Text = "Устанавливаю… (подключение к Claude может занять до минуты)";
        var o = new Installer.Options(_autostart.Checked, _hook.Checked, _mod.Checked, _guard.Checked);
        List<string> log;
        try { log = await Task.Run(() => Installer.Install(o)); }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Установка не удалась:\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            _install.Enabled = _cancel.Enabled = true;
            _status.Text = "";
            return;
        }
        MessageBox.Show(this,
            "Готово. LMonitor запущен: значок в трее (у часов) и полоска на панели задач.\n\n" + string.Join("\n", log),
            Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
        DialogResult = DialogResult.OK;
        Close();
    }
}
