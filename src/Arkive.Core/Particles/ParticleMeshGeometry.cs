using System.Numerics;
using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.Inspection;
using Arkive.Core.StaticMeshes;

namespace Arkive.Core.Particles;

/// <summary>First render LOD of a cooked StaticMesh particle. Uses the same
/// package data and section order as the emission surface and material slots.</summary>
public sealed class ParticleMeshGeometry
{
    internal const int MaxBytes = 32 * 1024 * 1024;
    private readonly DecodedStaticMeshLod _lod;

    public Vector3[] Positions => _lod.Positions;
    public Vector3[] Normals => _lod.Normals;
    public Vector4[] Tangents => _lod.Tangents;
    public Vector2[][] TexCoords => _lod.TextureCoordinates;
    public byte[]? Colours => _lod.Colours;
    public ushort[] Indices => _lod.Indices;
    public IReadOnlyList<StaticMeshSectionEvidence> Sections => _lod.Evidence.Sections;

    internal ParticleMeshGeometry(DecodedStaticMeshLod lod)
    {
        _lod = lod;
        // Mapping the engine's XYZ to the viewer's XZY is a reflection.
        // The shader derives its bitangent as cross(N, T) * tangent.w.
        for (int i = 0; i < Tangents.Length; i++) Tangents[i].W = -Tangents[i].W;
    }

    public static ParticleMeshGeometry? Read(AssetCatalog catalog, AssetCatalogEntry entry,
        IChunkProtectionProvider provider)
    {
        if (!entry.ClassName.Equals("StaticMesh", StringComparison.OrdinalIgnoreCase) ||
            entry.SerialSize is <= 0 or > MaxBytes || entry.SerialOffset < 0) return null;
        using var logical = new LogicalPackageStream(catalog.Summary, provider);
        if (entry.SerialOffset > logical.Length - entry.SerialSize) return null;
        var bytes = ParticleEffects.Read(logical, entry);
        if (FirstLod(catalog, entry, bytes) is not { VertexCount: > 0 and <= 65536,
                TextureCoordinateCount: > 0, Sections.Count: > 0 and <= 64 } lod ||
            lod.Sections.Any(s => s.TriangleCount is <= 0 or > 40000)) return null;
        return new ParticleMeshGeometry(new StaticMeshSemanticDecoder().DecodeOne(bytes, lod));
    }

    internal static StaticMeshLodEvidence? FirstLod(AssetCatalog catalog, AssetCatalogEntry entry, byte[] bytes)
    {
        var parser = new StaticMeshNativeLayoutParser();
        foreach (var candidate in Ue3PropertyStreamProbe.FindCandidates(bytes, entry.SerialOffset, catalog.Names))
            if (parser.TryParse(bytes, entry.SerialOffset, candidate.EndOffset, out var layout, out _) &&
                layout?.Lods.FirstOrDefault() is { } lod) return lod;
        return null;
    }

    public byte[] ToGlb() => ArkiveStaticMeshGlbWriter.BuildParticle(_lod);
}
