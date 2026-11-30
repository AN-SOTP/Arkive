namespace Arkive.Core.Textures;

/// <summary>
/// The game draws a picture no larger than its group allows, whatever size the file holds. Outfit pictures are in the
/// character groups, which stop at 1024; the few outfit pictures the game itself keeps at 2048 (Gunner outfit 245a's
/// upper body, one of Female Warrior outfit 217's) are in the world-extend groups instead, so a mod's enlarged outfit
/// picture takes the same group.
/// <para>
/// Work in progress: this follows what the game's files store, and the first look in game (2026-11-30, a suit redrawn
/// at 2048 on three picture sets) showed no visible gain over 1024. The group change is harmless there, but whether
/// it ever makes a picture sharper is not established.
/// </para>
/// </summary>
public static class TextureDrawGroups
{
    /// <summary>The largest size the game keeps in the groups <see cref="Larger"/> names (surveyed 2026-11-29).</summary>
    public const int LargerLimit = 2048;

    /// <summary>The group that draws <paramref name="group"/>'s pictures at up to 2048, or null when Arkive knows none.</summary>
    public static string? Larger(string? group) => group?.ToLowerInvariant() switch
    {
        "texturegroup_character" => "texturegroup_worldextend",
        "texturegroup_characternormalmap" => "texturegroup_worldextendnormalmap",
        _ => null,
    };
}
