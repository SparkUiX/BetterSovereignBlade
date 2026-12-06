using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using BetterSovereignBlade.Scripts.Multiplayer;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.Commands.Builders;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Settings;
using MegaCrit.Sts2.Core.Nodes.Vfx;

namespace BetterSovereignBlade.Scripts.Patch;

public static class PaletteSettingsMod
{
    private const string ConfigDirectoryPath = "user://mods/better_sovereign_blade";
    private const string ConfigPath = ConfigDirectoryPath + "/palette_settings.cfg";
    private const string LegacyConfigPath = "user://mods/settings_palette_demo/palette_settings.cfg";
    private const string LegacyPresetFallbackPath = "user://mods/settings_palette_demo/preset_value.txt";
    private const string ConfigSection = "scene_palette";

    private const float ScrollPaddingTop = 20f;
    private const float ScrollPaddingBottom = 30f;

    private const string ControlPrefix = "ModScenePalette";
    private const string DividerName = "ModScenePaletteDivider";
    private const string PresetRowName = "ModScenePalettePresetRow";
    private const string PresetDropdownName = "ModScenePalettePresetDropdown";
    private const string VfxStyleRowName = "ModScenePaletteVfxStyleRow";
    private const string VfxStyleDropdownName = "ModScenePaletteVfxStyleDropdown";
    private const string DynamicRgbRowName = "ModScenePaletteDynamicRgbRow";
    private const string DynamicRgbToggleName = "ModScenePaletteDynamicRgbToggle";
    private const string DynamicRgbSpeedRowName = "ModScenePaletteDynamicRgbSpeedRow";
    private const string DynamicRgbSpeedDropdownName = "ModScenePaletteDynamicRgbSpeedDropdown";
    private const string DragRotateRowName = "ModScenePaletteDragRotateRow";
    private const string DragRotateToggleName = "ModScenePaletteDragRotateToggle";
    private const string MultiplayerSyncRowName = "ModScenePaletteMultiplayerSyncRow";
    private const string MultiplayerSyncToggleName = "ModScenePaletteMultiplayerSyncToggle";
    private const string ColorRowPrefix = "ModScenePaletteColorRow";
    private const string ColorButtonPrefix = "ModScenePaletteColorButton";
    private const string ColorRgbTogglePrefix = "ModScenePaletteColorRgbToggle";

    private static readonly FieldInfo? NativeTrailField = AccessTools.Field(typeof(NSovereignBladeVfx), "_trail");
    private static readonly FieldInfo? NativeSpineField = AccessTools.Field(typeof(NSovereignBladeVfx), "_spineNode");
    private static readonly FieldInfo? NativeSlashParticlesField = AccessTools.Field(typeof(NSovereignBladeVfx), "_slashParticles");
    private static readonly FieldInfo? NativeChargeParticlesField = AccessTools.Field(typeof(NSovereignBladeVfx), "_chargeParticles");
    private static readonly FieldInfo? NativeForgeSparksField = AccessTools.Field(typeof(NSovereignBladeVfx), "_forgeSparks");

    private static readonly ConditionalWeakTable<NSovereignBladeVfx, VfxColorCache> VfxCaches = new();
    private static readonly Stack<(SovereignBlade Blade, ulong? OwnerNetId)> ActiveSlashScopes = new();

    private static readonly Dictionary<PaletteColorSlot, ColorPickerButton> ColorButtons = new();
    private static readonly Dictionary<PaletteColorSlot, NFastModeTickbox> ColorRgbToggles = new();

    private static readonly IReadOnlyList<(int Id, string Zh, string En, float Speed)> DynamicSpeedOptions = new List<(int, string, string, float)>
    {
        (50, "很慢", "Very Slow", 0.05f),
        (100, "慢", "Slow", 0.10f),
        (140, "默认", "Normal", 0.14f),
        (200, "快", "Fast", 0.20f),
        (300, "很快", "Very Fast", 0.30f)
    };

    private static readonly IReadOnlyList<(BladeVfxStyle Style, string Zh, string En)> VfxStyleOptions = new List<(BladeVfxStyle, string, string)>
    {
        (BladeVfxStyle.AstralRibbon, "流光星刃（默认）", "Astral Ribbon (Default)"),
        (BladeVfxStyle.BlazingFlare, "炽炎剑气", "Blazing Flare"),
        (BladeVfxStyle.VoidLightning, "虚空雷弧", "Void Lightning"),
        (BladeVfxStyle.PhantomEchoes, "幻影剑舞", "Phantom Echoes"),
        (BladeVfxStyle.Off, "关闭自定义特效", "Off (Minimal)")
    };

    private static OptionButton? _presetDropdown;
    private static OptionButton? _vfxStyleDropdown;
    private static NFastModeTickbox? _dynamicRgbToggle;
    private static OptionButton? _dynamicRgbSpeedDropdown;
    private static NFastModeTickbox? _dragRotateToggle;
    private static NFastModeTickbox? _multiplayerSyncToggle;
    private static bool _isRefreshingUi;
    private static double _lastSeekingEdgeSweepSeconds;

    internal static BladePaletteSettings LocalSettings { get; private set; } = BladePaletteSettings.CreateDefaults();

    internal static bool IsDragRotateEnabled() => LocalSettings.RotateTowardsMouseWhileDragging;
    internal static bool IsMultiplayerSyncEnabled() => LocalSettings.MultiplayerSyncEnabled;
    internal static BladeVfxStyle GetLocalVfxStyle() => LocalSettings.VfxStyle;

    internal static BladePaletteSettings? ResolveSettingsForVfx(NSovereignBladeVfx? vfx)
    {
        if (vfx == null || !GodotObject.IsInstanceValid(vfx))
        {
            return null;
        }

        if (vfx.Card == null || LocalContext.IsMine(vfx.Card))
        {
            return LocalSettings;
        }

        ulong? ownerNetId = vfx.Card.Owner?.NetId;
        if (ownerNetId.HasValue && SteamCosmeticSync.TryGetRemoteSettings(ownerNetId.Value, out BladePaletteSettings remote))
        {
            return remote;
        }

        return null; // Unmodded remote teammate -> keep 100% vanilla
    }

    internal static BladePaletteSettings? ResolveSettingsForPlayer(ulong? ownerNetId, SovereignBlade? blade)
    {
        if (blade != null && LocalContext.IsMine(blade))
        {
            return LocalSettings;
        }

        if (ownerNetId.HasValue && SteamCosmeticSync.TryGetRemoteSettings(ownerNetId.Value, out BladePaletteSettings remote))
        {
            return remote;
        }

        return null;
    }

    internal static SovereignBladeTrailPalette GetRuntimeTrailPalette(NSovereignBladeVfx? vfx)
    {
        BladePaletteSettings settings = ResolveSettingsForVfx(vfx) ?? BladePaletteSettings.CreateDefaults();
        PaletteColorSet colors = GetRuntimeColors(settings);
        return BuildTrailPalette(colors);
    }

    internal static BladeVfxStyle GetVfxStyleForVfx(NSovereignBladeVfx? vfx)
    {
        BladePaletteSettings? settings = ResolveSettingsForVfx(vfx);
        return settings?.VfxStyle ?? BladeVfxStyle.Off;
    }

    [HarmonyPatch(typeof(NSettingsScreen), nameof(NSettingsScreen._Ready))]
    private static class NSettingsScreenReadyPatch
    {
        private static void Postfix(NSettingsScreen __instance) => InjectPaletteSettings(__instance);
    }

    [HarmonyPatch(typeof(NScrollbar), nameof(NScrollbar._Ready))]
    private static class NScrollbarReadyPatch
    {
        private static void Postfix(NScrollbar __instance) => EnsureScrollbarRange(__instance);
    }

