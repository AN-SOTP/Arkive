using System.Buffers.Binary;
using System.Text.Json.Nodes;
using Arkive.Core.Particles;

namespace Arkive.Core.Extraction;

/// <summary>A particle system of a package: its name, the groups it is inside (often none) and its number in the package.</summary>
public sealed record EffectSystem(string Package, string Object, string Outer, int ExportIndex)
{
    /// <summary>package.object, as skills and maps name a system.</summary>
    public string Name => Package + "." + Object;
}

/// <summary>Something an effect uses that lives outside it: a material, a mesh, a texture or another object.</summary>
/// <param name="Kind">material, mesh, texture or other.</param>
/// <param name="Nodes">The places in the document that describe it, where an export writes the file it saved.</param>
public sealed record EffectAsset(string Kind, ExportReference Reference, IReadOnlyList<JsonObject> Nodes);

/// <summary>One particle system read into a document, with what it uses and how completely it was read.</summary>
public sealed record EffectDocument(EffectSystem System, JsonObject Json, IReadOnlyList<EffectAsset> Assets, EffectDecodeCounts Counts)
{
    /// <summary>The document as indented JSON text.</summary>
    public string ToJson() => EffectJson.Serialize(Json);

    /// <summary>Writes the document as indented JSON.</summary>
    public void Save(string path) => EffectJson.Write(path, Json);
}

/// <summary>
/// Reads a particle system into a JSON document: the system's own settings, every emitter, every detail level of
/// every emitter with its modules in order, every property of every module, and every distribution with both the
/// table the game samples and the curve or range it was made from. It is a faithful data dump for rebuilding an
/// effect by hand in another tool, not a conversion to another engine's format: nothing is converted, renamed or
/// filled in, and what cannot be read for certain is written as raw bytes.
/// </summary>
public sealed class EffectDump : IDisposable
{
    public const string Format = "arkive-effect";
    public const string ObjectFormat = "arkive-effect-object";
    public const int FormatVersion = 1;
    public const string Note = "A faithful data dump for rebuilding an effect by hand in another tool, not a conversion to another engine's format.";

    private static readonly HashSet<string> SystemStructure = new(StringComparer.OrdinalIgnoreCase) { "emitters" };
    private static readonly HashSet<string> EmitterStructure = new(StringComparer.OrdinalIgnoreCase) { "lodlevels" };
    private static readonly HashSet<string> LevelStructure = new(StringComparer.OrdinalIgnoreCase) { "requiredmodule", "spawnmodule", "typedatamodule", "modules" };
    private static readonly HashSet<string> MaterialStructure = new(StringComparer.OrdinalIgnoreCase) { "expressions" };
    private static readonly string[] SubUvSettings = ["interpolationmethod", "subimages_horizontal", "subimages_vertical", "bscaleuv", "randomimagetime", "randomimagechanges"];

    private readonly EffectPackages _packages;

    public EffectDump(ExportGame game)
    {
        ArgumentNullException.ThrowIfNull(game);
        _packages = new EffectPackages(game);
    }

    /// <summary>Every particle system of a package, or null when the game has no package of that name.</summary>
    public IReadOnlyList<EffectSystem>? Systems(string packageAlias)
    {
        if (_packages.Open(packageAlias) is not { } package) return null;
        return package.ExportsOfClass("particlesystem")
            .Select(index => new EffectSystem(package.Alias, package.NameOf(index), EffectPackages.OuterPath(package, index), index)).ToArray();
    }

