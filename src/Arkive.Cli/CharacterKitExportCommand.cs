using Arkive.Core.Extraction;

/// <summary>export-characters: a character's package as a kit of glTF meshes, their pictures and its animations.</summary>
internal static class CharacterKitExportCommand
{
    public const string Name = "export-characters";
    public const string Usage =
        "export-characters <Packages-directory> --out DIR --package NAME ... [--no-animations] [--no-animation-gltf] [--textures png|dds|tga] [--json]" +
        "   (characters/<package>/meshes as glTF, pictures in textures/<package>, animations of <package> and <package>_ani)";

    public static async Task<int> RunAsync(ExportArguments arguments, CancellationToken cancellationToken)
    {
        var packages = arguments.Texts("--package");
        if (packages.Count == 0) throw new ExportUsageException("Say which character: --package NAME (one or more), such as a monster's or a weapon's package.");
        var textures = arguments.Choice("--textures", "png", "dds", "tga") switch
        {
            "dds" => ExportTextureFormat.Dds,
            "tga" => ExportTextureFormat.Tga,
            _ => ExportTextureFormat.Png,
        };
        var manifest = new ExportManifest(arguments.OutputFolder());
        var failures = 0;
        var notes = new List<string>();
        foreach (var package in packages)
        {
            var result = await CharacterKitExport.ExportAsync(arguments.Game, manifest, new CharacterKitRequest
            {
                Package = package,
                Animations = !arguments.Flag("--no-animations"),
                AnimationGltf = !arguments.Flag("--no-animation-gltf"),
                Textures = textures,
            }, arguments.Progress(), cancellationToken).ConfigureAwait(false);
            failures += result.Failures;
            notes.Add($"{result.Package}: {result.Meshes.Count(mesh => mesh.Gltf.Count > 0):N0} of {result.Meshes.Count:N0} mesh(es) in {result.Folder}/meshes; {result.Seconds:N1} s");
            foreach (var mesh in result.Meshes)
                notes.Add(mesh.NotWritten is not null
                    ? $"  {mesh.Mesh}: not written: {mesh.NotWritten}"
                    : $"  {mesh.Mesh}: {mesh.Gltf.Count:N0} glTF file(s), {mesh.Textures:N0} picture(s) in textures/" +
                      (mesh.Reused ? " (already there, unchanged)" : $", {mesh.Materials:N0} material(s) read"));
            if (result.Animations is not null) notes.AddRange(AnimationExportCommand.Describe(result.Animations).Select(line => "  " + line));
            notes.AddRange(result.SkeletonChecks.Select(line => "  skeleton: " + line));
        }
        notes.Add("Meshes: glTF written by the external tool (UModel); pictures written by Arkive's own reader into the shared textures folder.");
        return arguments.Finish("Character export", manifest, failures, notes);
    }
}
