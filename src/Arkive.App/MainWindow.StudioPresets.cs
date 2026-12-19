using System.IO;
using System.Windows;
using System.Windows.Controls;
using Arkive.Core.Outfits;
using Microsoft.Win32;

namespace Arkive.App;

public partial class MainWindow
{
    private CharacterPresetLibrary PresetLibrary => new(_projectRoot);
    private CharacterPreset? _studioPreset;
    private CharacterAppearance? _studioAppearance;
    private string? _studioSavedName;
    private bool _changingPresets;

    private void StudioPresets_Loaded(object sender, RoutedEventArgs e) => PresetAction(() => ListStudioPresets(_studioSavedName));

    private void PresetAction(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            StudioStatus.Text = $"Preset: {ex.Message}";
        }
    }

    private void ListStudioPresets(string? selected)
    {
        var names = PresetLibrary.List();
        _changingPresets = true;
        try
        {
            StudioPresets.ItemsSource = new[] { $"Saved presets ({names.Length})" }.Concat(names).ToArray();
            StudioPresets.SelectedIndex = Array.IndexOf(names, selected) + 1;
        }
        finally { _changingPresets = false; }
    }

    private void StudioPresets_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_changingPresets || StudioPresets.SelectedIndex < 0) return;
        if (StudioPresets.SelectedIndex == 0)
        {
            StudioResetPreset_Click(sender, e);
            return;
        }
        var name = (string)StudioPresets.SelectedItem;
        PresetAction(() => SelectStudioPreset(PresetLibrary.Open(name), name, saved: true));
        if (_studioSavedName != name) PresetAction(() => ListStudioPresets(_studioSavedName));
    }

    private void StudioOpenPreset_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Open a character preset", Filter = "Lost Ark preset (*.cus)|*.cus" };
        if (dialog.ShowDialog(this) == true)
            PresetAction(() => SelectStudioPreset(CharacterPreset.Open(dialog.FileName), Path.GetFileNameWithoutExtension(dialog.FileName)));
    }

    private void SelectStudioPreset(CharacterPreset? preset, string name, bool saved = false)
    {
        _studioPreset = preset;
        _studioSavedName = saved ? name : null;
        StudioPresetName.Text = name;
        StudioPresetName.IsEnabled = StudioSavePreset.IsEnabled = StudioResetPreset.IsEnabled = preset is not null;
        StudioExportPreset.IsEnabled = preset is { Legacy: false };
        StudioRemovePreset.IsEnabled = saved;
        UpdateStudioAppearance();
        if (_studioAppearance is { } body)
        {
            var filter = _outfitSwapClasses.FirstOrDefault(c => c.Code == body.Family);
            if (filter is not null) StudioClassBox.SelectedItem = filter;
        }
        RefreshStudio();
        if (!saved) ListStudioPresets(null);
    }

    private void UpdateStudioAppearance()
    {
        _studioAppearance = null;
        if (_studioPreset is not { } preset)
        {
            StudioPresetInfo.Text = "";
            return;
        }
        var issue = "";
        if (_gameMetadataIndex is null) issue = "Load the game database to preview this preset.";
        else
        {
            try { _studioAppearance = CharacterAppearance.Resolve(preset, _gameMetadataIndex); }
            catch (InvalidDataException ex) { issue = ex.Message; }
        }
        var label = _studioAppearance?.Label ?? $"Class {preset.FamilyId}";
        var voice = preset.Legacy ? "Legacy layout · export unavailable" : $"Voice {preset.Voice}";
        StudioPresetInfo.Text = $"{label} · {preset.Region} · Face {preset.Face} · Hair {preset.Hair} {preset.HairColour} · {voice}   " +
            (issue.Length > 0 ? issue : "Approximate preview · Facial sliders, colours and makeup can differ. Decals and hair gradients aren’t reproduced.");
    }

    private void StudioSavePreset_Click(object sender, RoutedEventArgs e) => PresetAction(() =>
    {
        if (_studioPreset is null) return;
        var name = StudioPresetName.Text.Trim();
        PresetLibrary.Add(name, _studioPreset);
        _studioSavedName = name;
        StudioRemovePreset.IsEnabled = true;
        ListStudioPresets(name);
        StudioStatus.Text = $"Saved {name} in Character Studio. The source file is unchanged.";
    });

    private void StudioRemovePreset_Click(object sender, RoutedEventArgs e) => PresetAction(() =>
    {
        if (_studioSavedName is not { } name || _studioPreset is null) return;
        if (MessageBox.Show(this, $"Remove “{name}” from Character Studio? Only the library copy will be deleted.",
            "Remove saved preset", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        PresetLibrary.Remove(name, _studioPreset);
        _studioSavedName = null;
        StudioRemovePreset.IsEnabled = false;
        ListStudioPresets(null);
        StudioStatus.Text = "Removed the library copy. The preview is still open.";
    });

    private void StudioResetPreset_Click(object sender, RoutedEventArgs e) =>
        PresetAction(() => SelectStudioPreset(null, ""));

    private void StudioExportPreset_Click(object sender, RoutedEventArgs e) => PresetAction(() =>
    {
        if (_studioPreset is not { Legacy: false } preset) return;
        var dialog = new SaveFileDialog
        {
            Title = "Export a Western copy outside the game folder",
            Filter = "Lost Ark preset (*.cus)|*.cus",
            FileName = StudioPresetName.Text.Trim() + " - Western.cus",
            DefaultExt = ".cus",
            OverwritePrompt = false,
        };
        if (dialog.ShowDialog(this) != true) return;
        PresetLibrary.ExportWestern(dialog.FileName, preset);
        StudioStatus.Text = "Exported a USA copy. Only the region tag is set; unavailable options and client compatibility aren’t guaranteed.";
    });
}
