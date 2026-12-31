using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Numerics;
using Arkive.Core.Archives;
using Arkive.Core.Assets;

namespace Arkive.Core.Discovery;

/// <summary>A placed, auto-starting UE3 emitter. Its transform maps local particle coordinates
/// (centimetres, with Y and Z already swapped) to the map in metres.</summary>
public sealed record ZoneEmitter(string System, float[] Transform, float MaxDistance, float Warmup,
    int Priority, string? ActorLayer, IReadOnlyDictionary<string, float[]>? Parameters)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public Vector3 Position => new(Transform[12], Transform[13], Transform[14]);
}

public sealed partial class ZoneMapSceneBuilder
{
    private readonly ConcurrentBag<ZoneEmitter> _emitters = [];

    private void ReadEmitter(string alias, AssetCatalog catalog, LogicalPackageStream logical,
        Dictionary<int, AssetCatalogEntry> byIndex, AssetCatalogEntry actor)
    {
        // Component short names are repeated in a single level. Follow the
        // actor's particular export reference and require ownership in return.
        if (actor.SerialSize is <= 0 or > 1048576 ||
            LevelProperties.Read(Bytes(logical, actor), catalog.Names, out _) is not { } fields ||
            !byIndex.TryGetValue(fields.Object("particlesystemcomponent"), out var part) ||
            !part.ClassName.Equals("particlesystemcomponent", StringComparison.OrdinalIgnoreCase) ||
            catalog.Exports[part.ExportIndex - 1].OuterIndex != actor.ExportIndex ||
            part.SerialSize is <= 0 or > 1048576 ||
            LevelProperties.Read(Bytes(logical, part), catalog.Names, out _) is not { } component ||
            Reference(catalog, component.Object("template"), alias) is not { } system) return;
        system = QualifiedReference(catalog, component.Object("template"), alias, system);
        if (PlaceEmitter(system, fields, component, catalog.Names) is { } placement) _emitters.Add(placement);
    }

    internal static ZoneEmitter? PlaceEmitter(string system, IReadOnlyList<LevelProperty> actor,
        IReadOnlyList<LevelProperty> component, IReadOnlyList<UnrealNameEntry> names)
    {
        // Animated parents, Kismet starts and per-character attachments need
        // their own event state. Only the fixed auto-activated set is ambient.
        if (actor.Bool("bhidden") || actor.Object("base") != 0 ||
            actor.Find("bcurrentlyactive") is { BoolValue: 0 } ||
            component.Find("bautoactivate") is { BoolValue: 0 } ||
            component.Bool("bhiddeningame") || component.Bool("bsuppressspawning") ||
            component.Bool("babsolutetranslation") || component.Bool("babsoluterotation") ||
            component.Bool("babsolutescale") || actor.Vector("location") == null) return null;
        var frame = Matrix4x4.CreateScale(.01f) * ToViewer(ComponentTransform(component) * ActorMatrix(actor));
        var distance = component.Float("cachedmaxdrawdistance") ?? 0;
        var warmup = component.Float("warmuptime") ?? 0;
        if (!float.IsFinite(frame.GetDeterminant()) || !Matrix4x4.Invert(frame, out _) ||
            !float.IsFinite(frame.Translation.LengthSquared() + distance + warmup)) return null;

        Dictionary<string, float[]>? parameters = null;
        if (component.Find("instanceparameters") is { Value.Length: >= 4 } array &&
            BinaryPrimitives.ReadInt32LittleEndian(array.Value) is > 0 and <= 64)
        {
            foreach (var item in component.Structs("instanceparameters", names))
            {
                if (item.Text("name") is not { Length: > 0 } key ||
                    item.Find("paramtype") is not { Type: "byteproperty", Value.Length: 8 } type) continue;
                int index = BinaryPrimitives.ReadInt32LittleEndian(type.Value);
                if ((uint)index >= names.Count) continue;
                float[]? value = names[index].Value.ToLowerInvariant() switch
                {
                    "pspt_scalar" => [item.Float("scalar") ?? 0],
                    "pspt_vector" => Array(item.Vector("vector") ?? Vector3.Zero),
                    "pspt_color" when Colour(item, "color") is { } c => Array(c),
                    _ => null
                };
                if (value != null && value.All(float.IsFinite))
                    (parameters ??= new(StringComparer.Ordinal)).TryAdd(key.ToLowerInvariant(), value);
            }
        }
        return new(system,
            [frame.M11,frame.M12,frame.M13,0, frame.M21,frame.M22,frame.M23,0, frame.M31,frame.M32,frame.M33,0,
                frame.M41,frame.M42,frame.M43,1],
            Math.Max(0, distance) * .01f, Math.Clamp(warmup, 0, 30),
            component.Int("translucencysortpriority") ?? 0, ZoneLayerVisibility.Groups(actor.Text("layer")), parameters);
    }
}
