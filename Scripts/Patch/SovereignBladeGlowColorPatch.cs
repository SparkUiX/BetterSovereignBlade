using System.Linq;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Vfx;

namespace BetterSovereignBlade.Scripts.Patch;

internal static class SovereignBladeGlowColorState
{
    private static readonly FieldInfo? BladeGlowField = AccessTools.Field(typeof(NSovereignBladeVfx), "_bladeGlow");

    internal static Color? CurrentColor;

    internal static void SetColor(Color color)
    {
        CurrentColor = color;
        ApplyToActiveSwords();
    }

    internal static void ClearColor()
    {
        CurrentColor = null;
    }

    internal static void ApplyToActiveSwords()
    {
        if (CurrentColor == null)
        {
            return;
        }

        NCombatRoom? room = NCombatRoom.Instance;
        if (room?.CreatureNodes == null)
        {
            return;
        }

        foreach (NCreature creature in room.CreatureNodes)
        {
            if (creature == null || !GodotObject.IsInstanceValid(creature))
            {
                continue;
            }

            foreach (NSovereignBladeVfx sword in creature.GetChildren().OfType<NSovereignBladeVfx>())
            {
                if (LocalContext.IsMine(sword.Card))
                {
                    TryApply(sword);
                }
            }
        }
    }

    internal static bool TryApply(NSovereignBladeVfx instance)
    {
        if (CurrentColor == null || BladeGlowField == null || !GodotObject.IsInstanceValid(instance))
        {
            return false;
        }

        if (!LocalContext.IsMine(instance.Card))
        {
            return false;
        }

        if (BladeGlowField.GetValue(instance) is CanvasItem bladeGlow
            && GodotObject.IsInstanceValid(bladeGlow))
        {
            bladeGlow.Modulate = CurrentColor.Value;
            return true;
        }

        return false;
    }
}

[HarmonyPatch(typeof(NSovereignBladeVfx), nameof(NSovereignBladeVfx._Ready))]
internal static class SovereignBladeGlowColorPatch_Ready
{
    private static void Postfix(NSovereignBladeVfx __instance)
    {
        SovereignBladeGlowColorState.TryApply(__instance);
    }
}
