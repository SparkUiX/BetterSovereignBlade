using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Nodes.Vfx;

namespace BetterSovereignBlade.Scripts.Patch;

/// <summary>
/// Zero-churn multi-style VFX controller attached per NSovereignBladeVfx:
/// - Catmull-Rom smoothed dual ribbons (bloom + core)
/// - Procedural lightning arc overlay (VoidLightning style)
/// - Pooled luminous blade afterimages (no per-flick allocations)
/// - Dual GPU particle emitters (motes/embers + star sparks)
/// - Lock-on & SeekingEdge AOE rotating energy halos + enemy resonance tethers
/// </summary>
internal sealed partial class SovereignBladeTrailController
{
    private struct TrailSample
    {
        public Vector2 Position;
        public float Age;
    }

    private struct AfterimageSlot
    {
        public Sprite2D Node;
        public float Age;
        public float Lifetime;
        public Vector2 BaseScale;
        public Color BaseColor;
        public bool Active;
    }

    private const int MaxSamples = 20;
    private const int AfterimagePoolSize = 8;
    private const int MaxAoeTethers = 6;
    private static readonly Vector2 EmissionOffset = new(-145f, 0f);

    private readonly List<TrailSample> _samples = new(MaxSamples + 2);
    private readonly List<Vector2> _smoothedPoints = new(MaxSamples * 3);
    private readonly List<Vector2> _lightningPoints = new(MaxSamples * 2);
    private readonly AfterimageSlot[] _afterimages = new AfterimageSlot[AfterimagePoolSize];
    private readonly Line2D?[] _aoeTethers = new Line2D?[MaxAoeTethers];

    private TrailRoot? _root;
    private Line2D? _glowRibbon;
    private Line2D? _coreRibbon;
    private Line2D? _lightningRibbon;
    private Gradient? _glowGradient;
    private Gradient? _coreGradient;
    private Gradient? _lightningGradient;
    private GpuParticles2D? _moteParticles;
    private GpuParticles2D? _sparkParticles;
    private Sprite2D? _haloOuter;
    private Sprite2D? _haloInner;

    private BladeVfxStyle _appliedStyle = (BladeVfxStyle)(-1);
    private SovereignBladeTrailPalette _lastPalette;
    private bool _hasPaletteApplied;
    private Vector2 _lastRecordedPos;
    private bool _hasRecordedPos;
    private float _afterimageCooldown;
    private float _lightningPhase;
    private float _auraAlpha;
    private float _haloAngle;
    private int _activeAfterimageCount;

    public void Update(
        NSovereignBladeVfx owner,
        Node2D spine,
        BladeVfxStyle style,
        SovereignBladeTrailPalette palette,
        bool emitTrail,
        Vector2 velocity,
        float chargeIntensity,
        bool isAoeAura,
        IReadOnlyList<Vector2>? aoeTargetGlobals,
        float delta)
    {
        if (!GodotObject.IsInstanceValid(owner) || !GodotObject.IsInstanceValid(spine))
        {
            return;
        }

        if (style == BladeVfxStyle.Off)
        {
            HideAll();
            return;
        }

        bool hasWork = emitTrail
            || _samples.Count > 0
            || _activeAfterimageCount > 0
            || chargeIntensity > 0.01f
            || _auraAlpha > 0.01f;

        if (!hasWork)
        {
            StopEmission();
            return;
        }

        EnsureNodes(owner);
        ApplyStyleIfChanged(style);
        RefreshPaletteInPlace(palette, style);

        float clampedDelta = Mathf.Clamp(delta, 0f, 0.1f);
        Vector2 emissionGlobal = spine.ToGlobal(EmissionOffset);
        Vector2 emissionLocal = owner.ToLocal(emissionGlobal);
        Vector2 spineLocal = owner.ToLocal(spine.GlobalPosition);

        AgeSamples(clampedDelta, style);
        UpdateSamples(emissionLocal, emitTrail, style);
        UpdateParticles(emissionLocal, velocity, emitTrail, spine.GlobalRotation, style);
        UpdateAfterimages(spineLocal, spine.GlobalRotation, velocity, emitTrail, palette, style, clampedDelta);
        RenderRibbons(style, clampedDelta);
        UpdateChargeAura(owner, spineLocal, chargeIntensity, isAoeAura, aoeTargetGlobals, palette, clampedDelta);
    }

