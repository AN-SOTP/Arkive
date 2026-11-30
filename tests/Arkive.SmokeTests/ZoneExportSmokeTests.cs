using System.Numerics;
using Arkive.Core.Extraction;
using Arkive.Core.Textures;

namespace Arkive.SmokeTests;

/// <summary>Exports of a map: its layout, terrain and lighting.</summary>
internal static class ZoneExportSmokeTests
{
    internal static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("writes terrain heights as 16-bit and layer weights as 8-bit greyscale pictures that read back unchanged", TestGrayPng),
        new("reads terrain heights from a height picture and places the corners in metres with Y up", TestTerrain),
        new("turns a game placement into the scene's space and back without losing it", TestPlacementRoundTrip),
        new("fills a light's missing numbers with the engine's defaults and says which", TestLightDefaults),
    ];

    private static void TestGrayPng()
    {
        ushort[] heights = [0, 1, 32768, 65535, 12345, 54321];
        var read16 = GrayPng.Decode(GrayPng.Encode16(3, 2, heights));
        Assert(read16.Width == 3 && read16.Height == 2 && read16.Bits == 16 && read16.Pixels.SequenceEqual(heights),
            "16-bit heights did not read back as written");
        byte[] weights = [0, 255, 128, 7];
        var read8 = GrayPng.Decode(GrayPng.Encode8(2, 2, weights));
        Assert(read8.Bits == 8 && read8.Pixels.Select(value => (byte)value).SequenceEqual(weights), "8-bit weights did not read back as written");
        var refused = false;
        try { GrayPng.Encode8(2, 2, [1, 2, 3]); }
        catch (ArgumentException) { refused = true; }
        Assert(refused, "a picture whose size does not match its pixels was written");
    }

    private static void TestTerrain()
    {
        // A square of 2x2 quads at the landscape's corner, its heights in a 3x3 picture (red x 256 + green).
        var pixels = new byte[3 * 3 * 4];
        void Height(int x, int y, int value)
        {
            pixels[(y * 3 + x) * 4] = (byte)(value >> 8);
            pixels[(y * 3 + x) * 4 + 1] = (byte)value;
        }
        for (var y = 0; y < 3; y++)
            for (var x = 0; x < 3; x++) Height(x, y, ZoneTerrain.ZeroHeight);
        Height(1, 0, ZoneTerrain.ZeroHeight + 128);
        Height(2, 2, ZoneTerrain.ZeroHeight - 256);
        var source = new ZoneLandscapeTile("level", "square", "landscape", Matrix4x4.CreateScale(100, 100, 100), 0, 0, 2, 2,
            new Vector4(1f / 3, 1f / 3, 0, 0), new Vector4(1f / 3, 1f / 3, 0, 0), 1, null, [], []);
        var heights = ZoneTerrain.Heights(source, new RgbaImage(3, 3, pixels));
        Assert(heights[1] == ZoneTerrain.ZeroHeight + 128 && heights[8] == ZoneTerrain.ZeroHeight - 256 && heights[0] == ZoneTerrain.ZeroHeight,
            "heights were not read from the picture's red and green: " + string.Join(',', heights));

        var tile = new ZoneTerrainTile(source, heights, [("rock", Enumerable.Repeat((byte)255, 9).ToArray())]);
        var positions = ZoneTerrain.Positions(tile);
        // Landscape unit 1 scaled by 100 is one metre; one height unit (128 steps) is one metre up.
        Assert(Close(positions[1], new Vector3(1, 1, 0)) && Close(positions[8], new Vector3(2, -2, 2)) && Close(positions[3], new Vector3(0, 0, 1)),
            "terrain corners are not in metres with Y up: " + string.Join(' ', positions));
        var indices = ZoneTerrain.Indices(2);
        Assert(indices.Length == 24 && indices.Max() == 8, "two quads a side do not make eight triangles");
        Assert(ZoneTerrain.Normals(positions, indices).All(normal => Math.Abs(normal.Length() - 1) < 1e-4f), "terrain normals are not of unit length");

        var neighbour = new ZoneTerrainTile(source with { Component = "next", SectionBaseX = 2 }, heights, [("sand", new byte[9])]);
        var grid = ZoneTerrain.Merge([tile, neighbour]);
        Assert(grid.Width == 5 && grid.Height == 3 && grid.Coverage.All(value => value == 255), "two squares side by side do not share their edge");
        Assert(grid.Layers.Select(layer => layer.Layer).SequenceEqual(["rock", "sand"]) && grid.Layers[0].Weights[0] == 255 && grid.Layers[0].Weights[4] == 0,
            "each ground layer was not laid where its square is");
    }

    private static void TestPlacementRoundTrip()
    {
        var placement = Matrix4x4.CreateScale(2, 3, 4) * Matrix4x4.CreateFromYawPitchRoll(0.3f, -0.7f, 1.1f) * Matrix4x4.CreateTranslation(1200, -340, 560);
        var scene = ZoneMapSceneBuilder.ToViewer(placement);
        // A point of a mesh, in the game's units, placed by the game; and the same point in the scene's space placed by the scene.
        var point = new Vector3(10, 20, 30);
        var game = Vector3.Transform(point, placement);
        var placed = Vector3.Transform(new Vector3(point.X * 0.01f, point.Z * 0.01f, point.Y * 0.01f), scene);
        Assert(Close(placed, new Vector3(game.X * 0.01f, game.Z * 0.01f, game.Y * 0.01f)), "a placed point is not where the game puts it");

        // The 16 numbers written are column by column, so glTF reads back the same matrix.
        var written = GltfBuilder.Matrix(scene).Select(value => value!.GetValue<float>()).ToArray();
        var back = new Matrix4x4(written[0], written[1], written[2], written[3], written[4], written[5], written[6], written[7],
            written[8], written[9], written[10], written[11], written[12], written[13], written[14], written[15]);
        Assert(back == scene && Math.Abs(written[12] - 12f) < 1e-4f && Math.Abs(written[13] - 5.6f) < 1e-4f && Math.Abs(written[14] + 3.4f) < 1e-4f,
            "a placement's numbers do not read back as written: " + string.Join(',', written));
    }

    private static void TestLightDefaults()
    {
        var spot = ZoneExporter.ResolveLight("spotlightcomponent", new JsonObject
        {
            ["brightness"] = 4.5f,
            ["lightcolor"] = new JsonObject { ["r"] = 255, ["g"] = 128, ["b"] = 0, ["a"] = 255 },
            ["outerconeangle"] = 30,
        });
        Assert(spot["type"]!.GetValue<string>() == "spot" && spot["brightness"]!.GetValue<float>() == 4.5f &&
               Math.Abs(spot["colour"]![1]!.GetValue<float>() - 128 / 255f) < 1e-5f && spot["outerConeDegrees"]!.GetValue<float>() == 30,
            "a spot light's own numbers were not kept");
        var filled = spot["filledInFromEngineDefaults"]!.AsArray().Select(value => value!.GetValue<string>()).ToArray();
        Assert(filled.Contains("radius") && filled.Contains("innerconeangle") && !filled.Contains("brightness") && spot["radiusUnreal"]!.GetValue<float>() == 1024,
            "the defaults filled in are not listed: " + string.Join(',', filled));
        var sun = ZoneExporter.ResolveLight("directionallightcomponent", new JsonObject { ["benabled"] = false });
        Assert(sun["type"]!.GetValue<string>() == "directional" && !sun["enabled"]!.GetValue<bool>() && sun["radiusUnreal"] is null,
            "a sun was given a radius or its switch was lost");
    }

    private static bool Close(Vector3 a, Vector3 b) => Vector3.Distance(a, b) < 1e-3f;
}
