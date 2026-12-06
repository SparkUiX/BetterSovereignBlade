using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Nodes.Rooms;

namespace BetterSovereignBlade.Scripts.Patch;

/// <summary>
/// Shared procedural textures cached once for the lifetime of the process (zero per-blade CPU image generation).
/// </summary>
internal static class BladeFxTextures
{
    private static Texture2D? _softOrb;
    private static Texture2D? _diamondSpark;
    private static Texture2D? _slashGhost;
    private static Texture2D? _haloRing;

    public static Texture2D SoftOrb => _softOrb ??= CreateSoftOrbTexture(64);
    public static Texture2D DiamondSpark => _diamondSpark ??= CreateDiamondSparkTexture(48);
    public static Texture2D SlashGhost => _slashGhost ??= CreateSlashGhostTexture(112, 32);
    public static Texture2D HaloRing => _haloRing ??= CreateHaloRingTexture(128);

    private static Texture2D CreateSoftOrbTexture(int size)
    {
        Image img = Image.CreateEmpty(size, size, false, Image.Format.Rgba8);
        float half = (size - 1) * 0.5f;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = (x - half) / half;
                float dy = (y - half) / half;
                float r = Mathf.Sqrt(dx * dx + dy * dy);
                float alpha = r >= 1f ? 0f : Mathf.Pow(1f - r, 2.2f);
                img.SetPixel(x, y, new Color(1f, 1f, 1f, alpha));
            }
        }
        return ImageTexture.CreateFromImage(img);
    }

    private static Texture2D CreateDiamondSparkTexture(int size)
    {
        Image img = Image.CreateEmpty(size, size, false, Image.Format.Rgba8);
        float half = (size - 1) * 0.5f;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float ax = MathF.Abs((x - half) / half);
                float ay = MathF.Abs((y - half) / half);
                float star = Mathf.Clamp(1f - (ax * 0.85f + ay * 0.85f), 0f, 1f);
                float crossX = Mathf.Clamp(1f - ax, 0f, 1f) * Mathf.Clamp(1f - ay * 5.2f, 0f, 1f);
                float crossY = Mathf.Clamp(1f - ay, 0f, 1f) * Mathf.Clamp(1f - ax * 5.2f, 0f, 1f);
                float core = Mathf.Clamp(1f - Mathf.Sqrt(ax * ax + ay * ay) * 2.4f, 0f, 1f);
                float alpha = Mathf.Clamp(MathF.Max(MathF.Max(crossX, crossY), MathF.Max(star * 0.55f, core)), 0f, 1f);
                img.SetPixel(x, y, new Color(1f, 1f, 1f, alpha));
            }
        }
        return ImageTexture.CreateFromImage(img);
    }

    private static Texture2D CreateSlashGhostTexture(int width, int height)
    {
        Image img = Image.CreateEmpty(width, height, false, Image.Format.Rgba8);
        float halfY = (height - 1) * 0.5f;
        for (int y = 0; y < height; y++)
        {
            float ny = MathF.Abs((y - halfY) / halfY);
            for (int x = 0; x < width; x++)
            {
                float nx = x / (float)(width - 1); // 0 = tail, 1 = sharp tip
                float widthProfile = nx < 0.72f
                    ? Mathf.Pow(nx / 0.72f, 0.55f)
                    : Mathf.Pow(Mathf.Clamp((1f - nx) / 0.28f, 0f, 1f), 0.75f);
                float yMask = widthProfile <= 0.001f
                    ? 0f
                    : Mathf.Clamp(1f - ny / widthProfile, 0f, 1f);
                float alpha = Mathf.Pow(yMask, 1.5f) * (0.25f + 0.75f * nx);
                img.SetPixel(x, y, new Color(1f, 1f, 1f, Mathf.Clamp(alpha, 0f, 1f)));
            }
        }
        return ImageTexture.CreateFromImage(img);
    }

    private static Texture2D CreateHaloRingTexture(int size)
    {
        Image img = Image.CreateEmpty(size, size, false, Image.Format.Rgba8);
        float half = (size - 1) * 0.5f;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = (x - half) / half;
                float dy = (y - half) / half;
                float r = Mathf.Sqrt(dx * dx + dy * dy);
                float angle = MathF.Atan2(dy, dx);

                float outerRing = Mathf.Exp(-Mathf.Pow((r - 0.80f) / 0.055f, 2f));
                float innerRing = Mathf.Exp(-Mathf.Pow((r - 0.62f) / 0.035f, 2f)) * 0.65f;
                float notches = (0.72f + 0.28f * MathF.Cos(angle * 8f));
                float ticks = (r > 0.64f && r < 0.88f)
                    ? Mathf.Pow(MathF.Max(0f, MathF.Cos(angle * 4f)), 18f) * 0.85f
                    : 0f;

                float alpha = Mathf.Clamp((outerRing * notches) + innerRing + ticks, 0f, 1f);
                if (r > 0.98f)
                {
                    alpha = 0f;
                }

                img.SetPixel(x, y, new Color(1f, 1f, 1f, alpha));
            }
        }
        return ImageTexture.CreateFromImage(img);
    }
}