    public void StopEmission()
    {
        if (GodotObject.IsInstanceValid(_moteParticles))
        {
            _moteParticles!.Emitting = false;
        }

        if (GodotObject.IsInstanceValid(_sparkParticles))
        {
            _sparkParticles!.Emitting = false;
        }
    }

    public void HideAll()
    {
        StopEmission();
        _samples.Clear();
        _hasRecordedPos = false;
        _auraAlpha = 0f;
        _activeAfterimageCount = 0;

        if (GodotObject.IsInstanceValid(_glowRibbon)) _glowRibbon!.Visible = false;
        if (GodotObject.IsInstanceValid(_coreRibbon)) _coreRibbon!.Visible = false;
        if (GodotObject.IsInstanceValid(_lightningRibbon)) _lightningRibbon!.Visible = false;
        if (GodotObject.IsInstanceValid(_haloOuter)) _haloOuter!.Visible = false;
        if (GodotObject.IsInstanceValid(_haloInner)) _haloInner!.Visible = false;

        for (int i = 0; i < _afterimages.Length; i++)
        {
            _afterimages[i].Active = false;
            if (GodotObject.IsInstanceValid(_afterimages[i].Node))
            {
                _afterimages[i].Node.Visible = false;
            }
        }

        for (int i = 0; i < _aoeTethers.Length; i++)
        {
            if (GodotObject.IsInstanceValid(_aoeTethers[i]))
            {
                _aoeTethers[i]!.Visible = false;
            }
        }
    }

    public void Dispose()
    {
        _samples.Clear();
        _smoothedPoints.Clear();
        _lightningPoints.Clear();
        _activeAfterimageCount = 0;
        _hasRecordedPos = false;
        _hasPaletteApplied = false;
        _appliedStyle = (BladeVfxStyle)(-1);

        if (GodotObject.IsInstanceValid(_root))
        {
            _root!.QueueFree();
        }

        _root = null;
        _glowRibbon = null;
        _coreRibbon = null;
        _lightningRibbon = null;
        _glowGradient = null;
        _coreGradient = null;
        _lightningGradient = null;
        _moteParticles = null;
        _sparkParticles = null;
        _haloOuter = null;
        _haloInner = null;
        Array.Clear(_afterimages);
        Array.Clear(_aoeTethers);
    }

    private void EnsureNodes(NSovereignBladeVfx owner)
    {
        if (GodotObject.IsInstanceValid(_root))
        {
            return;
        }

        _root = new TrailRoot
        {
            Name = "BetterSovereignBladeFxRoot",
            Position = Vector2.Zero,
            ShowBehindParent = true,
            ZIndex = 0,
            ProcessMode = Node.ProcessModeEnum.Always
        };

        CanvasItemMaterial addMat = new() { BlendMode = CanvasItemMaterial.BlendModeEnum.Add };

        _glowGradient = CreateThreeStopGradient();
        _coreGradient = CreateThreeStopGradient();
        _lightningGradient = CreateThreeStopGradient();

        _glowRibbon = CreateRibbon(46f, _glowGradient, additive: true);
        _coreRibbon = CreateRibbon(18f, _coreGradient, additive: true);
        _lightningRibbon = CreateRibbon(8f, _lightningGradient, additive: true);

        _moteParticles = CreateParticles("Motes", 28, 0.48f, 0.42f, BladeFxTextures.SoftOrb);
        _sparkParticles = CreateParticles("Sparks", 22, 0.32f, 0.46f, BladeFxTextures.DiamondSpark);

        _haloOuter = new Sprite2D
        {
            Name = "ChargeHaloOuter",
            Texture = BladeFxTextures.HaloRing,
            Visible = false,
            Material = addMat,
            ZIndex = -1
        };
        _haloInner = new Sprite2D
        {
            Name = "ChargeHaloInner",
            Texture = BladeFxTextures.HaloRing,
            Visible = false,
            Material = addMat,
            ZIndex = -1
        };

        _root.AddChild(_haloOuter);
        _root.AddChild(_haloInner);
        _root.AddChild(_glowRibbon);
        _root.AddChild(_coreRibbon);
        _root.AddChild(_lightningRibbon);
        _root.AddChild(_moteParticles);
        _root.AddChild(_sparkParticles);

        for (int i = 0; i < AfterimagePoolSize; i++)
        {
            Sprite2D ghost = new()
            {
                Name = $"Echo_{i}",
                Texture = BladeFxTextures.SlashGhost,
                Visible = false,
                Material = addMat,
                ZIndex = 0
            };
            _root.AddChild(ghost);
            _afterimages[i] = new AfterimageSlot { Node = ghost };
        }

        for (int i = 0; i < MaxAoeTethers; i++)
        {
            Line2D tether = new()
            {
                Name = $"AoeTether_{i}",
                Width = 4.5f,
                Antialiased = true,
                BeginCapMode = Line2D.LineCapMode.Round,
                EndCapMode = Line2D.LineCapMode.Round,
                Visible = false,
                Material = addMat,
                ZIndex = -1
            };
            _root.AddChild(tether);
            _aoeTethers[i] = tether;
        }

        owner.AddChild(_root);
        owner.MoveChild(_root, 0);
        _appliedStyle = (BladeVfxStyle)(-1);
        _hasPaletteApplied = false;
    }

