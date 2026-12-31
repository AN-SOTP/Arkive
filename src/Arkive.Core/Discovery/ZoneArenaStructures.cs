using System.Collections.Concurrent;
using System.Numerics;
using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.Inspection;
using Arkive.Core.Meshes;

namespace Arkive.Core.Discovery;

public sealed partial class ZoneMapSceneBuilder
{
    // Each half of Valtan's outer platform is a skinned destruction actor. Its
    // bind pose fills the space between the permanent stone disc and the walls.
    // Never load the cinematic players, bosses, weapons or break animation here.
    private const string RingPackage = "cine_prob_09_s2_2012";
    private const string LeftRing = RingPackage + ".bg_floor_all_l01";
    private const string RightRing = RingPackage + ".bg_floor_all_r01";
    private readonly ConcurrentBag<Placement> _ring = [];

    private void ReadRingActor(string alias, AssetCatalog catalog, LogicalPackageStream logical,
        IReadOnlyDictionary<int, AssetCatalogEntry> byIndex, AssetCatalogEntry asset)
    {
        var key = alias.ToLowerInvariant() switch
        {
            "lv_lut_heartrb_ed_scene02a01" => LeftRing,
            "lv_lut_heartrb_ed_scene02a02" => RightRing,
            _ => null
        };
        if (key == null || !byIndex.TryGetValue(catalog.Exports[asset.ExportIndex - 1].OuterIndex, out var owner) ||
            !owner.ClassName.Equals("EFSkeletalMeshActor", StringComparison.OrdinalIgnoreCase) ||
            LevelProperties.Read(Bytes(logical, asset), catalog.Names, out _) is not { } p || p.Bool("hiddengame") ||
            !key.Equals(Reference(catalog, p.Object("skeletalmesh"), alias), StringComparison.OrdinalIgnoreCase) ||
            ActorTransform(catalog, logical, owner, false).Transform is not { } world) return;
        var overrides = p.Objects("materials").Select(i => MaterialSlot(catalog, i, alias)).ToArray();
        _ring.Add(new(key, overrides, ToViewer(ComponentTransform(p) * world), false)
        {
            LightingChannels = LightingChannels(p, catalog, 1)
        });
    }

    private async Task<Vector3?> AddRingAsync(IDictionary<string, DecodedMesh> meshes, CancellationToken token)
    {
        if (_ring.Count != 2 || _ring.FirstOrDefault(p => p.Mesh == LeftRing) is not { } left ||
            _ring.FirstOrDefault(p => p.Mesh == RightRing) is not { } right ||
            !(Vector3.DistanceSquared(left.World.Translation, right.World.Translation) < .01f) ||
            !packageFiles.TryGetValue(RingPackage, out var path)) return null;
        try
        {
            var catalog = new AssetCatalogReader(protectionProvider: protectionProvider).Read(path);
            using var stream = new LogicalPackageStream(catalog.Summary, protectionProvider);
            var sections = new List<(Placement Actor, DecodedMesh Mesh)>();
            foreach (var actor in new[] { left, right })
            {
                token.ThrowIfCancellationRequested();
                var matches = catalog.Assets.Where(a => a.ClassName.Equals("SkeletalMesh", StringComparison.OrdinalIgnoreCase)
                    && actor.Mesh.Equals(RingPackage + "." + a.ObjectName, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches is not [var asset] || asset.SerialSize is <= 0 or > 33554432) return null;
                var bytes = Bytes(stream, asset);
                var parser = new SkeletalMeshNativeLayoutParser();
                SkeletalMeshNativeLayoutEvidence? layout = null;
                foreach (var candidate in Ue3PropertyStreamProbe.FindCandidates(bytes, asset.SerialOffset, catalog.Names))
                {
                    var colours = candidate.Properties.Any(p => p.Name.Equals("bHasVertexColors", StringComparison.OrdinalIgnoreCase)
                        && p.ValuePreview.Equals("True", StringComparison.OrdinalIgnoreCase));
                    if (parser.TryParse(bytes, asset.SerialOffset, candidate.EndOffset, catalog.Names, colours, out layout, out _)
                        && layout is { AllRangesInBounds: true }) break;
                }
                if (layout is not { AllRangesInBounds: true, Lods: [var lod] } || lod.VertexCount > 500_000) return null;
                var decoded = new SkeletalMeshSemanticDecoder().Decode(bytes, layout)[0];
                if (decoded.TextureCoordinates.Length == 0 || decoded.ReverseWinding || lod.Sections.Count == 0) return null;
                var slots = layout.MaterialReferences.Select(i => MaterialSlot(catalog, i, RingPackage)).ToArray();
                var part = 0;
                foreach (var section in lod.Sections)
                {
                    if ((uint)section.MaterialIndex >= slots.Length) return null;
                    foreach (var chunk in SplitSection(decoded.Indices, section.FirstIndex, checked(section.TriangleCount * 3)))
                    {
                        var positions = System.Array.ConvertAll(chunk.Vertices, v => decoded.Positions[v]);
                        var normals = System.Array.ConvertAll(chunk.Vertices, v => decoded.Normals[v]);
                        var uv = System.Array.ConvertAll(chunk.Vertices, v => decoded.TextureCoordinates[0][v]);
                        sections.Add((actor with { Mesh = $"{actor.Mesh}#{part++}" }, new DecodedMesh(positions, normals, uv,
                            chunk.Indices, [new ZoneSceneSection(0, chunk.Indices.Length, section.MaterialIndex)], slots)
                        {
                            Tangents = System.Array.ConvertAll(chunk.Vertices, v => decoded.Tangents[v])
                        }));
                    }
                }
                if (part == 0) return null;
            }
            if (LoadMaterialPackages != null)
                await LoadMaterialPackages(sections.SelectMany(s => s.Mesh.Materials).OfType<string>().Distinct(), token)
                    .ConfigureAwait(false);
            // Publish only the complete pair. A partial ring would misrepresent the safe area.
            foreach (var (actor, mesh) in sections)
            {
                meshes[actor.Mesh] = mesh;
                _placements.Add(actor);
            }
            return (left.World.Translation + right.World.Translation) * .5f;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or
            UnauthorizedAccessException or ArgumentException or InvalidOperationException or IndexOutOfRangeException or OverflowException)
        {
            return null;
        }
    }

    // The map writer, native index buffer and collision sampler use 16-bit
    // indices. Remap whole triangles in order, including shared boundary vertices.
    internal static IEnumerable<(uint[] Vertices, ushort[] Indices)> SplitSection(uint[] source, int first, int count)
    {
        if (count < 0 || count % 3 != 0 || first < 0 || first > source.Length - count)
            throw new InvalidDataException("Invalid arena mesh section.");
        var remap = new Dictionary<uint, ushort>();
        var vertices = new List<uint>();
        var indices = new List<ushort>();
        for (var i = first; i < first + count; i += 3)
        {
            if (vertices.Count + 3 > VertexBudget)
            {
                yield return (vertices.ToArray(), indices.ToArray());
                vertices.Clear();
                indices.Clear();
                remap.Clear();
            }
            for (var j = i; j < i + 3; j++)
            {
                if (!remap.TryGetValue(source[j], out var local))
                {
                    remap.Add(source[j], local = checked((ushort)vertices.Count));
                    vertices.Add(source[j]);
                }
                indices.Add(local);
            }
        }
        if (indices.Count != 0) yield return (vertices.ToArray(), indices.ToArray());
    }
}
