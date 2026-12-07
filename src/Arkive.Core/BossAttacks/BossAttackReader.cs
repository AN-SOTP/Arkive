using System.Buffers.Binary;
using Arkive.Core.Skills;

namespace Arkive.Core.BossAttacks;

/// <summary>
/// Turns a monster's actions (its action file in data3.lpk) into attacks a viewer can show: each stage with its
/// animation, its hits and their areas, the ground warnings it shows, the projectiles it starts and where it moves on.
/// The hits themselves are rows of EFTable_SkillEffect, looked up through <c>hits</c>.
/// </summary>
public static class BossAttackReader
{
    /// <summary>The attacks among <paramref name="actions"/>: actions with an id of their own (not STAND, MOVE...) that play an animation.</summary>
    /// <param name="hits">The hit rows by id; null when the row is missing.</param>
    /// <param name="decals">A warning decal's description and look by id; null when unknown.</param>
    /// <param name="projectiles">A projectile file's contents by id; null when the game has none.</param>
    public static IReadOnlyList<BossAttack> Read(IReadOnlyList<SkillAction> actions, Func<long, BossHit?> hits,
        Func<int, (string Description, string Look)?> decals, Func<long, BossProjectile?> projectiles)
    {
        var attacks = new List<BossAttack>();
        foreach (var action in actions)
        {
            if (action.Id < 1000 || !action.Notifies.Any(notify => notify.Kind == "Anim" && notify.Asset is not null)) continue;
            var stages = action.Stages.Select((stage, index) => ReadStage(stage, index, action.Stages.Count, hits, decals, projectiles)).ToArray();
            var (title, number) = BossAttackTitles.Read(action.Name);
            attacks.Add(new BossAttack(action.Id, action.Name, title, number, stages));
        }
        return attacks.OrderBy(attack => attack.Number ?? int.MaxValue).ThenBy(attack => attack.Id).ToArray();
    }

    /// <summary>The hit rows, decals and projectiles the actions name, so they can be read in one go.</summary>
    public static (IReadOnlySet<long> Hits, IReadOnlySet<int> Decals) References(IEnumerable<SkillAction> actions)
    {
        var hits = new HashSet<long>();
        var decals = new HashSet<int>();
        foreach (var notify in actions.SelectMany(action => action.Notifies))
        {
            if (notify.SkillEffectId is { } id) hits.Add(id);
            if (notify.Decal is { } decal)
            {
                hits.Add(decal.SkillEffectId);
                decals.Add(decal.DecalId);
            }
        }
        return (hits, decals);
    }

    private static BossAttackStage ReadStage(SkillActionStage stage, int index, int count, Func<long, BossHit?> hits,
        Func<int, (string Description, string Look)?> decals, Func<long, BossProjectile?> projectiles)
    {
        var events = new List<BossAttackEvent>();
        foreach (var notify in stage.Notifies)
        {
            if (notify.SkillEffectId is { } id && hits(id) is { } hit)
            {
                var kind = hit.Kind switch
                {
                    BossHitKind.Damage => "hit",
                    BossHitKind.Projectile => "projectile",
                    BossHitKind.Summon => "summon",
                    _ => "effect",
                };
                events.Add(new BossAttackEvent(kind, notify.Start, notify.Duration)
                {
                    Hit = hit,
                    Projectile = hit.Kind == BossHitKind.Projectile ? projectiles(hit.Reference) : null,
                });
            }
            else if (notify.Decal is { } decal && hits(decal.SkillEffectId) is { } shape)
            {
                // The decal's own fade times say how long it shows; when it gives none, the notify's length does.
                var time = decal.FadeIn + decal.Time + decal.FadeOut;
                var look = decals(decal.DecalId);
                events.Add(new BossAttackEvent("warning", notify.Start, decal.Time > 0 ? time : Math.Max(notify.Duration, time))
                {
                    Hit = shape,
                    Decal = look?.Look is { Length: > 0 } named ? named : $"decal {decal.DecalId}",
                    DecalName = look?.Description,
                });
            }
            else if (notify.Branch is { } branch)
            {
                // A plain move goes to the following stage; a condition's targets must be stages of this action.
                var stages = branch.IsNext ? (index + 1 < count ? [index + 1] : []) : branch.Stages.Where(target => target >= 0 && target < count).ToArray();
                var valid = branch.IsNext || stages.Length == branch.Stages.Count;
                events.Add(new BossAttackEvent("move", notify.Start, 0)
                {
                    Condition = branch.Condition,
                    Stages = valid ? stages : [],
                    Chances = valid ? branch.Chance : null,
                    Hit = branch.SkillEffectId is { } checkedHit ? hits(checkedHit) : null,
                });
            }
            else if (notify.Kind is "CounterAttack")
            {
                events.Add(new BossAttackEvent("counter", notify.Start, notify.Duration));
            }
            else if (notify.Kind is "Paralyzation")
            {
                events.Add(new BossAttackEvent("stagger", notify.Start, notify.Duration));
            }
        }
        var anim = stage.Notifies.FirstOrDefault(notify => notify.Kind == "Anim" && notify.Asset is not null)?.Asset;
        return new BossAttackStage(index, stage.Name, stage.Duration, anim, events.OrderBy(item => item.Start).ToArray());
    }

    private const string ProjectilePrefix = "CEFSequenceSummonsProjectile";
    private const string HitAction = "CEFSequenceSummonsActionSkillEffect";
    private const string TimerAction = "CEFSequenceSummonsActionTimer";

    /// <summary>
    /// Reads a projectile file (Common_Extra/XMLData/Projectile/ID.loa in data1.lpk): its kind and the hits it deals.
    /// Each hit action names its row 32 bytes after its class name. A hit that follows a timer gives the time it lands
    /// a little after its row, as a float; the ones without one land with the hit before them.
    /// </summary>
    /// <param name="hits">The hit rows by id; rows it can't find are left out.</param>
    public static BossProjectile? ReadProjectile(long id, ReadOnlySpan<byte> data, Func<long, BossHit?> hits)
    {
        var tokens = SkillActionReader.StringsWithOffsets(data);
        if (tokens.Count == 0 || !tokens[0].Value.StartsWith(ProjectilePrefix, StringComparison.Ordinal)) return null;
        var kind = tokens[0].Value[ProjectilePrefix.Length..];
        var result = new List<BossProjectileHit>();
        float time = 0;
        var timed = false;
        var delayed = false;
        foreach (var token in tokens)
        {
            if (token.Value == TimerAction)
            {
                timed = true;
                continue;
            }
            if (token.Value != HitAction || token.End + 36 > data.Length) continue;
            var row = BinaryPrimitives.ReadInt32LittleEndian(data[(token.End + 32)..]);
            if (timed && Delay(data, token.End) is { } delay)
            {
                time = delay;
                delayed = true;
            }
            if (hits(row) is { } hit) result.Add(new BossProjectileHit(time, hit));
        }
        return new BossProjectile(id, kind, result, delayed);
    }

    // A timed hit's delay sits 60-76 bytes after its class name, not always on a 4-byte boundary: the first float
    // there that reads as a time.
    private static float? Delay(ReadOnlySpan<byte> data, int end)
    {
        for (var offset = 60; offset <= 76 && end + offset + 4 <= data.Length; offset++)
        {
            var value = BinaryPrimitives.ReadSingleLittleEndian(data[(end + offset)..]);
            if (value is >= 0.01f and <= 60f && Math.Abs(value * 1000 - MathF.Round(value * 1000)) < 0.01f) return value;
        }
        return null;
    }
}
