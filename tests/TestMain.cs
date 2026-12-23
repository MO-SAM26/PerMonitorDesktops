using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PerMonitorDesktops.Tests;

/// <summary>
/// Live tests against real windows. They only manage windows of the child processes started here,
/// so they never hide anything the user has open. Run: dotnet run --project tests
/// </summary>
internal static partial class TestMain
{
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    static int _failed;

    static void Check(string name, bool ok, string detail = "")
    {
        if (!ok) _failed++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(detail == "" ? "" : "  [" + detail + "]")}");
    }

    static void Settle(int ms = 500)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms) { Application.DoEvents(); Thread.Sleep(10); }
    }

    sealed class Child : IDisposable
    {
        readonly Process _p;
        public IntPtr Main, Extra;
        public uint Pid => (uint)_p.Id;
        public Child(string kind, Screen s)
        {
            var a = s.WorkingArea;
            _p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"child {kind} {a.X + 60} {a.Y + 60}")
                { RedirectStandardOutput = true, RedirectStandardInput = true, UseShellExecute = false })!;
            var parts = _p.StandardOutput.ReadLine()!.Split(' ');
            Main = (IntPtr)long.Parse(parts[0]); Extra = (IntPtr)long.Parse(parts[1]);
        }
        public void Send(string cmd) => _p.StandardInput.WriteLine(cmd);
        public void Dispose() { try { _p.Kill(); _p.WaitForExit(3000); } catch { } _p.Dispose(); }
    }

    static bool Vis(IntPtr h) => Native.IsWindowVisible(h);

    [STAThread]
    static int Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        if (args.Length > 0 && args[0] == "child") { RunChild(args[1], int.Parse(args[2]), int.Parse(args[3])); return 0; }

        DesktopManager.StateFileOverride = Path.Combine(Path.GetTempPath(), "pmd-test-state.json");
        var screens = Screen.AllScreens;
        var a = screens.First(s => s.Primary);
        var b = screens.FirstOrDefault(s => !s.Primary);

        void With(Action<DesktopManager, Func<string, Screen, Child>> body)
        {
            var kids = new List<Child>();
            var m = new DesktopManager(new Settings());
            m.ProcessFilter = pid => kids.Any(k => k.Pid == pid);
            try { body(m, (kind, s) => { var c = new Child(kind, s); kids.Add(c); Settle(300); return c; }); }
            finally { m.RestoreAll(); m.Dispose(); foreach (var k in kids) k.Dispose(); Settle(200); }
        }

        With((m, open) =>
        {
            var w = open("plain", a);
            m.SwitchTo(a, 1); Settle();
            Check("window hides on switch", !Vis(w.Main));
            m.SwitchTo(a, 0); Settle();
            Check("window returns on switch back", Vis(w.Main));
        });

        if (b != null) With((m, open) =>
        {
            var wa = open("plain", a); var wb = open("plain", b);
            m.SwitchTo(a, 1); Settle();
            Check("other monitor untouched", !Vis(wa.Main) && Vis(wb.Main));
        });

        With((m, open) =>
        {
            var w = open("dialog", a);
            m.SwitchTo(a, 1); Settle();
            Check("dialog hides together with its app", !Vis(w.Main) && !Vis(w.Extra), $"main={Vis(w.Main)} dialog={Vis(w.Extra)}");
            m.SwitchTo(a, 0); Settle();
            Check("dialog returns with its app", Vis(w.Main) && Vis(w.Extra));
        });

        With((m, open) =>
        {
            var w = open("hiddenowner", a);
            m.SwitchTo(a, 1); Settle();
            Check("app whose window has an invisible owner is managed", !Vis(w.Main));
        });

        With((m, open) =>
        {
            var w = open("plain", a);
            Native.ForceForeground(w.Main); Settle();
            m.SwitchTo(a, 1); Settle();
            var fg = Native.GetForegroundWindow();
            Check("keyboard focus does not stay on a hidden window", fg != w.Main, $"fg={fg} hidden={w.Main}");
        });

        With((m, open) =>
        {
            var w = open("plain", a);
            m.SwitchTo(a, 1); Settle(1800);
            w.Send("activate"); Settle(1200);
            Check("app activating its hidden window becomes reachable", Vis(w.Main) && m.CurrentDesktop(a) == 0,
                $"visible={Vis(w.Main)} desktop={m.CurrentDesktop(a) + 1}");
        });

        With((m, open) =>
        {
            var w1 = open("plain", a);
            m.SwitchTo(a, 1); Settle();
            var w2 = open("plain", a);
            for (int i = 0; i < 10; i++) { m.SwitchTo(a, 0); Settle(20); m.SwitchTo(a, 1); Settle(20); }
            Settle();
            Check("fast switching keeps windows on their desktops", !Vis(w1.Main) && Vis(w2.Main), $"w1={Vis(w1.Main)} w2={Vis(w2.Main)}");
        });

        With((m, open) =>
        {
            var w = open("plain", a);
            var hung = open("hang", a);
            var sw = Stopwatch.StartNew();
            Native.ForceForeground(hung.Main);
            m.SwitchTo(a, 1); m.SwitchTo(a, 0);
            Check("a frozen app does not freeze switching", sw.ElapsedMilliseconds < 500, sw.ElapsedMilliseconds + " ms");
        });

        With((m, open) =>
        {
            var w1 = open("plain", a); Settle();
            m.SwitchTo(a, 1); Settle();
            var w2 = open("plain", a);
            m.OnDisplaysChanged(Array.Empty<string>()); Settle();
            Check("windows are reachable while their monitor is gone", Vis(w1.Main) && Vis(w2.Main));
            Native.ForceForeground(w2.Main); Settle();
            m.OnDisplaysChanged(); Settle();
            Check("desktops are rebuilt when the monitor returns", !Vis(w1.Main) && Vis(w2.Main) && m.CurrentDesktop(a) == 1);
        });

        With((m, open) =>
        {
            var w = open("dialog", a);
            Native.ForceForeground(w.Extra); Settle();
            m.MoveActiveWindow(c => c + 1); Settle();
            Check("carrying a window takes its dialog along", Vis(w.Main) && Vis(w.Extra) && m.CurrentDesktop(a) == 1);
            m.SwitchTo(a, 0); Settle();
            Check("carried window stays on its new desktop", !Vis(w.Main) && !Vis(w.Extra));
            Check("empty desktop is reported as empty", m.IsEmpty(a));
        });

        foreach (var s in screens)
        {
            using var o = new Overlay();
            foreach (var t in screens) if (t.DeviceName != s.DeviceName) { o.ShowFor(t, 0, 4, false); Settle(100); }
            o.ShowFor(s, 0, 4, false); Settle(200);
            var c = new Point(o.Bounds.X + o.Width / 2, o.Bounds.Y + o.Height / 2);
            var want = new Point(s.Bounds.X + s.Bounds.Width / 2, s.Bounds.Y + s.Bounds.Height / 2);
            bool ok = Math.Abs(c.X - want.X) < 5 && Math.Abs(c.Y - want.Y) < 5 && Math.Abs(o.Region!.GetBounds(o.CreateGraphics()).Width - o.Width) < 3;
            Check($"indicator centred and full size on {s.DeviceName}", ok, $"{o.Bounds} want centre {want}");
        }

        EndToEnd(a, b);

        Console.WriteLine(_failed == 0 ? "ALL PASSED" : $"{_failed} FAILED");
        return _failed;
    }

    static void RunChild(string kind, int x, int y)
    {
        var f = new Form { Text = "PMD test " + kind, StartPosition = FormStartPosition.Manual, Location = new Point(x, y), Size = new Size(420, 260) };
        Form? extra = null;
        if (kind == "hiddenowner")
        {
            var owner = new Form { Text = "owner" };
            _ = owner.Handle;
            f.Owner = owner;
        }
        f.Shown += (_, _) =>
        {
            if (kind == "dialog")
            {
                extra = new Form { Text = "PMD test dialog", StartPosition = FormStartPosition.Manual, Location = new Point(x + 60, y + 60), Size = new Size(240, 140), ShowInTaskbar = false };
                extra.Show(f);
            }
            Console.WriteLine($"{f.Handle} {(extra?.Handle ?? IntPtr.Zero)}");
            Console.Out.Flush();
            if (kind == "hang") f.BeginInvoke(() => { Thread.Sleep(100); Thread.Sleep(6000); });
        };
        var h = f.Handle;
        new Thread(() =>
        {
            string? line;
            while ((line = Console.ReadLine()) != null)
                if (line == "activate") f.BeginInvoke(() => Native.ForceForeground(h));
            Environment.Exit(0);
        }) { IsBackground = true }.Start();
        Application.Run(f);
    }
}
