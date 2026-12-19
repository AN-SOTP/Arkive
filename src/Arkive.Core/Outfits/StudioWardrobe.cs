using System.Text.RegularExpressions;
using Arkive.Core.Discovery;

namespace Arkive.Core.Outfits;

[Flags]
public enum StudioSlot
{
    None = 0,
    Headwear = 1,
    Eyewear = 2,
    Earrings = 4,
    Chest = 8,
    Legs = 16,
    Outfit = Chest | Legs,
}

public sealed record StudioPiece(PackageIndexMatch Asset, StudioSlot Slots, string Family, string Name)
{
    public string Label => Slots == StudioSlot.Outfit ? "Chest + Legs" : Slots.ToString();
    public string ObjectName => Asset.ObjectName;
}

public sealed partial class StudioWardrobe
{
    private readonly List<StudioPiece> _pieces = [];

    public IReadOnlyList<StudioPiece> Pieces => _pieces;
    public string? Family => _pieces.FirstOrDefault()?.Family;

    public StudioPiece? At(StudioSlot slot) => _pieces.FirstOrDefault(piece => (piece.Slots & slot) != 0);

    public void Remove(StudioSlot slot) => _pieces.RemoveAll(piece => (piece.Slots & slot) != 0);

    public void Equip(StudioPiece piece)
    {
        if (Family is { } current && !current.Equals(piece.Family, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Choose a matching body or clear the outfit before switching bodies.");
        Remove(piece.Slots);
        _pieces.Add(piece);
    }

    public static StudioSlot SlotOf(string name)
    {
        if (!name.StartsWith("pc_", StringComparison.OrdinalIgnoreCase)) return StudioSlot.None;
        return Part().Match(OutfitSwapBodies.StripLocale(name)).Groups[1].Value.ToLowerInvariant() switch
        {
            "head" or "haed" => StudioSlot.Headwear,
            "face1" => StudioSlot.Eyewear,
            "face2" => StudioSlot.Earrings,
            "upper" => StudioSlot.Chest,
            "lower" => StudioSlot.Legs,
            "dress" => StudioSlot.Outfit,
            _ => StudioSlot.None,
        };
    }

    [GeneratedRegex(@"_(head|haed|face1|face2|upper|lower|dress)\d*_sk$", RegexOptions.IgnoreCase)]
    private static partial Regex Part();
}
