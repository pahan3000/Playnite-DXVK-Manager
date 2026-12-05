# DXVK Manager

A [Playnite](https://playnite.link/) extension that injects [DXVK](https://github.com/doitsujin/dxvk) (Direct3D → Vulkan) into your games straight from your library.

*Made with AI.
## Features

- **One-click inject / remove** per game, from the game panel or right-click menu
- **Auto-detection** of exe architecture (x32/x64) and DirectX version (7, 8, 9, 10/11) by reading the exe's PE imports
- **Multiple builds**, downloaded and installed from inside the extension:
  - [DXVK](https://github.com/doitsujin/dxvk)
  - [dxvk-gplasync](https://gitlab.com/Ph42oN/dxvk-gplasync)
  - [dxvk-low-latency](https://github.com/netborg-afps/dxvk-low-latency)
  - [dxvk-gplall](https://github.com/Digger1955/dxvk-gplall) (GPLAsync Low Latency)
  - [D7VK](https://github.com/WinterSnowfall/d7vk) for DirectX 7 / DirectDraw games
- **Library scan** to check every installed game and inject in bulk
- **Auto-inject** per DirectX version, for new and already-installed games
- **`dxvk.conf` editor** with descriptions and defaults for every documented option
- **Per-module control** (`d3d9`, `d3d10core`, `d3d11`, `dxgi`) and manual exe override
- **Keeps injected games up to date** when a new DXVK release is installed
- **Safe by default**: skips Easy Anti-Cheat games, and won't overwrite other mods' DLLs (OptiScaler, etc.). ReShade is handled automatically via ReShade Manager.

My other playnite projects:

| Project | Type | What it does |
|---|---|---|
| [FPS Limiter 3000](https://github.com/pahan3000/fps-limiter-3000) | Extension | Cap your framerate in Playnite. Fork of [mjd4219/playnite-fps-limiter](https://github.com/mjd4219/playnite-fps-limiter) |
| [PlayniteGameOverlay](https://github.com/pahan3000/PlayniteGameOverlay) | Extension | In-game overlay for Playnite. Fork of [jonosellier/PlayniteGameOverlay](https://github.com/jonosellier/PlayniteGameOverlay) |
| [Darker Helium](https://github.com/pahan3000/Darker-Helium) | Theme | Steam-inspired theme for Playnite Desktop Mode. Fork of [darklinkpower/Helium](https://github.com/darklinkpower/Helium) |

## Install

1. Grab `DXVK_Manager_x.x.x.pext` from [Releases](../../releases).
2. Drag it onto the Playnite window and restart Playnite.
3. Open the extension's settings → **Downloads** and install a DXVK build.

## Build from source

Requires Windows, Visual Studio 2019/2022 (.NET desktop workload) and the .NET Framework 4.6.2 targeting pack. No NuGet restore needed (`lib/` has the dependencies).

```
pack.cmd
```

This builds the project and writes the `.pext` to `dist\`. Or build manually:

```
msbuild DxvkManager.csproj /p:Configuration=Release
```

## Notes

- Updating DXVK doesn't touch games it's already injected into unless *update injected games* is on (default) or you re-inject.
- Removing DXVK deletes the injected DLLs; it doesn't restore files that existed before injection.
- If detection guesses wrong, use *Browse exe…* or pick a DirectX preset in the per-game panel.

## Credits

[DXVK](https://github.com/doitsujin/dxvk) · [dxvk-gplasync](https://gitlab.com/Ph42oN/dxvk-gplasync) · [dxvk-low-latency](https://github.com/netborg-afps/dxvk-low-latency) · [dxvk-gplall](https://github.com/Digger1955/dxvk-gplall) · [D7VK](https://github.com/WinterSnowfall/d7vk) · [7-Zip](https://www.7-zip.org/) (bundled `7za.exe`)
