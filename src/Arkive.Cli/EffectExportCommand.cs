/// <summary>export-effects: not built yet.</summary>
internal static class EffectExportCommand
{
    public const string Name = "export-effects";
    public const string Usage = "export-effects <Packages-directory> --out DIR";

    public static Task<int> RunAsync(ExportArguments arguments, CancellationToken cancellationToken) =>
        throw new NotSupportedException("export-effects is not built yet.");
}