    [HarmonyPatch(typeof(NSettingsTabManager), "SwitchTabTo")]
    private static class NSettingsTabManagerSwitchTabPatch
    {
        private static void Postfix(NSettingsTabManager __instance)
        {
            NSettingsPanel? generalPanel = __instance.GetNodeOrNull<NSettingsPanel>("%GeneralSettings");
            if (generalPanel == null || !GodotObject.IsInstanceValid(generalPanel) ||
                !generalPanel.Visible || generalPanel.Content.GetNodeOrNull(PresetRowName) == null)
            {
                return;
            }

            NScrollableContainer? scrollContainer = __instance.GetNodeOrNull<NScrollableContainer>("%ScrollContainer");
            _ = RefreshSettingsLayoutAsync(generalPanel, scrollContainer, scrollToTop: false);
        }
    }

    [HarmonyPatch(typeof(NFastModeTickbox), "OnTick")]
    private static class NFastModeTickboxOnTickPatch
    {
        private static bool Prefix(NFastModeTickbox __instance) => !TryHandleModTickboxState(__instance, isTicked: true);
    }

    [HarmonyPatch(typeof(NFastModeTickbox), "OnUntick")]
    private static class NFastModeTickboxOnUntickPatch
    {
        private static bool Prefix(NFastModeTickbox __instance) => !TryHandleModTickboxState(__instance, isTicked: false);
    }

    [HarmonyPatch(typeof(NSovereignBladeVfx), nameof(NSovereignBladeVfx._Ready))]
    private static class NSovereignBladeVfxReadyPatch
    {
        private static void Postfix(NSovereignBladeVfx __instance) => ApplyPaletteToVfx(__instance);
    }

    [HarmonyPatch(typeof(NCombatRoom), nameof(NCombatRoom._Ready))]
    private static class NCombatRoomReadyPatch
    {
        private static void Postfix() => ApplyPaletteToExistingVfx();
    }

    [HarmonyPatch(typeof(NSovereignBladeVfx), nameof(NSovereignBladeVfx.Forge))]
    private static class NSovereignBladeVfxForgePatch
    {
        private static void Postfix(NSovereignBladeVfx __instance) => ApplyPaletteToVfx(__instance);
    }

    [HarmonyPatch(typeof(NSovereignBladeVfx), "EndSlash")]
    private static class NSovereignBladeVfxEndSlashPatch
    {
        private static void Postfix(NSovereignBladeVfx __instance) => ApplyPaletteToVfx(__instance);
    }

    [HarmonyPatch(typeof(NSovereignBladeVfx), nameof(NSovereignBladeVfx._Process))]
    private static class NSovereignBladeVfxProcessPatch
    {
        private static void Postfix(NSovereignBladeVfx __instance)
        {
            BladePaletteSettings? settings = ResolveSettingsForVfx(__instance);
            if (settings != null && settings.DynamicRgbEnabled)
            {
                ApplyPaletteToVfx(__instance);
            }
        }
    }

    [HarmonyPatch(typeof(NSovereignBladeVfx), nameof(NSovereignBladeVfx.Attack))]
    private static class NSovereignBladeVfxAttackFxPatch
    {
        private static void Prefix(NSovereignBladeVfx __instance, Vector2 targetPos)
        {
            if (__instance.Card is not SovereignBlade blade || !SovereignBladeMath.HasSeekingEdge(blade))
            {
                return;
            }

            double now = Time.GetTicksMsec() / 1000.0;
            if (now - _lastSeekingEdgeSweepSeconds < 0.08)
            {
                return;
            }
            _lastSeekingEdgeSweepSeconds = now;

            BladePaletteSettings? settings = ResolveSettingsForVfx(__instance);
            if (settings == null || settings.VfxStyle == BladeVfxStyle.Off)
            {
                return;
            }

            NCombatRoom? room = NCombatRoom.Instance;
            if (room?.CreatureNodes == null)
            {
                return;
            }

            List<Vector2> enemyPositions = new();
            foreach (NCreature c in room.CreatureNodes)
            {
                if (c != null && GodotObject.IsInstanceValid(c) && (c.Entity?.IsEnemy ?? false) && c.Entity.IsAlive)
                {
                    enemyPositions.Add(c.VfxSpawnPosition);
                }
            }

            if (enemyPositions.Count == 0)
            {
                enemyPositions.Add(targetPos);
            }

            Vector2 origin = (NativeSpineField?.GetValue(__instance) as Node2D)?.GlobalPosition ?? __instance.GlobalPosition;
            SovereignBladeTrailPalette trailPalette = BuildTrailPalette(GetRuntimeColors(settings));
            SovereignBladeCombatFx.SpawnSeekingEdgeSweepBurst(origin, enemyPositions, trailPalette, settings.VfxStyle);
        }
    }

    /// <summary>
    /// Wraps SovereignBlade hit VFX factories synchronously so NBigSlashVfx/NBigSlashImpactVfx
    /// receive exact player palette context even across async AttackCommand awaits.
    /// </summary>
    [HarmonyPatch(typeof(AttackCommand), nameof(AttackCommand.WithHitVfxNode))]
    private static class AttackCommandWithHitVfxNodePatch
    {
        private static void Prefix(AttackCommand __instance, ref Func<Creature, Node2D?> createHitVfxNode)
        {
            if (__instance.ModelSource is not SovereignBlade blade || createHitVfxNode == null)
            {
                return;
            }

            Func<Creature, Node2D?> original = createHitVfxNode;
            ulong? ownerNetId = blade.Owner?.NetId;

            createHitVfxNode = creature =>
            {
                ActiveSlashScopes.Push((blade, ownerNetId));
                try
                {
                    Node2D? vfx = original(creature);
                    if (vfx is NBigSlashImpactVfx && creature != null)
                    {
                        TrySpawnEnhancedSingleImpact(blade, ownerNetId, creature);
                    }
                    return vfx;
                }
                finally
                {
                    if (ActiveSlashScopes.Count > 0)
                    {
                        ActiveSlashScopes.Pop();
                    }
                }
            };
        }
    }

    [HarmonyPatch(typeof(NBigSlashVfx), nameof(NBigSlashVfx.Create), new[] { typeof(Vector2), typeof(bool), typeof(Color) })]
    private static class NBigSlashVfxCreatePatch
    {
        private static void Prefix(ref Color tint)
        {
            if (TryGetActiveSlashColors(out PaletteColorSet? colors) && colors != null)
            {
                tint = colors.AuraEffect1Color;
            }
        }
    }

    [HarmonyPatch(typeof(NBigSlashImpactVfx), nameof(NBigSlashImpactVfx.Create), new[] { typeof(Vector2), typeof(float), typeof(Color) })]
    private static class NBigSlashImpactVfxCreatePatch
    {
        private static void Prefix(ref Color tint)
        {
            if (TryGetActiveSlashColors(out PaletteColorSet? colors) && colors != null)
            {
                tint = colors.AuraEffect2Color;
            }
        }
    }

    private static bool TryGetActiveSlashColors(out PaletteColorSet? colors)
    {
        colors = null;
        if (ActiveSlashScopes.Count == 0)
        {
            return false;
        }

        (SovereignBlade blade, ulong? ownerNetId) = ActiveSlashScopes.Peek();
        BladePaletteSettings? settings = ResolveSettingsForPlayer(ownerNetId, blade);
        if (settings == null || settings.IsVanillaDefault)
        {
            return false;
        }

        colors = GetRuntimeColors(settings);
        return true;
    }

    private static void TrySpawnEnhancedSingleImpact(SovereignBlade blade, ulong? ownerNetId, Creature targetCreature)
    {
        BladePaletteSettings? settings = ResolveSettingsForPlayer(ownerNetId, blade);
        if (settings == null || settings.VfxStyle == BladeVfxStyle.Off)
        {
            return;
        }

        NCombatRoom? room = NCombatRoom.Instance;
        NCreature? targetNode = room?.GetCreatureNode(targetCreature);
        if (targetNode == null || !GodotObject.IsInstanceValid(targetNode))
        {
            return;
        }

        Vector2 targetPos = targetNode.VfxSpawnPosition;
        Vector2 bladePos = targetPos + new Vector2(-180f, -180f);

        NSovereignBladeVfx? vfxNode = SovereignBladeMath.TryGetVfxNode(blade);
        if (vfxNode != null && GodotObject.IsInstanceValid(vfxNode))
        {
            Node2D? spine = NativeSpineField?.GetValue(vfxNode) as Node2D;
            if (spine != null && GodotObject.IsInstanceValid(spine))
            {
                bladePos = spine.GlobalPosition;
            }
        }

        SovereignBladeTrailPalette trailPalette = BuildTrailPalette(GetRuntimeColors(settings));
        SovereignBladeCombatFx.SpawnSingleImpactBurst(bladePos, targetPos, trailPalette, settings.VfxStyle);
    }

