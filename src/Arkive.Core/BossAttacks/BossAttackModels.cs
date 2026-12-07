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
/// degrees clockwise seen from above (90 is to the right).
/// </summary>
/// <param name="Range">A circle's or fan's radius, or a rectangle's length.</param>
/// <param name="Inner">The radius of the hole a ring or a ring-shaped fan leaves around its centre.</param>
/// <param name="Angle">A fan's width in degrees, or a rectangle's width in game units.</param>
/// <param name="OffsetAngle">The direction the shape points, turned from the caster's facing.</param>
/// <param name="Origin">0 when the shape is placed from the caster; another value places it from a target or a spot
/// the server picks, which a viewer can only show around the caster.</param>
public sealed record BossHitArea(BossAreaShape Shape, float Range, float Inner, float Angle, float OffsetX, float OffsetY,
    float OffsetAngle, int Origin)
{
    [JsonIgnore]
    public bool IsPlacedFromCaster => Origin == 0;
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

    /// <summary>Anything else: a status, a mark, a check the server makes.</summary>
    Other,
}

/// <summary>One row of EFTable_SkillEffect, the part of it a viewer shows.</summary>
/// <param name="Key">The row's own type number.</param>
/// <param name="Power">The low end of the damage coefficient for a damage hit, otherwise the row's first value.</param>
/// <param name="Reference">What the row points at: a projectile's file, a summoned NPC.</param>
public sealed record BossHit(long Id, int Key, BossHitKind Kind, long Power, long Reference, BossHitArea Area, int HitType);

/// <summary>One hit a projectile deals, some time after it appears.</summary>
public sealed record BossProjectileHit(float Delay, BossHit Hit);

/// <summary>
/// A projectile: a "FixArea" stays where it appears and hits there (often after a delay), a "Missile" flies off from
/// there and hits what it meets.
/// </summary>
/// <param name="Delayed">Whether its hits' delays come from its timers, which Arkive reads by their place in the file
/// and are less certain than an action's own times.</param>
public sealed record BossProjectile(long Id, string Kind, IReadOnlyList<BossProjectileHit> Hits, bool Delayed);

/// <summary>What happens at one moment of an attack.</summary>
/// <param name="Kind">hit, projectile, summon, effect (another kind of hit row), warning (a ground decal),
/// counter (a counter window), stagger (a stagger check), move (the attack moves on).</param>
/// <param name="Start">Seconds from the start of its stage.</param>
/// <param name="Duration">Seconds it lasts, for warnings and windows.</param>
public sealed record BossAttackEvent(string Kind, float Start, float Duration)
{
    public BossHit? Hit { get; init; }

    public BossProjectile? Projectile { get; init; }

    /// <summary>A warning's decal look as the game names it (Circle, Ractangle2, FanShape...).</summary>
    public string? Decal { get; init; }

    /// <summary>A warning decal's developers' (Korean) description.</summary>
    public string? DecalName { get; init; }

    /// <summary>For a move: the condition (Next, ChangeTarget, SkillEffectHit, MultipleProbability...).</summary>
    public string? Condition { get; init; }

    /// <summary>For a move: the stages it can go to; empty when Arkive does not read where.</summary>
    public IReadOnlyList<int>? Stages { get; init; }

    /// <summary>For a move: each target's chance, when the move is random.</summary>
    public IReadOnlyList<int>? Chances { get; init; }
}

/// <summary>One stage of an attack: an animation and what happens while it plays, until the attack moves on.</summary>
/// <param name="Duration">The stage's full length.</param>
/// <param name="Anim">The animation it plays (Att_Battle_3_01).</param>
public sealed record BossAttackStage(int Index, string Name, float Duration, string? Anim, IReadOnlyList<BossAttackEvent> Events)
{
    /// <summary>The first move to another stage, which ends this one; null when the attack ends with this stage.</summary>
    [JsonIgnore]
    public BossAttackEvent? Exit => Events.Where(item => item.Kind == "move").OrderBy(item => item.Start).FirstOrDefault();

    /// <summary>When the stage ends: its first move, or its full length.</summary>
    [JsonIgnore]
    public float End => Exit?.Start ?? Duration;
}

/// <summary>A monster's attack: its id, the developers' name, a readable title and its stages.</summary>
/// <param name="Name">The developers' Korean name ("벨가르딘_3번_어검술_우측").</param>
/// <param name="Title">An English reading of the name ("No. 3 · sword technique, right"), as close as Arkive's word list gets.</param>
/// <param name="Number">The attack's number when the name gives one.</param>
public sealed record BossAttack(int Id, string Name, string Title, int? Number, IReadOnlyList<BossAttackStage> Stages)
{
    public int HitCount => Stages.Sum(stage => stage.Events.Count(item => item.Kind is "hit" or "projectile"));
}

/// <summary>A boss (or one of its forms) whose attacks the viewer can show.</summary>
/// <param name="ActionFile">Its action file in data3.lpk (MN_CNBG_00), which holds its attacks.</param>
/// <param name="Model">The NPC table's model look (EFDLCHAR_MN_CNBG_00.MN_CNBG_00).</param>
/// <param name="Grade">The NPC table's grade: 6 and up are bosses, 10 most raid bosses.</param>
public sealed record BossEntry(string Name, string ActionFile, string Model, int Grade, IReadOnlyList<long> NpcIds);
