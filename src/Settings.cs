using System.Text.Json;
using Microsoft.Win32;

namespace PerMonitorDesktops;

internal sealed class Settings
{
    public int DesktopCount { get; set; } = 4;
    public bool ShowOverlay { get; set; } = true;
    public bool WrapAround { get; set; } = false;

    /// <summary>Process names (without .exe) whose windows stay visible on every desktop.</summary>
    public List<string> StickyProcesses { get; set; } = new();

    public static string ConfigDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PerMonitorDesktops");

    public static string DataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PerMonitorDesktops");

    private static string FilePath => Path.Combine(ConfigDir, "settings.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
                s.DesktopCount = Math.Clamp(s.DesktopCount, 2, 9);
                s.StickyProcesses ??= new();
                return s;
            }
        }
        catch { /* corrupt file: fall back to defaults */ }
        return new Settings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(ConfigDir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch { /* settings are best effort */ }
    }

    // ---- Start with Windows (per-user Run key) ----
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "PerMonitorDesktops";

    public static bool StartWithWindows
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunName) is string;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue(RunName, $"\"{Environment.ProcessPath}\"");
            else key.DeleteValue(RunName, false);
        }
    }
}
