using System.Text.Json.Nodes;
using Arkive.Core.Discovery;
using Arkive.Core.Packages;

namespace Arkive.Core.Extraction;

/// <summary>The cutscenes of one level package, and what could not be read of the level as a whole.</summary>
public sealed record MatineeLevel(string Level, IReadOnlyList<Matinee> Matinees, IReadOnlyList<string> NotRead);

/// <summary>
/// Reads the cutscenes (Matinee sequences) a level package holds: each sequence's settings, its groups, every
/// track with its keys, and the placed actor each group drives, found through the sequence's variable links.
/// Values a track does not store are the engine's defaults for its class (a 5 second scene, a play rate of 1,
/// linear keys at zero, movement in the level's own frame); they were checked against the game's own class
/// defaults. A track of a class this has no reading for comes out with its properties as stored.
/// </summary>
public static class MatineeReader
{
    private const float DefaultLength = 5f;

    private static readonly HashSet<string> SequenceLinks = new(StringComparer.Ordinal)
    {
        "inputlinks", "outputlinks", "variablelinks", "eventlinks", "parentsequence", "objinstanceversion", "drawwidth", "drawheight",
        "objposx", "objposy", "objcomment", "playrate", "blooping",
    };

    private static readonly HashSet<string> GroupFields = new(StringComparer.Ordinal)
    {
        "interptracks", "groupname", "groupcolor", "groupanimsets", "bisfolder", "bcollapsed",
    };

    // The engine's curve tracks: the property that holds the curve, and the one that names what the curve drives.
    private static readonly Dictionary<string, (string Kind, string Curve, string? Drives)> CurveTracks = new(StringComparer.Ordinal)
    {
        ["interptrackfloatprop"] = ("float", "floattrack", "propertyname"),
        ["interptrackfade"] = ("float", "floattrack", null),
        ["interptrackslomo"] = ("float", "floattrack", null),
        ["interptrackfloatparticleparam"] = ("float", "floattrack", "paramname"),
        ["interptrackfloatmaterialparam"] = ("float", "floattrack", "paramname"),
        ["interptrackmorphweight"] = ("float", "floattrack", "morphnodename"),
        ["interptrackskelcontrolscale"] = ("float", "floattrack", "skelcontrolname"),
        ["interptrackskelcontrolstrength"] = ("float", "floattrack", "skelcontrolname"),
        ["interptrackanimcontrolblendkey"] = ("float", "floattrack", null),
        ["interptrackvectorprop"] = ("vector", "vectortrack", "propertyname"),
        ["interptrackcolorprop"] = ("vector", "vectortrack", "propertyname"),
        ["interptrackcolorscale"] = ("vector", "vectortrack", null),
        ["interptrackvectormaterialparam"] = ("vector", "vectortrack", "paramname"),
    };

    // The engine's tracks that are a list of timed entries: the kind, and the property that holds the list.
    private static readonly Dictionary<string, (string Kind, string Keys)> KeyTracks = new(StringComparer.Ordinal)
    {
        ["interptrackanimcontrol"] = ("animControl", "animseqs"),
        ["interptrackdirector"] = ("director", "cuttrack"),
        ["interptrackevent"] = ("event", "eventtrack"),
        ["interptracktoggle"] = ("toggle", "toggletrack"),
        ["interptrackvisibility"] = ("visibility", "visibilitytrack"),
        ["interptrackakevent"] = ("soundEvent", "akevents"),
    };

    private static readonly string[] Axes =
        ["AXIS_TranslationX", "AXIS_TranslationY", "AXIS_TranslationZ", "AXIS_RotationX", "AXIS_RotationY", "AXIS_RotationZ"];

    /// <summary>True for the class of a Matinee sequence node.</summary>
    public static bool IsMatineeClass(string className) =>
        className == "seqact_interp" || (className.Contains("seqact", StringComparison.Ordinal) && className.Contains("matinee", StringComparison.Ordinal));