    private void ApplyStyleIfChanged(BladeVfxStyle style)
    {
        if (_appliedStyle == style)
        {
            return;
        }

        _appliedStyle = style;
        _hasPaletteApplied = false;

        if (GodotObject.IsInstanceValid(_glowRibbon) && GodotObject.IsInstanceValid(_coreRibbon))
        {
            (_glowRibbon!.Width, _coreRibbon!.Width) = style switch
            {
                BladeVfxStyle.BlazingFlare => (62f, 24f),
                BladeVfxStyle.VoidLightning => (36f, 13f),
                BladeVfxStyle.PhantomEchoes => (38f, 15f),
                _ => (48f, 18f)
            };
        }

        if (_moteParticles?.ProcessMaterial is ParticleProcessMaterial moteMat)
        {
            moteMat.Gravity = style == BladeVfxStyle.BlazingFlare
                ? new Vector3(0f, -180f, 0f)
                : new Vector3(0f, -24f, 0f);
            moteMat.ScaleMin = style == BladeVfxStyle.BlazingFlare ? 0.36f : 0.24f;
            moteMat.ScaleMax = style == BladeVfxStyle.BlazingFlare ? 0.72f : 0.54f;
        }

        if (_sparkParticles?.ProcessMaterial is ParticleProcessMaterial sparkMat)
        {
            sparkMat.Spread = style == BladeVfxStyle.VoidLightning ? 48f : 22f;
            sparkMat.ScaleMin = style == BladeVfxStyle.VoidLightning ? 0.26f : 0.22f;
            sparkMat.ScaleMax = style == BladeVfxStyle.VoidLightning ? 0.58f : 0.48f;
        }
    }

    private void RefreshPaletteInPlace(SovereignBladeTrailPalette palette, BladeVfxStyle style)
    {
        if (_hasPaletteApplied &&
            ColorsClose(_lastPalette.Primary, palette.Primary) &&
            ColorsClose(_lastPalette.Secondary, palette.Secondary) &&
            ColorsClose(_lastPalette.Spark, palette.Spark) &&
            ColorsClose(_lastPalette.Core, palette.Core))
        {
            return;
        }

        _lastPalette = palette;
        _hasPaletteApplied = true;

        float glowAlpha = style == BladeVfxStyle.BlazingFlare ? 0.62f : 0.48f;
        Color glowStart = palette.Primary.Lerp(Colors.White, 0.38f) with { A = glowAlpha };
        Color glowMid = palette.Secondary.Lerp(palette.Primary, 0.35f) with { A = glowAlpha * 0.48f };
        Color glowEnd = palette.Secondary with { A = 0f };
        SetGradientStops(_glowGradient, glowStart, glowMid, glowEnd);

        Color coreStart = palette.Core with { A = 0.96f };
        Color coreMid = palette.Primary.Lerp(palette.Secondary, 0.25f) with { A = 0.56f };
        Color coreEnd = palette.Secondary with { A = 0f };
        SetGradientStops(_coreGradient, coreStart, coreMid, coreEnd);

        Color boltStart = Colors.White with { A = 0.95f };
        Color boltMid = palette.Spark.Lerp(Colors.White, 0.35f) with { A = 0.78f };
        Color boltEnd = palette.Primary with { A = 0f };
        SetGradientStops(_lightningGradient, boltStart, boltMid, boltEnd);

        if (_moteParticles?.ProcessMaterial is ParticleProcessMaterial moteMat)
        {
            moteMat.Color = palette.Primary.Lerp(Colors.White, 0.25f) with { A = 0.72f };
        }

        if (_sparkParticles?.ProcessMaterial is ParticleProcessMaterial sparkMat)
        {
            sparkMat.Color = palette.Spark.Lerp(Colors.White, 0.28f) with { A = 0.94f };
        }
    }

