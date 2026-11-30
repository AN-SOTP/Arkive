using Arkive.Core.Extraction;

/// <summary>
/// export-animations: animation sets as ActorX .psa files (by the external tool, which reads the game's compressed
/// keys), each with a JSON list of its sequences and, when asked, as glTF animations on a mesh's skeleton.
/// </summary>
internal static class AnimationExportCommand
{
    public const string Name = "export-animations";
    public const string Usage =
        "export-animations <Packages-directory> --out DIR (--set PACKAGE.OBJECT ... | --package NAME ...) [--gltf] [--gltf-per-sequence] [--skeleton PACKAGE.MESH] [--json]" +
        "   (animations/<package>/<set>.psa and .json; --gltf adds <set>.gltf in metres with Y up on the skeleton of the set's mesh)";

    public static async Task<int> RunAsync(ExportArguments arguments, CancellationToken cancellationToken)
    {
        var request = new AnimationExportRequest
        {
            Sets = arguments.Texts("--set"),
            Packages = arguments.Texts("--package"),
            Gltf = arguments.Flag("--gltf") || arguments.Flag("--gltf-per-sequence"),
            GltfPerSequence = arguments.Flag("--gltf-per-sequence"),
            Skeleton = arguments.Text("--skeleton"),
        };
        if (request.Sets.Count == 0 && request.Packages.Count == 0)
            throw new ExportUsageException("Say which animations: --set PACKAGE.OBJECT (one or more) or --package NAME.");
        var manifest = new ExportManifest(arguments.OutputFolder());
        var result = await AnimationExport.ExportAsync(arguments.Game, manifest, request, arguments.Progress(), cancellationToken).ConfigureAwait(false);
        return arguments.Finish("Animation export", manifest, result.Failures, Describe(result));
    }

    public static List<string> Describe(AnimationExportResult result)
    {
        var notes = new List<string>();
        foreach (var set in result.Sets)
            notes.Add(set.Psa is null
                ? $"{set.Set}: not written: {set.NotWritten}"
                : $"{set.Set}: {set.Sequences:N0} sequence(s), {set.Bones:N0} bone(s), {set.Frames:N0} frame(s)" +
                  (set.Gltf.Count > 0 ? $", {set.Gltf.Count:N0} glTF file(s) on the skeleton of {set.SkeletonOf}" : string.Empty) +
                  (set.Reused ? " (already there, unchanged)" : string.Empty) +
                  (set.NotWritten is not null ? $"; {set.NotWritten}" : string.Empty));
        notes.Add($"{result.Sets.Count:N0} set(s) in {result.Seconds:N1} s. {AnimationExportResult.Producers}");
        return notes;
    }
}
