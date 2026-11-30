using System.Numerics;
using System.Text.RegularExpressions;
using Arkive.Core.Discovery;
using Arkive.Core.Inspection;
using Arkive.Core.StaticMeshes;

namespace Arkive.Core.Extraction;

/// <summary>
/// A static mesh at its most detailed level, in the exported scene's space (metres, Y up): its vertices, and for
/// each section its triangles and the material the mesh itself names.
/// </summary>
public sealed record ZoneMesh(string Key, Vector3[] Positions, Vector3[] Normals, Vector2[] Uvs, Vector2[]? LightmapUvs, int[] Indices,
    IReadOnlyList<ZoneMeshSection> Sections, int LevelsOfDetail);

/// <summary>A run of a mesh's triangles drawn with one material.</summary>
public sealed record ZoneMeshSection(int FirstIndex, int IndexCount, string? Material);

/// <summary>
/// A material's settings gathered down its chain of parents (the closest one that sets a value wins): the textures,
/// colours and numbers it names, and the chain itself.
/// </summary>
public sealed record ZoneMaterial(string Key, IReadOnlyDictionary<string, ExportReference> Textures, IReadOnlyDictionary<string, Vector4> Vectors,
    IReadOnlyDictionary<string, float> Scalars, IReadOnlyList<string> Chain)
{
    /// <summary>The texture that gives the surface its colour, if the material names one Arkive recognises.</summary>
    public ExportReference? BaseColour => Pick(ZoneAssets.DiffuseParameter, ZoneAssets.NotColour) ??
                                         Textures.Where(pair => !ZoneAssets.NotColour.IsMatch(pair.Key) && ZoneAssets.DiffuseTexture.IsMatch(pair.Value.Object))
                                             .Select(pair => pair.Value).FirstOrDefault();

    public ExportReference? Normal => Pick(ZoneAssets.NormalParameter, null);

    public ExportReference? Emissive => Pick(ZoneAssets.GlowParameter, null);

    /// <summary>The colour the base texture is multiplied by, with its brightness.</summary>
    public Vector3 Tint
    {
        get
        {
            var colour = Vectors.FirstOrDefault(pair => ZoneAssets.DiffuseColour.IsMatch(pair.Key)).Value;
            var tint = colour == default ? Vector3.One : new Vector3(colour.X, colour.Y, colour.Z);
            var brightness = Scalars.FirstOrDefault(pair => ZoneAssets.DiffuseBrightness.IsMatch(pair.Key)).Value;
            return tint * (brightness > 0 ? brightness : 1);
        }
    }

    /// <summary>Holes cut by the texture's alpha (foliage, hair, fences): by the names in the chain.</summary>
    public bool CutOut => ZoneAssets.CutOutName.IsMatch(Key) || Chain.Any(ZoneAssets.CutOutName.IsMatch);

    /// <summary>Blended over what is behind it (glows, water, fog sheets): by the material's name.</summary>
    public bool Blended => ZoneAssets.BlendedName.IsMatch(Key[(Key.IndexOf('.') + 1)..]);

    private ExportReference? Pick(Regex parameter, Regex? not) =>
        Textures.Where(pair => parameter.IsMatch(pair.Key) && not?.IsMatch(pair.Key) != true).Select(pair => pair.Value).FirstOrDefault();
}

