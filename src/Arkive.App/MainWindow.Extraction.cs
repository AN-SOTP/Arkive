using System.IO;
using System.Windows;
using Arkive.Core.Discovery;
using Arkive.Core.Extraction;

namespace Arkive.App;

/// <summary>
/// Exports of game assets into folders, for use outside Arkive: a whole zone kit from the Zone Viewer, a sound set
/// from the Sounds tab, an effect's data from the particle editor, and animations from the model viewer. Each opens
/// an <see cref="ExtractionWindow"/>; none of them changes game files.
/// </summary>
public partial class MainWindow
{
    private string? _lastExtractionFolder;

    /// <summary>The game's files for an export, or null (with a message shown) when the Asset Library has no game folder yet.</summary>
    private ExportGame? OpenExportGame()
    {
        if (string.IsNullOrEmpty(_libraryRootPath) || !Directory.Exists(_libraryRootPath))
        {
            MessageBox.Show(this, ExtractionMessages.NoGameFolder, "Arkive", MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }
        return ExportGame.Open(_libraryRootPath, _protectionProvider, _umodelBridge);
    }

    private void ShowExtraction(ExtractionJob job)
    {
        var window = new ExtractionWindow(job, _lastExtractionFolder) { Owner = this };
        window.Closed += (_, _) => _lastExtractionFolder = window.ChosenParent ?? _lastExtractionFolder;
        window.Show();
    }

    private void OpenZoneKitExport(ZoneMap map)
    {
        if (OpenExportGame() is not { } game) return;
        var zones = map.Zones.Select(zone => zone.Id).ToArray();
        ShowExtraction(new ExtractionJob(
            ExtractionMessages.ZoneKitTitle,
            ExtractionMessages.ZoneKitExplanation(map.Name),
            [
                new ExtractionOption("textures", ExtractionMessages.TextureFormat, ExtractionMessages.TextureFormatTip, Choices: ["DDS", "PNG", "TGA"]),
                new ExtractionOption("cutscenes", ExtractionMessages.Cutscenes),
                new ExtractionOption("characters", ExtractionMessages.Characters, ExtractionMessages.CharactersTip),
                new ExtractionOption("families", ExtractionMessages.Families, ExtractionMessages.FamiliesTip, On: false),
                new ExtractionOption("animations", ExtractionMessages.Animations),
                new ExtractionOption("effects", ExtractionMessages.Effects, ExtractionMessages.EffectsTip),
                new ExtractionOption("sounds", ExtractionMessages.Sounds),
                new ExtractionOption("music", ExtractionMessages.LeaveOutMusic),
                new ExtractionOption("soundFormat", ExtractionMessages.SoundFormat, Choices: ["WAV", "WEM"]),
            ],
            ExportManifest.SafeName(map.Name),
            async (folder, choices, progress, token) =>
            {
                var request = new ZoneKitRequest
                {
                    Zones = zones,
                    TextureFormat = Format(choices.Choice("textures")),
                    Cutscenes = choices.On("cutscenes"),
                    CharacterMeshes = choices.On("characters"),
                    PlacedFamilies = choices.On("families"),
                    Animations = choices.On("animations"),
                    Effects = choices.On("effects"),
                    Sounds = choices.On("sounds"),
                    SoundsAsWav = choices.Choice("soundFormat") != "WEM",
                    ExcludeSoundKinds = choices.On("music") ? ["music"] : [],
                    ExcludeSoundSets = choices.On("music") ? ["s_bgm_*"] : [],
                };
                var result = await ZoneKitExporter.ExportAsync(game, folder, request, progress, token).ConfigureAwait(false);
                Log($"Zone kit exported: map={map.Key}, folder={result.Folder}, files={result.Files}, bytes={result.Bytes}, skipped={result.Skipped}, " +
                    $"failed steps={result.Failures}, seconds={result.Seconds}.");
                return ExtractionMessages.ZoneKitDone(result);
            }));
    }

    private void SoundExportSetButton_Click(object sender, RoutedEventArgs e)
    {
        if (SoundResultsGrid.SelectedItem is not SoundRow row || OpenExportGame() is not { } game) return;
        var set = row.Set;
        var catalog = _soundCatalog;
        ShowExtraction(new ExtractionJob(
            ExtractionMessages.SoundSetTitle,
            ExtractionMessages.SoundSetExplanation(set),
            [
                new ExtractionOption("format", ExtractionMessages.SoundFormat, Choices: ["WAV", "WEM", "Both"]),
                new ExtractionOption("language", ExtractionMessages.Language, ExtractionMessages.LanguageTip, Choices: ["English", "Korean", "Spanish", "All", "None"]),
                new ExtractionOption("music", ExtractionMessages.LeaveOutMusic, On: !SoundSetExporter.IsMusicSet(set)),
            ],
            ExportManifest.SafeName(set),
            async (folder, choices, progress, token) =>
            {
                var language = choices.Choice("language");
                var result = await SoundSetExporter.ExportAsync(game, new ExportManifest(folder), new SoundSetExportRequest
                {
                    Sets = [set],
                    Format = choices.Choice("format") switch { "WEM" => SoundExportFormat.Wem, "Both" => SoundExportFormat.Both, _ => SoundExportFormat.Wav },
                    Languages = language switch { "Korean" => ["ko"], "Spanish" => ["es"], "None" => [], "All" => null, _ => ["en"] },
                    AllLanguages = language == "All",
                    ExcludeKinds = choices.On("music") ? SoundKinds.Music : SoundKinds.None,
                    Catalog = catalog,
                }, progress, token).ConfigureAwait(false);
                Log($"Sound set exported: set={set}, folder={folder}, clips={result.Clips}, left out={result.ClipsLeftOut}, failures={result.Failures}.");
                return ExtractionMessages.SoundSetDone(result);
            }));
    }

    // Shown only for the rows they apply to: an effect, or an animation set or skeletal mesh.
    private void UpdateLibraryExtractionActions(LibraryAssetRow? row)
    {
        LibraryExportEffectButton.Visibility = row is not null && IsParticleRow(row) ? Visibility.Visible : Visibility.Collapsed;
        LibraryExportAnimationsButton.Visibility = row is not null && IsAnimationRow(row) ? Visibility.Visible : Visibility.Collapsed;
    }

    private static bool IsAnimationRow(LibraryAssetRow row) =>
        row.ClassName.Equals("AnimSet", StringComparison.OrdinalIgnoreCase) || row.ClassName.Equals("AnimSequence", StringComparison.OrdinalIgnoreCase) ||
        row.ClassName.Equals("SkeletalMesh", StringComparison.OrdinalIgnoreCase);

    private void LibraryExportEffectButton_Click(object sender, RoutedEventArgs e)
    {
        if (LibraryGrid.SelectedItem is not LibraryAssetRow row || !IsParticleRow(row) || OpenExportGame() is not { } game) return;
        var system = $"{row.PackageAlias}.{row.ObjectName}";
        ShowExtraction(new ExtractionJob(
            ExtractionMessages.EffectTitle,
            ExtractionMessages.EffectExplanation(system),
            [
                new ExtractionOption("textures", ExtractionMessages.TextureFormat, ExtractionMessages.TextureFormatTip, Choices: ["DDS", "PNG", "TGA"]),
                new ExtractionOption("package", ExtractionMessages.WholeEffectPackage(row.PackageAlias), On: false),
            ],
            ExportManifest.SafeName(row.ObjectName),
            async (folder, choices, progress, token) =>
            {
                var manifest = new ExportManifest(folder);
                var textures = new ExportTextures(manifest, game.Protection, game.Tool);
                var request = choices.On("package") ? new EffectExportRequest { Packages = [row.PackageAlias] } : new EffectExportRequest { Systems = [system] };
                var result = await EffectExport.ExportAsync(game, manifest, textures, request, Format(choices.Choice("textures")), progress, token).ConfigureAwait(false);
                manifest.Save();
                Log($"Effect data exported: {system}, folder={folder}, systems={result.Systems.Count}, problems={result.Problems.Count}.");
                return ExtractionMessages.EffectDone(result);
            }));
    }

    private void LibraryExportAnimationsButton_Click(object sender, RoutedEventArgs e)
    {
        if (LibraryGrid.SelectedItem is not LibraryAssetRow row || !IsAnimationRow(row) || OpenExportGame() is not { } game) return;
        var package = row.PackageAlias;
        var isSet = row.ClassName.Equals("AnimSet", StringComparison.OrdinalIgnoreCase);
        ShowExtraction(new ExtractionJob(
            ExtractionMessages.AnimationsTitle,
            ExtractionMessages.AnimationsExplanation(package),
            [
                new ExtractionOption("only", ExtractionMessages.OnlyThisSet(row.ObjectName), On: isSet),
                new ExtractionOption("meshes", ExtractionMessages.WithMeshes, On: !isSet),
                new ExtractionOption("gltf", ExtractionMessages.AnimationGltf),
            ],
            ExportManifest.SafeName(package),
            async (folder, choices, progress, token) =>
            {
                var manifest = new ExportManifest(folder);
                string message;
                if (choices.On("meshes"))
                {
                    var kit = await CharacterKitExport.ExportAsync(game, manifest, new CharacterKitRequest { Package = package, AnimationGltf = choices.On("gltf") },
                        progress, token).ConfigureAwait(false);
                    message = ExtractionMessages.CharacterDone(kit);
                }
                else
                {
                    var request = choices.On("only") && isSet
                        ? new AnimationExportRequest { Sets = [$"{package}.{row.ObjectName}"], Gltf = choices.On("gltf") }
                        : new AnimationExportRequest { Packages = [package], Gltf = choices.On("gltf") };
                    var result = await AnimationExport.ExportAsync(game, manifest, request, progress, token).ConfigureAwait(false);
                    message = ExtractionMessages.AnimationsDone(result);
                }
                manifest.Save();
                Log($"Animations exported: package={package}, folder={folder}. {message}");
                return message;
            }));
    }

    private static ExportTextureFormat Format(string choice) => choice switch
    {
        "PNG" => ExportTextureFormat.Png,
        "TGA" => ExportTextureFormat.Tga,
        _ => ExportTextureFormat.Dds,
    };
}

/// <summary>The words of the export actions, in one place.</summary>
internal static class ExtractionMessages
{
    public const string NoGameFolder = "Choose the game's Packages folder in the Asset Library first; exports read the game's files from there.";

