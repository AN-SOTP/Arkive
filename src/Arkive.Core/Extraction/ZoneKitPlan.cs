using System.Text.RegularExpressions;

namespace Arkive.Core.Extraction;

/// <summary>What a zone kit holds, found from the map before anything is written.</summary>
public sealed record ZoneKitPlan(
    IReadOnlyList<ZoneLevelSet> Maps,
    IReadOnlyList<string> Characters,
    IReadOnlyList<string> EffectPackages,
    IReadOnlyList<string> ActionFiles,
    IReadOnlyList<string> SoundSets,
    IReadOnlyList<string> Notes);

/// <summary>
/// Finds what belongs with a map: the characters it sets in its levels and cutscenes (and the ones asked for by name),
/// each with the packages of its family (its other bodies, weapons, skeleton, trails, animations and effects), and
/// the sound sets any of those packages play from.
/// </summary>
public static partial class ZoneKitPlanner
{
    /// <summary>
    /// A character package's family name: mn_xxxx_00 is family xxxx, so mn_xxxx_02, wp_mn_xxxx_01, sk_mn_xxxx_00,
    /// mn_xxxx_00_ani and fx_mn_xxxx_00_k all belong with it.
    /// </summary>
    public static string? Family(string package) =>
        FamilyName().Match(package.ToLowerInvariant()) is { Success: true } match ? match.Groups["family"].Value : null;

