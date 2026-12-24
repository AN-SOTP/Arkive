using System.Text.Json;
using System.Text.Json.Serialization;

namespace Arkive.Core.Mods;

/// <summary>References only. Reconstruct the motion from the verified baseline on each build.</summary>
public sealed record AnimationEdit(string EditId, string SourcePackagePath, ArkiveModFileAsset Asset, bool Included)
{
    [JsonIgnore]
    public string ContentSha256 => ArkiveModFileService.ComputeContentSha256(Asset);

    internal static string Root(ArkiveModEditWorkspaces edits) =>
        Path.Combine(Path.GetDirectoryName(edits.MaterialEdits.RootDirectory)!, "animation-edits");

    internal string FilePath(ArkiveModEditWorkspaces edits)
    {
        if (!Guid.TryParseExact(EditId, "N", out _)) throw new InvalidDataException("Invalid animation edit id.");
        return Path.Combine(Root(edits), EditId + ".json");
    }

    internal static async Task<(string, string)> CreateAsync(ArkiveModEditWorkspaces edits,
        ArkiveModFileAsset asset, ArkiveModTargetCheck check, CancellationToken token)
    {
        if (check.State != ArkiveModTargetState.Exact ||
            !asset.Target.SourcePackageSha256.Equals(check.PackageSha256, StringComparison.OrdinalIgnoreCase))
            throw new ArkiveModRefusalException("AMM060", "Recreate this animation from the current game version.");
        var motion = new AnimationEdit(Guid.NewGuid().ToString("N"), check.PackagePath, asset, false);
        await motion.SaveAsync(edits, token).ConfigureAwait(false);
        return (motion.EditId, motion.FilePath(edits));
    }

    internal async Task<AnimationEdit> SaveAsync(ArkiveModEditWorkspaces edits, CancellationToken token)
    {
        string path = FilePath(edits);
        Directory.CreateDirectory(Root(edits));
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, JsonSerializer.SerializeToUtf8Bytes(this), token).ConfigureAwait(false);
            File.Move(temporary, path, true);
            return this;
        }
        finally { File.Delete(temporary); }
    }

    internal static async Task<ArkiveModLocalEdit?> LoadAsync(ArkiveModEditWorkspaces edits, string path, CancellationToken token)
    {
        try
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _) ||
                !Path.GetDirectoryName(Path.GetFullPath(path))!.Equals(Path.GetFullPath(Root(edits)), StringComparison.OrdinalIgnoreCase))
                return null;
            var bytes = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
            if (JsonSerializer.Deserialize<AnimationEdit>(bytes) is not { Asset: { Kind: UnifiedPackageAssetKind.Animation,
                Animation: not null, Target: not null, Files.Count: 0 } asset } motion ||
                !motion.FilePath(edits).Equals(path, StringComparison.OrdinalIgnoreCase) ||
                !Path.IsPathFullyQualified(motion.SourcePackagePath)) return null;
            return new(asset.Kind, motion.EditId, path, asset.DisplayName, motion.SourcePackagePath,
                asset.Target.ObjectName, motion.Included, motion);
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
