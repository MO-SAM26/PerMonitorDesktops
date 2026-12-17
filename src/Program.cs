namespace PerMonitorDesktops;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var mutex = new Mutex(true, @"Local\PerMonitorDesktops.SingleInstance", out bool firstInstance);
        if (!firstInstance)
        {
            MessageBox.Show("Per-Monitor Desktops is already running (look for the blue number in the system tray).",
                "Per-Monitor Desktops", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

        TrayApp? app = null;
        Application.ThreadException += (_, e) => Log(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log(e.ExceptionObject as Exception);
            app?.EmergencyRestore();
        };

        try
        {
            app = new TrayApp();
            Application.Run(app);
        }
        catch (Exception ex)
        {
            Log(ex);
            app?.EmergencyRestore();
            MessageBox.Show(ex.Message, "Per-Monitor Desktops", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static void Log(Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(Settings.DataDir);
            File.AppendAllText(Path.Combine(Settings.DataDir, "error.log"), $"[{DateTime.Now:u}] {ex}\n\n");
        }
        catch { }
    }
}
