using System.Globalization;
using System.Text.Json.Nodes;
using Arkive.Core.Skills;

namespace Arkive.Core.Extraction;

/// <summary>One place a skill plays a particle system: the action file, the skill, the stage and the moment in it.</summary>
public sealed record EffectSkillUse(string System, string File, int SkillId, string SkillName, int Stage, string StageName, float Start, bool Camera);

/// <summary>What one action file says about effects: the document to save, the systems it plays and where each is played.</summary>
public sealed record EffectSkillTableDocument(string File, JsonObject Json, IReadOnlyList<string> Systems, IReadOnlyList<EffectSkillUse> Uses)
{
    /// <summary>How many projectiles the skills fire (each counted once per skill).</summary>
    public int Projectiles { get; init; }

    /// <summary>
    /// Every sound event the skills and their projectiles play (the AkEvent each AKEvent notify names, as
    /// package.object, such as S_Mob_X.X_Attack01), once each and sorted.
    /// </summary>
    public IReadOnlyList<string> SoundEvents { get; init; } = [];

    /// <summary>The document as indented JSON text.</summary>
    public string ToJson() => EffectJson.Serialize(Json);

    /// <summary>Writes the document as indented JSON.</summary>
    public void Save(string path) => EffectJson.Write(path, Json);
}

/// <summary>
/// Reads the game's skill action files (XmlData\Action\NAME.loa in data3.lpk) into a table of when each skill plays
/// which particle system: every skill, its stages, and every event of a stage with its time. Events that play a
/// particle system carry the system, the socket or bone, whether the effect stays attached, its offset, rotation and
/// scale and the values the skill hands to the effect; other events (animations, sounds...) are listed with what
/// Arkive reads of them, so the timing of a skill can be rebuilt.
/// </summary>
public static class EffectSkillTable
{
    public const string Format = "arkive-effect-skills";
    // 2: an event's second offset is "lift" (a height); version 1 called it "rotation", which it is not.
    // 3: "rotation" is back as the effect's real turn: pitch, yaw and roll in degrees, stored after the two offsets.
    public const int FormatVersion = 3;

    /// <summary>The archive that holds the action files (EFGame\data3.lpk), or null when the game folder has none.</summary>
    public static string? FindArchive(ExportGame game)
    {
        ArgumentNullException.ThrowIfNull(game);
        var path = Path.Combine(game.EfGameDirectory, "data3.lpk");
        return File.Exists(path) ? path : null;
    }

    /// <summary>
    /// Reads action files by name (with or without .loa) from the archive. A name the archive does not have, or a
    /// file that cannot be read, comes back with a null document and the reason.
    /// </summary>
    /// <exception cref="InvalidDataException">The archive itself cannot be read.</exception>
    public static IReadOnlyList<(string File, EffectSkillTableDocument? Document, string? Problem)> Read(string archivePath, IReadOnlyList<string> files,
        Func<int, IReadOnlyList<EffectProjectile>>? projectiles = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentNullException.ThrowIfNull(files);
        var results = new List<(string, EffectSkillTableDocument?, string?)>();
        using var stream = File.OpenRead(archivePath);
        var entries = LostArkDataArchive.ReadEntries(stream, cancellationToken);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileNameWithoutExtension(file.Replace('\\', '/').Split('/')[^1]);
            var wanted = "/XmlData/Action/" + name + ".loa";
            var entry = entries.FirstOrDefault(item => item.Path.EndsWith(wanted, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                results.Add((name, null, $"{Path.GetFileName(archivePath)} has no action file named {name}."));
                continue;
            }
            try
            {
                var actions = SkillActionReader.Read(LostArkDataArchive.Read(stream, entry));
                results.Add((name, Build(name, Path.GetFileName(archivePath) + ":" + entry.Path, actions, projectiles), null));
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException or ArgumentException)
            {
                results.Add((name, null, $"The action file {name} could not be read: {exception.Message}"));
            }
        }
        return results;
    }

