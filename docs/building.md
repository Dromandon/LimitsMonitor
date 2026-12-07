# Сборка из исходников

Нужен [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) на Windows 10/11 x64.

## Собрать установщик

```powershell
git clone https://github.com/Dromandon/LimitsMonitor
cd LimitsMonitor
powershell -ExecutionPolicy Bypass -File build-release.ps1
```

В папке `dist` появятся `LMonitor-<версия>-win-x64.exe` (один файл со встроенным .NET, он же установщик) и
`.sha256` к нему. Версия берётся из `<Version>` в [`src/LMonitor.csproj`](../src/LMonitor.csproj).

## Собрать и сразу установить себе

```powershell
powershell -ExecutionPolicy Bypass -File install.ps1             # собрать, установить, запустить
powershell -ExecutionPolicy Bypass -File install.ps1 -Uninstall  # удалить
```

Этот вариант собирает программу, которой нужен установленный .NET 8 Desktop Runtime (файл меньше, сборка быстрее).

## Запуск при разработке

```powershell
dotnet run --project src -- --tray
```

Без `--tray` exe вне папки установки открывает окно установщика.

## Режимы командной строки

| Флаг | Что делает |
|---|---|
| (без флагов) | вне папки установки: окно установщика; в папке установки: значок в трее |
| `--tray` | запустить значок в трее где угодно |
| `--install [--quiet] [--no-launch]` | установить (`--quiet` — без окна) |
| `--uninstall [--quiet]` | удалить |
| `--statusline` | режим строки состояния Claude Code (читает JSON из stdin) |
| `--dump [--verbose]` | вывести все данные текстом |
| `--guard-selftest [папка]` | автотест защиты от утечки (28 проверок) |
| `--kill-test <имя>` | закрыть процессы с этим именем так же, как это делает защита |
| `--render <png>` | нарисовать подробную панель с текущими данными |
| `--render-strips <png> [масштаб]` | нарисовать все виды полоски с текущими данными |
| `--render-picker <png>` | нарисовать окно выбора вида |
| `--render-installer <png>` | нарисовать окно установщика |
| `--render-docs <папка>` | нарисовать картинки для документации на демо-данных |
| `--make-icon <ico>` | сгенерировать `app.ico` |

Картинки в `docs/images` создаются так:

```powershell
dotnet run --project src -- --render-docs docs\images
```

## Мод для Claude

Исходник мода лежит в [`claude-mod/lmonitor-bridge`](../claude-mod/lmonitor-bridge). При сборке он встраивается в exe,
а установщик распаковывает его в `%LOCALAPPDATA%\Programs\LMonitor\claude-mod`. Проверка мода:

```powershell
claude plugin validate claude-mod\lmonitor-bridge
```

Важная особенность движка модов: объект `$` можно передавать только в функции, объявленные на верхнем уровне файла.
Иначе модуль молча не загружается.

## Выпуск релиза

1. Поднимите `<Version>` в `src/LMonitor.csproj` и допишите [CHANGELOG.md](../CHANGELOG.md).
2. Закоммитьте и поставьте тег:
   ```powershell
   git tag v1.0.1
   git push origin main --tags
   ```
3. GitHub Actions ([release.yml](../.github/workflows/release.yml)) соберёт exe и создаст релиз с файлом и контрольной суммой.
   Текст релиза берётся из раздела этой версии в `CHANGELOG.md`.
