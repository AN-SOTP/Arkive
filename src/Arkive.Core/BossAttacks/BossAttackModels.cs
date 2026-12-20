using System.Text.Json.Serialization;

namespace Arkive.Core.BossAttacks;

/// <summary>The shape of a hit's area (EFTable_SkillEffect AreaType).</summary>
public enum BossAreaShape
{
    None = 0,
    Circle = 1,
    Rectangle = 2,
    Fan = 3,
}

/// <summary>
/// Where a hit lands, in game units (100 = 1 m) in the frame of whoever deals it: X forward, Y to the right, angles in
/// degrees clockwise seen from above (90 is to the right). The shape is turned by its angle first and its offset is
/// then along and across the way it points.
/// </summary>
/// <param name="Range">A circle's or fan's radius, or a rectangle's length.</param>
/// <param name="Inner">The radius of the hole a ring or a ring-shaped fan leaves around its centre.</param>
/// <param name="Angle">A fan's width in degrees, or a rectangle's width in game units.</param>
/// <param name="OffsetAngle">The direction the shape points, turned from the caster's facing.</param>
/// <param name="Origin">0 when the shape is placed from the caster; another value places it from a target (1) or a spot
/// the server picks (5 and 6 give a distance), which a viewer can only show around the caster.</param>
public sealed record BossHitArea(BossAreaShape Shape, float Range, float Inner, float Angle, float OffsetX, float OffsetY,
    float OffsetAngle, int Origin)
{
    [JsonIgnore]
    public bool IsPlacedFromCaster => Origin == 0;

    /// <summary>For a spot the server picks: the two distances the row gives with its origin (often a nearest and a farthest), in game units.</summary>
    public float OriginNear { get; init; }

    public float OriginFar { get; init; }
}

/// <summary>What a hit row does (EFTable_SkillEffect Key) as far as Arkive knows.</summary>
public enum BossHitKind
{
    /// <summary>Deals damage (Key 1 and 2).</summary>
    Damage,

    /// <summary>Starts a projectile (Key 12): a missile, or an area that hits later.</summary>
    Projectile,

    /// <summary>Brings in another NPC (Key 15).</summary>
    Summon,

    /// <summary>Puts a status on (Key 7; the status is a row of EFTable_SkillBuff).</summary>
    Status,

    /// <summary>Takes a status off (Key 8).</summary>
    StatusRemoved,

    /// <summary>Anything else: a status, a mark, a check the server makes.</summary>
    Other,
}

/// <summary>One row of EFTable_SkillEffect, the part of it a viewer shows.</summary>
/// <param name="Key">The row's own type number.</param>
/// <param name="Power">The low end of the damage coefficient for a damage hit, otherwise the row's first value.</param>
/// <param name="Reference">What the row points at: a projectile's file, a summoned NPC, a status.</param>
public sealed record BossHit(long Id, int Key, BossHitKind Kind, long Power, long Reference, BossHitArea Area, int HitType)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int OffsetAngleRandom { get; init; }

    [JsonIgnore]
    public BossSummonOffset? Summon { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int SpawnPoint { get; init; }
}

public sealed record BossSummonOffset(float Forward, float Right, float Facing);

public sealed record BossActor(string Model, string ActionFile, float Scale, int Skill);

public sealed record BossLaunch(float X, float Y, float Angle, int Turn, int Seed)
{
    internal static BossLaunch From(BossHit hit, string kind, int turn, int stage, int ordinal)
    {
        // Volley rows can already contain a ring of distinct offsets. The notify turns the shot, not the ring.
        var area = hit.Area;
        var seed = unchecked((int)hit.Id * 397 ^ stage * 65537 ^ ordinal);
        if (kind == "FixArea")
        {
            var at = BossAttackGround.Place("projectile", 0, 0, area, 0, 0, 0);
            return new(at.X, at.Y, at.Angle + turn, turn, seed);
        }
        return new(area.OffsetX, area.OffsetY, area.OffsetAngle + turn, turn, seed);
    }
}

