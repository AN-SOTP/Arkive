namespace Arkive.Core.Audio;

/// <summary>
/// The sounds a user marked as favourites, kept by the sound's name. The game's own id for a sound is made from its
/// name, so the name stays the same across game updates, while the ids of its clips and sound banks can change.
/// </summary>
public static class SoundFavourites
{
    public static StringComparer NameComparer => StringComparer.OrdinalIgnoreCase;

    /// <summary>Saved names as a set: blanks dropped, spaces trimmed, each name once whatever its case.</summary>
    public static HashSet<string> Read(IEnumerable<string?>? names) =>
        new((names ?? []).Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name!.Trim()), NameComparer);

    /// <summary>The set in a fixed order for saving.</summary>
    public static string[] ToSaved(IEnumerable<string> names) =>
        Read(names).Order(NameComparer).ToArray();

    /// <summary>Adds the sound when it is not a favourite and removes it when it is; true when it is a favourite now.</summary>
    public static bool Toggle(ISet<string> favourites, string name) =>
        favourites.Remove(name) ? false : favourites.Add(name.Trim());
}
