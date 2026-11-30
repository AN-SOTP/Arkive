/// <summary>export-zone-scene: not built yet.</summary>
internal static class ZoneSceneExportCommand
{
    public const string Name = "export-zone-scene";
    public const string Usage = "export-zone-scene <Packages-directory> --out DIR";

    public static Task<int> RunAsync(ExportArguments arguments, CancellationToken cancellationToken) =>
        throw new NotSupportedException("export-zone-scene is not built yet.");
}