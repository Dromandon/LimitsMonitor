using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace LMonitor;

/// <summary>
/// A strip embedded in the Windows 10 taskbar, next to the tray (the same technique
/// TrafficMonitor uses): our window becomes a child of the taskbar's ReBarWindow32, and the
/// task-button area (MSTaskSwWClass) is narrowed by our width. Explorer re-lays out the taskbar
/// now and then, so <see cref="Maintain"/> re-applies the layout; if Explorer restarts, the window
/// is destroyed with its parent and TrayApp creates a new strip.
///
/// Embedding links our UI thread's input queue with Explorer's: this window must never block.
/// It only paints data it is handed; all data gathering happens elsewhere on pool threads.
/// </summary>
internal sealed class TaskbarStrip : Form
{
    /// <summary>Strip looks, as stored in config.json, with their menu names.</summary>
    public static readonly (string Id, string Name)[] Styles =
    {
        ("table", "Таблица"),
        ("rings", "Кольца"),
        ("pills", "Плитки"),
        ("numbers", "Крупные числа"),
        ("battery", "Батарейки"),
        ("segments", "Сегменты"),
        ("badges", "Значки"),
        ("gauges", "Спидометры"),
    };

    private IReadOnlyList<ProviderSnapshot> _snaps = Array.Empty<ProviderSnapshot>();
    private EgressReport? _egress;
    private AppConfig _config = new();
    private LeakGuard.GuardState _guard = LeakGuard.GuardState.Unknown;
    private Color _bg = Color.FromArgb(32, 32, 32);
    private readonly ToolTip _tip = new() { InitialDelay = 300, ShowAlways = true };
    private IntPtr _bar, _taskList;
    private int _width;
    private DateTime _lastSample = DateTime.MinValue;

    /// <summary>The taskbar's colour as last sampled.</summary>
    public Color Background => _bg;
    public bool IsEmbedded { get; private set; }
    public bool IsDead { get; private set; }
    public event Action? Clicked;
    public event Action? RightClicked;

    public TaskbarStrip()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        Text = "LMonitor strip";
        Cursor = Cursors.Hand;
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        IsDead = true; // parent (Explorer) gone or we are closing
        base.OnHandleDestroyed(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        // Posted, not called: the menu's modal loop must not run inside a message Explorer is waiting on.
        if (e.Button == MouseButtons.Left) BeginInvoke(() => Clicked?.Invoke());
        else if (e.Button == MouseButtons.Right) BeginInvoke(() => RightClicked?.Invoke());
    }

    private const int WM_CONTEXTMENU = 0x007B, WM_NCRBUTTONUP = 0x00A5;

    protected override void WndProc(ref Message m)
    {
        // DefWindowProc forwards WM_CONTEXTMENU from a child window to its parent — here the taskbar,
        // which then shows Windows' own taskbar menu. We show ours instead, so swallow it.
        if (m.Msg is WM_CONTEXTMENU or WM_NCRBUTTONUP) { m.Result = IntPtr.Zero; return; }
        base.WndProc(ref m);
    }

    public void SetData(IReadOnlyList<ProviderSnapshot> snaps, EgressReport? egress, AppConfig config, LeakGuard.GuardState guard)
    {
        _snaps = snaps;
        _egress = egress;
        _config = config;
        _guard = guard;
        _tip.SetToolTip(this, BuildTooltip());
        if (IsEmbedded) { Maintain(); Invalidate(); }
    }

    // ---- embedding ---------------------------------------------------------------------------

    /// <summary>Embeds the strip into the taskbar. Returns false where that is not possible.</summary>
    public bool Embed()
    {
        var taskbar = FindWindow("Shell_TrayWnd", null);
        _bar = taskbar == IntPtr.Zero ? IntPtr.Zero : FindWindowEx(taskbar, IntPtr.Zero, "ReBarWindow32", null);
        _taskList = _bar == IntPtr.Zero ? IntPtr.Zero : FindWindowEx(_bar, IntPtr.Zero, "MSTaskSwWClass", null);
        if (_taskList == IntPtr.Zero) return false;

        GetWindowRect(_bar, out var rb);
        if (rb.Height > rb.Width) return false; // vertical taskbar: not supported

        _ = Handle;
        var style = GetWindowLong(Handle, GWL_STYLE);
        style = (style & ~WS_POPUP) | WS_CHILD | WS_VISIBLE;
        SetWindowLong(Handle, GWL_STYLE, style);
        SetParent(Handle, _bar);
        IsEmbedded = true;
        Maintain();
        return true;
    }

