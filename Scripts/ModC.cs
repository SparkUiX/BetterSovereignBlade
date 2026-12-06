using BetterSovereignBlade.Scripts.Multiplayer;
using BetterSovereignBlade.Scripts.Patch;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;

namespace BetterSovereignBlade.Scripts;

// 整个 Mod 唯一初始化入口，避免多个 [ModInitializer] 触发多次 PatchAll()。
[ModInitializer(nameof(Init))]
public static class ModC
{
    private static Harmony? _harmony;
    private static bool _initialized;

    public static void Init()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;

        PaletteSettingsMod.LoadSettings();
        SteamCosmeticSync.Initialize();

        _harmony = new Harmony("sts2.sparkuix.better.sovereign.blade");
        _harmony.PatchAll();

        Log.Info("[BetterSovereignBlade] Mod v0.2.0 initialized (single Harmony pass).");
    }
}
