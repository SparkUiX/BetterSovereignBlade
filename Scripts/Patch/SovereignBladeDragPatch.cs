using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using BetterSovereignBlade.Scripts.Multiplayer;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Vfx;
using MegaCrit.Sts2.Core.Runs;

namespace BetterSovereignBlade.Scripts.Patch;

/// <summary>
/// Single unified Harmony _Process coordinator for NSovereignBladeVfx:
/// - Handles remote modded teammates' live blade pose & VFX trails
/// - Delegates card-hold control (Single-Target & SeekingEdge AOE) cleanly without _Process priority conflicts
/// - Drives direct sword dragging (Single-Target & SeekingEdge AOE), spring physics, coasting, and VFX trails
/// </summary>
[HarmonyPatch(typeof(NSovereignBladeVfx), nameof(NSovereignBladeVfx._Process))]
internal static class SovereignBladeDragPatch
{
    private sealed class BladeRuntimeState
    {
        public bool IsDragging;
        public bool IsCoasting;
        public bool IsRestoringRestingRotation;
        public bool OwnsTargetSelection;
        public bool IsAwaitingTargetSelection;
        public bool IsAoeArmed;
        public Vector2 DragVelocity = Vector2.Zero;
        public float AngularVelocity;

        public NCreature? VisualLockTarget;
        public double VisualLockExpiresAtSeconds;
        public double PlayQueueGuardExpiresAtSeconds;
        public double ReleaseTargetCancelAtSeconds;

        public SovereignBladeTrailController? TrailController;
        public readonly List<NCreature> ArmedReticleCreatures = new(8);
        public readonly List<Vector2> CachedAoeTargets = new(8);

        // Resting orientation snapshot (captured once while idle before mod alters rotation)
        public bool HasRestingRotationSnapshot;
        public float RestingGlobalRotation;
        public bool HasModifiedRotation;

        // Remote interpolation tracking
        public bool WasRemoteActive;
        public bool IsRemoteRestoringRotation;
        public Vector2 RemoteVelocity;
        public int LastAppliedRemotePaletteEpoch = -1;

        // Multiplayer orbit layout snapshot (applied once per Path2D, never accumulates)
        public bool HasOrbitSnapshot;
        public Vector2 OriginalOrbitPosition;
        public Vector2 OriginalOrbitScale;
        public bool HasAppliedOrbitPhaseStagger;
        public int AppliedOrbitSlot = -1;
        public int AppliedOrbitBladeIndex = -1;
        public int AppliedPlayerCount = -1;
    }

    private static readonly ConditionalWeakTable<NSovereignBladeVfx, BladeRuntimeState> States = new();
    private static readonly FieldInfo? SpineField = AccessTools.Field(typeof(NSovereignBladeVfx), "_spineNode");
    private static readonly FieldInfo? IsAttackingField = AccessTools.Field(typeof(NSovereignBladeVfx), "_isAttacking");
    private static readonly FieldInfo? IsForgingField = AccessTools.Field(typeof(NSovereignBladeVfx), "_isForging");
    private static readonly FieldInfo? TargetingArrowField = AccessTools.Field(typeof(NTargetManager), "_targetingArrow");
    private static readonly PropertyInfo? HoveredNodeProperty = AccessTools.Property(typeof(NTargetManager), "HoveredNode");

    // Drag & spring physics constants (frame-rate independent)
    private const float DragStartRadius = 86f;
    private const float MouseFollowDeadZone = 68f;
    private const float MouseFollowOffset = 74f;
    private const float MaxMouseFollowDistance = 5000f;
    private const float PositionSpringRate = 13.5f;
    private const float LockSnapSpringRate = 16.0f;
    private const float DeadZoneDampingRate = 10.5f;
    private const float CoastingDampingRate = 5.4f;
    private const float CoastingStopSpeed = 14f;
    private const float MaxCoastSpeed = 3200f;
    private const float VelocityLagSeconds = 0.032f;
    private const float MinimumDeltaSeconds = 0.0001f;
    private const float DragRotationRate = 22f;
    private const float RestingRotationRate = 18f;
    private const float RestingRotationToleranceRad = 0.02f;
    private const float FixedDragBankMaxRad = 0.24f;
    private const double HoverTargetGraceSeconds = 0.35;
    private const double PlayQueueGuardSeconds = 0.16;

    // Global single-blade drag mutex + edge-triggered mouse tracking
    private static NSovereignBladeVfx? _activeDraggedBlade;
    private static ulong _mouseTrackedFrame;
    private static bool _wasLeftMousePressed;
    private static bool _isLeftMousePressedThisFrame;
    private static bool _leftMouseJustPressed;

    private static BladeRuntimeState GetState(NSovereignBladeVfx vfx) => States.GetOrCreateValue(vfx);
    private static double NowSeconds => Time.GetTicksMsec() / 1000.0;
    private static bool RotateTowardsMouseWhileDragging => PaletteSettingsMod.IsDragRotateEnabled();

    internal static void ResetAllRuntimeState()
    {
        if (_activeDraggedBlade != null && GodotObject.IsInstanceValid(_activeDraggedBlade) &&
            States.TryGetValue(_activeDraggedBlade, out BladeRuntimeState? activeState))
        {
            ClearAoeReticles(activeState);
            CancelOwnedTargeting(activeState);
            activeState.IsDragging = false;
            activeState.IsAoeArmed = false;
            activeState.IsCoasting = false;
            activeState.IsRestoringRestingRotation = false;
        }

        _activeDraggedBlade = null;
        _wasLeftMousePressed = false;
        _isLeftMousePressedThisFrame = false;
        _leftMouseJustPressed = false;
    }

    private static void UpdateGlobalMouseEdgeState()
    {
        ulong frame = Engine.GetProcessFrames();
        if (frame == _mouseTrackedFrame)
        {
            return;
        }

        _mouseTrackedFrame = frame;
        bool pressed = Input.IsMouseButtonPressed(MouseButton.Left);
        _leftMouseJustPressed = pressed && !_wasLeftMousePressed;
        _isLeftMousePressedThisFrame = pressed;
        _wasLeftMousePressed = pressed;
    }

