<div align="center">

<img src="assets/logo.png" alt="LeoniX logo" width="128">

# LeoniX Launcher

**The open-source Windows launcher for LeoniX, a fan-made multiplayer.**

Pick a server, choose a nickname and play.

[![License: MIT](https://img.shields.io/badge/license-MIT-ff3e8c?style=for-the-badge)](LICENSE)
![Platform: Windows](https://img.shields.io/badge/platform-Windows%2064--bit-7c5cff?style=for-the-badge)
![.NET 10](https://img.shields.io/badge/.NET-10-2fd3e0?style=for-the-badge)
[![Latest release](https://img.shields.io/github/v/release/knoxeer/LeoniX-launcher?style=for-the-badge&color=ff9c3c)](https://github.com/knoxeer/LeoniX-launcher/releases/latest)

[**Website**](https://leonix-multiplayer.com) · [**Download**](https://github.com/knoxeer/LeoniX-launcher/releases/latest) · [**Telegram**](https://t.me/LeonixMP) · [**Changelog**](CHANGELOG.md)

<img src="docs/screenshots/multiplayer.png" alt="Multiplayer tab" width="860">

</div>

## Screenshots

| Mods and maps | Your own server |
| :---: | :---: |
| ![Mods tab](docs/screenshots/mods.webp) | ![My server page](docs/screenshots/my-server.png) |
| **Settings** | **Multiplayer** |
| ![Settings tab](docs/screenshots/settings.png) | ![Multiplayer tab](docs/screenshots/multiplayer.png) |

## Features

- **Servers** — list with players, bots and ping, favorites, search, server chat.
- **Your own server** — 2 to 50 players, optional 6-digit password and bots. Needs Python 3.
- **Mods** — add DLL mods, then load, reload and unload them while the game is running.
- **Maps** — add `.lxmap` maps and switch between the city and a map with `F4`.
- **Settings** — dark and light themes, voice chat, game launcher, logs, update check.

## Play

1. Download the installer from [the latest release](https://github.com/knoxeer/LeoniX-launcher/releases/latest) or [leonix-multiplayer.com](https://leonix-multiplayer.com).
2. Install and open LeoniX, then choose your game launcher.
3. Choose a nickname, pick a server and press **Play**.

You need 64-bit Windows and your own copy of the game.

> [!NOTE]
> The multiplayer module (`LeoniX.Multiplayer.dll`) is not part of this repository or of the installer. To play online, add it on the **Mods** tab.

## Hot loading mods

A game started from LeoniX picks up mod changes without a restart. Add your DLL from the folder your compiler writes to: when a new build appears, the launcher checks it and swaps it in the running game.

A mod needs one of two APIs: `TheVild_GetModV1`, or the three **LeoniX Hot v1** exports:

```cpp
extern "C" __declspec(dllexport) int leonixHotAttach(HMODULE runtime, HMODULE self); // loaded; return 0 to refuse
extern "C" __declspec(dllexport) void leonixHotStop();                               // about to be removed
extern "C" __declspec(dllexport) int leonixHotStopped();                             // return 1 when cleaned up
```

> [!WARNING]
> A DLL mod runs inside the game with full access to it. Add only mods you trust.

## Build from source

You need the .NET 10 SDK.

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

The installer appears in `dist\LeoniX-Setup.exe`.

| Path | What is inside |
| --- | --- |
| `Launcher.cs`, `MainWindow.xaml` | the launcher |
| `Installer.cs` | installer and uninstaller |
| `leonix_coop_server.py`, `leonix_bots.py` | game server and bots |
| `maps-hook` | source of the map loader |
| `assets` | logo, font and ready-built DLLs (their sources are not all included) |

## Authors

**Knoxeer** and **TheVild**

## Disclaimer

LeoniX is an unofficial, free fan project, provided "as is". It is not affiliated with or endorsed by the developers or publishers of any game. All trademarks belong to their owners.

Released under the [MIT License](LICENSE).