/// <summary>
/// Spawns self-cleaning combat attack enhancements (single-target shockwave bursts and SeekingEdge AOE sweeping waves).
/// </summary>
internal static class SovereignBladeCombatFx
{
    public static void SpawnSingleImpactBurst(
        Vector2 bladePos,
        Vector2 targetPos,
        SovereignBladeTrailPalette palette,
        BladeVfxStyle style)
    {
        if (style == BladeVfxStyle.Off)
        {
            return;
        }

        Node? container = NCombatRoom.Instance?.CombatVfxContainer;
        if (container == null || !GodotObject.IsInstanceValid(container))
        {
            return;
        }

        Vector2 dir = targetPos - bladePos;
        float angle = dir.LengthSquared() > 1f ? dir.Angle() : Mathf.Pi * 0.25f;

        Node2D root = new()
        {
            Name = "BSBImpactBurst",
            GlobalPosition = targetPos,
            ZIndex = 12
        };
        container.AddChild(root);

        CanvasItemMaterial addMat = CreateAdditiveMaterial();

        // 1. Expanding energy shockwave ring
        Sprite2D ring = new()
        {
            Texture = BladeFxTextures.HaloRing,
            Modulate = palette.Primary.Lerp(Colors.White, 0.35f) with { A = 0.85f },
            Scale = new Vector2(0.30f, 0.30f),
            Rotation = angle,
            Material = addMat
        };
        root.AddChild(ring);

        // 2. Sharp directional slash flash
        Sprite2D flash = new()
        {
            Texture = BladeFxTextures.SlashGhost,
            Modulate = palette.Core with { A = 0.95f },
            Scale = new Vector2(2.6f, 0.85f),
            Rotation = angle,
            Material = addMat
        };
        root.AddChild(flash);

        // 3. Directional spark petals
        int sparkCount = style == BladeVfxStyle.VoidLightning ? 7 : 5;
        for (int i = 0; i < sparkCount; i++)
        {
            float spread = ((i / (float)(sparkCount - 1)) - 0.5f) * 1.15f;
            float sparkAngle = angle + spread;
            float dist = 70f + (i % 3) * 34f;
            Sprite2D spark = new()
            {
                Texture = BladeFxTextures.DiamondSpark,
                Modulate = (i % 2 == 0 ? palette.Spark : palette.Primary) with { A = 0.92f },
                Scale = Vector2.One * (0.38f + (i % 2) * 0.22f),
                Rotation = sparkAngle,
                Material = addMat
            };
            root.AddChild(spark);

            Tween sparkTween = root.CreateTween();
            sparkTween.SetParallel(true);
            sparkTween.TweenProperty(spark, "position", Vector2.Right.Rotated(sparkAngle) * dist, 0.28f)
                .SetEase(Tween.EaseType.Out).SetTrans(Tween.TransitionType.Cubic);
            sparkTween.TweenProperty(spark, "scale", Vector2.Zero, 0.28f)
                .SetEase(Tween.EaseType.In).SetTrans(Tween.TransitionType.Quad);
            sparkTween.TweenProperty(spark, "modulate:a", 0f, 0.28f);
        }

        Tween tween = root.CreateTween();
        tween.SetParallel(true);
        tween.TweenProperty(ring, "scale", new Vector2(1.55f, 1.55f), 0.30f)
            .SetEase(Tween.EaseType.Out).SetTrans(Tween.TransitionType.Cubic);
        tween.TweenProperty(ring, "rotation", angle + 0.65f, 0.30f);
        tween.TweenProperty(ring, "modulate:a", 0f, 0.30f);
        tween.TweenProperty(flash, "scale", new Vector2(4.2f, 0.14f), 0.22f)
            .SetEase(Tween.EaseType.Out).SetTrans(Tween.TransitionType.Expo);
        tween.TweenProperty(flash, "modulate:a", 0f, 0.22f);
        tween.Chain().TweenInterval(0.10f);
        tween.Chain().TweenCallback(Callable.From(() =>
        {
            if (GodotObject.IsInstanceValid(root))
            {
                root.QueueFree();
            }
        }));
    }