    internal static void ApplyPaletteToExistingVfx()
    {
        NCombatRoom? room = NCombatRoom.Instance;
        if (room?.CreatureNodes == null || !GodotObject.IsInstanceValid(room))
        {
            return;
        }

        foreach (NCreature creature in room.CreatureNodes)
        {
            if (creature == null || !GodotObject.IsInstanceValid(creature))
            {
                continue;
            }

            foreach (NSovereignBladeVfx vfx in creature.GetChildren().OfType<NSovereignBladeVfx>())
            {
                ApplyPaletteToVfx(vfx);
            }
        }
    }

    internal static void ApplyPaletteToVfx(NSovereignBladeVfx vfx)
    {
        if (!GodotObject.IsInstanceValid(vfx))
        {
            return;
        }

        VfxColorCache cache = VfxCaches.GetValue(vfx, static node => new VfxColorCache(node));
        BladePaletteSettings? settings = ResolveSettingsForVfx(vfx);

        if (settings == null || settings.IsVanillaDefault)
        {
            if (cache.HasBeenTinted)
            {
                cache.RestoreVanilla();
            }
            return;
        }

        PaletteColorSet colors = GetRuntimeColors(settings);
        cache.Apply(colors);
    }

    private static PaletteColorSet GetRuntimeColors(BladePaletteSettings settings)
    {
        PaletteColorSet baseColors = settings.GetActiveColors();
        if (!settings.DynamicRgbEnabled)
        {
            return baseColors;
        }

        float timeSeconds = Time.GetTicksMsec() / 1000f;
        float phase = (timeSeconds * settings.DynamicRgbSpeed) % 1f;
        return PaletteColorSet.From(
            AnimateIfEnabled(PaletteColorSlot.SwordBody1, baseColors.SwordBodyColor1, phase + 0.00f, settings),
            AnimateIfEnabled(PaletteColorSlot.SwordBody2, baseColors.SwordBodyColor2, phase + 0.07f, settings),
            AnimateIfEnabled(PaletteColorSlot.Blade1, baseColors.BladeColor1, phase + 0.14f, settings),
            AnimateIfEnabled(PaletteColorSlot.Blade2, baseColors.BladeColor2, phase + 0.21f, settings),
            AnimateIfEnabled(PaletteColorSlot.Flame1, baseColors.FlameColor1, phase + 0.28f, settings),
            AnimateIfEnabled(PaletteColorSlot.Flame2, baseColors.FlameColor2, phase + 0.35f, settings),
            AnimateIfEnabled(PaletteColorSlot.AuraEffect1, baseColors.AuraEffect1Color, phase + 0.42f, settings),
            AnimateIfEnabled(PaletteColorSlot.AuraEffect2, baseColors.AuraEffect2Color, phase + 0.49f, settings));
    }

    private static Color AnimateIfEnabled(PaletteColorSlot slot, Color baseColor, float phase, BladePaletteSettings settings) =>
        settings.RgbMask.Get(slot) ? AnimateColorHarmonic(baseColor, phase) : baseColor;

    /// <summary>
    /// Harmonic HSV hue flow that preserves visual depth and contrast (no muddy gray washout).
    /// </summary>
    private static Color AnimateColorHarmonic(Color baseColor, float phase)
    {
        float hueShift = Mathf.PosMod(phase, 1f);
        float targetHue = Mathf.PosMod(baseColor.H + hueShift, 1f);

        // If base color is near-achromatic (e.g. white/obsidian), infuse vivid saturation smoothly
        float baseSat = baseColor.S;
        float sat = baseSat < 0.22f
            ? Mathf.Lerp(0.68f, 0.90f, 0.5f + 0.5f * MathF.Sin(hueShift * MathF.Tau))
            : Mathf.Clamp(baseSat + 0.12f, 0.55f, 1.0f);

        float valWave = 0.06f * MathF.Sin(hueShift * MathF.Tau * 2f);
        float val = baseColor.V < 0.18f
            ? Mathf.Clamp(baseColor.V + 0.22f + valWave, 0.18f, 0.65f)
            : Mathf.Clamp(baseColor.V + 0.06f + valWave, 0.35f, 1.0f);

        return Color.FromHsv(targetHue, sat, val, baseColor.A);
    }

    private static SovereignBladeTrailPalette BuildTrailPalette(PaletteColorSet colors)
    {
        Color primary = colors.BladeColor1;
        Color secondary = colors.BladeColor2;
        Color spark = colors.AuraEffect2Color.Lerp(colors.FlameColor2, 0.35f);
        Color core = primary.Lerp(Colors.White, 0.68f);
        return new SovereignBladeTrailPalette(primary, secondary, spark, core);
    }

    private sealed class VfxColorCache
    {
        private readonly CanvasItem? _blade;
        private readonly CanvasItem? _blade2;
        private readonly CanvasItem? _bladeOutline2;
        private readonly CanvasItem? _steppedFireMix;
        private readonly Line2D? _nativeTrail;
        private readonly CanvasItem? _slashParticles;
        private readonly CanvasItem? _chargeParticles;
        private readonly CanvasItem? _forgeSparks;

        private readonly Color _origBladeModulate;
        private readonly Color _origBlade2Modulate;
        private readonly Variant _origOutlineOuter;
        private readonly Variant _origOutlineInner;
        private readonly Variant _origFireOuter;
        private readonly Variant _origFireInner;
        private readonly Color _origTrailDefault;
        private readonly Color _origTrailModulate;
        private readonly Color _origSlashModulate;
        private readonly Color _origChargeModulate;
        private readonly Color _origSparksModulate;

        private ShaderMaterial? _outlineUniqueMat;
        private ShaderMaterial? _fireUniqueMat;

        public bool HasBeenTinted { get; private set; }

        public VfxColorCache(NSovereignBladeVfx vfx)
        {
            _blade = vfx.GetNodeOrNull<CanvasItem>("SpineSword/SwordBone/ScaleContainer/Blade");
            _blade2 = vfx.GetNodeOrNull<CanvasItem>("SpineSword/SwordBone/ScaleContainer/Blade2");
            _bladeOutline2 = vfx.GetNodeOrNull<CanvasItem>("SpineSword/SwordBone/ScaleContainer/BladeOutline2");
            _steppedFireMix = vfx.GetNodeOrNull<CanvasItem>("SpineSword/SwordBone/ScaleContainer/SteppedFireMix");

            _nativeTrail = NativeTrailField?.GetValue(vfx) as Line2D;
            _slashParticles = NativeSlashParticlesField?.GetValue(vfx) as CanvasItem;
            _chargeParticles = NativeChargeParticlesField?.GetValue(vfx) as CanvasItem;
            _forgeSparks = NativeForgeSparksField?.GetValue(vfx) as CanvasItem;

            if (_blade != null) _origBladeModulate = _blade.Modulate;
            if (_blade2 != null) _origBlade2Modulate = _blade2.Modulate;
            if (_bladeOutline2?.Material is ShaderMaterial om)
            {
                _origOutlineOuter = om.GetShaderParameter("OuterColor");
                _origOutlineInner = om.GetShaderParameter("InnerColor");
            }
            if (_steppedFireMix?.Material is ShaderMaterial fm)
            {
                _origFireOuter = fm.GetShaderParameter("OuterColor");
                _origFireInner = fm.GetShaderParameter("InnerColor");
            }
            if (_nativeTrail != null)
            {
                _origTrailDefault = _nativeTrail.DefaultColor;
                _origTrailModulate = _nativeTrail.Modulate;
            }
            if (_slashParticles != null) _origSlashModulate = _slashParticles.Modulate;
            if (_chargeParticles != null) _origChargeModulate = _chargeParticles.Modulate;
            if (_forgeSparks != null) _origSparksModulate = _forgeSparks.Modulate;
        }

