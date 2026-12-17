using System.Drawing.Text;
using Microsoft.Win32;

namespace PerMonitorDesktops;

/// <summary>Tray icon, menu and shortcut handling.</summary>
internal sealed class TrayApp : ApplicationContext
{
    private readonly Settings _settings = Settings.Load();
    private readonly DesktopManager _manager;
    private readonly KeyboardHook _hook;
    private readonly NotifyIcon _tray;
    private readonly Overlay _overlay = new();
    private readonly Control _ui = new();
    private readonly System.Windows.Forms.Timer _iconTimer = new() { Interval = 400 };
    private IntPtr _iconHandle;
    private string _iconKey = "";
    private bool _paused;

    public TrayApp()
    {
        _ = _ui.Handle; // create a handle so we can BeginInvoke onto the UI thread
        _manager = new DesktopManager(_settings);

        _tray = new NotifyIcon { Visible = true, ContextMenuStrip = new ContextMenuStrip() };
        _tray.ContextMenuStrip.Opening += (_, _) => BuildMenu();
        UpdateIcon(force: true);

        _hook = new KeyboardHook { ShortcutPressed = OnShortcut };

        _iconTimer.Tick += (_, _) => UpdateIcon();
        _iconTimer.Start();
        SystemEvents.DisplaySettingsChanged += OnDisplaysChanged;
        SystemEvents.SessionEnding += OnSessionEnding;

        int recovered = DesktopManager.RecoverFromPreviousRun();
        _tray.ShowBalloonTip(3000, "Per-Monitor Desktops is running",
            recovered > 0
                ? $"Restored {recovered} window(s) left hidden by a previous run.\nCtrl+Win+←/→ switches only the monitor under your mouse."
                : "Ctrl+Win+←/→ now switches only the monitor under your mouse.",
            ToolTipIcon.Info);
    }

    // ------------------------------------------------------------------ shortcuts

    /// <summary>Runs inside the keyboard hook: decide fast, do the work later.</summary>
    private bool OnShortcut(int vk, bool shift)
    {
        if (_paused) return false;

        Action? action = null;
        if (vk == Native.VK_LEFT || vk == Native.VK_RIGHT)
        {
            int delta = vk == Native.VK_LEFT ? -1 : 1;
            action = shift ? () => MoveWindow(cur => cur + delta) : () => Switch(m => m.SwitchBy(CursorScreen(), delta));
        }
        else if (vk >= 0x31 && vk <= 0x39) // 1..9
        {
            int index = vk - 0x31;
            if (index >= _settings.DesktopCount) return false;
            action = shift ? () => MoveWindow(_ => index) : () => Switch(m => m.SwitchTo(CursorScreen(), index));
        }
        if (action == null) return false;

        _ui.BeginInvoke(() =>
        {
            Native.TapDummyKey();
            action();
        });
        return true;
    }

    private void Switch(Func<DesktopManager, bool> doSwitch)
    {
        var screen = CursorScreen();
        doSwitch(_manager);
        ShowOverlay(screen);
        UpdateIcon(force: true);
    }

    private void MoveWindow(Func<int, int> target)
    {
        var screen = _manager.MoveActiveWindow(target);
        if (screen != null) ShowOverlay(screen);
        UpdateIcon(force: true);
    }

    private void ShowOverlay(Screen screen)
    {
        if (!_settings.ShowOverlay) return;
        int desktop = _manager.CurrentDesktop(screen);
        // Windows on screen right now = whatever isn't hidden; approximate "empty" from bookkeeping.
        int visible = CountVisibleOn(screen);
        _overlay.ShowFor(screen, desktop, _manager.DesktopCount, visible);
    }