/// <summary>
/// One hit a projectile deals, <paramref name="Delay"/> seconds after it appears (0 for a missile's hit, which lands
/// when it meets someone).
/// </summary>
public sealed record BossProjectileHit(float Delay, BossHit Hit)
{
    /// <summary>How many times the hit lands; a lasting area hits again and again.</summary>
    public int Repeats { get; init; } = 1;

    /// <summary>Seconds between its repeats.</summary>
    public float Interval { get; init; }
}

/// <summary>
/// A projectile: a "FixArea" stays where it appears and hits there (often after a delay), a "Missile" flies off from
/// there and hits what it meets, a "Grenade" is thrown to a spot and a "Trace" follows its target.
/// </summary>
/// <param name="Delayed">Whether timers delay its hits.</param>
public sealed record BossProjectile(long Id, string Kind, IReadOnlyList<BossProjectileHit> Hits, bool Delayed)
{
    [JsonIgnore]
    public IReadOnlyList<ProjectileEffect> Effects { get; init; } = [];

    /// <summary>How fast it flies, in game units a second; null when the file does not say where Arkive looks.</summary>
    public float? Speed { get; init; }

    /// <summary>How many seconds it lasts.</summary>
    public float? Lifetime { get; init; }

    /// <summary>False when one of its timers could not be read, so some delays are missing.</summary>
    public bool Certain { get; init; } = true;
}

/// <summary>What happens at one moment of an attack.</summary>
/// <param name="Kind">hit, projectile, summon, effect (another kind of hit row), warning (a ground decal),
/// counter (a counter window), stagger (a stagger check), move (the attack moves on).</param>
/// <param name="Start">Seconds from the start of its stage.</param>
/// <param name="Duration">Seconds it lasts, for warnings and windows.</param>
public sealed record BossAttackEvent(string Kind, float Start, float Duration)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BossSpawn>? Spawns { get; init; }

    [JsonIgnore]
    public IReadOnlyList<PlacedEffect> Effects { get; init; } = [];

    public BossHit? Hit { get; init; }

    /// <summary>The projectile a projectile event starts. In JSON the event gives its id and the projectiles are listed once, apart.</summary>
    [JsonIgnore]
    public BossProjectile? Projectile { get; init; }

    public long? ProjectileId => Projectile?.Id;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BossLaunch? Launch { get; init; }

    /// <summary>A warning's decal look as the game names it (Circle, Ractangle2, FanShape...).</summary>
    public string? Decal { get; init; }

    /// <summary>A warning decal's developers' (Korean) description.</summary>
    public string? DecalName { get; init; }

    /// <summary>Whether a warning uses one of the decals the game keeps for attacks to Just Guard (the yellow ones).</summary>
    public bool JustGuard { get; init; }

    /// <summary>
    /// For a warning: the game modes it is listed for (see <see cref="Arkive.Core.Skills.SkillActionDecal.Modes"/>);
    /// null when it has no list and shows in every mode. For a hit with <see cref="Warned"/>: the modes its warnings
    /// are listed for, null when one of them shows in every mode.
    /// </summary>
    public IReadOnlyList<int>? Modes { get; init; }

    /// <summary>
    /// For a hit the boss deals itself: whether one of the attack's ground warnings draws its area (the warning names
    /// the hit's own row, or a row with the same shape, size and place). Null for other events and for what a
    /// projectile hits, which the server places.
    /// </summary>
    public bool? Warned { get; init; }

    /// <summary>For a move: the condition (Next, ChangeTarget, SkillEffectHit, MultipleProbability...).</summary>
    public string? Condition { get; init; }

    /// <summary>The last option is the destination when no listed test passes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasFallback { get; init; }

    public const int EndVariant = -2;

    /// <summary>
    /// For a move: the stages it can go to, -1 for staying until the stage ends, -2 for the variant boundary; empty when Arkive does not read
    /// where. A single condition gives the stage for when it holds first, then the one for when it does not.
    /// </summary>
    public IReadOnlyList<int>? Stages { get; init; }

    /// <summary>For a move: each target's chance, when the move is random.</summary>
    public IReadOnlyList<int>? Chances { get; init; }
}