    /// <summary>Reads every cutscene of a level package. A level without any gives an empty list.</summary>
    public static MatineeLevel Read(ExportPackage level)
    {
        var reader = new Reader(level);
        var matinees = new List<Matinee>();
        var notRead = new List<string>();
        for (var index = 1; index <= level.Catalog.Exports.Count; index++)
        {
            if (!IsMatineeClass(level.ClassOf(index))) continue;
            try
            {
                matinees.Add(reader.Matinee(index));
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or PackageFormatException)
            {
                notRead.Add($"{level.NameOf(index)}: {exception.Message}");
            }
        }
        // A scene's data that no sequence plays is named, so it is not taken for exported.
        for (var index = 1; index <= level.Catalog.Exports.Count; index++)
            if (level.ClassOf(index) == "interpdata" && !reader.DataRead.Contains(index))
                notRead.Add($"{level.NameOf(index)}: scene data that no Matinee sequence of the level plays; left out");
        // Two sequences of one name (in different sub-sequences) get their export number, so their files differ.
        var names = matinees.GroupBy(matinee => matinee.Name, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1).Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names.Count > 0)
            matinees = matinees.Select(matinee => names.Contains(matinee.Name) ? matinee with { Name = $"{matinee.Name}_{matinee.ExportIndex}" } : matinee).ToList();
        return new MatineeLevel(level.Alias, matinees, notRead);
    }

    private sealed class Reader(ExportPackage level)
    {
        private readonly Dictionary<int, MatineeActor> _actors = [];
        private ILookup<int, int>? _children;

        public HashSet<int> DataRead { get; } = [];

        private IReadOnlyList<Arkive.Core.Assets.UnrealNameEntry> Names => level.Catalog.Names;

        public Matinee Matinee(int index)
        {
            var json = new MatineeProperties(level);
            var notRead = new List<string>();
            var name = level.NameOf(index);
            var properties = MatineeProperties.ReadPlain(level.Read(index), Names, out _)
                             ?? throw new InvalidDataException("its properties do not read as tagged properties");

            // The links to variables: the first holds the scene's data, the others the actor of the group they are named after.
            var dataIndex = 0;
            var links = new List<(string Name, int[] Variables)>();
            if (properties.Find("variablelinks") is { } variableLinks)
            {
                if (json.StructArray(variableLinks.Value) is not { } elements) notRead.Add("its variable links do not read; no group has its actor");
                else
                    foreach (var element in elements)
                    {
                        var description = element.Find("linkdesc") is { } text ? MatineeProperties.Text(text.Value) ?? string.Empty : string.Empty;
                        var variables = element.Find("linkedvariables") is { } list ? MatineeProperties.ReferenceArray(list.Value) ?? [] : [];
                        var data = variables.FirstOrDefault(variable => variable > 0 && variable <= level.Catalog.Exports.Count && level.ClassOf(variable) == "interpdata");
                        if (data != 0 && dataIndex == 0) dataIndex = data;
                        else if (data == 0) links.Add((description, variables));
                    }
            }

            var groups = new List<MatineeGroup>();
            var length = DefaultLength;
            string? dataName = null;
            if (dataIndex == 0) notRead.Add("the sequence is linked to no scene data (InterpData); it has no groups");
            else if (MatineeProperties.ReadPlain(level.Read(dataIndex), Names, out _) is not { } data) notRead.Add($"the scene data {level.NameOf(dataIndex)} does not read");
            else
            {
                DataRead.Add(dataIndex);
                dataName = level.NameOf(dataIndex);
                length = data.Float("interplength") ?? DefaultLength;
                if (data.Find("interpgroups") is { } groupList)
                {
                    if (MatineeProperties.ReferenceArray(groupList.Value) is not { } references) notRead.Add("the list of groups does not read");
                    else
                        foreach (var reference in references)
                        {
                            if (reference <= 0 || reference > level.Catalog.Exports.Count)
                            {
                                notRead.Add($"a group reference ({reference}) points outside the level");
                                continue;
                            }
                            groups.Add(Group(reference, links, json));
                        }
                }
            }

            return new Matinee(level.Alias, name, index, level.ClassOf(index), length, properties.Float("playrate") ?? 1f, properties.Bool("blooping"))
            {
                Comment = properties.Find("objcomment") is { } comment ? MatineeProperties.Text(comment.Value) : null,
                Data = dataName,
                Groups = groups,
                SoundEvents = properties.Where(property => property.Type == "objectproperty" && property.Value.Length == 4)
                    .Select(property => level.Reference(BitConverter.ToInt32(property.Value, 0)))
                    .Where(reference => reference is { Class: "akevent" }).Select(reference => reference!.Package + "." + reference.Object).Distinct().ToArray(),
                Properties = json.Object(properties, SequenceLinks),
                NotRead = notRead,
            };
        }

        private MatineeGroup Group(int index, List<(string Name, int[] Variables)> links, MatineeProperties json)
        {
            var groupClass = level.ClassOf(index);
            var director = groupClass.Contains("director", StringComparison.Ordinal);
            var properties = MatineeProperties.ReadPlain(level.Read(index), Names, out _);
            if (properties is null)
                return new MatineeGroup(level.NameOf(index), groupClass, index, director, false) { Unbound = "the group's properties do not read" };

            // A group that stores no name has its class's: the engine names a director group DirGroup and any other InterpGroup.
            var stored = properties.Text("groupname") ?? (director ? "DirGroup" : "InterpGroup");
            var link = links.FirstOrDefault(candidate => candidate.Name.Equals(stored, StringComparison.OrdinalIgnoreCase));
            // The link's text keeps the capitals the package's name table drops.
            var name = link.Name ?? stored;
            var folder = properties.Bool("bisfolder");

            var tracks = new List<MatineeTrack>();
            foreach (var reference in properties.Objects("interptracks"))
                if (reference > 0 && reference <= level.Catalog.Exports.Count) tracks.Add(Track(reference, json));

            var actors = new List<MatineeActor>();
            string? unbound = null;
            if (link.Name is null)
            {
                if (!director && !folder) unbound = "the sequence has no variable link named after the group";
            }
            else
            {
                var reasons = new List<string>();
                foreach (var variable in link.Variables)
                    foreach (var (actor, reason) in Variable(variable))
                    {
                        if (actor is not null) actors.Add(actor);
                        else if (reason is not null) reasons.Add(reason);
                    }
                if (actors.Count == 0 && !director && !folder)
                    unbound = reasons.Count > 0 ? string.Join("; ", reasons.Distinct()) : "its variable link holds no variable";
            }

            return new MatineeGroup(name, groupClass, index, director, folder)
            {
                AnimSets = properties.Objects("groupanimsets").Select(json.ReferenceName).OfType<string>().ToArray(),
                Actors = actors,
                Unbound = unbound,
                Tracks = tracks,
                Properties = Leftover(json, properties, GroupFields),
            };
        }

        // The actors a Kismet variable holds, or why it holds none.
        private IEnumerable<(MatineeActor? Actor, string? Reason)> Variable(int variable)
        {
            if (variable <= 0 || variable > level.Catalog.Exports.Count)
            {
                yield return (null, "its variable is not an object of the level");
                yield break;
            }
            var variableClass = level.ClassOf(variable);
            var properties = MatineeProperties.ReadPlain(level.Read(variable), Names, out _) ?? [];
            var references = new List<int>();
            if (properties.Find("objvalue") is { Type: "objectproperty" }) references.Add(properties.Object("objvalue"));
            else if (properties.Find("objlist") is { } list && MatineeProperties.ReferenceArray(list.Value) is { } listed) references.AddRange(listed);
            if (references.Count == 0)
            {
                yield return (null, variableClass == "seqvar_object"
                    ? "its variable names no actor in the level; the game fills it in when the scene plays"
                    : $"its variable is a {variableClass}, which names no placed actor; the game fills it in when the scene plays");
                yield break;
            }
            foreach (var reference in references)
            {
                if (reference == 0) yield return (null, "its variable names no actor in the level; the game fills it in when the scene plays");
                else if (reference < 0 || reference > level.Catalog.Exports.Count)
                    yield return (null, $"its actor ({level.Reference(reference)?.Key ?? reference.ToString()}) is not in this level package");
                else yield return (Actor(reference), null);
            }
        }

        private MatineeActor Actor(int index, int depth = 0)
        {
            if (_actors.TryGetValue(index, out var known)) return known;
            var json = new MatineeProperties(level);
            var actorClass = level.ClassOf(index);
            var properties = LevelProperties.Read(level.Read(index), Names, out _) ?? [];
            var location = properties.Vector("location") ?? System.Numerics.Vector3.Zero;
            var rotation = properties.Rotator("rotation") ?? (0, 0, 0);
            var scale = (properties.Vector("drawscale3d") ?? System.Numerics.Vector3.One) * (properties.Float("drawscale") ?? 1f);
            var baseIndex = properties.Object("base");
            var plain = new JsonObject();
            foreach (var property in properties)
            {
                if (property.ArrayIndex != 0 || property.Type is "structproperty" or "arrayproperty" or "objectproperty") continue;
                if (property.Name is "fovangle" or "aspectratio" or "bconstrainaspectratio" or "drawscale" or "basebonename") continue;
                plain[MatineeProperties.NameOf(property.Name)] = json.Value(property);
            }

            // The engine's camera has a 90 degree view and a 16:9 picture unless the actor stores its own. Other camera
            // classes may have other defaults, so only what they store is taken.
            var camera = actorClass.Contains("cameraactor", StringComparison.Ordinal);
            var stock = actorClass == "cameraactor";
            var actor = new MatineeActor(actorClass, level.NameOf(index), index, [location.X, location.Y, location.Z],
                [rotation.Pitch, rotation.Yaw, rotation.Roll], [scale.X, scale.Y, scale.Z])
            {
                Base = baseIndex > 0 && baseIndex <= level.Catalog.Exports.Count ? level.NameOf(baseIndex) : json.ReferenceName(baseIndex),
                BaseExportIndex = baseIndex > 0 && baseIndex <= level.Catalog.Exports.Count ? baseIndex : 0,
                BaseBone = properties.Text("basebonename") is { } bone && !bone.Equals("none", StringComparison.OrdinalIgnoreCase) ? bone
                    : properties.Object("baseskelcomponent") != 0 ? "(a bone of its base)" : null,
                HardAttach = properties.Bool("bhardattach"),
                // The actor it is attached to, so its place can be worked out through that actor even when no group drives it.
                BaseActor = baseIndex > 0 && baseIndex <= level.Catalog.Exports.Count && baseIndex != index && depth < 8 ? Actor(baseIndex, depth + 1) : null,
                FovAngle = camera ? properties.Float("fovangle") ?? (stock ? 90f : null) : null,
                AspectRatio = camera ? properties.Float("aspectratio") ?? (stock ? 1.77778f : null) : null,
                ConstrainAspectRatio = camera ? properties.Bool("bconstrainaspectratio") : null,
                Components = Components(index, json),
                Properties = plain.Count > 0 ? plain : null,
            };
            return _actors[index] = actor;
        }

        private IReadOnlyList<MatineeComponent> Components(int actor, MatineeProperties json)
        {
            _children ??= Enumerable.Range(1, level.Catalog.Exports.Count).ToLookup(level.OuterOf);
            var read = new List<(int Index, IReadOnlyList<LevelProperty> Properties)>();
            foreach (var child in _children[actor])
                if (level.ClassOf(child).EndsWith("component", StringComparison.Ordinal))
                    read.Add((child, LevelProperties.Read(level.Read(child), Names, out _) ?? []));

            // A body's list of attachments says which bone each attached component hangs from.
            var bones = new Dictionary<int, string>();
            foreach (var (_, properties) in read)
                if (properties.Find("attachments") is { } attachments && json.StructArray(attachments.Value) is { } elements)
                    foreach (var element in elements)
                        if (element.Object("component") is > 0 and var attached && element.Text("bonename") is { } bone) bones[attached] = bone;

            var components = new List<MatineeComponent>();
            foreach (var (index, properties) in read)
            {
                var parent = properties.Object("attachedtoskelcomponent");
                var component = new MatineeComponent(level.ClassOf(index), level.NameOf(index))
                {
                    SkeletalMesh = json.ReferenceName(properties.Object("skeletalmesh")),
                    StaticMesh = json.ReferenceName(properties.Object("staticmesh")),
                    ParticleSystem = level.ClassOf(index).Contains("particlesystem", StringComparison.Ordinal) ? json.ReferenceName(properties.Object("template")) : null,
                    AnimTree = json.ReferenceName(properties.Object("animtreetemplate")),
                    AnimSets = properties.Objects("animsets").Select(json.ReferenceName).OfType<string>().ToArray(),
                    Materials = properties.Objects("materials").Select(json.ReferenceName).ToArray(),
                    AttachedTo = parent > 0 && parent <= level.Catalog.Exports.Count ? level.NameOf(parent) : null,
                    AttachBone = bones.GetValueOrDefault(index),
                };
                if (component.SkeletalMesh is not null || component.StaticMesh is not null || component.ParticleSystem is not null ||
                    component.AnimSets.Count > 0 || component.Materials.Any(material => material is not null))
                    components.Add(component);
            }
            return components;
        }

        private MatineeTrack Track(int index, MatineeProperties json)
        {
            var trackClass = level.ClassOf(index);
            var name = level.NameOf(index);
            var properties = MatineeProperties.ReadPlain(level.Read(index), Names, out _);
            if (properties is null)
                return new MatineeTrack(trackClass, name, index, "raw", false, null, false) { NotRead = ["the track's properties do not read as tagged properties"] };

            var title = properties.Find("tracktitle") is { } text ? MatineeProperties.Text(text.Value) : null;
            var disabled = properties.Bool("bdisabletrack");
            var used = new HashSet<string>(StringComparer.Ordinal) { "tracktitle", "bdisabletrack" };
            var notRead = new List<string>();
            var rawBefore = json.RawValues;
            var kind = "raw";
            string? drives = null;
            MatineeMove? move = null;
            MatineeCurve? curve = null;
            List<JsonObject>? keys = null;
            List<MatineeTrack>? subTracks = null;
            var generic = false;

            if (trackClass == "interptrackmove")
            {
                kind = "move";
                move = Move(properties, json, used, notRead);
            }
            else if (CurveTracks.TryGetValue(trackClass, out var curveTrack))
            {
                kind = curveTrack.Kind;
                curve = Curve(properties, curveTrack.Curve, curveTrack.Kind == "float" ? 1 : 3, json, used, notRead);
                if (curveTrack.Drives is { } drivesProperty && properties.Text(drivesProperty) is { } target)
                {
                    drives = target;
                    used.Add(drivesProperty);
                }
            }
            else if (KeyTracks.TryGetValue(trackClass, out var keyTrack))
            {
                kind = keyTrack.Kind;
                keys = [];
                if (properties.Find(keyTrack.Keys) is { } list)
                {
                    if (json.StructArray(list.Value) is { } elements)
                    {
                        keys.AddRange(elements.Select(element => json.Object(element)));
                        used.Add(keyTrack.Keys);
                    }
                    else notRead.Add($"the track's keys ({keyTrack.Keys}) do not read as a list of structs; they are kept as raw bytes");
                }
                if (kind == "animControl")
                {
                    // An animation track also carries a weight curve, and its blend keys as a track of their own.
                    if (properties.Find("floattrack") is not null) curve = Curve(properties, "floattrack", 1, json, used, notRead);
                    if (properties.Find("subtracks") is { } subs && MatineeProperties.ReferenceArray(subs.Value) is { } references)
                    {
                        subTracks = references.Where(reference => reference > 0 && reference <= level.Catalog.Exports.Count)
                            .Select(reference => Track(reference, json)).ToList();
                        if (subTracks.Count == references.Length) used.Add("subtracks");
                    }
                }
            }
            else
            {
                // A class with no reading of its own (most are the game's own, named EF…): a curve under the engine's
                // names, or one list of timed entries, is read by its shape; what the track does with it is not known here.
                generic = true;
                if (properties.Find("floattrack") is { Type: "structproperty", StructName: "interpcurvefloat" })
                {
                    kind = "float";
                    curve = Curve(properties, "floattrack", 1, json, used, notRead);
                }
                else if (properties.Find("vectortrack") is { Type: "structproperty", StructName: "interpcurvevector" })
                {
                    kind = "vector";
                    curve = Curve(properties, "vectortrack", 3, json, used, notRead);
                }
                else if (properties.Where(property => property.Type == "arrayproperty").ToArray() is [var list] &&
                         json.StructArray(list.Value) is { Count: > 0 } elements &&
                         elements.Any(element => element.Find("time") is not null) &&
                         elements.All(element => element.Find("time") is null or { Type: "floatproperty" }))
                {
                    kind = "keys";
                    keys = elements.Select(element => json.Object(element)).ToList();
                    used.Add(list.Name);
                }
                // A track that stores nothing but its settings (an empty curve is not stored) has nothing more to read.
                if (kind == "raw" && properties.All(property => property.Type != "structproperty" || property.StructName is not ("interpcurvefloat" or "interpcurvevector")))
                    kind = "settings";
                if (kind is "float" or "vector")
                    foreach (var drivesProperty in new[] { "propertyname", "paramname", "skelcontrolname" })
                        if (properties.Find(drivesProperty) is { Type: "nameproperty" } && properties.Text(drivesProperty) is { } target)
                        {
                            drives = target;
                            used.Add(drivesProperty);
                            break;
                        }
            }

            var leftover = Leftover(json, properties, used);
            var raw = json.RawValues - rawBefore;
            if (raw > 0 && kind != "raw") notRead.Add($"{raw} value(s) of the track are kept as raw bytes");
            return new MatineeTrack(trackClass, name, index, kind, kind != "raw" && notRead.Count == 0, title, disabled)
            {
                Generic = generic,
                Drives = drives,
                Move = move,
                Curve = curve,
                Keys = keys,
                SubTracks = subTracks,
                Properties = leftover,
                RawValues = raw,
                References = References(properties),
                NotRead = notRead,
            };
        }

        // Every object outside the scene's own groups and tracks that the properties point at, through structs and lists of structs.
        private IReadOnlyList<MatineeReference> References(IReadOnlyList<LevelProperty> properties)
        {
            var found = new List<MatineeReference>();
            void Add(int reference)
            {
                if (reference == 0 || level.Reference(reference) is not { } target) return;
                if (target.IsLocal && (target.Class.StartsWith("interp", StringComparison.Ordinal) || target.Class.StartsWith("efinterp", StringComparison.Ordinal))) return;
                found.Add(new MatineeReference(target.Package + "." + target.Object, target.Class));
            }
            void Walk(IReadOnlyList<LevelProperty> list, int depth)
            {
                foreach (var property in list)
                {
                    var value = property.Value;
                    if (property.Type == "objectproperty" && value.Length == 4) Add(BitConverter.ToInt32(value, 0));
                    else if (depth >= 6) continue;
                    else if (property.Type == "structproperty" && value.Length >= 8 && LevelProperties.ReadAt(value, Names, 0, out var end) is { } inner && end == value.Length)
                        Walk(inner, depth + 1);
                    else if (property.Type == "arrayproperty")
                    {
                        if (MatineeProperties.IsObjectArray(property.Name) && MatineeProperties.ReferenceArray(value) is { } references)
                            foreach (var reference in references) Add(reference);
                        else if (new MatineeProperties(level).StructArray(value) is { } elements)
                            foreach (var element in elements) Walk(element, depth + 1);
                    }
                }
            }
            Walk(properties, 0);
            return found.DistinctBy(reference => reference.Object.ToLowerInvariant()).ToArray();
        }

        private static MatineeCurve? Curve(IReadOnlyList<LevelProperty> properties, string property, int width, MatineeProperties json,
            HashSet<string> used, List<string> notRead)
        {
            // A track that stores no curve has an empty one.
            if (properties.Find(property) is not { } stored) return new MatineeCurve(width, MatineeCurve.DefaultMethod, []);
            if (stored.Type == "structproperty" && MatineeCurve.WidthOf(stored.StructName ?? string.Empty) == width &&
                json.Curve(stored.StructName!, stored.Value) is { } curve)
            {
                used.Add(property);
                return curve;
            }
            notRead.Add($"the track's curve ({property}) does not read as a curve of {width} number(s) a key");
            return null;
        }

        private MatineeMove? Move(IReadOnlyList<LevelProperty> properties, MatineeProperties json, HashSet<string> used, List<string> notRead)
        {
            var position = Curve(properties, "postrack", 3, json, used, notRead);
            var euler = Curve(properties, "eulertrack", 3, json, used, notRead);
            var lookup = Lookup(properties, json, used, notRead);
            var frame = Enum(properties, "moveframe", [MatineeMove.World, MatineeMove.RelativeToInitial], used, notRead);
            var mode = Enum(properties, "rotmode", [MatineeMove.Keyframed, MatineeMove.LookAtGroupMode, MatineeMove.Ignore], used, notRead);
            if (position is null || euler is null || lookup is null || frame is null || mode is null) return null;

            var lookAt = properties.Text("lookatgroupname");
            if (lookAt is not null) used.Add("lookatgroupname");
            if (lookAt is not null && lookAt.Equals("none", StringComparison.OrdinalIgnoreCase)) lookAt = null;
            var quaternion = properties.Bool("busequatinterpolation");
            used.Add("busequatinterpolation");

            List<MatineeMoveAxis>? axes = null;
            if (properties.Find("subtracks") is { } subs)
            {
                axes = [];
                if (MatineeProperties.ReferenceArray(subs.Value) is not { } references)
                {
                    notRead.Add("the track's per-axis tracks do not read");
                    return null;
                }
                foreach (var reference in references)
                {
                    if (reference <= 0 || reference > level.Catalog.Exports.Count || level.ClassOf(reference) != "interptrackmoveaxis" ||
                        MatineeProperties.ReadPlain(level.Read(reference), Names, out _) is not { } axisProperties)
                    {
                        notRead.Add("one of the track's per-axis tracks does not read");
                        return null;
                    }
                    var axisUsed = new HashSet<string>(StringComparer.Ordinal);
                    var axisCurve = Curve(axisProperties, "floattrack", 1, json, axisUsed, notRead);
                    var axisLookup = Lookup(axisProperties, json, axisUsed, notRead);
                    var axis = Enum(axisProperties, "moveaxis", Axes, axisUsed, notRead);
                    if (axisCurve is null || axisLookup is null || axis is null) return null;
                    axes.Add(new MatineeMoveAxis(axis, axisCurve, axisLookup, axisProperties.Bool("bdisabletrack")));
                }
                used.Add("subtracks");
            }
            return new MatineeMove(position, euler, lookup, frame, mode, lookAt, quaternion, axes);
        }

        private static IReadOnlyList<MatineeLookupKey>? Lookup(IReadOnlyList<LevelProperty> properties, MatineeProperties json, HashSet<string> used,
            List<string> notRead)
        {
            if (properties.Find("lookuptrack") is not { } stored) return [];
            var keys = new List<MatineeLookupKey>();
            if (stored.Type != "structproperty" || LevelProperties.ReadAt(stored.Value, json.Names, 0, out var end) is not { } fields ||
                end != stored.Value.Length || fields.Any(field => field.Name != "points"))
            {
                notRead.Add("the track's lookup list does not read");
                return null;
            }
            if (fields.Find("points") is { } points)
            {
                if (json.StructArray(points.Value) is not { } elements || elements.Any(element => element.Any(field => field.Name is not ("groupname" or "time"))))
                {
                    notRead.Add("the track's lookup list does not read");
                    return null;
                }
                foreach (var element in elements)
                {
                    var group = element.Text("groupname");
                    keys.Add(new MatineeLookupKey(group is null || group.Equals("none", StringComparison.OrdinalIgnoreCase) ? null : group, element.Float("time") ?? 0f));
                }
            }
            used.Add("lookuptrack");
            return keys;
        }

        // An enum property's value in the engine's spelling; the first of the choices when the track does not store it.
        private string? Enum(IReadOnlyList<LevelProperty> properties, string property, string[] choices, HashSet<string> used, List<string> notRead)
        {
            if (properties.Find(property) is not { } stored) return choices[0];
            if (stored is { Type: "byteproperty", Value.Length: 8 })
            {
                var index = BitConverter.ToInt32(stored.Value, 0);
                var number = BitConverter.ToInt32(stored.Value, 4);
                if (index >= 0 && index < Names.Count && number >= 0)
                {
                    var text = new Arkive.Core.Assets.UnrealNameReference(index, number).Resolve(Names);
                    if (choices.FirstOrDefault(choice => choice.Equals(text, StringComparison.OrdinalIgnoreCase)) is { } found)
                    {
                        used.Add(property);
                        return found;
                    }
                }
            }
            notRead.Add($"the track's {property} is not a value the engine has");
            return null;
        }

        private static JsonObject? Leftover(MatineeProperties json, IReadOnlyList<LevelProperty> properties, IReadOnlySet<string> used)
        {
            var leftover = json.Object(properties, used);
            return leftover.Count > 0 ? leftover : null;
        }
    }
}
