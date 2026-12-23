# Per-Monitor Desktops

**Switch virtual desktops on one monitor at a time on Windows — like Spaces on macOS.**

On Windows 10/11, pressing `Ctrl + Win + ←/→` switches the virtual desktop on **every** monitor at once.
If you have a dual-monitor setup, that means your reference doc / chat / music on the second screen disappears every time you switch the main one.

Per-Monitor Desktops fixes that: the switch only happens on **the monitor your mouse pointer is on**. The other monitor stays exactly as it is.

```
 Before (Windows)                    After (Per-Monitor Desktops)
 ┌──────────┐ ┌──────────┐           ┌──────────┐ ┌──────────┐
 │ Desktop 1│ │ Desktop 1│           │ Desktop 1│ │ Desktop 1│
 └──────────┘ └──────────┘           └──────────┘ └──────────┘
      Ctrl+Win+→ (mouse on left)          Ctrl+Win+→ (mouse on left)
 ┌──────────┐ ┌──────────┐           ┌──────────┐ ┌──────────┐
 │ Desktop 2│ │ Desktop 2│ ← ugh     │ Desktop 2│ │ Desktop 1│ ← untouched
 └──────────┘ └──────────┘           └──────────┘ └──────────┘
```

## Download

1. Go to [**Releases**](../../releases/latest) and download `PerMonitorDesktops.exe`.
2. Double-click it. A small blue square with a number appears in the system tray — that's the desktop number of the monitor under your mouse.
3. (Optional) Right-click the tray icon → **Start with Windows**.

No installer, no admin rights, nothing to configure. It's a single self-contained `.exe` (no .NET install needed).

> Windows SmartScreen may warn the first time because the exe isn't code-signed. Click **More info → Run anyway**, or build it yourself from source (below).

## Shortcuts

All shortcuts act on **the monitor under your mouse pointer**.

| Shortcut | What it does |
|---|---|
| `Ctrl + Win + ←` / `→` | Previous / next desktop on this monitor |
| `Ctrl + Win + 1` … `9` | Jump to desktop N on this monitor |
| `Ctrl + Win + Shift + ←` / `→` | Carry the active window to the previous / next desktop (and follow it) |
| `Ctrl + Win + Shift + 1` … `9` | Carry the active window to desktop N |

They're the same keys Windows already uses, so there's nothing new to learn — they just stop switching both screens.

A small "Desktop 2 ● ● ●" indicator flashes in the middle of the monitor that switched (can be turned off).

## Tray menu

Right-click the tray icon:

- **Monitor 1 / Monitor 2 …** — see which desktop each monitor is on, how many windows are parked on each, and jump to one.
- **Desktops per monitor** — 2 to 9 (default 4).
- **Show on all desktops** — tick an app (e.g. Spotify, Teams) to keep its windows visible no matter which desktop you're on.
- **Show desktop indicator**, **Wrap around**, **Start with Windows**.
- **Pause** — go back to normal Windows behaviour (brings every window back).
- **Show all hidden windows** — emergency "give me everything back" button.
- **Exit** — also brings every hidden window back.

## How it works

Windows has no API for per-monitor virtual desktops, so this app doesn't use Windows' virtual desktops at all. Instead it gives each monitor its own lightweight set of desktops:

- Windows that are visible on a monitor belong to that monitor's current desktop.
- When you switch desktops on a monitor, the app hides that monitor's windows (remembering which desktop they belong to) and shows the windows saved for the desktop you're going to. Other monitors are never touched.
- Hidden windows disappear from the taskbar and Alt+Tab, just like windows on another desktop.
- Dragging a window to the other monitor just works — it becomes part of that monitor's current desktop.

It works *inside* whatever Windows virtual desktop you're on, so you can still use Task View / Windows desktops if you want; this app just takes over the `Ctrl + Win` shortcuts.

### Safety

The app only hides windows — it never closes them. You can't lose a window:

- **Exit**, **Pause** and **Show all hidden windows** bring every window back.
- If the app crashes or is killed, it saved the list of hidden windows; just start it again and it restores them.
- If a monitor is unplugged or goes to sleep, its hidden windows come back so you can reach them; when the monitor returns, its desktops are rebuilt.
- Signing out / shutting down restores everything first.

Settings live in `%APPDATA%\PerMonitorDesktops\settings.json`; the hidden-window list (only while windows are hidden) and any error log live in `%LOCALAPPDATA%\PerMonitorDesktops\`.

## Limitations

- The touchpad 4-finger swipe and Task View still switch Windows' own desktops on all monitors (those can't be intercepted). Use the keyboard shortcuts.
- Windows of apps running **as administrator** can't be hidden by a normal app. Run Per-Monitor Desktops as administrator too if you need that.
- Desktops are per session: after a reboot every monitor starts on Desktop 1.
- If an app brings one of its hidden windows forward (e.g. you click a link and the browser is on Desktop 2), that monitor switches to the desktop the window is on, like macOS.
- While an **administrator** window is active, Windows does not send its key presses to normal apps, so the shortcut falls back to Windows' own switching.

## Build from source

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
git clone https://github.com/MO-SAM26/PerMonitorDesktops.git
cd PerMonitorDesktops/src
dotnet run                     # run it
# single self-contained exe:
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o ..\publish
```

Code tour:

| File | What's in it |
|---|---|
| `src/DesktopManager.cs` | The per-monitor desktop logic: hide/show, bookkeeping, crash recovery |
| `src/KeyboardHook.cs` | Global keyboard hook that takes over `Ctrl + Win` shortcuts |
| `src/TrayApp.cs` | Tray icon, menu, wiring |
| `src/Overlay.cs` | The "Desktop N" indicator |
| `src/Settings.cs` | Settings file and Start-with-Windows |

## Tests

`dotnet run --project tests` runs live tests with their own throwaway windows. They briefly move the mouse and press the shortcuts.

## Contributing

Issues and pull requests welcome — especially reports of apps that misbehave when hidden.

## License

[MIT](LICENSE)