    public const string ZoneKitTitle = "Export Zone Kit";

    public static string ZoneKitExplanation(string map) =>
        $"Gathers everything {map} uses into one folder: its 3D scene (glTF, metres, Y up) with terrain, lights, fog and cube maps, every texture once, " +
        "the characters it sets with their animations, data dumps of its effects for rebuilding them by hand, its cutscenes and its sound sets. " +
        "A list of every file and of anything left out, with the reason, is saved with it. Exporting again into the same folder skips what is already there. " +
        ExtractionText.ReadOnlyNote;

    public const string TextureFormat = "Texture Format";
    public const string TextureFormatTip = "DDS keeps the game's own compressed pictures with every mip level; PNG and TGA are the largest level decoded. The 3D scene always shows PNG.";
    public const string Cutscenes = "Cutscene Sets and Tracks";
    public const string Characters = "Characters and Weapons";
    public const string CharactersTip = "The skeletal meshes the map's levels and cutscenes set.";
    public const string Families = "Each Character's Whole Family";
    public const string FamiliesTip = "Also every other package of each placed character (other bodies, weapons, skeletons, effect packages and skills). Much larger.";
    public const string Animations = "Animations";
    public const string Effects = "Effect Data";
    public const string EffectsTip = "Particle effects as data (every emitter, module and curve) for rebuilding them by hand; not a playable effect.";
    public const string Sounds = "Sound Sets";
    public const string LeaveOutMusic = "Leave Out Music";
    public const string SoundFormat = "Sound Format";

