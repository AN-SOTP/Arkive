using System.Text.RegularExpressions;
using Arkive.Core.Discovery;
using Arkive.Core.LoginScreens;

namespace Arkive.Core.Extraction;

/// <summary>One video of the game's Movies folder: its name, its file and its size.</summary>
public sealed record GameVideo(string Name, string Path, long Bytes);

/// <summary>What a video export did.</summary>
/// <param name="Written">Videos written by this run.</param>
/// <param name="Kept">Videos a run before wrote that are still as they were.</param>
/// <param name="NoKey">Videos left out because no key reads them.</param>
/// <param name="Files">Each video written or kept, relative to the export folder (videos/&lt;name&gt;.bk2).</param>
public sealed record VideoExportResult(int Written, int Kept, int NoKey, int Failures, IReadOnlyList<string> Files, IReadOnlyList<string> Notes);

/// <summary>
/// Saves the game's videos (EFGame\Movies\*.ipk) as the plain Bink videos they are once unscrambled, under
/// <c>videos/&lt;name&gt;.bk2</c> (or .bik for a Bink 1 video). Every video is a Bink file XORed with a 48-byte key;
/// the key is found from the file itself (see <see cref="LoginVideoCipher"/> and <see cref="VideoKeys"/>), and a video
/// is written only when its unscrambled header and frame index prove the key. It only reads the game's files.
/// </summary>
public static class VideoExporter
{
    /// <summary>The reason written down for a video no key reads.</summary>
    public const string NoKeyReason = "no key reads this video: its unscrambled header and frame index never fit together";

    /// <summary>Every video of the Movies folder by its name, in name order.</summary>
    public static IReadOnlyList<GameVideo> List(string efGameDirectory)
    {
        var movies = Path.Combine(efGameDirectory, "Movies");
        if (!Directory.Exists(movies)) throw new DirectoryNotFoundException($"The game's Movies folder was not found: {movies}");
        return Directory.EnumerateFiles(movies, "*.ipk")
            .Select(path => new GameVideo(LostArkPackageName.GetDisplayName(path), path, new FileInfo(path).Length))
            .OrderBy(video => video.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// The key of a video: the login videos' way first (quick), then the general one. Null when neither proves itself.
    /// </summary>
    public static VideoKey? FindKey(string path)
    {
        if (LoginVideoCipher.FindKey(path) is { } key && VideoKeys.Check(path, key) is { } video) return video;
        return VideoKeys.Find(path);
    }

    /// <summary>
    /// Writes the videos named (by name or pattern, * for any text, ? for one character; an empty list writes every
    /// video). A video already written and unchanged is kept; a video no key reads is left out with its reason.
    /// </summary>
    /// <exception cref="IOException">The drive has too little free space for the videos asked for.</exception>
    public static async Task<VideoExportResult> ExportAsync(
        string efGameDirectory,
        ExportManifest manifest,
        IReadOnlyList<string> names,
        IProgress<ExportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var all = List(efGameDirectory);
        var chosen = new List<GameVideo>();
        foreach (var name in names)
        {
            var pattern = new Regex("^" + Regex.Escape(name.Trim()).Replace("\\*", ".*").Replace("\\?", ".") + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            var found = all.Where(video => pattern.IsMatch(video.Name)).ToArray();
            if (found.Length == 0) manifest.Skip("videos/" + ExportManifest.SafeName(name), "the game's Movies folder has no video of this name");
            chosen.AddRange(found);
        }
        if (names.Count == 0) chosen.AddRange(all);
        var videos = chosen.DistinctBy(video => video.Path, StringComparer.OrdinalIgnoreCase).ToArray();

        // A video is as large plain as scrambled.
        ExportManifest.RequireFreeSpace(manifest.Root, videos.Sum(video => video.Bytes) + 64L * 1024 * 1024);
        var files = new List<string>();
        var notes = new List<string>();
        int written = 0, kept = 0, noKey = 0, failures = 0;
        // Two files of one name (the game has none) would write over each other; the later gets its file name too.
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < videos.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var video = videos[index];
            progress?.Report(new ExportProgress("Videos", index, videos.Length, video.Name));
            var unit = "videos/" + ExportManifest.SafeName(video.Name);
            var info = new FileInfo(video.Path);
            var inputs = $"video 1|{Path.GetFileName(video.Path)}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
            if (manifest.UnitDone(unit, inputs) && manifest.UnitFiles(unit) is [var done])
            {
                kept++;
                files.Add(done);
                taken.Add(done);
                continue;
            }
            try
            {
                if (await Task.Run(() => FindKey(video.Path), cancellationToken).ConfigureAwait(false) is not { } key)
                {
                    noKey++;
                    manifest.Skip(unit, NoKeyReason);
                    continue;
                }
                var file = unit + key.Extension;
                if (!taken.Add(file)) taken.Add(file = $"{unit}.{Path.GetFileNameWithoutExtension(video.Path)}{key.Extension}");
                if (!manifest.Has(file))
                {
                    var path = manifest.PathOf(file);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    var partial = path + ".part";
                    try
                    {
                        await Task.Run(() => LoginVideoCipher.Transcode(video.Path, key.Key, partial, null, cancellationToken), cancellationToken).ConfigureAwait(false);
                        File.Move(partial, path, overwrite: true);
                    }
                    finally
                    {
                        File.Delete(partial);
                    }
                    manifest.Add(file, "video", $"Movies/{Path.GetFileName(video.Path)}");
                    written++;
                }
                else
                {
                    kept++;
                }
                manifest.FinishUnit(unit, inputs, [file]);
                manifest.Fact("video:" + video.Name,
                    $"{key.Format} {key.Revision}, {key.Width}x{key.Height}, {key.Frames} frames at {key.FrameRate}/{key.FrameRateBase}, {key.AudioTracks} audio track(s)" +
                    (key.Scrambled ? string.Empty : ", not scrambled"));
                files.Add(file);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                failures++;
                manifest.Skip(unit, $"the video could not be read or written: {exception.Message}");
            }
            manifest.Save();
        }
        progress?.Report(new ExportProgress("Videos", videos.Length, videos.Length, "done"));
        if (noKey > 0) notes.Add($"{noKey:N0} video(s) have no key that reads them; they are listed with the reason.");
        manifest.Save();
        return new VideoExportResult(written, kept, noKey, failures, files, notes);
    }
}
