using Arkive.Core.Extraction;

/// <summary>export-videos: the game's videos (EFGame\Movies) unscrambled, as the Bink videos they are, under videos/.</summary>
internal static class VideoExportCommand
{
    public const string Name = "export-videos";
    public const string Usage =
        "export-videos <Packages-directory> --out DIR (--video NAME ... | --all) [--list] [--json]" +
        "   (videos/<name>.bk2, unscrambled Bink 2; names take * and ?; --list only says which videos a key reads)";

    public static async Task<int> RunAsync(ExportArguments arguments, CancellationToken cancellationToken)
    {
        var names = arguments.Texts("--video");
        var all = arguments.Flag("--all");
        if (names.Count == 0 && !all) throw new ExportUsageException("Say which videos: --video NAME (one or more) or --all.");
        if (all) names = [];
        var efGame = arguments.Game.EfGameDirectory;
        if (arguments.Flag("--list")) return List(arguments, efGame, names, cancellationToken);

        var manifest = new ExportManifest(arguments.OutputFolder());
        var started = DateTime.UtcNow;
        var result = await VideoExporter.ExportAsync(efGame, manifest, names, arguments.Progress(), cancellationToken).ConfigureAwait(false);
        var notes = new List<string>
        {
            $"{result.Written:N0} video(s) written, {result.Kept:N0} kept, {result.NoKey:N0} without a key; {(DateTime.UtcNow - started).TotalSeconds:N1} s",
        };
        notes.AddRange(result.Notes);
        return arguments.Finish("Video export", manifest, result.Failures, notes);
    }

    private static int List(ExportArguments arguments, string efGame, IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        var videos = VideoExporter.List(efGame)
            .Where(video => names.Count == 0 || SoundSetExporter.MatchesAny(video.Name, names))
            .ToArray();
        var rows = new List<object>();
        foreach (var video in videos)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = VideoExporter.FindKey(video.Path);
            rows.Add(new
            {
                name = video.Name,
                file = Path.GetFileName(video.Path),
                bytes = video.Bytes,
                key = key is not null,
                format = key?.Format,
                width = key?.Width,
                height = key?.Height,
                frames = key?.Frames,
                audioTracks = key?.AudioTracks,
            });
            if (!arguments.Json)
                Console.WriteLine(key is null
                    ? $"{video.Name}\t{video.Bytes:N0}\tno key"
                    : $"{video.Name}\t{video.Bytes:N0}\t{key.Format} {key.Width}x{key.Height}, {key.Frames:N0} frames at {key.FrameRate}/{key.FrameRateBase}, {key.AudioTracks} audio track(s)");
        }
        if (arguments.Json) arguments.WriteJson(rows);
        return 0;
    }
}