/// <summary>One stage of an attack: an animation and what happens while it plays, until the attack moves on.</summary>
/// <param name="Duration">The stage's full length.</param>
/// <param name="Anim">The animation it plays (Att_Battle_3_01).</param>
public sealed record BossAttackStage(int Index, string Name, float Duration, string? Anim, IReadOnlyList<BossAttackEvent> Events)
{
    public float VisualEnd { get; init; }

    /// <summary>The stage's move to another stage (the game gives a stage one at most); null when the attack ends with this stage.</summary>
    [JsonIgnore]
    public BossAttackEvent? Exit => Events.Where(item => item.Kind == "move").OrderBy(item => item.Start).FirstOrDefault();

    /// <summary>When the stage ends if its move is taken: the move's time, or its full length when it has none.</summary>
    [JsonIgnore]
    public float End => Exit?.Start ?? Duration;
}

/// <summary>A monster's attack: its id, the developers' name, a readable title and its stages.</summary>
/// <param name="Name">The developers' Korean name ("벨가르딘_3번_어검술_우측").</param>
/// <param name="Title">An English reading of the name ("No. 3 · sword technique, right"), as close as Arkive's word list gets.</param>
/// <param name="Number">The attack's number when the name gives one.</param>
public sealed record BossAttack(int Id, string Name, string Title, int? Number, IReadOnlyList<BossAttackStage> Stages)
{
    public IReadOnlyList<BossDifficulty> Difficulties { get; init; } = [];

    public IReadOnlyList<int> VariantStarts { get; init; } = [0];

    public int HitCount => Stages.Sum(stage => stage.Events.Count(item => item.Kind is "hit" or "projectile"));

    /// <summary>The hits with an area the boss deals itself, each of which either has a ground warning or has not.</summary>
    public int DirectHits => Hits().Count();

    /// <summary>Of <see cref="DirectHits"/>: those a warning that shows in every game mode draws.</summary>
    public int WarnedHits => Hits().Count(item => item.Warned == true && item.Modes is null);

    /// <summary>Of <see cref="DirectHits"/>: those only warnings listed for some game modes draw.</summary>
    public int ModeWarnedHits => Hits().Count(item => item.Warned == true && item.Modes is not null);

    /// <summary>The game modes this attack's listed warnings name, in order; empty when none has a list.</summary>
    public IReadOnlyList<int> WarningModes => Stages.SelectMany(stage => stage.Events).Where(item => item.Kind == "warning")
        .SelectMany(item => item.Modes ?? []).Distinct().Order().ToArray();

    private IEnumerable<BossAttackEvent> Hits() => Stages.SelectMany(stage => stage.Events).Where(item => item.Warned is not null);
}

/// <summary>A boss (or one of its forms) whose attacks the viewer can show.</summary>
/// <param name="ActionFile">Its action file in data3.lpk (MN_CNBG_00), which holds its attacks.</param>
/// <param name="Model">The NPC table's model look (EFDLCHAR_MN_CNBG_00.MN_CNBG_00).</param>
/// <param name="Grade">The NPC table's grade: 6 and up are bosses, 10 most raid bosses.</param>
public sealed record BossEntry(string Name, string ActionFile, string Model, int Grade, IReadOnlyList<long> NpcIds)
{
    /// <summary>The other names NPCs that use the action file go by (a test NPC, another form), for searching.</summary>
    public IReadOnlyList<string> OtherNames { get; init; } = [];
}

/// <summary>An action file's attacks with the projectiles they start, each listed once.</summary>
public sealed record BossAttackSet(IReadOnlyList<BossAttack> Attacks, IReadOnlyDictionary<long, BossProjectile> Projectiles)
{
    public static BossAttackSet Of(IReadOnlyList<BossAttack> attacks) => new(attacks,
        attacks.SelectMany(attack => attack.Stages).SelectMany(stage => stage.Events).SelectMany(ProjectilesOf)
            .DistinctBy(projectile => projectile.Id).ToDictionary(projectile => projectile.Id));

    private static IEnumerable<BossProjectile> ProjectilesOf(BossAttackEvent item)
    {
        if (item.Projectile is not null) yield return item.Projectile;
        if (item.Spawns is null) yield break;
        foreach (var spawn in item.Spawns)
            if (spawn.Projectile is not null) yield return spawn.Projectile;
    }
}
