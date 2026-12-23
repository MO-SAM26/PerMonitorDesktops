using System.Drawing.Drawing2D;

namespace PerMonitorDesktops;

/// <summary>Small "Desktop 2" indicator shown in the middle of the monitor that switched.</summary>
internal sealed class Overlay : Form
{
    private readonly System.Windows.Forms.Timer _hideTimer = new() { Interval = 700 };
    private readonly System.Windows.Forms.Timer _fadeTimer = new() { Interval = 15 };
    private int _desktop, _count;
    private bool _empty;
    private float _scale = 1f;

    public Overlay()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        BackColor = Color.FromArgb(32, 32, 32);
        DoubleBuffered = true;
        AutoScaleMode = AutoScaleMode.None;
        _hideTimer.Tick += (_, _) => { _hideTimer.Stop(); _fadeTimer.Start(); };
        _fadeTimer.Tick += (_, _) =>
        {
            Opacity -= 0.08;
            if (Opacity <= 0.05) { _fadeTimer.Stop(); Hide(); }
        };
    }

    protected override void WndProc(ref Message m)
    {
        // We size ourselves for the target monitor; don't let Windows rescale us again when moving
        // between monitors with different scaling (WM_DPICHANGED).
        if (m.Msg == 0x02E0) return;
        base.WndProc(ref m);
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // no activate, tool window (no taskbar/alt-tab), topmost, click-through
            cp.ExStyle |= 0x08000000 | 0x80 | 0x8 | 0x20 | 0x80000;
            return cp;
        }
    }

    public void ShowFor(Screen screen, int desktop, int count, bool empty)
    {
        _desktop = desktop; _count = count; _empty = empty;

        var center = new Point(screen.Bounds.Left + screen.Bounds.Width / 2, screen.Bounds.Top + screen.Bounds.Height / 2);
        _scale = 1f;
        var hmon = Native.MonitorFromPoint(center, 2);
        if (Native.GetDpiForMonitor(hmon, 0, out uint dpi, out _) == 0) _scale = dpi / 96f;

        int w = (int)(Math.Max(220, 40 + count * 30) * _scale), h = (int)(104 * _scale);
        Bounds = new Rectangle(center.X - w / 2, center.Y - h / 2, w, h);
        using (var path = Rounded(new Rectangle(0, 0, w, h), (int)(16 * _scale)))
            Region = new Region(path);

        _fadeTimer.Stop();
        Opacity = 0.92;
        if (!Visible) Show();
        Invalidate();
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

        using var font = new Font("Segoe UI Semibold", 22f * _scale, GraphicsUnit.Pixel);
        string text = $"Desktop {_desktop + 1}";
        var size = g.MeasureString(text, font);
        g.DrawString(text, font, Brushes.White, (Width - size.Width) / 2, 16 * _scale);

        float dot = 10 * _scale, gap = 12 * _scale;
        float total = _count * dot + (_count - 1) * gap;
        float x = (Width - total) / 2, y = 62 * _scale;
        using var on = new SolidBrush(Color.FromArgb(0, 120, 215));
        using var off = new SolidBrush(Color.FromArgb(90, 90, 90));
        for (int i = 0; i < _count; i++)
        {
            g.FillEllipse(i == _desktop ? on : off, x, y, dot, dot);
            x += dot + gap;
        }

        if (_empty)
        {
            using var small = new Font("Segoe UI", 12f * _scale, GraphicsUnit.Pixel);
            const string label = "empty";
            var s = g.MeasureString(label, small);
            using var grey = new SolidBrush(Color.FromArgb(150, 150, 150));
            g.DrawString(label, small, grey, (Width - s.Width) / 2, 78 * _scale);
        }
    }

    private static GraphicsPath Rounded(Rectangle r, int radius)
    {
        var p = new GraphicsPath();
        int d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _hideTimer.Dispose(); _fadeTimer.Dispose(); }
        base.Dispose(disposing);
    }
}