    private static bool Prefix(NSovereignBladeVfx __instance, double delta)
    {
        if (!GodotObject.IsInstanceValid(__instance))
        {
            return true;
        }

        SteamCosmeticSync.PollFrame();
        UpdateGlobalMouseEdgeState();

        Node2D? spine = SpineField?.GetValue(__instance) as Node2D;
        if (spine == null || !GodotObject.IsInstanceValid(spine))
        {
            return true;
        }

        float deltaSeconds = Mathf.Clamp((float)delta, 0f, 0.1f);
        BladeRuntimeState state = GetState(__instance);
        state.TrailController ??= new SovereignBladeTrailController();
        EnsureMultiplayerOrbitLayout(__instance, state);
        bool isAttacking = IsAttackingField?.GetValue(__instance) is bool attacking && attacking;
        bool isForging = IsForgingField?.GetValue(__instance) is bool forging && forging;

        if (!state.HasRestingRotationSnapshot && !isAttacking && !isForging && !state.HasModifiedRotation)
        {
            state.RestingGlobalRotation = spine.GlobalRotation;
            state.HasRestingRotationSnapshot = true;
        }

        // Remote player blade: apply synced pose/VFX if that teammate has the mod installed
        if (!LocalContext.IsMine(__instance.Card))
        {
            return ProcessRemoteBlade(__instance, spine, state, isAttacking, isForging, deltaSeconds);
        }

        return ProcessLocalBlade(__instance, spine, state, isAttacking, isForging, deltaSeconds);
    }

    internal static void BeginReturnToOrbit(NSovereignBladeVfx instance, Node2D? spine = null)
    {
        if (!GodotObject.IsInstanceValid(instance))
        {
            return;
        }

        spine ??= SpineField?.GetValue(instance) as Node2D;
        if (spine != null && GodotObject.IsInstanceValid(spine))
        {
            SnapOrbitProgressPublic(instance, spine);
        }

        BladeRuntimeState state = GetState(instance);
        if (!state.IsDragging)
        {
            state.IsRestoringRestingRotation = true;
        }
    }

    private static bool ProcessRemoteBlade(
        NSovereignBladeVfx instance,
        Node2D spine,
        BladeRuntimeState state,
        bool isAttacking,
        bool isForging,
        float deltaSeconds)
    {
        ulong? ownerNetId = instance.Card?.Owner?.NetId;
        int paletteEpoch = SteamCosmeticSync.RemoteSettingsEpoch;
        if (state.LastAppliedRemotePaletteEpoch != paletteEpoch)
        {
            state.LastAppliedRemotePaletteEpoch = paletteEpoch;
            PaletteSettingsMod.ApplyPaletteToVfx(instance);
        }

        BladeVfxStyle style = PaletteSettingsMod.GetVfxStyleForVfx(instance);
        SovereignBladeTrailPalette palette = PaletteSettingsMod.GetRuntimeTrailPalette(instance);

        if (isAttacking || !ownerNetId.HasValue)
        {
            if (state.WasRemoteActive)
            {
                state.WasRemoteActive = false;
                state.IsRemoteRestoringRotation = !isAttacking;
                SnapOrbitProgressPublic(instance, spine);
            }
            if (!isAttacking && !isForging && (state.IsRemoteRestoringRotation || NeedsRestingRotationRestore(spine, state)))
            {
                RestoreRemoteRestingRotation(spine, state, deltaSeconds);
            }
            state.TrailController!.Update(instance, spine, style, palette, emitTrail: isAttacking && style != BladeVfxStyle.Off, state.RemoteVelocity, 0f, false, null, deltaSeconds);
            return true;
        }

        int bladeIndex = ResolveBladeIndex(instance);
        if (!SteamCosmeticSync.TryGetActiveRemotePose(ownerNetId.Value, bladeIndex, out RemoteBladePose pose))
        {
            if (state.WasRemoteActive)
            {
                state.WasRemoteActive = false;
                state.IsRemoteRestoringRotation = true;
                SnapOrbitProgressPublic(instance, spine);
            }

            if (!isForging && (state.IsRemoteRestoringRotation || NeedsRestingRotationRestore(spine, state)))
            {
                RestoreRemoteRestingRotation(spine, state, deltaSeconds);
            }

            state.RemoteVelocity = state.RemoteVelocity.Lerp(Vector2.Zero, SovereignBladeMath.ExpSmoothFactor(10f, deltaSeconds));
            state.TrailController!.Update(instance, spine, style, palette, emitTrail: false, state.RemoteVelocity, 0f, false, null, deltaSeconds);
            return true;
        }

        // If live pose packets arrived before this peer's palette config, trigger a throttled palette re-request
        if (!SteamCosmeticSync.HasRemoteSettings(ownerNetId.Value))
        {
            SteamCosmeticSync.RequestMissingRemotePalette(ownerNetId.Value);
        }

        // Velocity-assisted smooth reconstruction in NetCursorHelper center-origin space
        Vector2 viewportSize = SovereignBladeMath.GetViewportSize(instance);
        float packetAge = Mathf.Clamp((float)(NowSeconds - pose.ReceivedAtSeconds), 0f, 0.065f);
        Vector2 predictedNetPos = pose.NetPosition + pose.NetVelocity * (packetAge * 0.65f);
        Vector2 targetGlobal = NetSpaceToGlobal(predictedNetPos, viewportSize);

        Vector2 prevPos = spine.GlobalPosition;
        float posRate = state.WasRemoteActive ? 22f : 28f;
        spine.GlobalPosition = prevPos.Lerp(targetGlobal, SovereignBladeMath.ExpSmoothFactor(posRate, deltaSeconds));
        spine.GlobalRotation = SovereignBladeMath.SmoothAngle(spine.GlobalRotation, pose.RotationRadians, 24f, deltaSeconds);

        Vector2 measuredVel = deltaSeconds > MinimumDeltaSeconds
            ? (spine.GlobalPosition - prevPos) / deltaSeconds
            : NetVelocityToGlobal(pose.NetVelocity, viewportSize);
        state.RemoteVelocity = state.RemoteVelocity.Lerp(measuredVel.LimitLength(MaxCoastSpeed), SovereignBladeMath.ExpSmoothFactor(18f, deltaSeconds));

        bool isDraggingOrCoasting = (pose.Flags & (BladePoseFlags.Dragging | BladePoseFlags.Coasting)) != 0;
        bool isHoldingFast = (pose.Flags & BladePoseFlags.HoldingCard) != 0 && state.RemoteVelocity.LengthSquared() > 14000f;
        bool emitTrail = style != BladeVfxStyle.Off &&
            ((isDraggingOrCoasting && state.RemoteVelocity.LengthSquared() > 1200f) || isHoldingFast);

        bool isAoe = style != BladeVfxStyle.Off && (pose.Flags & BladePoseFlags.AoeArmed) != 0;
        IReadOnlyList<Vector2>? aoeTargets = null;
        if (isAoe && SovereignBladeMath.TryComputeEnemyFormation(state.CachedAoeTargets, out _, out _, out _))
        {
            aoeTargets = state.CachedAoeTargets;
        }

        state.WasRemoteActive = true;
        state.IsRemoteRestoringRotation = false;
        state.HasModifiedRotation = true;
        state.TrailController!.Update(instance, spine, style, palette, emitTrail, state.RemoteVelocity, pose.ChargeLevel, isAoe, aoeTargets, deltaSeconds);
        return false;
    }