    /// <summary>The character packages (bodies, weapons, skeletons, animations, trails) of a family, sorted.</summary>
    public static IReadOnlyList<string> CharacterPackages(IEnumerable<string> packages, string family) =>
        packages.Select(alias => alias.ToLowerInvariant())
            .Where(alias => Regex.IsMatch(alias, $"^(mn|wp_mn|sk_mn)_{Regex.Escape(family)}_", RegexOptions.CultureInvariant) &&
                            !alias.EndsWith("_animnotify_trails", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    /// <summary>The effect packages of a family (fx_mn_xxxx_*, and the weapon trails mn_xxxx_*_animnotify_trails), sorted.</summary>
    public static IReadOnlyList<string> EffectPackagesOf(IEnumerable<string> packages, string family) =>
        packages.Select(alias => alias.ToLowerInvariant())
            .Where(alias => alias.StartsWith($"fx_mn_{family}_", StringComparison.Ordinal) ||
                            (alias.StartsWith($"mn_{family}_", StringComparison.Ordinal) && alias.EndsWith("_animnotify_trails", StringComparison.Ordinal)))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    /// <summary>
    /// The skill files a character plays from: data3's Action files are named after the character package in capitals
    /// (mn_xxxx_00 plays MN_XXXX_00). Weapons, skeletons, animations and trails have none of their own.
    /// </summary>
    public static IReadOnlyList<string> ActionFilesOf(IEnumerable<string> characters) =>
        characters.Where(alias => alias.StartsWith("mn_", StringComparison.Ordinal) && !alias.Contains("_ani", StringComparison.Ordinal) &&
                                  !alias.Contains("animnotify", StringComparison.Ordinal))
            .Select(alias => alias.ToUpperInvariant()).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>The sound sets the given packages play from: the packages their sound events are imported from.</summary>
    public static IReadOnlyList<string> SoundSetsUsed(ExportGame game, IEnumerable<string> packages, CancellationToken cancellationToken = default)
    {
        var sets = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var alias in packages.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (game.PackageFile(alias) is not { } path) continue;
            Assets.AssetCatalog catalog;
            try
            {
                catalog = game.Catalog(path);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException)
            {
                continue;
            }
            for (var index = 0; index < catalog.Imports.Count; index++)
            {
                var import = catalog.Imports[index];
                if (!import.ClassName.Resolve(catalog.Names).Equals("AkEvent", StringComparison.OrdinalIgnoreCase)) continue;
                var outer = import;
                for (var guard = 0; outer.OuterIndex < 0 && -outer.OuterIndex <= catalog.Imports.Count && guard < 16; guard++)
                    outer = catalog.Imports[-outer.OuterIndex - 1];
                if (!ReferenceEquals(outer, import)) sets.Add(outer.ObjectName.Resolve(catalog.Names).ToLowerInvariant());
            }
        }
        // A level package also holds its own sound events; its own name is not a sound set.
        sets.RemoveWhere(set => packages.Contains(set, StringComparer.OrdinalIgnoreCase) && !set.StartsWith("s_", StringComparison.Ordinal));
        return sets.ToArray();
    }

    /// <summary>
    /// Plans a kit for maps already found. Characters are whole packages: those named in <paramref name="characters"/>
    /// and every package of each family in <paramref name="families"/> (and of the named characters' families when
    /// <paramref name="widen"/> is true), with their effect packages and skill files. The skeletal meshes the levels
    /// set (<paramref name="placedSkeletalMeshes"/>) are kept as single meshes, since a cast member's package may hold
    /// many other bodies. Sound sets are those any of these packages play from, and those named.
    /// </summary>
    public static ZoneKitPlan Plan(ExportGame game, IReadOnlyList<ZoneLevelSet> maps, IEnumerable<string> placedSkeletalMeshes, IEnumerable<string> characters,
        IEnumerable<string> families, IEnumerable<string> soundSets, bool widen = true, CancellationToken cancellationToken = default)
    {
        var notes = new List<string>();
        var all = game.PackageFiles.Keys.ToArray();
        var named = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var name in characters.Select(name => name.ToLowerInvariant()))
        {
            if (game.PackageFile(name) is null) notes.Add($"The game has no package {name}; it is left out.");
            else named.Add(name);
        }
        var familyNames = new SortedSet<string>(families.Select(name => name.ToLowerInvariant()), StringComparer.Ordinal);
        if (widen) familyNames.UnionWith(named.Select(Family).OfType<string>());
        var characterPackages = new SortedSet<string>(named, StringComparer.Ordinal);
        var effects = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var family in familyNames)
        {
            var members = CharacterPackages(all, family);
            if (members.Count == 0) notes.Add($"The game has no character packages of the family {family}.");
            characterPackages.UnionWith(members);
            effects.UnionWith(EffectPackagesOf(all, family));
        }
        var actions = ActionFilesOf(characterPackages);
        var levels = maps.SelectMany(map => map.Levels);
        var placedPackages = placedSkeletalMeshes.Select(key => key[..Math.Max(0, key.IndexOf('.'))]).Where(alias => alias.Length > 0);
        var sounds = new SortedSet<string>(SoundSetsUsed(game, levels.Concat(characterPackages).Concat(effects).Concat(placedPackages), cancellationToken),
            StringComparer.Ordinal);
        foreach (var set in soundSets.Select(name => name.ToLowerInvariant()))
        {
            if (game.PackageFile(set) is null) notes.Add($"The game has no sound set {set}; it is left out.");
            else sounds.Add(set);
        }
        if (familyNames.Count > 0) notes.Add($"Character families: {string.Join(", ", familyNames)}.");
        return new ZoneKitPlan(maps, characterPackages.ToArray(), effects.ToArray(), actions, sounds.ToArray(), notes);
    }

    /// <summary>The skeletal meshes a map's levels set (package.object keys), read from the levels without exporting anything.</summary>
    public static IReadOnlyList<string> PlacedSkeletalMeshes(ExportGame game, ZoneLevelSet map, CancellationToken cancellationToken = default)
    {
        var found = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var level in map.Levels)
        {
            using var package = game.OpenPackage(level);
            if (package is null) continue;
            foreach (var item in ZoneLevelReader.Read(package, map.IsCutscene(level), cancellationToken).Objects)
                foreach (var reference in item.References.Where(reference => reference.Role == "skeletalMesh"))
                    found.Add(reference.Target.Key);
        }
        return found.ToArray();
    }

    [GeneratedRegex(@"^(?:wp_|sk_|fx_)?mn_(?<family>[a-z0-9]+)_", RegexOptions.CultureInvariant)]
    private static partial Regex FamilyName();
}