    private void AgeSamples(float delta, BladeVfxStyle style)
    {
        float fadeDuration = style switch
        {
            BladeVfxStyle.BlazingFlare => 0.34f,
            BladeVfxStyle.VoidLightning => 0.24f,
            BladeVfxStyle.PhantomEchoes => 0.30f,
            _ => 0.28f
        };

        for (int i = _samples.Count - 1; i >= 0; i--)
        {
            TrailSample s = _samples[i];
            s.Age += delta;
            if (s.Age > fadeDuration)
            {
                _samples.RemoveAt(i);
            }
            else
            {
                _samples[i] = s;
            }
        }
    }

    private void UpdateSamples(Vector2 currentPos, bool emitTrail, BladeVfxStyle style)
    {
        if (!emitTrail)
        {
            _hasRecordedPos = false;
            return;
        }

        float spacing = style == BladeVfxStyle.VoidLightning ? 18f : 12f;
        if (!_hasRecordedPos || currentPos.DistanceTo(_lastRecordedPos) >= spacing)
        {
            _samples.Insert(0, new TrailSample { Position = currentPos, Age = 0f });
            _lastRecordedPos = currentPos;
            _hasRecordedPos = true;
        }
        else if (_samples.Count > 0)
        {
            // Keep head glued to sword tail every frame so there is zero visual gap
            TrailSample head = _samples[0];
            head.Position = currentPos;
            head.Age = 0f;
            _samples[0] = head;
        }

        while (_samples.Count > MaxSamples)
        {
            _samples.RemoveAt(_samples.Count - 1);
        }
    }

    private void UpdateParticles(
        Vector2 localPos,
        Vector2 velocity,
        bool emitTrail,
        float rotation,
        BladeVfxStyle style)
    {
        float speed = velocity.Length();
        Vector2 fallbackForward = Vector2.Right.Rotated(rotation);
        Vector2 backwards = -(speed > 1f ? velocity / speed : fallbackForward);

        UpdateEmitter(_moteParticles, localPos, backwards, speed, emitTrail,
            baseRatio: style == BladeVfxStyle.BlazingFlare ? 0.45f : 0.32f,
            speedScale: 0.28f);

        UpdateEmitter(_sparkParticles, localPos, backwards, speed, emitTrail,
            baseRatio: style == BladeVfxStyle.VoidLightning ? 0.36f : 0.20f,
            speedScale: 0.55f);
    }

    private static void UpdateEmitter(
        GpuParticles2D? emitter,
        Vector2 localPos,
        Vector2 backwardsDir,
        float speed,
        bool emit,
        float baseRatio,
        float speedScale)
    {
        if (!GodotObject.IsInstanceValid(emitter))
        {
            return;
        }

        emitter!.Position = localPos;
        if (emitter.ProcessMaterial is ParticleProcessMaterial mat)
        {
            mat.Direction = new Vector3(backwardsDir.X, backwardsDir.Y, 0f);
            float minVel = Mathf.Max(18f, speed * speedScale * 0.35f);
            float maxVel = Mathf.Max(minVel + 16f, speed * speedScale * 0.95f);
            mat.InitialVelocityMin = minVel;
            mat.InitialVelocityMax = maxVel;
        }

        emitter.AmountRatio = emit ? Mathf.Clamp(baseRatio + speed / 1200f, 0.15f, 1f) : 0f;
        emitter.Emitting = emit;
    }

