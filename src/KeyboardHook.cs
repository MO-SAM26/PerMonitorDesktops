using System.Runtime.InteropServices;

namespace PerMonitorDesktops;

/// <summary>
/// Global low-level keyboard hook that watches for Ctrl+Win (+Shift) shortcuts and can swallow
/// them, so Windows' own "switch every monitor" desktop switch never happens.
/// </summary>
internal sealed class KeyboardHook : IDisposable
{
    /// <summary>
    /// Called on key-down while Ctrl+Win are held (Alt not held). Arguments: virtual key, shift held.
    /// Return true to swallow the key. Must return quickly; defer real work.
    /// </summary>
    public Func<int, bool, bool>? ShortcutPressed;

    private readonly Native.LowLevelKeyboardProc _proc; // kept alive so the GC can't collect it
    private readonly HashSet<uint> _swallowed = new();
    private IntPtr _hook;

    // The hook runs on its own thread. Windows drops a hook that answers too slowly and then does its
    // own switch on every monitor, so it must never wait for the rest of the app.
    private readonly Thread _thread;
    private ApplicationContext? _loop;

    public KeyboardHook()
    {
        _proc = Callback;
        int error = 0;
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _proc, Native.GetModuleHandle(null), 0);
            if (_hook == IntPtr.Zero) error = Marshal.GetLastWin32Error();
            _loop = new ApplicationContext();
            ready.Set();
            if (error != 0) return;
            Application.Run(_loop);
            Native.UnhookWindowsHookEx(_hook);
        }) { IsBackground = true, Name = "keyboard hook", Priority = ThreadPriority.Highest };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        ready.Wait();
        if (error != 0) throw new InvalidOperationException($"Could not install keyboard hook (error {error}).");
    }

    private IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var k = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
            int msg = (int)wParam;
            // Injected keys are handled too, so mouse-button remappers / AutoHotkey can trigger
            // the shortcuts. Our own dummy key is not a shortcut, so it can't loop.
            bool down = msg is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN;
            bool up = msg is Native.WM_KEYUP or Native.WM_SYSKEYUP;

            if (k.vkCode != Native.VK_DUMMY)
            {
                if (down)
                {
                    bool win = Native.KeyDown(Native.VK_LWIN) || Native.KeyDown(Native.VK_RWIN);
                    bool ctrl = Native.KeyDown(Native.VK_CONTROL);
                    bool alt = Native.KeyDown(Native.VK_MENU);

                    if (_swallowed.Contains(k.vkCode))
                    {
                        // Auto-repeat of a key we already handled. If the modifiers are gone we missed a
                        // key-up (lock screen, UAC prompt): let the key work normally again.
                        if (win && ctrl) return 1;
                        _swallowed.Remove(k.vkCode);
                    }
                    if (win && ctrl && !alt)
                    {
                        bool shift = Native.KeyDown(Native.VK_SHIFT);
                        bool handled = false;
                        try { handled = ShortcutPressed?.Invoke((int)k.vkCode, shift) ?? false; }
                        catch { /* never let an exception escape a hook */ }
                        if (handled)
                        {
                            _swallowed.Add(k.vkCode);
                            return 1;
                        }
                    }
                }
                else if (up && _swallowed.Remove(k.vkCode))
                {
                    return 1;
                }
            }
        }
        return Native.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        _loop?.ExitThread();
        _thread.Join(1000);
    }
}
