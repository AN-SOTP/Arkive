using System.Numerics;
using Arkive.Core.Textures;

namespace Arkive.Core.Extraction;

/// <summary>One square of terrain with its heights and layer weights read: one value for each corner of its quads.</summary>
public sealed record ZoneTerrainTile(ZoneLandscapeTile Source, ushort[] Heights, IReadOnlyList<(string Layer, byte[] Weights)> Layers)
{
    /// <summary>Corners along one side.</summary>
    public int Size => Source.Quads + 1;
}

/// <summary>
/// Every square of one landscape laid on one grid: heights as the game stores them (65,536 steps, 32,768 at the
/// landscape's own zero), which cells a square covers, and each ground layer's weights.
/// </summary>
public sealed record ZoneTerrainGrid(int Width, int Height, int OriginX, int OriginY, ushort[] Heights, byte[] Coverage,
    IReadOnlyList<(string Layer, byte[] Weights)> Layers);

/// <summary>
/// Terrain as the game stores it: each square's heights in a small picture (red x 256 + green), its ground layers'
/// weights in the channels of other pictures, both laid on the square's quads from its place in the landscape.
/// </summary>
public static class ZoneTerrain
{
    /// <summary>The game's height value that means "level with the landscape actor".</summary>
    public const int ZeroHeight = 32768;

    /// <summary>Height steps in one of the landscape's own units, before the actor's scale.</summary>
    public const float StepsPerUnit = 128f;

    /// <summary>A square's heights from its height picture, row by row.</summary>
    public static ushort[] Heights(ZoneLandscapeTile tile, RgbaImage picture)
    {
        var size = tile.Quads + 1;
        var bias = tile.HeightScaleBias;
        var width = (int)Math.Round(1 / bias.X);
        var offsetX = (int)Math.Round(bias.Z * width);
        var offsetY = (int)Math.Round(bias.W * (1 / bias.Y));
        var heights = new ushort[size * size];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                // Each subsection keeps its own edge row, so the pixel of a shared edge corner is in the next one.
                var px = Math.Clamp(offsetX + Shift(tile, x) + x, 0, picture.Width - 1);
                var py = Math.Clamp(offsetY + Shift(tile, y) + y, 0, picture.Height - 1);
                var pixel = (py * picture.Width + px) * 4;
                heights[y * size + x] = (ushort)(picture.Pixels[pixel] << 8 | picture.Pixels[pixel + 1]);
            }
        return heights;
    }

    /// <summary>A square's weights for one ground layer, from one channel (0 red to 3 alpha) of a weight picture.</summary>
    public static byte[] Weights(ZoneLandscapeTile tile, RgbaImage picture, int channel)
    {
        var size = tile.Quads + 1;
        var bias = tile.WeightScaleBias;
        var offsetX = (int)Math.Round(bias.Z * picture.Width - 0.5);
        var offsetY = (int)Math.Round(bias.W * picture.Height - 0.5);
        var weights = new byte[size * size];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                var px = Math.Clamp(offsetX + x + Shift(tile, x), 0, picture.Width - 1);
                var py = Math.Clamp(offsetY + y + Shift(tile, y), 0, picture.Height - 1);
                weights[y * size + x] = picture.Pixels[(py * picture.Width + px) * 4 + channel];
            }
        return weights;
    }

    /// <summary>A corner's place in the engine's world (centimetres, Z up): its place in the landscape, then the landscape actor's.</summary>
    public static Vector3 UnrealPosition(ZoneLandscapeTile tile, int x, int y, ushort height) =>
        Vector3.Transform(new Vector3(tile.SectionBaseX + x, tile.SectionBaseY + y, (height - ZeroHeight) / StepsPerUnit), tile.Unreal);

    /// <summary>A square's corners in the exported scene's space (metres, Y up).</summary>
    public static Vector3[] Positions(ZoneTerrainTile tile)
    {
        var size = tile.Size;
        var positions = new Vector3[size * size];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                var unreal = UnrealPosition(tile.Source, x, y, tile.Heights[y * size + x]);
                positions[y * size + x] = new Vector3(unreal.X * 0.01f, unreal.Z * 0.01f, unreal.Y * 0.01f);
            }
        return positions;
    }

    /// <summary>Two triangles for each quad of a square.</summary>
    public static int[] Indices(int quads)
    {
        var size = quads + 1;
        var indices = new int[quads * quads * 6];
        var next = 0;
        for (var y = 0; y < quads; y++)
            for (var x = 0; x < quads; x++)
            {
                var corner = y * size + x;
                indices[next++] = corner;
                indices[next++] = corner + size;
                indices[next++] = corner + 1;
                indices[next++] = corner + 1;
                indices[next++] = corner + size;
                indices[next++] = corner + size + 1;
            }
        return indices;
    }

    /// <summary>Each corner's normal: the average of the triangles around it, by their size.</summary>
    public static Vector3[] Normals(Vector3[] positions, int[] indices)
    {
        var normals = new Vector3[positions.Length];
        for (var index = 0; index < indices.Length; index += 3)
        {
            var a = positions[indices[index]];
            var face = Vector3.Cross(positions[indices[index + 1]] - a, positions[indices[index + 2]] - a);
            normals[indices[index]] += face;
            normals[indices[index + 1]] += face;
            normals[indices[index + 2]] += face;
        }
        for (var index = 0; index < normals.Length; index++)
            normals[index] = normals[index].LengthSquared() > 1e-20f ? Vector3.Normalize(normals[index]) : Vector3.UnitY;
        return normals;
    }

    /// <summary>
    /// Lays the squares of one landscape on one grid of corners. Cells no square covers keep the zero height and are
    /// marked uncovered.
    /// </summary>
    public static ZoneTerrainGrid Merge(IReadOnlyList<ZoneTerrainTile> tiles)
    {
        if (tiles.Count == 0) throw new ArgumentException("There are no terrain squares to lay out.", nameof(tiles));
        var originX = tiles.Min(tile => tile.Source.SectionBaseX);
        var originY = tiles.Min(tile => tile.Source.SectionBaseY);
        var width = tiles.Max(tile => tile.Source.SectionBaseX + tile.Source.Quads) - originX + 1;
        var height = tiles.Max(tile => tile.Source.SectionBaseY + tile.Source.Quads) - originY + 1;
        var heights = new ushort[width * height];
        Array.Fill(heights, (ushort)ZeroHeight);
        var coverage = new byte[width * height];
        var layers = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var tile in tiles)
        {
            var size = tile.Size;
            for (var y = 0; y < size; y++)
                for (var x = 0; x < size; x++)
                {
                    var cell = (tile.Source.SectionBaseY - originY + y) * width + tile.Source.SectionBaseX - originX + x;
                    heights[cell] = tile.Heights[y * size + x];
                    coverage[cell] = 255;
                }
            foreach (var (layer, weights) in tile.Layers)
            {
                if (!layers.TryGetValue(layer, out var merged))
                {
                    layers[layer] = merged = new byte[width * height];
                    order.Add(layer);
                }
                for (var y = 0; y < size; y++)
                    for (var x = 0; x < size; x++)
                        merged[(tile.Source.SectionBaseY - originY + y) * width + tile.Source.SectionBaseX - originX + x] = weights[y * size + x];
            }
        }
        return new ZoneTerrainGrid(width, height, originX, originY, heights, coverage, order.Select(layer => (layer, layers[layer])).ToArray());
    }

    private static int Shift(ZoneLandscapeTile tile, int corner) =>
        Math.Min(corner / Math.Max(1, tile.SubsectionQuads), Math.Max(0, tile.Quads / Math.Max(1, tile.SubsectionQuads) - 1));
}
