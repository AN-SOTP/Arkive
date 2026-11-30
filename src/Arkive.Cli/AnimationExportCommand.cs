/// <summary>export-animations: not built yet.</summary>
internal static class AnimationExportCommand
{
    public const string Name = "export-animations";
    public const string Usage = "export-animations <Packages-directory> --out DIR";

    public static Task<int> RunAsync(ExportArguments arguments, CancellationToken cancellationToken) =>
        throw new NotSupportedException("export-animations is not built yet.");
}