    private void UpdateAfterimages(
        Vector2 spineLocal,
        float rotation,
        Vector2 velocity,
        bool emitTrail,
        SovereignBladeTrailPalette palette,
        BladeVfxStyle style,
        float delta)
    {
        _afterimageCooldown = Mathf.Max(0f, _afterimageCooldown - delta);
        float speed = velocity.Length();

        float minSpeed = style switch
        {
            BladeVfxStyle.PhantomEchoes => 260f,
            BladeVfxStyle.VoidLightning => 650f,
            BladeVfxStyle.BlazingFlare => 820f,
            _ => 900f
        };

        float spawnInterval = style == BladeVfxStyle.PhantomEchoes ? 0.038f : 0.055f;

        if (emitTrail && speed >= minSpeed && _afterimageCooldown <= 0f)
        {
            SpawnAfterimage(spineLocal, rotation, speed, palette, style);
            _afterimageCooldown = spawnInterval;
        }

        int activeCount = 0;
        for (int i = 0; i < _afterimages.Length; i++)
        {
            ref AfterimageSlot slot = ref _afterimages[i];
            if (!slot.Active || !GodotObject.IsInstanceValid(slot.Node))
            {
                slot.Active = false;
                continue;
            }

            slot.Age += delta;
            if (slot.Age >= slot.Lifetime)
            {
                slot.Active = false;
                slot.Node.Visible = false;
                continue;
            }

            float t = slot.Age / slot.Lifetime;
            float fade = (1f - t) * (1f - t);
            slot.Node.Modulate = slot.BaseColor with { A = slot.BaseColor.A * fade };
            slot.Node.Scale = new Vector2(slot.BaseScale.X * (1f + t * 0.18f), slot.BaseScale.Y * (1f - t * 0.45f));
            activeCount++;
        }

        _activeAfterimageCount = activeCount;
    }

    private void SpawnAfterimage(
        Vector2 pos,
        float rotation,
        float speed,
        SovereignBladeTrailPalette palette,
        BladeVfxStyle style)
    {
        int targetIdx = -1;
        float oldestAge = -1f;
        for (int i = 0; i < _afterimages.Length; i++)
        {
            if (!_afterimages[i].Active)
            {
                targetIdx = i;
                break;
            }

            if (_afterimages[i].Age > oldestAge)
            {
                oldestAge = _afterimages[i].Age;
                targetIdx = i;
            }
        }

        if (targetIdx < 0 || !GodotObject.IsInstanceValid(_afterimages[targetIdx].Node))
        {
            return;
        }

        float stretch = Mathf.Clamp(1.6f + speed / 1400f, 1.6f, 3.2f);
        ref AfterimageSlot slot = ref _afterimages[targetIdx];
        slot.Active = true;
        slot.Age = 0f;
        slot.Lifetime = style == BladeVfxStyle.PhantomEchoes ? 0.24f : 0.17f;
        slot.BaseScale = new Vector2(stretch, style == BladeVfxStyle.PhantomEchoes ? 1.45f : 1.05f);
        slot.BaseColor = (style == BladeVfxStyle.PhantomEchoes ? palette.Primary : palette.Spark)
            .Lerp(Colors.White, 0.3f) with { A = style == BladeVfxStyle.PhantomEchoes ? 0.62f : 0.45f };

        slot.Node.Position = pos;
        slot.Node.Rotation = rotation;
        slot.Node.Scale = slot.BaseScale;
        slot.Node.Modulate = slot.BaseColor;
        slot.Node.Visible = true;
    }

    private void RenderRibbons(BladeVfxStyle style, float delta)
    {
        if (_samples.Count < 2)
        {
            if (GodotObject.IsInstanceValid(_glowRibbon)) _glowRibbon!.Visible = false;
            if (GodotObject.IsInstanceValid(_coreRibbon)) _coreRibbon!.Visible = false;
            if (GodotObject.IsInstanceValid(_lightningRibbon)) _lightningRibbon!.Visible = false;
            return;
        }

        BuildSmoothedRibbonPoints();
        Vector2[] ribbonArray = _smoothedPoints.ToArray();

        if (GodotObject.IsInstanceValid(_glowRibbon))
        {
            if (style == BladeVfxStyle.BlazingFlare)
            {
                float pulse = 1f + 0.14f * MathF.Sin((float)(Time.GetTicksMsec() * 0.022));
                _glowRibbon!.Width = 62f * pulse;
            }
            _glowRibbon!.Visible = true;
            _glowRibbon.Points = ribbonArray;
        }

        if (GodotObject.IsInstanceValid(_coreRibbon))
        {
            _coreRibbon!.Visible = true;
            _coreRibbon.Points = ribbonArray;
        }

        if (GodotObject.IsInstanceValid(_lightningRibbon))
        {
            if (style == BladeVfxStyle.VoidLightning)
            {
                _lightningPhase += delta * 42f;
                BuildLightningPoints();
                _lightningRibbon!.Visible = _lightningPoints.Count >= 2;
                if (_lightningRibbon.Visible)
                {
                    _lightningRibbon.Points = _lightningPoints.ToArray();
                }
            }
            else
            {
                _lightningRibbon!.Visible = false;
            }
        }
    }

