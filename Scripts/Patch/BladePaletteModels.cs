using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Localization;

namespace BetterSovereignBlade.Scripts.Patch;

internal enum BladeVfxStyle
{
    Off = 0,
    AstralRibbon = 1,
    BlazingFlare = 2,
    VoidLightning = 3,
    PhantomEchoes = 4
}

internal enum PaletteColorSlot
{
    SwordBody1,
    SwordBody2,
    Blade1,
    Blade2,
    Flame1,
    Flame2,
    AuraEffect1,
    AuraEffect2
}

internal readonly record struct SovereignBladeTrailPalette(
    Color Primary,
    Color Secondary,
    Color Spark,
    Color Core);

internal static class BladeLoc
{
    internal static bool IsChinese()
    {
        try
        {
            string? lang = LocManager.Instance?.Language;
            if (!string.IsNullOrEmpty(lang))
            {
                return lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                    || lang.Equals("zhs", StringComparison.OrdinalIgnoreCase)
                    || lang.Equals("zht", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch
        {
        }

        string osLocale = OS.GetLocale();
        return osLocale.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
    }

    internal static string T(string zh, string en) => IsChinese() ? zh : en;
}

internal sealed class PaletteRgbMask
{
    public bool SwordBody1 { get; set; } = true;
    public bool SwordBody2 { get; set; } = true;
    public bool Blade1 { get; set; } = true;
    public bool Blade2 { get; set; } = true;
    public bool Flame1 { get; set; } = true;
    public bool Flame2 { get; set; } = true;
    public bool AuraEffect1 { get; set; } = true;
    public bool AuraEffect2 { get; set; } = true;

    public bool Get(PaletteColorSlot slot) => slot switch
    {
        PaletteColorSlot.SwordBody1 => SwordBody1,
        PaletteColorSlot.SwordBody2 => SwordBody2,
        PaletteColorSlot.Blade1 => Blade1,
        PaletteColorSlot.Blade2 => Blade2,
        PaletteColorSlot.Flame1 => Flame1,
        PaletteColorSlot.Flame2 => Flame2,
        PaletteColorSlot.AuraEffect1 => AuraEffect1,
        PaletteColorSlot.AuraEffect2 => AuraEffect2,
        _ => true
    };

    public void Set(PaletteColorSlot slot, bool enabled)
    {
        switch (slot)
        {
            case PaletteColorSlot.SwordBody1: SwordBody1 = enabled; break;
            case PaletteColorSlot.SwordBody2: SwordBody2 = enabled; break;
            case PaletteColorSlot.Blade1: Blade1 = enabled; break;
            case PaletteColorSlot.Blade2: Blade2 = enabled; break;
            case PaletteColorSlot.Flame1: Flame1 = enabled; break;
            case PaletteColorSlot.Flame2: Flame2 = enabled; break;
            case PaletteColorSlot.AuraEffect1: AuraEffect1 = enabled; break;
            case PaletteColorSlot.AuraEffect2: AuraEffect2 = enabled; break;
        }
    }

    public byte ToBitMask()
    {
        int mask = 0;
        if (SwordBody1) mask |= 1 << 0;
        if (SwordBody2) mask |= 1 << 1;
        if (Blade1) mask |= 1 << 2;
        if (Blade2) mask |= 1 << 3;
        if (Flame1) mask |= 1 << 4;
        if (Flame2) mask |= 1 << 5;
        if (AuraEffect1) mask |= 1 << 6;
        if (AuraEffect2) mask |= 1 << 7;
        return (byte)mask;
    }

    public void ApplyBitMask(byte mask)
    {
        SwordBody1 = (mask & (1 << 0)) != 0;
        SwordBody2 = (mask & (1 << 1)) != 0;
        Blade1 = (mask & (1 << 2)) != 0;
        Blade2 = (mask & (1 << 3)) != 0;
        Flame1 = (mask & (1 << 4)) != 0;
        Flame2 = (mask & (1 << 5)) != 0;
        AuraEffect1 = (mask & (1 << 6)) != 0;
        AuraEffect2 = (mask & (1 << 7)) != 0;
    }

    public static PaletteRgbMask CreateAllEnabled() => new();
}

internal sealed class PaletteColorSet
{
    public Color SwordBodyColor1 { get; set; }
    public Color SwordBodyColor2 { get; set; }
    public Color BladeColor1 { get; set; }
    public Color BladeColor2 { get; set; }
    public Color FlameColor1 { get; set; }
    public Color FlameColor2 { get; set; }
    public Color AuraEffect1Color { get; set; }
    public Color AuraEffect2Color { get; set; }

    public static PaletteColorSet From(
        Color swordBodyColor1, Color swordBodyColor2,
        Color bladeColor1, Color bladeColor2,
        Color flameColor1, Color flameColor2,
        Color auraEffect1Color, Color auraEffect2Color) => new()
    {
        SwordBodyColor1 = swordBodyColor1,
        SwordBodyColor2 = swordBodyColor2,
        BladeColor1 = bladeColor1,
        BladeColor2 = bladeColor2,
        FlameColor1 = flameColor1,
        FlameColor2 = flameColor2,
        AuraEffect1Color = auraEffect1Color,
        AuraEffect2Color = auraEffect2Color
    };

    public Color Get(PaletteColorSlot slot) => slot switch
    {
        PaletteColorSlot.SwordBody1 => SwordBodyColor1,
        PaletteColorSlot.SwordBody2 => SwordBodyColor2,
        PaletteColorSlot.Blade1 => BladeColor1,
        PaletteColorSlot.Blade2 => BladeColor2,
        PaletteColorSlot.Flame1 => FlameColor1,
        PaletteColorSlot.Flame2 => FlameColor2,
        PaletteColorSlot.AuraEffect1 => AuraEffect1Color,
        PaletteColorSlot.AuraEffect2 => AuraEffect2Color,
        _ => Colors.White
    };

    public void Set(PaletteColorSlot slot, Color color)
    {
        switch (slot)
        {
            case PaletteColorSlot.SwordBody1: SwordBodyColor1 = color; break;
            case PaletteColorSlot.SwordBody2: SwordBodyColor2 = color; break;
            case PaletteColorSlot.Blade1: BladeColor1 = color; break;
            case PaletteColorSlot.Blade2: BladeColor2 = color; break;
            case PaletteColorSlot.Flame1: FlameColor1 = color; break;
            case PaletteColorSlot.Flame2: FlameColor2 = color; break;
            case PaletteColorSlot.AuraEffect1: AuraEffect1Color = color; break;
            case PaletteColorSlot.AuraEffect2: AuraEffect2Color = color; break;
        }
    }

    public PaletteColorSet Clone() => From(
        SwordBodyColor1, SwordBodyColor2,
        BladeColor1, BladeColor2,
        FlameColor1, FlameColor2,
        AuraEffect1Color, AuraEffect2Color);
}

internal enum PresetKind
{
    Custom,
    Palette
}

internal sealed class PresetDefinition
{
    private PresetDefinition(int id, string nameZh, string nameEn, PresetKind kind, PaletteColorSet? colors)
    {
        Id = id;
        NameZh = nameZh;
        NameEn = nameEn;
        Kind = kind;
        Colors = colors;
    }

    public int Id { get; }
    public string NameZh { get; }
    public string NameEn { get; }
    public PresetKind Kind { get; }
    public PaletteColorSet? Colors { get; }
    public string DisplayName => BladeLoc.T(NameZh, NameEn);

    public static PresetDefinition Custom(int id, string nameZh, string nameEn) =>
        new(id, nameZh, nameEn, PresetKind.Custom, null);

    public static PresetDefinition Fixed(int id, string nameZh, string nameEn, PaletteColorSet colors) =>
        new(id, nameZh, nameEn, PresetKind.Palette, colors);
}

internal static class PalettePresetCatalog
{
    public const int PresetCustomId = 0;
    public const int PresetOneId = 1;
    public const int PresetTwoId = 2;
    public const int PresetDefaultId = 3;
    public const int PresetPinkId = 4;
    public const int PresetAuroraId = 5;
    public const int PresetFrostId = 6;
    public const int PresetEclipseId = 7;
    public const int PresetBlackRedBlueId = 8;

    public static readonly Color DefaultSwordBodyColor1 = new(1.0f, 1.0f, 1.0f, 0.471f);
    public static readonly Color DefaultSwordBodyColor2 = new(0.141f, 0.337f, 1.0f, 0.251f);
    public static readonly Color DefaultBladeColor1 = new(0.325f, 0.596f, 0.902f);
    public static readonly Color DefaultBladeColor2 = new(0.137f, 0.525f, 0.506f);
    public static readonly Color DefaultFlameColor1 = new(0.047f, 0.188f, 0.337f);
    public static readonly Color DefaultFlameColor2 = new(0.09f, 0.271f, 0.459f);
    public static readonly Color DefaultAuraEffect1Color = new(0.313726f, 0.709804f, 0.596078f, 1f);
    public static readonly Color DefaultAuraEffect2Color = new(0.501961f, 0.858824f, 1f, 1f);

    public static PaletteColorSet CreateDefaultPreset() => PaletteColorSet.From(
        DefaultSwordBodyColor1, DefaultSwordBodyColor2,
        DefaultBladeColor1, DefaultBladeColor2,
        DefaultFlameColor1, DefaultFlameColor2,
        DefaultAuraEffect1Color, DefaultAuraEffect2Color);

    public static readonly IReadOnlyList<PresetDefinition> All = new List<PresetDefinition>
    {
        PresetDefinition.Fixed(PresetDefaultId, "默认（不更改）", "Default (Vanilla)", CreateDefaultPreset()),
        PresetDefinition.Custom(PresetCustomId, "自定义", "Custom"),
        PresetDefinition.Fixed(PresetOneId, "圣金晨曦", "Solar Sovereign", PaletteColorSet.From(
            new Color(1.0f, 0.95f, 0.80f, 0.54f), new Color(1.0f, 0.68f, 0.18f, 0.38f),
            new Color(1.0f, 0.74f, 0.20f, 1f), new Color(1.0f, 0.94f, 0.62f, 1f),
            new Color(0.96f, 0.36f, 0.06f, 1f), new Color(1.0f, 0.78f, 0.26f, 1f),
            new Color(1.0f, 0.76f, 0.24f, 1f), new Color(1.0f, 0.90f, 0.48f, 1f))),
        PresetDefinition.Fixed(PresetTwoId, "翡翠苍穹", "Emerald Astral", PaletteColorSet.From(
            new Color(0.76f, 1.0f, 0.90f, 0.54f), new Color(0.10f, 0.82f, 0.62f, 0.40f),
            new Color(0.12f, 0.94f, 0.68f, 1f), new Color(0.68f, 1.0f, 0.92f, 1f),
            new Color(0.05f, 0.36f, 0.28f, 1f), new Color(0.18f, 0.72f, 0.54f, 1f),
            new Color(0.14f, 0.88f, 0.68f, 1f), new Color(0.62f, 1.0f, 0.88f, 1f))),
        PresetDefinition.Fixed(PresetPinkId, "绯樱霓虹", "Crimson Sakura", PaletteColorSet.From(
            new Color(1.0f, 0.84f, 0.94f, 0.56f), new Color(0.96f, 0.36f, 0.72f, 0.42f),
            new Color(1.0f, 0.30f, 0.66f, 1f), new Color(1.0f, 0.70f, 0.90f, 1f),
            new Color(0.68f, 0.10f, 0.42f, 1f), new Color(0.98f, 0.42f, 0.74f, 1f),
            new Color(1.0f, 0.38f, 0.74f, 1f), new Color(1.0f, 0.78f, 0.94f, 1f))),
        PresetDefinition.Fixed(PresetAuroraId, "星界极光", "Astral Aurora", PaletteColorSet.From(
            new Color(0.84f, 0.92f, 1.0f, 0.56f), new Color(0.42f, 0.46f, 1.0f, 0.42f),
            new Color(0.54f, 0.34f, 1.0f, 1f), new Color(0.40f, 0.94f, 1.0f, 1f),
            new Color(0.18f, 0.08f, 0.48f, 1f), new Color(0.32f, 0.72f, 0.96f, 1f),
            new Color(0.56f, 0.46f, 1.0f, 1f), new Color(0.46f, 0.96f, 1.0f, 1f))),
        PresetDefinition.Fixed(PresetFrostId, "霜蓝雷霆", "Frostbolt Tempest", PaletteColorSet.From(
            new Color(0.88f, 0.97f, 1.0f, 0.58f), new Color(0.22f, 0.66f, 1.0f, 0.42f),
            new Color(0.30f, 0.76f, 1.0f, 1f), new Color(0.82f, 0.98f, 1.0f, 1f),
            new Color(0.06f, 0.24f, 0.58f, 1f), new Color(0.34f, 0.84f, 1.0f, 1f),
            new Color(0.34f, 0.78f, 1.0f, 1f), new Color(0.82f, 0.97f, 1.0f, 1f))),
        PresetDefinition.Fixed(PresetEclipseId, "虚空星蚀", "Void Eclipse", PaletteColorSet.From(
            new Color(0.14f, 0.08f, 0.24f, 0.68f), new Color(0.76f, 0.38f, 1.0f, 0.46f),
            new Color(0.68f, 0.24f, 1.0f, 1f), new Color(1.0f, 0.76f, 0.34f, 1f),
            new Color(0.26f, 0.04f, 0.44f, 1f), new Color(0.92f, 0.44f, 0.96f, 1f),
            new Color(0.66f, 0.28f, 1.0f, 1f), new Color(1.0f, 0.82f, 0.44f, 1f))),
        PresetDefinition.Fixed(PresetBlackRedBlueId, "深渊黑炎", "Abyssal Crimson", PaletteColorSet.From(
            new Color(0.03f, 0.03f, 0.05f, 0.72f), new Color(0.92f, 0.12f, 0.18f, 0.52f),
            new Color(0.96f, 0.14f, 0.20f, 1f), new Color(0.30f, 0.74f, 1.0f, 1f),
            new Color(0.88f, 0.18f, 0.06f, 1f), new Color(0.24f, 0.68f, 1.0f, 1f),
            new Color(0.96f, 0.12f, 0.18f, 1f), new Color(0.38f, 0.80f, 1.0f, 1f)))
    };

    private static readonly Dictionary<int, PresetDefinition> ById = All.ToDictionary(p => p.Id);

    public static bool TryGet(int id, out PresetDefinition preset)
    {
        if (ById.TryGetValue(id, out PresetDefinition? found))
        {
            preset = found;
            return true;
        }

        preset = ById[PresetDefaultId];
        return false;
    }

    public static int ParseId(int id) => TryGet(id, out PresetDefinition preset) ? preset.Id : PresetDefaultId;
    public static bool IsCustom(int id) => TryGet(id, out PresetDefinition preset) && preset.Kind == PresetKind.Custom;
}

internal sealed class BladePaletteSettings
{
    public const float DefaultDynamicRgbSpeed = 0.14f;

    public int PresetId { get; set; } = PalettePresetCatalog.PresetDefaultId;
    public bool DynamicRgbEnabled { get; set; }
    public float DynamicRgbSpeed { get; set; } = DefaultDynamicRgbSpeed;
    public bool RotateTowardsMouseWhileDragging { get; set; } = true;
    public BladeVfxStyle VfxStyle { get; set; } = BladeVfxStyle.AstralRibbon;
    public bool MultiplayerSyncEnabled { get; set; } = true;
    public PaletteColorSet CustomColors { get; } = PalettePresetCatalog.CreateDefaultPreset();
    public PaletteRgbMask RgbMask { get; } = PaletteRgbMask.CreateAllEnabled();

    public bool IsVanillaDefault =>
        PresetId == PalettePresetCatalog.PresetDefaultId && !DynamicRgbEnabled;

    public static BladePaletteSettings CreateDefaults() => new();

    public PaletteColorSet GetActiveColors()
    {
        if (!PalettePresetCatalog.TryGet(PresetId, out PresetDefinition preset))
        {
            return PalettePresetCatalog.CreateDefaultPreset();
        }

        if (preset.Kind == PresetKind.Custom)
        {
            return CustomColors.Clone();
        }

        return preset.Colors?.Clone() ?? PalettePresetCatalog.CreateDefaultPreset();
    }

    public BladePaletteSettings Clone()
    {
        BladePaletteSettings copy = CreateDefaults();
        copy.PresetId = PresetId;
        copy.DynamicRgbEnabled = DynamicRgbEnabled;
        copy.DynamicRgbSpeed = DynamicRgbSpeed;
        copy.RotateTowardsMouseWhileDragging = RotateTowardsMouseWhileDragging;
        copy.VfxStyle = VfxStyle;
        copy.MultiplayerSyncEnabled = MultiplayerSyncEnabled;
        foreach (PaletteColorSlot slot in Enum.GetValues<PaletteColorSlot>())
        {
            copy.CustomColors.Set(slot, CustomColors.Get(slot));
            copy.RgbMask.Set(slot, RgbMask.Get(slot));
        }
        return copy;
    }

    public string EncodeCompact()
    {
        int flags =
            (DynamicRgbEnabled ? 1 : 0) |
            (RotateTowardsMouseWhileDragging ? 2 : 0);
        int speedCenti = Mathf.Clamp(Mathf.RoundToInt(DynamicRgbSpeed * 100f), 1, 100);
        byte mask = RgbMask.ToBitMask();

        string header = $"v2|{PresetId}|{flags}|{speedCenti}|{(int)VfxStyle}|{mask:X2}";
        if (!PalettePresetCatalog.IsCustom(PresetId))
        {
            return header;
        }

        string colorsHex = string.Join(",",
            Enum.GetValues<PaletteColorSlot>().Select(slot => CustomColors.Get(slot).ToHtml(true)));
        return $"{header}|{colorsHex}";
    }

    public static bool TryDecodeCompact(string? payload, out BladePaletteSettings settings)
    {
        settings = CreateDefaults();
        if (string.IsNullOrWhiteSpace(payload))
        {
            return false;
        }

        string[] parts = payload.Split('|');
        if (parts.Length < 6 || !string.Equals(parts[0], "v2", StringComparison.Ordinal))
        {
            return false;
        }

        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int presetId) ||
            !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int flags) ||
            !int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int speedCenti) ||
            !int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int vfxStyleRaw) ||
            !byte.TryParse(parts[5], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte rgbMask))
        {
            return false;
        }

        settings.PresetId = PalettePresetCatalog.ParseId(presetId);
        settings.DynamicRgbEnabled = (flags & 1) != 0;
        settings.RotateTowardsMouseWhileDragging = (flags & 2) != 0;
        settings.DynamicRgbSpeed = Mathf.Clamp(speedCenti / 100f, 0.01f, 1.00f);
        settings.VfxStyle = Enum.IsDefined(typeof(BladeVfxStyle), vfxStyleRaw)
            ? (BladeVfxStyle)vfxStyleRaw
            : BladeVfxStyle.AstralRibbon;
        settings.RgbMask.ApplyBitMask(rgbMask);

        if (parts.Length >= 7 && !string.IsNullOrWhiteSpace(parts[6]))
        {
            string[] hexList = parts[6].Split(',');
            PaletteColorSlot[] slots = Enum.GetValues<PaletteColorSlot>();
            int count = Math.Min(hexList.Length, slots.Length);
            for (int i = 0; i < count; i++)
            {
                if (Color.HtmlIsValid(hexList[i]))
                {
                    settings.CustomColors.Set(slots[i], Color.FromHtml(hexList[i]));
                }
            }
        }

        return true;
    }
}
