using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace LMonitor;

internal sealed class TrayApp : ApplicationContext
{
    private readonly NotifyIcon _tray;
    private readonly PopupForm _popup;
    private readonly WarningOverlay _overlay;
    private StylePickerForm? _picker;
    private readonly EventWaitHandle _quitEvent;
    private readonly RegisteredWaitHandle _quitWait;
    private readonly System.Windows.Forms.Timer _timer;       // providers
    private readonly System.Windows.Forms.Timer _egressTimer; // country probes (guard cadence)
    private readonly System.Windows.Forms.Timer _fastTimer;   // adapters + taskbar strip upkeep, 1 s
    private readonly ToolStripMenuItem _autostartItem, _hookItem, _stripItem, _guardItem;
    private readonly LeakGuard _guard;
    private AppConfig _config = AppConfig.Load();
    private TaskbarStrip? _strip;

    private List<ProviderSnapshot> _snaps = new();
    private EgressReport? _egress;
    private bool _refreshing, _probing;
    private string _lastAdapters = "";
    private Icon? _currentIcon;
    private CancellationTokenSource? _simulation;

    public TrayApp()
    {
        // Creating a Form installs the WinForms SynchronizationContext, so awaits resume on the UI thread.
        _popup = new PopupForm();
        _popup.StylePickerRequested += ShowStylePicker;
        _overlay = new WarningOverlay();

        // The registry Run key is written here, by the tray app itself: a write made from a process
        // Claude Desktop started would land in the MSIX package's virtual registry instead.
        try { if (_config.Autostart && !Setup.AutostartEnabled) Setup.AutostartEnabled = true; } catch { }
        // Same reason for the "Apps & features" entry and the Start menu shortcut.
        if (Installer.RunningInstalled) try { Installer.Repair(); } catch { }

        // The installer (update / uninstall) signals this event to make us quit cleanly.
        _quitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, Installer.QuitEventName);
        _quitWait = ThreadPool.RegisterWaitForSingleObject(_quitEvent,
            (_, _) => { try { _popup.BeginInvoke(ExitThread); } catch { } }, null, Timeout.Infinite, executeOnlyOnce: true);

        _guard = new LeakGuard(() => _config, LeakGuard.KillByName);
        _guard.LeakStarted += (reason, killed) => _popup.BeginInvoke(() => OnLeakStarted(reason, killed));
        _guard.LeakEnded += () => _popup.BeginInvoke(OnLeakEnded);