    private void BuildSmoothedRibbonPoints()
    {
        _smoothedPoints.Clear();
        int n = _samples.Count;
        if (n < 3)
        {
            for (int i = 0; i < n; i++) _smoothedPoints.Add(_samples[i].Position);
            return;
        }

        for (int i = 0; i < n - 1; i++)
        {
            Vector2 p0 = _samples[Math.Max(0, i - 1)].Position;
            Vector2 p1 = _samples[i].Position;
            Vector2 p2 = _samples[i + 1].Position;
            Vector2 p3 = _samples[Math.Min(n - 1, i + 2)].Position;

            _smoothedPoints.Add(p1);
            // Midpoint Catmull-Rom interpolation (t = 0.5)
            Vector2 mid = 0.5f * ((p1 + p2) + 0.25f * ((p2 - p0) - (p3 - p1)));
            _smoothedPoints.Add(mid);
        }
        _smoothedPoints.Add(_samples[n - 1].Position);
    }

    private void BuildLightningPoints()
    {
        _lightningPoints.Clear();
        int n = _samples.Count;
        if (n < 2)
        {
            return;
        }

        _lightningPoints.Add(_samples[0].Position);
        for (int i = 1; i < n - 1; i++)
        {
            Vector2 prev = _samples[i - 1].Position;
            Vector2 curr = _samples[i].Position;
            Vector2 next = _samples[i + 1].Position;
            Vector2 tangent = next - prev;
            Vector2 perp = tangent.LengthSquared() > 0.01f
                ? new Vector2(-tangent.Y, tangent.X).Normalized()
                : Vector2.Up;

            float wave = MathF.Sin(_lightningPhase + i * 2.7f) + 0.5f * MathF.Cos(_lightningPhase * 1.7f - i * 4.3f);
            float amp = 14f * (1f - (i / (float)n) * 0.6f);
            _lightningPoints.Add(curr + perp * (wave * amp));
        }
        _lightningPoints.Add(_samples[n - 1].Position);
    }

    private void UpdateChargeAura(
        NSovereignBladeVfx owner,
        Vector2 spineLocal,
        float targetIntensity,
        bool isAoeAura,
        IReadOnlyList<Vector2>? aoeTargetGlobals,
        SovereignBladeTrailPalette palette,
        float delta)
    {
        float smooth = 1f - MathF.Exp(-10f * delta);
        _auraAlpha = Mathf.Lerp(_auraAlpha, Mathf.Clamp(targetIntensity, 0f, 1f), smooth);
        _haloAngle += delta * (isAoeAura ? 2.4f : 1.15f);

        bool visible = _auraAlpha > 0.02f;
        float pulse = 1f + 0.09f * MathF.Sin((float)(Time.GetTicksMsec() * (isAoeAura ? 0.012 : 0.007)));

        if (GodotObject.IsInstanceValid(_haloOuter))
        {
            _haloOuter!.Visible = visible;
            if (visible)
            {
                _haloOuter.Position = spineLocal;
                _haloOuter.Rotation = _haloAngle;
                float outerScale = (isAoeAura ? 1.55f : 0.92f) * pulse * (0.75f + 0.25f * _auraAlpha);
                _haloOuter.Scale = Vector2.One * outerScale;
                _haloOuter.Modulate = palette.Primary.Lerp(Colors.White, 0.25f) with { A = _auraAlpha * (isAoeAura ? 0.72f : 0.45f) };
            }
        }

        if (GodotObject.IsInstanceValid(_haloInner))
        {
            _haloInner!.Visible = visible && isAoeAura;
            if (_haloInner.Visible)
            {
                _haloInner.Position = spineLocal;
                _haloInner.Rotation = -_haloAngle * 1.6f;
                float innerScale = 1.02f * (2f - pulse);
                _haloInner.Scale = Vector2.One * innerScale;
                _haloInner.Modulate = palette.Spark.Lerp(Colors.White, 0.4f) with { A = _auraAlpha * 0.65f };
            }
        }

        int tetherCount = (visible && isAoeAura && aoeTargetGlobals != null)
            ? Math.Min(aoeTargetGlobals.Count, MaxAoeTethers)
            : 0;

        for (int i = 0; i < MaxAoeTethers; i++)
        {
            Line2D? tether = _aoeTethers[i];
            if (!GodotObject.IsInstanceValid(tether))
            {
                continue;
            }

            if (i >= tetherCount)
            {
                tether!.Visible = false;
                continue;
            }

            Vector2 endLocal = owner.ToLocal(aoeTargetGlobals![i]);
            Vector2 midLocal = (spineLocal + endLocal) * 0.5f + new Vector2(0f, -26f * pulse);
            tether!.Visible = true;
            tether.Points = new[] { spineLocal, midLocal, endLocal };
            tether.DefaultColor = palette.Spark.Lerp(palette.Primary, 0.5f) with { A = _auraAlpha * 0.36f };
            tether.Width = 3.5f + 2f * _auraAlpha;
        }
    }

