namespace LMonitor;

/// <summary>Big always-on-top warning in the middle of the screen: red for a leak, green when it is over.</summary>
internal sealed class WarningOverlay : Form
{
    private string _title = "", _body = "";
    private Color _bg = Palette.Red;
    private readonly Button _ok;
    private readonly System.Windows.Forms.Timer _autoHide = new() { Interval = 8000 };

    public WarningOverlay()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        DoubleBuffered = true;
        AutoScaleMode = AutoScaleMode.None;
        Text = "LMonitor — VPN";

        _ok = new Button
        {
            Text = "Понятно",
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.White,
            ForeColor = Color.FromArgb(30, 30, 30),
            Font = new Font("Segoe UI", 14f, FontStyle.Bold),
        };
        _ok.FlatAppearance.BorderSize = 0;
        _ok.Click += (_, _) => Hide();
        Controls.Add(_ok);
        _autoHide.Tick += (_, _) => { _autoHide.Stop(); Hide(); };
        _ = Handle;
    }

    protected override CreateParams CreateParams
    {
        get { var cp = base.CreateParams; cp.ExStyle |= 0x80; return cp; } // WS_EX_TOOLWINDOW
    }

    public void ShowLeak(string reason, int killed, IReadOnlyList<string> processNames)
    {
        _autoHide.Stop();
        _bg = Color.FromArgb(183, 28, 28);
        _title = "⚠  УТЕЧКА VPN";
        var names = string.Join(", ", processNames.Select(n => n + ".exe"));
        _body = reason + "\n\n" +
                (killed > 0 ? $"Claude закрыт (процессов: {killed})." : "Claude не был запущен.") +
                $"\nПока VPN не восстановится, LMonitor будет сразу закрывать {names}." +
                "\n\nВключите VPN. Когда Anthropic снова увидит разрешённую страну, здесь появится зелёное сообщение.";
        ShowCentered();
    }

    public void ShowRestored()
    {
        _bg = Color.FromArgb(27, 128, 62);
        _title = "✓  VPN восстановлен";
        _body = "Anthropic снова видит разрешённую страну. Claude можно запускать.";
        ShowCentered();
        _autoHide.Start();
    }

    private void ShowCentered()
    {
        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        var size = new Size(Math.Max(640, wa.Width * 55 / 100), Math.Max(360, wa.Height * 45 / 100));
        Bounds = new Rectangle(wa.Left + (wa.Width - size.Width) / 2, wa.Top + (wa.Height - size.Height) / 2, size.Width, size.Height);
        BackColor = _bg;
        float s = DeviceDpi / 96f;
        _ok.Size = new Size((int)(180 * s), (int)(48 * s));
        _ok.Location = new Point((Width - _ok.Width) / 2, Height - _ok.Height - (int)(28 * s));
        Invalidate();
        if (!Visible) Show();
        Activate();
        BringToFront();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        float s = DeviceDpi / 96f;
        int pad = (int)(40 * s);
        using var titleFont = new Font("Segoe UI", 34f * s, FontStyle.Bold, GraphicsUnit.Pixel);
        using var bodyFont = new Font("Segoe UI", 20f * s, FontStyle.Regular, GraphicsUnit.Pixel);
        int y = (int)(32 * s);
        var tf = TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPadding;
        TextRenderer.DrawText(e.Graphics, _title, titleFont, new Rectangle(pad, y, Width - pad * 2, (int)(60 * s)), Color.White, tf);
        y += (int)(76 * s);
        TextRenderer.DrawText(e.Graphics, _body, bodyFont, new Rectangle(pad, y, Width - pad * 2, _ok.Top - y - (int)(12 * s)), Color.White, tf);
    }

    /// <summary>Test aid: draws the leak screen to a PNG without showing anything.</summary>
    public void RenderLeakTo(string path)
    {
        _title = "⚠  УТЕЧКА VPN";
        _bg = Color.FromArgb(183, 28, 28);
        _body = "Claude API видит вас из страны Russia (RU) — ТЕСТ\n\nClaude закрыт (процессов: 3)." +
                "\nПока VPN не восстановится, LMonitor будет сразу закрывать claude.exe." +
                "\n\nВключите VPN. Когда Anthropic снова увидит разрешённую страну, здесь появится зелёное сообщение.";
        Size = new Size(960, 480);
        BackColor = _bg;
        _ok.Size = new Size(180, 48);
        _ok.Location = new Point((Width - _ok.Width) / 2, Height - _ok.Height - 28);
        using var bmp = new Bitmap(Width, Height);
        DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height));
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }
}