        public void Apply(PaletteColorSet colors)
        {
            HasBeenTinted = true;
            if (GodotObject.IsInstanceValid(_blade)) _blade!.Modulate = colors.SwordBodyColor1;
            if (GodotObject.IsInstanceValid(_blade2)) _blade2!.Modulate = colors.SwordBodyColor2;

            ShaderMaterial? outlineMat = EnsureUniqueMaterial(_bladeOutline2, ref _outlineUniqueMat);
            if (outlineMat != null)
            {
                outlineMat.SetShaderParameter("OuterColor", colors.BladeColor1);
                outlineMat.SetShaderParameter("InnerColor", colors.BladeColor2);
            }

            ShaderMaterial? fireMat = EnsureUniqueMaterial(_steppedFireMix, ref _fireUniqueMat);
            if (fireMat != null)
            {
                fireMat.SetShaderParameter("OuterColor", colors.FlameColor1);
                fireMat.SetShaderParameter("InnerColor", colors.FlameColor2);
            }

            if (GodotObject.IsInstanceValid(_nativeTrail))
            {
                _nativeTrail!.DefaultColor = colors.BladeColor1.Lerp(Colors.White, 0.25f);
                _nativeTrail.Modulate = colors.AuraEffect2Color.Lerp(Colors.White, 0.35f);
            }

            if (GodotObject.IsInstanceValid(_slashParticles))
            {
                _slashParticles!.Modulate = colors.AuraEffect1Color.Lerp(Colors.White, 0.2f);
            }

            if (GodotObject.IsInstanceValid(_chargeParticles))
            {
                _chargeParticles!.Modulate = colors.BladeColor2.Lerp(Colors.White, 0.25f);
            }

            if (GodotObject.IsInstanceValid(_forgeSparks))
            {
                _forgeSparks!.Modulate = colors.FlameColor2.Lerp(Colors.White, 0.3f);
            }
        }

        public void RestoreVanilla()
        {
            HasBeenTinted = false;
            if (GodotObject.IsInstanceValid(_blade)) _blade!.Modulate = _origBladeModulate;
            if (GodotObject.IsInstanceValid(_blade2)) _blade2!.Modulate = _origBlade2Modulate;

            if (_outlineUniqueMat != null && GodotObject.IsInstanceValid(_outlineUniqueMat))
            {
                if (_origOutlineOuter.VariantType != Variant.Type.Nil) _outlineUniqueMat.SetShaderParameter("OuterColor", _origOutlineOuter);
                if (_origOutlineInner.VariantType != Variant.Type.Nil) _outlineUniqueMat.SetShaderParameter("InnerColor", _origOutlineInner);
            }

            if (_fireUniqueMat != null && GodotObject.IsInstanceValid(_fireUniqueMat))
            {
                if (_origFireOuter.VariantType != Variant.Type.Nil) _fireUniqueMat.SetShaderParameter("OuterColor", _origFireOuter);
                if (_origFireInner.VariantType != Variant.Type.Nil) _fireUniqueMat.SetShaderParameter("InnerColor", _origFireInner);
            }

            if (GodotObject.IsInstanceValid(_nativeTrail))
            {
                _nativeTrail!.DefaultColor = _origTrailDefault;
                _nativeTrail.Modulate = _origTrailModulate;
            }
            if (GodotObject.IsInstanceValid(_slashParticles)) _slashParticles!.Modulate = _origSlashModulate;
            if (GodotObject.IsInstanceValid(_chargeParticles)) _chargeParticles!.Modulate = _origChargeModulate;
            if (GodotObject.IsInstanceValid(_forgeSparks)) _forgeSparks!.Modulate = _origSparksModulate;
        }

        private static ShaderMaterial? EnsureUniqueMaterial(CanvasItem? item, ref ShaderMaterial? cached)
        {
            if (cached != null && GodotObject.IsInstanceValid(cached))
            {
                return cached;
            }

            if (item == null || !GodotObject.IsInstanceValid(item) || item.Material is not ShaderMaterial mat)
            {
                return null;
            }

            ShaderMaterial dup = (ShaderMaterial)mat.Duplicate();
            dup.ResourceLocalToScene = true;
            item.Material = dup;
            cached = dup;
            return dup;
        }
    }

    internal static void LoadSettings()
    {
        BladePaletteSettings loaded = BladePaletteSettings.CreateDefaults();
        ConfigFile config = new();
        string sourcePath = Godot.FileAccess.FileExists(ConfigPath) ? ConfigPath : LegacyConfigPath;
        Error err = config.Load(sourcePath);

        if (err != Error.Ok)
        {
            loaded.PresetId = PalettePresetCatalog.ParseId(LoadLegacyPresetFallback(loaded.PresetId));
            LocalSettings = loaded;
            if (err != Error.FileNotFound)
            {
                Log.Warn($"[BetterSovereignBlade] Failed to load palette settings from {sourcePath}: {err}");
            }
            return;
        }

        loaded.PresetId = PalettePresetCatalog.ParseId(ReadPresetValue(config, LoadLegacyPresetFallback(loaded.PresetId)));
        loaded.DynamicRgbEnabled = ReadBool(config, "dynamic_rgb_enabled", loaded.DynamicRgbEnabled);
        loaded.DynamicRgbSpeed = ReadFloat(config, "dynamic_rgb_speed", loaded.DynamicRgbSpeed);
        loaded.RotateTowardsMouseWhileDragging = ReadBool(config, "drag_rotate_enabled", loaded.RotateTowardsMouseWhileDragging);
        loaded.MultiplayerSyncEnabled = ReadBool(config, "multiplayer_sync_enabled", loaded.MultiplayerSyncEnabled);
        loaded.VfxStyle = ReadVfxStyle(config, "vfx_style", loaded.VfxStyle);

        loaded.RgbMask.SwordBody1 = ReadBool(config, "rgb_sword_body_1", true);
        loaded.RgbMask.SwordBody2 = ReadBool(config, "rgb_sword_body_2", true);
        loaded.RgbMask.Blade1 = ReadBool(config, "rgb_blade_1", true);
        loaded.RgbMask.Blade2 = ReadBool(config, "rgb_blade_2", true);
        loaded.RgbMask.Flame1 = ReadBool(config, "rgb_flame_1", true);
        loaded.RgbMask.Flame2 = ReadBool(config, "rgb_flame_2", true);
        loaded.RgbMask.AuraEffect1 = ReadBool(config, "rgb_aura_1", true);
        loaded.RgbMask.AuraEffect2 = ReadBool(config, "rgb_aura_2", true);

        loaded.CustomColors.SwordBodyColor1 = ReadColor(config, "sword_body_1", ReadColor(config, "sword_body", PalettePresetCatalog.DefaultSwordBodyColor1));
        loaded.CustomColors.SwordBodyColor2 = ReadColor(config, "sword_body_2", PalettePresetCatalog.DefaultSwordBodyColor2);
        loaded.CustomColors.BladeColor1 = ReadColor(config, "blade_1", PalettePresetCatalog.DefaultBladeColor1);
        loaded.CustomColors.BladeColor2 = ReadColor(config, "blade_2", PalettePresetCatalog.DefaultBladeColor2);
        loaded.CustomColors.FlameColor1 = ReadColor(config, "flame_1", PalettePresetCatalog.DefaultFlameColor1);
        loaded.CustomColors.FlameColor2 = ReadColor(config, "flame_2", PalettePresetCatalog.DefaultFlameColor2);
        loaded.CustomColors.AuraEffect1Color = ReadColor(config, "aura_1", ReadColor(config, "aura", PalettePresetCatalog.DefaultAuraEffect1Color));
        loaded.CustomColors.AuraEffect2Color = ReadColor(config, "aura_2", ReadColor(config, "aura", PalettePresetCatalog.DefaultAuraEffect2Color));

        LocalSettings = loaded;

        // Migrate legacy config cleanly into new path on first load
        if (sourcePath == LegacyConfigPath && !Godot.FileAccess.FileExists(ConfigPath))
        {
            SaveSettings();
        }
    }

