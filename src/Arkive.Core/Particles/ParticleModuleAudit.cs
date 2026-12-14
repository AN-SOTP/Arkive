using System.Buffers.Binary;
using Arkive.Core.Archives;
using Arkive.Core.Assets;

namespace Arkive.Core.Particles;

public static partial class ParticleEffectModels
{
    public static string[] ModuleClasses(string packagesDirectory, IChunkProtectionProvider provider) =>
        ClassDefaults.ForDirectory(new DirectoryInfo(packagesDirectory), provider)?.Modules
            .Order(StringComparer.OrdinalIgnoreCase).ToArray() ?? [];

    public static void AuditModules(AssetCatalog catalog, string path, IChunkProtectionProvider provider, Action<string> count)
    {
        var defaults = ClassDefaults.ForPackage(path, provider);
        using var stream = new LogicalPackageStream(catalog.Summary, provider);
        var reader = new Reader(catalog, stream, string.Empty, defaults);
        foreach (var asset in catalog.Assets)
        {
            var name = asset.ClassName.ToLowerInvariant();
            if (!name.StartsWith("efparticlemodule", StringComparison.Ordinal)) continue;
            count($"exports.{name}");
            if (defaults?.Contains(name) != true) count($"missingClass.{name}");
            if (reader.Load(asset.ExportIndex) is not { } data)
            {
                count($"unreadable.{name}");
                continue;
            }

            var values = reader.ModuleValues(name, data.Bytes, data.Properties, property =>
            {
                var key = property.Name.ToLowerInvariant();
                var stripped = property.Children is [{ Size: 4 } reference] &&
                    reference.Name.Equals("distribution", StringComparison.OrdinalIgnoreCase) &&
                    BinaryPrimitives.ReadInt32LittleEndian(data.Bytes.AsSpan(reference.ValueOffset)) == 0;
                count(stripped ? $"stripped.{name}.{key}" : $"unresolved.{name}.{key}");
            });
            foreach (var (key, value) in values)
            {
                if (value is ParticleTableModel && Find(data.Properties, key)?.Child("lookuptable") is { Size: 4 })
                    count($"unbaked.{name}.{key}");
                if (value is ParticleTableModel table && (table.Values.Any(x => !float.IsFinite(x)) ||
                    !float.IsFinite(table.TimeScale) || !float.IsFinite(table.StartTime)))
                    count($"invalidTable.{name}.{key}");
                if (key is "power" or "splitcirclecount" or "farplane" or "spinaxis" or "startheight" &&
                    Find(data.Properties, key) is null)
                    count($"inherited.{name}.{key}");
                if (key == "light" && value is Dictionary<string, object> light && light.ContainsKey("brightness"))
                    count("components.brightness");
                if (key == "randomseedinfo" && value is Dictionary<string, object> seed &&
                    seed.GetValueOrDefault("randomseeds") is IReadOnlyList<int> { Count: > 0 })
                    count("components.randomseeds");
            }
        }
    }
}
