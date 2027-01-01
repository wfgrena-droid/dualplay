# DualPlay

**[Download DualPlay for Windows](https://github.com/wfgrena-droid/dualplay/releases/latest)**

[Русский README](README.ru.md)

DualPlay is a Windows 11 app for sharing one PC across two displays. Play a game on one screen while another person watches a video or uses a browser on the other. When a shared window needs input, bring it back, interact with it, and return focus to the game.

![DualPlay home screen in English](docs/screenshots/home-en.png)

[See language and startup settings](docs/screenshots/settings-en.png).

## What it does

- Set up monitor-only, TV-only, or either of two shared display layouts.
- Share an application window or the entire primary screen to the second display, locally on the same PC.
- Route selected app audio to your device, the viewer's device, or both. DualPlay can also mute the selected app while sharing.
- Park, return, and focus a shared window. Use configurable global shortcuts and the system tray.
- Set an idle background: wallpaper, an image, a black background, or a separately supplied fireplace video.
- Use English or Russian. English is the default. Change the interface language in **Settings**, exit DualPlay from the tray, and reopen it.

## Requirements

- Windows 11 x64, two active displays for shared modes, and a Direct3D 11-capable graphics adapter.
- Separate active Windows audio devices for separate audio or simultaneous output to both.
- Optional: an independently installed compatible libmpv, such as the library supplied by mpv.net, plus local media for video backgrounds. See [Third-party notices](THIRD_PARTY_NOTICES.md).

## Install and try it

When release assets are available on GitHub, download the Windows x64 EXE installer from this repository's **Releases**. The installer includes the .NET runtime. For the portable ZIP, extract it and start **DualPlay.exe**.

1. Connect the displays and choose them in **Settings → Physical displays**.
2. On **Home**, select which display is for the player and which is for the viewer.
3. Pick the browser or video window, then select **Start sharing**.
4. In **Audio**, select your output and the viewer's output. Use **Both** when the selected app should be heard on both devices.

The EXE edition uses the Windows capture border. Borderless capture requires the MSIX edition, a signing certificate trusted by Windows, and Windows capture permission. An unsigned EXE may trigger a SmartScreen prompt. Verify the release checksum and source before installing.

The installer shows the [Windows SDK terms](licenses/Windows-SDK.rtf) before setup. Review and accept these terms before using the Microsoft components in the portable edition.

To supply a video background, put a local file named **fireplace.mp4** or **fireplace-new-year.mp4** in the **DualPlay Media** folder inside your Windows user folder and select the corresponding background in Settings.

## Build from source

Install the .NET 10 SDK, PowerShell, and the Visual Studio **Desktop development with C++** workload with Windows SDK 10.0.26100.0 or later. To build an EXE installer, also install Inno Setup 6.

~~~powershell
.\build.ps1 -Output (Join-Path $PWD 'out\release')
ISCC.exe "/DBuildDirectory=$PWD\out\release" installer\DualPlay.iss
~~~

The application is at **out\release\DualPlay.exe**. Run the second command with Inno Setup's compiler on your PATH. [Build and verification details](docs/build.md)

## Architecture

WPF and .NET provide the desktop interface. A native C++ DLL handles Win32 display and window operations, Windows Graphics Capture, DXGI Desktop Duplication, and the Direct3D 11 projector. The audio path uses Windows Core Audio and WASAPI process loopback for the selected app. DualPlay projects locally. See [Architecture](docs/architecture.md).

## Known limits

- Protected content, secure desktop prompts, minimized windows, and some exclusive fullscreen applications may not provide frames to Windows capture.
- Game mirror capture depends on the display mode, GPU resources, and application. The DXGI path has SDR restrictions and falls back to Windows Graphics Capture on incompatibility. An FPS limit does not promise that many distinct frames.
- Windows might keep an app's existing audio session on the old endpoint until playback restarts. Two devices can have different hardware latency. DualPlay uses a single Windows user session with shared input devices.
- Video backgrounds use local media. The fireplace recordings are distributed separately from the code only if their owners authorize distribution. This repository does not include them.

## Roadmap

Expand automated coverage for display changes, add a clean-VM installation check for each public release, and improve audio and capture error reporting across different hardware.

Read [Contributing](CONTRIBUTING.md), [Security](SECURITY.md), and the [Code of Conduct](CODE_OF_CONDUCT.md).

DualPlay's own code is distributed under the [MIT License](LICENSE). Third-party licenses are listed in [Third-party notices](THIRD_PARTY_NOTICES.md). [Changelog](CHANGELOG.md)

