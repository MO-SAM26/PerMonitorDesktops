using System.Diagnostics;
using System.Text.Json;

namespace PerMonitorDesktops;

/// <summary>
/// Gives every monitor its own set of desktops.
///
/// How it works: windows that are visible on a monitor belong to that monitor's current desktop.
/// Switching desktops on one monitor hides that monitor's windows (remembering which desktop
/// they belong to) and shows the windows remembered for the target desktop. Other monitors are
/// never touched. Only hidden windows need to be tracked, so dragging a window to another
/// monitor just works.
/// </summary>
internal sealed class DesktopManager : IDisposable
{
    private sealed class HiddenWindow
    {
        public long Handle { get; set; }
        public uint Pid { get; set; }
        public string Monitor { get; set; } = "";
        public int Desktop { get; set; }
        public int Order { get; set; } // 0 = was topmost
        public DateTime HiddenAtUtc { get; set; }
    }

    private sealed class State
    {
        public List<HiddenWindow> Hidden { get; set; } = new();
    }

    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.Ordinal)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow", "XamlExplorerHostIslandWindow",
        "TopLevelWindowForOverflowXamlIsland", "ForegroundStaging", "MultitaskingViewFrame",
    };

    // A ShowWindowAsync call takes a moment to land; during that window the visibility we read
    // back is stale, so recently changed windows are trusted to our own bookkeeping.
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(1.5);

    private readonly Settings _settings;
    private readonly Dictionary<IntPtr, HiddenWindow> _hidden = new();
    private readonly Dictionary<IntPtr, (DateTime at, string monitor)> _recentlyShown = new();
    private readonly Dictionary<string, int> _current = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, string> _processNames = new();
    private readonly Dictionary<string, string> _monitorIds = new(StringComparer.OrdinalIgnoreCase);

    // Layout of monitors that are unplugged or asleep, so it can be put back when they return.
    private readonly Dictionary<string, (int current, List<HiddenWindow> windows)> _away =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly uint _ownPid = (uint)Environment.ProcessId;
    private readonly Native.WinEventProc _foregroundProc; // kept alive so the GC can't collect it
    private IntPtr _foregroundHook;

    // Test seams: limit the app to certain processes, and keep state out of the real folder.
    internal Func<uint, bool>? ProcessFilter;
    internal static string? StateFileOverride;
    private static string StateFile => StateFileOverride ?? Path.Combine(Settings.DataDir, "state.json");

    /// <summary>Raised when an app brought one of its hidden windows forward and we followed it.</summary>
    public event Action<Screen>? FollowedWindow;

    /// <summary>Raised when Windows refused to hide a window (it belongs to an administrator app).</summary>
    public event Action? WindowRefused;

    public DesktopManager(Settings settings)
    {
        _settings = settings;
        _foregroundProc = OnForegroundChanged;
        _foregroundHook = Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero, _foregroundProc, 0, 0, Native.WINEVENT_OUTOFCONTEXT);
    }

    public void Dispose()
    {
        if (_foregroundHook != IntPtr.Zero) Native.UnhookWinEvent(_foregroundHook);
        _foregroundHook = IntPtr.Zero;
    }

    public int DesktopCount => _settings.DesktopCount;

    public int CurrentDesktop(Screen screen) => _current.TryGetValue(Id(screen), out int i) ? i : 0;

    public int HiddenCount(Screen screen, int desktop) =>
        _hidden.Values.Count(w => Same(w.Monitor, Id(screen)) && w.Desktop == desktop);

    public bool IsEmpty(Screen screen) => VisibleWindowsOn(Id(screen)).Count == 0;

    // ------------------------------------------------------------------ switching

    /// <summary>Switch the given monitor to a desktop (0-based). Returns false if nothing changed.</summary>
    public bool SwitchTo(Screen screen, int target)
    {
        string mon = Id(screen);
        int cur = CurrentDesktop(screen);
        if (target < 0 || target >= DesktopCount || target == cur) return false;

        Prune();
        var toHide = VisibleWindowsOn(mon); // z-order, topmost first
        var toShow = _hidden.Values
            .Where(w => Same(w.Monitor, mon) && w.Desktop == target)
            .OrderByDescending(w => w.Order)
            .ToList();
        _current[mon] = target;

        // Show and focus the new windows before hiding the old ones: no flash of empty wallpaper,
        // and focus doesn't bounce to the other monitor in between. Bottom first, topmost last.
        foreach (var w in toShow) Reveal(w, screen);
        var top = toShow.LastOrDefault(w => !Native.IsIconic((IntPtr)w.Handle));
        if (top != null) Native.ForceForeground((IntPtr)top.Handle);

        for (int i = 0; i < toHide.Count; i++) Hide(toHide[i], mon, cur, i);
        SaveState();
        return true;
    }

    public bool SwitchBy(Screen screen, int delta) => SwitchTo(screen, Wrap(CurrentDesktop(screen) + delta));

    private int Wrap(int target) =>
        _settings.WrapAround ? ((target % DesktopCount) + DesktopCount) % DesktopCount : target;

    /// <summary>Moves the active window to another desktop of its monitor and follows it there.</summary>
    public Screen? MoveActiveWindow(Func<int, int> targetFromCurrent)
    {
        IntPtr fg = Native.GetForegroundWindow();
        if (fg == IntPtr.Zero) return null;
        fg = Anchor(Native.GetAncestor(fg, Native.GA_ROOT)); // from a dialog, carry the whole app window
        if (!IsManageable(fg)) return null;

        var screen = Screen.FromHandle(fg);
        string mon = Id(screen);
        int target = Wrap(targetFromCurrent(CurrentDesktop(screen)));
        if (target < 0 || target >= DesktopCount || target == CurrentDesktop(screen)) return null;

        // Park the window and its dialogs on the target desktop as topmost, then go there.
        var group = VisibleWindowsOn(mon).Where(h => Anchor(h) == fg).ToList();
        for (int i = 0; i < group.Count; i++) Hide(group[i], mon, target, i - group.Count);
        SwitchTo(screen, target);
        return screen;
    }

    private void Hide(IntPtr h, string mon, int desktop, int order)
    {
        if (!Native.ShowWindowAsync(h, Native.SW_HIDE))
        {
            // Never record a window we could not hide, or we'd lose track of where it is.
            if (Native.IsWindow(h)) WindowRefused?.Invoke();
            return;
        }
        Native.GetWindowThreadProcessId(h, out uint pid);
        _hidden[h] = new HiddenWindow
        {
            Handle = h, Pid = pid, Monitor = mon, Desktop = desktop, Order = order, HiddenAtUtc = DateTime.UtcNow,
        };
        _recentlyShown.Remove(h);
    }

    private void Reveal(HiddenWindow w, Screen? screen)
    {
        var h = (IntPtr)w.Handle;
        _hidden.Remove(h);
        if (!StillSameWindow(w)) return;

        // Monitors may have been rearranged while the window was hidden.
        if (screen != null && !Native.IsIconic(h) && !Same(Screen.FromHandle(h).DeviceName, screen.DeviceName))
        {
            var a = screen.WorkingArea;
            Native.SetWindowPos(h, IntPtr.Zero, a.X + 40, a.Y + 40, 0, 0,
                Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_ASYNCWINDOWPOS);
        }
        _recentlyShown[h] = (DateTime.UtcNow, w.Monitor);
        Native.ShowWindowAsync(h, Native.SW_SHOWNA);
    }

    /// <summary>
    /// An app brought a hidden window forward (a link opened in the browser, a chat was clicked…).
    /// Go to the desktop it lives on, like macOS does, instead of leaving it invisible.
    /// </summary>
    private void OnForegroundChanged(IntPtr hook, uint ev, IntPtr h, int idObject, int idChild, uint thread, uint time)
    {
        try
        {
            if (!_hidden.TryGetValue(h, out var w) &&
                !_hidden.TryGetValue(Native.GetAncestor(h, Native.GA_ROOTOWNER), out w)) return;
            // Ignore echoes of our own switching.
            if (DateTime.UtcNow - w.HiddenAtUtc < SettleTime || !StillSameWindow(w)) return;

            var screen = Screen.AllScreens.FirstOrDefault(s => Same(Id(s), w.Monitor));
            if (screen == null) return;
            w.Order = int.MinValue; // make it the topmost one
            if (!SwitchTo(screen, w.Desktop)) { Reveal(w, screen); SaveState(); }
            FollowedWindow?.Invoke(screen);
        }
        catch { /* never throw into a system callback */ }
    }

    // ------------------------------------------------------------------ safety / restore

    /// <summary>Shows every window this app has hidden and resets all monitors to desktop 1.</summary>
    public void RestoreAll()
    {
        foreach (var w in _hidden.Values.OrderByDescending(w => w.Order).ToList())
            Reveal(w, Screen.AllScreens.FirstOrDefault(s => Same(Id(s), w.Monitor)));
        _hidden.Clear();
        _recentlyShown.Clear();
        _current.Clear();
        _away.Clear();
        SaveState();
    }

    /// <summary>After a crash or forced exit, show windows that a previous run left hidden.</summary>
    public static int RecoverFromPreviousRun()
    {
        int restored = 0;
        try
        {
            if (!File.Exists(StateFile)) return 0;
            var state = JsonSerializer.Deserialize<State>(File.ReadAllText(StateFile));
            foreach (var w in state?.Hidden ?? new())
            {
                if (StillSameWindow(w) && !Native.IsWindowVisible((IntPtr)w.Handle))
                {
                    Native.ShowWindowAsync((IntPtr)w.Handle, Native.SW_SHOWNA);
                    restored++;
                }
            }
            File.Delete(StateFile);
        }
        catch { /* best effort */ }
        return restored;
    }

    /// <summary>
    /// Call when monitors were added or removed. A vanished monitor's hidden windows come back so
    /// they stay reachable; if the monitor returns (sleep, re-docking) its desktops are rebuilt.
    /// </summary>
    public void OnDisplaysChanged(IReadOnlyCollection<string>? presentIds = null)
    {
        _monitorIds.Clear();
        var present = (presentIds ?? Screen.AllScreens.Select(Id).ToList()).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var gone = _hidden.Values.Select(w => w.Monitor).Concat(_current.Keys)
            .Where(m => !present.Contains(m)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var mon in gone)
        {
            var windows = _hidden.Values.Where(w => Same(w.Monitor, mon)).OrderByDescending(w => w.Order).ToList();
            _away[mon] = (_current.GetValueOrDefault(mon), windows);
            _current.Remove(mon);
            foreach (var w in windows) Reveal(w, Screen.PrimaryScreen);
        }

        foreach (var mon in _away.Keys.Where(present.Contains).ToList())
        {
            var (current, windows) = _away[mon];
            _away.Remove(mon);
            _current[mon] = Math.Min(current, DesktopCount - 1);
            var active = Native.GetForegroundWindow();
            foreach (var w in windows)
            {
                var h = (IntPtr)w.Handle;
                if (h != active && StillSameWindow(w) && w.Desktop < DesktopCount && w.Desktop != _current[mon])
                    Hide(h, mon, w.Desktop, w.Order);
            }
        }
        SaveState();
    }

    /// <summary>Call after the desktop count was lowered.</summary>
    public void OnDesktopCountChanged()
    {
        int last = DesktopCount - 1;
        foreach (var mon in _current.Where(p => p.Value > last).Select(p => p.Key).ToList())
        {
            // This monitor was on a desktop that no longer exists: merge it into the new last one.
            foreach (var w in _hidden.Values.Where(w => Same(w.Monitor, mon) && w.Desktop >= last).ToList())
            {
                _hidden.Remove((IntPtr)w.Handle);
                if (StillSameWindow(w)) Native.ShowWindowAsync((IntPtr)w.Handle, Native.SW_SHOWNA);
            }
            _current[mon] = last;
        }
        foreach (var w in _hidden.Values.Where(w => w.Desktop > last)) w.Desktop = last;
        SaveState();
    }

    /// <summary>A sticky app's windows were hidden earlier: bring them back to the current desktop.</summary>
    public void OnStickyChanged()
    {
        foreach (var w in _hidden.Values.ToList())
        {
            if (!IsSticky(w.Pid)) continue;
            _hidden.Remove((IntPtr)w.Handle);
            if (StillSameWindow(w)) Native.ShowWindowAsync((IntPtr)w.Handle, Native.SW_SHOWNA);
        }
        SaveState();
    }

    // ------------------------------------------------------------------ window discovery

    /// <summary>Distinct process names of windows the app would manage (for the tray menu).</summary>
    public IReadOnlyList<string> ManagedProcessNames()
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        Native.EnumWindows((h, _) =>
        {
            if (IsManageable(h, ignoreSticky: true))
            {
                Native.GetWindowThreadProcessId(h, out uint pid);
                var n = ProcessName(pid);
                if (n.Length > 0) names.Add(n);
            }
            return true;
        }, IntPtr.Zero);
        foreach (var w in _hidden.Values)
        {
            var n = ProcessName(w.Pid);
            if (n.Length > 0) names.Add(n);
        }
        return names.ToList();
    }

    private List<IntPtr> VisibleWindowsOn(string monitor)
    {
        var result = new List<IntPtr>();
        var seen = new HashSet<IntPtr>();
        Native.EnumWindows((h, _) =>
        {
            if (!_hidden.ContainsKey(h) && IsManageable(h) && Same(Id(Screen.FromHandle(h)), monitor))
            {
                result.Add(h);
                seen.Add(h);
            }
            return true;
        }, IntPtr.Zero);

        // Windows we just asked to show may not report visible yet.
        foreach (var (h, info) in _recentlyShown)
        {
            if (!seen.Contains(h) && !_hidden.ContainsKey(h) && Same(info.monitor, monitor)
                && Native.IsWindow(h) && !Native.IsWindowVisible(h) && DateTime.UtcNow - info.at < SettleTime)
                result.Add(h);
        }
        return result;
    }

    /// <summary>
    /// The app window a dialog or popup belongs to: the last *visible* window up the owner chain.
    /// Many apps own their main window with an invisible helper window, which must not count.
    /// </summary>
    private static IntPtr Anchor(IntPtr h)
    {
        for (int depth = 0; depth < 20; depth++)
        {
            var owner = Native.GetWindow(h, Native.GW_OWNER);
            if (owner == IntPtr.Zero || !Native.IsWindowVisible(owner)) break;
            h = owner;
        }
        return h;
    }

    private bool IsManageable(IntPtr h, bool ignoreSticky = false)
    {
        if (!Native.IsWindowVisible(h) || Native.IsCloaked(h)) return false; // cloaked: e.g. other Windows desktop

        // Dialogs, tool palettes and popups follow the window they belong to.
        var anchor = Anchor(h);
        if (anchor != h) return IsManageable(anchor, ignoreSticky);

        long ex = (long)Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE);
        if ((ex & Native.WS_EX_TOOLWINDOW) != 0 && (ex & Native.WS_EX_APPWINDOW) == 0) return false;
        if ((ex & Native.WS_EX_NOACTIVATE) != 0 && (ex & Native.WS_EX_APPWINDOW) == 0) return false;

        if (Native.GetWindowTextLength(h) == 0) return false;
        if (IgnoredClasses.Contains(Native.ClassName(h))) return false;

        Native.GetWindowThreadProcessId(h, out uint pid);
        if (pid == _ownPid) return false;
        if (ProcessFilter != null && !ProcessFilter(pid)) return false;
        if (!ignoreSticky && IsSticky(pid)) return false;
        return true;
    }

    private bool IsSticky(uint pid)
    {
        if (_settings.StickyProcesses.Count == 0) return false;
        var name = ProcessName(pid);
        return _settings.StickyProcesses.Any(s => string.Equals(s, name, StringComparison.OrdinalIgnoreCase));
    }

    private string ProcessName(uint pid)
    {
        if (_processNames.TryGetValue(pid, out var n)) return n;
        try { n = Process.GetProcessById((int)pid).ProcessName; }
        catch { n = ""; }
        _processNames[pid] = n;
        return n;
    }

    /// <summary>Forget windows that were closed, or that their app showed again by itself.</summary>
    private void Prune()
    {
        var now = DateTime.UtcNow;
        foreach (var w in _hidden.Values.ToList())
        {
            var h = (IntPtr)w.Handle;
            bool gone = !StillSameWindow(w);
            bool reappeared = !gone && now - w.HiddenAtUtc > SettleTime && Native.IsWindowVisible(h);
            if (gone || reappeared) _hidden.Remove(h);
        }
        foreach (var h in _recentlyShown.Where(p => now - p.Value.at > SettleTime).Select(p => p.Key).ToList())
            _recentlyShown.Remove(h);
        if (_processNames.Count > 500) _processNames.Clear();
    }

    private static bool StillSameWindow(HiddenWindow w)
    {
        var h = (IntPtr)w.Handle;
        if (!Native.IsWindow(h)) return false;
        Native.GetWindowThreadProcessId(h, out uint pid);
        return pid == w.Pid; // guards against a recycled window handle
    }

    /// <summary>Hardware id of a monitor; unlike \\.\DISPLAY1 it survives sleep and re-docking.</summary>
    internal string Id(Screen screen)
    {
        if (_monitorIds.TryGetValue(screen.DeviceName, out var id)) return id;
        return _monitorIds[screen.DeviceName] = Native.MonitorDeviceId(screen.DeviceName) ?? screen.DeviceName;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private void SaveState()
    {
        try
        {
            Directory.CreateDirectory(Settings.DataDir);
            if (_hidden.Count == 0)
            {
                if (File.Exists(StateFile)) File.Delete(StateFile);
                return;
            }
            var state = new State { Hidden = _hidden.Values.ToList() };
            File.WriteAllText(StateFile, JsonSerializer.Serialize(state));
        }
        catch { /* best effort */ }
    }
}
