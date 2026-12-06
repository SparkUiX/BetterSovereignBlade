using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Vfx;
using MegaCrit.Sts2.Core.Runs;

namespace BetterSovereignBlade.Scripts.Patch;

internal static class SovereignBladeMath
{
    internal static bool HasSeekingEdge(SovereignBlade? blade)
    {
        if (blade == null) return false;
        return blade.TargetType == TargetType.AllEnemies
            || (blade.Owner?.Creature?.HasPower<SeekingEdgePower>() ?? false);
    }

    internal static NSovereignBladeVfx? TryGetVfxNode(SovereignBlade? blade)
    {
        if (blade?.Owner == null) return null;
        return SovereignBlade.GetVfxNode(blade.Owner, blade);
    }

    internal static float ExpSmoothFactor(float ratePerSecond, float deltaSeconds)
    {
        if (deltaSeconds <= 0f) return 0f;
        return 1f - MathF.Exp(-ratePerSecond * deltaSeconds);
    }

    internal static float MoveTowardAngle(float current, float target, float maxDelta)
    {
        float delta = Mathf.Wrap(target - current, -Mathf.Pi, Mathf.Pi);
        if (MathF.Abs(delta) <= maxDelta)
        {
            return target;
        }

        return current + MathF.Sign(delta) * maxDelta;
    }

    internal static float SmoothAngle(float current, float target, float ratePerSecond, float deltaSeconds)
    {
        float delta = Mathf.Wrap(target - current, -Mathf.Pi, Mathf.Pi);
        return current + delta * ExpSmoothFactor(ratePerSecond, deltaSeconds);
    }

    internal static bool TryComputeEnemyFormation(
        List<Vector2> targetPositionsOut,
        out Vector2 formationCenter,
        out float highestTopY,
        out Rect2 bounds)
    {
        targetPositionsOut.Clear();
        formationCenter = Vector2.Zero;
        highestTopY = 0f;
        bounds = new Rect2();

        NCombatRoom? room = NCombatRoom.Instance;
        if (room?.CreatureNodes == null || !GodotObject.IsInstanceValid(room))
        {
            return false;
        }

        float minX = float.MaxValue;
        float maxX = float.MinValue;
        float minY = float.MaxValue;
        float maxY = float.MinValue;
        float sumX = 0f;
        float sumY = 0f;
        int count = 0;

        foreach (NCreature creature in room.CreatureNodes)
        {
            if (creature == null || !GodotObject.IsInstanceValid(creature)) continue;
            if (!(creature.Entity?.IsEnemy ?? false) || !creature.Entity.IsAlive) continue;

            Vector2 center = creature.VfxSpawnPosition;
            Vector2 top = creature.GetTopOfHitbox();
            targetPositionsOut.Add(center);

            sumX += center.X;
            sumY += center.Y;
            if (center.X < minX) minX = center.X;
            if (center.X > maxX) maxX = center.X;
            if (top.Y < minY) minY = top.Y;
            if (center.Y > maxY) maxY = center.Y;
            count++;
        }

        if (count == 0)
        {
            return false;
        }

        formationCenter = new Vector2(sumX / count, sumY / count);
        highestTopY = minY;
        bounds = new Rect2(
            new Vector2(minX - 110f, minY - 120f),
            new Vector2((maxX - minX) + 220f, (maxY - minY) + 240f));
        return true;
    }

    internal static Vector2 GetViewportSize(CanvasItem node)
    {
        if (GodotObject.IsInstanceValid(node))
        {
            Rect2 rect = node.GetViewportRect();
            if (rect.Size.X > 100f && rect.Size.Y > 100f)
            {
                return rect.Size;
            }
        }

        return new Vector2(1920f, 1080f);
    }
}

/// <summary>
/// Manages local player's card-hold & targeting sword control (both Single-Target and SeekingEdge AOE).
/// Driven cleanly from the single unified _Process coordinator in SovereignBladeDragPatch.
/// </summary>
internal static class SovereignBladeCardHoldController
{
    private const float HoldReleaseDelaySeconds = 0.36f;
    private const float HoverUnhoverGraceSeconds = 0.12f;
    private const float DownAngleRad = Mathf.Pi * 0.5f;

    private static readonly PropertyInfo? CardPlayHolderProperty =
        AccessTools.Property(typeof(NCardPlay), "Holder");

    private static readonly List<Vector2> CachedAoeTargets = new(8);

