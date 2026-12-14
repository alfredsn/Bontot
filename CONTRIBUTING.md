# Contributing to Bontot

Thank you for helping. This page tells you how to build Bontot, how the code is organised, and what a good pull request looks like.

## Report a bug or ask for a feature

Open an issue and use the template. For a bug, include:

- your Windows version (`winver`),
- what you did, what you expected and what happened,
- the end of `%APPDATA%\Bontot\error.log`, if it has new lines.

For a security problem, do not open a public issue. See [SECURITY.md](SECURITY.md).

## Build

You need only Windows 10 or 11. No Visual Studio, no SDK.

```powershell
.\build.ps1          # writes bin\Bontot.exe
.\bin\Bontot.exe
```

If the dock is running, quit it first with `.\bin\Bontot.exe --quit`. Windows locks a running `.exe`, so the build cannot replace it.

## The compiler is C# 5

`build.ps1` uses the `csc.exe` that ships with .NET Framework 4.8. It understands C# 5 only. These do **not** compile:

- `?.` and `??=`
- string interpolation (`$"..."`)
- `out var`, pattern matching, tuples
- expression-bodied members (`=>` on methods and properties)
- `nameof`, auto-property initialisers

Use the older forms (`string.Format` or `+`, a separate `out` variable, full property bodies).

## How the code is organised

All sources are in `src/` and build into one `.exe`. Files that start with:

| Prefix | Part |
| --- | --- |
| `Dock*` | The dock window: tiles, actions, menus, drag and drop, stacks, previews, desktops, the recording item |
| `Rec*` | The screen recorder (runs as `Bontot.exe --record`, a separate process started by the dock) |
| `Island`, `Media` | The media island |
| `Quick*` | The Quick settings panel |
| `Tray*` | The System tray item and panel |
| `Settings`, `Config` | The settings window, and `settings.ini` / `pins.txt` |
| `Elevation` | Admin mode (Task Scheduler logon task) |
| `Native`, `Shell`, `WinKeys` | Win32 interop, the taskbar, keyboard hooks |

`Program.cs` is the entry point and handles the command-line options.

## Code style

- Follow the style of the file you change: 4 spaces, braces on their own line, short comments that say *why*.
- Keep the code free of new dependencies. Bontot builds from what ships with Windows; please keep it that way.
- Log unexpected errors with `Program.Log(ex)` instead of letting them close the dock.
- User interface text is in English. Write it in plain, short sentences.

## Test your change

There are no automated tests. Before you open a pull request:

1. Run `.\build.ps1` with no warnings from your change.
2. Use the feature in the running dock.
3. If your change touches launching, focus or keyboard shortcuts, also test it with "Work above admin apps" on. Some code runs only when the dock has admin rights.
4. If you test pins, back up `%APPDATA%\Bontot\pins.txt` first.

## Commits and pull requests

- One topic per pull request.
- Write the commit title as what the change does for the user, for example `Screen recorder: highlight clicks`. Put the details and the reason in the body.
- Add a line to the "Unreleased" part of [CHANGELOG.md](CHANGELOG.md).
- Add screenshots or a short recording for changes you can see.

By contributing, you agree that your contribution is licensed under the [MIT License](LICENSE).