    public const string SoundSetTitle = "Export Sound Set";

    public static string SoundSetExplanation(string set) =>
        $"Saves every clip of the sound set {set} into a folder, named after its sound events, with a list of how the game plays them " +
        "(random and sequence choices, layers, loops, volumes). WAV plays anywhere; WEM is the game's own audio. " + ExtractionText.ReadOnlyNote;

    public const string Language = "Spoken Lines";
    public const string LanguageTip = "Voiced clips exist once per language; sounds without speech are always saved.";

    public static string SoundSetDone(SoundSetExportResult result)
    {
        var text = $"Saved {result.Clips:N0} clips of {result.Events:N0} sounds ({result.FilesWritten:N0} files written, {result.FilesKept:N0} already there).";
        if (result.ClipsLeftOut > 0 || result.SetsLeftOut > 0) text += $" Left out: {result.ClipsLeftOut:N0} clips, each listed with its reason in {ExportManifest.FileName}.";
        if (result.Failures > 0) text += $" {result.Failures:N0} clips failed.";
        return text;
    }

    public const string EffectTitle = "Export Effect Data";

    public static string EffectExplanation(string system) =>
        $"Saves {system} as a data dump for rebuilding it by hand in another program: every emitter, detail level, module and curve as JSON, " +
        "with its materials, textures and meshes once each. It is not a playable effect. " + ExtractionText.ReadOnlyNote;