    private static SovereignBlade? _activeCard;
    private static NSovereignBladeVfx? _activeSword;
    private static NCreature? _hoveredCreature;
    private static bool _isHoldingCard;
    private static bool _isSingleTargeting;
    private static bool _isMultiTargetArmed;
    private static bool _releasePending;
    private static float _releaseCooldown;
    private static float _unhoverGraceCooldown;
    private static bool _unhoverPending;
    private static Vector2 _lastVelocity;

    internal static bool IsControllingSword(NSovereignBladeVfx vfx)
    {
        if (!_isHoldingCard || !GodotObject.IsInstanceValid(vfx))
        {
            return false;
        }

        if (_activeSword == null || !GodotObject.IsInstanceValid(_activeSword))
        {
            TryResolveLocalSwordForCard(_activeCard);
        }

        return ReferenceEquals(_activeSword, vfx);
    }

    internal static void Reset(bool restoreRestingRotation = false)
    {
        NSovereignBladeVfx? previousSword = _activeSword;

        _activeCard = null;
        _activeSword = null;
        _hoveredCreature = null;
        _isHoldingCard = false;
        _isSingleTargeting = false;
        _isMultiTargetArmed = false;
        _releasePending = false;
        _releaseCooldown = 0f;
        _unhoverGraceCooldown = 0f;
        _unhoverPending = false;
        _lastVelocity = Vector2.Zero;

        if (restoreRestingRotation && previousSword != null && GodotObject.IsInstanceValid(previousSword))
        {
            SovereignBladeDragPatch.BeginReturnToOrbit(previousSword);
        }
    }

    internal static void OnSwordAttackStarted(NSovereignBladeVfx vfx)
    {
        if (_isHoldingCard && ReferenceEquals(_activeSword, vfx))
        {
            Reset(restoreRestingRotation: false);
        }
    }

    internal static void CancelImmediately()
    {
        if (!_isHoldingCard) return;
        Reset(restoreRestingRotation: true);
    }

    internal static void OnCardHoldStarted(CardModel? card)
    {
        if (card is SovereignBlade blade && LocalContext.IsMine(blade))
        {
            NSovereignBladeVfx? previousSword = _activeSword;
            _activeCard = blade;
            _isHoldingCard = true;
            _isSingleTargeting = false;
            _isMultiTargetArmed = false;
            _releasePending = false;
            _releaseCooldown = 0f;
            _hoveredCreature = null;
            _unhoverPending = false;
            _unhoverGraceCooldown = 0f;
            TryResolveLocalSwordForCard(blade);

            if (previousSword != null &&
                GodotObject.IsInstanceValid(previousSword) &&
                !ReferenceEquals(previousSword, _activeSword))
            {
                SovereignBladeDragPatch.BeginReturnToOrbit(previousSword);
            }
        }
        else if (_isHoldingCard && card != null)
        {
            Reset(restoreRestingRotation: true);
        }
    }

    internal static void OnSingleTargetingStarted()
    {
        if (!_isHoldingCard || _activeCard == null) return;
        _isSingleTargeting = true;
        _releasePending = false;
        _releaseCooldown = 0f;
        TryResolveLocalSwordForCard(_activeCard);
    }

    internal static void OnCreatureHovered(NCreature? creature)
    {
        if (!_isHoldingCard || creature == null || !GodotObject.IsInstanceValid(creature)) return;
        _hoveredCreature = creature;
        _unhoverPending = false;
        _unhoverGraceCooldown = 0f;
    }

    internal static void OnCreatureUnhovered(NCreature? creature)
    {
        if (!_isHoldingCard) return;
        if (_hoveredCreature == null || ReferenceEquals(_hoveredCreature, creature))
        {
            _unhoverPending = true;
            _unhoverGraceCooldown = HoverUnhoverGraceSeconds;
        }
    }

    internal static void OnMultiTargetVisualsChanged(bool armed)
    {
        if (!_isHoldingCard || !SovereignBladeMath.HasSeekingEdge(_activeCard)) return;
        _isMultiTargetArmed = armed;
        if (armed)
        {
            _releasePending = false;
            _releaseCooldown = 0f;
            TryResolveLocalSwordForCard(_activeCard);
        }
    }

    internal static void BeginReleaseDelay()
    {
        if (!_isHoldingCard) return;
        _isSingleTargeting = false;
        _isMultiTargetArmed = false;
        _hoveredCreature = null;
        _unhoverPending = false;
        _releasePending = true;
        _releaseCooldown = HoldReleaseDelaySeconds;
    }