    private static void SaveSettings()
    {
        try
        {
            DirAccess.MakeDirRecursiveAbsolute(ProjectSettings.GlobalizePath(ConfigDirectoryPath));
            ConfigFile config = new();
            config.SetValue(ConfigSection, "preset", LocalSettings.PresetId);
            config.SetValue(ConfigSection, "dynamic_rgb_enabled", LocalSettings.DynamicRgbEnabled);
            config.SetValue(ConfigSection, "dynamic_rgb_speed", LocalSettings.DynamicRgbSpeed);
            config.SetValue(ConfigSection, "drag_rotate_enabled", LocalSettings.RotateTowardsMouseWhileDragging);
            config.SetValue(ConfigSection, "vfx_style", (int)LocalSettings.VfxStyle);
            config.SetValue(ConfigSection, "multiplayer_sync_enabled", LocalSettings.MultiplayerSyncEnabled);
            config.SetValue(ConfigSection, "rgb_sword_body_1", LocalSettings.RgbMask.SwordBody1);
            config.SetValue(ConfigSection, "rgb_sword_body_2", LocalSettings.RgbMask.SwordBody2);
            config.SetValue(ConfigSection, "rgb_blade_1", LocalSettings.RgbMask.Blade1);
            config.SetValue(ConfigSection, "rgb_blade_2", LocalSettings.RgbMask.Blade2);
            config.SetValue(ConfigSection, "rgb_flame_1", LocalSettings.RgbMask.Flame1);
            config.SetValue(ConfigSection, "rgb_flame_2", LocalSettings.RgbMask.Flame2);
            config.SetValue(ConfigSection, "rgb_aura_1", LocalSettings.RgbMask.AuraEffect1);
            config.SetValue(ConfigSection, "rgb_aura_2", LocalSettings.RgbMask.AuraEffect2);
            config.SetValue(ConfigSection, "sword_body_1", LocalSettings.CustomColors.SwordBodyColor1);
            config.SetValue(ConfigSection, "sword_body_2", LocalSettings.CustomColors.SwordBodyColor2);
            config.SetValue(ConfigSection, "blade_1", LocalSettings.CustomColors.BladeColor1);
            config.SetValue(ConfigSection, "blade_2", LocalSettings.CustomColors.BladeColor2);
            config.SetValue(ConfigSection, "flame_1", LocalSettings.CustomColors.FlameColor1);
            config.SetValue(ConfigSection, "flame_2", LocalSettings.CustomColors.FlameColor2);
            config.SetValue(ConfigSection, "aura_1", LocalSettings.CustomColors.AuraEffect1Color);
            config.SetValue(ConfigSection, "aura_2", LocalSettings.CustomColors.AuraEffect2Color);

            Error err = config.Save(ConfigPath);
            if (err != Error.Ok)
            {
                Log.Warn($"[BetterSovereignBlade] Failed to save settings to {ConfigPath}: {err}");
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[BetterSovereignBlade] Exception saving settings: {ex.Message}");
        }
    }

    private static void InjectPaletteSettings(NSettingsScreen screen)
    {
        if (!GodotObject.IsInstanceValid(screen))
        {
            return;
        }

        NSettingsPanel? generalPanel = screen.GetNodeOrNull<NSettingsPanel>("%GeneralSettings");
        if (generalPanel == null || !GodotObject.IsInstanceValid(generalPanel))
        {
            return;
        }

        NScrollableContainer? scrollContainer = screen.GetNodeOrNull<NScrollableContainer>("%ScrollContainer");
        VBoxContainer content = generalPanel.Content;
        if (content == null || !GodotObject.IsInstanceValid(content))
        {
            return;
        }

        if (content.GetNodeOrNull(PresetRowName) != null)
        {
            TryBindExistingControls(content);
            RefreshUiFromSettings();
            _ = RefreshSettingsLayoutAsync(generalPanel, scrollContainer, scrollToTop: false);
            return;
        }

        if (content.GetNodeOrNull<MegaRichTextLabel>("FastMode/Label") == null ||
            content.GetNodeOrNull<NFastModeTickbox>("FastMode/FastModeTickbox") == null)
        {
            Log.Warn("[BetterSovereignBlade] Settings template controls not found; skipping settings injection.");
            return;
        }

        List<Control> focusableControls = new();
        FindFocusableControls(content, focusableControls);
        Control? previousControl = focusableControls.LastOrDefault();

        ResetUiRefs();

        ColorRect? divider = CreateDivider(content);
        if (divider != null)
        {
            content.AddChild(divider);
        }

        List<Control> newControls = new();

        AddRow(content, newControls, CreatePresetRow(content), PresetDropdownName, out _presetDropdown);
        AddRow(content, newControls, CreateVfxStyleRow(content), VfxStyleDropdownName, out _vfxStyleDropdown);
        AddRow(content, newControls, CreateDynamicRgbRow(content), DynamicRgbToggleName, out _dynamicRgbToggle);
        AddRow(content, newControls, CreateDynamicRgbSpeedRow(content), DynamicRgbSpeedDropdownName, out _dynamicRgbSpeedDropdown);
        AddRow(content, newControls, CreateDragRotateRow(content), DragRotateToggleName, out _dragRotateToggle);
        AddRow(content, newControls, CreateMultiplayerSyncRow(content), MultiplayerSyncToggleName, out _multiplayerSyncToggle);

        foreach (PaletteColorSlot slot in Enum.GetValues<PaletteColorSlot>())
        {
            MarginContainer colorRow = CreateColorRow(content, slot);
            content.AddChild(colorRow);

            if (colorRow.FindChild(GetColorButtonName(slot), recursive: true, owned: false) is ColorPickerButton btn)
            {
                ColorButtons[slot] = btn;
                newControls.Add(btn);
            }

            if (colorRow.FindChild(GetColorRgbToggleName(slot), recursive: true, owned: false) is NFastModeTickbox toggle)
            {
                ColorRgbToggles[slot] = toggle;
                newControls.Add(toggle);
            }
        }

        WireFocus(previousControl, newControls);
        RefreshUiFromSettings();
        RefreshPanelSize(generalPanel);
        _ = RefreshSettingsLayoutAsync(generalPanel, scrollContainer, scrollToTop: false);
    }

    private static void AddRow<T>(VBoxContainer content, List<Control> newControls, MarginContainer row, string childName, out T? target)
        where T : Control
    {
        target = row.FindChild(childName, recursive: true, owned: false) as T;
        content.AddChild(row);
        if (target != null)
        {
            newControls.Add(target);
        }
    }

    private static void ResetUiRefs()
    {
        ColorButtons.Clear();
        ColorRgbToggles.Clear();
        _presetDropdown = null;
        _vfxStyleDropdown = null;
        _dynamicRgbToggle = null;
        _dynamicRgbSpeedDropdown = null;
        _dragRotateToggle = null;
        _multiplayerSyncToggle = null;
    }

    private static ColorRect? CreateDivider(VBoxContainer content)
    {
        ColorRect? template = content.GetNodeOrNull<ColorRect>("ScreenshakeDivider");
        if (template == null)
        {
            return null;
        }

        ColorRect divider = (ColorRect)template.Duplicate();
        divider.Name = DividerName;
        divider.Visible = true;
        return divider;
    }

    private static MarginContainer CreatePresetRow(VBoxContainer content) =>
        CreateSettingsRow(content, PresetRowName, BladeLoc.T("君王之剑整体预设", "Sovereign Blade Preset"), CreatePresetDropdown());

    private static MarginContainer CreateVfxStyleRow(VBoxContainer content) =>
        CreateSettingsRow(content, VfxStyleRowName, BladeLoc.T("大剑特效与拖尾风格", "Blade VFX & Trail Style"), CreateVfxStyleDropdown());

    private static MarginContainer CreateDynamicRgbRow(VBoxContainer content) =>
        CreateSettingsRow(content, DynamicRgbRowName, BladeLoc.T("动态流光变色 (RGB)", "Dynamic RGB Flow"), CreateStyledTickbox(content, DynamicRgbToggleName));

    private static MarginContainer CreateDynamicRgbSpeedRow(VBoxContainer content) =>
        CreateSettingsRow(content, DynamicRgbSpeedRowName, BladeLoc.T("动态变色速度", "Dynamic RGB Speed"), CreateDynamicRgbSpeedDropdown());

    private static MarginContainer CreateDragRotateRow(VBoxContainer content) =>
        CreateSettingsRow(content, DragRotateRowName, BladeLoc.T("拖动时剑身指向鼠标", "Rotate Blade Towards Cursor"), CreateStyledTickbox(content, DragRotateToggleName));

    private static MarginContainer CreateMultiplayerSyncRow(VBoxContainer content) =>
        CreateSettingsRow(content, MultiplayerSyncRowName, BladeLoc.T("联机外观与轨迹同步（可选）", "Optional Multiplayer Sync"), CreateStyledTickbox(content, MultiplayerSyncToggleName));

    private static MarginContainer CreateColorRow(VBoxContainer content, PaletteColorSlot slot)
    {
        NFastModeTickbox rgbToggle = CreateStyledTickbox(content, GetColorRgbToggleName(slot));
        ColorPickerButton button = CreateColorButton(slot);

        HBoxContainer group = new();
        group.AddThemeConstantOverride("separation", 10);
        group.SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd;
        group.AddChild(rgbToggle);
        group.AddChild(button);

        return CreateSettingsRow(content, GetColorRowName(slot), GetSlotLabel(slot), group);
    }

    private static MarginContainer CreateSettingsRow(VBoxContainer content, string rowName, string labelText, Control inputControl)
    {
        MarginContainer row = new()
        {
            Name = rowName,
            CustomMinimumSize = new Vector2(0f, 64f)
        };
        row.AddThemeConstantOverride("margin_left", 12);
        row.AddThemeConstantOverride("margin_right", 12);

        HBoxContainer hbox = new();
        hbox.AddThemeConstantOverride("separation", 16);
        row.AddChild(hbox);

        MegaRichTextLabel templateLabel = content.GetNode<MegaRichTextLabel>("FastMode/Label");
        MegaRichTextLabel label = (MegaRichTextLabel)templateLabel.Duplicate();
        label.SetTextAutoSize(labelText);
        label.SizeFlagsHorizontal = Control.SizeFlags.Expand | Control.SizeFlags.Fill;
        label.MouseFilter = Control.MouseFilterEnum.Ignore;
        hbox.AddChild(label);
        hbox.AddChild(inputControl);
        return row;
    }

    private static OptionButton CreatePresetDropdown()
    {
        OptionButton dropdown = CreateBaseDropdown(PresetDropdownName);
        foreach (PresetDefinition preset in PalettePresetCatalog.All)
        {
            dropdown.AddItem(preset.DisplayName, preset.Id);
        }

        dropdown.Connect("item_selected", Callable.From<long>(index =>
        {
            int idx = (int)index;
            if (idx >= 0 && idx < dropdown.ItemCount)
            {
                OnPresetChanged(dropdown.GetItemId(idx));
            }
        }));
        return dropdown;
    }

    private static OptionButton CreateVfxStyleDropdown()
    {
        OptionButton dropdown = CreateBaseDropdown(VfxStyleDropdownName);
        foreach ((BladeVfxStyle style, string zh, string en) in VfxStyleOptions)
        {
            dropdown.AddItem(BladeLoc.T(zh, en), (int)style);
        }

        dropdown.Connect("item_selected", Callable.From<long>(index =>
        {
            int idx = (int)index;
            if (idx >= 0 && idx < dropdown.ItemCount)
            {
                OnVfxStyleChanged(dropdown.GetItemId(idx));
            }
        }));
        return dropdown;
    }

    private static OptionButton CreateDynamicRgbSpeedDropdown()
    {
        OptionButton dropdown = CreateBaseDropdown(DynamicRgbSpeedDropdownName);
        foreach ((int id, string zh, string en, float speed) in DynamicSpeedOptions)
        {
            dropdown.AddItem($"{BladeLoc.T(zh, en)} ({speed:0.00}/s)", id);
        }

        dropdown.Connect("item_selected", Callable.From<long>(index =>
        {
            int idx = (int)index;
            if (idx >= 0 && idx < dropdown.ItemCount)
            {
                OnDynamicRgbSpeedChanged(dropdown.GetItemId(idx));
            }
        }));
        return dropdown;
    }

    private static OptionButton CreateBaseDropdown(string name) => new()
    {
        Name = name,
        CustomMinimumSize = new Vector2(324f, 48f),
        FocusMode = Control.FocusModeEnum.All,
        SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd
    };

    private static ColorPickerButton CreateColorButton(PaletteColorSlot slot)
    {
        ColorPickerButton button = new()
        {
            Name = GetColorButtonName(slot),
            CustomMinimumSize = new Vector2(324f, 48f),
            FocusMode = Control.FocusModeEnum.All,
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd,
            Color = LocalSettings.CustomColors.Get(slot)
        };
        button.Text = FormatColor(button.Color);
        button.Set("edit_alpha", true);
        button.Set("edit_intensity", false);
        button.Connect("picker_created", Callable.From(() => ConfigurePicker(button.GetPicker())));
        button.Connect("color_changed", Callable.From<Color>(color => OnCustomColorChanged(slot, color)));
        ConfigurePicker(button.GetPicker());
        return button;
    }

    private static NFastModeTickbox CreateStyledTickbox(VBoxContainer content, string tickboxName)
    {
        NFastModeTickbox template = content.GetNode<NFastModeTickbox>("FastMode/FastModeTickbox");
        NFastModeTickbox toggle = (NFastModeTickbox)template.Duplicate();
        toggle.Name = tickboxName;
        toggle.FocusMode = Control.FocusModeEnum.All;
        toggle.SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd;
        return toggle;
    }

    private static void ConfigurePicker(ColorPicker picker)
    {
        picker.Set("picker_shape", 1);
        picker.Set("color_mode", 1);
        picker.Set("deferred_mode", true);
        picker.Set("edit_alpha", true);
        picker.Set("edit_intensity", false);
        picker.Set("color_modes_visible", true);
        picker.Set("sliders_visible", true);
        picker.Set("hex_visible", true);
        picker.Set("sampler_visible", false);
        picker.Set("presets_visible", false);
        picker.Set("can_add_swatches", false);
    }

    private static void TryBindExistingControls(VBoxContainer content)
    {
        _presetDropdown = content.FindChild(PresetDropdownName, recursive: true, owned: false) as OptionButton;
        _vfxStyleDropdown = content.FindChild(VfxStyleDropdownName, recursive: true, owned: false) as OptionButton;
        _dynamicRgbToggle = content.FindChild(DynamicRgbToggleName, recursive: true, owned: false) as NFastModeTickbox;
        _dynamicRgbSpeedDropdown = content.FindChild(DynamicRgbSpeedDropdownName, recursive: true, owned: false) as OptionButton;
        _dragRotateToggle = content.FindChild(DragRotateToggleName, recursive: true, owned: false) as NFastModeTickbox;
        _multiplayerSyncToggle = content.FindChild(MultiplayerSyncToggleName, recursive: true, owned: false) as NFastModeTickbox;

        ColorButtons.Clear();
        ColorRgbToggles.Clear();
        foreach (PaletteColorSlot slot in Enum.GetValues<PaletteColorSlot>())
        {
            if (content.FindChild(GetColorButtonName(slot), recursive: true, owned: false) is ColorPickerButton btn)
            {
                ColorButtons[slot] = btn;
            }

            if (content.FindChild(GetColorRgbToggleName(slot), recursive: true, owned: false) is NFastModeTickbox toggle)
            {
                ColorRgbToggles[slot] = toggle;
            }
        }
    }

    private static void RefreshUiFromSettings()
    {
        if (!GodotObject.IsInstanceValid(_presetDropdown))
        {
            return;
        }

        _isRefreshingUi = true;
        try
        {
            SelectByIdOrFallback(_presetDropdown!, LocalSettings.PresetId, PalettePresetCatalog.PresetDefaultId);

            if (GodotObject.IsInstanceValid(_vfxStyleDropdown))
            {
                SelectByIdOrFallback(_vfxStyleDropdown!, (int)LocalSettings.VfxStyle, (int)BladeVfxStyle.AstralRibbon);
            }

            if (GodotObject.IsInstanceValid(_dynamicRgbToggle))
            {
                _dynamicRgbToggle!.IsTicked = LocalSettings.DynamicRgbEnabled;
            }

            if (GodotObject.IsInstanceValid(_dynamicRgbSpeedDropdown))
            {
                int speedIdx = FindSpeedDropdownIndex(_dynamicRgbSpeedDropdown!, LocalSettings.DynamicRgbSpeed);
                _dynamicRgbSpeedDropdown!.Select(Math.Max(0, speedIdx));
            }

            if (GodotObject.IsInstanceValid(_dragRotateToggle))
            {
                _dragRotateToggle!.IsTicked = LocalSettings.RotateTowardsMouseWhileDragging;
            }

            if (GodotObject.IsInstanceValid(_multiplayerSyncToggle))
            {
                _multiplayerSyncToggle!.IsTicked = LocalSettings.MultiplayerSyncEnabled;
            }

            bool useCustom = PalettePresetCatalog.IsCustom(LocalSettings.PresetId);
            PaletteColorSet activeColors = LocalSettings.GetActiveColors();

            foreach ((PaletteColorSlot slot, ColorPickerButton btn) in ColorButtons)
            {
                if (!GodotObject.IsInstanceValid(btn)) continue;
                Color color = activeColors.Get(slot);
                btn.Color = color;
                btn.Text = FormatColor(color);
                btn.Disabled = !useCustom;
                btn.Modulate = useCustom ? Colors.White : new Color(1f, 1f, 1f, 0.6f);
            }

            foreach ((PaletteColorSlot slot, NFastModeTickbox toggle) in ColorRgbToggles)
            {
                if (!GodotObject.IsInstanceValid(toggle)) continue;
                toggle.IsTicked = LocalSettings.RgbMask.Get(slot);
            }
        }
        finally
        {
            _isRefreshingUi = false;
        }
    }

    private static void SelectByIdOrFallback(OptionButton dropdown, int id, int fallbackId)
    {
        int idx = FindDropdownIndexById(dropdown, id);
        if (idx < 0) idx = FindDropdownIndexById(dropdown, fallbackId);
        if (idx < 0 && dropdown.ItemCount > 0) idx = 0;
        if (idx >= 0) dropdown.Select(idx);
    }

    private static void OnSettingsMutated(bool applyVfx)
    {
        SaveSettings();
        RefreshUiFromSettings();
        if (applyVfx)
        {
            ApplyPaletteToExistingVfx();
        }
        SteamCosmeticSync.NotifyLocalSettingsChanged();
    }

    private static void OnPresetChanged(int selectedItemId)
    {
        if (_isRefreshingUi) return;
        LocalSettings.PresetId = PalettePresetCatalog.ParseId(selectedItemId);
        OnSettingsMutated(applyVfx: true);
    }

    private static void OnVfxStyleChanged(int styleId)
    {
        if (_isRefreshingUi) return;
        LocalSettings.VfxStyle = Enum.IsDefined(typeof(BladeVfxStyle), styleId)
            ? (BladeVfxStyle)styleId
            : BladeVfxStyle.AstralRibbon;
        OnSettingsMutated(applyVfx: false);
    }

    private static void OnCustomColorChanged(PaletteColorSlot slot, Color color)
    {
        if (_isRefreshingUi) return;
        LocalSettings.CustomColors.Set(slot, color);
        OnSettingsMutated(applyVfx: true);
    }

    private static void OnDynamicRgbToggled(bool enabled)
    {
        if (_isRefreshingUi) return;
        LocalSettings.DynamicRgbEnabled = enabled;
        OnSettingsMutated(applyVfx: true);
    }

    private static void OnDynamicRgbSpeedChanged(int speedId)
    {
        if (_isRefreshingUi || !TryGetSpeedFromId(speedId, out float speed)) return;
        LocalSettings.DynamicRgbSpeed = speed;
        OnSettingsMutated(applyVfx: true);
    }

    private static void OnDragRotateToggled(bool enabled)
    {
        if (_isRefreshingUi) return;
        LocalSettings.RotateTowardsMouseWhileDragging = enabled;
        OnSettingsMutated(applyVfx: false);
    }

    private static void OnMultiplayerSyncToggled(bool enabled)
    {
        if (_isRefreshingUi) return;
        LocalSettings.MultiplayerSyncEnabled = enabled;
        OnSettingsMutated(applyVfx: true);
        if (enabled)
        {
            SteamCosmeticSync.SyncLobbyState(forceRefreshPeers: true);
        }
    }

    private static void OnSlotRgbToggled(PaletteColorSlot slot, bool enabled)
    {
        if (_isRefreshingUi) return;
        LocalSettings.RgbMask.Set(slot, enabled);
        OnSettingsMutated(applyVfx: true);
    }

    private static bool TryHandleModTickboxState(NFastModeTickbox tickbox, bool isTicked)
    {
        if (!GodotObject.IsInstanceValid(tickbox)) return false;

        string name = tickbox.Name.ToString();
        if (!name.StartsWith(ControlPrefix, StringComparison.Ordinal)) return false;

        if (name == DynamicRgbToggleName) { OnDynamicRgbToggled(isTicked); return true; }
        if (name == DragRotateToggleName) { OnDragRotateToggled(isTicked); return true; }
        if (name == MultiplayerSyncToggleName) { OnMultiplayerSyncToggled(isTicked); return true; }

        if (name.StartsWith(ColorRgbTogglePrefix, StringComparison.Ordinal))
        {
            string slotText = name.Substring(ColorRgbTogglePrefix.Length);
            if (Enum.TryParse(slotText, out PaletteColorSlot slot))
            {
                OnSlotRgbToggled(slot, isTicked);
                return true;
            }
        }

        return false;
    }

    private static void WireFocus(Control? previousControl, IReadOnlyList<Control> newControls)
    {
        List<Control> controls = newControls.Where(static c => c != null && GodotObject.IsInstanceValid(c)).ToList();
        if (controls.Count == 0) return;

        if (previousControl != null && GodotObject.IsInstanceValid(previousControl))
        {
            previousControl.FocusNeighborBottom = controls[0].GetPath();
        }

        for (int i = 0; i < controls.Count; i++)
        {
            Control curr = controls[i];
            Control top = i == 0 ? (previousControl != null && GodotObject.IsInstanceValid(previousControl) ? previousControl : curr) : controls[i - 1];
            Control bottom = i == controls.Count - 1 ? curr : controls[i + 1];
            curr.FocusNeighborTop = top.GetPath();
            curr.FocusNeighborBottom = bottom.GetPath();
            curr.FocusNeighborLeft = curr.GetPath();
            curr.FocusNeighborRight = curr.GetPath();
        }
    }

    private static void FindFocusableControls(Control parent, List<Control> result)
    {
        foreach (Control child in parent.GetChildren().OfType<Control>())
        {
            if (child.FocusMode == Control.FocusModeEnum.All && child.Visible)
            {
                result.Add(child);
            }
            FindFocusableControls(child, result);
        }
    }

    private static void RefreshPanelSize(NSettingsPanel panel)
    {
        if (!GodotObject.IsInstanceValid(panel) || !GodotObject.IsInstanceValid(panel.Content)) return;

        MethodInfo? refreshSize = AccessTools.Method(typeof(NSettingsPanel), "RefreshSize");
        if (refreshSize != null)
        {
            refreshSize.Invoke(panel, null);
            return;
        }

        Control? parent = panel.GetParent() as Control;
        if (parent == null || !GodotObject.IsInstanceValid(parent)) return;

        Vector2 minSize = panel.Content.GetMinimumSize();
        panel.Size = minSize.Y + 50f >= parent.Size.Y
            ? new Vector2(panel.Content.Size.X, minSize.Y + parent.Size.Y * 0.4f)
            : new Vector2(panel.Content.Size.X, minSize.Y);
    }

    private static void EnsureScrollbarRange(NScrollbar scrollbar)
    {
        if (GodotObject.IsInstanceValid(scrollbar) && scrollbar.MaxValue < 100.0)
        {
            scrollbar.MaxValue = 100.0;
        }
    }

    private static async Task RefreshSettingsLayoutAsync(NSettingsPanel panel, NScrollableContainer? scrollContainer, bool scrollToTop)
    {
        try
        {
            if (!GodotObject.IsInstanceValid(panel) || !GodotObject.IsInstanceValid(panel.Content)) return;
            SceneTree? tree = panel.GetTree();
            if (tree == null) return;

            panel.Content.QueueSort();
            await panel.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            if (!GodotObject.IsInstanceValid(panel) || !GodotObject.IsInstanceValid(panel.Content)) return;
            RefreshPanelSize(panel);

            panel.Content.QueueSort();
            await panel.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            if (!GodotObject.IsInstanceValid(panel) || !GodotObject.IsInstanceValid(panel.Content)) return;
            RefreshPanelSize(panel);

            if (scrollContainer != null && GodotObject.IsInstanceValid(scrollContainer))
            {
                EnsureScrollbarRange(scrollContainer.Scrollbar);
                scrollContainer.SetContent(panel, ScrollPaddingTop, ScrollPaddingBottom);
                if (scrollToTop) scrollContainer.InstantlyScrollToTop();
            }
        }
        catch
        {
        }
    }

    private static int FindDropdownIndexById(OptionButton dropdown, int id)
    {
        for (int i = 0; i < dropdown.ItemCount; i++)
        {
            if (dropdown.GetItemId(i) == id) return i;
        }
        return -1;
    }

    private static bool TryGetSpeedFromId(int speedId, out float speed)
    {
        foreach ((int id, _, _, float itemSpeed) in DynamicSpeedOptions)
        {
            if (id == speedId) { speed = itemSpeed; return true; }
        }
        speed = BladePaletteSettings.DefaultDynamicRgbSpeed;
        return false;
    }

    private static int FindSpeedDropdownIndex(OptionButton dropdown, float speed)
    {
        speed = Mathf.Clamp(speed, 0.01f, 1.00f);
        int bestIdx = 0;
        float bestDist = float.MaxValue;
        for (int i = 0; i < dropdown.ItemCount; i++)
        {
            if (!TryGetSpeedFromId(dropdown.GetItemId(i), out float itemSpeed)) continue;
            float dist = MathF.Abs(itemSpeed - speed);
            if (dist < bestDist) { bestDist = dist; bestIdx = i; }
        }
        return bestIdx;
    }

    private static string GetColorRowName(PaletteColorSlot slot) => ColorRowPrefix + slot;
    private static string GetColorButtonName(PaletteColorSlot slot) => ColorButtonPrefix + slot;
    private static string GetColorRgbToggleName(PaletteColorSlot slot) => ColorRgbTogglePrefix + slot;
    private static string FormatColor(Color color) => "#" + color.ToHtml(true).ToUpperInvariant();

    private static string GetSlotLabel(PaletteColorSlot slot) => slot switch
    {
        PaletteColorSlot.SwordBody1 => BladeLoc.T("剑身颜色 1", "Blade Body 1"),
        PaletteColorSlot.SwordBody2 => BladeLoc.T("剑身颜色 2", "Blade Body 2"),
        PaletteColorSlot.Blade1 => BladeLoc.T("剑刃描边 1", "Blade Edge 1"),
        PaletteColorSlot.Blade2 => BladeLoc.T("剑刃描边 2", "Blade Edge 2"),
        PaletteColorSlot.Flame1 => BladeLoc.T("火焰外焰", "Flame Outer"),
        PaletteColorSlot.Flame2 => BladeLoc.T("火焰内焰", "Flame Inner"),
        PaletteColorSlot.AuraEffect1 => BladeLoc.T("斩击剑气 1", "Slash Aura 1"),
        PaletteColorSlot.AuraEffect2 => BladeLoc.T("受击剑气 2", "Impact Aura 2"),
        _ => slot.ToString()
    };

    private static int LoadLegacyPresetFallback(int fallback)
    {
        try
        {
            if (!Godot.FileAccess.FileExists(LegacyPresetFallbackPath)) return fallback;
            using Godot.FileAccess? file = Godot.FileAccess.Open(LegacyPresetFallbackPath, Godot.FileAccess.ModeFlags.Read);
            if (file != null && int.TryParse(file.GetAsText().Trim(), out int val)) return val;
        }
        catch { }
        return fallback;
    }

    private static int ReadPresetValue(ConfigFile config, int fallback)
    {
        try
        {
            Variant val = config.GetValue(ConfigSection, "preset", fallback);
            string text = val.ToString().Trim();
            if (int.TryParse(text, out int parsed)) return parsed;
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) return (int)d;
            return text.ToLowerInvariant() switch
            {
                "default" => PalettePresetCatalog.PresetDefaultId,
                "custom" => PalettePresetCatalog.PresetCustomId,
                "presetone" or "preset1" => PalettePresetCatalog.PresetOneId,
                "presettwo" or "preset2" => PalettePresetCatalog.PresetTwoId,
                "presetpink" or "preset3" or "pink" => PalettePresetCatalog.PresetPinkId,
                "presetaurora" or "preset6" or "aurora" => PalettePresetCatalog.PresetAuroraId,
                "frost" => PalettePresetCatalog.PresetFrostId,
                "eclipse" => PalettePresetCatalog.PresetEclipseId,
                "presetblackredblue" or "preset8" or "blackredblue" => PalettePresetCatalog.PresetBlackRedBlueId,
                _ => fallback
            };
        }
        catch { return fallback; }
    }

