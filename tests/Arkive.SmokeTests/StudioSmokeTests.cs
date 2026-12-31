using Arkive.Core.Outfits;
using Arkive.Core.Viewer;

namespace Arkive.SmokeTests;

internal static class StudioSmokeTests
{
    public static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("Character Studio keeps accessories distinct from the base head and hair", Accessories),
        new("Character Studio replaces a full outfit atomically and rejects incompatible bodies", Wardrobe),
        new("Character Studio resolves each asset across packages without applying mods", Sources),
        new("Character Studio leaves ties and ambiguous references alone", Conflicts),
        new("Character Studio applies the winning headwear setting and look slots together", Looks),
        new("Saved mesh overlays inherit enabled looks and textures without replacing the selected geometry", Overlay),
    ];

    private static StudioPiece Piece(string part, string family = "wr_f")
    {
        var name = $"pc_{family}_av_178b_{part}_sk";
        var row = new PackageIndexMatch("abc.upk", "abc", "abc.upk", 1, 0, AssetKind.SkeletalMesh, "SkeletalMesh", name, 1, 0, []);
        return new(row, StudioWardrobe.SlotOf(name), family, name);
    }

    private static void Accessories()
    {
        Assert(Piece("face").Slots == StudioSlot.None && Piece("hair").Slots == StudioSlot.None, "Base meshes are not headwear.");
        var wardrobe = new StudioWardrobe();
        foreach (var part in new[] { "head", "face1", "face2" }) wardrobe.Equip(Piece(part));
        Assert(wardrobe.At(StudioSlot.Headwear) == wardrobe.Pieces[0] && wardrobe.At(StudioSlot.Eyewear) == wardrobe.Pieces[1] &&
            wardrobe.At(StudioSlot.Earrings) == wardrobe.Pieces[2], "The three accessories must coexist.");
    }

    private static void Wardrobe()
    {
        var wardrobe = new StudioWardrobe();
        wardrobe.Equip(Piece("upper"));
        wardrobe.Equip(Piece("lower"));
        var dress = Piece("dress");
        wardrobe.Equip(dress);
        Assert(wardrobe.Pieces.Count == 1 && wardrobe.At(StudioSlot.Chest) == dress && wardrobe.At(StudioSlot.Legs) == dress, "Full outfits replace both slots.");
        try { wardrobe.Equip(Piece("upper", "mg")); }
        catch (InvalidOperationException) { }
        Assert(wardrobe.Pieces.Single() == dress, "Reject incompatible replacements before removing pieces.");
        wardrobe.Remove(StudioSlot.Legs);
        Assert(wardrobe.Pieces.Count == 0, "Removing either slot removes both.");
        wardrobe.Equip(dress);
        wardrobe.Equip(Piece("lower"));
        Assert(wardrobe.At(StudioSlot.Chest) is null && wardrobe.Pieces.Count == 1, "Separate legs replace the entire dress.");
    }

    private static ArkiveModLibraryEntry Mod(string id, int priority, bool enabled = true, string package = "abc.upk",
        bool texture = false, string? path = null)
    {
        var name = texture ? "tex" : "dress";
        var kind = texture ? UnifiedPackageAssetKind.Texture2D : UnifiedPackageAssetKind.SkeletalMesh;
        var target = new ArkiveModAssetTarget("alias", package, kind.ToString(), name, null, "", "", path);
        var manifest = new ArkiveModFileManifest("arkive.mod", 1, id, id, "1", null, null, null, [], "", default, default, "test",
            [new ArkiveModFileAsset(id, kind, name, target, [])]);
        return new(id, id + ".arkive", "", 0, default, enabled, priority, ArkiveModOrigin.Created, manifest, []);
    }

    private static ModelViewerScene Scene() => new(1, default,
        new ModelViewerObject("abc.upk", "abc.upk", "abc", "SkeletalMesh", "dress", 0, AssetKind.SkeletalMesh),
        "native", null, "metres", [], [], [], null, [], [new ModelViewerTexture("tex", "test", 1, 1, "", 1)], null, [], 0, "",
        ObjectPackages: new Dictionary<string, string> { ["tex"] = "other.upk" });

    private static void Sources()
    {
        var off = Mod("off", 9, false);
        ArkiveModLibraryEntry[] mods = [Mod("low", 2), off, Mod("high", 5), Mod("wrong", 8, texture: true),
            Mod("colour", 2, package: "OTHER.upk", texture: true)];
        var winners = new StudioPreview(mods, StudioSource.Enabled).Bind(Scene());
        Assert(winners.Select(b => b.Winner?.ModId).SequenceEqual(["high", "colour"]), "Bind only the owning package, independently per export.");
        Assert(new StudioPreview(mods, StudioSource.Original).Bind(Scene()).Count == 0, "Original means no overlays.");
        Assert(new StudioPreview(mods, StudioSource.Isolated, "off").Bind(Scene()).Single().Winner?.ModId == "off" && !off.Enabled,
            "Solo must not change the library.");
    }

    private static void Overlay()
    {
        var overlay = Mod("overlay", 1, false);
        var outfit = Mod("outfit", 3);
        var texture = Mod("texture", 3, package: "other.upk", texture: true).Manifest.Assets.Single();
        outfit = outfit with { Manifest = outfit.Manifest with {
            Assets = [.. outfit.Manifest.Assets, texture],
            Looks = new([new("EFDLItem_Dress.Dress.loa", 1, "silk", "", "", "")]),
        }};
        var preview = StudioPreview.ForSavedMesh(overlay, [overlay, outfit, Mod("unrelated", 9), outfit with { ModId = "off", Enabled = false }]);
        Assert(preview.Bind(Scene()).Select(b => b.Winner?.ModId).SequenceEqual(["overlay", "outfit"]) &&
            preview.MaterialSlots("dress_sk").Single().Material == "silk" && preview.MaterialSlots("other_sk").Count == 0,
            "Pin the saved geometry and resolve the appearance by target.");
        Assert(!overlay.Enabled && !preview.Mods.ContainsKey("off"), "Preview must not enable anything in the library.");
        var full = StudioPreview.ForSavedMesh(outfit, [outfit, Mod("other", 10, package: "other.upk", texture: true)]);
        Assert(full.Bind(Scene()).All(b => b.Winner?.ModId == "outfit"), "An archive with a complete look remains isolated.");
    }

    private static void Looks()
    {
        var item = new OutfitLook("hat", "hat_sk", ["original"], []);
        ArkiveModLibraryEntry Hat(string id, int priority)
        {
            var entry = Mod(id, priority);
            var look = new ArkiveModLooks([
                new("hat", 0, id, "", "original", ""),
                new("hat", OutfitLooks.SettingsSlot, OutfitLooks.HeadwearReplacingHair, "", "", ""),
            ]);
            return entry with { Manifest = entry.Manifest with { Looks = look } };
        }
        var plan = new StudioPreview([Hat("low", 2), Hat("high", 3)], StudioSource.Enabled);
        var resolved = plan.ResolveLook(item, [], []);
        Assert(resolved.Settings == OutfitLooks.HeadwearReplacingHair && resolved.Materials.Single() == "high" &&
            item.Materials.Single() == "original", "Item settings should be one winner's without changing the original.");
        var tied = new StudioPreview([Hat("low", 3), Hat("high", 3)], StudioSource.Enabled);
        Assert(tied.ResolveLook(item, [], []) == item, "Ambiguous looks must keep the original.");
    }

    private static void Conflicts()
    {
        var ties = new StudioPreview([Mod("first", 5), Mod("second", 5)], StudioSource.Enabled);
        Assert(ties.Bind(Scene()).Single() is { Problem: not null, Winner: null }, "Never pick a winner on a tie.");
        var group = new StudioPreview([Mod("grouped", 4, path: "armor.dress")], StudioSource.Enabled);
        Assert(group.Bind(Scene()).All(b => b.Winner is null) && group.Bind(Scene(), "armor.dress").Single().Winner?.ModId == "grouped",
            "A qualified mesh must match its exact export path.");
    }
}
