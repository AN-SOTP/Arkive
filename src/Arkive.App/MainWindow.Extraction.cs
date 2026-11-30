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

    public static string ZoneKitDone(ZoneKitResult result)
    {
        var text = $"Wrote {result.Files:N0} files ({result.Bytes / (1024d * 1024):N0} MB) in {result.Seconds:N0} s.";
        if (result.Skipped > 0) text += $" {result.Skipped:N0} things were left out; each is listed with its reason in {ExportManifest.FileName}.";
        if (result.Failures > 0)
            text += $" {result.Failures:N0} steps failed: " + string.Join("; ", result.Steps.Where(step => step.Status == "failed").Select(step => $"{step.Name}: {step.Detail}"));
        return text;
    }
}
