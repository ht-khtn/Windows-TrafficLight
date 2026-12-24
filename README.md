# Windows TrafficLight

**macOS-style traffic light window controls for Windows.**

Windows TrafficLight replaces the familiar minimize, maximize, and close buttons in Windows title bars with macOS-inspired traffic lights.

This repository is a development fork of [PedroRuedas/Windows-TrafficLight](https://github.com/PedroRuedas/Windows-TrafficLight), maintained at [ht-khtn/Windows-TrafficLight](https://github.com/ht-khtn/Windows-TrafficLight).

## Features

- **macOS-inspired controls:** Red to close, yellow to minimize, and green to maximize or restore.
- **Minimal appearance:** Button symbols appear on hover, keeping the interface clean.
- **Active and inactive states:** Controls change appearance depending on whether their window is active.
- **Adaptive background:** Samples the target window's title bar color to blend with light, dark, and supported custom title bar appearances.
- **Per-monitor DPI awareness:** Adapts its dimensions and positioning to different display scaling settings.
- **Window behavior:** Supports dragging the window from the overlay area, double-clicking to maximize or restore, and right-clicking to open the system menu.
- **Window integration:** Uses owned layered windows to follow the target window's stacking order and lifecycle.
- **System tray controls:** Enable, pause, configure startup behavior, or exit from the notification area.

## How it works

Windows does not provide a standard way for one application to directly replace the caption buttons of another application without injecting code into it.

Windows TrafficLight takes a different approach: it creates a small transparent overlay window owned by each eligible target window.

The application:

1. Detects eligible top-level windows through Windows event hooks and periodic synchronization.
2. Determines the position and dimensions of their caption buttons.
3. Creates an overlay aligned with the native caption-button area.
4. Renders the traffic lights into a transparent bitmap.
5. Updates the overlay as the target window moves, changes state, or becomes active or inactive.
6. Sends standard Windows system commands when a traffic light is clicked.

Each overlay runs on its own thread, helping isolate individual window interactions from the main tracking loop.

## Requirements

- Windows 10 version 1809 or later.
- 64-bit Windows.
- .NET 10 SDK for development and building from source.
- Inno Setup 6 for generating the installer.

The application targets `net10.0-windows` and uses Windows Forms and native Windows APIs.

## Building from source

Clone this repository:

```powershell
git clone https://github.com/ht-khtn/Windows-TrafficLight.git
cd Windows-TrafficLight
```

Run the application during development:

```powershell
dotnet run
```

Build the installer:

```powershell
.\build-installer.ps1
```

To specify a version:

```powershell
.\build-installer.ps1 -Version 1.1.0
```

The installer is generated in:

```text
dist\installer\
```

The build script publishes a self-contained `win-x64` application, so the resulting installation does not require a separately installed .NET runtime.

## Usage

After launching, Windows TrafficLight runs in the system tray.

| Action                    | Behavior                        |
| ------------------------- | ------------------------------- |
| Left-click the tray icon  | Toggle traffic lights on or off |
| Right-click the tray icon | Open application settings       |
| Enable / Disable          | Control overlay visibility      |
| Start with Windows        | Configure automatic startup     |
| Exit                      | Close the application           |

Launching the application again while an instance is already running requests the existing instance to reactivate its traffic lights.

## Compatibility and limitations

Windows TrafficLight works with standard Windows windows and many applications with custom title bars.

Some limitations remain:

- Windows applications running with elevated privileges are ignored unless Windows TrafficLight runs at an equivalent privilege level.
- Fullscreen windows and windows without a standard caption area are not supported.
- Custom title bars may expose different hit-testing behavior depending on the application.
- Rapid window movement may cause the overlay to lag briefly behind its target.
- Title bar color sampling depends on whether the sampled screen area is visible.

Compatibility with individual applications and Windows configurations may vary.

## Development roadmap

This fork focuses on improving reliability, visual consistency, and synchronization with Windows window behavior.

Planned improvements include:

- **Reliable overlay recovery:** Automatically recreate overlays when initialization fails, without requiring the user to restart the feature.
- **Reliable message delivery:** Prevent overlays from becoming stuck when Windows message delivery fails.
- **Capsule-shaped patch:** Replace the current rectangular caption patch with a fully rounded capsule-shaped background.
- **Transition synchronization:** Improve overlay synchronization during minimize, maximize, and restore animations.
- **Improved compatibility:** Continue testing DPI scaling, custom title bars, multiple monitors, and different window states.

These improvements are under development and should not be considered available until implemented and verified.

## Project structure

| File                         | Responsibility                                                     |
| ---------------------------- | ------------------------------------------------------------------ |
| `Program.cs`                 | Application entry point and single-instance handling               |
| `TrayApp.cs`                 | System tray interface, settings, and application lifecycle         |
| `WindowTracker.cs`           | Window discovery, event tracking, geometry, and overlay management |
| `Overlay.cs`                 | Overlay window lifecycle, rendering updates, and mouse interaction |
| `TrafficLightRenderer.cs`    | Traffic light layout, rendering, and tray icon                     |
| `Native.cs`                  | Windows API declarations, structures, and interop helpers          |
| `TrafficLight.csproj`        | Project configuration and build settings                           |
| `app.manifest`               | Application manifest and DPI awareness                             |
| `build-installer.ps1`        | Application publishing and installer build                         |
| `installer/TrafficLight.iss` | Inno Setup configuration                                           |

## Acknowledgements

Windows TrafficLight is based on the original project by [PedroRuedas](https://github.com/PedroRuedas).

Original repository: [PedroRuedas/Windows-TrafficLight](https://github.com/PedroRuedas/Windows-TrafficLight)

This fork retains the original project's foundation while exploring improvements to its implementation and user experience.

## License

No `LICENSE` file is currently included in this repository. The licensing and redistribution terms of the original source code have not been established in this fork. Please do not assume that forking the repository grants additional redistribution rights.
