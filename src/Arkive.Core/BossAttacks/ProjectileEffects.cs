using Arkive.Core.Skills;

namespace Arkive.Core.BossAttacks;

public sealed record ProjectileEffect(SkillActionNotify Particle, float Delay, int Repeats, float Interval);
public sealed record PlacedEffect(SkillActionNotify Particle, float Delay, float X, float Y, float Angle, float Duration, float Speed);

internal static class ProjectileEffects
{
    public static IReadOnlyList<PlacedEffect> Place(BossProjectile root, BossHitArea origin, Func<long, BossProjectile?> lookup)
    {
        var result = new List<PlacedEffect>();
        var ancestors = new HashSet<long>();
        var remaining = 256;
        Visit(root, BossAttackGround.Place("projectile", 0, 0, origin, 0, 0, 0));
        return result;

        void Visit(BossProjectile projectile, BossGroundShape frame)
        {
            if (--remaining < 0 || ancestors.Count >= 4 || !ancestors.Add(projectile.Id)) return;
            var (x, y, angle, start) = (frame.X, frame.Y, frame.Angle, frame.Start);
            var speed = projectile.Kind == "Missile" ? projectile.Speed ?? 0 : 0;
            var (sin, cos) = MathF.SinCos(angle * MathF.PI / 180);
            foreach (var effect in projectile.Effects)
            {
                for (var i = 0; i < effect.Repeats && remaining > 0; i++)
                {
                    var delay = effect.Delay + i * effect.Interval;
                    if (projectile.Lifetime is { } end && delay > end + .0001f) break;
                    var duration = Math.Max(0, (projectile.Lifetime ?? 0) - delay);
                    result.Add(new(effect.Particle, start + delay, x + cos * speed * delay, y + sin * speed * delay,
                        angle, duration, duration > 0 ? speed : 0));
                    remaining--;
                }
            }
            // A missile's hit depends on a collision; only fixed areas have a known child launch time.
            if (projectile.Kind == "FixArea")
            {
                foreach (var hit in projectile.Hits)
                {
                    if (remaining <= 0) break;
                    if (hit.Hit.Kind != BossHitKind.Projectile || lookup(hit.Hit.Reference) is not { } child) continue;
                    var area = hit.Hit.Area;
                    for (var i = 0; i < hit.Repeats && remaining > 0; i++)
                    {
                        var delay = hit.Delay + i * hit.Interval;
                        if (projectile.Lifetime is { } end && delay > end + .0001f) break;
                        Visit(child, BossAttackGround.Place("projectile", start + delay, 0, area, x, y, angle));
                    }
                }
            }
            ancestors.Remove(projectile.Id);
        }
    }
}
