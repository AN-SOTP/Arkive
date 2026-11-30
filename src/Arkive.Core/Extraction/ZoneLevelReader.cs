using System.Numerics;
using System.Text.Json.Nodes;
using Arkive.Core.Discovery;

namespace Arkive.Core.Extraction;

/// <summary>
/// One mesh a level places: which mesh, with which materials, and where. <see cref="Unreal"/> is the placement as the
/// engine has it (centimetres, Z up, rows as the placed axes then the position).
/// </summary>
public sealed record ZonePlacement(string Level, bool Cutscene, string Mesh, IReadOnlyList<string?> Materials, Matrix4x4 Unreal,
    string Actor, string ActorClass, string Component, string ComponentClass, int Instance);

/// <summary>A reference a placed object holds, by what it is for (template, skeletalmesh, lut…).</summary>
public sealed record ZoneObjectReference(string Role, ExportReference Target);

/// <summary>
/// Something else a level places or sets: a light, fog, an environment volume, the world's settings, a particle
/// effect, a skeletal mesh, a decal or a sound. Its properties are kept as the game stores them.
/// </summary>
public sealed record ZoneObject(string Kind, string Level, bool Cutscene, string Name, string Class, string? Actor, string? ActorClass,
    Matrix4x4? Unreal, bool Hidden, IReadOnlyList<ZoneObjectReference> References, JsonObject Properties, JsonObject? ActorProperties)
{
    /// <summary>For a volume: the corners of its box in the engine's units, lowest then highest.</summary>
    public (Vector3 Minimum, Vector3 Maximum)? Box { get; init; }
}

/// <summary>One square of terrain as a level stores it, before its height and weight pictures are read.</summary>
public sealed record ZoneLandscapeTile(string Level, string Component, string Actor, Matrix4x4 Unreal, int SectionBaseX, int SectionBaseY,
    int Quads, int SubsectionQuads, Vector4 HeightScaleBias, Vector4 WeightScaleBias, int HeightmapExport, string? Material,
    IReadOnlyList<(string Layer, int Texture, int Channel)> Allocations, IReadOnlyList<int> WeightmapExports);

/// <summary>Everything read from one level package.</summary>
public sealed record ZoneLevelContent(string Level, bool Cutscene, IReadOnlyList<ZonePlacement> Placements, IReadOnlyList<ZoneObject> Objects,
    IReadOnlyList<ZoneLandscapeTile> Tiles, IReadOnlyDictionary<string, int> ClassCounts);

/// <summary>
/// Reads what a level package places: static meshes (plain, instanced and foliage), terrain squares, lights, fog,
/// environment and post-process volumes, the world's settings, particle effects, skeletal meshes, decals and sounds.
/// Meshes are read as Arkive's 3D map reads them, so both show the same pieces.
/// </summary>
public static class ZoneLevelReader
{
    private sealed record Actor(string Name, string Class, IReadOnlyList<LevelProperty> Properties, Matrix4x4? Matrix, bool Hidden, bool InLevel);

