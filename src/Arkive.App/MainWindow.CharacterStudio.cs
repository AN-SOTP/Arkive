using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Arkive.Core.Archives;
using Arkive.Core.Discovery;
using Arkive.Core.Mods;
using Arkive.Core.Outfits;
using Arkive.Core.Proportions;
using Arkive.Core.Skills;
using Arkive.Core.Viewer;
using Microsoft.Web.WebView2.Core;

namespace Arkive.App;

public partial class MainWindow
{
    private readonly StudioWardrobe _studio = new();
    private readonly NativeEffectHost _studioNative = new();
    private readonly SemaphoreSlim _studioGate = new(1);
    private readonly TaskCompletionSource _studioReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _studioLoading;
    private CancellationTokenSource? _studioSearch;
    private StudioPiece[] _studioMatches = [];
    private bool _studioUpdating;
    private bool _studioManualHair;
    private bool _studioClosed;
    private string? _studioFamily;
    private int _studioRevision;
    private const string StudioHost = "studio.arkive.local";
    private const string StudioSceneUrl = "https://scenes.arkive.local/";

    private void InitializeStudio()
    {
        StudioClassBox.ItemsSource = new[] { "All classes" };
        StudioClassBox.SelectedIndex = 0;
        UpdateStudioSlots();
        Closed += (_, _) =>
        {
            _studioClosed = true;
            _studioSearch?.Cancel();
            _studioLoading?.Cancel();
            _studioNative.Dispose();
            StudioBrowser.Dispose();
        };
    }

