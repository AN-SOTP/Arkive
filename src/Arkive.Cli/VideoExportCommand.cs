/// <summary>export-videos: not built yet.</summary>
internal static class VideoExportCommand
{
    public const string Name = "export-videos";
    public const string Usage = "export-videos <Packages-directory> --out DIR";

    public static Task<int> RunAsync(ExportArguments arguments, CancellationToken cancellationToken) =>
        throw new NotSupportedException("export-videos is not built yet.");
}