    public static ZoneLevelContent Read(ExportPackage package, bool cutscene, CancellationToken cancellationToken = default)
    {
        var placements = new List<ZonePlacement>();
        var objects = new List<ZoneObject>();
        var tiles = new List<ZoneLandscapeTile>();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var actors = new Dictionary<int, Actor?>();
        var names = package.Catalog.Names;

        Actor? ActorOf(int export)
        {
            if (export <= 0 || export > package.Catalog.Exports.Count) return null;
            if (actors.TryGetValue(export, out var known)) return known;
            var type = package.ClassOf(export);
            var properties = LevelProperties.Read(package.Read(export), names, out _) ?? [];
            var outer = package.OuterOf(export);
            var inLevel = outer > 0 && package.ClassOf(outer) == "level";
            // Components in a mesh collection carry their own placement and the collection none.
            Matrix4x4? matrix = type.Contains("collection", StringComparison.Ordinal) ? Matrix4x4.Identity : ActorMatrix(properties);
            return actors[export] = new Actor(package.NameOf(export), type, properties, matrix, properties.Bool("bhidden"), inLevel);
        }

        for (var export = 1; export <= package.Catalog.Exports.Count; export++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var type = package.ClassOf(export);
            counts[type] = counts.GetValueOrDefault(type) + 1;
            var kind = KindOf(type);
            if (kind is null) continue;
            IReadOnlyList<LevelProperty>? properties;
            byte[] bytes;
            int end;
            try
            {
                bytes = package.Read(export);
                properties = LevelProperties.Read(bytes, names, out end);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException)
            {
                continue;
            }
            if (properties is null) continue;
            var name = package.NameOf(export);
            var owner = ActorOf(package.OuterOf(export));

            if (kind == "mesh")
            {
                if (properties.Bool("hiddengame")) continue;
                if (package.Reference(properties.Object("staticmesh")) is not { } mesh || IsHelper(mesh.Key)) continue;
                // An actor that is a volume or a brush never draws its components, and a hidden actor draws nothing.
                if (owner is not null && (owner.Class.Contains("volume", StringComparison.Ordinal) || owner.Class.Contains("brush", StringComparison.Ordinal) || owner.Hidden)) continue;
                var actor = owner?.Matrix ?? Matrix4x4.Identity;
                var overrides = properties.Objects("materials").Select(reference => package.Reference(reference)?.Key).ToArray();
                var local = ComponentMatrix(properties);
                if (type.Contains("instanced", StringComparison.Ordinal))
                {
                    var number = 0;
                    foreach (var (instance, _) in ZoneMapSceneBuilder.InstanceEntries(bytes.AsSpan(end)))
                        placements.Add(new ZonePlacement(package.Alias, cutscene, mesh.Key, overrides, instance * local * actor,
                            owner?.Name ?? string.Empty, owner?.Class ?? string.Empty, name, type, number++));
                }
                else
                {
                    placements.Add(new ZonePlacement(package.Alias, cutscene, mesh.Key, overrides, local * actor,
                        owner?.Name ?? string.Empty, owner?.Class ?? string.Empty, name, type, -1));
                }
                continue;
            }

            if (kind == "terrain")
            {
                var quads = properties.Int("componentsizequads") ?? 0;
                var heightmap = properties.Object("heightmaptexture");
                if (quads <= 0 || heightmap <= 0) continue;
                var allocations = properties.Structs("weightmaplayerallocations", names)
                    .Select(item => (Layer: item.Text("layername"), Texture: item.Byte("weightmaptextureindex") ?? 0, Channel: item.Byte("weightmaptexturechannel") ?? 0))
                    .Where(item => item.Layer is not null && item.Channel is >= 0 and < 4)
                    .Select(item => (item.Layer!.ToLowerInvariant(), item.Texture, item.Channel)).ToArray();
                var fallback = new Vector4(1f / (quads + 1), 1f / (quads + 1), 0, 0);
                tiles.Add(new ZoneLandscapeTile(package.Alias, name, owner?.Name ?? string.Empty, owner?.Matrix ?? Matrix4x4.Identity,
                    properties.Int("sectionbasex") ?? 0, properties.Int("sectionbasey") ?? 0, quads, properties.Int("subsectionsizequads") ?? quads,
                    properties.Vector4("heightmapscalebias") ?? fallback, properties.Vector4("weightmapscalebias") ?? fallback, heightmap,
                    (package.Reference(properties.Object("overridematerial")) ?? package.Reference(properties.Object("materialinstance")))?.Key,
                    allocations, properties.Objects("weightmaptextures")));
                continue;
            }

            // Everything below is kept with its properties as stored. Templates outside the level's own actors
            // (inside prefabs and sequences) are not placements.
            var isActor = kind is "world" or "postProcess" or "sound";
            var holder = isActor ? null : owner;
            if (!isActor && (holder is null || !holder.InLevel) && kind != "environment") continue;
            if (isActor && kind != "world")
            {
                var outer = package.OuterOf(export);
                if (outer <= 0 || package.ClassOf(outer) != "level") continue;
            }
            var references = new List<ZoneObjectReference>();
            void Add(string role, IReadOnlyList<LevelProperty> from, string property)
            {
                if (package.Reference(from.Object(property)) is { } target) references.Add(new ZoneObjectReference(role, target));
            }
            (Vector3, Vector3)? box = null;
            var placed = isActor ? ActorMatrix(properties) : holder?.Matrix;
            var hidden = isActor ? properties.Bool("bhidden") : holder?.Hidden ?? false;
            IReadOnlyList<LevelProperty>? holderProperties = isActor ? null : holder?.Properties;
            string? holderName = isActor ? null : holder?.Name;
            string? holderClass = isActor ? null : holder?.Class;
            switch (kind)
            {
                case "emitter":
                    Add("template", properties, "template");
                    if (references.Count == 0) continue;
                    break;
                case "skeletalMesh":
                    Add("skeletalMesh", properties, "skeletalmesh");
                    if (references.Count == 0) continue;
                    foreach (var set in properties.Objects("animsets"))
                        if (package.Reference(set) is { } target) references.Add(new ZoneObjectReference("animSet", target));
                    foreach (var material in properties.Objects("materials"))
                        if (package.Reference(material) is { } target) references.Add(new ZoneObjectReference("material", target));
                    break;
                case "decal":
                    Add("material", properties, "decalmaterial");
                    break;
                case "light":
                    Add("function", properties, "function");
                    break;
                case "environment":
                {
                    // The settings object sits inside its volume, which holds the post-process settings and the box.
                    var volumeExport = package.OuterOf(export);
                    if (volumeExport <= 0) continue;
                    var volume = ActorOf(volumeExport);
                    if (volume is null) continue;
                    holderProperties = volume.Properties;
                    holderName = volume.Name;
                    holderClass = volume.Class;
                    placed = volume.Matrix;
                    hidden = volume.Hidden;
                    box = VolumeBox(package, volume.Properties);
                    Add("cubemap", properties, "pbr_environmentcubemap");
                    if (volume.Properties.Find("settings") is { StructName: "postprocesssettings" } settings &&
                        LevelProperties.ReadAt(settings.Value, names, 0, out _) is { } post)
                        Add("lut", post, "colorgrading_lookuptable");
                    break;
                }
                case "world":
                    Add("cubemap", properties, "pbrenvironmentcubemap");
                    if (properties.Find("defaultpostprocesssettings") is { } defaults && LevelProperties.ReadAt(defaults.Value, names, 0, out _) is { } worldPost)
                        Add("lut", worldPost, "colorgrading_lookuptable");
                    placed = null;
                    break;
                case "postProcess":
                    box = VolumeBox(package, properties);
                    if (properties.Find("settings") is { } volumeSettings && LevelProperties.ReadAt(volumeSettings.Value, names, 0, out _) is { } volumePost)
                        Add("lut", volumePost, "colorgrading_lookuptable");
                    break;
            }
            objects.Add(new ZoneObject(kind, package.Alias, cutscene, name, type, holderName, holderClass, placed, hidden, references,
                ExportProperties.ToJson(properties, package), holderProperties is null ? null : ExportProperties.ToJson(holderProperties, package))
            {
                Box = box,
            });
        }
        return new ZoneLevelContent(package.Alias, cutscene, placements, objects, tiles, counts);
    }