    private void StudioQuery_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _ = SearchStudioAsync();
    }

    private void StudioSearch_Click(object sender, RoutedEventArgs e) => _ = SearchStudioAsync();

    private async Task SearchStudioAsync()
    {
        _studioSearch?.Cancel();
        using var search = _studioSearch = new CancellationTokenSource();
        try
        {
            var query = StudioQuery.Text.Trim();
            _studioMatches = [];
            StudioResults.ItemsSource = null;
            if (query.Length == 0 || string.IsNullOrWhiteSpace(_libraryRootPath))
            {
                StudioMatches.Text = query.Length == 0 ? "Enter a name, e.g. Romantic Wear." : "Set up the Asset library first.";
                return;
            }
            StudioMatches.Text = "Searching…";
            await EnsureGameDatabaseAsync("Character Studio");
            var token = search.Token;
            token.ThrowIfCancellationRequested();
            var root = _libraryRootPath;
            var metadata = _gameMetadataIndex;
            var scope = query.Contains('_') || query.Any(char.IsDigit) || metadata is null
                ? PackageIndexSearchScope.ObjectAndInGameName : PackageIndexSearchScope.InGameName;
            var found = await _packageIndexStore.SearchAsync(root, query, "SkeletalMesh", metadata, scope, null,
                resultLimit: 5000, cancellationToken: token);
            token.ThrowIfCancellationRequested();
            var pieces = new List<StudioPiece>();
            foreach (var asset in found.Matches)
            {
                var name = OutfitSwapBodies.StripLocale(asset.ObjectName);
                var slot = StudioWardrobe.SlotOf(name);
                var code = OutfitSwapCode(name);
                var family = _outfitSwapClasses.FirstOrDefault(c => c.Code == code)?.BodyCode ?? OutfitSwapBodies.ClassOf(name)?[3..^1];
                if (slot == StudioSlot.None || family is null) continue;
                var title = asset.GameMetadata.Select(a => a.DisplayName).FirstOrDefault(label => !string.IsNullOrWhiteSpace(label));
                pieces.Add(new StudioPiece(asset, slot, family, title ?? asset.ObjectName));
            }
            _studioMatches = pieces.OrderBy(piece => piece.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(piece => piece.ObjectName, StringComparer.OrdinalIgnoreCase).ToArray();
            FilterStudio();
        }
        catch (OperationCanceledException) when (search.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!search.IsCancellationRequested) StudioMatches.Text = $"Search failed: {ex.Message}";
        }
        finally { if (_studioSearch == search) _studioSearch = null; }
    }

    private void StudioClass_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (StudioResults is not null) FilterStudio();
    }

    private void FilterStudio()
    {
        var pieces = StudioClassBox.SelectedItem is OutfitSwapClass chosen
            ? _studioMatches.Where(piece => OutfitSwapCode(piece.ObjectName) is { } code && chosen.Codes.Contains(code)).ToArray()
            : _studioMatches;
        StudioResults.ItemsSource = pieces;
        StudioMatches.Text = $"{pieces.Length:N0} matching pieces";
    }

    private void StudioResults_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        EquipStudioPiece();
    }

    private void StudioResults_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(StudioResults, source) is ListBoxItem) EquipStudioPiece();
    }

    private void StudioEquip_Click(object sender, RoutedEventArgs e) => EquipStudioPiece();

    private void EquipStudioPiece()
    {
        if (StudioResults.SelectedItem is not StudioPiece piece) return;
        if (_studioAppearance is { } selected && !piece.Family.Equals(selected.Family, StringComparison.OrdinalIgnoreCase))
        {
            StudioStatus.Text = $"Choose a {selected.Label} outfit or clear the preset first.";
            return;
        }
        try { _studio.Equip(piece); }
        catch (InvalidOperationException ex) { StudioStatus.Text = ex.Message; return; }
        if (piece.Slots == StudioSlot.Headwear) _studioManualHair = false;
        UpdateStudioSlots();
        RefreshStudio();
    }

    private sealed record EquippedSlot(StudioSlot Slot, string Name);

    private void UpdateStudioSlots()
    {
        StudioEquipped.ItemsSource = new[] { StudioSlot.Headwear, StudioSlot.Eyewear, StudioSlot.Earrings, StudioSlot.Chest, StudioSlot.Legs }
            .Select(slot => new EquippedSlot(slot, _studio.At(slot) is { } item
                ? item.Slots == StudioSlot.Outfit ? $"↔ {item.Name}" : item.Name : "—")).ToArray();
    }

    private void StudioEquipped_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete) StudioRemove_Click(sender, e);
    }

    private void StudioRemove_Click(object sender, RoutedEventArgs e)
    {
        if (StudioEquipped.SelectedItem is not EquippedSlot slot) return;
        _studio.Remove(slot.Slot);
        if (slot.Slot == StudioSlot.Headwear) StudioHair.IsChecked = true;
        UpdateStudioSlots();
        RefreshStudio();
    }

    private void StudioClear_Click(object sender, RoutedEventArgs e)
    {
        _studio.Remove(StudioSlot.Headwear | StudioSlot.Eyewear | StudioSlot.Earrings | StudioSlot.Outfit);
        StudioHair.IsChecked = true;
        UpdateStudioSlots();
        RefreshStudio();
    }

    private void StudioHair_Click(object sender, RoutedEventArgs e)
    {
        _studioManualHair = true;
        RefreshStudio();
    }

    private void StudioRefresh_Click(object sender, RoutedEventArgs e) => RefreshStudio();

    private void StudioSource_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_studioUpdating || StudioModBox is null || !IsLoaded) return;
        StudioModBox.Visibility = StudioSourceBox.SelectedIndex == (int)StudioSource.Isolated ? Visibility.Visible : Visibility.Collapsed;
        RefreshStudio();
    }

    private void RefreshStudio()
    {
        _studioLoading?.Cancel();
        _studioRevision++;
        StudioSources.ItemsSource = null;
        var mismatch = _studioAppearance is { } appearance && _studio.Family is { } body && body != appearance.Family;
        if (mismatch || (_studioPreset is not null && _studioAppearance is null) ||
            (_studio.At(StudioSlot.Chest) is null && _studioPreset is null) || _umodelBridge is null || string.IsNullOrWhiteSpace(_libraryRootPath))
        {
            StudioEmpty.Text = mismatch ? "This preset doesn’t fit the equipped items. Clear the outfit or change preset." :
                _umodelBridge is null ? "Configure UModel in Settings first." :
                string.IsNullOrWhiteSpace(_libraryRootPath) ? "Set up the Asset library first." :
                _studioPreset is not null ? "Preset preview unavailable. Check the class and game database." :
                "Open a preset or equip a chest piece or full outfit to begin.";
            StudioBrowser.Visibility = Visibility.Collapsed;
            StudioEmpty.Visibility = Visibility.Visible;
            StudioStatus.Text = "Preview only. A full outfit occupies both Chest and Legs.";
            _studioFamily = null;
            _studioNative.Dispose();
            return;
        }
        _ = PreviewStudioAsync(_libraryRootPath, _studio.Family ?? _studioAppearance!.Family, _studio.Pieces.OrderByDescending(p =>
            p.Slots.HasFlag(StudioSlot.Chest)).ToArray(), StudioHair.IsChecked == true, _studioPreset, _studioAppearance);
    }

    private async Task PreviewStudioAsync(string root, string family, StudioPiece[] pieces, bool hair,
        CharacterPreset? preset, CharacterAppearance? appearance)
    {
        using var load = _studioLoading = new CancellationTokenSource();
        var token = load.Token;
        var scratch = Path.Combine(_projectRoot, "cache", "studio", Guid.NewGuid().ToString("N"));
        try
        {
            StudioStatus.Text = "Resolving preview sources…";
            await _studioGate.WaitAsync(token);
            try
            {
                var mode = (StudioSource)StudioSourceBox.SelectedIndex;
                var library = await _arkiveModLibrary.LoadAsync(token);
                token.ThrowIfCancellationRequested();
                if (mode == StudioSource.Isolated)
                {
                    _studioUpdating = true;
                    try
                    {
                        var selected = StudioModBox.SelectedItem as ArkiveModLibraryEntry;
                        var mods = library.Mods.Where(m => m.Manifest.Looks is not null || m.Manifest.Assets.Any(a => a.Kind is
                            UnifiedPackageAssetKind.SkeletalMesh or UnifiedPackageAssetKind.Texture2D or UnifiedPackageAssetKind.MaterialInstanceConstant))
                            .OrderByDescending(m => m.Manifest.Assets.Any(a => pieces.Any(p =>
                                a.Target.ObjectName.Equals(p.ObjectName, StringComparison.OrdinalIgnoreCase))))
                            .ThenBy(m => m.Manifest.Name).ToArray();
                        StudioModBox.ItemsSource = mods;
                        StudioModBox.SelectedItem = mods.FirstOrDefault(m => m.ModId == selected?.ModId) ?? mods.FirstOrDefault();
                    }
                    finally { _studioUpdating = false; }
                }
                var preview = new StudioPreview(library.Mods, mode, (StudioModBox.SelectedItem as ArkiveModLibraryEntry)?.ModId);
                var working = mode == StudioSource.Working ? await Task.Run(() => ArkiveModEditSnapshot.LoadAsync(_arkiveModEdits, token), token) : null;
                var scenes = ModelViewerService();
                var sources = new List<string>();
                var problems = new List<string>();
                var parts = new List<ModelViewerSceneResult>();
                CharacterParts? character = null;
                var archive = _arkiveModContext.LooksFor(library with { GamePackagesDirectory = root })?.Archive;
                if (appearance is not null && preset is not null)
                {
                    if (archive is null) throw new InvalidDataException("Set up the game data path to preview a character.");
                    character = await Task.Run(() => appearance.Read(Path.Combine(Path.GetDirectoryName(archive.ArchivePath)!,
                        "data3.lpk"), token), token);
                    sources.Add($"{appearance.Label} · {preset.Region} · Face {preset.Face} · Hair {preset.Hair}");
                    if (preset.Region == "KOR") sources.Add("Korean selections are resolved against the Western client and may differ.");
                    if (!character.FaceTextures.ContainsKey("var_headbase_diffusetexture_ui"))
                        problems.Add($"No diffuse texture for face {preset.Face}. Using the default.");
                }
                var baseParts = new Dictionary<string, string>();
                var looks = archive is null ? new Dictionary<string, OutfitLook>() :
                    await Task.Run(() => StudioLooks(archive, pieces, preview, sources, problems, token,
                        family, character, baseParts), token);
                token.ThrowIfCancellationRequested();
                if (!_studioManualHair && pieces.FirstOrDefault(piece => piece.Slots == StudioSlot.Headwear) is { } head)
                {
                    hair = !looks.TryGetValue(head.ObjectName, out var headLook) || headLook.Settings != OutfitLooks.HeadwearReplacingHair;
                    StudioHair.IsChecked = hair;
                }
                var requests = pieces.Select(piece => piece.Asset).ToList();
                PackageIndexMatch? faceAsset = null, hairAsset = null;
                foreach (var part in hair ? new[] { "face", "hair" } : ["face"])
                {
                    if (part == "hair" && character is not null && !baseParts.ContainsKey(part))
                    {
                        problems.Add($"Hairstyle {preset!.Hair} unavailable. No substitute shown.");
                        continue;
                    }
                    var name = baseParts.GetValueOrDefault(part) ?? $"pc_{family}_00_{part}_sk";
                    var found = await _packageIndexStore.SearchAsync(root, name, "SkeletalMesh", null,
                        PackageIndexSearchScope.ObjectName, null, resultLimit: 50, cancellationToken: token);
                    if (found.Matches.FirstOrDefault(a => a.ObjectName.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } match)
                    {
                        if (part == "face") faceAsset = match;
                        else hairAsset = match;
                        requests.Add(match);
                    }
                    else problems.Add($"Missing {part}: {name}.");
                }
                if (requests.Count == 0 || (character is not null && faceAsset is null))
                    throw new InvalidDataException($"Character meshes missing for {family}. Check the asset index.");
                ModelViewerRequest? anchor = null;
                foreach (var asset in requests)
                {
                    token.ThrowIfCancellationRequested();
                    StudioStatus.Text = $"Preparing {parts.Count + 1} of {requests.Count} · {asset.ObjectName}…";
                    var clean = await _arkiveModApply.ResolveCleanPackageAsync(asset.SourcePath, token);
                    var catalog = await Task.Run(() => _catalogReader.Read(clean), token);
                    var matches = catalog.Assets.Where(a => a.ClassName.Equals(asset.ClassName, StringComparison.OrdinalIgnoreCase)
                        && a.ObjectName.Equals(asset.ObjectName, StringComparison.OrdinalIgnoreCase)).ToArray();
                    var export = matches.Length == 1 ? matches[0] : matches.SingleOrDefault(a => a.ExportIndex - 1 == asset.ExportIndex);
                    if (export is null) throw new InvalidDataException($"Rebuild the asset index to locate {asset.ObjectName}.");
                    var request = new ModelViewerRequest(clean, asset.PackageAlias, root, export.ExportIndex - 1, export.SerialOffset,
                        export.SerialSize, export.ClassName, export.ObjectName);
                    anchor ??= request;
                    var result = await Task.Run(() => scenes.PrepareAsync(request, null, token), token);
                    if (looks.TryGetValue(asset.ObjectName, out var look) && look.Materials.Count > 0 &&
                        !look.Materials.Select(OutfitLooks.ObjectName).SequenceEqual(result.Scene.Materials.Select(m => m.Name), StringComparer.OrdinalIgnoreCase))
                    {
                        var materials = new List<ModelViewerRequest>();
                        foreach (var path in look.Materials)
                        {
                            if (await StudioResourceAsync(root, path, token) is not { } material) break;
                            materials.Add(material);
                        }
                        if (materials.Count == look.Materials.Count && materials.Count == result.Scene.Materials.Count)
                        {
                            request = request with { LookMaterials = materials };
                            result = await Task.Run(() => scenes.PrepareAsync(request, null, token), token);
                            problems.AddRange(result.Scene.Diagnostics.Where(d => d.StartsWith("Look material ", StringComparison.Ordinal)));
                        }
                        else problems.Add($"{asset.ObjectName}: could not resolve all item materials. Using mesh materials.");
                    }
                    if (character is not null && asset == faceAsset)
                    {
                        var textures = new List<ModelViewerRequest>();
                        var local = catalog.Assets.Where(a => a.ClassName.Equals("Texture2D", StringComparison.OrdinalIgnoreCase))
                            .ToLookup(a => a.ObjectName, StringComparer.OrdinalIgnoreCase);
                        character = character.ResolveCosmetics(local.SelectMany(g => g).Select(a => a.ObjectName));
                        foreach (var path in character.FaceTextures.Values.Distinct(StringComparer.OrdinalIgnoreCase))
                        {
                            if (result.Scene.Textures.Any(t => t.Name.Equals(OutfitLooks.ObjectName(path), StringComparison.OrdinalIgnoreCase))) continue;
                            if (!path.Contains('.') && local[path].Count() == 1)
                            {
                                var tex = local[path].First();
                                textures.Add(new(clean, asset.PackageAlias, root, tex.ExportIndex - 1, tex.SerialOffset,
                                    tex.SerialSize, tex.ClassName, tex.ObjectName));
                            }
                            else if (await StudioResourceAsync(root, path, token, texture: true) is { } texture)
                                textures.Add(texture);
                        }
                        if (textures.Count > 0)
                        {
                            request = request with { LookTextures = textures };
                            result = await Task.Run(() => scenes.PrepareAsync(request, null, token), token);
                        }
                    }
                    var bindings = preview.Bind(result.Scene, ArkiveModObjectPath.IfAmbiguous(catalog.Assets, export));
                    var edits = await preview.ReadAsync(_arkiveModLibrary, bindings, scratch, working, problems, token);
                    if (character is not null && preset is not null)
                        edits = StudioPreview.WithAppearance(result.Scene, edits, preset, character, asset == hairAsset, sources, problems,
                            outfit: asset != faceAsset && asset != hairAsset);
                    if (!edits.IsEmpty)
                    {
                        result = await Task.Run(() => scenes.PrepareAsync(request, edits, null, token), token);
                        sources.AddRange(result.Scene.Edits?.Applied.Where(x => x.StartsWith("Face ·", StringComparison.Ordinal)) ?? []);
                        problems.AddRange(result.Scene.Edits?.Problems ?? []);
                    }
                    sources.Add($"{asset.ObjectName} · {bindings.FirstOrDefault(b => b.Target.Key.Kind == UnifiedPackageAssetKind.SkeletalMesh)?.Winner?.ModName ?? "Original mesh"}");
                    foreach (var binding in bindings)
                    {
                        var target = binding.Target;
                        sources.Add($"    {target.ObjectName} · {binding.Problem ?? $"{binding.Winner!.ModName} · priority {binding.Winner.Priority}"}");
                    }
                    parts.Add(result);
                }
                var combined = await Task.Run(() => BodyProportionSceneCombiner.Combine(parts, scenes.Cache.RootDirectory), token);
                token.ThrowIfCancellationRequested();
                NativeArena? level = null;
                int yaw = 0;
                if (StudioCreator.IsChecked == true)
                {
                    try { (level, yaw) = await PrepareStudioLevelAsync(token); }
                    catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                    {
                        problems.Add($"Creator scene unavailable: {ex.Message} Using studio lighting.");
                    }
                }
                token.ThrowIfCancellationRequested();
                var framing = pieces.Any(p => p.Slots.HasFlag(StudioSlot.Chest)) ? family : family + ":portrait";
                await ShowStudioAsync(scenes, anchor!, combined.SceneJson, framing, level, yaw, token);
                token.ThrowIfCancellationRequested();
                var warnings = problems.Distinct().ToArray();
                StudioSources.ItemsSource = warnings.Concat(sources.Distinct()).ToArray();
                StudioStatus.Text = $"Preview only · {parts.Count} pieces" +
                    (level is not null ? " · Creator scene (partial scenery and lighting)" : "") +
                    (mode == StudioSource.Working ? " · Working copies of saved, enabled assets only" : "") +
                    (warnings.Length > 0 ? $" · {warnings[0]} See Preview sources." : "");
            }
            finally { _studioGate.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (token.IsCancellationRequested) return;
            StudioStatus.Text = $"Could not show this look: {ex.Message}";
            StudioEmpty.Text = "Check the preview sources and refresh.";
            StudioBrowser.Visibility = Visibility.Collapsed;
            StudioEmpty.Visibility = Visibility.Visible;
            Log($"Character Studio failed: {ex}");
        }
        finally
        {
            if (_studioLoading == load) _studioLoading = null;
            try { if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log($"Studio scratch cleanup: {ex.Message}"); }
        }
    }

    private static Dictionary<string, OutfitLook> StudioLooks(OutfitLookArchive archive, StudioPiece[] pieces,
        StudioPreview preview, List<string> sources, List<string> problems, CancellationToken token,
        string family, CharacterParts? character, Dictionary<string, string> baseParts)
    {
        var results = new Dictionary<string, OutfitLook>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var stream = File.OpenRead(archive.GameArchivePath());
            var entries = LostArkDataArchive.ReadEntries(stream, token);
            if (character is not null)
            {
                foreach (var part in new[] { "face", "hair" })
                {
                    var stem = $"pc_{family}_00_{part}";
                    var reference = part == "hair" ? character.HairReference : $"EFDLItem_{stem}.{stem}";
                    if (reference is null) continue;
                    var look = CharacterParts.Look(stream, entries, reference);
                    if (part == "face" && look is null)
                        look = CharacterParts.Look(stream, entries, $"EFDLItem_PC_{family}_Face.PC_{family}_Face");
                    if (look is null) continue;
                    var mesh = OutfitLooks.ObjectName(look.Mesh);
                    baseParts[part] = mesh;
                    results[mesh] = preview.ResolveLook(look, sources, problems);
                }
            }
            foreach (var piece in pieces)
            {
                var name = piece.ObjectName;
                var looks = OutfitLooks.ForMesh(stream, entries, name, token);
                var own = looks.FirstOrDefault(look => OutfitLooks.Variant(look.Entry, name).Length == 0) ?? looks.FirstOrDefault();
                if (own != null) results[name] = preview.ResolveLook(own, sources, problems);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            problems.Add($"Item settings unavailable: {ex.Message}");
        }
        return results;
    }

    private async Task<ModelViewerRequest?> StudioResourceAsync(string root, string material, CancellationToken token, bool texture = false)
    {
        var path = OutfitLooks.InnerPath(material);
        var split = path.IndexOf('.');
        if (texture && split < 0)
        {
            var matches = await _packageIndexStore.SearchAsync(root, path, "Texture", null,
                PackageIndexSearchScope.ObjectName, null, resultLimit: 50, cancellationToken: token);
            var exact = matches.Matches.Where(m => m.ObjectName.Equals(path, StringComparison.OrdinalIgnoreCase)
                && m.ClassName.Equals("Texture2D", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (exact.Length != 1) return null;
            var source = exact[0];
            var original = await _arkiveModApply.ResolveCleanPackageAsync(source.SourcePath, token);
            var owner = await Task.Run(() => _catalogReader.Read(original), token);
            var export = owner.Assets.SingleOrDefault(a => a.ClassName.Equals(source.ClassName, StringComparison.OrdinalIgnoreCase)
                && a.ObjectName.Equals(path, StringComparison.OrdinalIgnoreCase));
            return export is null ? null : new(original, source.PackageAlias, root, export.ExportIndex - 1,
                export.SerialOffset, export.SerialSize, export.ClassName, export.ObjectName);
        }
        if (split <= 0) return null;
        var package = path[..split];
        var files = await _packageIndexStore.PackageFilesByAliasAsync(root, _gameMetadataIndex, token);
        if (files?.GetValueOrDefault(package) is not { } file) return null;
        var clean = await _arkiveModApply.ResolveCleanPackageAsync(file, token);
        var catalog = await Task.Run(() => _catalogReader.Read(clean), token);
        var entry = ArkiveModObjectPath.Select(catalog.Assets, path[(split + 1)..])
            .FirstOrDefault(a => texture ? a.ClassName.Equals("Texture2D", StringComparison.OrdinalIgnoreCase)
                : a.ClassName.StartsWith("Material", StringComparison.OrdinalIgnoreCase));
        return entry is null ? null : new(clean, package, root, entry.ExportIndex - 1, entry.SerialOffset, entry.SerialSize,
            entry.ClassName, entry.ObjectName);
    }

    private async Task<(NativeArena, int)> PrepareStudioLevelAsync(CancellationToken token)
    {
        var key = $"lv_lobby_ingamewallpaper_0{StudioSceneBox.SelectedIndex + 1}";
        var map = new ZoneMap(key, [new GameZone(0, "Character creation", [key])], [key]);
        StudioStatus.Text = "Preparing the character creation level…";
        await _arenaBuild.WaitAsync(token);
        try
        {
            var progress = new ArenaProgress(p =>
            {
                if (!token.IsCancellationRequested && _studioLoading?.Token == token)
                    StudioStatus.Text = $"Creator scene · {p.Stage} {p.Completed}/{p.Total}";
            });
            var (directory, scene) = await BuildZoneSceneAsync(map, progress, token, bossArena: true);
            if (scene.Meshes.Count == 0 || scene.Environments.Count == 0 || scene.Focus.Length != 3)
                throw new InvalidDataException("The creator level is incomplete.");
            var files = await _packageIndexStore.PackageFilesByAliasAsync(_libraryRootPath!, _gameMetadataIndex, token);
            if (files?.GetValueOrDefault(key) is not { } level) throw new InvalidDataException("Creator package missing.");
            var (origin, yaw) = await Task.Run(() =>
            {
                var catalog = _catalogReader.Read(level);
                var spawn = catalog.Assets.Single(a => a.ClassName.Equals("EFPlayerStart", StringComparison.OrdinalIgnoreCase));
                if (spawn.SerialSize is <= 0 or > 1048576) throw new InvalidDataException("Invalid player start.");
                using var stream = new LogicalPackageStream(catalog.Summary, _protectionProvider);
                stream.Position = spawn.SerialOffset;
                var data = new byte[spawn.SerialSize];
                stream.ReadExactly(data);
                var fields = LevelProperties.Read(data, catalog.Names, out _);
                var point = fields?.Vector("location")
                    ?? throw new InvalidDataException("Missing player start.");
                return (new System.Numerics.Vector3(point.X, point.Z, point.Y) * .01f, fields?.Rotator("rotation")?.Yaw ?? 0);
            }, token);
            return (new NativeArena(scene, directory, new(0, 0, origin)), yaw);
        }
        finally { _arenaBuild.Release(); }
    }

    private void StudioPost(object message)
    {
        if (!_studioClosed) StudioBrowser.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(message));
    }

    private async Task ShowStudioAsync(ModelViewerSceneService scenes, ModelViewerRequest anchor, string json,
        string family, NativeArena? level, int yaw, CancellationToken token)
    {
        StudioBrowser.Visibility = Visibility.Visible;
        StudioEmpty.Visibility = Visibility.Collapsed;
        if (StudioBrowser.CoreWebView2 is null)
        {
            var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(_projectRoot, "cache", "webview2"));
            token.ThrowIfCancellationRequested();
            await StudioBrowser.EnsureCoreWebView2Async(environment);
            if (_studioClosed) return;
            var core = StudioBrowser.CoreWebView2 ?? throw new InvalidOperationException("The viewer did not start.");
            core.Settings.AreDevToolsEnabled = core.Settings.AreDefaultContextMenusEnabled = core.Settings.IsStatusBarEnabled = false;
            core.SetVirtualHostNameToFolderMapping(StudioHost, Path.Combine(AppContext.BaseDirectory, "Viewer"), CoreWebView2HostResourceAccessKind.DenyCors);
            core.SetVirtualHostNameToFolderMapping("scenes.arkive.local", scenes.Cache.RootDirectory, CoreWebView2HostResourceAccessKind.Allow);
            ViewerTheme.Connect(this, core);
            core.NewWindowRequested += (_, args) => args.Handled = true;
            core.WebMessageReceived += (_, args) =>
            {
                if (args.Source != $"https://{StudioHost}/index.html" || _studioClosed) return;
                using var message = JsonDocument.Parse(args.WebMessageAsJson);
                var value = message.RootElement;
                if (_studioNative.Handle(core, value) || !value.TryGetProperty("type", out var type)) return;
                switch (type.GetString())
                {
                    case "ready": _studioReady.TrySetResult(); break;
                    case "screenshot":
                        ModelViewerWindow.SaveScreenshot(this, Log, value.GetProperty("dataUrl").GetString(), value.GetProperty("name").GetString());
                        break;
                    case "error":
                        StudioStatus.Text = value.TryGetProperty("message", out var error) ? error.GetString() : "Studio viewer failed.";
                        break;
                    case "loaded": StudioPost(new { type = "nativeReady", available = _studioNative.Available }); break;
                }
            };
            core.Navigate($"https://{StudioHost}/index.html");
        }
        await _studioReady.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
        await _studioNative.PrepareModelAsync(scenes, anchor, json, scenes.Cache.RootDirectory, token, arena: level);
        var keep = family == _studioFamily;
        _studioFamily = family;
        StudioBrowser.CoreWebView2?.PostWebMessageAsJson(
            $"{{\"type\":\"load\",\"studioYaw\":{yaw},\"theme\":\"{(_effectiveAppearanceTheme == "Light" ? "light" : "dark")}\",\"keepView\":{(keep ? "true" : "false")}," +
            $"\"nativeHandshake\":true,\"remember\":false,\"hasEdits\":false,\"baseUrl\":\"{StudioSceneUrl}\",\"scene\":{json}}}");
        _ = OfferStudioOptionsAsync(scenes, anchor, _studioRevision, level);
    }

    private async Task OfferStudioOptionsAsync(ModelViewerSceneService scenes, ModelViewerRequest anchor, int revision, NativeArena? level)
    {
        try
        {
            var environments = level is null ? await FindViewerEnvironmentsAsync(CancellationToken.None)
                : await ZoneEnvironmentsAsync([level.Lighting.Cubemap], CancellationToken.None);
            if (_studioClosed || revision != _studioRevision) return;
            if (environments is not null) StudioPost(ModelViewerWindow.EnvironmentMessage(scenes.Cache.RootDirectory, environments));
            if (level != null)
                StudioPost(new { type = "studioReflection", name = level.Lighting.Cubemap, angle = level.Lighting.CubemapAngle });
            var offer = await FindViewerAnimationsAsync(anchor, CancellationToken.None);
            if (offer?.Set is not { } set || _studioClosed || revision != _studioRevision) return;
            var url = StudioSceneUrl + Path.GetRelativePath(scenes.Cache.RootDirectory, set.Directory).Replace('\\', '/') + "/";
            StudioPost(new
            {
                type = "animations", baseUrl = url, animSet = set.AnimSetName, bones = set.Bones,
                restPose = url + offer.RestPoseFile,
                animations = set.Animations.Select(a => new { name = a.Name, group = a.Group, frames = a.Frames, rate = a.Rate, file = a.File }),
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Log($"Studio options unavailable: {ex.Message}"); }
    }
}