    public static void SpawnSeekingEdgeSweepBurst(
        Vector2 originPos,
        IReadOnlyList<Vector2> enemyPositions,
        SovereignBladeTrailPalette palette,
        BladeVfxStyle style)
    {
        if (style == BladeVfxStyle.Off || enemyPositions.Count == 0)
        {
            return;
        }

        Node? container = NCombatRoom.Instance?.CombatVfxContainer;
        if (container == null || !GodotObject.IsInstanceValid(container))
        {
            return;
        }

        Node2D root = new()
        {
            Name = "BSBSeekingEdgeSweep",
            GlobalPosition = Vector2.Zero,
            ZIndex = 14
        };
        container.AddChild(root);

        CanvasItemMaterial addMat = CreateAdditiveMaterial();

        // Compute sweeping arc spanning across all enemy positions
        float minX = float.MaxValue, maxX = float.MinValue, sumY = 0f;
        for (int i = 0; i < enemyPositions.Count; i++)
        {
            Vector2 p = enemyPositions[i];
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            sumY += p.Y;
        }

        float centerY = sumY / enemyPositions.Count;
        Vector2 arcStart = new(minX - 150f, centerY - 60f);
        Vector2 arcMid = new((minX + maxX) * 0.5f, centerY + 35f);
        Vector2 arcEnd = new(maxX + 160f, centerY - 55f);

        Line2D sweepArc = new()
        {
            Width = 34f,
            Antialiased = true,
            JointMode = Line2D.LineJointMode.Round,
            BeginCapMode = Line2D.LineCapMode.Round,
            EndCapMode = Line2D.LineCapMode.Round,
            Material = addMat,
            DefaultColor = palette.Primary with { A = 0.90f }
        };

        const int ArcSteps = 22;
        Vector2[] pts = new Vector2[ArcSteps + 1];
        for (int i = 0; i <= ArcSteps; i++)
        {
            float t = i / (float)ArcSteps;
            float inv = 1f - t;
            pts[i] = (inv * inv) * arcStart + (2f * inv * t) * arcMid + (t * t) * arcEnd;
        }
        sweepArc.Points = pts;
        root.AddChild(sweepArc);

        Line2D coreArc = new()
        {
            Width = 12f,
            Antialiased = true,
            JointMode = Line2D.LineJointMode.Round,
            BeginCapMode = Line2D.LineCapMode.Round,
            EndCapMode = Line2D.LineCapMode.Round,
            Material = addMat,
            DefaultColor = palette.Core with { A = 0.98f },
            Points = pts
        };
        root.AddChild(coreArc);

        // Staggered phantom slashes across every enemy
        for (int i = 0; i < enemyPositions.Count; i++)
        {
            Vector2 enemyPos = enemyPositions[i];
            float delay = i * 0.04f;
            float slashAngle = (enemyPos - originPos).LengthSquared() > 1f
                ? (enemyPos - originPos).Angle()
                : Mathf.Pi * 0.35f;

            Sprite2D slash = new()
            {
                Texture = BladeFxTextures.SlashGhost,
                GlobalPosition = enemyPos,
                Rotation = slashAngle,
                Scale = new Vector2(0.1f, 0.1f),
                Modulate = palette.Core with { A = 0f },
                Material = addMat
            };
            root.AddChild(slash);

            Sprite2D ring = new()
            {
                Texture = BladeFxTextures.HaloRing,
                GlobalPosition = enemyPos,
                Rotation = slashAngle,
                Scale = new Vector2(0.25f, 0.25f),
                Modulate = palette.Secondary with { A = 0f },
                Material = addMat
            };
            root.AddChild(ring);

            Tween et = root.CreateTween();
            if (delay > 0f)
            {
                et.TweenInterval(delay);
            }
            et.TweenCallback(Callable.From(() =>
            {
                if (GodotObject.IsInstanceValid(slash)) slash.Modulate = palette.Core with { A = 0.95f };
                if (GodotObject.IsInstanceValid(ring)) ring.Modulate = palette.Primary with { A = 0.85f };
            }));
            et.SetParallel(true);
            et.TweenProperty(slash, "scale", new Vector2(3.8f, 0.22f), 0.24f)
                .SetEase(Tween.EaseType.Out).SetTrans(Tween.TransitionType.Expo);
            et.TweenProperty(slash, "modulate:a", 0f, 0.26f);
            et.TweenProperty(ring, "scale", new Vector2(1.45f, 1.45f), 0.28f)
                .SetEase(Tween.EaseType.Out).SetTrans(Tween.TransitionType.Cubic);
            et.TweenProperty(ring, "modulate:a", 0f, 0.28f);
        }

        Tween mainTween = root.CreateTween();
        mainTween.SetParallel(true);
        mainTween.TweenProperty(sweepArc, "width", 2f, 0.34f).SetEase(Tween.EaseType.Out);
        mainTween.TweenProperty(sweepArc, "modulate:a", 0f, 0.34f);
        mainTween.TweenProperty(coreArc, "width", 0.5f, 0.26f).SetEase(Tween.EaseType.Out);
        mainTween.TweenProperty(coreArc, "modulate:a", 0f, 0.26f);
        mainTween.Chain().TweenInterval(enemyPositions.Count * 0.04f + 0.12f);
        mainTween.Chain().TweenCallback(Callable.From(() =>
        {
            if (GodotObject.IsInstanceValid(root))
            {
                root.QueueFree();
            }
        }));
    }

    private static CanvasItemMaterial CreateAdditiveMaterial() => new()
    {
        BlendMode = CanvasItemMaterial.BlendModeEnum.Add
    };
}
