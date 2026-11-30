/// <summary>export-sounds: not built yet.</summary>
internal static class SoundExportCommand
{
    public const string Name = "export-sounds";
    public const string Usage = "export-sounds <Packages-directory> --out DIR";

    public static Task<int> RunAsync(ExportArguments arguments, CancellationToken cancellationToken) =>
        throw new NotSupportedException("export-sounds is not built yet.");
}