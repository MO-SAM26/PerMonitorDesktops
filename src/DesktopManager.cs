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
internal sealed class DesktopManager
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
    private readonly uint _ownPid = (uint)Environment.ProcessId;

    private static string StateFile => Path.Combine(Settings.DataDir, "state.json");

    public DesktopManager(Settings settings)
    {
        _settings = settings;
    }

    public int DesktopCount => _settings.DesktopCount;

    public int CurrentDesktop(Screen screen) =>
        _current.TryGetValue(screen.DeviceName, out int i) ? i : 0;

    public int HiddenCount(Screen screen, int desktop) =>
        _hidden.Values.Count(w => Same(w.Monitor, screen.DeviceName) && w.Desktop == desktop);

    // ------------------------------------------------------------------ switching

    /// <summary>Switch the given monitor to a desktop (0-based). Returns false if nothing changed.</summary>
    public bool SwitchTo(Screen screen, int target)
    {
        string mon = screen.DeviceName;
        int cur = CurrentDesktop(screen);
        if (target < 0 || target >= DesktopCount || target == cur) return false;

        Prune();

        // 1. Hide everything currently on this monitor (z-order, topmost first).
        var visible = VisibleWindowsOn(mon);
        for (int i = 0; i < visible.Count; i++)
        {
            IntPtr h = visible[i];
            Native.GetWindowThreadProcessId(h, out uint pid);
            _hidden[h] = new HiddenWindow
            {
                Handle = h, Pid = pid, Monitor = mon, Desktop = cur, Order = i, HiddenAtUtc = DateTime.UtcNow,
            };
            _recentlyShown.Remove(h);
            Native.ShowWindowAsync(h, Native.SW_HIDE);
        }

        // 2. Show the target desktop's windows, bottom first so the topmost ends up on top.
        var toShow = _hidden.Values
            .Where(w => Same(w.Monitor, mon) && w.Desktop == target)
            .OrderByDescending(w => w.Order)
            .ToList();
        foreach (var w in toShow)
        {
            var h = (IntPtr)w.Handle;
            _hidden.Remove(h);
            _recentlyShown[h] = (DateTime.UtcNow, mon);
            Native.ShowWindowAsync(h, Native.SW_SHOWNA);
        }

        _current[mon] = target;
        SaveState();

        // 3. Focus the topmost restored window that isn't minimized.
        var top = toShow.LastOrDefault(w => !Native.IsIconic((IntPtr)w.Handle));
        if (top != null) Native.ForceForeground((IntPtr)top.Handle);
        return true;
    }

    public bool SwitchBy(Screen screen, int delta)
    {
        int target = CurrentDesktop(screen) + delta;
        if (_settings.WrapAround) target = ((target % DesktopCount) + DesktopCount) % DesktopCount;
        return SwitchTo(screen, target);
    }

    /// <summary>Moves the active window to another desktop of its monitor and follows it there.</summary>
    public Screen? MoveActiveWindow(Func<int, int> targetFromCurrent)
    {
        IntPtr fg = Native.GetForegroundWindow();
        if (fg == IntPtr.Zero) return null;
        fg = Native.GetAncestor(fg, Native.GA_ROOT);
        if (!IsManageable(fg)) return null;

        var screen = Screen.FromHandle(fg);
        int cur = CurrentDesktop(screen);
        int target = targetFromCurrent(cur);
        if (_settings.WrapAround) target = ((target % DesktopCount) + DesktopCount) % DesktopCount;
        if (target < 0 || target >= DesktopCount || target == cur) return null;

        // Park the window on the target desktop as its topmost window, then go there.
        Native.GetWindowThreadProcessId(fg, out uint pid);
        _hidden[fg] = new HiddenWindow
        {
            Handle = fg, Pid = pid, Monitor = screen.DeviceName, Desktop = target, Order = -1,
            HiddenAtUtc = DateTime.UtcNow,
        };
        _recentlyShown.Remove(fg);
        Native.ShowWindowAsync(fg, Native.SW_HIDE);
        SwitchTo(screen, target);
        return screen;
    }

    // ------------------------------------------------------------------ safety / restore

    /// <summary>Shows every window this app has hidden and resets all monitors to desktop 1.</summary>
    public void RestoreAll()
    {
        foreach (var w in _hidden.Values.OrderByDescending(w => w.Order))
        {
            var h = (IntPtr)w.Handle;
            if (StillSameWindow(w)) Native.ShowWindowAsync(h, Native.SW_SHOWNA);
        }
        _hidden.Clear();
        _recentlyShown.Clear();
        _current.Clear();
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

    /// <summary>Call when monitors are added/removed: windows from a vanished monitor come back.</summary>
    public void OnDisplaysChanged()
    {
        var present = Screen.AllScreens.Select(s => s.DeviceName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var orphans = _hidden.Values.Where(w => !present.Contains(w.Monitor)).ToList();
        foreach (var w in orphans)
        {
            _hidden.Remove((IntPtr)w.Handle);
            if (StillSameWindow(w)) Native.ShowWindowAsync((IntPtr)w.Handle, Native.SW_SHOWNA);
        }
        foreach (var gone in _current.Keys.Where(k => !present.Contains(k)).ToList())
            _current.Remove(gone);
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
            if (!_hidden.ContainsKey(h) && IsManageable(h) && Same(Screen.FromHandle(h).DeviceName, monitor))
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
                && Native.IsWindow(h) && DateTime.UtcNow - info.at < SettleTime)
                result.Add(h);
        }
        return result;
    }

    private bool IsManageable(IntPtr h, bool ignoreSticky = false)
    {
        if (!Native.IsWindowVisible(h)) return false;
        if (Native.GetWindow(h, Native.GW_OWNER) != IntPtr.Zero) return false;

        long ex = (long)Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE);
        if ((ex & Native.WS_EX_TOOLWINDOW) != 0 && (ex & Native.WS_EX_APPWINDOW) == 0) return false;
        if ((ex & Native.WS_EX_NOACTIVATE) != 0 && (ex & Native.WS_EX_APPWINDOW) == 0) return false;

        if (Native.GetWindowTextLength(h) == 0) return false;
        if (Native.IsCloaked(h)) return false; // e.g. on another Windows virtual desktop
        if (IgnoredClasses.Contains(Native.ClassName(h))) return false;

        Native.GetWindowThreadProcessId(h, out uint pid);
        if (pid == _ownPid) return false;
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
