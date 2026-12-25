using System.Windows;
using System.Windows.Controls;
using Arkive.Core.Assets;
using Arkive.Core.Discovery;
using Arkive.Core.Mods;

namespace Arkive.App;

public partial class MainWindow
{
    private string? _modContent, _modClass, _modStatus;
    private sealed record ModNames(string[] Classes, string[] Items);
    private Dictionary<string, ModNames>? _modNames;
    private GameAssetMetadataIndex? _modNameIndex;

    private static IEnumerable<string> ModContents(ArkiveModFileManifest manifest)
    {
        foreach (var kind in manifest.Assets.Select(a => a.Kind).Distinct()) yield return AssetTypes.For(kind).Title;
        if (manifest.GameData != null) yield return "Game tables";
        if (manifest.Looks != null) yield return "Item looks";
        if (manifest.NightmareWarnings != null) yield return "Actions";
    }

    private bool MatchesMod(ModLibraryRow row, AssetQuery query)
    {
        var manifest = row.Entry.Manifest;
        if (_modContent != null && !ModContents(manifest).Contains(_modContent)) return false;
        var names = ReferenceEquals(_modNameIndex, _gameMetadataIndex) ? _modNames?.GetValueOrDefault(row.Entry.FileSha256) : null;
        if (_modClass != null && names?.Classes.Contains(_modClass) != true) return false;
        if (_modStatus switch
            {
                "Pending changes" => !row.HasPendingChanges,
                "In game" => !row.HasActiveAssets,
                "Missing file" => !row.Status.FileMissing,
                "Needs game update" => !row.NeedsGameUpdate,
                "Partially applied" => !row.Status.PartiallyApplied,
                "Needs attention" => !row.NeedsAttention,
                _ => false
            }) return false;
        return ModSearchText.Length == 0 || query.Matches(manifest.Name, manifest.Author, row.Group?.Pack?.Name,
            row.FileName, row.AssetNames, names is null ? null : string.Join('\n', names.Items));
    }

    private string ModFilterLabel => string.Join("  ·  ", new[] { _modContent, _modClass, _modStatus }.OfType<string>());

    private void ClearModFilters()
    {
        _modContent = _modClass = _modStatus = null;
        ApplyModSearch();
    }

    private void ModFilters_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { MinWidth = 210 };
        void Options(string title, IEnumerable<string> choices, string? selected, Action<string?> choose)
        {
            var section = new MenuItem { Header = selected == null ? title : $"{title}: {selected}" };
            foreach (var value in choices.Distinct().Order().Prepend(null))
            {
                var item = new MenuItem { Header = value ?? "All", IsChecked = selected == value };
                item.Click += (_, _) => { choose(value); ApplyModSearch(); };
                section.Items.Add(item);
            }
            menu.Items.Add(section);
        }
        Options("Contents", _modLibraryRows.SelectMany(r => ModContents(r.Entry.Manifest)), _modContent, v => _modContent = v);
        Options("Status", ["In game", "Pending changes", "Partially applied", "Needs attention", "Missing file", "Needs game update"], _modStatus, v => _modStatus = v);
        if (_modNames != null && ReferenceEquals(_modNameIndex, _gameMetadataIndex) &&
            _modLibraryRows.All(row => _modNames.ContainsKey(row.Entry.FileSha256)))
        {
            var classes = _modLibraryRows.SelectMany(row => _modNames[row.Entry.FileSha256].Classes);
            Options("Class", classes, _modClass, v => _modClass = v);
        }
        else
        {
            var lookup = new MenuItem { Header = "Look up classes and outfit names…" };
            lookup.Click += async (_, _) => await LookupModNamesAsync();
            menu.Items.Add(lookup);
        }
        menu.Items.Add(new Separator());
        var clear = new MenuItem { Header = "Clear filters", IsEnabled = ModFilterLabel.Length > 0 };
        clear.Click += (_, _) => ClearModFilters();
        menu.Items.Add(clear);
        OpenActionsMenu(ModFilterButton, menu);
    }

    private async Task LookupModNamesAsync()
    {
        ModFilterButton.IsEnabled = false;
        try
        {
            if (!await EnsureGameDatabaseAsync("mod class and outfit filters") || _gameMetadataIndex is not { } index)
            {
                ModLibraryStatusText.Text = "Load a game database in Library setup to search by class and outfit.";
                return;
            }
            var mods = _modLibraryRows.Select(r => r.Entry).DistinctBy(m => m.FileSha256).ToArray();
            var lookup = await Task.Run(() => mods.ToDictionary(m => m.FileSha256, m =>
            {
                var hits = m.Manifest.Assets.Select(a => a.Target)
                    .SelectMany(a => index.Find(a.PackageAlias, a.PhysicalPackageName, a.ObjectName))
                    .Where(a => a.EntityType == "Item").ToArray();
                return new ModNames(hits.Select(a => a.Archetype).OfType<string>().Distinct()
                    .Select(GameClassNames.Label).ToArray(), hits.Select(a => a.DisplayName).Distinct().ToArray());
            }));
            if (!ReferenceEquals(index, _gameMetadataIndex)) return;
            _modNames = lookup;
            _modNameIndex = index;
            ApplyModSearch();
            ModLibraryStatusText.Text = $"{lookup.Values.Count(v => v.Items.Length > 0)} linked mods. Search by item name or filter by class.";
            if (ModFilterButton.IsVisible) ModFilters_Click(ModFilterButton, new());
        }
        catch (Exception ex) when (ArkiveModApplyService.IsOperational(ex))
        {
            ModLibraryStatusText.Text = $"Could not look up mod names: {ex.Message}";
        }
        finally { ModFilterButton.IsEnabled = true; }
    }
}
