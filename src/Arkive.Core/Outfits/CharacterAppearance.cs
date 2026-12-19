using System.Buffers.Binary;
using Arkive.Core.Discovery;
using Arkive.Core.Skills;

namespace Arkive.Core.Outfits;

public sealed record CharacterAppearance(
    string Family, string Label, int? FaceUnit, int? HairUnit, int HairCount)
{
    private CharacterPreset? Preset { get; init; }
    private Dictionary<string, string> Cosmetics { get; init; } = [];

    public static CharacterAppearance Resolve(CharacterPreset preset, GameAssetMetadataIndex metadata)
    {
        var entity = metadata.Entities.FirstOrDefault(e => e.Kind == GameEntityKind.PlayableCharacter && e.EntityId == preset.FamilyId);
        if (entity?.PrimaryAssetReference is not { } reference ||
            OutfitLooks.ObjectName(reference).ToLowerInvariant() is not { Length: > 3 } code || !code.StartsWith("pc_", StringComparison.Ordinal))
            throw new InvalidDataException($"Class {preset.FamilyId} is not in the current game database.");

        var options = metadata.FindCustomizationOptions(entity);
        int? Unit(int category, int position) =>
            options.FirstOrDefault(o => o.CategoryId == category && o.UiPosition == position)?.ObjectUnit;
        var result = new CharacterAppearance(code[3..], entity.DisplayName, Unit(1, preset.Face), Unit(4, preset.Hair),
            options.Count(o => o.CategoryId == 4)) { Preset = preset };
        foreach (var (key, choice) in preset.Textures)
        {
            var option = options.FirstOrDefault(o => o.CategoryId == choice.Category && o.UiPosition == choice.Position);
            if (option?.ObjectReference is { Length: > 0 } name && !name.Equals("Null", StringComparison.OrdinalIgnoreCase))
                result.Cosmetics[key] = name;
        }
        return result;
    }

    public CharacterParts Read(string archivePath, CancellationToken token)
    {
        using var stream = File.OpenRead(archivePath);
        var entries = LostArkDataArchive.ReadEntries(stream, token);
        var name = $"PC_{Family}";
        byte[] Load(string section, string suffix)
        {
            var path = $"/EFGame_Extra/ClientData/XmlData/{section}/EFDLCHAR_{name}.{name}{suffix}.loa";
            var entry = entries.FirstOrDefault(e => e.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
            return entry is null ? [] : LostArkDataArchive.Read(stream, entry);
        }

        var rules = Load("CharacterCustomizingRule", "");
        var hair = HairUnit is { } unit ? HairReference(rules, unit, HairCount) : null;
        var data = FaceUnit is { } number ? Load("CharacterCustomizing", $"_{number:00}") : [];
        var textures = FaceTextures(data);
        foreach (var pair in Cosmetics) textures[pair.Key] = pair.Value;
        return new CharacterParts(hair, textures)
        {
            Shape = Preset is not null && data.Length > 0 ? FaceShape.Read(data, rules, Preset.FacialControls) : null
        };
    }

    internal static string? HairReference(byte[] rules, int unit, int count)
    {
        if (unit < 0 || unit >= count) return null;
        // Each rule entry pairs an item look with an icon package, icon group and index.
        for (var offset = 4; offset <= rules.Length - 4; offset++)
        {
            if (BinaryPrimitives.ReadInt32LittleEndian(rules.AsSpan(offset - 4)) != count ||
                OutfitLooks.TextAt(rules, offset) is not { } first || !IsHair(first.Text)) continue;
            var cursor = offset;
            string? result = null;
            for (var index = 0; index < count; index++)
            {
                if (OutfitLooks.TextAt(rules, cursor) is not { } item || !IsHair(item.Text) ||
                    OutfitLooks.TextAt(rules, item.End) is not { } package ||
                    OutfitLooks.TextAt(rules, package.End) is not { } icon || icon.End + 4 > rules.Length) return null;
                if (index == unit) result = item.Text;
                cursor = icon.End + 4;
            }
            return result;
        }
        return null;

        static bool IsHair(string text) => text.StartsWith("EFDLItem_", StringComparison.OrdinalIgnoreCase) &&
            text.Contains("Hair", StringComparison.OrdinalIgnoreCase);
    }

    internal static Dictionary<string, string> FaceTextures(byte[] data)
    {
        var textures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var at = 0; at + 4 < data.Length; at++)
        {
            if (OutfitLooks.TextAt(data, at) is not { } key ||
                !key.Text.StartsWith("var_headbase_", StringComparison.OrdinalIgnoreCase) ||
                !key.Text.EndsWith("texture_ui", StringComparison.OrdinalIgnoreCase) ||
                OutfitLooks.TextAt(data, key.End) is not { } group ||
                OutfitLooks.TextAt(data, group.End) is not { } name ||
                OutfitLooks.TextAt(data, name.End) is not { } path ||
                OutfitLooks.TextAt(data, path.End) is not { Text: "Texture2D" } ||
                !path.Text.Contains('.')) continue;
            // Some labels are misspelled or point to a different variant. Use the typed object path.
            textures[key.Text.ToLowerInvariant()] = path.Text;
            at = path.End - 1;
        }
        return textures;
    }
}

public sealed record CharacterParts(string? HairReference, IReadOnlyDictionary<string, string> FaceTextures)
{
    internal FaceShape? Shape { get; init; }

    public CharacterParts ResolveCosmetics(IEnumerable<string> packageTextures)
    {
        var available = packageTextures.ToLookup(n => n, StringComparer.OrdinalIgnoreCase);
        var resolved = new Dictionary<string, string>(FaceTextures, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, name) in FaceTextures)
        {
            if (name.Contains('.')) continue;
            foreach (var candidate in Variants(name))
            {
                var matches = available[candidate];
                if (!matches.Any()) continue;
                if (matches.Count() == 1) resolved[key] = matches.First();
                break;
            }
        }
        return this with { FaceTextures = resolved };

        static IEnumerable<string> Variants(string name)
        {
            yield return name;
            yield return name + "_loc_int";
            if (name.StartsWith("CC_", StringComparison.OrdinalIgnoreCase)) yield return "PC_" + name[3..];
            if (!name.StartsWith("PC_", StringComparison.OrdinalIgnoreCase)) yield break;
            var cosmetic = "CC_" + name[3..];
            yield return cosmetic;
            if (cosmetic.EndsWith("_D", StringComparison.OrdinalIgnoreCase)) yield return cosmetic[..^2];
        }
    }

    public static OutfitLook? Look(Stream archive, IReadOnlyList<LostArkDataEntry> entries, string reference)
    {
        var path = OutfitLooks.Folder + reference + ".loa";
        var entry = entries.FirstOrDefault(e => e.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (entry is null) return null;
        var bytes = LostArkDataArchive.Read(archive, entry);
        if (OutfitLooks.Read(entry.Path, bytes) is { } look) return look;
        // Hair looks without material overrides still specify the actual, sometimes shared, mesh.
        string? mesh = null;
        for (var at = 0; at + 4 < bytes.Length; at++)
        {
            if (OutfitLooks.TextAt(bytes, at) is not { } item) continue;
            at = item.End - 1;
            var pathName = OutfitLooks.InnerPath(item.Text);
            if (!pathName.Contains(".Mesh.", StringComparison.OrdinalIgnoreCase) ||
                !pathName.EndsWith("_SK", StringComparison.OrdinalIgnoreCase)) continue;
            if (mesh is not null) return null;
            mesh = item.Text;
        }
        return mesh is null ? null : new OutfitLook(entry.Path, mesh, [], []);
    }
}
