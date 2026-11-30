using System.Text.RegularExpressions;
using Arkive.Core.Audio;

namespace Arkive.Core.Extraction;

/// <summary>Which audio files a sound export writes.</summary>
public enum SoundExportFormat
{
    /// <summary>Playable .wav files.</summary>
    Wav,

    /// <summary>The game's own compressed audio (.wem), unscrambled.</summary>
    Wem,

    /// <summary>Both, side by side.</summary>
    Both,
}

/// <summary>Kinds of clips a sound export can leave out.</summary>
[Flags]
public enum SoundKinds
{
    None = 0,

    /// <summary>Clips the music system plays (music tracks, segments, playlists), and every set named s_bgm_*.</summary>
    Music = 1,

    /// <summary>Voiced clips: the ones the game holds once per language.</summary>
    Voice = 2,

    /// <summary>Everything else: sound effects and ambience.</summary>
    Effects = 4,
}

/// <summary>One event of one sound set, by their names.</summary>
public sealed record SoundEventName(string Set, string Event);

/// <summary>What a sound export writes and what it leaves out.</summary>
public sealed record SoundSetExportRequest
{
    /// <summary>Sets to write whole, by name or pattern (* for any text, ? for one character).</summary>
    public IReadOnlyList<string> Sets { get; init; } = [];

    /// <summary>
    /// Single events to write. A set named only here writes only its events named here; a set also in
    /// <see cref="Sets"/> is written whole.
    /// </summary>
    public IReadOnlyList<SoundEventName> Events { get; init; } = [];

    public SoundExportFormat Format { get; init; } = SoundExportFormat.Wav;

    /// <summary>
    /// The languages of voiced clips to write, by the game's folder name ("English(US)", "Korean", "Spanish(Spain)";
    /// "english" or "en" finds the first). Null means English(US); an empty list writes no voiced clip. Clips without
    /// a language are always written (unless <see cref="ExcludeKinds"/> leaves them out).
    /// </summary>
    public IReadOnlyList<string>? Languages { get; init; }

    /// <summary>True to write voiced clips in every language the game holds.</summary>
    public bool AllLanguages { get; init; }

    /// <summary>Kinds of clips to leave out. <see cref="SoundKinds.Music"/> also leaves out every set named s_bgm_*.</summary>
    public SoundKinds ExcludeKinds { get; init; }

    /// <summary>Sets to leave out, by name or pattern (* for any text, ? for one character).</summary>
    public IReadOnlyList<string> ExcludeSets { get; init; } = [];

    /// <summary>
    /// The game's sound catalog when the caller has one already (the Sounds tab's); null reads the banks once for
    /// this export. Its event names do not matter here.
    /// </summary>
    public SoundCatalog? Catalog { get; init; }

    /// <summary>False to never run the external decoder: compressed clips then get no .wav.</summary>
    public bool UseDecoder { get; init; } = true;

    /// <summary>The decoder program; null to look for the one installed beside Arkive (tools\external\vgmstream).</summary>
    public string? DecoderPath { get; init; }

    /// <summary>How many clips are decoded at the same time.</summary>
    public int Parallelism { get; init; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 6);
}

/// <summary>What a sound export did.</summary>
/// <param name="Sets">Sets written or found already written.</param>
/// <param name="SetsKept">Of those, the sets a run before had finished and nothing changed.</param>
/// <param name="SetsLeftOut">Sets left out whole (excluded, music, or not in the game).</param>
/// <param name="Events">Events described.</param>
/// <param name="Clips">Different clips with at least one file.</param>
/// <param name="ClipsLeftOut">Clips left out by kind or language (counted once per event that names them).</param>
/// <param name="FilesWritten">Audio and JSON files written by this run.</param>
/// <param name="FilesKept">Files a run before wrote that are still as they were.</param>
/// <param name="Failures">Clips or sets that could not be read or decoded.</param>
/// <param name="SetFiles">Each written set's description, relative to the export folder (sounds/&lt;set&gt;/&lt;set&gt;.json).</param>
public sealed record SoundSetExportResult(
    int Sets, int SetsKept, int SetsLeftOut, int Events, int Clips, int ClipsLeftOut, int FilesWritten, int FilesKept, int Failures,
    IReadOnlyList<string> SetFiles, IReadOnlyList<string> Notes);

/// <summary>
/// Saves whole sound sets: every clip of every event of a set as .wav and/or the game's own .wem under
/// <c>sounds/&lt;set&gt;/</c>, and one JSON per set that describes the events, their clips and their playing rules.
/// A sound set is the game package that holds the named events (AkEvent objects). It only reads the game's files.
/// </summary>
public static partial class SoundSetExporter
{
    /// <summary>The reason written down for music an export was told to leave out.</summary>
    public const string MusicLeftOut = "music left out";

    /// <summary>The start of the names of sets that hold only music.</summary>
    public const string MusicSetPrefix = "s_bgm_";

    /// <summary>The language voiced clips are written in when none is asked for.</summary>
    public const string DefaultLanguage = "English(US)";