    private static bool ProcessLocalBlade(
        NSovereignBladeVfx instance,
        Node2D spine,
        BladeRuntimeState state,
        bool isAttacking,
        bool isForging,
        float deltaSeconds)
    {
        BladeVfxStyle style = PaletteSettingsMod.GetLocalVfxStyle();
        SovereignBladeTrailPalette palette = PaletteSettingsMod.GetRuntimeTrailPalette(instance);
        Vector2 viewportSize = SovereignBladeMath.GetViewportSize(instance);

        // Always keep attack trail flowing during vanilla Attack() tween without interfering with animation
        if (isAttacking)
        {
            ClearAoeReticles(state);
            state.IsRestoringRestingRotation = false;
            SovereignBladeCardHoldController.OnSwordAttackStarted(instance);
            state.TrailController!.Update(instance, spine, style, palette, emitTrail: true, state.DragVelocity, 0f, false, null, deltaSeconds);
            PublishPose(instance, spine, BladePoseFlags.None, Vector2.Zero, 0f, viewportSize);
            return true;
        }

        // Priority 1: Card-Hold control (picking up Sovereign Blade card from hand — Single-Target or SeekingEdge AOE)
        if (!state.IsDragging && SovereignBladeCardHoldController.IsControllingSword(instance))
        {
            state.IsCoasting = false;
            state.IsRestoringRestingRotation = false;
            ClearAoeReticles(state);

            if (SovereignBladeCardHoldController.TryUpdateHoldControl(
                    instance, spine, deltaSeconds,
                    out Vector2 holdVel, out float holdCharge, out bool holdAoe, out IReadOnlyList<Vector2>? holdTargets))
            {
                state.HasModifiedRotation = true;
                bool emitHoldTrail = holdVel.LengthSquared() > 14000f;
                state.TrailController!.Update(instance, spine, style, palette, emitHoldTrail, holdVel, holdCharge, holdAoe, holdTargets, deltaSeconds);
                BladePoseFlags flags = BladePoseFlags.Active | BladePoseFlags.HoldingCard | (holdAoe ? BladePoseFlags.AoeArmed : BladePoseFlags.None);
                PublishPose(instance, spine, flags, holdVel, holdCharge, viewportSize);
                return false;
            }

            if (state.HasModifiedRotation)
            {
                state.IsRestoringRestingRotation = true;
            }
        }

        // Priority 2: Direct Sword Drag (Single-Target AND SeekingEdge AOE!)
        SovereignBlade? bladeCard = instance.Card as SovereignBlade;
        bool isSeekingEdge = SovereignBladeMath.HasSeekingEdge(bladeCard);
        Vector2 mouseGlobal = instance.GetGlobalMousePosition();
        float distanceToMouse = spine.GlobalPosition.DistanceTo(mouseGlobal);
        bool canPlay = CanPlayBladeCard(bladeCard, state);

        TryBeginDrag(instance, spine, state, distanceToMouse);

        if (state.IsDragging && _isLeftMousePressedThisFrame)
        {
            if (isSeekingEdge)
            {
                UpdateSeekingEdgeDirectDrag(instance, spine, bladeCard, state, canPlay, mouseGlobal, viewportSize, deltaSeconds, style, palette);
            }
            else
            {
                UpdateSingleTargetDirectDrag(instance, spine, bladeCard, state, canPlay, mouseGlobal, viewportSize, deltaSeconds, style, palette);
            }
            return false;
        }

        if (state.IsDragging && !_isLeftMousePressedThisFrame)
        {
            HandleDragRelease(instance, bladeCard, state, isSeekingEdge, canPlay);
            state.TrailController!.Update(instance, spine, style, palette, emitTrail: false, state.DragVelocity, 0f, false, null, deltaSeconds);
            return false;
        }

        // Safety net: if a single-target selection was left dangling after release without NTargetManager finishing, cancel it cleanly
        if (state.OwnsTargetSelection && state.ReleaseTargetCancelAtSeconds > 0 && NowSeconds >= state.ReleaseTargetCancelAtSeconds)
        {
            CancelOwnedTargeting(state);
            ClearVisualLock(state);
            BeginCoasting(state);
        }

        if (state.IsAwaitingTargetSelection)
        {
            TryMoveToVisualLock(instance, spine, state, deltaSeconds, viewportSize);
            state.TrailController!.Update(instance, spine, style, palette, emitTrail: false, state.DragVelocity, 0.8f, false, null, deltaSeconds);
            return false;
        }

        if (HasVisualLock(state) && TryMoveToVisualLock(instance, spine, state, deltaSeconds, viewportSize))
        {
            state.TrailController!.Update(instance, spine, style, palette, emitTrail: false, state.DragVelocity, 0.55f, false, null, deltaSeconds);
            return false;
        }

        if (state.IsCoasting)
        {
            UpdateCoasting(instance, spine, state, deltaSeconds);
            bool coastTrail = state.DragVelocity.LengthSquared() > 25000f;
            state.TrailController!.Update(instance, spine, style, palette, emitTrail: coastTrail, state.DragVelocity, 0f, false, null, deltaSeconds);
            PublishPose(instance, spine, BladePoseFlags.Active | BladePoseFlags.Coasting, state.DragVelocity, 0f, viewportSize);
            return false;
        }

        if (!isForging && (state.IsRestoringRestingRotation || NeedsRestingRotationRestore(spine, state)))
        {
            RestoreRestingRotation(spine, state, deltaSeconds);
            state.TrailController!.Update(instance, spine, style, palette, emitTrail: false, Vector2.Zero, 0f, false, null, deltaSeconds);
            PublishPose(instance, spine, BladePoseFlags.None, Vector2.Zero, 0f, viewportSize);
            return true;
        }

        state.TrailController!.Update(instance, spine, style, palette, emitTrail: false, Vector2.Zero, 0f, false, null, deltaSeconds);
        PublishPose(instance, spine, BladePoseFlags.None, Vector2.Zero, 0f, viewportSize);
        return true;
    }