/// <summary>Reads the meshes and materials a map's placements name, with Arkive's own readers.</summary>
public static class ZoneAssets
{
    // The names Arkive's 3D map goes by to tell a material's colour, normal and glow textures apart.
    internal static readonly Regex DiffuseParameter = new("(diffuse|basecolou?r|base_colou?r|albedo)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    internal static readonly Regex DiffuseTexture = new(@"_(d|da|diff|diffuse)(_|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    internal static readonly Regex NotColour = new("(normal|mask|spec|rough|metal|emiss|height|weight|_n$|noise|flow|overlay|detail|reflection|panning|cube)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    internal static readonly Regex DiffuseColour = new("^(diffuse_?colou?r|basecolou?r|base_colou?r|colou?r|tint|diffuse_tint)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    internal static readonly Regex DiffuseBrightness = new("^(diffuse_?brightness|brightness|base_?brightness)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    internal static readonly Regex GlowParameter = new("^texture_emissive$|^emissive(_texture|_tex|map)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    internal static readonly Regex NormalParameter = new("^(texture_normal|normal|normal_?map|normal_texture)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    internal static readonly Regex CutOutName = new("grass|leaf|leaves|tree|bush|plant|flower|foliage|ivy|vine|fern|weed|hair|chain|fence|net_|_net|masked", RegexOptions.Compiled);
    internal static readonly Regex BlendedName = new("(_tr|_ad|_add|_trans)(_\\d+)*$|_tr_|_ad_", RegexOptions.Compiled);
    private static readonly Regex SkyName = new("sky|cloud|planet|moon|_matte|matte_|backdrop|horizon|skybox", RegexOptions.Compiled);
    private static readonly Regex SkyPackage = new("^(lv_matte|lv_dynamicsky|lv_sky)", RegexOptions.Compiled);
    private static readonly Regex EffectPackage = new("^(b?fx_|efmaster|fx$)", RegexOptions.Compiled);
    private static readonly Regex EffectMesh = new("water|fog|mist|glow|light|shaft|beam|hemisphere|aura|smoke|flare|ray_|_ray", RegexOptions.Compiled);

    /// <summary>
    /// What a placed mesh is to the picture: "cutscene" for a cinematic set, "sky" for skies and painted backdrops,
    /// "effect" for glows, water and fog sheets, "solid" for everything else. Told by names, as Arkive's 3D map does.
    /// </summary>
    public static string Layer(string mesh, IEnumerable<string?> materials, bool cutscene)
    {
        if (cutscene) return "cutscene";
        var used = materials.OfType<string>().ToArray();
        if (SkyName.IsMatch(Name(mesh)) || SkyPackage.IsMatch(Package(mesh)) || used.Any(material => SkyName.IsMatch(Name(material)))) return "sky";
        if (EffectPackage.IsMatch(Package(mesh)) || EffectMesh.IsMatch(Name(mesh)) ||
            used.Any(material => EffectPackage.IsMatch(Package(material)) || BlendedName.IsMatch(Name(material)))) return "effect";
        return "solid";

        static string Package(string key) => key[..Math.Max(0, key.IndexOf('.'))];
        static string Name(string key) => key[(key.IndexOf('.') + 1)..];
    }

    /// <summary>
    /// Reads static meshes of one package at their most detailed level. A mesh that cannot be read is left out of the
    /// result and named in <paramref name="unread"/> with the reason.
    /// </summary>
    public static IReadOnlyDictionary<string, ZoneMesh> ReadMeshes(ExportGame game, string packageAlias, IEnumerable<string> keys,
        IDictionary<string, string> unread, CancellationToken cancellationToken = default)
    {
        var meshes = new Dictionary<string, ZoneMesh>(StringComparer.OrdinalIgnoreCase);
        var wanted = keys.ToArray();
        ExportPackage? package;
        try
        {
            package = game.OpenPackage(packageAlias);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException)
        {
            foreach (var key in wanted) unread[key] = $"The package {packageAlias} could not be read: {exception.Message}";
            return meshes;
        }
        if (package is null)
        {
            foreach (var key in wanted) unread[key] = $"The game has no package {packageAlias}.";
            return meshes;
        }
        using (package)
        {
            var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var export in package.ExportsOfClass("staticmesh")) byName.TryAdd(package.NameOf(export), export);
            var parser = new StaticMeshNativeLayoutParser();
            foreach (var key in wanted)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!byName.TryGetValue(key[(key.IndexOf('.') + 1)..], out var export))
                {
                    unread[key] = "The package has no static mesh of that name.";
                    continue;
                }
                try
                {
                    var bytes = package.Read(export);
                    var offset = package.Catalog.Exports[export - 1].SerialOffset;
                    ZoneMesh? mesh = null;
                    foreach (var candidate in Ue3PropertyStreamProbe.FindCandidates(bytes, offset, package.Catalog.Names))
                    {
                        if (!parser.TryParse(bytes, offset, candidate.EndOffset, out var layout, out _) || layout is null || layout.Lods.Count == 0) continue;
                        var lod = layout.Lods[0];
                        var decoded = new StaticMeshSemanticDecoder().DecodeOne(bytes, lod);
                        mesh = new ZoneMesh(key.ToLowerInvariant(), decoded.Positions, decoded.Normals,
                            decoded.TextureCoordinates.Length > 0 ? decoded.TextureCoordinates[0] : new Vector2[decoded.Positions.Length],
                            decoded.TextureCoordinates.Length > 1 ? decoded.TextureCoordinates[1] : null,
                            System.Array.ConvertAll(decoded.Indices, index => (int)index),
                            lod.Sections.Select(section => new ZoneMeshSection(section.FirstIndex, section.TriangleCount * 3,
                                package.Reference(section.MaterialReference)?.Key)).ToArray(),
                            layout.Lods.Count);
                        break;
                    }
                    if (mesh is null) unread[key] = "The mesh's layout was not recognised.";
                    else meshes[key] = mesh;
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException or ArgumentException or
                                                      InvalidOperationException or IndexOutOfRangeException)
                {
                    unread[key] = $"The mesh could not be read: {exception.Message}";
                }
            }
        }
        return meshes;
    }

    /// <summary>
    /// Reads a material and its parents: every texture, colour and number parameter the chain sets. Null when the
    /// game has no such material instance (a plain material has no parameters to read).
    /// </summary>
    public static ZoneMaterial? ReadMaterial(ExportGame game, string key)
    {
        var textures = new Dictionary<string, ExportReference>(StringComparer.OrdinalIgnoreCase);
        var vectors = new Dictionary<string, Vector4>(StringComparer.OrdinalIgnoreCase);
        var scalars = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        var chain = new List<string>();
        var current = new ExportReference(key[..key.IndexOf('.')], key[(key.IndexOf('.') + 1)..], string.Empty, 0);
        for (var depth = 0; depth < 8; depth++)
        {
            ExportPackage? package;
            try
            {
                package = game.OpenPackage(current.Package);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException)
            {
                break;
            }
            if (package is null) break;
            using (package)
            {
                var export = 0;
                for (var index = 1; index <= package.Catalog.Exports.Count && export == 0; index++)
                    if (package.NameOf(index).Equals(current.Object, StringComparison.OrdinalIgnoreCase) &&
                        package.ClassOf(index).Contains("material", StringComparison.Ordinal)) export = index;
                if (export == 0) break;
                chain.Add($"{package.ClassOf(export)}'{current.Package}.{package.NameOf(export)}'");
                if (!package.ClassOf(export).Contains("materialinstance", StringComparison.Ordinal)) break;
                var names = package.Catalog.Names;
                if (LevelProperties.Read(package.Read(export), names, out _) is not { } properties) break;
                foreach (var parameter in properties.Structs("textureparametervalues", names))
                    if (parameter.Text("parametername") is { } name && package.Reference(parameter.Object("parametervalue")) is { } texture)
                        textures.TryAdd(name, texture);
                foreach (var parameter in properties.Structs("vectorparametervalues", names))
                    if (parameter.Text("parametername") is { } name && parameter.Vector4("parametervalue") is { } vector)
                        vectors.TryAdd(name, vector);
                foreach (var parameter in properties.Structs("scalarparametervalues", names))
                    if (parameter.Text("parametername") is { } name && parameter.Float("parametervalue") is { } scalar)
                        scalars.TryAdd(name, scalar);
                if (package.Reference(properties.Object("parent")) is not { } parent) break;
                current = parent;
            }
        }
        return chain.Count == 0 ? null : new ZoneMaterial(key.ToLowerInvariant(), textures, vectors, scalars, chain);
    }
}