    /// <summary>What a class is to an export of a map, or null for classes it leaves alone.</summary>
    public static string? KindOf(string type)
    {
        if (type.EndsWith("staticmeshcomponent", StringComparison.Ordinal)) return "mesh";
        if (type == "landscapecomponent") return "terrain";
        if (type.EndsWith("lightcomponent", StringComparison.Ordinal)) return "light";
        if (type is "exponentialheightfogcomponent" or "heightfogcomponent" ||
            (type.Contains("fogvolume", StringComparison.Ordinal) && type.EndsWith("component", StringComparison.Ordinal))) return "fog";
        if (type == "efenvironmentinfodata") return "environment";
        if (type == "worldinfo") return "world";
        if (type.EndsWith("postprocessvolume", StringComparison.Ordinal)) return "postProcess";
        if (type.EndsWith("particlesystemcomponent", StringComparison.Ordinal)) return "emitter";
        if (type.EndsWith("skeletalmeshcomponent", StringComparison.Ordinal)) return "skeletalMesh";
        if (type.EndsWith("decalcomponent", StringComparison.Ordinal)) return "decal";
        if (!type.EndsWith("component", StringComparison.Ordinal) &&
            (type.Contains("ambientsound", StringComparison.Ordinal) || type.Contains("akambient", StringComparison.Ordinal))) return "sound";
        return null;
    }