    /// <summary>Keeps our slot at the right end of the task-button area. Cheap; call every second.</summary>
    public void Maintain()
    {
        if (!IsEmbedded || IsDead) return;
        if (!IsWindow(_bar) || !IsWindow(_taskList) || GetParent(Handle) != _bar) { IsDead = true; return; }

        GetWindowRect(_bar, out var rb);
        GetWindowRect(_taskList, out var rt);
        int barH = rb.Height;
        _width = Draw(null, Scale(), barH);

        int listLeft = rt.Left - rb.Left, listTop = rt.Top - rb.Top;
        int wantListWidth = rb.Width - listLeft - _width;
        if (wantListWidth < 100) { Visible = false; return; }

        if (rt.Width != wantListWidth)
            MoveWindow(_taskList, listLeft, listTop, wantListWidth, rt.Height, true);

        var want = new Rectangle(listLeft + wantListWidth, 0, _width, barH);
        if (Bounds != want) MoveWindow(Handle, want.X, want.Y, want.Width, want.Height, true);
        if (!Visible) Visible = true;

        if ((DateTime.Now - _lastSample).TotalSeconds > 10)
        {
            _lastSample = DateTime.Now;
            // The taskbar's colour, sampled from the task-button area's empty top edge.
            var c = SamplePixel(rb.Left + listLeft + wantListWidth - 3, rb.Top + 1);
            if (c is { } col && col != _bg) { _bg = col; Invalidate(); }
        }
    }

    /// <summary>Gives the task buttons their space back (on exit or when the strip is turned off).</summary>
    public void Release()
    {
        if (!IsEmbedded) return;
        IsEmbedded = false;
        try
        {
            if (IsWindow(_bar) && IsWindow(_taskList))
            {
                GetWindowRect(_bar, out var rb);
                GetWindowRect(_taskList, out var rt);
                MoveWindow(_taskList, rt.Left - rb.Left, rt.Top - rb.Top, rb.Width - (rt.Left - rb.Left), rt.Height, true);
            }
            if (!IsDead) SetParent(Handle, IntPtr.Zero);
        }
        catch { }
    }

    private float Scale() => _bar != IntPtr.Zero ? Math.Max(1f, GetDpiForWindow(_bar) / 96f) : Math.Max(1f, DeviceDpi / 96f);

    // ---- data --------------------------------------------------------------------------------

    private sealed record Meter(double? Pct, string Label)
    {
        public string Text => Pct is double p ? $"{p:0}%" : "—";
    }

    /// <summary>One service on the strip: one or two meters (short window first).</summary>
    private sealed record Group(string Name, string Abbr, Color Brand, IReadOnlyList<Meter> Meters)
    {
        public bool Pair => Meters.Count > 1;
        public double? Tightest => Meters.Where(m => m.Pct is not null).Select(m => m.Pct).Min();
    }

    private static readonly (string Id, string Name, string Abbr, Color Brand)[] Services =
    {
        ("claude", "Claude", "C", Color.FromArgb(217, 119, 87)),
        ("codex", "Codex", "Cx", Color.FromArgb(16, 163, 127)),
        ("antigravity", "AG", "AG", Color.FromArgb(66, 133, 244)),
    };

    /// <summary>The services to draw, in a fixed order, with the meters the config asks for.</summary>
    private List<Group> Groups()
    {
        var list = new List<Group>();
        foreach (var (id, name, abbr, brand) in Services)
        {
            if (!_config.IsShown(id)) continue;
            var snap = _snaps.FirstOrDefault(s => s.Id == id);
            if (snap is null && _snaps.Count > 0) continue; // not installed (before the first load: placeholders)
            list.Add(new Group(name, abbr, brand, MetersFor(snap)));
        }
        return list;
    }

    private List<Meter> MetersFor(ProviderSnapshot? snap)
    {
        static Meter Mk(QuotaWindow? w) => new(w?.RemainingPercent, Fmt.MeterLabel(w?.Minutes));
        var s = snap?.ShortWindow;
        var l = snap?.LongWindow;
        switch (_config.StripLimits)
        {
            case "short": return new() { Mk(s ?? l) };
            case "long": return new() { Mk(l ?? s) };
            case "tightest":
                if (s is null || l is null) return new() { Mk(s ?? l) };
                return new() { Mk((l.RemainingPercent ?? 101) < (s.RemainingPercent ?? 101) ? l : s) };
            default:
                return s is not null && l is not null ? new() { Mk(s), Mk(l) } : new() { Mk(s ?? l) };
        }
    }