    private static void TryBeginDrag(
        NSovereignBladeVfx instance,
        Node2D spine,
        BladeRuntimeState state,
        float distanceToMouse)
    {
        if (state.IsDragging || !_leftMouseJustPressed || distanceToMouse >= DragStartRadius)
        {
            return;
        }

        if (_activeDraggedBlade != null && GodotObject.IsInstanceValid(_activeDraggedBlade) && !ReferenceEquals(_activeDraggedBlade, instance))
        {
            return;
        }

        if (!CanUseDirectSwordDrag(instance.Card as SovereignBlade))
        {
            return;
        }

        _activeDraggedBlade = instance;
        state.IsDragging = true;
        state.IsCoasting = false;
        state.IsRestoringRestingRotation = false;
        state.HasModifiedRotation = true;
        state.IsAoeArmed = false;
        state.DragVelocity = Vector2.Zero;
        state.AngularVelocity = 0f;
        state.ReleaseTargetCancelAtSeconds = 0.0;
        SovereignBladeCardHoldController.Reset(restoreRestingRotation: false);
    }

    private static void UpdateSingleTargetDirectDrag(
        NSovereignBladeVfx instance,
        Node2D spine,
        SovereignBlade? bladeCard,
        BladeRuntimeState state,
        bool canPlay,
        Vector2 mouseGlobal,
        Vector2 viewportSize,
        float deltaSeconds,
        BladeVfxStyle style,
        SovereignBladeTrailPalette palette)
    {
        UpdateSingleSwordTargeting(spine, bladeCard, state, canPlay);
        UpdateVisualLockFromHover(state);

        float chargeLevel = 0f;
        if (canPlay && TryMoveToVisualLock(instance, spine, state, deltaSeconds, viewportSize))
        {
            chargeLevel = 0.88f;
        }
        else
        {
            FollowMouseWithSpring(spine, mouseGlobal, state, deltaSeconds);
        }

        state.TrailController!.Update(instance, spine, style, palette, emitTrail: true, state.DragVelocity, chargeLevel, false, null, deltaSeconds);
        PublishPose(instance, spine, BladePoseFlags.Active | BladePoseFlags.Dragging, state.DragVelocity, chargeLevel, viewportSize);
    }

    private static void UpdateSeekingEdgeDirectDrag(
        NSovereignBladeVfx instance,
        Node2D spine,
        SovereignBlade? bladeCard,
        BladeRuntimeState state,
        bool canPlay,
        Vector2 mouseGlobal,
        Vector2 viewportSize,
        float deltaSeconds,
        BladeVfxStyle style,
        SovereignBladeTrailPalette palette)
    {
        CancelOwnedTargeting(state);

        bool hasFormation = SovereignBladeMath.TryComputeEnemyFormation(
            state.CachedAoeTargets,
            out Vector2 formationCenter,
            out float highestTopY,
            out Rect2 formationBounds);

        bool inArmedZone = canPlay && hasFormation &&
            (mouseGlobal.X >= viewportSize.X * 0.42f || formationBounds.HasPoint(mouseGlobal));

        state.IsAoeArmed = inArmedZone;
        if (inArmedZone)
        {
            ShowAoeReticles(state);
            float t = (float)(Time.GetTicksMsec() / 1000.0);
            float zenithY = Mathf.Clamp(highestTopY - 98f, viewportSize.Y * 0.13f, viewportSize.Y * 0.44f);
            Vector2 zenith = new(formationCenter.X + MathF.Sin(t * 9.5f) * 9f, zenithY + MathF.Cos(t * 11f) * 6f);
            // Magnetic command pull toward zenith above all enemies while subtly following cursor intent
            Vector2 blendedTarget = zenith.Lerp(new Vector2(mouseGlobal.X, zenithY), 0.22f);

            Vector2 prevPos = spine.GlobalPosition;
            spine.GlobalPosition = prevPos.Lerp(blendedTarget, SovereignBladeMath.ExpSmoothFactor(LockSnapSpringRate, deltaSeconds));
            state.DragVelocity = (spine.GlobalPosition - prevPos) / MathF.Max(deltaSeconds, MinimumDeltaSeconds);
            spine.GlobalRotation = SovereignBladeMath.SmoothAngle(spine.GlobalRotation, Mathf.Pi * 0.5f, DragRotationRate, deltaSeconds);

            state.TrailController!.Update(instance, spine, style, palette, emitTrail: true, state.DragVelocity, 1.0f, true, state.CachedAoeTargets, deltaSeconds);
            PublishPose(instance, spine, BladePoseFlags.Active | BladePoseFlags.Dragging | BladePoseFlags.AoeArmed, state.DragVelocity, 1.0f, viewportSize);
        }
        else
        {
            ClearAoeReticles(state);
            FollowMouseWithSpring(spine, mouseGlobal, state, deltaSeconds);
            float warmCharge = canPlay && hasFormation ? 0.25f : 0f;
            state.TrailController!.Update(instance, spine, style, palette, emitTrail: true, state.DragVelocity, warmCharge, warmCharge > 0f, null, deltaSeconds);
            PublishPose(instance, spine, BladePoseFlags.Active | BladePoseFlags.Dragging, state.DragVelocity, warmCharge, viewportSize);
        }
    }

