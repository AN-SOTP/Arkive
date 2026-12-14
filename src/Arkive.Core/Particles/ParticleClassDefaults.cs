using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.Discovery;

namespace Arkive.Core.Particles;

public static partial class ParticleEffectModels
{
    private sealed class ClassDefaults
    {
        private static readonly object Gate = new();
        private static (string Key, ClassDefaults? Value) cache;
        private readonly Dictionary<string, Dictionary<string, object>> classes = new(StringComparer.OrdinalIgnoreCase);

        public static ClassDefaults? ForPackage(string package, IChunkProtectionProvider provider) =>
            ForDirectory(new FileInfo(package).Directory, provider);

        public static ClassDefaults? ForDirectory(DirectoryInfo? directory, IChunkProtectionProvider provider)
        {
            while (directory is not null && !directory.Name.Equals("Packages", StringComparison.OrdinalIgnoreCase))
                directory = directory.Parent;
            if (directory?.Parent is not { } root) return null;
            try
            {
                var scripts = root.EnumerateFiles("*.u").Select(file => (File: file, Alias: LostArkPackageName.GetDisplayName(file.Name).ToLowerInvariant()))
                    .Where(item => item.Alias is "engine" or "efgame").OrderBy(item => item.Alias != "engine").ToArray();
                if (scripts.Length == 0) return null;
                var key = string.Join('|', scripts.Select(item => $"{item.File.FullName}:{item.File.Length}:{item.File.LastWriteTimeUtc.Ticks}"));
                lock (Gate)
                {
                    if (cache.Key == key) return cache.Value;
                    var result = new ClassDefaults();
                    foreach (var (file, alias) in scripts)
                        result.Load(file.FullName, alias, provider);
                    cache = (key, result);
                    return result;
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
            {
                return null;
            }
        }

        private void Load(string file, string alias, IChunkProtectionProvider provider)
        {
            var catalog = new AssetCatalogReader(protectionProvider: provider).Read(file);
            using var stream = new LogicalPackageStream(catalog.Summary, provider);
            var reader = new Reader(catalog, stream, alias);
            var parents = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var objects = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var asset in catalog.Assets)
            {
                if (asset.ClassName.Equals("Class", StringComparison.OrdinalIgnoreCase))
                    parents[asset.ObjectName] = reader.ObjectName(catalog.Exports[asset.ExportIndex - 1].SuperIndex);
                else if (asset.ObjectName.StartsWith("Default__", StringComparison.OrdinalIgnoreCase))
                    objects[asset.ClassName] = asset.ExportIndex;
            }

            foreach (var name in parents.Keys)
                if (name.StartsWith("EFParticleModule", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("EFDistribution", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("ParticleModule", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("Distribution", StringComparison.OrdinalIgnoreCase)
                    || name is "LightComponent" or "PointLightComponent")
                    Resolve(name, 0);

            foreach (var asset in catalog.Assets)
                if (asset.ClassName.Equals("PointLightComponent", StringComparison.OrdinalIgnoreCase)
                    && asset.ObjectPath.Contains(".Default__EFParticleModuleTypeDataLight.", StringComparison.OrdinalIgnoreCase)
                    && reader.Load(asset.ExportIndex) is { } light)
                    classes[LightTemplate] = Merge("PointLightComponent", reader.Values(light.Bytes, light.Properties));

            void Resolve(string name, int depth)
            {
                if (classes.ContainsKey(name) || depth > 24 || !parents.TryGetValue(name, out var parent)) return;
                if (parent is not null) Resolve(parent, depth + 1);
                var properties = objects.TryGetValue(name, out var reference) && reader.Load(reference) is { } data
                    ? reader.Values(data.Bytes, data.Properties)
                    : new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                classes[name] = Merge(parent, properties);
            }
        }

        public const string LightTemplate = "EFParticleModuleTypeDataLight.PointLightComponent0";

        public bool Contains(string name) => classes.ContainsKey(name);

        public ParticleTableModel? Table(string name, string key) =>
            classes.GetValueOrDefault(name)?.GetValueOrDefault(key) as ParticleTableModel;

        public IEnumerable<string> Modules => classes.Keys.Where(name =>
            name.StartsWith("EFParticleModule", StringComparison.OrdinalIgnoreCase) && name != LightTemplate);

        public Dictionary<string, object> Merge(string? name, Dictionary<string, object> values)
        {
            if (name is null || !classes.TryGetValue(name, out var inherited)) return values;
            Inherit(values, inherited);
            return values;
        }

        public float? Channel(string name, string key, int axis) =>
            classes.GetValueOrDefault(name)?.GetValueOrDefault(key) switch
            {
                float number => number,
                float[] vector when axis < vector.Length => vector[axis],
                _ => null,
            };
    }

    internal static void Inherit(Dictionary<string, object> values, IReadOnlyDictionary<string, object> inherited)
    {
        foreach (var (key, value) in inherited)
        {
            if (value is Dictionary<string, object> nested && values.GetValueOrDefault(key) is Dictionary<string, object> child)
            {
                foreach (var pair in nested) child.TryAdd(pair.Key, pair.Value);
            }
            else values.TryAdd(key, value);
        }
    }
}
