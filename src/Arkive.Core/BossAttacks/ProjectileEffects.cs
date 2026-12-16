using System.Text.Json.Serialization;
using Arkive.Core.Skills;

namespace Arkive.Core.BossAttacks;

public sealed record ProjectileEffect(SkillActionNotify Particle, float Delay, int Repeats, float Interval)
{
    public bool AtOrigin { get; init; }
}

public sealed record PlacedEffect(SkillActionNotify Particle, float Delay, float X, float Y, float Angle, float Duration, float Speed)
{
    public float? TraceAge { get; init; }
}

public sealed record BossSpawn(float Delay, BossHit Hit, float X, float Y, float Angle, bool PositionKnown,
    [property: JsonIgnore] BossProjectile? Projectile)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FixedWorld { get; init; }

    internal static BossSpawn Summon(BossHit hit, float delay = 0, float x = 0, float y = 0, float angle = 0, bool known = true)
    {
        var at = BossAttackGround.Place("summon", delay, 0, hit.Area, x, y, angle);
        if (hit.Summon is not { } offset) return new(delay, hit, at.X, at.Y, at.Angle, false, null);
        // Spawn offsets use the parent's axes, independently of the new actor's facing.
        var (sin, cos) = MathF.SinCos(at.Angle * MathF.PI / 180);
        return new(delay, hit, at.X + offset.Forward * cos - offset.Right * sin,
            at.Y + offset.Forward * sin + offset.Right * cos, at.Angle + offset.Facing, known && hit.Area.IsPlacedFromCaster, null);
    }
}

internal static class ProjectileEffects
{
    public const int MaxDepth = 4;

    public static IReadOnlyList<PlacedEffect> Place(BossProjectile root, BossHitArea origin, Func<long, BossProjectile?> lookup,
        BossLaunch? launch = null, List<BossSpawn>? spawns = null)
    {
        var result = new List<PlacedEffect>();
        var ancestors = new HashSet<long>();
        var remaining = 256;
        Visit(root, launch is null ? BossAttackGround.Place("projectile", 0, 0, origin, 0, 0, 0)
            : new BossGroundShape("projectile", 0, 0, origin, launch.X, launch.Y, launch.Angle), origin.IsPlacedFromCaster);
        return result;

        void Visit(BossProjectile projectile, BossGroundShape frame, bool known, BossHit? source = null)
        {
            if (--remaining < 0 || ancestors.Count >= MaxDepth || !ancestors.Add(projectile.Id)) return;
            var (x, y, angle, start) = (frame.X, frame.Y, frame.Angle, frame.Start);
            if (source is not null) spawns?.Add(new(start, source, x, y, angle, known, projectile));
            var (sin, cos) = MathF.SinCos(angle * MathF.PI / 180);
            foreach (var effect in projectile.Effects)
            {
                var speed = !effect.AtOrigin && projectile.Kind is ("Missile" or "Trace") ? projectile.Speed ?? 0 : 0;
                for (var i = 0; i < effect.Repeats && remaining > 0; i++)
                {
                    var delay = effect.Delay + i * effect.Interval;
                    if (projectile.Lifetime is { } end && delay > end + .0001f) break;
                    var duration = effect.AtOrigin ? 0 : Math.Max(0, (projectile.Lifetime ?? 0) - delay);
                    result.Add(new(effect.Particle, start + delay, x + cos * speed * delay, y + sin * speed * delay,
                        angle, duration, duration > 0 ? speed : 0)
                    {
                        TraceAge = projectile.Kind == "Trace" && speed > 0 ? delay : null,
                    });
                    remaining--;
                }
            }
            // A missile's hit depends on a collision; only fixed areas have a known child launch time.
            if (projectile.Kind == "FixArea" && projectile.Certain)
            {
                foreach (var hit in projectile.Hits)
                {
                    if (remaining <= 0) break;
                    var child = hit.Hit.Kind == BossHitKind.Projectile ? lookup(hit.Hit.Reference) : null;
                    if (child is null && hit.Hit.Kind != BossHitKind.Summon) continue;
                    var area = hit.Hit.Area;
                    for (var i = 0; i < hit.Repeats && remaining > 0; i++)
                    {
                        var delay = hit.Delay + i * hit.Interval;
                        if (projectile.Lifetime is { } end && delay > end + .0001f) break;
                        if (child is not null)
                            Visit(child, BossAttackGround.Place("projectile", start + delay, 0, area, x, y, angle),
                                known && area.IsPlacedFromCaster, hit.Hit);
                        else
                        {
                            spawns?.Add(BossSpawn.Summon(hit.Hit, start + delay, x, y, angle, known));
                            remaining--;
                        }
                    }
                }
            }
            ancestors.Remove(projectile.Id);
        }
    }
}
