using Arkive.Core.Extraction;

/// <summary>export-zone: everything a zone uses, gathered into one folder (work in progress).</summary>
internal static class ZoneKitExportCommand
{
    public const string Name = "export-zone";
    public const string Usage = "export-zone <Packages-directory> --out DIR (--zone ID ... | --map LEVEL ...) [--character PACKAGE ...] [--plan]";

    public static Task<int> RunAsync(ExportArguments arguments, CancellationToken cancellationToken)
    {
        var maps = ZoneSceneExportCommand.Maps(arguments, cancellationToken);
        var placed = maps.SelectMany(map => ZoneKitPlanner.PlacedSkeletalMeshes(arguments.Game, map, cancellationToken)).ToArray();
        var plan = ZoneKitPlanner.Plan(arguments.Game, maps, placed, arguments.Texts("--character"), cancellationToken: cancellationToken);
        arguments.WriteJson(new { maps = plan.Maps.Select(map => map.Name), placed, plan.Characters, plan.EffectPackages, plan.ActionFiles, plan.SoundSets, plan.Notes });
        return Task.FromResult(0);
    }
}
