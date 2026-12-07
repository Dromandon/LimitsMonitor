namespace LMonitor;

/// <summary>Borderless dark panel shown next to the tray icon. Everything is drawn by hand.</summary>
internal sealed class PopupForm : Form
{
    private IReadOnlyList<ProviderSnapshot> _snaps = Array.Empty<ProviderSnapshot>();
    private EgressReport? _egress;
    private AppConfig _config = new();

    private const int BaseWidth = 360;
    private float S => DeviceDpi / 96f;
    private int Px(float v) => (int)Math.Round(v * S);

    public PopupForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Palette.Bg;
        DoubleBuffered = true;
        KeyPreview = true;
        Text = "LMonitor";
        _ = Handle; // create the window handle now so BeginInvoke works before first Show
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x80;        // WS_EX_TOOLWINDOW: no Alt+Tab entry
            cp.ClassStyle |= 0x20000;  // CS_DROPSHADOW
            return cp;
        }
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        Hide();
    }

    /// <summary>The "strip look" link at the bottom was clicked.</summary>
    public event Action? StylePickerRequested;
    private Rectangle _linkRect;
    private bool _linkHover;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        bool h = _linkRect.Contains(e.Location);
        Cursor = h ? Cursors.Hand : Cursors.Default;
        if (h != _linkHover) { _linkHover = h; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_linkHover) { _linkHover = false; Invalidate(); }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left || !_linkRect.Contains(e.Location)) return;
        Hide();
        StylePickerRequested?.Invoke();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) Hide();
        base.OnKeyDown(e);
    }

    public void SetData(IReadOnlyList<ProviderSnapshot> snaps, EgressReport? egress, AppConfig config)
    {
        _snaps = snaps;
        _egress = egress;
        _config = config;
        if (Visible)
        {
            var oldBottom = Bottom;
            ResizeToContent();
            Top = Math.Max(Screen.FromControl(this).WorkingArea.Top + Px(8), oldBottom - Height);
            Invalidate();
        }
    }

    public void ShowNearCursor()
    {
        ResizeToContent();
        var cur = Cursor.Position;
        var wa = Screen.FromPoint(cur).WorkingArea;
        int m = Px(8);
        int x = Math.Clamp(cur.X - Width / 2, wa.Left + m, wa.Right - Width - m);
        int y = Math.Clamp(cur.Y - Height - Px(12), wa.Top + m, wa.Bottom - Height - m);
        Location = new Point(x, y);
        Show();
        Activate();
    }

    public void RenderTo(string pngPath, IReadOnlyList<ProviderSnapshot> snaps, EgressReport? egress, AppConfig config)
    {
        SetData(snaps, egress, config);
        ResizeToContent();
        using var bmp = new Bitmap(Width, Height);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Palette.Bg);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            Render(g, draw: true);
        }
        bmp.Save(pngPath, System.Drawing.Imaging.ImageFormat.Png);
    }

    private void ResizeToContent()
    {
        using var g = CreateGraphics();
        int h = Render(g, draw: false);
        Size = new Size(Px(BaseWidth), h);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        Render(e.Graphics, draw: true);
        using var border = new Pen(Palette.Track);
        e.Graphics.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
    }

    // ---- drawing -----------------------------------------------------------------------------

    private Font F(float pt, FontStyle style = FontStyle.Regular) => new("Segoe UI", pt * S, style, GraphicsUnit.Pixel);

    /// <summary>Lays out (and optionally draws) the content; returns total height in pixels.</summary>
    private int Render(Graphics g, bool draw)
    {
        var now = DateTimeOffset.Now;
        int pad = Px(16), w = Px(BaseWidth) - pad * 2, y = Px(14);
        using var title = F(15, FontStyle.Bold);
        using var head = F(14, FontStyle.Bold);
        using var body = F(13);
        using var small = F(11.5f);

        void Text(string s, Font f, Color c, int x, int yy, int width, TextFormatFlags extra = 0)
        {
            if (draw) TextRenderer.DrawText(g, s, f, new Rectangle(x, yy, width, Px(400)), c,
                TextFormatFlags.NoPadding | TextFormatFlags.WordBreak | extra);
        }
        int Measure(string s, Font f, int width) =>
            TextRenderer.MeasureText(g, s, f, new Size(width, Px(400)), TextFormatFlags.NoPadding | TextFormatFlags.WordBreak).Height;
        void Separator()
        {
            y += Px(10);
            if (draw) { using var p = new Pen(Palette.Track); g.DrawLine(p, pad, y, pad + w, y); }
            y += Px(12);
        }

        Text("Лимиты ИИ", title, Palette.Fg, pad, y, w);
        Text(now.ToString("HH:mm"), small, Palette.Muted, pad, y + Px(3), w, TextFormatFlags.Right);
        y += Measure("Л", title, w) + Px(4);
        Separator();

        if (_snaps.Count == 0)
        {
            Text("Загрузка…", body, Palette.Muted, pad, y, w);
            y += Measure("З", body, w);
            Separator();
        }

        foreach (var s in _config.Shown(_snaps))
        {
            Text(s.Title, head, Palette.Fg, pad, y, w);
            var meta = new List<string>();
            if (s.Plan is not null) meta.Add(s.Plan);
            if (s.MeasuredAt is { } m) meta.Add(Fmt.Ago(m, now));
            Text(string.Join(" · ", meta), small, Palette.Muted, pad, y + Px(2), w, TextFormatFlags.Right);
            y += Measure("A", head, w) + Px(6);

            if (s.Message is not null)
            {
                var c = s.Status == ProviderStatus.Error ? Palette.Red : Palette.Muted;
                Text(s.Message, small, c, pad, y, w);
                y += Measure(s.Message, small, w) + Px(6);
            }

            foreach (var q in s.Windows)
            {
                double pct = q.RemainingPercent ?? 0;
                var color = q.RemainingPercent is null ? Palette.Muted : Palette.ForRemaining(pct);
                Text(q.Label, body, Palette.Fg, pad, y, w - Px(110), TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
                Text(q.RemainingPercent is null ? "—" : $"осталось {pct:0}%", body, color, pad, y, w, TextFormatFlags.Right);
                y += Measure("A", body, w) + Px(4);

                int barH = Px(6);
                if (draw)
                {
                    using var track = new SolidBrush(Palette.Track);
                    using var fill = new SolidBrush(color);
                    using var pTrack = TrayApp.Rounded(new RectangleF(pad, y, w, barH), barH / 2f);
                    g.FillPath(track, pTrack);
                    float fw = (float)(w * Math.Clamp(pct, 0, 100) / 100);
                    if (fw >= barH)
                    {
                        using var pFill = TrayApp.Rounded(new RectangleF(pad, y, fw, barH), barH / 2f);
                        g.FillPath(fill, pFill);
                    }
                }
                y += barH + Px(4);

                if (q.ResetsAt is { } r)
                {
                    var t = $"сброс через {Fmt.Until(r, now)} · {Fmt.ResetClock(r, now)}";
                    Text(t, small, Palette.Muted, pad, y, w);
                    y += Measure(t, small, w);
                }
                y += Px(8);
            }
            Separator();
        }

        // ---- network / VPN ----
        Text("Сеть / VPN", head, Palette.Fg, pad, y, w);
        y += Measure("A", head, w) + Px(6);
        {
            var g1 = _config.LeakGuard
                ? $"Защита от утечки: включена (проверка каждые {_config.GuardSeconds} с)"
                : "Защита от утечки: ВЫКЛЮЧЕНА";
            Text(g1, small, _config.LeakGuard ? Palette.Green : Palette.Amber, pad, y, w);
            y += Measure(g1, small, w) + Px(6);
        }
        if (!_config.EgressCheck && !_config.LeakGuard)
        {
            Text("Проверка страны отключена в config.json.", small, Palette.Muted, pad, y, w);
            y += Measure("A", small, w);
        }
        else if (_egress is null)
        {
            Text("Проверяю…", small, Palette.Muted, pad, y, w);
            y += Measure("A", small, w);
        }
        else
        {
            foreach (var p in _egress.All)
            {
                Text($"{p.Service} видит вас из", body, Palette.Fg, pad, y, w);
                string v; Color c;
                if (!p.Ok) { v = p.Error ?? "ошибка"; c = Palette.Amber; }
                else
                {
                    bool bad = _config.IsBlocked(p.Country);
                    v = $"{Egress.CountryName(p.Country!)} ({p.Country})" + (bad ? " ⚠" : "");
                    c = bad ? Palette.Red : Palette.Green;
                }
                Text(v, body, c, pad, y, w, TextFormatFlags.Right);
                y += Measure("A", body, w) + Px(6);
            }
            if (_egress.All.Any(p => _config.IsBlocked(p.Country)))
            {
                const string warn = "Трафик идёт из страны, где сервис недоступен — проверьте VPN.";
                Text(warn, small, Palette.Red, pad, y, w);
                y += Measure(warn, small, w) + Px(6);
            }
            var adapters = _egress.VpnAdapters.Count == 0
                ? "VPN-адаптер не найден (VPN может работать как прокси)"
                : "VPN-адаптер: " + string.Join(", ", _egress.VpnAdapters);
            Text(adapters, small, Palette.Muted, pad, y, w);
            y += Measure(adapters, small, w) + Px(2);
            var ip = _egress.All.Select(p => p.Ip).FirstOrDefault(i => i is not null);
            if (ip is not null)
            {
                var t = $"IP: {ip} · проверено {Fmt.Ago(_egress.CheckedAt, now)}";
                Text(t, small, Palette.Muted, pad, y, w);
                y += Measure(t, small, w);
            }
        }

        y += Px(12);
        if (draw) using (var p = new Pen(Palette.Track)) g.DrawLine(p, pad, y, pad + w, y);
        y += Px(8);
        {
            const string link = "Вид полоски на панели задач…";
            int lh = Measure(link, body, w);
            _linkRect = new Rectangle(pad, y - Px(4), w, lh + Px(8));
            if (draw && _linkHover)
                using (var b = new SolidBrush(Color.FromArgb(44, 47, 52)))
                using (var path = TrayApp.Rounded(_linkRect, Px(6)))
                    g.FillPath(b, path);
            Text(link, body, Color.FromArgb(138, 180, 248), pad, y, w, TextFormatFlags.HorizontalCenter);
            y += lh + Px(10);
        }
        const string hint = "Правый клик по значку или полоске — меню";
        Text(hint, small, Palette.Muted, pad, y, w, TextFormatFlags.HorizontalCenter);
        y += Measure(hint, small, w) + Px(14);
        return y;
    }
}