    private static void HandleDragRelease(
        NSovereignBladeVfx instance,
        SovereignBlade? bladeCard,
        BladeRuntimeState state,
        bool isSeekingEdge,
        bool canPlay)
    {
        state.IsDragging = false;
        if (ReferenceEquals(_activeDraggedBlade, instance))
        {
            _activeDraggedBlade = null;
        }
        state.TrailController?.StopEmission();

        if (isSeekingEdge)
        {
            bool wasArmed = state.IsAoeArmed;
            state.IsAoeArmed = false;
            ClearAoeReticles(state);

            if (wasArmed && canPlay)
            {
                SovereignBlade? playable = ResolvePlayableBladeCard(bladeCard, requireSeekingEdge: true);
                if (playable != null && PlayCardLikeManual(playable, target: null))
                {
                    state.PlayQueueGuardExpiresAtSeconds = NowSeconds + PlayQueueGuardSeconds;
                    state.DragVelocity = Vector2.Zero;
                    return;
                }
            }

            BeginCoasting(state);
            return;
        }

        if (!canPlay || !state.OwnsTargetSelection)
        {
            CancelOwnedTargeting(state);
            ClearVisualLock(state);
            BeginCoasting(state);
            return;
        }

        // Give NTargetManager a short 0.08s window to complete selection; if released on empty space, cancel cleanly
        state.ReleaseTargetCancelAtSeconds = NowSeconds + 0.08;
    }

    private static void UpdateSingleSwordTargeting(
        Node2D spine,
        SovereignBlade? bladeCard,
        BladeRuntimeState state,
        bool canPlay)
    {
        NTargetManager? manager = NTargetManager.Instance;
        if (manager == null || !GodotObject.IsInstanceValid(manager))
        {
            state.OwnsTargetSelection = false;
            state.IsAwaitingTargetSelection = false;
            return;
        }

        NPlayerHand? hand = NPlayerHand.Instance;
        bool canUseHand = hand != null &&
            GodotObject.IsInstanceValid(hand) &&
            hand.CurrentMode == NPlayerHand.Mode.Play &&
            !hand.InCardPlay &&
            ResolvePlayableBladeCard(bladeCard, requireSeekingEdge: false) != null;

        bool shouldOwnTargeting = canPlay && state.IsDragging && _isLeftMousePressedThisFrame && canUseHand;

        if (shouldOwnTargeting)
        {
            if (!state.OwnsTargetSelection && !manager.IsInSelection)
            {
                manager.StartTargeting(TargetType.AnyEnemy, spine.GlobalPosition, TargetMode.ReleaseMouseToTarget, null, null);
                (TargetingArrowField?.GetValue(manager) as NTargetingArrow)?.StopDrawing();

                state.OwnsTargetSelection = true;
                state.IsAwaitingTargetSelection = true;
                state.ReleaseTargetCancelAtSeconds = 0.0;
                TaskHelper.RunSafely(WaitForSelectionResult(bladeCard, state));
            }
        }
        else if (state.OwnsTargetSelection)
        {
            // Fixed: previously dead branch (!IsAwaitingTargetSelection) now properly cancels stale targeting
            CancelOwnedTargeting(state);
            ClearVisualLock(state);
        }
    }

    private static async Task WaitForSelectionResult(SovereignBlade? draggedBlade, BladeRuntimeState state)
    {
        NTargetManager? manager = NTargetManager.Instance;
        if (manager == null || !GodotObject.IsInstanceValid(manager))
        {
            state.OwnsTargetSelection = false;
            state.IsAwaitingTargetSelection = false;
            return;
        }

        Node? node = await manager.SelectionFinished();

        state.OwnsTargetSelection = false;
        state.IsAwaitingTargetSelection = false;
        state.ReleaseTargetCancelAtSeconds = 0.0;

        if (node is NCreature creature && GodotObject.IsInstanceValid(creature) && (creature.Entity?.IsAlive ?? false))
        {
            state.VisualLockTarget = creature;
            state.VisualLockExpiresAtSeconds = NowSeconds + HoverTargetGraceSeconds;

            SovereignBlade? toPlay = ResolvePlayableBladeCard(draggedBlade, requireSeekingEdge: false);
            if (PlayCardLikeManual(toPlay, creature.Entity))
            {
                state.PlayQueueGuardExpiresAtSeconds = NowSeconds + PlayQueueGuardSeconds;
                return;
            }
        }

        ClearVisualLock(state);
        BeginCoasting(state);
    }

    private static void FollowMouseWithSpring(
        Node2D spine,
        Vector2 mouseGlobal,
        BladeRuntimeState state,
        float deltaSeconds)
    {
        float dist = spine.GlobalPosition.DistanceTo(mouseGlobal);
        Vector2 prevPos = spine.GlobalPosition;

        if (dist > MouseFollowDeadZone && dist < MaxMouseFollowDistance)
        {
            Vector2 dir = (mouseGlobal - prevPos) / dist;
            float dynamicOffset = MouseFollowOffset + MathF.Min(state.DragVelocity.Length(), MaxCoastSpeed) * VelocityLagSeconds;
            Vector2 targetPos = mouseGlobal - dir * dynamicOffset;

            float smooth = SovereignBladeMath.ExpSmoothFactor(PositionSpringRate, deltaSeconds);
            spine.GlobalPosition = prevPos.Lerp(targetPos, smooth);

            Vector2 rawVel = (spine.GlobalPosition - prevPos) / MathF.Max(deltaSeconds, MinimumDeltaSeconds);
            float velBlend = SovereignBladeMath.ExpSmoothFactor(24f, deltaSeconds);
            state.DragVelocity = state.DragVelocity.Lerp(rawVel.LimitLength(MaxCoastSpeed), velBlend);
        }
        else if (dist <= MouseFollowDeadZone)
        {
            float damp = MathF.Exp(-DeadZoneDampingRate * deltaSeconds);
            state.DragVelocity *= damp;
            spine.GlobalPosition += state.DragVelocity * deltaSeconds;
        }

        float prevRot = spine.GlobalRotation;
        float desiredAngle;
        if (RotateTowardsMouseWhileDragging)
        {
            desiredAngle = (mouseGlobal - spine.GlobalPosition).LengthSquared() > 9f
                ? (mouseGlobal - spine.GlobalPosition).Angle()
                : prevRot;
        }
        else
        {
            // Fixed horizontal posture + subtle velocity-driven banking tilt for weighty feel
            desiredAngle = Mathf.Clamp(state.DragVelocity.X / 2400f, -FixedDragBankMaxRad, FixedDragBankMaxRad);
        }

        spine.GlobalRotation = SovereignBladeMath.SmoothAngle(prevRot, desiredAngle, DragRotationRate, deltaSeconds);
        float angleDelta = Mathf.Wrap(spine.GlobalRotation - prevRot, -Mathf.Pi, Mathf.Pi);
        state.AngularVelocity = deltaSeconds > MinimumDeltaSeconds ? angleDelta / deltaSeconds : 0f;
    }