    private bool Leak => _guard == LeakGuard.GuardState.Leak ||
                         (_egress is not null && _egress.All.Any(p => _config.IsBlocked(p.Country)));

    private string Country => _egress?.ClaudeApi.Country ?? _egress?.Claude.Country ?? "?";

    // The Anthropic API's view decides the colour.
    private Color VpnColor => Leak ? Palette.Red : _egress?.ClaudeApi.Ok == true ? Palette.Green : Palette.Amber;

    // ---- drawing -----------------------------------------------------------------------------
    //
    // Every style is one method that both measures and paints: with g == null it only returns
    // the width, so the measured and the painted layout can never disagree.

    private Graphics? _g;
    private float _s;
    private Color _fg, _muted, _track;

    private int P(float v) => (int)Math.Round(v * _s);
    private Font F(float px, bool bold = false) => new("Segoe UI", px * _s, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
    private Color Col(Meter m) => m.Pct is double p ? Palette.ForRemaining(p) : _muted;

    private const TextFormatFlags TF = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix |
                                       TextFormatFlags.VerticalCenter;

    private static int TW(string t, Font f) =>
        t.Length == 0 ? 0 : TextRenderer.MeasureText(t, f, new Size(int.MaxValue, int.MaxValue), TF).Width;

    /// <summary>Draws text vertically centred on <paramref name="cy"/>; returns the x after it.</summary>
    private int Txt(string t, Font f, int x, int cy, Color c, int boxW = 0, HorizontalAlignment align = HorizontalAlignment.Left)
    {
        int w = TW(t, f);
        if (_g is not null && t.Length > 0)
        {
            int bw = Math.Max(boxW, w);
            var flags = TF | (align == HorizontalAlignment.Right ? TextFormatFlags.Right :
                              align == HorizontalAlignment.Center ? TextFormatFlags.HorizontalCenter : 0);
            int h = f.Height + 4;
            TextRenderer.DrawText(_g, t, f, new Rectangle(x, cy - h / 2, bw, h), c, flags);
        }
        return x + Math.Max(boxW, w);
    }

    private void Dot(int x, int cy, int d, Color c)
    {
        if (_g is null) return;
        using var b = new SolidBrush(c);
        _g.FillEllipse(b, x, cy - d / 2f, d, d);
    }

    private int Draw(Graphics? g, float s, int h)
    {
        _g = g;
        _s = s;
        var bg = Leak ? Blend(_bg, Palette.Red, 0.28f) : _bg;
        bool dark = bg.GetBrightness() < 0.5f;
        _fg = dark ? Color.FromArgb(235, 235, 235) : Color.FromArgb(25, 25, 25);
        _muted = dark ? Color.FromArgb(150, 150, 150) : Color.FromArgb(95, 95, 95);
        _track = dark ? Color.FromArgb(60, 255, 255, 255) : Color.FromArgb(45, 0, 0, 0);
        if (g is not null)
        {
            g.Clear(bg);
            g.SmoothingMode = SmoothingMode.AntiAlias;
        }
        try
        {
            return _config.StripStyle switch
            {
                "rings" => Rings(h),
                "pills" => Pills(h),
                "numbers" => Numbers(h),
                "battery" => Grid(h, P(36), (x, cy, m) => Battery(x, cy, m), showValue: false),
                "segments" => Grid(h, P(10 * 4 - 1), (x, cy, m) => Segments(x, cy, m), showValue: true),
                "badges" => Badges(h),
                "gauges" => Gauges(h),
                _ => Grid(h, P(30), (x, cy, m) => Bar(x, cy - Math.Max(3, P(4)) / 2, P(30), Math.Max(3, P(4)), m.Pct, Col(m)), showValue: true),
            };
        }
        finally { _g = null; }
    }

    protected override void OnPaint(PaintEventArgs e) => Draw(e.Graphics, Scale(), Height);

    // Two rows: label | meter | value, each column aligned like a table. The meter is a bar,
    // a battery or LED segments depending on the style.
    private int Grid(int h, int meterW, Action<int, int, Meter> meter, bool showValue)
    {
        using var lf = F(11);
        using var vf = F(11.5f, true);
        int y1 = (int)Math.Round(h * 0.29), y2 = h - y1;
        int x = P(10), gap = P(16), inner = P(6);
        int vw = showValue ? TW("100%", vf) : 0, vInner = showValue ? inner : 0;

        void Column(List<(string label, Meter m)> rows)
        {
            int lw = rows.Max(r => TW(r.label, lf));
            for (int i = 0; i < rows.Count; i++)
            {
                var (label, m) = rows[i];
                int y = rows.Count == 1 ? h / 2 : i == 0 ? y1 : y2;
                Txt(label, lf, x, y, _muted);
                int bx = x + lw + inner;
                if (_g is not null) meter(bx, y, m);
                if (showValue) Txt(m.Text, vf, bx + meterW + inner, y, Col(m), vw, HorizontalAlignment.Right);
            }
            x += lw + inner + meterW + vInner + vw + gap;
        }

        // A service with two limits takes a column (name / "неделя"); two single-limit services share one.
        (string, Meter)? pending = null;
        foreach (var grp in Groups())
        {
            if (grp.Pair)
            {
                if (pending is { } p) { Column(new() { p }); pending = null; }
                Column(new() { (grp.Name, grp.Meters[0]), (grp.Meters[1].Label, grp.Meters[1]) });
            }
            else if (pending is { } p)
            {
                Column(new() { p, (grp.Name, grp.Meters[0]) });
                pending = null;
            }
            else pending = (grp.Name, grp.Meters[0]);
        }
        if (pending is { } last) Column(new() { last });

        string top = Leak ? "УТЕЧКА" : "VPN";
        int d = P(7);
        int cw = Math.Max(TW(top, Leak ? vf : lf), d + P(5) + TW(Country, vf));
        Txt(top, Leak ? vf : lf, x, y1, Leak ? Palette.Red : _muted);
        Dot(x, y2, d, VpnColor);
        Txt(Country, vf, x + d + P(5), y2, VpnColor);
        return x + cw + P(10);
    }

    private void Bar(int x, int y, int w, int hgt, double? pct, Color c)
    {
        if (_g is null) return;
        using (var t = new SolidBrush(_track)) FillRound(_g, t, new RectangleF(x, y, w, hgt), hgt / 2f);
        if (pct is double p && p > 0)
            using (var f = new SolidBrush(c))
                FillRound(_g, f, new RectangleF(x, y, Math.Max(hgt, (float)(w * Math.Clamp(p, 0, 100) / 100)), hgt), hgt / 2f);
    }

    // A ring gauge per provider (Claude: two concentric rings, 5 h outside, week inside) with a caption.
    private int Rings(int h)
    {
        using var lf = F(10.5f);
        using var vf = F(11.5f, true);
        using var sep = F(11.5f);
        int y1 = (int)Math.Round(h * 0.31), y2 = h - y1;
        int d = (int)Math.Round(h * 0.66), cy = h / 2;
        float stroke = Math.Max(2.5f, 3.2f * _s);
        int x = P(10), gap = P(16), inner = P(7);

        int Caption(int cx, string name, Func<int, int> values)
        {
            int nw = TW(name, lf);
            int vwid = values(int.MinValue);
            Txt(name, lf, cx, y1, _muted);
            if (_g is not null) values(cx);
            return cx + Math.Max(nw, vwid);
        }

        foreach (var grp in Groups())
        {
            var a = grp.Meters[0];
            Ring(x, cy, d, stroke, a);
            if (grp.Pair)
            {
                // Two concentric rings: 5 hours outside, week inside.
                var b = grp.Meters[1];
                float off = stroke + 1.5f * _s;
                Ring(x + off, cy, d - 2 * off, stroke, b);
                x = Caption(x + d + inner, grp.Name, vx => Pair(vx, y2, vf, sep, a, b)) + gap;
            }
            else
                x = Caption(x + d + inner, grp.Name, vx => vx == int.MinValue ? TW(a.Text, vf) : Txt(a.Text, vf, vx, y2, Col(a))) + gap;
        }

        // VPN: a filled disc with the country inside.
        if (_g is not null)
        {
            using var fill = new SolidBrush(Color.FromArgb(70, VpnColor));
            using var pen = new Pen(VpnColor, stroke);
            var r = new RectangleF(x + stroke / 2, cy - d / 2f + stroke / 2, d - stroke, d - stroke);
            _g.FillEllipse(fill, r);
            _g.DrawEllipse(pen, r);
        }
        using (var cf = F(10f, true)) Txt(Country, cf, x, cy, _fg, d, HorizontalAlignment.Center);
        x += d;
        if (Leak) x = Txt("УТЕЧКА", vf, x + inner, cy, Palette.Red);
        return x + P(10);
    }

    /// <summary>"70% · 46%" with each number in its own colour; returns the width when measuring.</summary>
    private int Pair(int x, int cy, Font vf, Font sf, Meter a, Meter b, Color? mono = null)
    {
        if (x == int.MinValue) return TW(a.Text, vf) + TW(" · ", sf) + TW(b.Text, vf);
        x = Txt(a.Text, vf, x, cy, mono ?? Col(a));
        x = Txt(" · ", sf, x, cy, mono ?? _muted);
        return Txt(b.Text, vf, x, cy, mono ?? Col(b));
    }

    private void Ring(float x, float cy, float d, float stroke, Meter m)
    {
        if (_g is null) return;
        var r = new RectangleF(x + stroke / 2, cy - d / 2 + stroke / 2, d - stroke, d - stroke);
        using (var t = new Pen(_track, stroke)) _g.DrawEllipse(t, r);
        if (m.Pct is double p && p > 0)
        {
            using var pen = new Pen(Col(m), stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            _g.DrawArc(pen, r, -90, (float)(360 * Math.Clamp(p, 0, 100) / 100));
        }
    }

    // Rounded tiles whose background fills up to the provider's tightest limit.
    private int Pills(int h)
    {
        using var nf = F(11);
        using var vf = F(11.5f, true);
        using var sf = F(11.5f);
        int ph = Math.Min(h - P(10), P(26)), top = (h - ph) / 2, cy = h / 2;
        int x = P(8), gap = P(6), pad = P(9), inner = P(6);

        int Tile(string name, Color nameColor, double? fillPct, Color fillColor, Func<int, int> values)
        {
            int w = pad + TW(name, nf) + inner + values(int.MinValue) + pad;
            if (_g is not null)
            {
                var rect = new RectangleF(x, top, w, ph);
                using (var t = new SolidBrush(_track)) FillRound(_g, t, rect, P(7));
                if (fillPct is double p && p > 0)
                {
                    var state = _g.Save();
                    _g.SetClip(new RectangleF(x, top, (float)(w * Math.Clamp(p, 0, 100) / 100), ph));
                    using (var f = new SolidBrush(Color.FromArgb(110, fillColor))) FillRound(_g, f, rect, P(7));
                    _g.Restore(state);
                }
                int tx = Txt(name, nf, x + pad, cy, nameColor) + inner;
                values(tx);
            }
            x += w + gap;
            return w;
        }

        foreach (var grp in Groups())
        {
            var tight = grp.Tightest;
            var a = grp.Meters[0];
            if (grp.Pair)
            {
                var b = grp.Meters[1];
                Tile(grp.Name, _fg, tight, tight is double t ? Palette.ForRemaining(t) : _muted, vx => Pair(vx, cy, vf, sf, a, b, _fg));
            }
            else
                Tile(grp.Name, _fg, a.Pct, Col(a), vx => vx == int.MinValue ? TW(a.Text, vf) : Txt(a.Text, vf, vx, cy, _fg));
        }
        string vpnText = Leak ? $"УТЕЧКА {Country}" : Country;
        Tile("VPN", _fg, 100, VpnColor, vx => vx == int.MinValue ? TW(vpnText, vf) : Txt(vpnText, vf, vx, cy, _fg));
        return x - gap + P(8);
    }

    // Dashboard look: big coloured numbers, small captions under them, thin separators between groups.
    private int Numbers(int h)
    {
        using var vf = F(14.5f, true);
        using var lf = F(9.5f);
        int y1 = (int)Math.Round(h * 0.40), y2 = (int)Math.Round(h * 0.79);
        int x = P(8), col = P(6), sepGap = P(9);

        void Cell(string value, Color c, string label, Color lc)
        {
            int w = Math.Max(TW(value, vf), TW(label, lf));
            Txt(value, vf, x, y1, c, w, HorizontalAlignment.Center);
            Txt(label, lf, x, y2, lc, w, HorizontalAlignment.Center);
            x += w + col;
        }
        void Sep()
        {
            x += sepGap - col;
            if (_g is not null) using (var p = new Pen(_track, Math.Max(1, P(1)))) _g.DrawLine(p, x, P(9), x, h - P(9));
            x += sepGap;
        }

        var groups = Groups();
        for (int i = 0; i < groups.Count; i++)
        {
            var grp = groups[i];
            if (i > 0 && (grp.Pair || groups[i - 1].Pair)) Sep();
            var a = grp.Meters[0];
            if (grp.Pair)
            {
                var b = grp.Meters[1];
                Cell(a.Text, Col(a), $"{grp.Name} {a.Label}".TrimEnd(), _muted);
                Cell(b.Text, Col(b), b.Label, _muted);
            }
            else Cell(a.Text, Col(a), grp.Name, _muted);
        }
        if (groups.Count > 0) Sep();
        Cell(Country, VpnColor, Leak ? "УТЕЧКА" : "VPN", Leak ? Palette.Red : _muted);
        return x - col + P(8);
    }

    /// <summary>A small battery with the percentage printed on it (meter for <see cref="Grid"/>).</summary>
    private void Battery(int x, int cy, Meter m)
    {
        if (_g is null) return;
        float bw = P(32), bh = P(13), nubW = Math.Max(2, P(2.5f)), nubH = P(6), pw = Math.Max(1f, 1.3f * _s);
        var body = new RectangleF(x + pw / 2, cy - bh / 2, bw - pw, bh);
        using (var pen = new Pen(Color.FromArgb(150, _fg), pw)) _g.DrawRectangle(pen, body.X, body.Y, body.Width, body.Height);
        using (var nub = new SolidBrush(Color.FromArgb(150, _fg))) _g.FillRectangle(nub, x + bw, cy - nubH / 2, nubW, nubH);
        if (m.Pct is double p && p > 0)
        {
            float inset = pw + Math.Max(1, P(1));
            var inner = new RectangleF(body.X + inset - pw / 2, body.Y + inset - pw / 2, body.Width - 2 * inset + pw, body.Height - 2 * inset + pw);
            using var f = new SolidBrush(Col(m));
            _g.FillRectangle(f, inner.X, inner.Y, (float)(inner.Width * Math.Clamp(p, 0, 100) / 100), inner.Height);
        }
        using var tf = F(9.5f, true);
        string t = m.Pct is double v ? $"{v:0}" : "—";
        Txt(t, tf, x + 1, cy + 1, Color.FromArgb(15, 15, 15), (int)bw, HorizontalAlignment.Center); // shadow
        Txt(t, tf, x, cy, Color.White, (int)bw, HorizontalAlignment.Center);
    }

    /// <summary>Ten LED segments, one per 10 % (meter for <see cref="Grid"/>).</summary>
    private void Segments(int x, int cy, Meter m)
    {
        if (_g is null) return;
        int sw = P(3), sg = P(1), sh = P(10);
        int lit = m.Pct is double p && p > 0 ? (int)Math.Ceiling(Math.Clamp(p, 0, 100) / 10) : 0;
        using var on = new SolidBrush(Col(m));
        using var off = new SolidBrush(_track);
        for (int i = 0; i < 10; i++)
            _g.FillRectangle(i < lit ? on : off, x + i * (sw + sg), cy - sh / 2, sw, sh);
    }

    // App-icon style: a coloured square per service, its numbers next to it.
    private int Badges(int h)
    {
        using var bf = F(11, true);
        using var vf = F(11.5f, true);
        using var big = F(12.5f, true);
        int sq = Math.Min(P(26), h - P(10)), cy = h / 2, x = P(10), gap = P(14), inner = P(6);
        int y1 = (int)Math.Round(h * 0.30), y2 = h - y1;

        void Badge(string text, Color c)
        {
            if (_g is not null)
                using (var b = new SolidBrush(c)) FillRound(_g, b, new RectangleF(x, cy - sq / 2f, sq, sq), P(6));
            Txt(text, bf, x, cy, Color.White, sq, HorizontalAlignment.Center);
            x += sq + inner;
        }

        foreach (var grp in Groups())
        {
            Badge(grp.Abbr, grp.Brand);
            var a = grp.Meters[0];
            if (grp.Pair)
            {
                var b = grp.Meters[1];
                int vw = Math.Max(TW(a.Text, vf), TW(b.Text, vf));
                Txt(a.Text, vf, x, y1, Col(a), vw, HorizontalAlignment.Right);
                Txt(b.Text, vf, x, y2, Col(b), vw, HorizontalAlignment.Right);
                x += vw + gap;
            }
            else x = Txt(a.Text, big, x, cy, Col(a)) + gap;
        }

        Badge(Country, VpnColor);
        if (Leak) x = Txt("УТЕЧКА", big, x, cy, Palette.Red) + inner;
        return x - inner + P(10);
    }

    // Dashboard dials: a half-circle gauge per limit, the number inside, a caption below.
    private int Gauges(int h)
    {
        using var vf = F(11, true);
        using var lf = F(9.5f);
        int gw = Math.Min(P(38), (h - P(6)) * 2 - P(14));
        float stroke = Math.Max(2.5f, 3.2f * _s);
        int top = P(4), x = P(8), col = P(6), sepGap = P(8);
        int arcCy = top + gw / 2, vy = arcCy - P(5), ly = h - P(7);

        void Dial(string value, double? pct, Color c, string label, Color lc)
        {
            int w = Math.Max(gw, TW(label, lf));
            if (_g is not null)
            {
                var r = new RectangleF(x + (w - gw) / 2f + stroke / 2, top + stroke / 2, gw - stroke, gw - stroke);
                using (var t = new Pen(_track, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    _g.DrawArc(t, r, 180, 180);
                if (pct is double p && p > 0)
                    using (var pen = new Pen(c, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        _g.DrawArc(pen, r, 180, (float)(180 * Math.Clamp(p, 0, 100) / 100));
            }
            Txt(value, vf, x, vy, c == _muted ? _muted : _fg, w, HorizontalAlignment.Center);
            Txt(label, lf, x, ly, lc, w, HorizontalAlignment.Center);
            x += w + col;
        }
        void Sep()
        {
            x += sepGap - col;
            if (_g is not null) using (var p = new Pen(_track, Math.Max(1, P(1)))) _g.DrawLine(p, x, P(9), x, h - P(9));
            x += sepGap;
        }
        string N(Meter m) => m.Pct is double p ? $"{p:0}" : "—";

        var groups = Groups();
        for (int i = 0; i < groups.Count; i++)
        {
            var grp = groups[i];
            if (i > 0 && (grp.Pair || groups[i - 1].Pair)) Sep();
            var a = grp.Meters[0];
            Dial(N(a), a.Pct, Col(a), grp.Name, _muted);
            if (grp.Pair)
            {
                var b = grp.Meters[1];
                Dial(N(b), b.Pct, Col(b), b.Label, _muted);
            }
        }
        if (groups.Count > 0) Sep();
        Dial(Country, 100, VpnColor, Leak ? "УТЕЧКА" : "VPN", Leak ? Palette.Red : _muted);
        return x - col + P(8);
    }

    private static void FillRound(Graphics g, Brush b, RectangleF r, float radius)
    {
        radius = Math.Min(radius, Math.Min(r.Width, r.Height) / 2);
        if (radius < 0.5f) { g.FillRectangle(b, r); return; }
        using var path = new GraphicsPath();
        float dd = radius * 2;
        path.AddArc(r.X, r.Y, dd, dd, 180, 90);
        path.AddArc(r.Right - dd, r.Y, dd, dd, 270, 90);
        path.AddArc(r.Right - dd, r.Bottom - dd, dd, dd, 0, 90);
        path.AddArc(r.X, r.Bottom - dd, dd, dd, 90, 90);
        path.CloseFigure();
        g.FillPath(b, path);
    }

    private static Color Blend(Color a, Color b, float t) =>
        Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));

    private string BuildTooltip()
    {
        var now = DateTimeOffset.Now;
        var lines = new List<string>();
        foreach (var s in _config.Shown(_snaps))
        {
            if (s.Windows.Count == 0) { lines.Add($"{s.Title}: нет данных"); continue; }
            foreach (var w in s.Windows.Take(4))
                lines.Add($"{s.Title} · {w.Label}: {w.RemainingPercent:0}%" +
                          (w.ResetsAt is { } r ? $", сброс через {Fmt.Until(r, now)}" : ""));
        }
        if (_egress is not null)
            foreach (var p in _egress.All)
                lines.Add($"{p.Service} видит: " + (p.Ok ? p.Country : p.Error));
        if (_guard == LeakGuard.GuardState.Leak) lines.Add("ЗАЩИТА: утечка VPN, Claude закрывается");
        lines.Add("Клик — подробности");
        return string.Join("\n", lines);
    }

    /// <summary>Test aid: draw the strip into a PNG at the given taskbar height and scale.</summary>
    public void RenderTo(string path, int height, Color background, float scale = 1f)
    {
        using var bmp = RenderBitmap(height, background, scale);
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    public Bitmap RenderBitmap(int height, Color background, float scale = 1f)
    {
        _bg = background;
        int w = Draw(null, scale, height);
        var bmp = new Bitmap(w, height, System.Drawing.Imaging.PixelFormat.Format24bppRgb); // GDI text breaks alpha
        using (var g = Graphics.FromImage(bmp)) Draw(g, scale, height);
        return bmp;
    }

    /// <summary>Dev aid: every style, normal and leaking, on one sheet.</summary>
    public static void RenderStyleSheet(string path, IReadOnlyList<ProviderSnapshot> snaps, EgressReport egress, float scale,
                                        AppConfig? baseConfig = null)
    {
        baseConfig ??= new AppConfig();
        var bg = Color.FromArgb(32, 32, 32);
        int h = (int)Math.Round(40 * scale), pad = (int)(16 * scale), capW = (int)(130 * scale);
        var leaked = egress with { ClaudeApi = egress.ClaudeApi with { Country = "RU" } };
        var rows = new List<(string name, Bitmap ok, Bitmap leak)>();
        using var strip = new TaskbarStrip();
        foreach (var (id, name) in Styles)
        {
            var cfg = baseConfig.WithStyle(id);
            strip.SetData(snaps, egress, cfg, LeakGuard.GuardState.Ok);
            var ok = strip.RenderBitmap(h, bg, scale);
            strip.SetData(snaps, leaked, cfg, LeakGuard.GuardState.Leak);
            rows.Add((name, ok, strip.RenderBitmap(h, bg, scale)));
        }
        int okW = rows.Max(r => r.ok.Width), leakW = rows.Max(r => r.leak.Width);
        int W = pad + capW + okW + pad * 2 + leakW + pad, rowH = h + pad;
        int top = (int)(30 * scale);
        using var sheet = new Bitmap(W, top + rows.Count * rowH + pad);
        using (var g = Graphics.FromImage(sheet))
        {
            g.Clear(Color.FromArgb(20, 20, 20));
            using var cap = new Font("Segoe UI", 13 * scale, FontStyle.Bold, GraphicsUnit.Pixel);
            using var hdr = new Font("Segoe UI", 11 * scale, GraphicsUnit.Pixel);
            var mut = Color.FromArgb(140, 140, 140);
            TextRenderer.DrawText(g, "обычно", hdr, new Point(pad + capW, (int)(8 * scale)), mut);
            TextRenderer.DrawText(g, "при утечке", hdr, new Point(pad + capW + okW + pad * 2, (int)(8 * scale)), mut);
            for (int i = 0; i < rows.Count; i++)
            {
                int y = top + i * rowH;
                TextRenderer.DrawText(g, $"{i + 1}. {rows[i].name}", cap, new Rectangle(pad, y, capW, h), Color.White,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                g.DrawImage(rows[i].ok, pad + capW, y);
                g.DrawImage(rows[i].leak, pad + capW + okW + pad * 2, y);
            }
        }
        foreach (var r in rows) { r.ok.Dispose(); r.leak.Dispose(); }
        sheet.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    // ---- Win32 -------------------------------------------------------------------------------

    private const int GWL_STYLE = -16;
    private const int WS_CHILD = 0x40000000, WS_POPUP = unchecked((int)0x80000000), WS_VISIBLE = 0x10000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; public int Width => Right - Left; public int Height => Bottom - Top; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string cls, string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string? name);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern bool MoveWindow(IntPtr h, int x, int y, int w, int hgt, bool repaint);
    [DllImport("user32.dll")] private static extern IntPtr SetParent(IntPtr child, IntPtr parent);
    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int idx);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr h, int idx, int value);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern uint GetPixel(IntPtr dc, int x, int y);

    private static Color? SamplePixel(int x, int y)
    {
        var dc = GetDC(IntPtr.Zero);
        try
        {
            uint c = GetPixel(dc, x, y);
            if (c == 0xFFFFFFFF) return null; // CLR_INVALID
            return Color.FromArgb((int)(c & 0xFF), (int)((c >> 8) & 0xFF), (int)((c >> 16) & 0xFF));
        }
        finally { ReleaseDC(IntPtr.Zero, dc); }
    }
}