    internal static bool TryUpdateHoldControl(
        NSovereignBladeVfx vfx,
        Node2D spine,
        float delta,
        out Vector2 velocity,
        out float chargeLevel,
        out bool isAoeAura,
        out IReadOnlyList<Vector2>? aoeTargets)
    {
        velocity = Vector2.Zero;
        chargeLevel = 0f;
        isAoeAura = false;
        aoeTargets = null;

        if (!IsControllingSword(vfx) || !GodotObject.IsInstanceValid(spine))
        {
            return false;
        }

        if (_releasePending && !_isSingleTargeting && !_isMultiTargetArmed)
        {
            _releaseCooldown -= delta;
            if (_releaseCooldown <= 0f)
            {
                Reset(restoreRestingRotation: true);
                return false;
            }
        }

        if (_unhoverPending)
        {
            _unhoverGraceCooldown -= delta;
            if (_unhoverGraceCooldown <= 0f)
            {
                _hoveredCreature = null;
                _unhoverPending = false;
            }
        }

        if (_hoveredCreature != null && (!GodotObject.IsInstanceValid(_hoveredCreature) || !(_hoveredCreature.Entity?.IsAlive ?? false)))
        {
            _hoveredCreature = null;
        }

        Vector2 viewportSize = SovereignBladeMath.GetViewportSize(vfx);
        bool hasSeekingEdge = SovereignBladeMath.HasSeekingEdge(_activeCard);
        float t = (float)(Time.GetTicksMsec() / 1000.0);

        Vector2 desiredPos;
        float desiredRot;

        if (hasSeekingEdge)
        {
            isAoeAura = true;
            bool hasEnemies = SovereignBladeMath.TryComputeEnemyFormation(
                CachedAoeTargets,
                out Vector2 formationCenter,
                out float highestTopY,
                out _);

            if (hasEnemies)
            {
                aoeTargets = CachedAoeTargets;
                float hoverHeight = _isMultiTargetArmed ? 92f : 128f;
                float swayX = _isMultiTargetArmed
                    ? MathF.Sin(t * 9.5f) * 8f
                    : MathF.Sin(t * 2.4f) * 34f;
                float swayY = _isMultiTargetArmed
                    ? MathF.Cos(t * 11.0f) * 5f
                    : MathF.Sin(t * 4.8f) * 11f;

                float targetY = Mathf.Clamp(highestTopY - hoverHeight, viewportSize.Y * 0.13f, viewportSize.Y * 0.45f);
                desiredPos = new Vector2(formationCenter.X + swayX, targetY + swayY);
                desiredRot = DownAngleRad + (_isMultiTargetArmed ? MathF.Sin(t * 14f) * 0.04f : MathF.Sin(t * 2.4f) * 0.18f);
                chargeLevel = _isMultiTargetArmed ? 1.0f : 0.48f;
            }
            else
            {
                desiredPos = new Vector2(viewportSize.X * 0.72f, viewportSize.Y * 0.26f);
                desiredRot = DownAngleRad;
                chargeLevel = 0.35f;
            }
        }
        else
        {
            // Single-target hold: dynamic viewport/enemy-aware anchor + smooth hover aim
            Vector2 anchor = new(viewportSize.X * 0.76f, viewportSize.Y * 0.27f);
            float breathY = MathF.Sin(t * 3.1f) * 8f;

            if (_isSingleTargeting && _hoveredCreature != null)
            {
                Vector2 top = _hoveredCreature.GetTopOfHitbox();
                float lockY = Mathf.Clamp(top.Y - 105f, viewportSize.Y * 0.14f, viewportSize.Y * 0.50f);
                desiredPos = new Vector2(top.X, lockY + breathY * 0.4f);

                Vector2 aimDir = _hoveredCreature.VfxSpawnPosition - spine.GlobalPosition;
                desiredRot = aimDir.LengthSquared() > 1f ? aimDir.Angle() : DownAngleRad;
                chargeLevel = 0.85f;
            }
            else
            {
                desiredPos = anchor + new Vector2(0f, breathY);
                desiredRot = DownAngleRad;
                chargeLevel = _isSingleTargeting ? 0.30f : 0.18f;
            }
        }

        Vector2 prevPos = spine.GlobalPosition;
        float posRate = _releasePending ? 10f : (hasSeekingEdge && _isMultiTargetArmed ? 16f : 13.5f);
        float rotRate = _releasePending ? 12f : 18f;

        spine.GlobalPosition = prevPos.Lerp(desiredPos, SovereignBladeMath.ExpSmoothFactor(posRate, delta));
        spine.GlobalRotation = SovereignBladeMath.SmoothAngle(spine.GlobalRotation, desiredRot, rotRate, delta);

        velocity = delta > 0.0001f ? (spine.GlobalPosition - prevPos) / delta : _lastVelocity;
        _lastVelocity = velocity;
        return true;
    }