    private static void BeginCoasting(BladeRuntimeState state)
    {
        state.DragVelocity = state.DragVelocity.LimitLength(MaxCoastSpeed);
        state.IsCoasting = true;
        state.IsRestoringRestingRotation = false;
    }

    private static void UpdateCoasting(
        NSovereignBladeVfx instance,
        Node2D spine,
        BladeRuntimeState state,
        float deltaSeconds)
    {
        spine.GlobalPosition += state.DragVelocity * deltaSeconds;
        float dragFactor = MathF.Exp(-CoastingDampingRate * deltaSeconds);
        state.DragVelocity *= dragFactor;

        // Subtle angular carry-through damping while coasting
        spine.GlobalRotation += state.AngularVelocity * 0.25f * deltaSeconds;
        state.AngularVelocity *= MathF.Exp(-9f * deltaSeconds);

        if (state.DragVelocity.Length() < CoastingStopSpeed)
        {
            state.DragVelocity = Vector2.Zero;
            state.AngularVelocity = 0f;
            state.IsCoasting = false;
            state.IsRestoringRestingRotation = true;
            SnapOrbitProgressPublic(instance, spine);
        }
    }

    private static bool NeedsRestingRotationRestore(Node2D spine, BladeRuntimeState state)
    {
        if (!state.HasModifiedRotation)
        {
            return false;
        }

        float target = state.HasRestingRotationSnapshot ? state.RestingGlobalRotation : 0f;
        return MathF.Abs(Mathf.Wrap(target - spine.GlobalRotation, -Mathf.Pi, Mathf.Pi)) > RestingRotationToleranceRad;
    }

    private static void RestoreRestingRotation(Node2D spine, BladeRuntimeState state, float deltaSeconds)
    {
        float target = state.HasRestingRotationSnapshot ? state.RestingGlobalRotation : 0f;
        spine.GlobalRotation = SovereignBladeMath.SmoothAngle(spine.GlobalRotation, target, RestingRotationRate, deltaSeconds);
        float remaining = Mathf.Wrap(target - spine.GlobalRotation, -Mathf.Pi, Mathf.Pi);
        if (MathF.Abs(remaining) <= RestingRotationToleranceRad)
        {
            spine.GlobalRotation = target;
            state.IsRestoringRestingRotation = false;
            state.HasModifiedRotation = false;
        }
    }

    private static void RestoreRemoteRestingRotation(Node2D spine, BladeRuntimeState state, float deltaSeconds)
    {
        float target = state.HasRestingRotationSnapshot ? state.RestingGlobalRotation : 0f;
        spine.GlobalRotation = SovereignBladeMath.SmoothAngle(spine.GlobalRotation, target, RestingRotationRate, deltaSeconds);
        float remaining = Mathf.Wrap(target - spine.GlobalRotation, -Mathf.Pi, Mathf.Pi);
        if (MathF.Abs(remaining) <= RestingRotationToleranceRad)
        {
            spine.GlobalRotation = target;
            state.IsRemoteRestoringRotation = false;
            state.HasModifiedRotation = false;
        }
    }

    private static bool TryMoveToVisualLock(
        NSovereignBladeVfx instance,
        Node2D spine,
        BladeRuntimeState state,
        float deltaSeconds,
        Vector2 viewportSize)
    {
        if (!HasVisualLock(state))
        {
            return false;
        }

        NCreature creature = state.VisualLockTarget!;
        Vector2 top = creature.GetTopOfHitbox();
        float lockY = Mathf.Clamp(top.Y - 96f, viewportSize.Y * 0.14f, viewportSize.Y * 0.52f);
        Vector2 targetPos = new(top.X, lockY);

        Vector2 prevPos = spine.GlobalPosition;
        spine.GlobalPosition = prevPos.Lerp(targetPos, SovereignBladeMath.ExpSmoothFactor(LockSnapSpringRate, deltaSeconds));
        state.DragVelocity = (spine.GlobalPosition - prevPos) / MathF.Max(deltaSeconds, MinimumDeltaSeconds);
        spine.GlobalRotation = SovereignBladeMath.SmoothAngle(spine.GlobalRotation, Mathf.Pi * 0.5f, DragRotationRate, deltaSeconds);
        return true;
    }

    private static bool CanUseDirectSwordDrag(SovereignBlade? card)
    {
        if (card == null || !LocalContext.IsMine(card)) return false;
        NPlayerHand? hand = NPlayerHand.Instance;
        if (hand == null || !GodotObject.IsInstanceValid(hand) || hand.InCardPlay) return false;
        if (NTargetManager.Instance?.IsInSelection ?? false) return false;
        return true;
    }

    private static bool CanPlayBladeCard(SovereignBlade? card, BladeRuntimeState state)
    {
        if (card == null || !LocalContext.IsMine(card)) return false;
        if (NowSeconds < state.PlayQueueGuardExpiresAtSeconds) return false;
        if (NPlayerHand.Instance?.InCardPlay ?? false) return false;
        return card.Pile?.Type == PileType.Hand && card.CanPlay();
    }

