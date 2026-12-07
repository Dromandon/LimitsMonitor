using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace LMonitor;

/// <summary>Claude Code statusLine hook and Windows autostart.</summary>
public static class Setup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "LMonitor";

    /// <summary>Set by the installer, which runs from the download folder but registers the installed copy.</summary>
    public static string? ExePathOverride { get; set; }

    public static string ExePath => ExePathOverride ?? Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "LMonitor.exe");

    /// <summary>Command Claude Code runs. Forward slashes work in both cmd and Git Bash.</summary>
    public static string StatusLineCommand
    {
        get
        {
            var p = ExePath.Replace('\\', '/');
            return (p.Contains(' ') ? $"\"{p}\"" : p) + " --statusline";
        }
    }

    public enum HookState { NotInstalled, Ours, Foreign }

    public static HookState ClaudeHookState(out string? foreignCommand)
    {
        foreignCommand = null;
        var settings = LoadClaudeSettings();
        var cmd = J.Str(settings?["statusLine"]?["command"]);
        if (cmd is null) return HookState.NotInstalled;
        if (cmd.Contains("--statusline", StringComparison.Ordinal) && cmd.Contains("LMonitor", StringComparison.OrdinalIgnoreCase))
            return HookState.Ours;
        foreignCommand = cmd;
        return HookState.Foreign;
    }

    /// <summary>Adds (or updates) our statusLine. Never replaces someone else's statusLine.</summary>
    public static string InstallClaudeHook()
    {
        var path = AppPaths.ClaudeSettings;
        JsonObject root;
        if (File.Exists(path))
        {
            var text = File.ReadAllText(path);
            if (J.Parse(text) is not JsonObject parsed)
                return $"Не удалось разобрать {path} — файл не изменён.";
            root = parsed;
            var backup = path + ".lmonitor-backup";
            if (!File.Exists(backup)) File.Copy(path, backup);
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            root = new JsonObject();
        }

        var existing = J.Str(root["statusLine"]?["command"]);
        if (existing is not null && !(existing.Contains("LMonitor", StringComparison.OrdinalIgnoreCase) && existing.Contains("--statusline")))
            return "В Claude Code уже настроена своя строка состояния:\n" + existing +
                   "\n\nLMonitor её не трогает. Чтобы получать лимиты, замените её вручную на:\n" + StatusLineCommand;

        if (existing == StatusLineCommand) return "Claude Code уже подключён.";

        root["statusLine"] = new JsonObject { ["type"] = "command", ["command"] = StatusLineCommand, ["padding"] = 0 };
        J.WriteAtomic(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return "Claude Code подключён: строка состояния будет передавать лимиты в LMonitor.";
    }

    public static string UninstallClaudeHook()
    {
        var path = AppPaths.ClaudeSettings;
        if (LoadClaudeSettings() is not JsonObject root) return "settings.json не найден.";
        if (ClaudeHookState(out _) != HookState.Ours) return "Строка состояния LMonitor не установлена.";
        root.Remove("statusLine");
        J.WriteAtomic(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return "Строка состояния LMonitor удалена из Claude Code.";
    }

    private static JsonNode? LoadClaudeSettings()
    {
        try { return File.Exists(AppPaths.ClaudeSettings) ? J.Parse(File.ReadAllText(AppPaths.ClaudeSettings)) : null; }
        catch { return null; }
    }

    public static bool AutostartEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunName) is string v && v.Contains(ExePath, StringComparison.OrdinalIgnoreCase);
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue(RunName, $"\"{ExePath}\"");
            else key.DeleteValue(RunName, throwOnMissingValue: false);
        }
    }
}
