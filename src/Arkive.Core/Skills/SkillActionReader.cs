using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json.Serialization;

namespace Arkive.Core.Skills;

/// <summary>A named value a skill hands to an effect it starts (Color, Size, Lifetime, Alpha, Spawn...).</summary>
public sealed record SkillEffectParameter(string Name, int Type, float Value, float X, float Y, float Z)
{
    public bool IsVector => Type == 3;
}

/// <summary>One event of a skill stage: an animation, an effect, a sound, a camera shake...</summary>
/// <param name="Kind">The notify class without its prefix, e.g. PlayParticleEffect, Anim, AKEvent.</param>
/// <param name="Start">Seconds after the stage starts.</param>
/// <param name="Duration">Seconds the event lasts; 0 for one-shot events.</param>
/// <param name="Asset">The particle system, animation or sound event it uses ("FX_PC_DDK_03.Par_S_DDK_NotosCrash_01").</param>
/// <param name="Socket">The socket or bone an effect follows, when it names one.</param>
public sealed record SkillActionNotify(
    string Kind,
    float Start,
    float Duration,
    string? Name,
    string? Asset,
    string? Socket,
    IReadOnlyList<SkillEffectParameter> Parameters)
{
    public string? TrailTrack { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool LoopAnimation { get; init; }
    // Stance selectors contain multiple alternatives. Never pass them off as a single active Anim.
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string> StanceCandidates { get; init; } = [];
    public string? ParticlePath { get; init; }
    public IReadOnlyList<int> MeshParts { get; init; } = [];
    public bool HideParts { get; init; }
    public bool HideActor { get; init; }
    public bool IsParticle => Kind is "PlayParticleEffect" or "PlayCameraParticleEffect" || TrailTrack != null;

    [JsonIgnore]
    public (LookWeapon Weapon, string Clip)? Mount { get; init; }

    public bool IsCamera => Kind == "PlayCameraParticleEffect";

    // Editors still need disabled records (often a superseded take at the very same time and socket).
    [JsonIgnore, MemberNotNullWhen(true, nameof(Asset))]
    public bool IsPlaybackParticle => IsParticle && !IsCamera && !Disabled && Asset is not null;

    /// <summary>An effect's offset from its socket (or the character) in Unreal units, when the action sets one.</summary>
    public float[]? Offset { get; init; }

    /// <summary>
    /// A second offset the action stores after the first, in Unreal units. Skills use only its Z, as a height above
    /// where the first offset puts the effect (a light at a boss's chest, three slashes one above the other); it was
    /// once read as a rotation, but its values are heights (100, 150, 200, up to 500 on the largest bosses) on effects
    /// a turn would not change, and never the quarter turns a rotation would show.
    /// </summary>
    public float[]? Lift { get; init; }

    /// <summary>
    /// The turn the action gives an effect within its socket's (or the character's) frame, as pitch, yaw and roll in
    /// degrees; null when it has none. The action stores it after the two offsets as three whole numbers in Unreal
    /// rotation units (65536 a full turn): quarter and half turns mostly, and 10, 20, 30, 45 and 60 degrees.
    /// </summary>
    public float[]? Rotation { get; init; }

    /// <summary>An effect's scale, when the action sets one.</summary>
    public float[]? Scale { get; init; }

    /// <summary>
    /// The effect set the notify belongs to (FX-00, FX-01, FX-57...), named right after the notify's own name. A skill
    /// lists the same moment's effects once per set; FX-00 is the set every character plays.
    /// </summary>
    public string? Group { get; init; }

    /// <summary>
    /// Whether the effect stays attached to its socket and follows it (UE3's bAttach). An effect that is not attached
    /// is only placed at the socket when it starts and then stays where it is in the world (dust, decals, impacts).
    /// Null when the action does not say.
    /// </summary>
    public bool? Attach { get; init; }

    // Use the caster's axes at the socket position, either once at launch or while attached.
    public bool ActorAligned { get; init; }

    /// <summary>The hit an Effect notify deals: its EFTable_SkillEffect row (shape, damage, projectile...).</summary>
    public long? SkillEffectId { get; init; }

    /// <summary>Per-use turn in degrees, after the skill effect id in a hit or decal notify.</summary>
    public int EffectAngle { get; init; }

    // Keep inactive entries in the serialized order for tools that address the original records.
    internal bool Disabled { get; init; }

    /// <summary>Where a MonsterMoveNextStage notify sends the action next, and on what condition.</summary>
    public SkillActionBranch? Branch { get; init; }

    /// <summary>The ground warning a PlayDecalEffect notify shows.</summary>
    public SkillActionDecal? Decal { get; init; }
}

/// <summary>
/// A monster action's move to another stage. <paramref name="Condition"/> is the notify's condition without its
/// prefix (ChangeTarget, SkillEffectHit, MultipleProbability...), or "Next" for an unconditional move to the following
/// stage. <paramref name="Stages"/> lists the stages (0-based) it can move to, in the order the file lists them; empty
/// for "Next" and for conditions whose layout Arkive does not read yet. A target of -1 is no move: the stage plays on
/// to its end. A single condition lists the stage for when it holds first, then the one for when it does not.
/// </summary>
/// <param name="Chance">The percent chance of a Probability condition, or each target's for MultipleProbability.</param>
/// <param name="SkillEffectId">The hit a SkillEffectHit condition checks.</param>
public sealed record SkillActionBranch(string Condition, IReadOnlyList<int> Stages, IReadOnlyList<int>? Chance = null, long? SkillEffectId = null)
{
    public bool IsNext => Condition == "Next";
    // A separate variant-local destination if none of the listed tests pass.
    public int? Otherwise { get; init; }
}

/// <summary>
/// A ground warning: decal <paramref name="DecalId"/> (EFTable_SkillDecal) drawn in the shape of hit
/// <paramref name="SkillEffectId"/>, fading in, staying and fading out over the given seconds.
/// </summary>
public sealed record SkillActionDecal(int DecalId, long SkillEffectId, float FadeIn, float Time, float FadeOut)
{
    /// <summary>
    /// The short list of numbers the notify ends with; empty on most decals. Where a boss has it, its ordinary attacks'
    /// warnings carry two numbers (0 and 4) and its mechanics' and Just Guard warnings none or three (0, 4 and 1): the
    /// game modes (difficulties) the decal shows in, none meaning all of them. Which number is which mode is not in
    /// the files.
    /// </summary>
    public IReadOnlyList<int> Modes { get; init; } = [];
}

public sealed record SkillActionStage(string Name, float Duration, float Rate, IReadOnlyList<SkillActionNotify> Notifies)
{
    public int? NextStage { get; init; }

    // The stage clock advances both the animation and all of its notifies.
    // Keep the raw action unchanged for catalogue inspection and extraction.
    [System.Text.Json.Serialization.JsonIgnore]
    public float PlaybackRate => Rate is >= .001f and <= 32 ? Rate : 1;

    /// <summary>Convert a source stage to viewer seconds. The clip still advances at its source rate.</summary>
    public SkillActionStage ForPlayback()
    {
        var speed = PlaybackRate;
        if (speed == 1) return Rate == 1 ? this : this with { Rate = 1 };
        return this with
        {
            Duration = Duration / speed,
            Notifies = Notifies.Select(n => n with
            {
                Start = n.Start / speed, Duration = n.Duration / speed,
                Decal = n.Decal is not { } d ? null : d with
                {
                    FadeIn = d.FadeIn / speed, Time = d.Time / speed, FadeOut = d.FadeOut / speed
                }
            }).ToArray()
        };
    }
}

/// <summary>A skill as the client plays it: its stages in order, each a timeline of notifies.</summary>
/// <param name="Id">The skill's id (EFTable_Skill PrimaryKey).</param>
/// <param name="Name">The developers' name, usually Korean "new name (구) old name".</param>
public sealed record SkillAction(int Id, string Name, IReadOnlyList<SkillActionStage> Stages)
{
    public IReadOnlyList<int> VariantStarts { get; init; } = [0];

    public IEnumerable<SkillActionNotify> Notifies => Stages.SelectMany(stage => stage.Notifies);

    /// <summary>Every particle system the skill starts, as "Package.Object" paths without groups.</summary>
    public IEnumerable<string> ParticleSystems => Notifies.Where(notify => notify.IsParticle && notify.Asset is not null)
        .Select(notify => notify.Asset!).Distinct(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Reads a class's skill actions (XmlData\Action\CLASS.loa in data3.lpk). The file is the client's own binary
/// serialisation: objects are written as their class name followed by their fields, strings as an int32 length (a
/// negative length means UTF-16) and the characters with a terminating zero. Arkive reads the parts it understands by
/// their position relative to these strings: action id and name, stage name and length, and each notify's start time,
/// length, asset, socket and effect parameters.
/// </summary>
public static class SkillActionReader
{
    private const string ActionClass = "CEFActionObject";
    private const string StageClass = "CEFActionStage";
    private const string NotifyPrefix = "CEFActionNotify_";
    private const string ParticlePrefix = "ParticleSystem'";
    private const string TrailPrefix = "EFData_AnimNotify_Trails'";

    internal readonly record struct Token(int Offset, int End, string Value, bool Wide);

    public static IReadOnlyList<SkillAction> Read(ReadOnlySpan<byte> data)
    {
        var tokens = Tokenise(data);
        var actions = new List<SkillAction>();
        for (var index = 0; index < tokens.Count; index++)
        {
            if (tokens[index].Value != ActionClass) continue;
            var next = NextIndex(tokens, index, ActionClass);
            var action = ReadAction(data, tokens, index, next);
            if (action is not null) actions.Add(action);
            index = next - 1;
        }
        return actions;
    }

    private static SkillAction? ReadAction(ReadOnlySpan<byte> data, List<Token> tokens, int start, int end)
    {
        var head = tokens[start];
        if (head.End + 8 > data.Length) return null;
        var id = BinaryPrimitives.ReadInt32LittleEndian(data[(head.End + 4)..]);
        var name = start + 1 < end && tokens[start + 1].Offset - head.End <= 16 ? tokens[start + 1].Value : string.Empty;
        var stages = new List<SkillActionStage>();
        var variants = new List<int>();
        int expectedVariants = 0, nextVariant = 0;
        for (var index = start + 1; index < end; index++)
        {
            if (tokens[index].Value != StageClass) continue;
            // Actions store counted blocks of stages. Branch indices restart at zero in each block.
            var offset = tokens[index].Offset;
            if (stages.Count == 0 && offset >= head.End + 12)
                expectedVariants = Int(data, offset - 12, 0);
            if (stages.Count == nextVariant && variants.Count < expectedVariants)
            {
                variants.Add(stages.Count);
                var count = Int(data, offset - 4, 0);
                nextVariant = count > 0 && count <= end - index ? stages.Count + count : -1;
            }
            var next = NextIndex(tokens, index, StageClass, end);
            stages.Add(ReadStage(data, tokens, index, next));
            index = next - 1;
        }
        return new SkillAction(id, name, stages)
        {
            VariantStarts = variants.Count > 1 && variants.Count == expectedVariants && nextVariant == stages.Count
                ? variants : [0],
        };
    }

    private static SkillActionStage ReadStage(ReadOnlySpan<byte> data, List<Token> tokens, int start, int end)
    {
        var head = tokens[start];
        string name = string.Empty;
        float duration = 0, rate = 1;
        int? nextStage = null;
        // The stage's name follows its 48-byte header; its length and play rate follow the name.
        var fields = -1;
        if (start + 1 < end && tokens[start + 1].Offset - head.End is >= 40 and <= 64 &&
            !tokens[start + 1].Value.StartsWith(NotifyPrefix, StringComparison.Ordinal))
        {
            var nameToken = tokens[start + 1];
            name = nameToken.Value;
            fields = nameToken.End;
        }
        else if (head.End + 52 <= data.Length && Int(data, head.End, 12) == 0 &&
            start + 1 < end && tokens[start + 1].Offset >= head.End + 92 &&
            tokens[start + 1].Value.StartsWith(NotifyPrefix, StringComparison.Ordinal))
        {
            // Empty names have a zero length and no string token (e.g. Archdemon 53).
            fields = head.End + 52;
        }
        if (fields >= 0)
        {
            duration = Float(data, fields);
            rate = Float(data, fields + 4);
            // A Next notify supplies the time. The stage supplies the variant-local destination.
            var after = start + (name.Length == 0 ? 1 : 2);
            var limit = after < tokens.Count ? tokens[after].Offset : data.Length;
            if (limit - fields >= 40 && Int(data, fields, 9) is var target and >= 0)
                nextStage = target;
        }
        var notifies = new List<SkillActionNotify>();
        for (var index = start + 1; index < end; index++)
        {
            if (!tokens[index].Value.StartsWith(NotifyPrefix, StringComparison.Ordinal)) continue;
            var next = index + 1;
            while (next < end && !tokens[next].Value.StartsWith(NotifyPrefix, StringComparison.Ordinal)) next++;
            notifies.Add(ReadNotify(data, tokens, index, next));
            index = next - 1;
        }
        return new SkillActionStage(name, Finite(duration), Finite(rate, 1), notifies) { NextStage = nextStage };
    }

    internal static IReadOnlyList<SkillActionNotify?> ProjectileParticles(ReadOnlySpan<byte> data)
    {
        var tokens = Tokenise(data);
        var slots = new List<SkillActionNotify?>();
        for (var i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Value != "CEFProjectileParticleData") continue;
            var end = i + 1;
            while (end < tokens.Count && tokens[end].Value != "CEFProjectileParticleData" &&
                   !tokens[end].Value.StartsWith("CEFSequenceSummons", StringComparison.Ordinal)) end++;
            var notify = ReadNotify(data, tokens, i, end, projectile: true);
            slots.Add(notify.Asset is { } path && !path.StartsWith("FX_Post.", StringComparison.OrdinalIgnoreCase) &&
                path.Split('.') is [var package, var name] && IsName(package) && IsName(name) ? notify : null);
            i = end - 1;
        }
        return slots;
    }

    private static SkillActionNotify ReadNotify(ReadOnlySpan<byte> data, List<Token> tokens, int start, int end, bool projectile = false)
    {
        var head = tokens[start];
        var kind = projectile ? "PlayParticleEffect" : head.Value[NotifyPrefix.Length..];
        // A notify starts with a 40-byte header: its start time at 16 and its length at 24.
        var startTime = projectile ? 0 : Finite(Float(data, head.End + 16));
        var duration = projectile ? 0 : Finite(Float(data, head.End + 24));
        var name = start + 1 < end && tokens[start + 1].Offset == head.End + 40 ? tokens[start + 1].Value : null;
        var group = name is not null && start + 2 < end && tokens[start + 2].Offset == tokens[start + 1].End ? tokens[start + 2].Value : null;
        string? asset = null, socket = null, track = null, particlePath = null;
        bool? attach = null;
        var aligned = false;
        var transformStart = -1;
        var parameters = new List<SkillEffectParameter>();
        for (var index = start + 1; index < end; index++)
        {
            var token = tokens[index];
            if (kind == "Trails" && token.Value.StartsWith(TrailPrefix, StringComparison.OrdinalIgnoreCase) && token.Value.EndsWith('\''))
            {
                track = PackageAndObject(token.Value[TrailPrefix.Length..^1]);
                continue;
            }
            if (token.Value.StartsWith(ParticlePrefix, StringComparison.Ordinal) && token.Value.EndsWith('\''))
            {
                if (asset is not null) continue;
                particlePath = token.Value[ParticlePrefix.Length..^1];
                asset = PackageAndObject(particlePath);
                if (kind == "Trails") continue;
                // The effect's flags follow its path as 4-byte booleans; the third says whether it follows its socket.
                if (token.End + 12 <= data.Length && BinaryPrimitives.ReadInt32LittleEndian(data[(token.End + 8)..]) is var flag and (0 or 1))
                    attach = flag == 1;
                // The socket the effect follows is the next plain name, when there is one before its parameters.
                var next = index + 1;
                // A socket's name sits about 60 bytes after the path; an effect without one has its fields there instead.
                if (next < end && tokens[next].Offset - token.End <= 80 && tokens[next].Value != "None" &&
                    IsName(tokens[next].Value) && !IsParameter(data, tokens, next, end))
                {
                    socket = tokens[next].Value;
                    // CEFParticleData serialises its attachment and absolute
                    // transform flags separately. The rotation toggle is the
                    // fifth word, after bAttach and the translation toggle.
                    // The two observed layouts differ in their trailing flags.
                    if (!projectile && kind == "PlayParticleEffect" && tokens[next].Offset - token.End is 56 or 60 &&
                        Int(data, token.End, 3) == 0 && Int(data, token.End, 5) is 0 or 1)
                    {
                        // Detached world placements (word 6) can still name an origin bone.
                        // The offset and turn are already in actor coordinates. The skeleton
                        // root's -90° bind turn would move both the origin and the whole beam
                        // sideways (e.g. TTMR 441327 and CDKBO 4265921's ground streak).
                        aligned = attach == true ? Int(data, token.End, 4) == 1 :
                            attach == false && Int(data, token.End, 6) == 1 &&
                            (socket.Equals("B_EffectRoot", StringComparison.OrdinalIgnoreCase) ||
                             socket.Equals("B_EffectWorldZero", StringComparison.OrdinalIgnoreCase) ||
                             socket.Equals("B_Root", StringComparison.OrdinalIgnoreCase));
                    }
                    transformStart = tokens[next].End;
                }
                else transformStart = token.End;
            }
            else if (IsParameter(data, tokens, index, end))
            {
                var type = BinaryPrimitives.ReadInt32LittleEndian(data[token.End..]);
                parameters.Add(new SkillEffectParameter(token.Value, type, Finite(Float(data, token.End + 4)),
                    Finite(Float(data, token.End + 12)), Finite(Float(data, token.End + 16)), Finite(Float(data, token.End + 20))));
            }
            else if (kind == "Anim" && asset is null && token.Value != "Anim" && token.Value != "None" && IsName(token.Value))
            {
                asset = token.Value;
            }
            else if (kind == "AKEvent" && token.Value.StartsWith("AkEvent'", StringComparison.Ordinal) && token.Value.EndsWith('\''))
            {
                asset ??= token.Value[8..^1];
            }
        }
        var notify = new SkillActionNotify(kind, startTime, duration, name, asset, socket, parameters)
        {
            Group = group, Attach = attach, ActorAligned = aligned, ParticlePath = particlePath,
            // The fourth header word enables the notify. Projectile particle slots use a different layout.
            Disabled = !projectile && head.End + 40 <= data.Length && Int(data, head.End, 3) == 0,
        };
        if (kind == "PlaySkeletalMesh" && !notify.Disabled)
            return notify with { Mount = MountedWeapon(data, tokens, start, end) };
        if (kind == "Anim" && asset != null)
        {
            // Seven variable-length animation fields precede the clip scale,
            // blend in/out and loop flag. Some have nonempty alternate names.
            var block = data[..(end < tokens.Count ? tokens[end].Offset : data.Length)];
            if (CombatValuesStart(block, head.End) is { } at && Int(block, at, 0) == 100 &&
                SkipStrings(block, at + 4, 7) is { } fields && block.Length - fields >= 16 &&
                Float(block, fields) == 1 && Float(block, fields + 4) is >= 0 and <= 30 &&
                Float(block, fields + 8) is >= 0 and <= 30 && Int(block, fields, 3) == 1)
                return notify with { LoopAnimation = true };
        }
        if (kind == "Stance_Anim")
            return notify with
            {
                StanceCandidates = tokens.GetRange(start + 1, end - start - 1).Select(t => t.Value)
                    .Where(s => s.Contains('_') && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            };
        if (kind == "Trails") return notify with { TrailTrack = track, Attach = true };
        if (kind == "HidePawn")
        {
            var block = data[..(end < tokens.Count ? tokens[end].Offset : data.Length)];
            if (CombatValuesStart(block, head.End) is not { } at || block.Length - at < 40 ||
                Int(block, at, 0) != 100 || Int(block, at, 1) is not (0 or 1)) return notify;
            var count = Int(block, at, 9);
            if (count == 0 && Int(block, at, 1) == 1 && Int(block, at, 3) == 1 && duration > 0)
                return notify with { HideActor = true };
            if (count is < 1 or > 64 || block.Length - at < 40 + count * 8) return notify;
            // Type 9 indexes the original look's mesh parts, including parts the preview did not load.
            var parts = new List<int>();
            for (var i = 0; i < count; i++)
            {
                if (Int(block, at, 10 + 2 * i) != 9) continue;
                var part = Int(block, at, 11 + 2 * i);
                if (part >= -1) parts.Add(part);
            }
            return notify with { MeshParts = parts, HideParts = Int(block, at, 1) == 1 };
        }
        if (kind is "Effect" or "PlayDecalEffect" || kind.StartsWith("MonsterMoveNextStage", StringComparison.Ordinal))
        {
            var block = data[..(end < tokens.Count ? tokens[end].Offset : data.Length)];
            if (CombatValuesStart(block, head.End) is { } values) notify = WithCombatValues(block, notify, values);
        }
        return transformStart > 0 ? WithTransform(data, notify, transformStart) : notify;
    }

    // Combat notifies (hits, stage moves, ground warnings) hold two strings after their 40-byte header: a note the
    // developers may leave (usually empty) and the notify's name ("notify"); their values follow the name.
    internal static int? CombatValuesStart(ReadOnlySpan<byte> data, int headEnd) =>
        SkipStrings(data, headEnd + 40, 2);

    private static int? SkipStrings(ReadOnlySpan<byte> data, int at, int count)
    {
        for (var text = 0; text < count; text++)
        {
            if (at + 4 > data.Length) return null;
            var length = BinaryPrimitives.ReadInt32LittleEndian(data[at..]);
            // A length counts the terminating zero; a negative one counts UTF-16 characters.
            var bytes = length >= 0 ? length : -2L * length;
            if (bytes > 1024 || at + 4 + bytes > data.Length) return null;
            at += 4 + (int)bytes;
        }
        return at;
    }

    private const string ConditionPrefix = "MonsterMoveNextStageCondition";

    // The values after the notify's name: a 100, then the kind's own fields.
    private static SkillActionNotify WithCombatValues(ReadOnlySpan<byte> data, SkillActionNotify notify, int at)
    {
        static bool IsEffect(long id) => id is > 1000 and < int.MaxValue;
        static int Turn(int degrees) => degrees is >= -3600 and <= 3600 ? degrees : 0;
        switch (notify.Kind)
        {
            case "Effect":
                if (!IsEffect(Int(data, at, 3))) return notify;
                return notify with { SkillEffectId = Int(data, at, 3), EffectAngle = Turn(Int(data, at, 4)) };
            case "PlayDecalEffect":
                return IsEffect(Int(data, at, 16)) && Int(data, at, 1) > 0
                    ? notify with
                    {
                        EffectAngle = Turn(Int(data, at, 17)),
                        Decal = new SkillActionDecal(Int(data, at, 1), Int(data, at, 16), Single(data, at, 76), Single(data, at, 84), Single(data, at, 88))
                        {
                            Modes = DecalModes(data, at),
                        },
                    }
                    : notify;
            case "MonsterMoveNextStage":
                return notify with { Branch = new SkillActionBranch("Next", []) };
        }
        if (!notify.Kind.StartsWith(ConditionPrefix, StringComparison.Ordinal)) return notify;
        var condition = notify.Kind[ConditionPrefix.Length..];
        // One condition: its chance, the two stages it picks between, then its own values.
        if (!condition.StartsWith("Multiple", StringComparison.Ordinal))
        {
            if (Int(data, at, 2) != 2) return notify with { Branch = new SkillActionBranch(condition, []) };
            long? hit = condition == "SkillEffectHit" && IsEffect(Int(data, at, 6)) ? Int(data, at, 6) : null;
            IReadOnlyList<int>? chance = condition == "Probability" ? [Int(data, at, 1), 100 - Int(data, at, 1)] : null;
            return notify with { Branch = new SkillActionBranch(condition, [Int(data, at, 3), Int(data, at, 4)], chance, hit) };
        }
        // Several outcomes: their count, then each outcome's values with its stage last.
        var size = condition switch
        {
            "MultipleProbability" => 2,
            "MultipleConfrontMiniGame" => 2,
            "MultipleFaceAngle" => 3,
            "MultipleAvoid" => 4,
            "MultipleCheckMoreTarget" => 5,
            "MultipleStatusEffect" => 6,
            "MultipleCheckArea" => 13,
            _ => 0,
        };
        var count = Int(data, at, 1);
        if (size == 0 || count is < 1 or > 32) return notify with { Branch = new SkillActionBranch(condition, []) };
        var afterTests = 2 + count * size;
        if (data.Length - at < afterTests * 4) return notify with { Branch = new SkillActionBranch(condition, []) };
        var stages = new int[count];
        var chances = new int[count];
        for (var item = 0; item < count; item++)
        {
            stages[item] = Int(data, at, 2 + item * size + size - 1);
            chances[item] = Int(data, at, 2 + item * size);
        }
        // Status and area lists store a final no-match target outside the counted tuples.
        // Probability lists have no such field. Padding there must not become a jump to stage 0.
        int? otherwise = condition is "MultipleStatusEffect" or "MultipleCheckArea" &&
            data.Length - at >= (afterTests + 1) * 4 && Int(data, at, afterTests) is var fallback and > 0
            ? fallback : null;
        return notify with
        {
            Branch = new SkillActionBranch(condition, stages, condition == "MultipleProbability" ? chances : null)
                { Otherwise = otherwise },
        };
    }

    // A decal's values end with a count and that many small whole numbers (see SkillActionDecal.Modes).
    private static int[] DecalModes(ReadOnlySpan<byte> data, int at)
    {
        if (at + 4 * 24 > data.Length) return [];
        var count = Int(data, at, 23);
        if (count is < 1 or > 8 || at + 4 * (24 + count) > data.Length) return [];
        var modes = new int[count];
        for (var index = 0; index < count; index++) modes[index] = Int(data, at, 24 + index);
        return modes.All(mode => mode is >= 0 and < 32) ? modes : [];
    }

    // After an effect's path (and socket) come a few flags, two 1.0 floats, then its offset (3 floats), a second offset
    // of three floats (only its Z is used, as a height), its turn (pitch, yaw and roll as whole numbers, 65536 a full
    // turn), six unused floats and its scale (3). The fields are not always 4-byte aligned, so the pair of 1.0s marks
    // where they start.
    internal static SkillActionNotify WithTransform(ReadOnlySpan<byte> data, SkillActionNotify notify, int start)
    {
        ReadOnlySpan<byte> marker = [0, 0, 0x80, 0x3F, 0, 0, 0x80, 0x3F];
        var window = data[start..Math.Min(data.Length, start + 120)];
        var at = window.IndexOf(marker);
        if (at < 0 || start + at + 8 + 72 > data.Length) return notify;
        var fields = start + at + 8;
        var offset = Vector(data, fields);
        var lift = Vector(data, fields + 12);
        var scale = Vector(data, fields + 60);
        static bool Sane(float value) => value == 0 || Math.Abs(value) is > 1e-4f and < 1e5f;
        if (!offset.Concat(lift).All(Sane) || !scale.All(value => value is > 1e-3f and < 1e3f)) return notify;
        int[] turn = [Int(data, fields + 24, 0), Int(data, fields + 24, 1), Int(data, fields + 24, 2)];
        var rotation = turn.Any(value => value != 0) && turn.All(value => Math.Abs((long)value) <= 2 * 65536)
            ? turn.Select(value => value * 360f / 65536).ToArray()
            : null;
        return notify with { Offset = offset, Lift = lift, Rotation = rotation, Scale = scale };
    }

    private static float[] Vector(ReadOnlySpan<byte> data, int offset) =>
        [Finite(Float(data, offset)), Finite(Float(data, offset + 4)), Finite(Float(data, offset + 8))];

    private static int Int(ReadOnlySpan<byte> data, int at, int index) =>
        at + 4 * index + 4 <= data.Length ? BinaryPrimitives.ReadInt32LittleEndian(data[(at + 4 * index)..]) : 0;

    private static float Single(ReadOnlySpan<byte> data, int at, int offset) => Finite(Float(data, at + offset));

    // A parameter is a name, its 56-byte value (type, float, vector) and "None".
    private static bool IsParameter(ReadOnlySpan<byte> data, List<Token> tokens, int index, int end)
    {
        var token = tokens[index];
        if (index + 1 >= end || tokens[index + 1].Value != "None" || tokens[index + 1].Offset != token.End + 56) return false;
        var type = BinaryPrimitives.ReadInt32LittleEndian(data[token.End..]);
        return type is >= 0 and <= 8 && token.Value != "None" && IsName(token.Value);
    }

    // Some weapons exist only during an effect, e.g. the scythes beside Akkan's breath lanes.
    // Recognize the untransformed, socket-mounted layout only. Other mesh cues can have their own clock or pose.
    private static (LookWeapon Weapon, string Clip)? MountedWeapon(ReadOnlySpan<byte> data, List<Token> tokens, int start, int end)
    {
        const string mesh = "SkeletalMesh'";
        const string anim = "AnimSet'";
        for (var i = start + 1; i + 3 < end; i++)
        {
            var model = tokens[i];
            if (!model.Value.StartsWith(mesh, StringComparison.Ordinal) || !model.Value.EndsWith('\'')) continue;
            var set = tokens[i + 1];
            var clip = tokens[i + 2];
            var socket = tokens[i + 3];
            if (!set.Value.StartsWith(anim, StringComparison.Ordinal) || !set.Value.EndsWith('\'') ||
                set.Offset != model.End || clip.Offset != set.End + 12 || socket.Offset != clip.End + 76 ||
                !IsName(clip.Value) || !IsName(socket.Value) || !socket.Value.StartsWith("WP_", StringComparison.OrdinalIgnoreCase))
                return null;
            var meshPath = model.Value[mesh.Length..^1];
            var setPath = set.Value[anim.Length..^1];
            if (!IsName(meshPath) || !IsName(setPath) || meshPath.Split('.') is not [var package, _, var name] ||
                setPath.Split('.') is not [var animPackage, _, var animSet] ||
                !package.Equals(animPackage, StringComparison.OrdinalIgnoreCase) || !name.StartsWith("WP_", StringComparison.OrdinalIgnoreCase))
                return null;
            var fields = clip.End;
            if (Float(data, fields) != 1 || Int(data, fields, 5) != 1 || Int(data, fields, 6) != 1 ||
                data.Slice(fields + 28, 24).ContainsAnyExcept((byte)0) ||
                Float(data, fields + 52) != 1 || Float(data, fields + 56) != 1 || Float(data, fields + 60) != 1 ||
                data.Slice(fields + 64, 12).ContainsAnyExcept((byte)0)) return null;
            return (new LookWeapon(name, new LookMesh(package, name), socket.Value, animPackage, animSet)
                { BattleSocket = socket.Value }, clip.Value);
        }
        return null;
    }

    // "FX_Post.FX_Par.Par_J_RGBNoise_01" -> "FX_Post.Par_J_RGBNoise_01": the index names objects by package and name.
    private static string PackageAndObject(string path)
    {
        var parts = path.Split('.');
        return parts.Length <= 2 ? path : $"{parts[0]}.{parts[^1]}";
    }

    private static bool IsName(string value) =>
        value.Length is > 0 and <= 128 && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.');

    private static int NextIndex(List<Token> tokens, int index, string value, int end = int.MaxValue)
    {
        var next = index + 1;
        while (next < tokens.Count && next < end && tokens[next].Value != value) next++;
        return Math.Min(next, Math.Min(end, tokens.Count));
    }

    private static float Float(ReadOnlySpan<byte> data, int offset) =>
        offset >= 0 && offset + 4 <= data.Length ? BinaryPrimitives.ReadSingleLittleEndian(data[offset..]) : 0;

    private static float Finite(float value, float fallback = 0) => float.IsFinite(value) && Math.Abs(value) < 1e7 ? value : fallback;

    /// <summary>Every string of a file in the client's serialisation, in order (look files, actions...).</summary>
    public static IReadOnlyList<string> Strings(ReadOnlySpan<byte> data) => Tokenise(data).Select(token => token.Value).ToArray();

    // Every length-prefixed string in the file, scanning byte by byte so fields between them are skipped.
    internal static List<Token> Tokenise(ReadOnlySpan<byte> data)
    {
        var tokens = new List<Token>(data.Length / 40);
        var position = 0;
        while (position + 6 <= data.Length)
        {
            var length = BinaryPrimitives.ReadInt32LittleEndian(data[position..]);
            // A field ending in 2 before a 32-byte class name looks like the string " " and swallows its length.
            if (length == 2 && position + 8 <= data.Length && data[(position + 8)..].StartsWith("CEFActionNotify_"u8))
            {
                position += 4;
                continue;
            }
            if (length is >= 2 and <= 512 && position + 4 + length <= data.Length && data[position + 3 + length] == 0 &&
                IsPrintable(data.Slice(position + 4, length - 1)))
            {
                var end = position + 4 + length;
                tokens.Add(new Token(position, end, Encoding.ASCII.GetString(data.Slice(position + 4, length - 1)), false));
                position = end;
                continue;
            }
            if (length is <= -2 and >= -512 && position + 4 - 2L * length <= data.Length)
            {
                var characters = data.Slice(position + 4, -2 * length);
                if (characters[^1] == 0 && characters[^2] == 0 && IsWide(characters[..^2]))
                {
                    var end = position + 4 - 2 * length;
                    tokens.Add(new Token(position, end, Encoding.Unicode.GetString(characters[..^2]), true));
                    position = end;
                    continue;
                }
            }
            position++;
        }
        return tokens;
    }

    private static bool IsPrintable(ReadOnlySpan<byte> value)
    {
        foreach (var character in value)
            if (character is < 32 or > 126) return false;
        return true;
    }

    private static bool IsWide(ReadOnlySpan<byte> value)
    {
        for (var index = 0; index + 1 < value.Length; index += 2)
        {
            var character = (char)(value[index] | value[index + 1] << 8);
            if (character < 32 || char.IsSurrogate(character) || character is '￾' or '￿') return false;
        }
        return true;
    }
}