    private static SovereignBlade? ResolvePlayableBladeCard(SovereignBlade? preferredBlade, bool requireSeekingEdge)
    {
        // Always prioritize the exact blade the player grabbed!
        if (preferredBlade != null &&
            LocalContext.IsMine(preferredBlade) &&
            preferredBlade.Pile?.Type == PileType.Hand &&
            SovereignBladeMath.HasSeekingEdge(preferredBlade) == requireSeekingEdge &&
            preferredBlade.CanPlay())
        {
            return preferredBlade;
        }

        NPlayerHand? hand = NPlayerHand.Instance;
        if (hand == null || !GodotObject.IsInstanceValid(hand)) return null;

        foreach (NHandCardHolder holder in hand.ActiveHolders)
        {
            if (holder != null && GodotObject.IsInstanceValid(holder) &&
                holder.CardModel is SovereignBlade blade &&
                LocalContext.IsMine(blade) &&
                blade.Pile?.Type == PileType.Hand &&
                SovereignBladeMath.HasSeekingEdge(blade) == requireSeekingEdge &&
                blade.CanPlay())
            {
                return blade;
            }
        }
        return null;
    }

    private static bool PlayCardLikeManual(CardModel? card, Creature? target)
    {
        return card != null &&
            LocalContext.IsMine(card) &&
            card.Pile?.Type == PileType.Hand &&
            card.CanPlayTargeting(target) &&
            card.TryManualPlay(target);
    }

    private static void ShowAoeReticles(BladeRuntimeState state)
    {
        NCombatRoom? room = NCombatRoom.Instance;
        if (room?.CreatureNodes == null || !GodotObject.IsInstanceValid(room)) return;

        // Clean any dead/stale reticles first
        for (int i = state.ArmedReticleCreatures.Count - 1; i >= 0; i--)
        {
            NCreature c = state.ArmedReticleCreatures[i];
            if (!GodotObject.IsInstanceValid(c) || !(c.Entity?.IsAlive ?? false))
            {
                if (GodotObject.IsInstanceValid(c)) c.HideMultiselectReticle();
                state.ArmedReticleCreatures.RemoveAt(i);
            }
        }

        foreach (NCreature creature in room.CreatureNodes)
        {
            if (creature == null || !GodotObject.IsInstanceValid(creature)) continue;
            if (!(creature.Entity?.IsEnemy ?? false) || !creature.Entity.IsAlive) continue;
            if (!state.ArmedReticleCreatures.Contains(creature))
            {
                creature.ShowMultiselectReticle();
                state.ArmedReticleCreatures.Add(creature);
            }
        }
    }

    private static void ClearAoeReticles(BladeRuntimeState state)
    {
        if (state.ArmedReticleCreatures.Count == 0) return;
        for (int i = 0; i < state.ArmedReticleCreatures.Count; i++)
        {
            NCreature c = state.ArmedReticleCreatures[i];
            if (GodotObject.IsInstanceValid(c))
            {
                c.HideMultiselectReticle();
            }
        }
        state.ArmedReticleCreatures.Clear();
    }

    private static void CancelOwnedTargeting(BladeRuntimeState state)
    {
        if (!state.OwnsTargetSelection) return;

        NTargetManager? manager = NTargetManager.Instance;
        if (manager != null && GodotObject.IsInstanceValid(manager) && manager.IsInSelection)
        {
            manager.CancelTargeting();
        }

        state.OwnsTargetSelection = false;
        state.IsAwaitingTargetSelection = false;
        state.ReleaseTargetCancelAtSeconds = 0.0;
    }

    private static void UpdateVisualLockFromHover(BladeRuntimeState state)
    {
        NCreature? hovered = GetRealHoveredCreature(state);
        if (hovered != null && GodotObject.IsInstanceValid(hovered) && (hovered.Entity?.IsAlive ?? false))
        {
            state.VisualLockTarget = hovered;
            state.VisualLockExpiresAtSeconds = NowSeconds + HoverTargetGraceSeconds;
            return;
        }

        if (!HasVisualLock(state))
        {
            ClearVisualLock(state);
        }
    }

    private static NCreature? GetRealHoveredCreature(BladeRuntimeState state)
    {
        if (!state.OwnsTargetSelection) return null;
        NTargetManager? manager = NTargetManager.Instance;
        if (manager == null || !GodotObject.IsInstanceValid(manager) || !manager.IsInSelection) return null;
        return HoveredNodeProperty?.GetValue(manager) as NCreature;
    }

    private static bool HasVisualLock(BladeRuntimeState state)
    {
        if (state.VisualLockTarget == null) return false;
        if (!GodotObject.IsInstanceValid(state.VisualLockTarget) || !(state.VisualLockTarget.Entity?.IsAlive ?? false))
        {
            state.VisualLockTarget = null;
            return false;
        }
        return NowSeconds <= state.VisualLockExpiresAtSeconds;
    }

    private static void ClearVisualLock(BladeRuntimeState state)
    {
        state.VisualLockTarget = null;
        state.VisualLockExpiresAtSeconds = 0.0;
    }

    internal static void SnapOrbitProgressPublic(NSovereignBladeVfx instance, Node2D spine)
    {
        if (!GodotObject.IsInstanceValid(instance) || !GodotObject.IsInstanceValid(spine)) return;

        Path2D? orbitPath = instance.GetNodeOrNull<Path2D>("%Path");
        if (orbitPath == null || !GodotObject.IsInstanceValid(orbitPath) || orbitPath.Curve == null) return;

        Curve2D curve = orbitPath.Curve;
        Vector2 localPos = orbitPath.ToLocal(spine.GlobalPosition);
        float closestOffset = curve.GetClosestOffset(localPos);
        float bakedLength = curve.GetBakedLength();
        if (bakedLength > 0f)
        {
            instance.OrbitProgress = closestOffset / bakedLength;
        }
    }

    private static int ResolveBladeIndex(NSovereignBladeVfx instance)
    {
        Node? parent = instance.GetParent();
        if (parent == null || !GodotObject.IsInstanceValid(parent)) return 0;

        int idx = 0;
        foreach (Node child in parent.GetChildren())
        {
            if (child is NSovereignBladeVfx vfx)
            {
                if (ReferenceEquals(vfx, instance)) return idx;
                idx++;
            }
        }
        return 0;
    }

    private static Vector2 GlobalToNetSpace(Vector2 globalPos, Vector2 viewportSize)
    {
        Vector2 half = viewportSize * 0.5f;
        Vector2 basis = new(viewportSize.Y * (16f / 9f) * 0.5f, viewportSize.Y * 0.5f);
        return new Vector2(
            (globalPos.X - half.X) / MathF.Max(basis.X, 1f),
            (globalPos.Y - half.Y) / MathF.Max(basis.Y, 1f));
    }

