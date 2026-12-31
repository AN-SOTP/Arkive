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
            var stages = new List<BossAttackStage>(action.Stages.Count);
            for (var variant = 0; variant < action.VariantStarts.Count; variant++)
            {
                var start = action.VariantStarts[variant];
                var end = variant + 1 < action.VariantStarts.Count ? action.VariantStarts[variant + 1] : action.Stages.Count;
                var block = Enumerable.Range(start, end - start)
                    .Select(i => ReadStage(action.Stages[i].ForPlayback(), i, start, end, hits, decals, projectiles)).ToArray();
                stages.AddRange(WithWarnings(block));
            }
            var (title, number) = BossAttackTitles.Read(action.Name);
            attacks.Add(new BossAttack(action.Id, action.Name, title, number, stages) { VariantStarts = action.VariantStarts });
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
            if (notify.Disabled && notify.Kind == "Effect") continue;
            if (notify.SkillEffectId is { } id) hits.Add(id);
            if (notify.Decal is { } decal)
            {
                hits.Add(decal.SkillEffectId);
                decals.Add(decal.DecalId);
            }
        }
        return (hits, decals);
    }

    // An action can use one table row for a whole sweep. Apply the turn to
    // this use only. The ground projection will rotate the local offset too.
    // Projectiles take their turn separately at launch.
    private static BossHit TurnArea(BossHit row, int turn) =>
        turn % 360 == 0 || row.Area.Shape == BossAreaShape.None ? row :
            row with { Area = row.Area with { OffsetAngle = row.Area.OffsetAngle + turn } };

    private static BossHitArea Footprint(BossHitArea area)
    {
        // A centred circle has no heading. Otherwise -45 and 315 land in
        // the same place even when the decal and the hit use different rows.
        var angle = area is { Shape: BossAreaShape.Circle, OffsetX: 0, OffsetY: 0 } ? 0 : area.OffsetAngle % 360;
        if (angle < 0) angle += 360;
        return area.OffsetAngle == angle ? area : area with { OffsetAngle = angle };
    }

    // Marks each hit the boss deals itself with whether one of the attack's warnings draws it. A warning names the row
    // whose area it draws: the hit's own, or one made for the decal with the same shape, size and place. Warnings and
    // hits are matched across the whole attack, since a warning often shows in the stage before its hit.
    private static BossAttackStage[] WithWarnings(BossAttackStage[] stages)
    {
        var warnings = stages.SelectMany(stage => stage.Events).Where(item => item.Kind == "warning" && item.Hit is not null)
            .ToLookup(item => Footprint(item.Hit!.Area));
        return stages.Select(stage => stage with
        {
            Events = stage.Events.Select(item =>
            {
                if (item.Kind != "hit" || item.Hit is not { Kind: BossHitKind.Damage, Area.Shape: not BossAreaShape.None } hit) return item;
                var drawing = warnings[Footprint(hit.Area)].ToArray();
                if (drawing.Length == 0) return item with { Warned = false };
                return item with
                {
                    Warned = true,
                    Modes = drawing.Any(warning => warning.Modes is null) ? null : drawing.SelectMany(warning => warning.Modes!).Distinct().Order().ToArray(),
                };
            }).ToArray(),
        }).ToArray();
    }

    private static BossAttackStage ReadStage(SkillActionStage stage, int index, int start, int end, Func<long, BossHit?> hits,
        Func<int, (string Description, string Look)?> decals, Func<long, BossProjectile?> projectiles)
    {
        var events = new List<BossAttackEvent>();
        foreach (var notify in stage.Notifies)
        {
            // Different outcomes can contain the same projectile rows, individually enabled
            // for the directions that failed (e.g. Kazeros's three damage checks).
            if (notify.Disabled && notify.Kind == "Effect") continue;
            if (notify.SkillEffectId is { } id && hits(id) is { } hit)
            {
                var kind = hit.Kind switch
                {
                    BossHitKind.Damage => "hit",
                    BossHitKind.Projectile => "projectile",
                    BossHitKind.Summon => "summon",
                    _ => "effect",
                };
                var projectile = hit.Kind == BossHitKind.Projectile ? projectiles(hit.Reference) : null;
                var launch = projectile?.Kind is "Missile" or "Trace" or "FixArea"
                    ? BossLaunch.From(hit, projectile.Kind, notify.EffectAngle, index, events.Count) : null;
                List<BossSpawn>? spawns = projectile?.Kind == "FixArea" ? [] : null;
                events.Add(new BossAttackEvent(kind, notify.Start, notify.Duration)
                {
                    Hit = kind is "hit" or "effect" ? TurnArea(hit, notify.EffectAngle) : hit,
                    Projectile = projectile,
                    Launch = launch,
                    Effects = projectile is null ? [] : ProjectileEffects.Place(projectile, hit.Area, projectiles, launch, spawns),
                    Spawns = hit.Kind == BossHitKind.Summon ? [BossSpawn.Summon(hit)] : spawns is { Count: > 0 } ? spawns : null,
                });
            }
            else if (notify.Decal is { } decal && hits(decal.SkillEffectId) is { } shape)
            {
                // The decal's own fade times say how long it shows; when it gives none, the notify's length does.
                var time = decal.FadeIn + decal.Time + decal.FadeOut;
                var look = decals(decal.DecalId);
                events.Add(new BossAttackEvent("warning", notify.Start, decal.Time > 0 ? time : Math.Max(notify.Duration, time))
                {
                    Hit = TurnArea(shape, notify.EffectAngle),
                    Decal = look?.Look is { Length: > 0 } named ? named : $"decal {decal.DecalId}",
                    DecalName = look?.Description,
                    // The developers name these decals "저스트 가드 전용데칼": for Just Guard only.
                    JustGuard = look?.Description.Contains("저스트 가드", StringComparison.Ordinal) == true,
                    Modes = decal.Modes.Count > 0 ? decal.Modes : null,
                });
            }
            else if (notify.Branch is { } branch)
            {
                // Some conditions point one past the variant. Never follow that index into the next variant.
                // File order need not be playback order. A turn can jump over its opposite
                // and an appended windup can return to an earlier release stage.
                var nextIndex = stage.NextStage is > 0 ? stage.NextStage.Value : index - start + 1;
                int[] stages = branch.IsNext
                    ? (nextIndex < end - start && nextIndex != index - start ? [start + nextIndex] : [])
                    : branch.Stages
                    .Where(target => target >= -1 && target <= end - start)
                    .Select(target => target == end - start ? BossAttackEvent.EndVariant : target < 0 ? -1 : start + target).ToArray();
                var valid = branch.IsNext || stages.Length == branch.Stages.Count;
                var hasFallback = false;
                if (valid && branch.Otherwise is { } other && other >= 0 && other < end - start &&
                    !stages.Contains(start + other))
                {
                    stages = [.. stages, start + other];
                    hasFallback = true;
                }
                events.Add(new BossAttackEvent("move", notify.Start, 0)
                {
                    Condition = branch.Condition,
                    HasFallback = hasFallback,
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
        // Several copies of one summon at the same instant can be assigned different targets by the server.
        var repeated = events.Where(e => e is { Kind: "summon", Spawns: [{ PositionKnown: true }] })
            .GroupBy(e => (e.Start, e.Hit!.Id)).Where(group => group.Count() > 1).Select(g => g.Key).ToHashSet();
        if (repeated.Count > 0)
            for (var i = 0; i < events.Count; i++)
                if (events[i] is { Kind: "summon", Hit: { } hit, Spawns: [var spawn] } e && repeated.Contains((e.Start, hit.Id)))
                    events[i] = e with { Spawns = [spawn with { PositionKnown = false }] };
        if (stage.NextStage is { } next && next > index - start && next < end - start && stage.Duration > 0 &&
            !events.Any(item => item.Kind == "move"))
            events.Add(new BossAttackEvent("move", stage.Duration, 0) { Condition = "Next", Stages = [start + next] });
        var anim = stage.Notifies.FirstOrDefault(notify => notify.Kind == "Anim" && notify.Asset is not null)?.Asset;
        var visualEnd = stage.Notifies.Where(n => n.IsPlaybackParticle)
            .Select(n => n.Start + Math.Max(0.6f, n.Duration)).DefaultIfEmpty().Max();
        return new BossAttackStage(index, stage.Name, stage.Duration, anim, events.OrderBy(item => item.Start).ToArray())
        {
            VisualEnd = Math.Max(visualEnd, events.SelectMany(e => e.Effects.Select(f =>
                e.Start + f.Delay + Math.Max(.8f, f.Duration))).DefaultIfEmpty().Max()),
        };
    }

    private const string ClassPrefix = "CEFSequenceSummons";
    private const string ProjectilePrefix = ClassPrefix + "Projectile";
    private const string ActionPrefix = ClassPrefix + "Action";
    private const string HitAction = ActionPrefix + "SkillEffect";
    private const string TimerAction = ActionPrefix + "Timer";

    // One action of a projectile's list. A timer holds further actions and plays them after its delay, Count times
    // Interval seconds apart; End is where the action's bytes stop, or -1 for kinds whose length Arkive does not know.
    private sealed record ProjectileAction(string Name, int NameEnd, int End)
    {
        public long Row { get; init; }
        public SkillActionNotify? Particle { get; init; }
        public IReadOnlyList<ProjectileAction> Children { get; init; } = [];
        public float Delay { get; init; }
        public int Count { get; init; } = 1;
        public float Interval { get; init; }
        public bool TimerRead { get; init; } = true;
    }

    /// <summary>
    /// Reads a projectile file (Common_Extra/XMLData/Projectile/ID.loa in data1.lpk): its kind, how it flies and the hits
    /// it deals. The file lists actions, each a class name, the number of actions it holds, those actions, six fixed
    /// values and then its own: a hit (ActionSkillEffect) names its row; a timer (ActionTimer) holds the actions it
    /// delays and gives the delay, how many times it plays them and the seconds between. Hits outside any timer land
    /// when the projectile appears (a FixArea) or when it meets someone (a Missile).
    /// </summary>
    /// <param name="hits">The hit rows by id; rows it can't find are left out.</param>
    public static BossProjectile? ReadProjectile(long id, ReadOnlySpan<byte> data, Func<long, BossHit?> hits)
    {
        var classes = Classes(data);
        if (classes.Count == 0 || !classes[0].Name.StartsWith(ProjectilePrefix, StringComparison.Ordinal)) return null;
        var kind = classes[0].Name[ProjectilePrefix.Length..];
        var actions = classes.Where(item => item.Name.StartsWith(ActionPrefix, StringComparison.Ordinal)).ToArray();
        var result = new List<BossProjectileHit>();
        var effects = new List<ProjectileEffect>();
        var timed = false;
        var certain = true;
        var nestedRepeats = 256;
        var index = 0;
        while (index < actions.Length)
            Collect(ParseAction(data, actions, ref index), 0, 1, 0);
        var (speed, lifetime) = actions.Length > 0 ? Flight(data, actions[0].Start) : (null, null);
        if (kind == "Trace" && actions.Length > 0 && lifetime is null)
        {
            // Trace may store extra target options between the flight fields and the action count.
            foreach (var extra in new[] { 4, 8 })
            {
                var first = actions[0].Start - extra;
                if (first < 44 || BinaryPrimitives.ReadInt32LittleEndian(data[(first - 16)..]) != 0) continue;
                (speed, lifetime) = Flight(data, first);
                if (lifetime is not null) break;
            }
        }
        if (actions.Length > 0 && lifetime is { } flightTime && (kind == "Missile" || kind == "Trace" && speed > 0))
        {
            var slots = SkillActionReader.ProjectileParticles(data[..actions[0].Start]);
            if (slots is [var launch, var impact, _])
            {
                if (launch is not null) effects.Add(new(launch, 0, 1, 0));
                if (kind == "Missile" && impact is not null) effects.Add(new(impact, flightTime, 1, 0));
                var tail = SkillActionReader.ProjectileParticles(data[actions[^1].End..]);
                if (tail.Count > (actions[^1].Name == ActionPrefix + "CreateFX" ? 1 : 0) && tail[^1] is { } loop)
                {
                    if (kind == "Missile") effects.Add(new(loop, 0, 1, 0));
                    else if (loop.Asset?.Contains("Start", StringComparison.OrdinalIgnoreCase) == true)
                        effects.Add(new(loop, 0, 1, 0) { AtOrigin = true });
                }
            }
        }
        return new BossProjectile(id, kind, result.OrderBy(hit => hit.Delay).ToArray(), timed)
        {
            Speed = speed, Lifetime = lifetime, Certain = certain, Effects = effects,
        };

        void Collect(ProjectileAction action, float delay, int repeats, float interval)
        {
            if (action.Particle is { } particle)
                effects.Add(new ProjectileEffect(particle, delay, repeats, interval));
            if (action.Name == HitAction)
            {
                if (hits(action.Row) is { } hit) result.Add(new BossProjectileHit(delay, hit) { Repeats = repeats, Interval = interval });
                return;
            }
            if (action.Name != TimerAction) return;
            timed = true;
            certain &= action.TimerRead;
            if (repeats > 1 && action.Count > 1)
            {
                // Two independent cadences cannot be represented by a single repeat interval.
                for (var i = 0; i < repeats; i++)
                {
                    if (nestedRepeats-- <= 0) { certain = false; break; }
                    foreach (var child in action.Children)
                        Collect(child, delay + i * interval + action.Delay, action.Count, action.Interval);
                }
                return;
            }
            foreach (var child in action.Children)
                Collect(child, delay + action.Delay, action.Count > 1 ? action.Count : repeats, action.Count > 1 ? action.Interval : interval);
        }
    }

    private static ProjectileAction ParseAction(ReadOnlySpan<byte> data, (int Start, int End, string Name)[] actions, ref int index, int depth = 0)
    {
        var (_, end, name) = actions[index++];
        if (name == ActionPrefix + "CreateFX")
        {
            var next = index < actions.Length ? actions[index].Start : data.Length;
            return new ProjectileAction(name, end, -1) { Particle = SkillActionReader.ProjectileParticles(data[end..next]).FirstOrDefault() };
        }
        if (name == HitAction)
            return new ProjectileAction(name, end, end + 40) { Row = end + 36 <= data.Length ? BinaryPrimitives.ReadInt32LittleEndian(data[(end + 32)..]) : 0 };
        if (name != TimerAction) return new ProjectileAction(name, end, -1);
        var count = end + 4 <= data.Length ? BinaryPrimitives.ReadInt32LittleEndian(data[end..]) : 0;
        var children = new List<ProjectileAction>();
        for (var child = 0; child < count && count <= 64 && depth < 24 && index < actions.Length; child++)
            children.Add(ParseAction(data, actions, ref index, depth + 1));
        // The timer's own values follow its last action: straight after it when its length is known, otherwise
        // somewhere before the next action of the list.
        var last = children.Count > 0 ? children[^1].End : end + 4;
        var tail = last >= 0 && IsTimerTail(data, last) ? last : -1;
        if (tail < 0)
        {
            var from = (children.Count > 0 ? LastNameEnd(children[^1]) : end) + 28;
            var to = index < actions.Length ? actions[index].Start : data.Length;
            for (var at = from; at + 40 <= to && tail < 0; at++)
                if (IsTimerTail(data, at)) tail = at;
        }
        if (tail < 0) return new ProjectileAction(name, end, -1) { Children = children, TimerRead = false };
        return new ProjectileAction(name, end, tail + 40)
        {
            Children = children,
            Delay = BinaryPrimitives.ReadSingleLittleEndian(data[(tail + 24)..]),
            Count = BinaryPrimitives.ReadInt32LittleEndian(data[(tail + 28)..]),
            Interval = BinaryPrimitives.ReadSingleLittleEndian(data[(tail + 32)..]),
        };
    }

    private static int LastNameEnd(ProjectileAction action) => action.Children.Count > 0 ? LastNameEnd(action.Children[^1]) : action.NameEnd;

    // A timer's values: the six every action has (0 1 1 1 1 0), then its delay, its count, its interval and a flag.
    private static bool IsTimerTail(ReadOnlySpan<byte> data, int at)
    {
        if (at < 0 || at + 40 > data.Length) return false;
        ReadOnlySpan<int> fixedValues = [0, 1, 1, 1, 1, 0];
        for (var index = 0; index < fixedValues.Length; index++)
            if (BinaryPrimitives.ReadInt32LittleEndian(data[(at + 4 * index)..]) != fixedValues[index]) return false;
        var delay = BinaryPrimitives.ReadSingleLittleEndian(data[(at + 24)..]);
        var count = BinaryPrimitives.ReadInt32LittleEndian(data[(at + 28)..]);
        var interval = BinaryPrimitives.ReadSingleLittleEndian(data[(at + 32)..]);
        var flag = BinaryPrimitives.ReadInt32LittleEndian(data[(at + 36)..]);
        return delay is >= 0 and <= 3600 && count is >= 1 and <= 100_000 && interval is >= 0 and <= 3600 && flag is 0 or 1;
    }

    // Ten values sit before a projectile's first list of actions; the sixth is how long it lives and the seventh how
    // fast it flies (game units a second). Files that hold something else there are not read.
    private static (float? Speed, float? Lifetime) Flight(ReadOnlySpan<byte> data, int firstAction)
    {
        var at = firstAction - 44;
        if (at < 0) return (null, null);
        var lifetime = BinaryPrimitives.ReadSingleLittleEndian(data[(at + 20)..]);
        var speed = BinaryPrimitives.ReadInt32LittleEndian(data[(at + 24)..]);
        var scale = BinaryPrimitives.ReadSingleLittleEndian(data[at..]);
        if (scale is not (>= 0.05f and <= 20) || lifetime is not (> 0 and <= 600) || !float.IsNormal(lifetime) ||
            speed is < 0 or > 100_000) return (null, null);
        return (speed, lifetime);
    }

    // The projectile's class names in file order: "CEFSequenceSummons…" strings with their length before them.
    private static List<(int Start, int End, string Name)> Classes(ReadOnlySpan<byte> data)
    {
        var found = new List<(int, int, string)>();
        var prefix = "CEFSequenceSummons"u8;
        var from = 4;
        while (from < data.Length)
        {
            var next = data[from..].IndexOf(prefix);
            if (next < 0) break;
            var at = from + next;
            var length = BinaryPrimitives.ReadInt32LittleEndian(data[(at - 4)..]);
            if (length is > 18 and < 96 && at + length <= data.Length && data[at + length - 1] == 0)
            {
                found.Add((at - 4, at + length, System.Text.Encoding.ASCII.GetString(data.Slice(at, length - 1))));
                from = at + length;
            }
            else from = at + prefix.Length;
        }
        return found;
    }
}