    /// <summary>An actor's placement: its own origin moved, then scaled, turned and placed.</summary>
    public static Matrix4x4 ActorMatrix(IReadOnlyList<LevelProperty> properties)
    {
        var scale = (properties.Vector("drawscale3d") ?? Vector3.One) * (properties.Float("drawscale") ?? 1);
        return Matrix4x4.CreateTranslation(-(properties.Vector("prepivot") ?? Vector3.Zero)) * Matrix4x4.CreateScale(scale) *
               ZoneMapSceneBuilder.Rotation(properties.Rotator("rotation")) * Matrix4x4.CreateTranslation(properties.Vector("location") ?? Vector3.Zero);
    }

    /// <summary>A component's placement inside its actor.</summary>
    public static Matrix4x4 ComponentMatrix(IReadOnlyList<LevelProperty> properties)
    {
        var scale = (properties.Vector("scale3d") ?? Vector3.One) * (properties.Float("scale") ?? 1);
        return Matrix4x4.CreateScale(scale) * ZoneMapSceneBuilder.Rotation(properties.Rotator("rotation")) *
               Matrix4x4.CreateTranslation(properties.Vector("translation") ?? Vector3.Zero);
    }

    // Editor and gameplay helpers the game never draws: culling boxes, navigation and engine shapes.
    private static bool IsHelper(string mesh) =>
        mesh.StartsWith("enginemeshes.", StringComparison.Ordinal) || mesh.StartsWith("lv_navimesh.", StringComparison.Ordinal) ||
        mesh.Contains("_cul_", StringComparison.Ordinal) || mesh.Contains("collision", StringComparison.Ordinal) ||
        mesh.Contains("blocking", StringComparison.Ordinal);

    // A volume's box in the engine's units: its brush's collision shapes placed by the volume actor.
    private static (Vector3, Vector3)? VolumeBox(ExportPackage package, IReadOnlyList<LevelProperty> volume)
    {
        var component = volume.Object("brushcomponent");
        if (component <= 0 || component > package.Catalog.Exports.Count) return null;
        var names = package.Catalog.Names;
        if (LevelProperties.Read(package.Read(component), names, out _) is not { } brush || brush.Find("brushagggeom") is not { } geometry ||
            LevelProperties.ReadAt(geometry.Value, names, 0, out _) is not { } aggregate) return null;
        var placement = ActorMatrix(volume);
        var low = new Vector3(float.MaxValue);
        var high = new Vector3(float.MinValue);
        foreach (var element in aggregate.Structs("convexelems", names))
        {
            if (element.Find("elembox") is not { Value.Length: 25 } box || box.Value[24] == 0) continue;
            var min = new Vector3(BitConverter.ToSingle(box.Value, 0), BitConverter.ToSingle(box.Value, 4), BitConverter.ToSingle(box.Value, 8));
            var max = new Vector3(BitConverter.ToSingle(box.Value, 12), BitConverter.ToSingle(box.Value, 16), BitConverter.ToSingle(box.Value, 20));
            for (var corner = 0; corner < 8; corner++)
            {
                var point = Vector3.Transform(new Vector3((corner & 1) == 0 ? min.X : max.X, (corner & 2) == 0 ? min.Y : max.Y, (corner & 4) == 0 ? min.Z : max.Z), placement);
                low = Vector3.Min(low, point);
                high = Vector3.Max(high, point);
            }
        }
        return low.X > high.X ? null : (low, high);
    }
}
