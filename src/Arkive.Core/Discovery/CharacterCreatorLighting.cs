using System.Numerics;
using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.Inspection;
using Arkive.Core.Proportions;

namespace Arkive.Core.Discovery;

/// <summary>Lights in viewer metres relative to the character's origin, with the dominant point light first.</summary>
public sealed record CharacterCreatorLighting(string ClassTag, ZoneSceneLight[] Lights, float? OcclusionPower);

/// <summary>Optional character lighting from the same installation as the requested model.</summary>
public sealed class CharacterCreatorStages(PackageIndexStore packages, AssetCatalogReader reader,
    IChunkProtectionProvider provider)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (string Path, long Length, long Ticks) _stage, _lobby;
    private IReadOnlyDictionary<string, CharacterCreatorLighting>? _cached;

    // Use the common body family, not the advanced class or a translated class name.
    internal static string? ClassTag(string name) => BodyProfiles.BasePackageName(name) switch
    {
        "pc_wr_00" => "player_class_warrior",
        "pc_wr_f_00" => "player_class_warrior_female",
        "pc_ft_00" => "player_class_fighter",
        "pc_ft_m_00" => "player_class_fighter_male",
        "pc_gn_00" => "player_class_hunter",
        "pc_gn_f_00" => "player_class_hunter_female",
        "pc_mg_00" => "player_class_magician",
        "pc_dl_00" => "player_class_delain",
        "pc_sp_00" => "player_class_specialist",
        "pc_sp_m_00" => "player_class_specialist_male",
        "pc_dk_00" => "player_class_dragon_human",
        _ => null
    };

    public async Task<CharacterCreatorLighting?> ForModelAsync(string root, string name, CancellationToken token)
    {
        if (ClassTag(name) is not { } tag) return null;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var files = await packages.PackageFilesByAliasAsync(root, null, token).ConfigureAwait(false);
            if (files?.GetValueOrDefault("lv_lobby_customize") is not { } stage ||
                !string.Equals(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar), Path.GetDirectoryName(stage),
                    StringComparison.OrdinalIgnoreCase)) return null;
            var lobby = files.GetValueOrDefault("lv_lobby_ps");
            static (string, long, long) Stamp(string? path)
            {
                if (path == null || !File.Exists(path)) return default;
                var info = new FileInfo(path);
                return (path, info.Length, info.LastWriteTimeUtc.Ticks);
            }
            var a = Stamp(stage);
            var b = Stamp(lobby);
            if (a == default) return null;
            if (_cached == null || _stage != a || _lobby != b)
            {
                _cached = await Task.Run(() => ZoneMapSceneBuilder.ReadCreatorStages(reader, provider,
                    stage, b == default ? null : lobby, token), token).ConfigureAwait(false);
                _stage = a;
                _lobby = b;
            }
            return _cached.GetValueOrDefault(tag);
        }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
        {
            // An absent, stale or unsupported level must not prevent opening a model.
            return null;
        }
        finally { _gate.Release(); }
    }
}

public sealed partial class ZoneMapSceneBuilder
{
    internal static IReadOnlyDictionary<string, CharacterCreatorLighting> ReadCreatorStages(AssetCatalogReader reader,
        IChunkProtectionProvider provider, string stagePath, string? lobbyPath, CancellationToken token)
    {
        var result = new Dictionary<string, CharacterCreatorLighting>(StringComparer.OrdinalIgnoreCase);
        var catalog = reader.Read(stagePath);
        var objects = catalog.Assets.ToDictionary(a => a.ExportIndex);
        using var stream = new LogicalPackageStream(catalog.Summary, provider);
        var starts = new List<(string Tag, Matrix4x4 Frame)>();
        var lamps = new List<(ZoneSceneLight Light, bool Key)>();
        foreach (var asset in catalog.Assets)
        {
            token.ThrowIfCancellationRequested();
            var type = asset.ClassName.ToLowerInvariant();
            if (type == "efplayerstart" && asset.SerialSize is > 0 and <= 1048576)
            {
                var fields = LevelProperties.Read(Bytes(stream, asset), catalog.Names, out _);
                if (fields?.Text("tag") is not { } tag || !tag.StartsWith("player_class_", StringComparison.OrdinalIgnoreCase) ||
                    fields.Vector("location") is not { } position) continue;
                var frame = Rotation(fields.Rotator("rotation")) * Matrix4x4.CreateTranslation(position);
                starts.Add((tag, ToViewer(frame)));
            }
            else if (type is "dominantpointlight" or "pointlightmovable")
            {
                if (ReadLight(catalog, stream, objects, asset, type) is not { Radius: > 0 } light ||
                    (light.Channels & 6) == 0 || !float.IsFinite(light.Falloff)) continue;
                lamps.Add((light, type == "dominantpointlight"));
            }
        }

        // World overrides are in the persistent level, not the sublevel holding
        // the starts. Match by containment, since several volumes share a name.
        var volumes = new List<(Vector3 Low, Vector3 High, float Power)>();
        if (lobbyPath != null)
        {
            try
            {
                var lobby = reader.Read(lobbyPath);
                using var logical = new LogicalPackageStream(lobby.Summary, provider);
                var byIndex = lobby.Assets.ToDictionary(a => a.ExportIndex);
                foreach (var asset in lobby.Assets)
                {
                    if (!asset.ClassName.Equals("EFEnvironmentInfoVolume", StringComparison.OrdinalIgnoreCase) ||
                        asset.SerialSize is <= 0 or > 1048576) continue;
                    token.ThrowIfCancellationRequested();
                    var fields = LevelProperties.Read(Bytes(logical, asset), lobby.Names, out _);
                    if (fields?.Find("settings") is not { StructName: "postprocesssettings" } raw ||
                        LevelProperties.ReadAt(raw.Value, lobby.Names, 0, out _) is not { } settings ||
                        !settings.Bool("boverride_ambientocclusion_occlusionpower")) continue;
                    float power = ReadOcclusionPower(settings, -1);
                    if (power < 0) continue;
                    var box = VolumeBox(lobby, logical, byIndex, fields);
                    volumes.Add((box.Minimum, box.Maximum, power));
                }
            }
            catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
            {
                volumes.Clear(); // Keep the authored close-up chain's power.
            }
        }

        foreach (var group in starts.GroupBy(x => x.Tag, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Count() != 1) continue;
            var (tag, frame) = group.Single();
            if (!Matrix4x4.Invert(frame, out var inverse)) continue;
            var lights = new List<ZoneSceneLight>();
            int keys = 0;
            foreach (var (light, key) in lamps)
            {
                var pos = Vector3.Transform(new Vector3(light.Position), inverse);
                // A vertical segment spanning the player distinguishes adjacent
                // class stages without assuming their ordering or spacing.
                var closest = new Vector3(0, Math.Clamp(pos.Y, 0, 2), 0);
                if (!(Vector3.DistanceSquared(pos, closest) < light.Radius * light.Radius)) continue;
                var axis = Vector3.TransformNormal(new Vector3(light.Direction), inverse);
                var local = light with { Position = Array(pos), Direction = Array(axis) };
                if (key) { keys++; lights.Insert(0, local); }
                else lights.Add(local);
            }
            if (keys != 1 || lights.Count > 32) continue;
            var origin = frame.Translation;
            var powers = volumes.Where(v => Vector3.Clamp(origin, v.Low, v.High) == origin)
                .Select(v => v.Power).Distinct().ToArray();
            result.Add(tag, new(tag, lights.ToArray(), powers.Length == 1 ? powers[0] : null));
        }
        return result;
    }
}
