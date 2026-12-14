# Changelog

All notable changes to Bontot are listed here. The version numbers follow [Semantic Versioning](https://semver.org/).

## Unreleased

### Added

- Media island: what is playing in any app, with controls and show modes (smart, always, on demand). It moves out of the way of the dock.
- Quick settings item: Wi-Fi, Bluetooth, microphone, sound and brightness.
- System tray item: icons of apps running in the background, with hidden and pinned icons.
- Live window previews when the pointer rests on a running app.
- Folder stacks for any folder, and drag and drop of files onto dock items.
- Virtual desktops item.
- Screen recorder: screen, display or window; camera with live layouts and a layout editor; system sound and microphone on optional separate tracks; camera saved as its own file; click highlights; a movable recording bar; a custom shortcut. The recording stops and says why when the recorded window goes away.
- App icon.

### Fixed

- Focus of the settings window.

## 1.4.0 - 2026-11-14

### Added

- Drag an app along the dock to change the order. A running app dropped among the pins is pinned there.
- "Pin to Bontot" in the dock's right-click menu and in File Explorer.

### Fixed

- In admin mode, apps started from `shell:AppsFolder` (Edge, VS Code, Discord, Telegram, Terminal) did not open. The dock now asks File Explorer to start them.
- Launches run on a background thread, and the new window comes to the front.
- The second click of a double-click no longer starts the app twice.

## 1.3.0 - 2026-11-14

First version in this repository.

- Dock on any screen edge with hover magnification, launch feedback, `Win+1`…`9` shortcuts and keyboard mode (`Ctrl+Alt+D`).
- Jump lists on right-click (recent projects, files, tasks).
- Settings window that applies changes immediately.
- Acrylic blur behind the dock and adjustable corner radius.
- Admin mode: a Task Scheduler logon task runs the dock with admin rights. Apps started from the dock run without admin rights.
- Downloads stack with thumbnails of the newest downloads.
- Colour wheel for the accent and background colours, with contrast hints.
