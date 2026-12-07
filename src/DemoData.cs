using System.Drawing.Drawing2D;

namespace LMonitor;

/// <summary>
/// Made-up data for screenshots in the documentation: no real IP, account or usage gets into a picture.
/// Also draws the application icon.
/// </summary>
internal static class DemoData
{
    public static List<ProviderSnapshot> Snapshots()
    {
        var now = DateTimeOffset.Now;
        return new List<ProviderSnapshot>
        {
            new()
            {
                Id = "claude", Title = "Claude Code", Status = ProviderStatus.Ready, Plan = "Claude", MeasuredAt = now.AddMinutes(-1),
                Windows =
                {
                    new QuotaWindow("5 часов", 72, now.AddHours(2).AddMinutes(14), 300),
                    new QuotaWindow("Неделя", 38, now.AddDays(3).AddHours(5), 10080),
                },
            },
            new()
            {
                Id = "codex", Title = "OpenAI Codex", Status = ProviderStatus.Ready, Plan = "тариф plus", MeasuredAt = now.AddMinutes(-20),
                Windows =
                {
                    new QuotaWindow("5 часов", 91, now.AddHours(3), 300),
                    new QuotaWindow("Неделя", 64, now.AddDays(4), 10080),
                },
            },
            new()
            {
                Id = "antigravity", Title = "Antigravity", Status = ProviderStatus.Ready, Plan = "Pro", MeasuredAt = now,
                Windows =
                {
                    new QuotaWindow("5 часов", 15, now.AddHours(1).AddMinutes(40), 300),
                    new QuotaWindow("Неделя", 57, now.AddDays(5).AddHours(2), 10080),
                },
            },
        };
    }

    public static EgressReport Egress(string country = "DE") =>
        new(new EgressProbe("Claude", country, null, null),
            new EgressProbe("Claude API", country, null, null),
            new EgressProbe("ChatGPT", country, null, null),
            new[] { "WireGuard Tunnel" },
            DateTimeOffset.Now);

    // ---- application icon ------------------------------------------------------------------------

    /// <summary>Two ring gauges on a dark rounded square, the same look as the "Кольца" strip.</summary>
    public static Bitmap DrawIcon(int size)
    {
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);
        float s = size / 256f;
        using (var bg = new SolidBrush(Color.FromArgb(32, 33, 36)))
        using (var path = TrayApp.Rounded(new RectangleF(8 * s, 8 * s, 240 * s, 240 * s), 52 * s))
            g.FillPath(bg, path);

        void Ring(float inset, float stroke, float pct, Color c)
        {
            var r = new RectangleF(inset * s, inset * s, (256 - 2 * inset) * s, (256 - 2 * inset) * s);
            using var track = new Pen(Color.FromArgb(70, 74, 80), stroke * s);
            g.DrawEllipse(track, r);
            using var pen = new Pen(c, stroke * s) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawArc(pen, r, -90, 360 * pct);
        }
        Ring(52, 30, 0.72f, Palette.Green);
        Ring(96, 26, 0.40f, Palette.Amber);
        return bmp;
    }

    /// <summary>Writes a multi-size .ico (PNG-compressed entries).</summary>
    public static void WriteIco(string path)
    {
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 256 };
        var images = sizes.Select(sz =>
        {
            using var b = DrawIcon(sz);
            using var ms = new MemoryStream();
            b.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            return ms.ToArray();
        }).ToList();

        using var fs = File.Create(path);
        using var w = new BinaryWriter(fs);
        w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
        int offset = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++)
        {
            w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
            w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
            w.Write((byte)0); w.Write((byte)0);
            w.Write((short)1); w.Write((short)32);
            w.Write(images[i].Length); w.Write(offset);
            offset += images[i].Length;
        }
        foreach (var img in images) w.Write(img);
    }

    /// <summary>Renders every picture used in the documentation into <paramref name="dir"/>.</summary>
    public static void RenderDocs(string dir)
    {
        Directory.CreateDirectory(dir);
        var snaps = Snapshots();
        var egress = Egress();
        TaskbarStrip.RenderStyleSheet(Path.Combine(dir, "strip-styles.png"), snaps, egress, 1.5f);
        foreach (var (id, _) in TaskbarStrip.Styles.Take(1))
        {
            using var s = new TaskbarStrip();
            s.SetData(snaps, egress, new AppConfig { StripStyle = id }, LeakGuard.GuardState.Ok);
            s.RenderTo(Path.Combine(dir, "strip.png"), 60, Color.FromArgb(32, 32, 32), 1.5f);
        }
        using (var p = new PopupForm()) p.RenderTo(Path.Combine(dir, "popup.png"), snaps, egress, new AppConfig());
        using (var o = new WarningOverlay()) o.RenderLeakTo(Path.Combine(dir, "leak-warning.png"));
        using (var picker = new StylePickerForm(
                   () => new StylePickerForm.PickerData(snaps, egress, new AppConfig { StripStyle = "rings" }, LeakGuard.GuardState.Ok,
                                                        Color.FromArgb(32, 32, 32)), _ => { }))
            picker.RenderTo(Path.Combine(dir, "style-picker.png"));
        using (var icon = DrawIcon(256)) icon.Save(Path.Combine(dir, "icon.png"), System.Drawing.Imaging.ImageFormat.Png);
    }
}