    internal static CardModel? TryExtractCardFromCardPlay(object? cardPlay)
    {
        if (cardPlay == null) return null;
        object? holder = CardPlayHolderProperty?.GetValue(cardPlay);
        if (holder is NCardHolder cardHolder && GodotObject.IsInstanceValid(cardHolder))
        {
            return cardHolder.CardModel;
        }
        return null;
    }

    private static void TryResolveLocalSwordForCard(SovereignBlade? card)
    {
        // Fast path: directly ask the SovereignBlade card for its own VFX node!
        if (card != null)
        {
            NSovereignBladeVfx? direct = SovereignBladeMath.TryGetVfxNode(card);
            if (direct != null && GodotObject.IsInstanceValid(direct))
            {
                _activeSword = direct;
                return;
            }
        }

        // Safe fallback: scan ONLY the local player's creature node (never teammates in multiplayer!)
        NCombatRoom? room = NCombatRoom.Instance;
        if (room?.CreatureNodes == null || !GodotObject.IsInstanceValid(room))
        {
            _activeSword = null;
            return;
        }

        foreach (NCreature creature in room.CreatureNodes)
        {
            if (creature == null || !GodotObject.IsInstanceValid(creature)) continue;
            if (!(creature.Entity?.IsPlayer ?? false)) continue;

            foreach (NSovereignBladeVfx vfx in creature.GetChildren().OfType<NSovereignBladeVfx>())
            {
                if (!GodotObject.IsInstanceValid(vfx) || !LocalContext.IsMine(vfx.Card)) continue;
                if (card == null || ReferenceEquals(vfx.Card, card))
                {
                    _activeSword = vfx;
                    return;
                }
            }
        }

        _activeSword = null;
    }
}

[HarmonyPatch(typeof(NCardHolder), "OnMousePressed")]
internal static class SovereignBladeHold_OnMousePressed
{
    private static void Postfix(NCardHolder __instance, InputEvent inputEvent)
    {
        if (inputEvent is not InputEventMouseButton mouse || mouse.ButtonIndex != MouseButton.Left || !mouse.Pressed)
        {
            return;
        }

        if (__instance.CardModel is SovereignBlade blade && LocalContext.IsMine(blade))
        {
            SovereignBladeCardHoldController.OnCardHoldStarted(blade);
        }
    }
}

[HarmonyPatch(typeof(NCardHolder), "OnMouseReleased")]
internal static class SovereignBladeHold_OnMouseReleased
{
    private static void Postfix(InputEvent inputEvent)
    {
        if (inputEvent is not InputEventMouseButton mouse || mouse.ButtonIndex != MouseButton.Left)
        {
            return;
        }

        // Do not cancel hold control if click-to-play card targeting is still active
        if ((NTargetManager.Instance?.IsInSelection ?? false) || (NPlayerHand.Instance?.InCardPlay ?? false))
        {
            return;
        }

        SovereignBladeCardHoldController.BeginReleaseDelay();
    }
}

[HarmonyPatch]
internal static class SovereignBladeHold_MouseCardPlay_Start
{
    private static MethodBase? TargetMethod() => AccessTools.Method("MegaCrit.Sts2.Core.Nodes.Combat.NMouseCardPlay:Start");
    private static void Postfix(object __instance) =>
        SovereignBladeCardHoldController.OnCardHoldStarted(SovereignBladeCardHoldController.TryExtractCardFromCardPlay(__instance));
}

[HarmonyPatch]
internal static class SovereignBladeHold_ControllerCardPlay_Start
{
    private static MethodBase? TargetMethod() => AccessTools.Method("MegaCrit.Sts2.Core.Nodes.Combat.NControllerCardPlay:Start");
    private static void Postfix(object __instance) =>
        SovereignBladeCardHoldController.OnCardHoldStarted(SovereignBladeCardHoldController.TryExtractCardFromCardPlay(__instance));
}

[HarmonyPatch(typeof(NCardPlay), "ShowMultiCreatureTargetingVisuals")]
internal static class SovereignBladeHold_ShowMultiTargeting
{
    private static void Postfix() => SovereignBladeCardHoldController.OnMultiTargetVisualsChanged(armed: true);
}

[HarmonyPatch(typeof(NCardPlay), "HideTargetingVisuals")]
internal static class SovereignBladeHold_HideMultiTargeting
{
    private static void Postfix() => SovereignBladeCardHoldController.OnMultiTargetVisualsChanged(armed: false);
}