        _autostartItem = new ToolStripMenuItem("Запускать вместе с Windows", null, (_, _) =>
        {
            Setup.AutostartEnabled = !Setup.AutostartEnabled;
            _config.Autostart = Setup.AutostartEnabled;
            _config.Save();
        });
        _hookItem = new ToolStripMenuItem("Подключить Claude Code", null, (_, _) =>
        {
            string msg;
            try { msg = Setup.InstallClaudeHook(); } catch (Exception ex) { msg = "Ошибка: " + ex.Message; }
            MessageBox.Show(msg, "LMonitor", MessageBoxButtons.OK, MessageBoxIcon.Information);
        });
        _stripItem = new ToolStripMenuItem("Полоска на панели задач", null, (_, _) =>
        {
            _config.TaskbarStrip = !_config.TaskbarStrip;
            _config.Save();
            EnsureStrip();
        });
        _guardItem = new ToolStripMenuItem("Защита от утечки VPN (закрывать Claude)", null, (_, _) =>
        {
            if (_config.LeakGuard &&
                MessageBox.Show("Выключить защиту? Claude больше не будет закрываться при утечке VPN.", "LMonitor",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            _config.LeakGuard = !_config.LeakGuard;
            _config.Save();
            ApplyTimers();
            _ = CheckEgressAsync();
        });

        var menu = new ContextMenuStrip();
        menu.Items.Add("Показать", null, (_, _) => ShowPopup());
        menu.Items.Add("Обновить сейчас", null, async (_, _) => { await RefreshAsync(); await CheckEgressAsync(); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_guardItem);
        menu.Items.Add("Проверить защиту (симуляция утечки)…", null, (_, _) => RunGuardTest());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_stripItem);
        var styleMenu = new ToolStripMenuItem("Вид полоски");
        styleMenu.DropDownItems.Add(new ToolStripMenuItem("Выбрать с превью…", null, (_, _) => ShowStylePicker())
            { Font = new Font(menu.Font, FontStyle.Bold) });
        styleMenu.DropDownItems.Add(new ToolStripSeparator());
        foreach (var (id, name) in TaskbarStrip.Styles)
        {
            var item = new ToolStripMenuItem(name) { Tag = id };
            item.Click += (_, _) =>
            {
                _config.StripStyle = id;
                _config.Save();
                Redraw();
            };
            styleMenu.DropDownItems.Add(item);
        }
        styleMenu.DropDownOpening += (_, _) =>
        {
            foreach (var i in styleMenu.DropDownItems.OfType<ToolStripMenuItem>())
                if (i.Tag is string t) i.Checked = t == _config.StripStyle;
        };
        menu.Items.Add(styleMenu);
        menu.Items.Add(BuildLimitsMenu());
        menu.Items.Add(_hookItem);
        menu.Items.Add(_autostartItem);
        menu.Items.Add("Открыть папку с данными и настройками", null, (_, _) =>
            System.Diagnostics.Process.Start("explorer.exe", AppPaths.DataDir));
        menu.Items.Add($"LMonitor {Installer.Version} — страница проекта и обновления", null, (_, _) =>
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Installer.RepoUrl) { UseShellExecute = true }));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => ExitThread());
        menu.Opening += (_, _) => UpdateMenu();

        _tray = new NotifyIcon { ContextMenuStrip = menu, Visible = true, Text = "LMonitor — загрузка…" };
        SetIcon(MakeIcon("…", Palette.Muted, alert: false));
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowPopup(); };

        _timer = new System.Windows.Forms.Timer();
        _timer.Tick += async (_, _) => await RefreshAsync();
        _egressTimer = new System.Windows.Forms.Timer();
        _egressTimer.Tick += async (_, _) => await CheckEgressAsync();
        _fastTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _fastTimer.Tick += (_, _) => FastTick();
        ApplyTimers();
        _timer.Start();
        _egressTimer.Start();
        _fastTimer.Start();

        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;

        // Seed the adapter state, then probe right away: at logon Claude may already be running.
        _guard.OnAdapters(Egress.VpnAdapters());
        _ = CheckEgressAsync();
        _ = RefreshAsync();
        EnsureStrip();
    }

    /// <summary>"Какие лимиты показывать": strip limits (5 h / week) and which services appear at all.</summary>
    private ToolStripMenuItem BuildLimitsMenu()
    {
        var root = new ToolStripMenuItem("Какие лимиты показывать");
        root.DropDownItems.Add(new ToolStripMenuItem("На полоске:") { Enabled = false });
        foreach (var (id, name) in AppConfig.LimitModes)
        {
            var item = new ToolStripMenuItem(name) { Tag = "mode:" + id };
            item.Click += (_, _) =>
            {
                _config.StripLimits = id;
                _config.Save();
                Redraw();
            };
            root.DropDownItems.Add(item);
        }
        root.DropDownItems.Add(new ToolStripSeparator());
        root.DropDownItems.Add(new ToolStripMenuItem("Сервисы (полоска, окно, подсказка):") { Enabled = false });
        foreach (var (id, name) in new[] { ("claude", "Claude Code"), ("codex", "OpenAI Codex"), ("antigravity", "Antigravity") })
        {
            var item = new ToolStripMenuItem(name) { Tag = "svc:" + id };
            item.Click += (_, _) =>
            {
                if (_config.IsShown(id)) _config.HiddenProviders.Add(id);
                else _config.HiddenProviders.RemoveAll(h => string.Equals(h, id, StringComparison.OrdinalIgnoreCase));
                _config.Save();
                Redraw();
            };
            root.DropDownItems.Add(item);
        }
        root.DropDownOpening += (_, _) =>
        {
            foreach (var i in root.DropDownItems.OfType<ToolStripMenuItem>())
            {
                if (i.Tag is not string t) continue;
                if (t.StartsWith("mode:")) i.Checked = t[5..] == _config.StripLimits;
                else if (t.StartsWith("svc:")) i.Checked = _config.IsShown(t[4..]);
            }
        };
        return root;
    }

    private void ApplyTimers()
    {
        _timer.Interval = Math.Max(15, _config.RefreshSeconds) * 1000;
        int egress = _config.LeakGuard ? _config.GuardSeconds : Math.Max(30, _config.EgressSeconds);
        _egressTimer.Interval = Math.Max(5, egress) * 1000;
    }

    // ---- network / guard ---------------------------------------------------------------------

    private void OnNetworkChanged(object? sender, EventArgs e)
    {
        // Pool thread. The adapter check is instant and needs no UI: do it here, first.
        _guard.OnAdapters(Egress.VpnAdapters());
        // Then confirm with Cloudflare once routes settle.
        _popup.BeginInvoke(async () =>
        {
            await Task.Delay(1000);
            await CheckEgressAsync();
            await Task.Delay(4000);
            await CheckEgressAsync();
        });
    }

    private void FastTick()
    {
        // Adapters every second, as a backstop for missed network-change events.
        var adapters = Egress.VpnAdapters();
        var key = string.Join("|", adapters);
        _guard.OnAdapters(adapters);
        if (key != _lastAdapters)
        {
            _lastAdapters = key;
            _ = CheckEgressAsync();
        }

        if (_strip is not null)
        {
            if (_strip.IsDead) { _strip.Dispose(); _strip = null; EnsureStrip(); }
            else _strip.Maintain();
        }
    }

    private async Task CheckEgressAsync()
    {
        if (!_config.EgressCheck && !_config.LeakGuard) { _egress = null; Redraw(); return; }
        if (_probing) return;
        _probing = true;
        try
        {
            var report = await Task.Run(Egress.CheckAsync);
            _egress = report;
            _guard.OnEgress(report);
            Redraw();
        }
        catch { }
        finally { _probing = false; }
    }

    private void OnLeakStarted(string reason, int killed)
    {
        _overlay.ShowLeak(reason, killed, _config.GuardProcessNames);
        try { _tray.ShowBalloonTip(10000, "Утечка VPN", reason, ToolTipIcon.Error); } catch { }
        Redraw();
    }

    private void OnLeakEnded()
    {
        _overlay.ShowRestored();
        Redraw();
    }

    /// <summary>
    /// End-to-end test of everything after the probe: every probe reports the first blocked
    /// country for 20 seconds, so the guard closes Claude and shows the warning; then real
    /// probes resume and the green "restored" message must appear.
    /// </summary>
    private void RunGuardTest()
    {
        var country = _config.BlockedCountries.FirstOrDefault() ?? "RU";
        if (MessageBox.Show(
                $"LMonitor на 20 секунд сделает вид, что Anthropic видит вас из {Egress.CountryName(country)} ({country}).\n\n" +
                "Защита должна закрыть Claude (все окна и сессии Claude Code) и показать красное предупреждение. " +
                "Через 20 секунд проверка вернётся к настоящей, и должно появиться зелёное сообщение.\n\nЗапустить тест?",
                "LMonitor — тест защиты", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        if (!_config.LeakGuard)
        {
            MessageBox.Show("Защита выключена — сначала включите её в меню.", "LMonitor");
            return;
        }

        _simulation?.Cancel();
        var cts = _simulation = new CancellationTokenSource();
        Egress.SimulatedCountry = country;
        _ = CheckEgressAsync();
        _popup.BeginInvoke(async () =>
        {
            try { await Task.Delay(20000, cts.Token); } catch { return; }
            Egress.SimulatedCountry = null;
            _probing = false;
            await CheckEgressAsync();
        });
    }

    // ---- providers / UI ----------------------------------------------------------------------

    private void UpdateMenu()
    {
        _autostartItem.Checked = Setup.AutostartEnabled;
        _stripItem.Checked = _config.TaskbarStrip;
        _guardItem.Checked = _config.LeakGuard;
        var state = Setup.ClaudeHookState(out _);
        _hookItem.Text = state switch
        {
            Setup.HookState.Ours => "Строка состояния Claude Code подключена ✓",
            Setup.HookState.Foreign => "Claude Code: занята своей строкой состояния",
            _ => "Подключить строку состояния Claude Code",
        };
        _hookItem.Enabled = state != Setup.HookState.Ours;
    }

    private void EnsureStrip()
    {
        if (!_config.TaskbarStrip)
        {
            if (_strip is not null) { _strip.Release(); _strip.Dispose(); _strip = null; }
            return;
        }
        if (_strip is not null) return;
        var strip = new TaskbarStrip();
        strip.Clicked += ShowPopup;
        strip.RightClicked += () => { UpdateMenu(); _tray.ContextMenuStrip?.Show(Cursor.Position); };
        strip.SetData(_snaps, _egress, _config, _guard.State);
        if (strip.Embed()) _strip = strip;
        else strip.Dispose(); // no horizontal Win10 taskbar found; FastTick does not retry by design
    }

    private async void ShowPopup()
    {
        _popup.SetData(_snaps, _egress, _config);
        _popup.ShowNearCursor();
        await RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            var cfg = AppConfig.Load();
            cfg.LeakGuard = _config.LeakGuard; // menu toggles are saved; keep in step either way
            _config = cfg;
            ApplyTimers();
            var claude = Task.Run(ClaudeProvider.Read);
            var codex = Task.Run(CodexProvider.Read);
            var agy = Task.Run(() => AntigravityProvider.ReadAsync());
            await Task.WhenAll(claude, codex, agy);
            _snaps = new List<ProviderSnapshot> { claude.Result, codex.Result, agy.Result }
                .Where(s => s.Status != ProviderStatus.NotInstalled).ToList();
            Redraw();
        }
        catch (Exception ex)
        {
            _tray.Text = Trim("LMonitor: ошибка — " + ex.Message);
        }
        finally { _refreshing = false; }
    }

    private void Redraw()
    {
        UpdateTray();
        _popup.SetData(_snaps, _egress, _config);
        _strip?.SetData(_snaps, _egress, _config, _guard.State);
        _picker?.RefreshPreviews();
    }

    private void ShowStylePicker()
    {
        _picker ??= new StylePickerForm(
            () => new StylePickerForm.PickerData(_snaps, _egress, _config, _guard.State,
                                                 _strip?.Background ?? Color.FromArgb(32, 32, 32)),
            id =>
            {
                _config.StripStyle = id;
                _config.Save();
                Redraw();
            });
        _picker.ShowPicker();
    }

    private void UpdateTray()
    {
        // The icon number: Claude's tightest window; if Claude has no data, the tightest of the rest.
        var shown = _config.Shown(_snaps);
        var claude = shown.FirstOrDefault(s => s.Id == "claude");
        double? value = claude?.MinRemaining ?? shown.Select(s => s.MinRemaining).Where(v => v.HasValue).DefaultIfEmpty(null).Min();

        bool blocked = _guard.State == LeakGuard.GuardState.Leak ||
                       (_egress is not null && _egress.All.Any(p => _config.IsBlocked(p.Country)));
        var color = value is null ? Palette.Muted : Palette.ForRemaining(value.Value);
        SetIcon(MakeIcon(value is null ? "–" : ((int)Math.Round(value.Value)).ToString(), color, blocked));

        var lines = new List<string>();
        foreach (var s in shown)
        {
            if (s.Windows.Count == 0) { lines.Add($"{Short(s.Title)}: нет данных"); continue; }
            lines.Add($"{Short(s.Title)}: " + string.Join(" · ", s.Windows.Take(2).Select(w => $"{ShortLabel(w.Label)} {w.RemainingPercent:0}%")));
        }
        if (_egress is not null)
            lines.Add($"VPN: {_egress.ClaudeApi.Country ?? _egress.Claude.Country ?? "?"}" + (blocked ? " ⚠ УТЕЧКА" : ""));
        _tray.Text = Trim(string.Join("\n", lines));
    }


    private static string Short(string title) => title.Replace("OpenAI ", "").Replace(" Code", "");
    private static string ShortLabel(string l) => l switch { "5 часов" => "5ч", "Неделя" => "нед", "30 дней" => "30д", _ => l.Length > 14 ? l[..14] : l };
    private static string Trim(string s) => s.Length <= 127 ? s : s[..126] + "…";

    private void SetIcon(Icon icon)
    {
        var old = _currentIcon;
        _tray.Icon = icon;
        _currentIcon = icon;
        old?.Dispose();
    }

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr handle);

    private static Icon MakeIcon(string text, Color bg, bool alert)
    {
        int size = Math.Max(16, SystemInformation.SmallIconSize.Width);
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);
            float r = size * 0.22f;
            using (var path = Rounded(new RectangleF(0, 0, size, size), r))
            using (var b = new SolidBrush(bg))
                g.FillPath(b, path);

            float fontPx = text.Length >= 3 ? size * 0.50f : size * 0.68f;
            using var font = new Font("Segoe UI", fontPx, FontStyle.Bold, GraphicsUnit.Pixel);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            using var fg = new SolidBrush(Color.FromArgb(20, 20, 20));
            g.DrawString(text, font, fg, new RectangleF(-size * 0.1f, 0, size * 1.2f, size + 1), sf);

            if (alert)
            {
                float d = size * 0.42f;
                using var red = new SolidBrush(Palette.Red);
                using var ring = new Pen(Color.White, Math.Max(1, size / 16f));
                g.FillEllipse(red, size - d, 0, d - 0.5f, d - 0.5f);
                g.DrawEllipse(ring, size - d, 0, d - 0.5f, d - 0.5f);
            }
        }
        var h = bmp.GetHicon();
        var icon = (Icon)Icon.FromHandle(h).Clone();
        DestroyIcon(h);
        return icon;
    }

    internal static GraphicsPath Rounded(RectangleF rc, float r)
    {
        var p = new GraphicsPath();
        float d = r * 2;
        p.AddArc(rc.X, rc.Y, d, d, 180, 90);
        p.AddArc(rc.Right - d, rc.Y, d, d, 270, 90);
        p.AddArc(rc.Right - d, rc.Bottom - d, d, d, 0, 90);
        p.AddArc(rc.X, rc.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    protected override void ExitThreadCore()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged;
        _timer.Stop();
        _egressTimer.Stop();
        _fastTimer.Stop();
        _guard.Dispose();
        if (_strip is not null) { _strip.Release(); _strip.Dispose(); }
        _overlay.Dispose();
        _picker?.Dispose();
        _quitWait.Unregister(null);
        _quitEvent.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        _popup.Dispose();
        _currentIcon?.Dispose();
        base.ExitThreadCore();
    }
}

internal static class Palette
{
    public static readonly Color Bg = Color.FromArgb(32, 33, 36);
    public static readonly Color Fg = Color.FromArgb(232, 234, 237);
    public static readonly Color Muted = Color.FromArgb(154, 160, 166);
    public static readonly Color Track = Color.FromArgb(60, 64, 67);
    public static readonly Color Green = Color.FromArgb(52, 168, 83);
    public static readonly Color Amber = Color.FromArgb(251, 188, 4);
    public static readonly Color Red = Color.FromArgb(234, 67, 53);

    public static Color ForRemaining(double pct) => pct >= 50 ? Green : pct >= 20 ? Amber : Red;
}
