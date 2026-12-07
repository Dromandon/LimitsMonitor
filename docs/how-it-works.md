# Как это устроено

LMonitor ничего не запрашивает у серверов Anthropic, OpenAI или Google от вашего имени и не использует ваши токены.
Лимиты он берёт из того, что сами программы уже сохраняют на компьютере.

## Claude Code

Claude передаёт остаток лимитов (окно 5 часов и неделя) только запущенным внутри него расширениям. Поэтому подключения два:

| Где работает Claude | Как LMonitor получает лимиты |
|---|---|
| Claude Desktop, вкладка Code | Мод `lmonitor-bridge` (папка [`claude-mod`](../claude-mod)). Он подписан на событие `session.measure` и при изменении `rateLimits` пишет их в файл |
| Claude Code CLI в терминале | Строка состояния: Claude после каждого ответа запускает `LMonitor.exe --statusline` и передаёт JSON с `rate_limits` |

Оба пишут в `%USERPROFILE%\.lmonitor\claude-usage.json`, а значок в трее этот файл читает. Данные обновляются, когда
Claude отвечает. Если окно лимита уже сбросилось, LMonitor показывает 100 %, не дожидаясь нового ответа.

### Почему `%USERPROFILE%\.lmonitor`, а не AppData

Claude Desktop установлен как MSIX-пакет. Всё, что он сам, его моды и запущенные им процессы пишут в `AppData`,
Windows перенаправляет в `%LOCALAPPDATA%\Packages\Claude_*\LocalCache`. Обычные программы этих файлов не видят.
Папка в профиле пользователя не перенаправляется. С реестром похожая история, поэтому автозапуск и запись для
удаления LMonitor проверяет и при необходимости прописывает сам при каждом старте.

## OpenAI Codex

Codex (и приложение, и CLI) после каждого ответа пишет событие `token_count` с `rate_limits` в
`%USERPROFILE%\.codex\sessions\**\*.jsonl` (или `%CODEX_HOME%\sessions`). LMonitor читает последнее такое событие из
самых свежих файлов. Показываются оба окна, которые сообщает Codex (обычно 5 часов и неделя; на бесплатном тарифе — одно).

## Antigravity

Пока Antigravity запущен, у него работает локальный языковой сервер. LMonitor находит его порт и CSRF-токен в
`%USERPROFILE%\.gemini\antigravity\daemon\hub_*.json` (Antigravity 2.x) или в командной строке процесса
`language_server` (старые версии). Затем вызывает на `127.0.0.1` метод `RetrieveUserQuotaSummary`: он отдаёт лимиты
аккаунта по группам моделей — окно 5 часов и недельный лимит. Тариф берётся из `GetUserStatus`. Если сервер старый и
сводки не знает, квоты берутся из `GetUserStatus` по моделям (только 5-часовые): модели, отключённые на вашем тарифе,
пропускаются, варианты одной модели с общей квотой сворачиваются в одну строку.
Последний результат сохраняется, чтобы показывать его, когда Antigravity закрыт.

## <a id="vpn"></a>Страна и VPN

Страна проверяется запросами к `https://api.anthropic.com/cdn-cgi/trace`, `https://claude.ai/cdn-cgi/trace` и
`https://chatgpt.com/cdn-cgi/trace`. Это служебная страница Cloudflare, она отвечает строкой `loc=XX` — страной, из
которой сервер видит ваш IP. Каждый запрос идёт по новому соединению, чтобы после смены VPN не переиспользовалось старое.

VPN-адаптер ищется среди активных сетевых интерфейсов по названию или описанию: VPN, TAP, TUN, Wintun, WireGuard,
OpenVPN, Browsec, Outline, Amnezia, V2Ray, Xray, Hiddify, NekoRay/NekoBox, sing-box, Clash, WARP, Proton, NordLynx,
ExpressVPN, Surfshark, Windscribe, Mullvad, Happ, Karing, Throne и интерфейсы со словом Tunnel.

## Полоска на панели задач

Окно встраивается в панель задач Windows 10 так же, как это делает TrafficMonitor: становится дочерним окном
`ReBarWindow32` внутри `Shell_TrayWnd`, а область кнопок программ (`MSTaskSwWClass`) сужается на его ширину.
Раз в секунду LMonitor восстанавливает раскладку (Проводник иногда её сбрасывает). После перезапуска Проводника
полоска встраивается заново. При выходе LMonitor возвращает кнопкам их место. Цвет фона берётся с самой панели задач.

## Состав исходников

| Файл | Что внутри |
|---|---|
| `src/Program.cs` | точка входа и режимы командной строки |
| `src/Installer.cs` | установка, обновление, удаление, окно установщика |
| `src/TrayApp.cs` | значок в трее, меню, таймеры |
| `src/TaskbarStrip.cs` | полоска на панели задач и все её виды |
| `src/StylePickerForm.cs` | окно выбора вида полоски |
| `src/PopupForm.cs` | подробная панель |
| `src/ClaudeProvider.cs`, `CodexProvider.cs`, `AntigravityProvider.cs` | источники лимитов |
| `src/Egress.cs` | проверка страны, VPN-адаптеры, настройки (`AppConfig`) |
| `src/LeakGuard.cs`, `src/WarningOverlay.cs` | защита от утечки и предупреждение |
| `src/GuardSelfTest.cs` | автотест защиты (`--guard-selftest`) |
| `src/Setup.cs` | строка состояния Claude Code и автозапуск |
| `src/DemoData.cs` | демо-данные для картинок в документации и иконка |
| `claude-mod/` | мод для Claude Desktop (встраивается в exe при сборке) |