    private static Vector2 NetSpaceToGlobal(Vector2 netPos, Vector2 viewportSize)
    {
        Vector2 half = viewportSize * 0.5f;
        Vector2 basis = new(viewportSize.Y * (16f / 9f) * 0.5f, viewportSize.Y * 0.5f);
        return new Vector2(
            half.X + netPos.X * basis.X,
            half.Y + netPos.Y * basis.Y);
    }

    private static Vector2 GlobalVelocityToNet(Vector2 vel, Vector2 viewportSize)
    {
        Vector2 basis = new(viewportSize.Y * (16f / 9f) * 0.5f, viewportSize.Y * 0.5f);
        return new Vector2(
            vel.X / MathF.Max(basis.X, 1f),
            vel.Y / MathF.Max(basis.Y, 1f));
    }

    private static Vector2 NetVelocityToGlobal(Vector2 netVel, Vector2 viewportSize)
    {
        Vector2 basis = new(viewportSize.Y * (16f / 9f) * 0.5f, viewportSize.Y * 0.5f);
        return new Vector2(netVel.X * basis.X, netVel.Y * basis.Y);
    }

    private static void EnsureMultiplayerOrbitLayout(NSovereignBladeVfx instance, BladeRuntimeState state)
    {
        Path2D? orbitPath = instance.GetNodeOrNull<Path2D>("%Path");
        if (orbitPath == null || !GodotObject.IsInstanceValid(orbitPath))
        {
            return;
        }

        if (!state.HasOrbitSnapshot)
        {
            state.OriginalOrbitPosition = orbitPath.Position;
            state.OriginalOrbitScale = orbitPath.Scale;
            state.HasOrbitSnapshot = true;
        }

        int bladeIndex = ResolveBladeIndex(instance);
        (int allySlot, int playerCount) = ResolveAllySlotAndPlayerCount(instance);

        if (state.AppliedOrbitSlot == allySlot &&
            state.AppliedOrbitBladeIndex == bladeIndex &&
            state.AppliedPlayerCount == playerCount)
        {
            return;
        }

        state.AppliedOrbitSlot = allySlot;
        state.AppliedOrbitBladeIndex = bladeIndex;
        state.AppliedPlayerCount = playerCount;

        Vector2 offset = Vector2.Zero;
        float scaleFactor = 1f;

        if (playerCount > 1 && allySlot > 0)
        {
            // Offset teammates' idle orbits by their multiplayer display slot so adjacent Regents' blades don't collide
            (offset, scaleFactor) = allySlot switch
            {
                1 => (new Vector2(-46f, -62f), 0.90f),
                2 => (new Vector2(28f, -88f), 0.86f),
                _ => (new Vector2(-58f, -108f), 0.84f)
            };
        }

        if (bladeIndex > 0)
        {
            offset += new Vector2((bladeIndex % 2 == 1 ? -18f : 18f), -24f * bladeIndex);
        }

        orbitPath.Position = state.OriginalOrbitPosition + offset;
        orbitPath.Scale = state.OriginalOrbitScale * scaleFactor;

        if (!state.HasAppliedOrbitPhaseStagger && (allySlot > 0 || bladeIndex > 0))
        {
            state.HasAppliedOrbitPhaseStagger = true;
            float stagger = (allySlot * 0.34f + bladeIndex * 0.25f) % 1f;
            instance.OrbitProgress = (instance.OrbitProgress + stagger) % 1f;
        }
    }

    private static (int AllySlot, int PlayerCount) ResolveAllySlotAndPlayerCount(NSovereignBladeVfx instance)
    {
        NCombatRoom? room = NCombatRoom.Instance;
        if (room?.CreatureNodes == null || !GodotObject.IsInstanceValid(room))
        {
            return (0, 1);
        }

        NCreature? ownerCreature = instance.GetParent() as NCreature;
        int playerCount = 0;
        int remoteRank = 0;
        int matchedSlot = 0;

        foreach (NCreature c in room.CreatureNodes)
        {
            if (c == null || !GodotObject.IsInstanceValid(c) || !(c.Entity?.IsPlayer ?? false))
            {
                continue;
            }

            playerCount++;
            if (LocalContext.IsMe(c.Entity))
            {
                if (ReferenceEquals(c, ownerCreature)) matchedSlot = 0;
            }
            else
            {
                remoteRank++;
                if (ReferenceEquals(c, ownerCreature)) matchedSlot = remoteRank;
            }
        }

        return (matchedSlot, Math.Max(1, playerCount));
    }

    private static void PublishPose(
        NSovereignBladeVfx instance,
        Node2D spine,
        BladePoseFlags flags,
        Vector2 velocity,
        float chargeLevel,
        Vector2 viewportSize)
    {
        Vector2 netPos = GlobalToNetSpace(spine.GlobalPosition, viewportSize);
        Vector2 netVel = GlobalVelocityToNet(velocity, viewportSize);
        SteamCosmeticSync.PublishLocalBladePose(
            ResolveBladeIndex(instance),
            flags,
            netPos,
            spine.GlobalRotation,
            netVel,
            chargeLevel);
    }

    [HarmonyPatch(typeof(NSovereignBladeVfx), nameof(NSovereignBladeVfx._ExitTree))]
    private static class SovereignBladeDragCleanupPatch
    {
        private static void Prefix(NSovereignBladeVfx __instance)
        {
            if (ReferenceEquals(_activeDraggedBlade, __instance))
            {
                _activeDraggedBlade = null;
            }

            if (!States.TryGetValue(__instance, out BladeRuntimeState? state))
            {
                return;
            }

            ClearAoeReticles(state);
            CancelOwnedTargeting(state);
            state.TrailController?.Dispose();
            state.TrailController = null;
        }
    }
}

public static class ActiveCardHelper
{
    public static Player? GetCurrentPlayer()
    {
        return LocalContext.GetMe(CombatManager.Instance?.DebugOnlyGetState())
               ?? LocalContext.GetMe(RunManager.Instance?.DebugOnlyGetState());
    }
}
