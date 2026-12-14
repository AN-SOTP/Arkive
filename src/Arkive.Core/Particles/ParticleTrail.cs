using System.Buffers.Binary;
using System.Numerics;
using Arkive.Core.Archives;
using Arkive.Core.Assets;

namespace Arkive.Core.Particles;

public readonly record struct ParticleTrailSample(float Time, Vector3 First, Vector3 Control, Vector3 Second);

public static partial class ParticleEffectModels
{
    public static ParticleTrailSample[]? ReadTrail(AssetCatalog catalog, string name, IChunkProtectionProvider provider)
    {
        var record = catalog.Assets.FirstOrDefault(x => x.ObjectName.Equals(name, StringComparison.OrdinalIgnoreCase) &&
            x.ClassName.Equals("efdata_animnotify_trails", StringComparison.OrdinalIgnoreCase));
        if (record == null || record.SerialSize > 1024 * 1024) return null;
        using var stream = new LogicalPackageStream(catalog.Summary, provider);
        var reader = new Reader(catalog, stream, string.Empty);
        return ReadMotion(reader, record) is { } motion ? ReadSamples(catalog, motion) : null;
    }

    public static IEnumerable<(string Name, ParticleTrailSample[] Samples)> MatchingTrails(
        AssetCatalog catalog, string package, string system, IChunkProtectionProvider provider, CancellationToken token)
    {
        var templates = TrailTemplates(catalog.Imports, catalog.Names, package, system);
        if (templates.Count == 0) yield break;
        using var stream = new LogicalPackageStream(catalog.Summary, provider);
        var reader = new Reader(catalog, stream, string.Empty);
        foreach (var record in catalog.Assets)
        {
            token.ThrowIfCancellationRequested();
            if (!record.ClassName.Equals("efdata_animnotify_trails", StringComparison.OrdinalIgnoreCase) ||
                record.SerialSize > 1024 * 1024 || ReadMotion(reader, record) is not { } motion ||
                Find(motion.Properties, "pstemplate") is not { Size: 4 } template ||
                !templates.Contains(BinaryPrimitives.ReadInt32LittleEndian(motion.Bytes.AsSpan(template.ValueOffset)))) continue;
            if (ReadSamples(catalog, motion) is { } samples) yield return (record.ObjectName, samples);
        }
    }

    internal static HashSet<int> TrailTemplates(IReadOnlyList<UnrealObjectImport> imports,
        IReadOnlyList<UnrealNameEntry> names, string package, string system)
    {
        var matches = new HashSet<int>();
        foreach (var item in imports)
        {
            if (!item.ObjectName.Resolve(names).Equals(system, StringComparison.OrdinalIgnoreCase) ||
                !item.ClassName.Resolve(names).Equals("ParticleSystem", StringComparison.OrdinalIgnoreCase)) continue;
            int outer = item.OuterIndex;
            for (int depth = 0; depth < 64 && outer < 0 && outer >= -imports.Count; depth++)
            {
                var owner = imports[-outer - 1];
                if (owner.OuterIndex == 0 && owner.ObjectName.Resolve(names).Equals(package, StringComparison.OrdinalIgnoreCase))
                    matches.Add(item.TableIndex);
                outer = owner.OuterIndex;
            }
        }
        return matches;
    }

    private static (byte[] Bytes, IReadOnlyList<ParticleProperty> Properties)? ReadMotion(Reader reader, AssetCatalogEntry record)
    {
        if (reader.Load(record.ExportIndex) is not { } data ||
            Find(data.Properties, "trail_default") is not { Size: 4 } track) return null;
        int index = BinaryPrimitives.ReadInt32LittleEndian(data.Bytes.AsSpan(track.ValueOffset));
        if (!reader.Exports.TryGetValue(index, out var entry) || entry.SerialSize > 4 * 1024 * 1024 ||
            !entry.ClassName.EndsWith("animnotify_trails", StringComparison.OrdinalIgnoreCase)) return null;
        return reader.Load(index);
    }

    private static ParticleTrailSample[]? ReadSamples(AssetCatalog catalog,
        (byte[] Bytes, IReadOnlyList<ParticleProperty> Properties) motion)
    {
        if (Find(motion.Properties, "trailsampleddata") is not { } samples ||
            ParticlePropertyStream.ReadStructArray(motion.Bytes, samples, catalog.Names) is not { Count: >= 2 } rows) return null;

        var result = new ParticleTrailSample[rows.Count];
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            float time = Float(motion.Bytes, Find(row, "relativetime"));
            if (!float.IsFinite(time) || time < 0 || i > 0 && time < result[i - 1].Time) return null;
            Vector3 Edge(string key)
            {
                if (Find(row, key) is not { Size: 12 } field) return new(float.NaN);
                return new(Float(motion.Bytes, field), Float(motion.Bytes, field, 4), Float(motion.Bytes, field, 8));
            }
            var first = Edge("firstedgesample");
            var second = Edge("secondedgesample");
            var control = Edge("controlpointsample");
            if (!float.IsFinite(first.LengthSquared() + second.LengthSquared() + control.LengthSquared())) return null;
            result[i] = new(time, first, control, second);
        }
        return result[^1].Time > 0 ? result : null;
    }
}
