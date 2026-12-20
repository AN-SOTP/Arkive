using static Arkive.Core.Outfits.OutfitSwapPlanner;

namespace Arkive.Core.Outfits;

/// <summary>Effects must agree across an atlas because its tiles share one set of parameters.</summary>
public static class OutfitSwapEffects
{
    private static readonly string[] GlowScalars = ["emissive_intensity", "emissive_intensitymin", "emissive_flicker_speed"];
    private static bool Active(OutfitSwapMaterial m, Role role) =>
        Texture(m, role) is { } map && (m.Scalars.TryGetValue(role == Role.Emissive ? "emissive_intensity" : "fx_panning_intensity", out var value)
            ? value != 0 : map.StartsWith("pc_", StringComparison.OrdinalIgnoreCase));

    public static bool CanRepaint(IEnumerable<OutfitSwapPiece> targets) => targets.Any(p =>
        p.Materials.Any(m => !OutfitSwapBodies.IsSkin(m.Name) && Texture(m, Role.Colour) is { } colour &&
            OutfitSwapBodies.OwnsPicture(p.ObjectName, colour)));

    public static bool PreferOriginal(IEnumerable<OutfitSwapPiece> pieces, IEnumerable<OutfitSwapPiece> targets) =>
        !CanRepaint(targets) || pieces.Any(p =>
        p.Materials.Any(m => !OutfitSwapBodies.IsSkin(m.Name) && p.Mesh.Sections.Any(s => s.Material == m.Slot && s.Triangles.Length > 0) &&
            (m.Translucent || Active(m, Role.Emissive) || Active(m, Role.Panning))));

    private static bool Owned(OutfitSwapMaterial m, string piece, Role role) =>
        Texture(m, role) is { } name && OutfitSwapBodies.OwnsPicture(piece, name);

    internal static int Score(OutfitSwapMaterial? from, OutfitSwapMaterial to, string piece)
    {
        if (from is null) return 0;
        var score = from.ShaderId != null && from.ShaderId == to.ShaderId ? 1 : 0;
        if (Active(from, Role.Emissive) && Owned(to, piece, Role.Emissive)) score += 4;
        if (CanScroll([from], to, piece)) score += 2;
        return score;
    }

    internal static bool CanScroll(IReadOnlyList<OutfitSwapMaterial> layers, OutfitSwapMaterial to, string piece)
    {
        if (layers.Count != 1) return false;
        var from = layers[0];
        return Active(from, Role.Panning) && from.ShaderId != null && from.ShaderId == to.ShaderId &&
               Owned(to, piece, Role.Panning) && from.Scalars.ContainsKey("fx_panning_intensity") &&
               to.Scalars.ContainsKey("fx_panning_intensity") && from.Vectors.ContainsKey("fx_panningspeed_tiling") &&
               to.Vectors.ContainsKey("fx_panningspeed_tiling");
    }

    internal static void Check(OutfitSwapMaterial[] layers, OutfitSwapMaterial to, string piece, List<string> notes)
    {
        if (layers.Any(m => Active(m, Role.Panning)) && !CanScroll(layers, to, piece))
            notes.Add($"{to.Name} cannot reproduce the moving pattern. Keep original materials to retain it.");
        if (!layers.Any(m => Active(m, Role.Emissive))) return;
        if (!Owned(to, piece, Role.Emissive) || layers.Any(m => Active(m, Role.Emissive) &&
            Texture(m, Role.Emissive)?.StartsWith("pc_", StringComparison.OrdinalIgnoreCase) != true))
            notes.Add($"{to.Name} cannot receive the original glow map.");
        else if (GlowScalars.Any(key => layers.Any(m => m.Scalars.ContainsKey(key)) &&
                 (!to.Scalars.ContainsKey(key) || !Common(layers, key, out _))) ||
                 layers.Any(m => m.Vectors.ContainsKey("emissive_color")) && !CommonColour(layers, to, out _))
            notes.Add($"{to.Name} cannot reproduce all glow and flicker settings. Keep original materials for an exact match.");
    }

    private static bool Common(IReadOnlyList<OutfitSwapMaterial> layers, string key, out float value)
    {
        value = layers[0].Scalars.GetValueOrDefault(key);
        foreach (var m in layers)
            if (!m.Scalars.TryGetValue(key, out var v) || v != value) return false;
        return true;
    }

    private static bool CommonColour(IReadOnlyList<OutfitSwapMaterial> layers, OutfitSwapMaterial to, out float[] colour)
    {
        colour = layers[0].Vectors.GetValueOrDefault("emissive_color") ?? [];
        if (!to.Vectors.TryGetValue("emissive_color", out var current) || colour.Length == 0) return false;
        foreach (var m in layers)
            if (!colour.SequenceEqual(m.Vectors.GetValueOrDefault("emissive_color") ?? current)) return false;
        return true;
    }

    internal static void Transfer(IReadOnlyList<OutfitSwapMaterial> layers, OutfitSwapMaterial to,
        Dictionary<string, float> scalars, Dictionary<string, float[]> vectors, bool scrolling, bool glow = true)
    {
        if (layers.Count == 0) return;
        if (glow)
        {
            foreach (var key in GlowScalars)
                if (to.Scalars.ContainsKey(key) && Common(layers, key, out var value)) scalars[key] = value;
            if (CommonColour(layers, to, out var colour)) vectors["emissive_color"] = colour;
        }
        if (!scrolling) return;
        scalars["fx_panning_intensity"] = layers[0].Scalars["fx_panning_intensity"];
        foreach (var key in new[] { "fx_panningspeed_tiling", "fx_panning_color" })
            if (to.Vectors.ContainsKey(key) && layers[0].Vectors.TryGetValue(key, out var v)) vectors[key] = v;
    }
}