[HarmonyPatch(typeof(NCardPlay), "Cleanup")]
internal static class SovereignBladeHold_CardPlayCleanup
{
    private static void Postfix() => SovereignBladeCardHoldController.BeginReleaseDelay();
}

[HarmonyPatch(typeof(NTargetManager), "StartTargeting", new[] { typeof(TargetType), typeof(Vector2), typeof(TargetMode), typeof(Func<bool>), typeof(Func<Node, bool>) })]
internal static class SovereignBladeHold_StartTargeting_Position
{
    private static void Postfix() => SovereignBladeCardHoldController.OnSingleTargetingStarted();
}

[HarmonyPatch(typeof(NTargetManager), "StartTargeting", new[] { typeof(TargetType), typeof(Control), typeof(TargetMode), typeof(Func<bool>), typeof(Func<Node, bool>) })]
internal static class SovereignBladeHold_StartTargeting_Control
{
    private static void Postfix() => SovereignBladeCardHoldController.OnSingleTargetingStarted();
}

[HarmonyPatch(typeof(NTargetManager), "OnCreatureHovered")]
internal static class SovereignBladeHold_OnCreatureHovered
{
    private static void Postfix(NCreature creature) => SovereignBladeCardHoldController.OnCreatureHovered(creature);
}

[HarmonyPatch(typeof(NTargetManager), "OnCreatureUnhovered")]
internal static class SovereignBladeHold_OnCreatureUnhovered
{
    private static void Postfix(NCreature creature) => SovereignBladeCardHoldController.OnCreatureUnhovered(creature);
}

[HarmonyPatch(typeof(NTargetManager), "CancelTargeting")]
internal static class SovereignBladeHold_CancelTargeting
{
    private static void Postfix() => SovereignBladeCardHoldController.CancelImmediately();
}

[HarmonyPatch(typeof(NTargetManager), "FinishTargeting")]
internal static class SovereignBladeHold_FinishTargeting
{
    private static void Postfix() => SovereignBladeCardHoldController.BeginReleaseDelay();
}

[HarmonyPatch(typeof(NCombatRoom), nameof(NCombatRoom._ExitTree))]
internal static class SovereignBladeHold_CombatExitCleanup
{
    private static void Prefix()
    {
        SovereignBladeCardHoldController.Reset();
        SovereignBladeDragPatch.ResetAllRuntimeState();
    }
}

[HarmonyPatch(typeof(RunManager), nameof(RunManager.CleanUp))]
internal static class SovereignBladeHold_RunCleanup
{
    private static void Prefix()
    {
        SovereignBladeCardHoldController.Reset();
        SovereignBladeDragPatch.ResetAllRuntimeState();
    }
}

[HarmonyPatch(typeof(NSovereignBladeVfx), nameof(NSovereignBladeVfx.Attack))]
internal static class SovereignBladeImpactRotationPatch
{
    private const float MatchDistanceSquared = 36f;

    private static void Prefix(NSovereignBladeVfx __instance, Vector2 targetPos)
    {
        NCombatRoom? combatRoom = NCombatRoom.Instance;
        if (combatRoom?.CombatVfxContainer == null || !GodotObject.IsInstanceValid(combatRoom.CombatVfxContainer))
        {
            return;
        }

        Node2D? swordTip = __instance.GetNodeOrNull<Node2D>("SpineSword/SwordBone/ScaleContainer/SpikeCircle");
        if (swordTip == null || !GodotObject.IsInstanceValid(swordTip))
        {
            return;
        }

        Vector2 direction = targetPos - swordTip.GlobalPosition;
        if (direction.LengthSquared() < 0.001f)
        {
            return;
        }

        float rotationDegrees = Mathf.RadToDeg(direction.Angle());

        NBigSlashImpactVfx? impact = combatRoom.CombatVfxContainer
            .GetChildren()
            .OfType<NBigSlashImpactVfx>()
            .Where(vfx => GodotObject.IsInstanceValid(vfx) && vfx.GlobalPosition.DistanceSquaredTo(targetPos) <= MatchDistanceSquared)
            .LastOrDefault();

        if (impact == null)
        {
            return;
        }

        Node2D? corePivot = impact.GetNodeOrNull<Node2D>("impact_core_pivot");
        if (corePivot != null && GodotObject.IsInstanceValid(corePivot))
        {
            corePivot.RotationDegrees = rotationDegrees;
        }
    }
}
