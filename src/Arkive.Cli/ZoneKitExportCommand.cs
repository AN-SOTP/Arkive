/// <summary>export-zone: not built yet.</summary>
internal static class ZoneKitExportCommand
{
    public const string Name = "export-zone";
    public const string Usage = "export-zone <Packages-directory> --out DIR";

    public static Task<int> RunAsync(ExportArguments arguments, CancellationToken cancellationToken) =>
        throw new NotSupportedException("export-zone is not built yet.");
}