    /// <summary>The table of an action file that has been read already.</summary>
    /// <param name="source">Where the file came from, for the document's header.</param>
    /// <param name="projectiles">The projectiles a skill fires, by the skill's id; null leaves projectiles out.</param>
    public static EffectSkillTableDocument Build(string file, string source, IReadOnlyList<SkillAction> actions,
        Func<int, IReadOnlyList<EffectProjectile>>? projectiles = null)
    {
        ArgumentNullException.ThrowIfNull(actions);
        var uses = new List<EffectSkillUse>();
        var projectileSystems = new List<string>();
        var projectileCount = 0;
        var sounds = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var skills = new JsonArray();
        foreach (var action in actions)
        {
            var stages = new JsonArray();
            for (var index = 0; index < action.Stages.Count; index++)
            {
                var stage = action.Stages[index];
                var notifies = new JsonArray();
                foreach (var notify in stage.Notifies)
                {
                    notifies.Add(Notify(notify));
                    if (notify.IsParticle && notify.Asset is { Length: > 0 } system)
                        uses.Add(new EffectSkillUse(system, file, action.Id, action.Name, index, stage.Name, notify.Start, notify.IsCamera));
                }
                stages.Add(new JsonObject
                {
                    ["index"] = index,
                    ["name"] = stage.Name,
                    ["duration"] = EffectJson.Float(stage.Duration),
                    ["rate"] = EffectJson.Float(stage.Rate),
                    ["notifies"] = notifies,
                });
            }
            var skill = new JsonObject { ["id"] = action.Id, ["name"] = action.Name, ["stages"] = stages };
            var skillSounds = new SortedSet<string>(action.Notifies.Where(notify => notify.Kind == "AKEvent" && notify.Asset is { Length: > 0 })
                .Select(notify => notify.Asset!), StringComparer.OrdinalIgnoreCase);
            if (projectiles?.Invoke(action.Id) is { Count: > 0 } fired)
            {
                var list = new JsonArray();
                foreach (var projectile in fired)
                {
                    projectileCount++;
                    projectileSystems.AddRange(projectile.Systems);
                    skillSounds.UnionWith(projectile.Sounds);
                    var node = new JsonObject
                    {
                        ["id"] = projectile.Id,
                        ["skillEffects"] = EffectJson.Raw("[" + string.Join(", ", projectile.SkillEffects) + "]"),
                    };
                    if (projectile.Source.Length == 0) node["notRead"] = "The game has no projectile file of this number, or it could not be read.";
                    else
                    {
                        node["source"] = projectile.Source;
                        node["parts"] = EffectJson.List(projectile.Parts.Select(EffectJson.Text));
                        node["systems"] = EffectJson.List(projectile.Systems.Select(EffectJson.Text));
                        node["sounds"] = EffectJson.List(projectile.Sounds.Select(EffectJson.Text));
                    }
                    list.Add(node);
                }
                skill["projectiles"] = list;
            }
            skill["soundEvents"] = EffectJson.List(skillSounds.Select(EffectJson.Text));
            sounds.UnionWith(skillSounds);
            skills.Add(skill);
        }
        var systems = uses.Select(use => use.System).Concat(projectileSystems).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(system => system, StringComparer.OrdinalIgnoreCase).ToArray();
        var json = new JsonObject
        {
            ["format"] = Format,
            ["version"] = FormatVersion,
            ["what"] = "The skills of one action file: each skill's stages and, in each stage, the events with their times. Events that play a particle system say which, where and with what values.",
            ["source"] = source,
            ["note"] = "A faithful data dump for rebuilding a skill's effects and their timing by hand in another tool, not a conversion to another engine's format.",
            ["conventions"] = new JsonArray(Conventions.Select(line => (JsonNode?)line).ToArray()),
            ["skills"] = skills,
            ["systems"] = new JsonArray(systems.Select(system => (JsonNode?)system).ToArray()),
            ["projectileSystems"] = new JsonArray(projectileSystems.Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase).Select(system => (JsonNode?)system).ToArray()),
        };
        json["soundEvents"] = new JsonArray(sounds.Select(sound => (JsonNode?)sound).ToArray());
        if (projectiles is null) json.Remove("projectileSystems");
        return new EffectSkillTableDocument(file, json, systems, uses) { Projectiles = projectileCount, SoundEvents = sounds.ToArray() };
    }

    private static JsonObject Notify(SkillActionNotify notify)
    {
        var node = new JsonObject
        {
            ["kind"] = notify.Kind,
            ["start"] = EffectJson.Float(notify.Start),
            ["duration"] = EffectJson.Float(notify.Duration),
        };
        if (notify.Name is not null) node["name"] = notify.Name;
        if (notify.Group is not null) node["group"] = notify.Group;
        if (notify.IsParticle)
        {
            node["system"] = notify.Asset;
            node["camera"] = notify.IsCamera;
        }
        else if (notify.Asset is not null) node["asset"] = notify.Asset;
        if (notify.Socket is not null) node["socket"] = notify.Socket;
        if (notify.Attach is { } attach) node["attach"] = attach;
        if (notify.Offset is { } offset) node["offset"] = EffectJson.Floats(offset);
        if (notify.Lift is { } lift) node["lift"] = EffectJson.Floats(lift);
        if (notify.Rotation is { } rotation) node["rotation"] = EffectJson.Floats(rotation);
        if (notify.Scale is { } scale) node["scale"] = EffectJson.Floats(scale);
        if (notify.Parameters.Count > 0)
            node["parameters"] = new JsonArray(notify.Parameters.Select(parameter => (JsonNode?)EffectJson.Object(
                ("name", EffectJson.Text(parameter.Name)), ("type", parameter.Type.ToString(CultureInfo.InvariantCulture)),
                ("value", EffectJson.Text(parameter.Value)),
                ("vector", "[" + string.Join(", ", new[] { parameter.X, parameter.Y, parameter.Z }.Select(EffectJson.Text)) + "]"))).ToArray());
        return node;
    }

    private static readonly string[] Conventions =
    [
        "A stage's duration is in seconds and rate is its play rate; an event's start and duration are seconds from the start of its stage (duration 0.0 is a one-off event).",
        "kind is the event's class without its prefix: PlayParticleEffect and PlayCameraParticleEffect play a particle system (system is package.object, without groups; camera is true for an effect drawn on the camera). For other kinds asset is the animation or sound event the event names, when it names one.",
        "group is the effect set an event belongs to (FX-00 is the set every character plays). socket is the socket or bone the effect is placed at; attach says whether it then follows the socket (true) or stays where it started (false).",
        "offset is in Unreal units (1 unit is 1 cm) from the socket or the character, lift is a second offset in the same units, of which skills use only Z: a height added to the effect's place. rotation (when the event has one) is the effect's turn within the socket's or the character's frame: pitch, yaw and roll in degrees. scale is a factor per axis.",
        "soundEvents lists the sound events (Wwise AkEvent objects, package.object) a skill plays through its AKEvent notifies and its projectiles; the file's own soundEvents lists them once for every skill. An AKEvent notify's asset is the same name, at the moment it plays.",
        "parameters are the named values the skill hands to the effect (Color, Size, Lifetime...); type 3 is a vector (read vector), other types are a single number (read value).",
        "projectiles (when present) are what a skill fires: each projectile's number, the skill's hits (skillEffects, rows of EFTable_SkillEffect whose Key is 12 and whose ValueA is the projectile) that fire it, the parts of its file in order, and the particle systems and sounds it plays. A skill's hits are matched by number (the skill's id times 100, or times 10, plus the hit), not by a link the action file stores; when a projectile is launched in a stage is not in these files.",
        "The action file is the game's own binary format and Arkive reads only the fields listed here; a field an event does not set, or that Arkive cannot place, is left out. A number with a decimal point is a float.",
    ];
}