    public static string WholeEffectPackage(string package) => $"Every Effect in {package}";

    public static string EffectDone(EffectExportResult result)
    {
        var text = $"Saved {result.Systems.Count:N0} effects with {result.Materials.Count:N0} materials, {result.Textures.Count:N0} textures and {result.Meshes.Count:N0} meshes.";
        if (result.NotFound.Count > 0) text += $" {result.NotFound.Count:N0} were not found.";
        if (result.Problems.Count > 0) text += $" Problems: {string.Join("; ", result.Problems.Take(3))}";
        return text;
    }

    public const string AnimationsTitle = "Export Animations";

    public static string AnimationsExplanation(string package) =>
        $"Saves the animation sets of {package} as .psa (written by UModel) and, if chosen, as glTF animations on the skeleton of its mesh (written by Arkive), " +
        "with a list of each set's sequences. " + ExtractionText.ReadOnlyNote;

    public static string OnlyThisSet(string set) => $"Only the Set {set}";
    public const string WithMeshes = "With the Package's Skeletal Meshes (glTF)";
    public const string AnimationGltf = "Also as glTF";

    public static string AnimationsDone(AnimationExportResult result)
    {
        var text = $"Saved {result.Sets.Count(set => set.Psa is not null):N0} animation sets ({result.Sets.Sum(set => set.Sequences):N0} sequences).";
        if (result.Failures > 0) text += $" {result.Failures:N0} parts were not written; see {ExportManifest.FileName}.";
        return text;
    }

    public static string CharacterDone(CharacterKitResult result)
    {
        var text = $"Saved {result.Meshes.Count(mesh => mesh.Gltf.Count > 0):N0} meshes and {result.Animations?.Sets.Count ?? 0:N0} animation sets.";
        if (result.Failures > 0) text += $" {result.Failures:N0} parts were not written; see {ExportManifest.FileName}.";
        return text;
    }

    public static string ZoneKitDone(ZoneKitResult result)
    {
        var text = $"Wrote {result.Files:N0} files ({result.Bytes / (1024d * 1024):N0} MB) in {result.Seconds:N0} s.";
        if (result.Skipped > 0) text += $" {result.Skipped:N0} things were left out; each is listed with its reason in {ExportManifest.FileName}.";
        if (result.Failures > 0)
            text += $" {result.Failures:N0} steps failed: " + string.Join("; ", result.Steps.Where(step => step.Status == "failed").Select(step => $"{step.Name}: {step.Detail}"));
        return text;
    }
}
