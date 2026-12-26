namespace Arkive.Core.Mods;

internal static class LaunchCacheCompatibility
{
    // Only migrate the last audited release. A different semantic key (or schema) always misses.
    internal static bool Accepts(string? stored, string requested, string firstKey) =>
        stored == requested || requested == firstKey &&
        stored is "0.9.10" or "0.9.10+8819c611d951022323908014e3ae6b8febea6c08";
}
