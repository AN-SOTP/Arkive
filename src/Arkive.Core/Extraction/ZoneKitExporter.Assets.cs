namespace Arkive.Core.Extraction;

public static partial class ZoneKitExporter
{
    // The steps after the maps: characters, animations, effects, cutscenes, sounds and videos.
    private static Task RunAssetStepsAsync(KitContext context, Func<string, Func<Task<string?>>, Task> step, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}