    private static BladeVfxStyle ReadVfxStyle(ConfigFile config, string key, BladeVfxStyle fallback)
    {
        try
        {
            Variant val = config.GetValue(ConfigSection, key, (int)fallback);
            if (int.TryParse(val.ToString().Trim(), out int raw) && Enum.IsDefined(typeof(BladeVfxStyle), raw))
            {
                return (BladeVfxStyle)raw;
            }
        }
        catch { }
        return fallback;
    }

    private static Color ReadColor(ConfigFile config, string key, Color fallback)
    {
        try { return (Color)config.GetValue(ConfigSection, key, fallback); }
        catch { return fallback; }
    }

    private static bool ReadBool(ConfigFile config, string key, bool fallback)
    {
        try
        {
            Variant v = config.GetValue(ConfigSection, key, fallback);
            return v.VariantType switch
            {
                Variant.Type.Bool => (bool)v,
                Variant.Type.Int => (int)v != 0,
                Variant.Type.Float => MathF.Abs((float)v) > 0.001f,
                _ => bool.TryParse(v.ToString(), out bool parsed) ? parsed : fallback
            };
        }
        catch { return fallback; }
    }

    private static float ReadFloat(ConfigFile config, string key, float fallback)
    {
        try
        {
            Variant v = config.GetValue(ConfigSection, key, fallback);
            if (v.VariantType == Variant.Type.Float) return Mathf.Clamp((float)v, 0.01f, 1.00f);
            if (v.VariantType == Variant.Type.Int) return Mathf.Clamp((int)v, 0.01f, 1.00f);
            if (float.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed))
            {
                return Mathf.Clamp(parsed, 0.01f, 1.00f);
            }
        }
        catch { }
        return Mathf.Clamp(fallback, 0.01f, 1.00f);
    }
}