    private static Line2D CreateRibbon(float width, Gradient gradient, bool additive) => new()
    {
        Position = Vector2.Zero,
        ShowBehindParent = true,
        Width = width,
        Antialiased = true,
        JointMode = Line2D.LineJointMode.Round,
        BeginCapMode = Line2D.LineCapMode.Round,
        EndCapMode = Line2D.LineCapMode.Round,
        WidthCurve = CreateWidthCurve(),
        Gradient = gradient,
        TextureMode = Line2D.LineTextureMode.None,
        Visible = false,
        Material = new CanvasItemMaterial
        {
            BlendMode = additive ? CanvasItemMaterial.BlendModeEnum.Add : CanvasItemMaterial.BlendModeEnum.Mix
        }
    };

    private static Curve CreateWidthCurve()
    {
        Curve curve = new();
        curve.AddPoint(new Vector2(0f, 0.92f));
        curve.AddPoint(new Vector2(0.18f, 1.0f));
        curve.AddPoint(new Vector2(0.72f, 0.42f));
        curve.AddPoint(new Vector2(1f, 0.02f));
        return curve;
    }

    private static Gradient CreateThreeStopGradient()
    {
        Gradient gradient = new();
        gradient.Offsets = new[] { 0f, 0.38f, 1f };
        gradient.Colors = new[] { Colors.White, Colors.White, Colors.Transparent };
        return gradient;
    }

    private static void SetGradientStops(Gradient? gradient, Color c0, Color c1, Color c2)
    {
        if (gradient == null)
        {
            return;
        }

        gradient.SetColor(0, c0);
        gradient.SetColor(1, c1);
        gradient.SetColor(2, c2);
    }

    private static GpuParticles2D CreateParticles(string name, int amount, float lifetime, float scale, Texture2D texture) => new()
    {
        Name = name,
        Position = Vector2.Zero,
        ShowBehindParent = true,
        Amount = amount,
        AmountRatio = 0f,
        Lifetime = lifetime,
        Emitting = false,
        OneShot = false,
        LocalCoords = false,
        Texture = texture,
        ProcessMaterial = new ParticleProcessMaterial
        {
            Direction = Vector3.Left,
            Spread = 24f,
            InitialVelocityMin = 24f,
            InitialVelocityMax = 68f,
            DampingMin = 12f,
            DampingMax = 24f,
            ScaleMin = scale * 0.6f,
            ScaleMax = scale,
            Gravity = new Vector3(0f, -24f, 0f),
            Color = Colors.White
        },
        Material = new CanvasItemMaterial
        {
            BlendMode = CanvasItemMaterial.BlendModeEnum.Add
        }
    };

    private static bool ColorsClose(Color a, Color b) =>
        MathF.Abs(a.R - b.R) < 0.004f &&
        MathF.Abs(a.G - b.G) < 0.004f &&
        MathF.Abs(a.B - b.B) < 0.004f &&
        MathF.Abs(a.A - b.A) < 0.004f;

    private sealed partial class TrailRoot : Node2D
    {
    }
}
