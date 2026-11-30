/// <summary>export-cutscenes: not built yet.</summary>
internal static class CutsceneExportCommand
{
    public const string Name = "export-cutscenes";
    public const string Usage = "export-cutscenes <Packages-directory> --out DIR";

    public static Task<int> RunAsync(ExportArguments arguments, CancellationToken cancellationToken) =>
        throw new NotSupportedException("export-cutscenes is not built yet.");
}