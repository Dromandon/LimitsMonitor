# Настройки

Файл `%USERPROFILE%\.lmonitor\config.json` создаётся при первом запуске. Быстро открыть папку: меню значка →
«Открыть папку с данными и настройками». После правки перезапустите LMonitor (меню → «Выход», затем ярлык в «Пуске»).

Большинство настроек меняется из меню. Руками нужно править только список стран, интервалы и имена процессов.

```json
{
  "BlockedCountries": ["RU", "BY", "CN", "HK", "MO", "IR", "KP", "SY", "CU"],
  "EgressCheck": true,
  "RefreshSeconds": 60,
  "EgressSeconds": 120,
  "Autostart": true,
  "TaskbarStrip": true,
  "StripStyle": "table",
  "LeakGuard": true,
  "KillOnVpnDrop": true,
  "GuardSeconds": 15,
  "GuardProcessNames": ["claude"]
}
```

| Ключ | По умолчанию | Что значит |
|---|---|---|
| `BlockedCountries` | см. выше | Коды стран ISO 3166-1 (две буквы), из которых Claude и ChatGPT недоступны. Страна из списка в ответе Anthropic означает утечку |
| `EgressCheck` | `true` | Проверять страну. Если выключено и защита тоже выключена, страна не проверяется вообще |
| `RefreshSeconds` | `60` | Как часто перечитывать лимиты, секунд (не меньше 15) |
| `EgressSeconds` | `120` | Как часто проверять страну, когда защита выключена (не меньше 30) |
| `Autostart` | `true` | Запуск вместе с Windows. Меню: «Запускать вместе с Windows» |
| `TaskbarStrip` | `true` | Показывать полоску на панели задач. Меню: «Полоска на панели задач» |
| `StripStyle` | `table` | Вид полоски, см. ниже. Меню: «Вид полоски» |
| `LeakGuard` | `true` | [Защита от утечки](leak-guard.md). Меню: «Защита от утечки VPN» |
| `KillOnVpnDrop` | `true` | Считать утечкой пропажу VPN-адаптера, не дожидаясь проверки страны |
| `GuardSeconds` | `15` | Как часто проверять страну, когда защита включена, секунд (от 5 до 300) |
| `GuardProcessNames` | `["claude"]` | Какие процессы закрывать при утечке: имя без `.exe`. `claude` — это Claude Desktop и Claude Code CLI |

## Виды полоски

| `StripStyle` | Название в меню |
|---|---|
| `table` | Таблица |
| `rings` | Кольца |
| `pills` | Плитки |
| `numbers` | Крупные числа |
| `battery` | Батарейки |
| `segments` | Сегменты |
| `badges` | Значки |
| `gauges` | Спидометры |

![Виды полоски](images/strip-styles.png)

## Другие файлы в папке

| Файл | Что это |
|---|---|
| `claude-usage.json` | последние лимиты Claude, их пишет мод или строка состояния |
| `antigravity-usage.json` | последние квоты Antigravity, чтобы показывать их, когда Antigravity закрыт |

Эти файлы можно удалять, они создадутся заново.