    private const string NoLanguage = "sfx";

    private static readonly (string Code, string Folder)[] LanguageCodes = [("en", "English(US)"), ("ko", "Korean"), ("es", "Spanish(Spain)")];

    /// <summary>
    /// Turns names and patterns (* for any text, ? for one character) into the names of the game's sound sets, in
    /// order. A pattern finds every package of that name that holds events; a plain name is passed on as it is, so
    /// an export can say that the game has no such set. Sets matching <paramref name="excludePatterns"/> are dropped.
    /// </summary>
    public static IReadOnlyList<string> ResolveSets(ExportGame game, IEnumerable<string> namesOrPatterns, IEnumerable<string>? excludePatterns = null)
    {
        var excluded = (excludePatterns ?? []).Select(Pattern).ToArray();
        var sets = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var text in namesOrPatterns)
        {
            if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("A sound set name is empty.", nameof(namesOrPatterns));
            var name = text.Trim().ToLowerInvariant();
            if (!IsPattern(name))
            {
                sets.Add(name);
                continue;
            }
            var pattern = Pattern(name);
            foreach (var (alias, path) in game.PackageFiles)
                if (pattern.IsMatch(alias) && !sets.Contains(alias) && HoldsEvents(game, path)) sets.Add(alias.ToLowerInvariant());
        }
        sets.RemoveWhere(set => IsExcluded(set, excluded));
        return sets.ToArray();
    }

    /// <summary>True for a set that holds only music, going by its name.</summary>
    public static bool IsMusicSet(string set) => set.StartsWith(MusicSetPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when a set name matches one of the patterns (* for any text, ? for one character).</summary>
    public static bool MatchesAny(string set, IEnumerable<string> patterns) => IsExcluded(set, patterns.Select(Pattern).ToArray());

    /// <summary>The names of the events a set's package holds, in order; null when the game has no such package.</summary>
    public static IReadOnlyList<string>? ReadEventNames(ExportGame game, string set)
    {
        using var package = game.OpenPackage(set);
        if (package is null) return null;
        return package.ExportsOfClass("akevent").Select(package.NameOf)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Whether a clip under an event is music: the banks time it as music, a music track under the event plays it,
    /// or the event starts music (a segment, switch or playlist), so every clip of a music event counts as music.
    /// </summary>
    public static bool IsMusicClip(SoundClip clip, IReadOnlyList<SoundNode> nodesUnderEvent) =>
        clip.IsMusic || nodesUnderEvent.Any(node =>
            node.Kind is SoundNodeKind.MusicSegment or SoundNodeKind.MusicSwitch or SoundNodeKind.MusicPlaylist ||
            (node.Kind == SoundNodeKind.MusicTrack && (node.Track is null || node.Track.SourceIds.Contains(clip.SourceId))));

    /// <summary>
    /// The copies of a clip a request asks for: the one without a language (unless effects are left out and it is
    /// not music), and each chosen language's first (unless voice is left out). Music the request leaves out is
    /// dropped before this.
    /// </summary>
    public static IReadOnlyList<SoundClipFile> ChosenFiles(SoundClip clip, SoundSetExportRequest request, bool music) =>
        clip.Files
            .Where(file => IsNoLanguage(file.Language)
                ? music || !request.ExcludeKinds.HasFlag(SoundKinds.Effects)
                : !request.ExcludeKinds.HasFlag(SoundKinds.Voice) &&
                  (request.AllLanguages || (request.Languages ?? [DefaultLanguage]).Any(wanted => LanguageMatches(file.Language, wanted))))
            .DistinctBy(file => file.Language.ToLowerInvariant())
            .ToArray();

    /// <summary>A language as a file name part: en, ko, es for the game's three, the folder's own name otherwise.</summary>
    public static string LanguageCode(string language) =>
        LanguageCodes.FirstOrDefault(item => item.Folder.Equals(language, StringComparison.OrdinalIgnoreCase)).Code
        ?? ExportManifest.SafeName(language.ToLowerInvariant());

    private static bool IsNoLanguage(string language) => language.Equals(NoLanguage, StringComparison.OrdinalIgnoreCase);

    private static bool LanguageMatches(string language, string wanted)
    {
        if (LanguageCodes.FirstOrDefault(item => item.Code.Equals(wanted, StringComparison.OrdinalIgnoreCase)).Folder is { } folder)
            wanted = folder;
        return language.StartsWith(wanted, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HoldsEvents(ExportGame game, string path)
    {
        try
        {
            using var package = game.OpenPackageFile(path);
            return package.ExportsOfClass("akevent").Any();
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsPattern(string text) => text.Contains('*') || text.Contains('?');

    private static bool IsExcluded(string set, Regex[] excluded) => excluded.Any(pattern => pattern.IsMatch(set));

    private static Regex Pattern(string pattern) =>
        new("^" + Regex.Escape(pattern.Trim()).Replace("\\*", ".*").Replace("\\?", ".") + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
