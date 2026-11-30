using Arkive.Core.Extraction;

/// <summary>
/// export-sounds: whole sound sets (or single events) as .wav and/or the game's .wem under sounds/&lt;set&gt;/, with one
/// JSON per set describing each event's clips and playing rules.
/// </summary>
internal static class SoundExportCommand
{
    public const string Name = "export-sounds";
    public const string Usage =
        "export-sounds <Packages-directory> --out DIR (--set NAME ... | --event SET/EVENT ... | --set NAME --event EVENT ...) [--format wav|wem|both]" +
        " [--language en|ko|es|all|none ...] [--exclude music,voice,effects] [--exclude-set PATTERN ...] [--no-decoder] [--json]" +
        "   (sounds/<set>/<event>_<n>.wav plus <set>.json; names and patterns take * and ?; --exclude music leaves out music clips and every s_bgm_* set)";

    public static async Task<int> RunAsync(ExportArguments arguments, CancellationToken cancellationToken)
    {
        var request = Request(arguments);
        var manifest = new ExportManifest(arguments.OutputFolder());
        var started = DateTime.UtcNow;
        var result = await SoundSetExporter.ExportAsync(arguments.Game, manifest, request, arguments.Progress(), cancellationToken).ConfigureAwait(false);
        var notes = new List<string>
        {
            $"{result.Sets:N0} set(s) ({result.SetsKept:N0} already written), {result.SetsLeftOut:N0} left out; {result.Events:N0} event(s), " +
            $"{result.Clips:N0} clip(s) written, {result.ClipsLeftOut:N0} left out; {result.FilesWritten:N0} file(s) written, {result.FilesKept:N0} kept; " +
            $"{(DateTime.UtcNow - started).TotalSeconds:N1} s",
        };
        notes.AddRange(result.Notes);
        return arguments.Finish("Sound export", manifest, result.Failures, notes);
    }

    /// <summary>The request a command line makes.</summary>
    public static SoundSetExportRequest Request(ExportArguments arguments)
    {
        var sets = arguments.Texts("--set");
        var events = new List<SoundEventName>();
        var bare = new List<string>();
        foreach (var text in arguments.Texts("--event"))
        {
            var slash = text.IndexOf('/');
            if (slash > 0 && slash < text.Length - 1) events.Add(new SoundEventName(text[..slash], text[(slash + 1)..]));
            else bare.Add(text.Trim('/'));
        }
        if (bare.Count > 0)
        {
            // An event without its set is looked for in the sets --set names, which then write only those events.
            if (sets.Count == 0) throw new ExportUsageException("Say which set an event is in: --event SET/EVENT, or --set SET with --event EVENT.");
            foreach (var set in SoundSetExporter.ResolveSets(arguments.Game, sets))
                events.AddRange(bare.Select(name => new SoundEventName(set, name)));
            sets = [];
        }
        if (sets.Count == 0 && events.Count == 0) throw new ExportUsageException("Say what to export: --set NAME (one or more) or --event SET/EVENT.");

        var format = arguments.Choice("--format", "wav", "wem", "both") switch
        {
            "wem" => SoundExportFormat.Wem,
            "both" => SoundExportFormat.Both,
            _ => SoundExportFormat.Wav,
        };
        var languages = arguments.Texts("--language");
        var all = languages.Contains("all", StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<string>? chosen = languages.Count == 0 ? null
            : languages.Contains("none", StringComparer.OrdinalIgnoreCase) ? []
            : languages.Where(language => !language.Equals("all", StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var language in chosen ?? [])
            if (language.Length < 2) throw new ExportUsageException($"--language takes en, ko, es, all, none or a language folder's name, not '{language}'.");

        var exclude = SoundKinds.None;
        foreach (var kind in arguments.Texts("--exclude"))
        {
            exclude |= kind.ToLowerInvariant() switch
            {
                "music" or "bgm" => SoundKinds.Music,
                "voice" or "voices" => SoundKinds.Voice,
                "effects" or "effect" or "sfx" => SoundKinds.Effects,
                _ => throw new ExportUsageException($"--exclude takes music, voice and effects, not '{kind}'."),
            };
        }
        return new SoundSetExportRequest
        {
            Sets = sets,
            Events = events,
            Format = format,
            Languages = all ? null : chosen,
            AllLanguages = all,
            ExcludeKinds = exclude,
            ExcludeSets = arguments.Texts("--exclude-set"),
            UseDecoder = !arguments.Flag("--no-decoder"),
        };
    }
}
