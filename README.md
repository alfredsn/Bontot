# Bontot

A dock for Windows 10 and 11. It replaces the taskbar with a glass dock on any screen edge, and adds a media island, quick settings, a system tray panel and a screen recorder.

Bontot is one small `.exe`. It needs no installer and no runtime download: it is built with the C# compiler and .NET Framework 4.8 that ship with Windows. It makes no network connections.

## Features

**The dock**

- Sits on the left, right, top or bottom edge. It slides in when the pointer rests on that edge, and hides the Windows taskbar (you can keep the taskbar too).
- Pinned and running apps, with hover magnification, live window previews and jump lists (recent files) in the right-click menu.
- `Win+1` … `Win+0` open dock items in order, with the same rules as the taskbar: `Shift` opens a new window, `Ctrl` goes to the last active window, `Alt` opens the item's menu.
- `Ctrl+Alt+D` opens the dock for keyboard use.
- Drag an app along the dock to change the order.
- Drag and drop: drop files on an app to open them with it, on a folder stack to move them there, on the Recycle Bin to delete them. Drop an app or a folder anywhere else to add it.
- Follows the pointer to other screens.
- Looks: accent colour, tint, glass opacity, acrylic blur, corner radius, icon size and spacing.

**Built-in items** (each can be turned off)

- Start and File Explorer
- Terminal, Settings, Recycle Bin
- Downloads stack and other folder stacks (the newest files in a folder)
- Quick settings: Wi-Fi, Bluetooth, microphone, sound, brightness
- System tray: icons of apps running in the background
- Virtual desktops (shows when you have two or more)
- Clock and battery

**Media island**

Shows what is playing in any app (Spotify, a browser, …) at the top or bottom of the screen, with play, pause and skip controls. It can step aside while the playing app is in front, peek for each new track and hide when playback pauses.

**Screen recorder**

- Records a screen, a display or one window (point at the window to pick it).
- Camera overlay with live layouts, which you can change while recording. You can also save the camera as a separate file.
- System sound and microphone, also on separate tracks if you want.
- Click highlights, optional pointer, countdown, H.264 or HEVC, 30 or 60 fps.
- The dock stays out of the video. The recording stops and tells you why if the recorded window closes.
- `Ctrl+Alt+R` starts and stops (you can change it). With the same modifiers, `P` pauses, `C` turns the camera on or off, `1`–`5` pick a layout.

**Windows integration**

- "Pin to Bontot" and "Add to Bontot as a stack" in File Explorer's right-click menu (on Windows 11: under "Show more options").
- Admin mode ("Work above admin apps"): a Task Scheduler logon task starts the dock with admin rights, so shortcuts, clicks and drops also work when an admin app is in front. Apps you start from the dock still start without admin rights.

## Requirements

- Windows 10 version 1809 or later, or Windows 11. Some parts need newer versions: keeping the dock out of recordings needs Windows 10 2004, and rounded blur corners need Windows 11.
- .NET Framework 4.8 (included in Windows 10 1903 and later, and in Windows 11).

## Build and run

Open PowerShell in the repository folder and run:

```powershell
.\build.ps1
.\bin\Bontot.exe
```

`build.ps1` uses `csc.exe` from `C:\Windows\Microsoft.NET\Framework64\v4.0.30319` and the Windows Runtime metadata in `C:\Windows\System32\WinMetadata`. You do not need Visual Studio or the Windows SDK.

If PowerShell refuses to run the script, allow local scripts for this session:

```powershell
Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass
```

To rebuild while the dock is running, quit it first (Windows locks a running `.exe`):

```powershell
.\bin\Bontot.exe --quit
.\build.ps1
.\bin\Bontot.exe
```

The app icon is drawn by `tools\make-icon.ps1`, which writes `assets\Bontot.ico`. Run it again only if you change the drawing.

## Using Bontot

- **Settings:** right-click Start in the dock and choose "Bontot settings", or run `Bontot.exe --settings`.
- **Pin an app:** right-click a running app in the dock and choose "Pin to Bontot", drag the app or its shortcut onto the dock, or use File Explorer's right-click menu.
- **Start with Windows:** turn it on in Settings > Behaviour.

### Command line

| Command | What it does |
| --- | --- |
| `Bontot.exe --settings` | Opens the settings window (starts the dock if it is not running). |
| `Bontot.exe --reload` | Reads `settings.ini` and `pins.txt` again after you edit them by hand. |
| `Bontot.exe --quit` | Quits the running dock. |
| `Bontot.exe --pin <file>` | Pins an app (`.exe` or `.lnk`) or adds a folder as a stack. |
| `Bontot.exe --position <side>` | Moves the dock: `left`, `right`, `top` or `bottom`. |
| `Bontot.exe --restore-taskbar` | Shows the Windows taskbar again. |

### Where Bontot keeps its files

All in `%APPDATA%\Bontot`:

- `settings.ini`: all settings. Each one has a comment that explains it.
- `pins.txt`: pinned apps, one per line: `Name|exe file name or aumid:<AppID>|launch path`.
- `error.log`: errors, useful for bug reports.

Recordings go to `Videos\Screen Recordings` unless you choose another folder.

## Troubleshooting

**The Windows taskbar is gone after Bontot closed.** Bontot runs a small watchdog that shows the taskbar again when the dock exits. If the taskbar still does not come back, run `Bontot.exe --restore-taskbar` or restart File Explorer.

**`Win+1` … `Win+9` or clicks do not work while an admin app is in front.** Windows does not let a normal app control admin apps. Turn on "Work above admin apps" in Settings > Behaviour.

**"Pin to Bontot" is not in File Explorer's menu.** On Windows 11 it is under "Show more options" (or `Shift` + right-click). Check that the option is on in Settings > Behaviour.

## Uninstall

1. In Settings > Behaviour, turn off "Work above admin apps", "Start with Windows" and the File Explorer menu entry. This removes the logon task and the registry entries that Bontot made.
2. Run `Bontot.exe --quit`.
3. Delete the Bontot folder and `%APPDATA%\Bontot`.

## Contributing

Bug reports, ideas and pull requests are welcome. Read [CONTRIBUTING.md](CONTRIBUTING.md) first. To report a security problem, see [SECURITY.md](SECURITY.md).

## License

[MIT](LICENSE) © 2026 Alfred Sahala Nainggolan
