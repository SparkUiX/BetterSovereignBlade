# 更好的君王之剑（Better Sovereign Blade）

简体中文 | [English](README.md)

让储君的**「君王之剑」**变得真正可交互——直接拖剑挥砍、自定义外观特效，并可在联机中实时同步给队友。

纯视觉与交互增强（`affects_gameplay: false`），**不影响游戏平衡**、**无前置依赖**、**联机不强制全员安装**。

## 版本说明

- **当前新版（`v0.2.0`）**：适用于游戏**最新 Beta 测试分支**（`public-beta`，`min_game_version: 0.114.0`）。
- **旧版文件仍会保留**：在 Steam 创意工坊继续供当前**正式版（`public`）**玩家使用。

## 核心功能

- **大剑交互**：战斗中可直接拖动「君王之剑」自由挥舞，带物理惯性与拖尾反馈；卡牌可用时**拖剑到敌人身上松手即可出牌**；持卡指向时大剑会自动悬停瞄准目标，取消后平滑回轨回正（同时支持群攻 / `Seeking Edge` 形态）。
- **联机实时同步**：实时同步队友的大剑配色、动态特效以及拖剑/持卡轨迹，并为多位储君自动错开待机环绕轨道；同时支持 **Steam** 与**本地/局域网 ENet** 联机（显式定长侧信道包头，兼容 `RitsuLib` 等 Mod）。
- **不强制安装**：不注册任何 `INetMessage`，联机时无需全员订阅，未安装本 Mod 的队友或房主不会崩溃或不同步，保持原版显示（已安装玩家间自动同步）。
- **外观自定义**：内置多套配色预设、自定义取色、动态 RGB 与多种拖尾风格，可在**「设置 → 游戏设置」**中随时调整与开关同步。

## 安装方式

- **Steam 创意工坊（推荐）**：前往 [Steam 创意工坊页面](https://steamcommunity.com/sharedfiles/filedetails/?id=3747579880) 订阅。
- **手动安装**：
  1. 从 [GitHub Releases](https://github.com/SparkUiX/BetterSovereignBlade/releases) 或 [Nexus Mods](https://www.nexusmods.com/slaythespire2/mods/48?tab=description) 下载压缩包。
  2. 将 `BetterSovereignBlade.dll` 与 `BetterSovereignBlade.json` 放入 `<Slay the Spire 2>/mods/BetterSovereignBlade/`。
  3. 启动游戏并确认 Mod 已启用。

## 从源码构建

需要 **.NET SDK 9.0+** 及本地 *Slay the Spire 2* 游戏目录（含 `data_sts2_windows_x86_64/` 下的 `sts2.dll`、`0Harmony.dll`、`Steamworks.NET.dll`）：

```powershell
dotnet build .\BetterSovereignBlade.csproj -c Release -p:Sts2Dir='G:\SteamLibrary\steamapps\common\Slay the Spire 2'
```

## 相关链接

- [Steam 创意工坊](https://steamcommunity.com/sharedfiles/filedetails/?id=3747579880)
- [Nexus Mods](https://www.nexusmods.com/slaythespire2/mods/48?tab=description)
- [GitHub 仓库与问题反馈](https://github.com/SparkUiX/BetterSovereignBlade)

## 开源协议

基于 [MIT License](LICENSE) 开源。作者：`SparkUiX && Tongs`。

《杀戮尖塔 2》及其相关名称与素材归 Mega Crit 所有，本项目为非官方社区 Mod。
