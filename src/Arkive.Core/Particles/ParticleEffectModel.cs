using System.Buffers.Binary;
using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.Inspection;
using Arkive.Core.StaticMeshes;

namespace Arkive.Core.Particles;

/// <summary>A baked value table as the preview samples it.</summary>
/// <param name="Dimensions">1 for a float setting, 3 for a vector or colour.</param>
/// <param name="ChunkSize">Floats per sample: Dimensions, or twice that for a uniform (random low–high) range.</param>
/// <param name="Kind">The recipe part that changes it, when one does.</param>
public sealed record ParticleTableModel(
    float[] Values,
    int Dimensions,
    int ChunkSize,
    float TimeScale,
    float StartTime,
    string? Kind)
{
    public byte Operation { get; init; }
    public byte AxisLock { get; init; }
    internal ParticleTableModel WithOverrides(byte[] bytes, ParticleProperty property)
    {
        byte Flag(string key, byte fallback) => property.Child(key) is { Size: 1 } field ? bytes[field.ValueOffset] : fallback;
        float Time(string key, float fallback) => property.Child(key) is { Size: 4 } field
            ? BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(field.ValueOffset)) : fallback;
        var operation = Flag("op", Operation);
        return this with
        {
            Operation = operation is 2 or 3 && ChunkSize == Dimensions * 2 ? operation : Operation,
            AxisLock = Flag("type", AxisLock),
            TimeScale = Time("lookuptabletimescale", TimeScale),
            StartTime = Time("lookuptablestarttime", StartTime)
        };
    }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ParticleCurveKey[]? Curve { get; init; }
}

public sealed record ParticleCurveKey(float Time, string Mode, float[] Arrive, float[] Leave);

/// <summary>
/// A setting the effect takes from whoever starts it: a skill hands named values (Color, Size...) to the effects it
/// plays. Without one the setting is <see cref="Constant"/>; with one, Normal mode maps the value from the input range to
/// the output range, Abs does so for its absolute value and Direct uses it as it is.
/// </summary>
/// <param name="Multiply">For Lost Ark's multiply distributions: the value scales <see cref="Base"/> instead.</param>
public sealed record ParticleParameterModel(
    string Name,
    int Dimensions,
    float[] Constant,
    float[] MinInput,
    float[] MaxInput,
    float[] MinOutput,
    float[] MaxOutput,
    string[] Modes,
    bool Multiply,
    ParticleTableModel? Base,
    string? Kind);

/// <summary>One module of an emitter: its class and its settings by property name.</summary>
public sealed record ParticleModuleModel(string Class, string Name, IReadOnlyDictionary<string, object> Values)
{
    internal ParticleSurface? Surface { get; init; }
}

public sealed record ParticleMeshMaterial(string Name, string? Package);

