using System.Reflection;
using System.Runtime.InteropServices;

namespace PerMonitorDesktops.Tests;

internal static partial class TestMain
{
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

    static void Key(byte vk, bool down)
    {
        uint ext = vk is 0x25 or 0x27 or 0x5B ? 1u : 0u;
        keybd_event(vk, 0, ext | (down ? 0u : 2u), UIntPtr.Zero);
    }

    static void Combo(byte vk, bool shift = false)
    {
        Key(0x11, true); Key(0x5B, true); if (shift) Key(0x10, true);
        Key(vk, true); Key(vk, false);
        if (shift) Key(0x10, false);
        Native.TapDummyKey();
        Key(0x5B, false); Key(0x11, false);
    }

    /// <summary>The whole tray app, driven by real key presses and the real mouse position.</summary>
    static void EndToEnd(Screen a, Screen? b)
    {
        var mouse = Cursor.Position;
        var app = new TrayApp();
        var m = (DesktopManager)typeof(TrayApp).GetField("_manager", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(app)!;
        m.ProcessFilter = _ => false;
        var kids = new List<Child>();
        try
        {
            var wa = new Child("plain", a); kids.Add(wa);
            var wb = b == null ? null : new Child("plain", b); if (wb != null) kids.Add(wb);
            m.ProcessFilter = pid => kids.Any(k => k.Pid == pid);
            Settle();
            void Mouse(Screen s) { Cursor.Position = new Point(s.Bounds.X + s.Bounds.Width / 2, s.Bounds.Y + s.Bounds.Height / 2); Settle(100); }

            Mouse(a);
            Combo(0x27); Settle(800);
            Check("keys: Ctrl+Win+Right switches the monitor under the mouse", !Vis(wa.Main) && m.CurrentDesktop(a) == 1);
            if (b != null) Check("keys: the other monitor stays put", Vis(wb!.Main) && m.CurrentDesktop(b) == 0);
            Combo(0x25); Settle(800);
            Check("keys: Ctrl+Win+Left brings it back", Vis(wa.Main) && m.CurrentDesktop(a) == 0);

            if (b != null)
            {
                Mouse(b);
                Combo(0x27); Settle(800);
                Check("keys: works the other way round", Vis(wa.Main) && !Vis(wb!.Main) && m.CurrentDesktop(a) == 0 && m.CurrentDesktop(b) == 1);
                Combo(0x31); Settle(800);
                Check("keys: Ctrl+Win+1 jumps back", Vis(wb!.Main) && m.CurrentDesktop(b) == 0);
            }

            Mouse(a);
            Native.ForceForeground(wa.Main); Settle();
            var active = Native.GetForegroundWindow();
            Combo(0x27, shift: true); Settle(800);
            Check("keys: Ctrl+Win+Shift+Right carries the window", Vis(wa.Main) && m.CurrentDesktop(a) == 1,
                $"was active={active == wa.Main} ({Native.ClassName(active)}) visible={Vis(wa.Main)} desktop={m.CurrentDesktop(a) + 1}");

            // Press the shortcut while the app itself is busy for 1.5 s.
            Combo(0x25); Thread.Sleep(1500); Settle(800);
            Check("keys: shortcut still works when pressed while the app is busy", m.CurrentDesktop(a) == 0);
        }
        finally
        {
            Cursor.Position = mouse;
            typeof(TrayApp).GetMethod("ExitThreadCore", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(app, null);
            foreach (var k in kids) Check("exit leaves the window visible", Vis(k.Main));
            foreach (var k in kids) k.Dispose();
        }

        // A missed key-up (lock screen, UAC) must not leave an arrow key dead.
        using var hook = new KeyboardHook { ShortcutPressed = (vk, _) => vk == 0x27 };
        var swallowed = (HashSet<uint>)typeof(KeyboardHook).GetField("_swallowed", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(hook)!;
        swallowed.Add(0x87); // F24, pretend its key-up was lost
        Key(0x87, true); Settle(100);
        bool freed = !swallowed.Contains(0x87);
        Key(0x87, false); Settle(100);
        Check("a missed key release does not leave a key dead", freed);
    }
}
