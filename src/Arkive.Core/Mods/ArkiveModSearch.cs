using Arkive.Core.Discovery;

namespace Arkive.Core.Mods;

/// <summary>
/// The Mods list's search box. A mod matches when every word typed is in its name, author, pack or filename, ignoring case, and
/// a word starting with - leaves out the mods that contain it, as in the other search boxes.
/// </summary>
public static class ArkiveModSearch
{
    public static bool Matches(string query, ArkiveModFileManifest manifest, ArkiveModPack? pack = null, string? fileName = null) =>
        Matches(new AssetQuery(query), manifest, pack, fileName);

    public static bool Matches(AssetQuery query, ArkiveModFileManifest manifest, ArkiveModPack? pack = null, string? fileName = null) =>
        query.Matches(manifest.Name, manifest.Author, pack?.Name, fileName);
}
