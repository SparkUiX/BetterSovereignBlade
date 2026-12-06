# Better Sovereign Blade

[简体中文](README.zh-CN.md) | English

Make the Regent's **Sovereign Blade** truly interactive — grab and swing it directly, customize its look, and sync it with friends in real time.

Purely cosmetic & interactive (`affects_gameplay: false`) — **no balance changes**, **no dependencies**, and **optional in multiplayer**.

## Branch Compatibility

- **Latest version (`v0.2.0`)**: Built for the **latest Beta branch** (`public-beta`, `min_game_version: 0.114.0`).
- **Previous package preserved**: Earlier release stays available on Steam Workshop for the current **Stable (`public`) branch**.

## Core Features

- **Interactive Blade Control**: Directly drag the Sovereign Blade across the battlefield with smooth physics and trails; **drag onto an enemy and release to play the card**. Holding the card hovers the blade over your target and smoothly resets to orbit when cancelled (supports AOE / `Seeking Edge` too).
- **Real-Time Multiplayer Sync**: Mirrors teammates' blade colors, VFX styles, and live drag/targeting trajectories over both **Steam** and **LAN/ENet** (with length-framed side-channel packets compatible with mods such as `RitsuLib`), plus staggered idle orbits for multiple Regents.
- **Optional Install**: Not everyone in the lobby needs this mod. No custom `INetMessage` is registered; unmodded friends or hosts stay 100% vanilla with no crashes or desyncs — modded players sync automatically.
- **Visual Customization**: Includes presets, custom colors, dynamic RGB, and selectable trail styles under **Settings → General Settings** (along with a multiplayer sync toggle).

## Installation

- **Steam Workshop (Recommended)**: Subscribe on the [Steam Workshop page](https://steamcommunity.com/sharedfiles/filedetails/?id=3747579880).
- **Manual**:
  1. Download a release from [GitHub Releases](https://github.com/SparkUiX/BetterSovereignBlade/releases) or [Nexus Mods](https://www.nexusmods.com/slaythespire2/mods/48?tab=description).
  2. Place `BetterSovereignBlade.dll` and `BetterSovereignBlade.json` in `<Slay the Spire 2>/mods/BetterSovereignBlade/`.
  3. Launch the game and confirm the mod is enabled.

## Building from Source

Requires **.NET SDK 9.0+** and a local *Slay the Spire 2* installation (`sts2.dll`, `0Harmony.dll`, `Steamworks.NET.dll` under `data_sts2_windows_x86_64/`):

```powershell
dotnet build .\BetterSovereignBlade.csproj -c Release -p:Sts2Dir='G:\SteamLibrary\steamapps\common\Slay the Spire 2'
```

## Links

- [Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3747579880)
- [Nexus Mods](https://www.nexusmods.com/slaythespire2/mods/48?tab=description)
- [Source Code & Issues](https://github.com/SparkUiX/BetterSovereignBlade)

## License

[MIT License](LICENSE). Authors: `SparkUiX && Tongs`.

Slay the Spire 2 and its related names and assets belong to Mega Crit. This is an unofficial community mod.