    /// <summary>
    /// The systems a name stands for: "package.object" (every system of that name, whatever group it is in) or
    /// "package.group.object". Empty when the package has no such system, null when the game has no such package.
    /// </summary>
    public IReadOnlyList<EffectSystem>? Find(string name)
    {
        var parts = name.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2) throw new ArgumentException($"A particle system is named package.object, not '{name}'.", nameof(name));
        if (Systems(parts[0]) is not { } systems) return null;
        var outer = string.Join('.', parts[1..^1]);
        return systems.Where(system => system.Object.Equals(parts[^1], StringComparison.OrdinalIgnoreCase) &&
                                       (outer.Length == 0 || system.Outer.Equals(outer, StringComparison.OrdinalIgnoreCase))).ToArray();
    }

    /// <summary>
    /// The objects of a package that are effect data but not particle systems: weapon trail notifies
    /// (efdata_animnotify_trails and animnotify_trails, with their recorded samples). Null when the game has no such package.
    /// </summary>
    public IReadOnlyList<EffectSystem>? EffectObjects(string packageAlias)
    {
        if (_packages.Open(packageAlias) is not { } package) return null;
        var found = new List<EffectSystem>();
        for (var index = 1; index <= package.Catalog.Exports.Count; index++)
            if (IsEffectObject(package.ClassOf(index)))
                found.Add(new EffectSystem(package.Alias, package.NameOf(index), EffectPackages.OuterPath(package, index), index));
        // A trail notify inside a data object is written in place in it; only the outermost are documents.
        return found.Where(item => !found.Any(other => other.ExportIndex == package.OuterOf(item.ExportIndex))).ToArray();
    }

    public static bool IsEffectObject(string type) => type.Contains("animnotify_trails", StringComparison.Ordinal);

    /// <summary>Reads an effect object that is not a particle system (see <see cref="EffectObjects"/>) into a document.</summary>
    /// <exception cref="InvalidDataException">The object's properties cannot be read.</exception>
    public EffectDocument ReadObject(EffectSystem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var package = _packages.Open(item.Package) ?? throw new InvalidDataException($"The game has no package named {item.Package}.");
        if (item.ExportIndex < 1 || item.ExportIndex > package.Catalog.Exports.Count || !IsEffectObject(package.ClassOf(item.ExportIndex)))
            throw new InvalidDataException($"{item.Name} is not an effect object of its package.");
        var loaded = _packages.Load(package, item.ExportIndex) ?? throw new InvalidDataException($"{item.Name}'s properties could not be read.");
        return new Builder(_packages, item, loaded).BuildObject();
    }

    /// <summary>Reads one system into a document.</summary>
    /// <exception cref="InvalidDataException">The system's own properties cannot be read.</exception>
    public EffectDocument Read(EffectSystem system)
    {
        ArgumentNullException.ThrowIfNull(system);
        var package = _packages.Open(system.Package) ?? throw new InvalidDataException($"The game has no package named {system.Package}.");
        if (system.ExportIndex < 1 || system.ExportIndex > package.Catalog.Exports.Count || package.ClassOf(system.ExportIndex) != "particlesystem")
            throw new InvalidDataException($"{system.Name} is not a particle system of its package.");
        var loaded = _packages.Load(package, system.ExportIndex) ?? throw new InvalidDataException($"{system.Name}'s properties could not be read.");
        return new Builder(_packages, system, loaded).Build();
    }

    public void Dispose() => _packages.Dispose();

    private static bool IsEmitter(string type) =>
        type.StartsWith("particle", StringComparison.Ordinal) && type.EndsWith("emitter", StringComparison.Ordinal) && !type.Contains("module", StringComparison.Ordinal);

    // The parts of a system that the document lays out itself, and so never writes inside a property.
    private static bool IsStructure(string type) =>
        type == "particlesystem" || type == "particlelodlevel" || type.Contains("particlemodule", StringComparison.Ordinal) || IsEmitter(type);

    private static string? AssetKind(EffectReference reference)
    {
        var type = reference.Class;
        if (type.Contains("distribution", StringComparison.Ordinal) || type == "particlelodlevel" || type.Contains("particlemodule", StringComparison.Ordinal) ||
            IsEmitter(type) || type is "package" or "class" || type.StartsWith("materialexpression", StringComparison.Ordinal)) return null;
        if (reference.Target is { } target && EffectPackages.InsideSystem(target.Package, target.Index)) return null;
        if (type.Contains("texture", StringComparison.Ordinal)) return "texture";
        if (type is "staticmesh" or "skeletalmesh") return "mesh";
        if (type.Contains("material", StringComparison.Ordinal) && !type.Contains("physical", StringComparison.Ordinal) &&
            !type.Contains("expression", StringComparison.Ordinal) && !type.Contains("function", StringComparison.Ordinal)) return "material";
        return "other";
    }

    private sealed record Use(EffectReference Reference, string Path);

    private sealed class UseList
    {
        public required EffectReference Reference { get; init; }
        public required string Kind { get; init; }
        public SortedSet<int> Levels { get; } = [];
        public List<string> From { get; } = [];
    }

    private sealed class AssetEntry
    {
        public required EffectReference Reference { get; init; }
        public required string Kind { get; init; }
        public SortedSet<int> Emitters { get; } = [];
        public SortedSet<string> Materials { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<JsonObject> Nodes { get; } = [];
    }

    private sealed class Builder(EffectPackages packages, EffectSystem system, EffectObject systemObject)
    {
        private readonly EffectDecodeCounts _counts = new();
        private readonly Dictionary<(string, int), string> _written = [];
        private readonly Dictionary<(string, int), List<Use>> _moduleUses = [];
        private readonly Dictionary<string, AssetEntry> _assets = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _notRead = [];
        private List<Use> _collector = [];
        private EffectPropertyReader? _reader;
        private EffectReadScope? _scope;

        private EffectPropertyReader Reader => _reader ??= new EffectPropertyReader(packages, _counts);

        private EffectReadScope Scope => _scope ??= new EffectReadScope
        {
            Expand = reference => reference.Class.Contains("distribution", StringComparison.Ordinal) ||
                                  (reference.Target is { } target && !IsStructure(reference.Class) &&
                                   (EffectPackages.InsideSystem(target.Package, target.Index) || Inside(target.Package, target.Index))),
            Reference = (reference, path, _) =>
            {
                if (AssetKind(reference) is not null) _collector.Add(new Use(reference, path));
            },
        };

        public EffectDocument Build()
        {
            _counts.Systems++;
            var emitters = new JsonArray();
            var references = systemObject.Find("emitters") is { } list ? ParticlePropertyStream.ReadObjectArray(systemObject.Bytes, list) : [];
            if (references is null)
            {
                _notRead.Add("The system's list of emitters could not be read.");
                references = [];
            }
            var properties = Reader.Properties(systemObject, systemObject.Properties, Scope, string.Empty, SystemStructure);
            var systemUses = Take();
            for (var index = 0; index < references.Count; index++)
                emitters.Add(Emitter(index, references[index]));
            foreach (var use in systemUses) Asset(use.Reference, -1);
            var assets = AssetList();

            var json = new JsonObject
            {
                ["format"] = Format,
                ["version"] = FormatVersion,
                ["what"] = "A particle system of the game: its own settings, every emitter, every detail level with its modules in order, and every property of every module and distribution, as the game stores them.",
                ["source"] = system.Name,
                ["note"] = Note,
                ["conventions"] = new JsonArray(Conventions.Select(line => (JsonNode?)line).ToArray()),
                ["system"] = new JsonObject
                {
                    ["package"] = system.Package,
                    ["object"] = system.Object,
                    ["outer"] = system.Outer,
                    ["class"] = systemObject.Class,
                    ["properties"] = properties,
                },
                ["emitters"] = emitters,
                ["assets"] = assets,
                ["completeness"] = Completeness(),
            };
            return new EffectDocument(system, json, Found(), _counts);
        }

        /// <summary>An object that is effect data but not a particle system (a trail notify): every property, with what it uses.</summary>
        public EffectDocument BuildObject()
        {
            var properties = Reader.Properties(systemObject, systemObject.Properties, Scope, string.Empty);
            foreach (var use in Take()) Asset(use.Reference, -1);
            var json = new JsonObject
            {
                ["format"] = ObjectFormat,
                ["version"] = FormatVersion,
                ["what"] = "Effect data of the game that is not a particle system (a weapon trail notify and the samples it was recorded with): every property as the game stores them, with the objects inside it written in place.",
                ["source"] = system.Name,
                ["note"] = Note,
                ["conventions"] = new JsonArray(Conventions.Select(line => (JsonNode?)line).ToArray()),
                ["object"] = new JsonObject
                {
                    ["package"] = system.Package,
                    ["object"] = system.Object,
                    ["outer"] = system.Outer,
                    ["class"] = systemObject.Class,
                    ["properties"] = properties,
                },
                ["assets"] = AssetList(),
                ["completeness"] = Completeness(),
            };
            return new EffectDocument(system, json, Found(), _counts);
        }

        private EffectAsset[] Found() => _assets.Values.Select(entry => new EffectAsset(entry.Kind,
            new ExportReference(entry.Reference.Package, entry.Reference.Object, entry.Reference.Class, 0), entry.Nodes.ToArray())).ToArray();

        private JsonObject Completeness() => new()
        {
            ["emitters"] = _counts.Emitters,
            ["lodLevels"] = _counts.LodLevels,
            ["modules"] = _counts.Modules,
            ["distributions"] = _counts.Distributions,
            ["properties"] = _counts.Properties,
            ["rawProperties"] = _counts.RawProperties,
            ["rawKinds"] = new JsonObject(_counts.RawKinds.Select(kind => KeyValuePair.Create(kind.Key, (JsonNode?)kind.Value))),
            ["unreadObjects"] = _counts.UnreadObjects,
            ["notRead"] = new JsonArray(_notRead.Select(line => (JsonNode?)line).ToArray()),
        };

        private JsonArray AssetList()
        {
            var assets = new JsonArray();
            // Materials first: reading one adds the textures it uses to the list.
            foreach (var entry in _assets.Values.Where(entry => entry.Kind == "material").ToArray())
                entry.Nodes.Add(Material(entry));
            foreach (var entry in _assets.Values.OrderBy(entry => KindOrder(entry.Kind)).ThenBy(entry => entry.Reference.Key, StringComparer.Ordinal))
            {
                var node = entry.Kind == "material" ? entry.Nodes[0] : Describe(entry.Reference, entry.Kind);
                if (entry.Kind != "material") entry.Nodes.Insert(0, node);
                if (entry.Emitters.Count > 0) node["emitters"] = EffectJson.Ints(entry.Emitters.Where(emitter => emitter >= 0));
                if (entry.Materials.Count > 0) node["materials"] = EffectJson.List(entry.Materials.Select(EffectJson.Text));
                assets.Add(node);
            }
            return assets;
        }

        // True for an object inside the object being written, or one beside it in the same group (a trail notify's data and its samples).
        private bool Inside(ExportPackage package, int index)
        {
            if (systemObject.Class == "particlesystem" || package.Alias != systemObject.Package.Alias) return false;
            var root = systemObject.Index;
            var top = package.OuterOf(root);
            var guard = 0;
            for (var outer = package.OuterOf(index); outer > 0 && guard < 32; outer = package.OuterOf(outer), guard++)
                if (outer == root || (top > 0 && outer == top)) return true;
            return false;
        }

        private static int KindOrder(string kind) => kind switch { "material" => 0, "texture" => 1, "mesh" => 2, _ => 3 };

        private List<Use> Take()
        {
            var taken = _collector;
            _collector = [];
            return taken;
        }

        private JsonNode Emitter(int index, int reference)
        {
            var path = $"emitters[{index}]";
            var node = new JsonObject { ["index"] = index };
            if (reference == 0 || packages.Describe(systemObject.Package, reference) is not { } described)
            {
                node["notRead"] = reference == 0 ? "The system's list holds no emitter at this place." : "The emitter's reference points outside the package's tables.";
                return node;
            }
            node["object"] = described.Object;
            node["class"] = described.Class;
            if (described.Target is not { } target || packages.Load(target.Package, target.Index) is not { } emitter)
            {
                node["notRead"] = "The emitter's properties could not be read.";
                _notRead.Add($"{path} ({described.Object}): its properties could not be read.");
                _counts.UnreadObjects++;
                return node;
            }
            _counts.Emitters++;
            node["name"] = emitter.Find("emittername") is { Type: "nameproperty", Size: 8 } name ? EffectPropertyReader.Name(emitter, name.ValueOffset) : null;
            node["properties"] = Reader.Properties(emitter, emitter.Properties, Scope, string.Empty, EmitterStructure);
            var uses = new Dictionary<string, UseList>(StringComparer.OrdinalIgnoreCase);
            AddUses(uses, Take(), -1, "properties");

            var levels = new JsonArray();
            var subUv = new List<(int Level, string Json, JsonObject Node)>();
            var levelReferences = emitter.Find("lodlevels") is { } list ? ParticlePropertyStream.ReadObjectArray(emitter.Bytes, list) : [];
            if (levelReferences is null)
            {
                _notRead.Add($"{path} ({described.Object}): its list of detail levels could not be read.");
                levelReferences = [];
            }
            for (var level = 0; level < levelReferences.Count; level++)
                levels.Add(Level(emitter, level, levelReferences[level], $"{path}.lodLevels[{level}]", uses, subUv));
            node["lodLevels"] = levels;
            node["uses"] = Uses(index, uses, subUv);
            return node;
        }

        private JsonNode Level(EffectObject emitter, int level, int reference, string path, Dictionary<string, UseList> uses,
            List<(int Level, string Json, JsonObject Node)> subUv)
        {
            var node = new JsonObject { ["level"] = level };
            if (reference == 0 || packages.Describe(emitter.Package, reference) is not { Target: { } target } described ||
                packages.Load(target.Package, target.Index) is not { } loaded)
            {
                node["notRead"] = reference == 0 ? "The emitter's list holds no detail level at this place." : "The detail level's properties could not be read.";
                _notRead.Add($"{path}: {node["notRead"]}");
                if (reference != 0) _counts.UnreadObjects++;
                return node;
            }
            _counts.LodLevels++;
            node["enabled"] = loaded.Find("benabled") is not { Type: "boolproperty" } enabled || loaded.Bytes[enabled.ValueOffset] != 0;
            node["object"] = described.Object;
            node["properties"] = Reader.Properties(loaded, loaded.Properties, Scope, string.Empty, LevelStructure);
            AddUses(uses, Take(), level, $"lodLevels[{level}].properties");
            EffectObject? required = null;
            var subUvModules = new List<string>();
            foreach (var (slot, key) in new[] { ("requiredmodule", "requiredModule"), ("spawnmodule", "spawnModule"), ("typedatamodule", "typeDataModule") })
            {
                var value = loaded.Find(slot) is { Type: "objectproperty", Size: 4 } property
                    ? BinaryPrimitives.ReadInt32LittleEndian(loaded.Bytes.AsSpan(property.ValueOffset)) : 0;
                node[key] = Module(loaded, value, $"{path}.{key}", level, $"lodLevels[{level}].{key}", uses, out var module);
                if (slot == "requiredmodule") required = module;
            }
            var modules = new JsonArray();
            var references = loaded.Find("modules") is { } list ? ParticlePropertyStream.ReadObjectArray(loaded.Bytes, list) : [];
            if (references is null)
            {
                _notRead.Add($"{path}: its list of modules could not be read.");
                references = [];
            }
            for (var index = 0; index < references.Count; index++)
            {
                modules.Add(Module(loaded, references[index], $"{path}.modules[{index}]", level, $"lodLevels[{level}].modules[{index}]", uses, out var module));
                if (module is not null && module.Class.Contains("subuv", StringComparison.Ordinal)) subUvModules.Add(module.Class);
            }
            node["modules"] = modules;

            if (required is not null)
            {
                var settings = required.Properties.Where(property => SubUvSettings.Contains(property.Name, StringComparer.OrdinalIgnoreCase)).ToArray();
                if (settings.Length > 0 || subUvModules.Count > 0)
                {
                    // Read apart from the document's own count: these settings are already written in the module.
                    var entry = new EffectPropertyReader(packages, new EffectDecodeCounts()).Properties(required, settings,
                        new EffectReadScope { Expand = _ => false }, string.Empty);
                    if (subUvModules.Count > 0) entry["modules"] = EffectJson.List(subUvModules.Select(EffectJson.Text));
                    subUv.Add((level, EffectJson.Serialize(entry), entry));
                }
            }
            return node;
        }

        private JsonNode? Module(EffectObject level, int reference, string path, int levelNumber, string from, Dictionary<string, UseList> uses,
            out EffectObject? module)
        {
            module = null;
            if (reference == 0) return null;
            if (packages.Describe(level.Package, reference) is not { } described)
            {
                _notRead.Add($"{path}: the module's reference points outside the package's tables.");
                return new JsonObject { ["notRead"] = "The module's reference points outside the package's tables." };
            }
            if (described.Target is { } target)
            {
                module = packages.Load(target.Package, target.Index);
                var key = (target.Package.Alias, target.Index);
                if (_written.TryGetValue(key, out var first))
                {
                    AddUses(uses, _moduleUses.GetValueOrDefault(key) ?? [], levelNumber, from);
                    return new JsonObject { ["object"] = described.Object, ["class"] = described.Class, ["sameAs"] = first };
                }
                _written[key] = path;
            }
            var before = _counts.UnreadObjects;
            var node = Reader.Object(described, Scope, string.Empty);
            if (_counts.UnreadObjects > before) _notRead.Add($"{path} ({described.Object}): {node["notRead"]}");
            else _counts.Modules++;
            var found = Take();
            if (described.Target is { } owner) _moduleUses[(owner.Package.Alias, owner.Index)] = found;
            AddUses(uses, found, levelNumber, from);
            return node;
        }

        private static void AddUses(Dictionary<string, UseList> uses, List<Use> found, int level, string from)
        {
            foreach (var use in found)
            {
                if (AssetKind(use.Reference) is not { } kind) continue;
                if (!uses.TryGetValue(use.Reference.Key, out var entry))
                    uses[use.Reference.Key] = entry = new UseList { Reference = use.Reference, Kind = kind };
                if (level >= 0) entry.Levels.Add(level);
                var where = use.Path.Length > 0 ? from + "." + use.Path : from;
                if (!entry.From.Contains(where)) entry.From.Add(where);
            }
        }

        private JsonObject Uses(int emitter, Dictionary<string, UseList> uses, List<(int Level, string Json, JsonObject Node)> subUv)
        {
            var node = new JsonObject();
            foreach (var (kind, key) in new[] { ("material", "materials"), ("mesh", "meshes"), ("texture", "textures"), ("other", "others") })
            {
                var list = new JsonArray();
                foreach (var use in uses.Values.Where(use => use.Kind == kind))
                {
                    var entry = Describe(use.Reference, null);
                    if (use.Levels.Count > 0) entry["lodLevels"] = EffectJson.Ints(use.Levels);
                    entry["from"] = EffectJson.List(use.From.Select(EffectJson.Text));
                    list.Add(entry);
                    Asset(use.Reference, emitter);
                }
                node[key] = list;
            }
            var settings = new JsonArray();
            foreach (var group in subUv.GroupBy(item => item.Json))
            {
                var entry = new JsonObject { ["lodLevels"] = EffectJson.Ints(group.Select(item => item.Level)) };
                foreach (var (key, value) in group.First().Node.ToArray())
                {
                    group.First().Node.Remove(key);
                    entry[key] = value;
                }
                settings.Add(entry);
            }
            node["subUv"] = settings;
            return node;
        }

        private AssetEntry? Asset(EffectReference reference, int emitter)
        {
            if (AssetKind(reference) is not { } kind) return null;
            if (!_assets.TryGetValue(reference.Key, out var entry))
                _assets[reference.Key] = entry = new AssetEntry { Reference = reference, Kind = kind };
            if (emitter >= 0) entry.Emitters.Add(emitter);
            return entry;
        }

        private static JsonObject Describe(EffectReference reference, string? kind)
        {
            var node = new JsonObject();
            if (kind is not null) node["kind"] = kind;
            node["package"] = reference.Package;
            node["object"] = reference.Object;
            node["class"] = reference.Class;
            if (reference.Outer.Length > 0) node["outer"] = reference.Outer;
            return node;
        }

        // A material with its parents up to the base material, the blend mode the chain stores, and its textures.
        private JsonObject Material(AssetEntry entry)
        {
            var node = Describe(entry.Reference, "material");
            var chain = new JsonArray();
            var textures = new JsonArray();
            var notes = new JsonArray();
            string? blend = null, blendFrom = null;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            EffectReference? current = entry.Reference;
            while (current is not null && seen.Add(current.Key) && seen.Count <= 16)
            {
                var material = current;
                EffectReference? parent = null;
                var own = true;
                var scope = new EffectReadScope
                {
                    Expand = _ => false,
                    Reference = (reference, path, parameter) =>
                    {
                        if (own && path == "parent") parent = reference;
                        if (AssetKind(reference) != "texture") return;
                        var texture = Describe(reference, null);
                        if (parameter is not null) texture.Insert(0, "parameter", parameter);
                        texture["setBy"] = material.Object;
                        textures.Add(texture);
                        if (Asset(reference, -1) is { } asset)
                        {
                            asset.Materials.Add(entry.Reference.Object);
                            asset.Nodes.Add(texture);
                        }
                    },
                };
                _counts.OtherObjects++;
                var level = Reader.Object(material, scope, string.Empty, MaterialStructure);
                own = false;
                chain.Add(level);
                if (level["notRead"] is { } unread) notes.Add($"{material.Object}: {unread.GetValue<string>()}");
                if (material.Target is { } target && packages.Load(target.Package, target.Index) is { } loaded)
                {
                    if (blend is null && loaded.Find("blendmode") is { Type: "byteproperty", Size: 8 } mode)
                    {
                        blend = EffectPropertyReader.Name(loaded, mode.ValueOffset);
                        blendFrom = material.Object;
                    }
                    // A cooked base material keeps its parameter nodes (names and defaults) but not the rest of its graph.
                    if (loaded.Find("expressions") is { } expressions && ParticlePropertyStream.ReadObjectArray(loaded.Bytes, expressions) is { } nodes)
                    {
                        var parameters = new JsonArray();
                        foreach (var reference in nodes.Where(reference => reference != 0).Distinct())
                        {
                            if (packages.Describe(loaded.Package, reference) is not { } expression) continue;
                            _counts.OtherObjects++;
                            parameters.Add(Reader.Object(expression, scope, string.Empty));
                        }
                        level["parameters"] = parameters;
                    }
                }
                current = parent;
            }
            if (blend is not null)
            {
                node["blendMode"] = blend;
                node["blendModeFrom"] = blendFrom;
            }
            else notes.Add("No material of the chain stores a blend mode; a base material that stores none has the engine's default.");
            node["chain"] = chain;
            node["textures"] = textures;
            if (notes.Count > 0) node["notRead"] = notes;
            return node;
        }
    }

    private static readonly string[] Conventions =
    [
        "Property names, class names and enum values are written as the game stores them, in lower case.",
        "A number with a decimal point is a float; a number without one is a whole number. A float that is not a number is the text NaN, Infinity or -Infinity.",
        "Lengths are Unreal units (1 unit is 1 cm) and times are seconds. x is forward, y is right, z is up. A rotator is pitch, yaw and roll in Unreal rotation units (65536 is a full turn).",
        "A reference is { package, object, class } with outer (the objects it is inside) when it has any; null is an empty reference.",
        "A property the game keeps at its class's default is not stored in the package, so it is not in this file.",
        "A value written as { raw, size, type } has a layout that is not known for certain: raw is its bytes in hexadecimal.",
        "A rawdistributionfloat or rawdistributionvector holds the table the game samples at run time and the distribution the table was made from, written in place with its own properties (constant, min and max, curve points with inval, outval, arrivetangent, leavetangent and interpmode...).",
        "A distribution of null means the cooked game kept only the table it samples (lookuptable): the curve or range it was baked from is not in the game's files, and the table is the value to rebuild from. Where a table is absent the distribution is a constant or the engine's default.",
        "lookuptable is two floats (the lowest and highest value) and then entries of lookuptablechunksize floats; the game reads the entry at (time - lookuptablestarttime) * lookuptabletimescale and blends towards the next. Where op is 1 an entry holds a low and a high value and a random value between them is used.",
        "A module written as { object, class, sameAs } is the very same object as the module at that place: detail levels and emitters share modules, and each is written once.",
        "A detail level's enabled is its benabled; where the package does not store it, the engine's default (on) is written.",
        "uses lists what an emitter takes from outside the system and where it is named; assets lists each of those once for the whole system. A material is written with its parents up to the base material (chain). A cooked base material keeps only its parameter nodes, listed as parameters; the rest of its node graph is not in the game's files.",
    ];
}
