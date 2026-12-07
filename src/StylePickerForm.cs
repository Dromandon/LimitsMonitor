using System.Runtime.InteropServices;

namespace LMonitor;

/// <summary>
/// Window for choosing the taskbar strip's look: every style drawn with the current data, at the
/// real size and on the taskbar's colour. A click applies the style at once.
/// </summary>
internal sealed class StylePickerForm : Form
{
    public sealed record PickerData(IReadOnlyList<ProviderSnapshot> Snaps, EgressReport? Egress, AppConfig Config,
                                    LeakGuard.GuardState Guard, Color TaskbarColor);

    private readonly Func<PickerData> _data;
    private readonly Action<string> _select;
    private readonly List<(string Id, string Name, Bitmap Preview)> _items = new();
    private readonly List<Rectangle> _rows = new();
    private string _current = "table";
    private int _hover = -1;

    private float S => DeviceDpi / 96f;
    private int Px(float v) => (int)Math.Round(v * S);

    public StylePickerForm(Func<PickerData> data, Action<string> select)
    {
        _data = data;
        _select = select;
        Text = "LMonitor — вид полоски";
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Palette.Bg;
        DoubleBuffered = true;
        KeyPreview = true;
        TopMost = true;
        try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int on = 1; // dark title bar (Windows 10 2004+; older builds ignore it)
        try { DwmSetWindowAttribute(Handle, 20, ref on, sizeof(int)); } catch { }
    }

    /// <summary>Redraws every preview from the current data and shows the window in front.</summary>
    public void ShowPicker()
    {
        Rebuild();
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    /// <summary>Call when data changes while the window is open.</summary>
    public void RefreshPreviews()
    {
        if (Visible) Rebuild();
    }

    private void Rebuild()
    {
        var d = _data();
        _current = d.Config.StripStyle;
        foreach (var it in _items) it.Preview.Dispose();
        _items.Clear();

        using var strip = new TaskbarStrip();
        foreach (var (id, name) in TaskbarStrip.Styles)
        {
            var cfg = new AppConfig { StripStyle = id, BlockedCountries = d.Config.BlockedCountries };
            strip.SetData(d.Snaps, d.Egress, cfg, d.Guard);
            _items.Add((id, name, strip.RenderBitmap(Px(40), d.TaskbarColor, S)));
        }

        int pad = Px(16), nameW = Px(190), rowH = Px(40) + Px(14);
        int previewW = _items.Max(i => i.Preview.Width);
        int top = Px(58);
        _rows.Clear();
        for (int i = 0; i < _items.Count; i++)
            _rows.Add(new Rectangle(pad, top + i * (rowH + Px(4)), nameW + previewW + Px(14), rowH));
        int bottom = _rows[^1].Bottom + Px(46);
        ClientSize = new Size(_rows[0].Right + pad, bottom);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        int pad = Px(16);
        using var title = new Font("Segoe UI", 15 * S, FontStyle.Bold, GraphicsUnit.Pixel);
        using var name = new Font("Segoe UI", 13 * S, GraphicsUnit.Pixel);
        using var nameB = new Font("Segoe UI", 13 * S, FontStyle.Bold, GraphicsUnit.Pixel);
        using var small = new Font("Segoe UI", 11.5f * S, GraphicsUnit.Pixel);

        TextRenderer.DrawText(g, "Вид полоски на панели задач", title, new Point(pad, Px(14)), Palette.Fg, TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, "Так полоска выглядит сейчас, с вашими данными. Клик — применить.", small,
            new Point(pad, Px(36)), Palette.Muted, TextFormatFlags.NoPadding);

        for (int i = 0; i < _items.Count && i < _rows.Count; i++)
        {
            var r = _rows[i];
            var (id, label, preview) = _items[i];
            bool sel = id == _current;
            if (sel || i == _hover)
            {
                using var b = new SolidBrush(sel ? Color.FromArgb(52, 56, 62) : Color.FromArgb(42, 44, 48));
                using var path = TrayApp.Rounded(r, Px(8));
                g.FillPath(b, path);
                if (sel)
                {
                    using var pen = new Pen(Palette.Green, Math.Max(1f, 1.5f * S));
                    g.DrawPath(pen, path);
                }
            }

            // radio mark
            int d = Px(16), cx = r.X + Px(12), cy = r.Y + r.Height / 2;
            using (var pen = new Pen(sel ? Palette.Green : Palette.Muted, Math.Max(1f, 1.5f * S)))
                g.DrawEllipse(pen, cx, cy - d / 2f, d, d);
            if (sel)
                using (var dot = new SolidBrush(Palette.Green))
                    g.FillEllipse(dot, cx + d * 0.25f, cy - d / 4f, d / 2f, d / 2f);

            TextRenderer.DrawText(g, $"{i + 1}. {label}", sel ? nameB : name,
                new Rectangle(cx + d + Px(10), r.Y, Px(150), r.Height), sel ? Palette.Fg : Color.FromArgb(200, 200, 200),
                TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);

            g.DrawImage(preview, r.X + Px(190), r.Y + (r.Height - preview.Height) / 2, preview.Width, preview.Height);
        }

        var last = _rows.Count > 0 ? _rows[^1].Bottom : Px(60);
        TextRenderer.DrawText(g, "Переключить можно и правым кликом по полоске → «Вид полоски». Esc — закрыть.", small,
            new Point(pad, last + Px(16)), Palette.Muted, TextFormatFlags.NoPadding);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int h = _rows.FindIndex(r => r.Contains(e.Location));
        Cursor = h >= 0 ? Cursors.Hand : Cursors.Default;
        if (h != _hover) { _hover = h; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover != -1) { _hover = -1; Invalidate(); }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        int i = _rows.FindIndex(r => r.Contains(e.Location));
        if (i < 0 || i >= _items.Count) return;
        _current = _items[i].Id;
        _select(_current);
        Invalidate();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) Close();
        base.OnKeyDown(e);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Keep the window for next time; only hide it (the app exit disposes it).
        if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) foreach (var it in _items) it.Preview.Dispose();
        base.Dispose(disposing);
    }

    /// <summary>Dev aid: draw the window into a PNG.</summary>
    public void RenderTo(string path)
    {
        Rebuild();
        using var bmp = new Bitmap(ClientSize.Width, ClientSize.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Palette.Bg);
            OnPaint(new PaintEventArgs(g, ClientRectangle));
        }
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}
