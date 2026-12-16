namespace Arkive.Core.BossAttacks;

/// <summary>
/// One area to draw on the ground under a boss, in its frame: <paramref name="X"/> forward and <paramref name="Y"/>
/// right of it in game units, pointing <paramref name="Angle"/> degrees clockwise from its front.
/// </summary>
/// <param name="Kind">hit (damage), warning (a ground decal shown before the hit) or other.</param>
/// <param name="Start">Seconds from the start of its stage.</param>
/// <param name="Duration">How long it shows: a warning's time, or a short flash for a hit.</param>
public sealed record BossGroundShape(string Kind, float Start, float Duration, BossHitArea Area, float X, float Y, float Angle);

/// <summary>The areas a stage draws on the ground: its hits, its warnings and its projectiles' hits, each where it lands.</summary>
public static class BossAttackGround
{
    /// <summary>How long a hit's area stays on the ground after it lands.</summary>
    public const float HitFlash = 0.6f;

    public static IReadOnlyList<BossGroundShape> Shapes(BossAttackStage stage)
    {
        var shapes = new List<BossGroundShape>();
        var end = stage.End + 1e-4f;
        foreach (var item in stage.Events.Where(item => item.Start <= end))
        {
            switch (item.Kind)
            {
                case "hit" or "effect" when item.Hit is { Area.Shape: not BossAreaShape.None } hit:
                    shapes.Add(Place(item.Kind == "hit" ? "hit" : "other", item.Start, HitFlash, hit.Area, 0, 0, 0));
                    break;
                case "warning" when item.Hit is { Area.Shape: not BossAreaShape.None } hit:
                    shapes.Add(Place("warning", item.Start, Math.Max(item.Duration, 0.2f), hit.Area, 0, 0, 0));
                    break;
                case "projectile" when item.Hit is { } spawn && item.Projectile is { } projectile:
                    var at = item.Launch is { } launch
                        ? new BossGroundShape("projectile", item.Start, 0, spawn.Area, launch.X, launch.Y, launch.Angle)
                        : Place("projectile", item.Start, 0, spawn.Area, 0, 0, 0);
                    // A missile's hit lands wherever its flight takes it, which is not a place on the ground to mark.
                    if (projectile.Kind != "FixArea") break;
                    AddLandings(projectile, at.Start, at.X, at.Y, at.Angle);
                    foreach (var child in item.Spawns ?? [])
                        if (child.Projectile is { Kind: "FixArea" } fixedArea)
                            AddLandings(fixedArea, item.Start + child.Delay, child.X, child.Y, child.Angle);
                    break;
            }
        }
        return shapes.OrderBy(shape => shape.Start).ToArray();

        void AddLandings(BossProjectile area, float start, float x, float y, float angle)
        {
            foreach (var landing in area.Hits)
            {
                if (landing.Hit.Area.Shape == BossAreaShape.None || landing.Hit.Kind is BossHitKind.Projectile or BossHitKind.Summon) continue;
                if (area.Lifetime is { } limit && landing.Delay > limit + .0001f) continue;
                var length = (landing.Repeats - 1) * landing.Interval;
                if (area.Lifetime is { } end && landing.Interval > 0)
                    length = Math.Min(length, MathF.Floor((end - landing.Delay + .0001f) / landing.Interval) * landing.Interval);
                shapes.Add(Place(landing.Hit.Kind == BossHitKind.Damage ? "hit" : "other", start + landing.Delay,
                    HitFlash + length, landing.Hit.Area, x, y, angle));
            }
        }
    }

    // The area turns by its own angle within the frame it is placed in (the boss's, or a projectile's), and its offset
    // is along and across the way it then points: rows that share an offset and differ in angle make a ring around
    // the boss, and a rectangle offset by half its length lies centred on it at any angle.
    internal static BossGroundShape Place(string kind, float start, float duration, BossHitArea area, float x, float y, float angle)
    {
        var facing = angle + area.OffsetAngle;
        var (sin, cos) = MathF.SinCos(facing * MathF.PI / 180);
        return new BossGroundShape(kind, start, duration, area,
            x + area.OffsetX * cos - area.OffsetY * sin, y + area.OffsetX * sin + area.OffsetY * cos, facing);
    }
}