    private static int CountVisibleOn(Screen screen)
    {
        // Rough count only used for the "empty" hint in the overlay.
        int n = 0;
        Native.EnumWindows((h, _) =>
        {
            if (Native.IsWindowVisible(h) && !Native.IsIconic(h) && Native.GetWindowTextLength(h) > 0
                && Native.GetWindow(h, Native.GW_OWNER) == IntPtr.Zero && !Native.IsCloaked(h)
                && ((long)Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE) & Native.WS_EX_TOOLWINDOW) == 0
                && Screen.FromHandle(h).DeviceName == screen.DeviceName)
            {
                var cls = Native.ClassName(h);
                if (cls is not ("Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")) n++;
            }
            return true;
        }, IntPtr.Zero);
        return n;
    }

    private static Screen CursorScreen() => Screen.FromPoint(Cursor.Position);

    // ------------------------------------------------------------------ tray

    private void BuildMenu()
    {
        var menu = _tray.ContextMenuStrip!;
        menu.Items.Clear();

        var header = new ToolStripMenuItem("Per-Monitor Desktops") { Enabled = false };
        menu.Items.Add(header);

        var screens = Screen.AllScreens.OrderBy(s => s.Bounds.Left).ToArray();
        for (int i = 0; i < screens.Length; i++)
        {
            var s = screens[i];
            var item = new ToolStripMenuItem(
                $"Monitor {i + 1}{(s.Primary ? " (main)" : "")}: Desktop {_manager.CurrentDesktop(s) + 1}");
            for (int d = 0; d < _manager.DesktopCount; d++)
            {
                int target = d;
                int hidden = _manager.HiddenCount(s, d);
                var sub = new ToolStripMenuItem(
                    $"Desktop {d + 1}" + (hidden > 0 ? $"  ({hidden} window{(hidden == 1 ? "" : "s")})" : ""))
                {
                    Checked = _manager.CurrentDesktop(s) == d,
                };
                sub.Click += (_, _) => { _manager.SwitchTo(s, target); ShowOverlay(s); UpdateIcon(force: true); };
                item.DropDownItems.Add(sub);
            }
            menu.Items.Add(item);
        }

        menu.Items.Add(new ToolStripSeparator());

        var count = new ToolStripMenuItem("Desktops per monitor");
        for (int n = 2; n <= 9; n++)
        {
            int value = n;
            var c = new ToolStripMenuItem(n.ToString()) { Checked = _settings.DesktopCount == n };
            c.Click += (_, _) =>
            {
                _settings.DesktopCount = value;
                _settings.Save();
                _manager.OnDesktopCountChanged();
                UpdateIcon(force: true);
            };
            count.DropDownItems.Add(c);
        }
        menu.Items.Add(count);

        var sticky = new ToolStripMenuItem("Show on all desktops");
        var names = _manager.ManagedProcessNames().Union(_settings.StickyProcesses, StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            string n = name;
            bool isSticky = _settings.StickyProcesses.Contains(n, StringComparer.OrdinalIgnoreCase);
            var s = new ToolStripMenuItem(n) { Checked = isSticky };
            s.Click += (_, _) =>
            {
                if (isSticky) _settings.StickyProcesses.RemoveAll(x => string.Equals(x, n, StringComparison.OrdinalIgnoreCase));
                else _settings.StickyProcesses.Add(n);
                _settings.Save();
                _manager.OnStickyChanged();
            };
            sticky.DropDownItems.Add(s);
        }
        if (sticky.DropDownItems.Count == 0) sticky.DropDownItems.Add(new ToolStripMenuItem("(no apps open)") { Enabled = false });
        menu.Items.Add(sticky);

        var overlay = new ToolStripMenuItem("Show desktop indicator") { Checked = _settings.ShowOverlay };
        overlay.Click += (_, _) => { _settings.ShowOverlay = !_settings.ShowOverlay; _settings.Save(); };
        menu.Items.Add(overlay);

        var wrap = new ToolStripMenuItem("Wrap around (last → first)") { Checked = _settings.WrapAround };
        wrap.Click += (_, _) => { _settings.WrapAround = !_settings.WrapAround; _settings.Save(); };
        menu.Items.Add(wrap);

        bool startup = false;
        try { startup = Settings.StartWithWindows; } catch { }
        var start = new ToolStripMenuItem("Start with Windows") { Checked = startup };
        start.Click += (_, _) =>
        {
            try { Settings.StartWithWindows = !startup; }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Per-Monitor Desktops"); }
        };
        menu.Items.Add(start);

        menu.Items.Add(new ToolStripSeparator());

        var pause = new ToolStripMenuItem(_paused ? "Resume" : "Pause (use normal Windows switching)");
        pause.Click += (_, _) =>
        {
            _paused = !_paused;
            if (_paused) _manager.RestoreAll();
            UpdateIcon(force: true);
        };
        menu.Items.Add(pause);

        var restore = new ToolStripMenuItem("Show all hidden windows");
        restore.Click += (_, _) => { _manager.RestoreAll(); UpdateIcon(force: true); };
        menu.Items.Add(restore);

        var help = new ToolStripMenuItem("Shortcuts…");
        help.Click += (_, _) => MessageBox.Show(
            "All shortcuts act on the monitor under your mouse pointer.\n\n" +
            "Ctrl + Win + ← / →\t\tPrevious / next desktop\n" +
            "Ctrl + Win + 1…9\t\tGo to desktop N\n" +
            "Ctrl + Win + Shift + ← / →\tTake the active window to the previous / next desktop\n" +
            "Ctrl + Win + Shift + 1…9\tTake the active window to desktop N\n\n" +
            "Exiting the app brings every hidden window back.",
            "Per-Monitor Desktops — shortcuts", MessageBoxButtons.OK, MessageBoxIcon.Information);
        menu.Items.Add(help);

        var exit = new ToolStripMenuItem("Exit (shows all windows)");
        exit.Click += (_, _) => ExitThread();
        menu.Items.Add(exit);
    }

    private void UpdateIcon(bool force = false)
    {
        var screen = CursorScreen();
        string label = _paused ? "II" : (_manager.CurrentDesktop(screen) + 1).ToString();
        string key = label + screen.DeviceName;
        if (!force && key == _iconKey) return;
        _iconKey = key;

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using var bg = new SolidBrush(_paused ? Color.FromArgb(110, 110, 110) : Color.FromArgb(0, 120, 215));
            g.FillRectangle(bg, 1, 1, 30, 30);
            using var font = new Font("Segoe UI", 18f, FontStyle.Bold, GraphicsUnit.Pixel);
            var size = g.MeasureString(label, font);
            g.DrawString(label, font, Brushes.White, (32 - size.Width) / 2, (32 - size.Height) / 2);
        }
        IntPtr h = bmp.GetHicon();
        var old = _iconHandle;
        _tray.Icon = Icon.FromHandle(h);
        _iconHandle = h;
        if (old != IntPtr.Zero) Native.DestroyIcon(old);

        var screens = Screen.AllScreens.OrderBy(s => s.Bounds.Left).ToArray();
        string tip = "Per-Monitor Desktops" + (_paused ? " (paused)" : "") + "\n" +
            string.Join("\n", screens.Select((s, i) => $"Monitor {i + 1}: Desktop {_manager.CurrentDesktop(s) + 1}"));
        _tray.Text = tip.Length > 127 ? tip[..127] : tip;
    }

    // ------------------------------------------------------------------ lifecycle

    private void OnDisplaysChanged(object? sender, EventArgs e) =>
        _ui.BeginInvoke(() => { _manager.OnDisplaysChanged(); UpdateIcon(force: true); });

    private void OnSessionEnding(object? sender, SessionEndingEventArgs e) => _manager.RestoreAll();

    /// <summary>Last-chance restore, e.g. from an unhandled exception.</summary>
    public void EmergencyRestore()
    {
        try { _manager.RestoreAll(); } catch { }
    }

    protected override void ExitThreadCore()
    {
        _manager.RestoreAll();
        _hook.Dispose();
        SystemEvents.DisplaySettingsChanged -= OnDisplaysChanged;
        SystemEvents.SessionEnding -= OnSessionEnding;
        _iconTimer.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        _overlay.Dispose();
        if (_iconHandle != IntPtr.Zero) Native.DestroyIcon(_iconHandle);
        base.ExitThreadCore();
    }
}