/// <summary>One emitter at its first detail level, with the modules that shape its particles.</summary>
public sealed record ParticleEmitterModel(
    int Index,
    string Name,
    bool Enabled,
    string? Material,
    string? Mesh,
    IReadOnlyList<ParticleModuleModel> Modules)
{
    /// <summary>The alias of the package the material is in (an effect's materials mostly live in shared packages).</summary>
    public string? MaterialPackage { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public ParticleTrailSample[]? TrailSamples { get; init; }

    /// <summary>The alias of the package the mesh is in.</summary>
    public string? MeshPackage { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ParticleMeshMaterial?[]? MeshMaterials { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ParticleMeshMaterial? MeshFallback { get; init; }
}

/// <summary>What the particle preview plays: a system's emitters and their settings, as the game stores them.</summary>
public sealed record ParticleEffectModel(string System, string PackageAlias, IReadOnlyList<ParticleEmitterModel> Emitters);

public static partial class ParticleEffectModels
{
    /// <summary>Reads the system's emitters (first detail level) and their modules for the live preview.</summary>
    /// <param name="packageFile">
    /// A package's file by its alias. Lost Ark's systems share modules with systems in other packages (a cast effect's
    /// lifetime and size modules are often another effect's); without this those modules are left out.
    /// </param>
    public static ParticleEffectModel Build(
        string packagePath, string packageAlias, string systemObjectName, string? systemObjectPath,
        IChunkProtectionProvider protectionProvider, Func<string, string?>? packageFile = null,
        Func<string, AssetCatalog>? readCatalog = null)
    {
        readCatalog ??= new AssetCatalogReader(protectionProvider: protectionProvider).Read;
        var catalog = readCatalog(packagePath);
        var defaults = ClassDefaults.ForPackage(packagePath, protectionProvider);
        var system = ParticleEffects.FindSystem(catalog, packagePath, systemObjectName, systemObjectPath);
        using var logical = new LogicalPackageStream(catalog.Summary, protectionProvider);
        var others = new Dictionary<string, Reader?>(StringComparer.OrdinalIgnoreCase);
        var streams = new List<LogicalPackageStream>();
        try
        {
            return Build(new Reader(catalog, logical, packageAlias, defaults), system, packageAlias, Open);
        }
        finally
        {
            foreach (var stream in streams) stream.Dispose();
        }

        Reader? Open(string alias)
        {
            if (others.TryGetValue(alias, out var found)) return found;
            Reader? opened = null;
            if (packageFile?.Invoke(alias) is { } file && File.Exists(file))
            {
                try
                {
                    var other = readCatalog(file);
                    var stream = new LogicalPackageStream(other.Summary, protectionProvider);
                    streams.Add(stream);
                    opened = new Reader(other, stream, alias, defaults);
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException)
                {
                }
            }
            return others[alias] = opened;
        }
    }

    private static ParticleEffectModel Build(Reader reader, AssetCatalogEntry system, string packageAlias, Func<string, Reader?> open)
    {
        var systemObjectName = system.ObjectName;
        var systemData = reader.Load(system.ExportIndex) ?? throw new InvalidDataException($"{systemObjectName}'s properties could not be read.");
        var emitters = new List<ParticleEmitterModel>();
        var emitterRefs = Find(systemData.Properties, "emitters") is { } list
            ? ParticlePropertyStream.ReadObjectArray(systemData.Bytes, list) ?? []
            : [];
        foreach (var emitterRef in emitterRefs)
        {
            if (reader.Load(emitterRef) is not { } emitter) continue;
            var name = Find(emitter.Properties, "emittername") is { } nameProperty ? reader.NameValue(emitter.Bytes, nameProperty) : $"Emitter {emitters.Count + 1}";
            var lods = Find(emitter.Properties, "lodlevels") is { } lodList ? ParticlePropertyStream.ReadObjectArray(emitter.Bytes, lodList) ?? [] : [];
            if (lods.Count == 0 || reader.Load(lods[0]) is not { } lod) continue;
            var moduleRefs = new List<int>();
            foreach (var single in new[] { "requiredmodule", "spawnmodule", "typedatamodule" })
                if (Find(lod.Properties, single) is { Size: 4 } reference)
                    moduleRefs.Add(BinaryPrimitives.ReadInt32LittleEndian(lod.Bytes.AsSpan(reference.ValueOffset)));
            if (Find(lod.Properties, "modules") is { } modules)
                moduleRefs.AddRange(ParticlePropertyStream.ReadObjectArray(lod.Bytes, modules) ?? []);
            var enabled = Find(lod.Properties, "benabled") is not { } enabledProperty || lod.Bytes[enabledProperty.ValueOffset] != 0;
            var models = new List<ParticleModuleModel>();
            string? material = null, mesh = null, materialPackage = null, meshPackage = null;
            ParticleMeshMaterial?[]? defaults = null, overrides = null;
            foreach (var moduleRef in moduleRefs.Where(reference => reference != 0).Distinct())
            {
                // A module another system owns is read from its own package.
                if ((moduleRef > 0 ? (reader, moduleRef) : reader.Import(moduleRef, open)) is not ({ } owner, var local) ||
                    owner.Load(local) is not { } module) continue;
                var asset = owner.Exports[local];
                var values = owner.ModuleValues(asset.ClassName, module.Bytes, module.Properties);
                if (asset.ClassName.Contains("required", StringComparison.OrdinalIgnoreCase) && values.TryGetValue("material", out var found))
                {
                    material = found as string;
                    materialPackage = owner.PackageOf(module.Bytes, Find(module.Properties, "material"));
                }
                if (asset.ClassName.Contains("typedatamesh", StringComparison.OrdinalIgnoreCase) && values.TryGetValue("mesh", out var meshName))
                {
                    mesh = meshName as string;
                    meshPackage = owner.PackageOf(module.Bytes, Find(module.Properties, "mesh"));
                    if (values.GetValueOrDefault("boverridematerial") is not true &&
                        Find(module.Properties, "mesh") is { Size: 4 } property)
                    {
                        var reference = BinaryPrimitives.ReadInt32LittleEndian(module.Bytes.AsSpan(property.ValueOffset));
                        if ((reference > 0 ? (owner, reference) : owner.Import(reference, open)) is ({ } source, var index))
                            defaults = source.MeshSlots(index);
                    }
                }
                if (asset.ClassName.Equals("ParticleModuleMeshMaterial", StringComparison.OrdinalIgnoreCase) &&
                    values.GetValueOrDefault("benabled") is not false && Find(module.Properties, "meshmaterials") is { } slots &&
                    ParticlePropertyStream.ReadObjectArray(module.Bytes, slots) is { Count: > 0 and <= 64 } references)
                {
                    overrides = references.Select(owner.Material).ToArray();
                }
                if (asset.ClassName.Equals("ParticleModuleMaterialByParameter", StringComparison.OrdinalIgnoreCase) &&
                    values.GetValueOrDefault("benabled") is not false &&
                    values.GetValueOrDefault("defaultmaterials") is IReadOnlyList<int> { Count: > 0 and <= 64 } refs)
                {
                    if (mesh == null)
                    {
                        if (owner.Material(refs[0]) is { } sprite) (material, materialPackage) = (sprite.Name, sprite.Package);
                    }
                    else
                    {
                        if (overrides == null || overrides.Length < refs.Count) Array.Resize(ref overrides, refs.Count);
                        for (int i = 0; i < refs.Count; i++)
                            if (owner.Material(refs[i]) is { } slot) overrides[i] = slot;
                    }
                }
                var model = new ParticleModuleModel(asset.ClassName.ToLowerInvariant(), asset.ObjectName, values);
                if (model.Class == "efparticlemodulelocationprimitivemesh" && values.GetValueOrDefault("benabled") is not false &&
                    Find(module.Properties, "mesh") is { Size: 4 } shape)
                {
                    var reference = BinaryPrimitives.ReadInt32LittleEndian(module.Bytes.AsSpan(shape.ValueOffset));
                    if ((reference > 0 ? (owner, reference) : owner.Import(reference, open)) is ({ } source, var index))
                        model = model with { Surface = source.Surface(index) };
                }
                models.Add(model);
            }
            ParticleMeshMaterial?[]? materials = null;
            ParticleMeshMaterial? fallback = null;
            if (mesh != null && (defaults != null || overrides != null))
            {
                fallback = material == null ? null : new ParticleMeshMaterial(material, materialPackage);
                materials = new ParticleMeshMaterial?[Math.Max(defaults?.Length ?? 0, overrides?.Length ?? 0)];
                for (int i = 0; i < materials.Length; i++)
                    materials[i] = overrides?.ElementAtOrDefault(i) ?? defaults?.ElementAtOrDefault(i) ?? fallback;
                if (materials.FirstOrDefault() is { } first) (material, materialPackage) = (first.Name, first.Package);
            }
            emitters.Add(new ParticleEmitterModel(emitters.Count, name, enabled, material, mesh, models)
            {
                MaterialPackage = materialPackage, MeshPackage = meshPackage,
                MeshMaterials = materials,
                MeshFallback = overrides != null && defaults == null ? fallback : null,
            });
        }
        return new ParticleEffectModel(system.ObjectName, packageAlias, emitters);
    }

    private static ParticleProperty? Find(IReadOnlyList<ParticleProperty> properties, string name) =>
        properties.FirstOrDefault(property => property.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static float Float(byte[] bytes, ParticleProperty? property, int offset = 0) =>
        property is { Size: >= 4 } ? BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(property.ValueOffset + offset)) : 0;

    private sealed class Reader(AssetCatalog catalog, LogicalPackageStream logical, string alias, ClassDefaults? defaults = null)
    {
        /// <summary>The package an object property's object is in: this one for an export, else the import's outermost package.</summary>
        public string? PackageOf(byte[] bytes, ParticleProperty? property)
        {
            if (property is not { Size: 4 }) return null;
            return PackageOf(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(property.ValueOffset)));
        }

        public string? PackageOf(int reference)
        {
            if (reference > 0) return alias;
            string? package = null;
            int depth = 0;
            for (var outer = reference; outer < 0 && outer >= -catalog.Imports.Count && depth++ < 64;)
            {
                var item = catalog.Imports[-outer - 1];
                if (item.OuterIndex == 0) package = item.ObjectName.Resolve(catalog.Names);
                outer = item.OuterIndex;
            }
            return package;
        }

        public IReadOnlyDictionary<int, AssetCatalogEntry> Exports { get; } = catalog.Assets.ToDictionary(asset => asset.ExportIndex);

        public ParticleMeshMaterial? Material(int reference) =>
            ObjectName(reference) is { } name ? new(name, PackageOf(reference)) : null;

        private readonly Dictionary<int, ParticleMeshMaterial?[]?> _slots = [];
        private readonly Dictionary<int, ParticleSurface?> _surfaces = [];

        public ParticleSurface? Surface(int reference)
        {
            if (_surfaces.TryGetValue(reference, out var shape)) return shape;
            _surfaces[reference] = null;
            if (!Exports.TryGetValue(reference, out var mesh) || mesh.SerialSize is <= 0 or > 32 * 1024 * 1024 ||
                !mesh.ClassName.Equals("StaticMesh", StringComparison.OrdinalIgnoreCase)) return null;
            try
            {
                var bytes = ParticleEffects.Read(logical, mesh);
                var parser = new StaticMeshNativeLayoutParser();
                foreach (var candidate in Ue3PropertyStreamProbe.FindCandidates(bytes, mesh.SerialOffset, catalog.Names))
                    if (parser.TryParse(bytes, mesh.SerialOffset, candidate.EndOffset, out var layout, out _) &&
                        layout?.Lods.FirstOrDefault() is { } lod)
                    {
                        var decoded = new StaticMeshSemanticDecoder().DecodeOne(bytes, lod);
                        return _surfaces[reference] = ParticleSurface.Create(decoded.Positions, decoded.Indices);
                    }
            }
            catch (Exception error) when (error is InvalidDataException or IOException or NotSupportedException or OverflowException)
            {
                return null;
            }
            return null;
        }

        public ParticleMeshMaterial?[]? MeshSlots(int reference)
        {
            if (_slots.TryGetValue(reference, out var slots)) return slots;
            _slots[reference] = null;
            if (!Exports.TryGetValue(reference, out var mesh) || mesh.SerialSize is <= 0 or > 32 * 1024 * 1024 ||
                !mesh.ClassName.Equals("StaticMesh", StringComparison.OrdinalIgnoreCase)) return null;
            try
            {
                var bytes = ParticleEffects.Read(logical, mesh);
                var parser = new StaticMeshNativeLayoutParser();
                foreach (var candidate in Ue3PropertyStreamProbe.FindCandidates(bytes, mesh.SerialOffset, catalog.Names))
                    if (parser.TryParse(bytes, mesh.SerialOffset, candidate.EndOffset, out var layout, out _) &&
                        layout?.Lods.FirstOrDefault() is { } lod && lod.Sections.Count is > 0 and <= 64)
                        return _slots[reference] = lod.Sections.Select(s => Material(s.MaterialReference)).ToArray();
            }
            catch (Exception error) when (error is InvalidDataException or IOException or NotSupportedException or OverflowException)
            {
                // The required module remains usable even when the mesh layout is unknown.
            }
            return null;
        }

        /// <summary>
        /// The export an import names, in the package it comes from: the import's outer chain ends in that package, and
        /// the export there has the same name under the same outer (particlemodulesize_17 of par_y_dbl_3rd_cast01_3).
        /// </summary>
        public (Reader? Owner, int Reference) Import(int reference, Func<string, Reader?> open)
        {
            if (reference >= 0 || reference < -catalog.Imports.Count) return (null, 0);
            var import = catalog.Imports[-reference - 1];
            var name = import.ObjectName.Resolve(catalog.Names);
            var path = new List<string>();
            for (var outer = import.OuterIndex; outer < 0 && outer >= -catalog.Imports.Count && path.Count < 8;)
            {
                var item = catalog.Imports[-outer - 1];
                path.Add(item.ObjectName.Resolve(catalog.Names));
                outer = item.OuterIndex;
            }
            if (path.Count == 0 || open(path[^1]) is not { } owner) return (null, 0);
            var parent = path[0];
            var matches = owner.Exports.Values.Where(asset => asset.ObjectName.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
            var match = matches.FirstOrDefault(asset => asset.ObjectPath.Contains(parent + "." + name, StringComparison.OrdinalIgnoreCase))
                        ?? (path.Count == 1 || matches.Length == 1 ? matches.FirstOrDefault() : null);
            return match is null ? (null, 0) : (owner, match.ExportIndex);
        }

        public (byte[] Bytes, IReadOnlyList<ParticleProperty> Properties)? Load(int reference)
        {
            if (!Exports.TryGetValue(reference, out var asset)) return null;
            var bytes = ParticleEffects.Read(logical, asset);
            if (ParticlePropertyStream.Read(bytes, catalog.Names) is { } properties) return (bytes, properties);
            return ParticlePropertyStream.IsDefaultOnly(bytes, catalog.Names) ? (bytes, []) : null;
        }

        public Dictionary<string, object> ModuleValues(string name, byte[] bytes, IReadOnlyList<ParticleProperty> properties,
            Action<ParticleProperty>? unresolved = null)
        {
            var values = Values(bytes, properties);
            foreach (var property in properties)
            {
                if (values.ContainsKey(property.Name)) continue;
                if (property.Child("distribution") is { Size: 4 } reference &&
                    BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(reference.ValueOffset)) == 0 &&
                    property.Child("lookuptable") is null &&
                    (property.Child("op") != null || property.Child("type") != null ||
                        property.Child("lookuptabletimescale") != null || property.Child("lookuptablestarttime") != null) &&
                    defaults?.Table(name, property.Name) is { } table)
                {
                    values[property.Name.ToLowerInvariant()] = table.WithOverrides(bytes, property);
                }
                else unresolved?.Invoke(property);
            }
            if (name.Equals("EFParticleModuleTypeDataLight", StringComparison.OrdinalIgnoreCase))
            {
                var light = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                if (Find(properties, "pointlightcomponent") is { Size: 4 } component)
                {
                    var reference = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(component.ValueOffset));
                    if (Exports.TryGetValue(reference, out var asset) &&
                        asset.ClassName.Equals("PointLightComponent", StringComparison.OrdinalIgnoreCase) &&
                        Load(reference) is { } data)
                        light = Values(data.Bytes, data.Properties);
                }
                values["light"] = defaults?.Merge(ClassDefaults.LightTemplate, light) ?? light;
            }
            return defaults?.Merge(name, values) ?? values;
        }

        public Dictionary<string, object> Values(byte[] bytes, IReadOnlyList<ParticleProperty> properties)
        {
            var values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in properties)
            {
                var key = (property.ArrayIndex > 0 ? $"{property.Name}[{property.ArrayIndex}]" : property.Name).ToLowerInvariant();
                object? value = property.Type switch
                {
                    "floatproperty" when property.Size == 4 => BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(property.ValueOffset)),
                    "intproperty" when property.Size == 4 => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(property.ValueOffset)),
                    "boolproperty" => bytes[property.ValueOffset] != 0,
                    "byteproperty" when property.Size == 8 => NameValue(bytes, property).ToLowerInvariant(),
                    "byteproperty" when property.Size == 1 => (int)bytes[property.ValueOffset],
                    "nameproperty" when property.Size == 8 => NameValue(bytes, property),
                    "objectproperty" when property.Size == 4 => ObjectName(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(property.ValueOffset))),
                    "structproperty" => Struct(bytes, property),
                    "arrayproperty" when key == "sourceoffsetdefaults" && property.Size is >= 4 and <= 3076 =>
                        ReadOffsets(bytes, property),
                    "arrayproperty" when key == "randomseeds" && property.Size <= 16388 =>
                        ParticlePropertyStream.ReadObjectArray(bytes, property),
                    "arrayproperty" when key == "defaultmaterials" && property.Size <= 260 =>
                        ParticlePropertyStream.ReadObjectArray(bytes, property),
                    "arrayproperty" when key is "validassociatedbones" or "materialparameters" or "actorstocollidewith" =>
                        ParticlePropertyStream.ReadNameArray(bytes, property, catalog.Names),
                    "arrayproperty" when property.Name.Equals("burstlist", StringComparison.OrdinalIgnoreCase) ||
                                           property.Name.Equals("events", StringComparison.OrdinalIgnoreCase) ||
                                           property.Name.Equals("dynamicparams", StringComparison.OrdinalIgnoreCase) =>
                        ParticlePropertyStream.ReadStructArray(bytes, property, catalog.Names)?.Select(element => Values(bytes, element)).ToArray(),
                    _ => null,
                };
                if (value is not null) values[key] = value;
            }
            return values;
        }

        private static float[][]? ReadOffsets(byte[] bytes, ParticleProperty property)
        {
            int count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(property.ValueOffset));
            if (count is < 1 or > 256 || property.Size != 4 + count * 12) return null;
            var offsets = new float[count][];
            for (int i = 0; i < count; i++)
            {
                int start = property.ValueOffset + 4 + i * 12;
                offsets[i] = [BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(start)),
                    BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(start + 4)),
                    BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(start + 8))];
            }
            return offsets;
        }

        private object? Struct(byte[] bytes, ParticleProperty property)
        {
            var vector = ParticleEffects.IsVector(property);
            if (vector || string.Equals(property.StructName, "rawdistributionfloat", StringComparison.OrdinalIgnoreCase))
            {
                var baked = Table(bytes, property, vector);
                // Distributions that read a value handed in by the skill cannot be baked; their own object holds the mapping.
                if (property.Child("distribution") is { Size: 4 } reference &&
                    BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(reference.ValueOffset)) is > 0 and var index &&
                    Exports.TryGetValue(index, out var distribution) &&
                    (baked is null || distribution.ClassName.Contains("particleparameter", StringComparison.OrdinalIgnoreCase)) &&
                    Load(index) is { } data)
                {
                    var kind = ParticleEffects.KindOf(property)?.ToString();
                    var name = distribution.ClassName;
                    if (name.Contains("particleparameter", StringComparison.OrdinalIgnoreCase))
                        return Parameter(data.Bytes, data.Properties, name, vector ? 3 : 1, baked, kind);
                    if (name.Equals(vector ? "DistributionVectorConstantCurve" : "DistributionFloatConstantCurve", StringComparison.OrdinalIgnoreCase) &&
                        Find(data.Properties, "constantcurve")?.Child("points") is { } points)
                        return ConstantCurve(data.Bytes, points, kind, vector ? 3 : 1);
                    if (!vector && (name.Equals("DistributionFloatConstant", StringComparison.OrdinalIgnoreCase) ||
                                    name.Equals("DistributionFloatUniform", StringComparison.OrdinalIgnoreCase)))
                    {
                        float Value(string key) => Find(data.Properties, key) is { Type: "floatproperty", Size: 4 } field
                            ? Float(data.Bytes, field) : defaults?.Channel(name, key, 0) ?? 0;
                        return name.EndsWith("Uniform", StringComparison.OrdinalIgnoreCase)
                            ? new ParticleTableModel([0, 0, Value("min"), Value("max")], 1, 2, 0, 0, kind) { Operation = 2 }
                            : new ParticleTableModel([0, 0, Value("constant")], 1, 1, 0, 0, kind) { Operation = 1 };
                    }
                }
                return baked;
            }
            if (property.Name.Equals("randomseedinfo", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(property.StructName, "orbitoptions", StringComparison.OrdinalIgnoreCase))
                return Values(bytes, property.Children);
            var type = property.StructName?.ToLowerInvariant();
            if (type == "color" && property.Size == 4)
            {
                var offset = property.ValueOffset;
                return new[] { bytes[offset + 2] / 255f, bytes[offset + 1] / 255f, bytes[offset] / 255f };
            }
            if (type == "vector2d" && property.Size == 8)
                return new[] { Float(bytes, property, 0), Float(bytes, property, 4) };
            if (type == "rotator" && property.Size == 12)
                return Enumerable.Range(0, 3).Select(axis =>
                    BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(property.ValueOffset + axis * 4))).ToArray();
            if (property.Children.Count == 0 && property.Size == 12)
                return new[] { Float(bytes, property, 0), Float(bytes, property, 4), Float(bytes, property, 8) };
            return null;
        }

        private ParticleTableModel? ConstantCurve(byte[] bytes, ParticleProperty points, string? kind, int dimensions)
        {
            var entries = ParticlePropertyStream.ReadStructArray(bytes, points, catalog.Names);
            if (entries is not { Count: > 0 }) return null;
            var keys = new ParticleCurveKey[entries.Count];
            var values = new float[2 + entries.Count * dimensions];
            for (var i = 0; i < entries.Count; i++)
            {
                var fields = entries[i];
                var time = Float(bytes, Find(fields, "inval"));
                if (!float.IsFinite(time) || i > 0 && time < keys[i - 1].Time) return null;
                float[] Channels(string key)
                {
                    var channels = new float[dimensions];
                    if (Find(fields, key) is { } field && field.Size == 4 * dimensions)
                        for (int d = 0; d < dimensions; d++) channels[d] = Float(bytes, field, 4 * d);
                    return channels;
                }
                var mode = Find(fields, "interpmode") is { Size: 8 } tag ? NameValue(bytes, tag).ToLowerInvariant() : "cim_linear";
                Channels("outval").CopyTo(values, 2 + i * dimensions);
                keys[i] = new(time, mode, Channels("arrivetangent"), Channels("leavetangent"));
                if (!keys[i].Arrive.All(float.IsFinite) || !keys[i].Leave.All(float.IsFinite)) return null;
            }
            return values.All(float.IsFinite) ? new ParticleTableModel(values, dimensions, dimensions, 0, 0, kind) { Curve = keys } : null;
        }

        private ParticleParameterModel Parameter(byte[] bytes, IReadOnlyList<ParticleProperty> properties, string className,
            int dimensions, ParticleTableModel? baked, string? kind)
        {
            float[] Read(string name, float fallback)
            {
                var found = Find(properties, name);
                if (found is { Type: "floatproperty" }) return Enumerable.Repeat(Float(bytes, found), dimensions).ToArray();
                return found is { Size: >= 12 }
                    ? [Float(bytes, found, 0), Float(bytes, found, 4), Float(bytes, found, 8)]
                    : Enumerable.Range(0, dimensions).Select(axis => defaults?.Channel(className, name, axis) ?? fallback).ToArray();
            }
            var modes = new string[dimensions];
            for (var axis = 0; axis < dimensions; axis++)
            {
                var mode = properties.FirstOrDefault(item => item.Name is "parammode" or "parammodes" && item.ArrayIndex == axis);
                modes[axis] = mode switch
                {
                    { Size: 8 } => NameValue(bytes, mode).ToLowerInvariant(),
                    { Size: 1 } => bytes[mode.ValueOffset] switch { 1 => "dpm_abs", 2 => "dpm_direct", _ => "dpm_normal" },
                    _ => "dpm_normal",
                };
            }
            var name = Find(properties, "parametername") is { Size: 8 } parameter ? NameValue(bytes, parameter) : string.Empty;
            var multiply = className.Contains("multiply", StringComparison.OrdinalIgnoreCase);
            // A multiply distribution scales another distribution (its first nested raw distribution) by the parameter.
            var nested = multiply ? Values(bytes, properties).Values.OfType<ParticleTableModel>().FirstOrDefault() : null;
            var max = className.StartsWith("EFDistribution", StringComparison.OrdinalIgnoreCase) && multiply ? 100f : 1f;
            if (multiply && nested == null && baked == null && className.StartsWith("EFDistribution", StringComparison.OrdinalIgnoreCase)
                && !properties.Any(p => p.Child("distribution") != null))
                multiply = false;
            return new ParticleParameterModel(name, dimensions, Read("constant", 0), Read("mininput", 0), Read("maxinput", max),
                Read("minoutput", 0), Read("maxoutput", max), modes, multiply, nested ?? baked, kind);
        }

        private static ParticleTableModel? Table(byte[] bytes, ParticleProperty property, bool vector)
        {
            if (property.Child("lookuptable") is not { Type: "arrayproperty", Size: >= 4 } table) return null;
            var count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(table.ValueOffset));
            if (count < 3 || table.Size != 4 + count * 4L) return null;
            var values = new float[count];
            for (var index = 0; index < count; index++)
                values[index] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(table.ValueOffset + 4 + index * 4));
            var dimensions = vector ? 3 : 1;
            byte Flag(string name) => property.Child(name) is { Size: 1 } field ? bytes[field.ValueOffset] : (byte)0;
            var operation = Flag("op");
            var chunk = property.Child("lookuptablechunksize") is { Type: "byteproperty", Size: 1 } chunkProperty
                ? bytes[chunkProperty.ValueOffset] : operation is 2 or 3 ? dimensions * 2 : dimensions;
            if (chunk < dimensions || count < chunk + 2 || (count - 2) % chunk != 0) return null;
            return new ParticleTableModel(values, dimensions, chunk,
                Float(bytes, property.Child("lookuptabletimescale")), Float(bytes, property.Child("lookuptablestarttime")),
                ParticleEffects.KindOf(property)?.ToString()) { Operation = operation, AxisLock = Flag("type") };
        }

        public string NameValue(byte[] bytes, ParticleProperty property)
        {
            var index = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(property.ValueOffset));
            var number = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(property.ValueOffset + 4));
            return index >= 0 && index < catalog.Names.Count ? new UnrealNameReference(index, number).Resolve(catalog.Names) : string.Empty;
        }

        public string? ObjectName(int reference) => reference switch
        {
            > 0 when reference <= catalog.Exports.Count => catalog.Exports[reference - 1].ObjectName.Resolve(catalog.Names),
            < 0 when reference >= -catalog.Imports.Count => catalog.Imports[-reference - 1].ObjectName.Resolve(catalog.Names),
            _ => null,
        };
    }
}
