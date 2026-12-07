<p align="center"><img src="docs/images/icon.png" width="96" alt=""></p>

<h1 align="center">LimitsMonitor (LMonitor)</h1>

<p align="center">
<b>Claude Code</b>, <b>OpenAI Codex</b> and <b>Antigravity</b> usage limits plus a VPN check, right on the Windows taskbar.<br>
If your VPN leaks into a blocked country, LMonitor closes Claude for you.
</p>

<p align="center">
<a href="../../releases/latest"><b>⬇ Download the latest release</b></a> · <a href="README.md">Русский</a>
</p>

![Taskbar strip](docs/images/strip.png)

> The user interface is in Russian. The detailed docs in [`docs/`](docs) are in Russian too; this page is a summary.

## Features

- **Remaining limits** in percent, with reset times:
  - Claude Code: the 5-hour window and the weekly limit (Claude Desktop's Code tab and the terminal CLI);
  - OpenAI Codex: desktop app and CLI, any plan including free (5 hours and week; 30 days on free);
  - Antigravity: the 5-hour window and the weekly limit while Antigravity is running.
- **Choose what to show**: both limits on the strip, only the 5-hour ones, only the weekly ones or the tightest; any service can be hidden.
- **VPN check**: which country `api.anthropic.com`, `claude.ai` and `chatgpt.com` see you in, and whether a VPN adapter is up.
- **VPN leak guard**: when Anthropic sees you in a blocked country, or the VPN adapter disappears, LMonitor kills
  Claude and shows a large red warning. It keeps closing Claude until both Anthropic hosts report an allowed country again.
- **Taskbar strip** next to the clock, 8 looks to choose from; it turns red on a leak.
- **Tray icon** showing the lowest Claude limit, with a detailed panel on click.

## Install

1. Download `LMonitor-<version>-win-x64.exe` from [Releases](../../releases/latest).
2. Run it. If SmartScreen says "Windows protected your PC", click **More info → Run anyway** (the exe is not code-signed).
3. Choose the options and click **Установить** (Install). No administrator rights are needed; .NET is bundled.

The installer copies the exe to `%LOCALAPPDATA%\Programs\LMonitor`, adds a Start menu shortcut and an "Apps & features"
entry, enables autostart, and (if you leave the boxes ticked) connects Claude:
- adds a `statusLine` to `~/.claude/settings.json`, only if you have none (a backup is kept as `settings.json.lmonitor-backup`);
- installs the `lmonitor-bridge` Claude plugin via `claude plugin install`. It reports rate limits from the Desktop app's Code tab.

Update: run a newer exe the same way. Uninstall: **Settings → Apps → LMonitor → Uninstall**.

## Requirements

- Windows 10 or 11, x64.
- The taskbar strip needs the classic Windows 10 taskbar (horizontal). On Windows 11 it may not appear; the tray icon always works.

## Leak guard: what it can and cannot do

- Adapter drop is detected in ≤ 1 s, a country change without an adapter drop in ≤ 15 s (`GuardSeconds`).
- It reacts, it does not prevent: requests Claude sent before it was closed are already gone. For zero leaks use the kill
  switch of your VPN client or a firewall rule; LMonitor is a second line of defence.
- If your VPN uses per-app split tunnelling, LMonitor's checks may take a different route than Claude. Route both the same way.
- Tray menu → «Проверить защиту (симуляция утечки)…» simulates a leak for 20 seconds so you can test it with the VPN on.

## Privacy

No telemetry. The only network requests are the Cloudflare trace pages of the three hosts above (they return your country
and IP) and Antigravity's local language server on `127.0.0.1`. Claude and Codex limits are read from local files.

## Build from source

```powershell
git clone https://github.com/Dromandon/LimitsMonitor
cd LimitsMonitor
powershell -ExecutionPolicy Bypass -File build-release.ps1   # dist\LMonitor-<version>-win-x64.exe
```

Requires the .NET 8 SDK. See [docs/building.md](docs/building.md).

## Credits

Inspired by [mrxzotic/lmonitor](https://github.com/mrxzotic/lmonitor) for macOS; this Windows version is a rewrite in C# / .NET 8.
Not affiliated with Anthropic, OpenAI or Google.

## License

[MIT](LICENSE)
