using System.Text.Json.Nodes;
using Arkive.Core.External;

namespace Arkive.Core.Extraction;

/// <summary>
/// Writes an environment cube map as its six faces: <c>textures/&lt;package&gt;/&lt;object&gt;/face0.png</c> to
/// <c>face5.png</c> with a <c>cubemap.json</c> naming each face. Arkive's own reader has no cube map path, so the
/// external tool exports them, as the model viewer's environments already do.
/// </summary>
public static class ZoneCubemaps
{
    // The tool writes the faces in the engine's order: +X, -X, +Y, -Y, +Z, -Z (Z up).
    private static readonly string[] UnrealFaces = ["+X", "-X", "+Y", "-Y", "+Z (up)", "-Z (down)"];

    // The same faces in glTF's space, where the game's Y is Z and its Z is Y.
    private static readonly string[] SceneFaces = ["+X", "-X", "+Z", "-Z", "+Y (up)", "-Y (down)"];

    /// <summary>The folder a cube map's faces go in.</summary>
    public static string RelativeFolder(ExportReference cubemap) =>
        $"textures/{ExportManifest.SafeName(cubemap.Package.ToLowerInvariant())}/{ExportManifest.SafeName(cubemap.Object.ToLowerInvariant())}";

    /// <summary>Writes a cube map's faces unless they are already there, and returns their folder, or null when it could not be done.</summary>
    public static async Task<string?> WriteAsync(ExportGame game, ExportManifest manifest, ExportReference cubemap, CancellationToken cancellationToken = default)
    {
        var folder = RelativeFolder(cubemap);
        var unit = "cubemap:" + cubemap.Key;
        if (game.PackageFile(cubemap.Package) is not { } package)
        {
            manifest.Skip(cubemap.Key, "The game has no such cube map package.");
            return null;
        }
        var info = new FileInfo(package);
        var inputs = $"{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        if (manifest.UnitDone(unit, inputs)) return folder;
        if (game.Tool is null)
        {
            manifest.Skip(cubemap.Key, "A cube map is exported by the external tool (UModel), which was not found beside Arkive.");
            return null;
        }
        var target = manifest.PathOf(folder);
        var work = manifest.PathOf($"{folder}.work");
        try
        {
            if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
            var files = await game.Tool.ExportNamedObjectAsync(package, cubemap.Object, work, cancellationToken).ConfigureAwait(false);
            var faces = Enumerable.Range(0, 6)
                .Select(face => files.FirstOrDefault(file => Path.GetFileNameWithoutExtension(file).Equals($"cubemapface{face}", StringComparison.OrdinalIgnoreCase)))
                .ToArray();
            if (faces.Any(face => face is null))
            {
                manifest.Skip(cubemap.Key, "The external tool did not write all six faces of the cube map.");
                return null;
            }
            Directory.CreateDirectory(target);
            var written = new List<string>();
            var list = new JsonArray();
            for (var face = 0; face < 6; face++)
            {
                var relative = $"{folder}/face{face}.png";
                File.Move(faces[face]!, manifest.PathOf(relative), overwrite: true);
                manifest.Add(relative, "cubemap", cubemap.Key);
                written.Add(relative);
                list.Add(new JsonObject { ["file"] = $"face{face}.png", ["gameDirection"] = UnrealFaces[face], ["sceneDirection"] = SceneFaces[face] });
            }
            var description = $"{folder}/cubemap.json";
            ExportJson.Write(manifest.PathOf(description), new JsonObject
            {
                ["what"] = "An environment cube map's six faces, as the game's reflections and ambient light see the surroundings.",
                ["source"] = cubemap.Key,
                ["madeBy"] = "the external tool (UModel)",
                ["faces"] = list,
                ["note"] = "gameDirection is the face's direction in the game's space (Z up); sceneDirection the same face in an exported scene's space (Y up).",
            });
            manifest.Add(description, "cubemap", cubemap.Key);
            written.Add(description);
            manifest.FinishUnit(unit, inputs, written);
            return folder;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or UmodelBridgeException or InvalidOperationException or
                                              System.ComponentModel.Win32Exception)
        {
            manifest.Skip(cubemap.Key, $"The cube map could not be exported: {exception.Message}");
            return null;
        }
        finally
        {
            try { if (Directory.Exists(work)) Directory.Delete(work, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }
}
