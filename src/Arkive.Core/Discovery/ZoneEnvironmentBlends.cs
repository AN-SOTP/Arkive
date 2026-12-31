using System.Buffers.Binary;
using System.Text;
using Arkive.Core.Archives;
using Arkive.Core.Assets;

namespace Arkive.Core.Discovery;

public sealed partial class ZoneMapSceneBuilder
{
    // A valid defaults-only object has exactly a network index followed by
    // the None tag. Do not turn failed tag reads elsewhere into a new volume.
    internal static IReadOnlyList<LevelProperty>? EnvironmentProperties(ReadOnlySpan<byte> bytes,
        IReadOnlyList<UnrealNameEntry> names)
    {
        if (bytes.Length == 12 && LevelProperties.ReadAt(bytes, names, 4, out var end) is { Count: 0 } && end == bytes.Length)
            return [];
        return LevelProperties.Read(bytes, names, out _);
    }

    internal static string? BlendName(LevelProperty? tag)
    {
        if (tag is not { Type: "strproperty", Value.Length: >= 6 and <= 134 }) return null;
        int size = BinaryPrimitives.ReadInt32LittleEndian(tag.Value);
        var data = tag.Value.AsSpan(4);
        string text;
        if (size is >= 2 and <= 65 && size == data.Length && data[^1] == 0)
            text = Encoding.UTF8.GetString(data[..^1]);
        else if (size is <= -2 and >= -65 && -2 * size == data.Length && data[^1] == 0 && data[^2] == 0)
            text = Encoding.Unicode.GetString(data[..^2]);
        else return null;
        return string.IsNullOrWhiteSpace(text) || text.Any(char.IsControl) || text.Contains('\uFFFD') ? null : text;
    }

    // A transition changes only the groups whose switches are enabled.
    // Defaults omitted within one of those groups are class defaults.
    internal static IReadOnlyList<LevelProperty> BlendFields(IReadOnlyList<LevelProperty> original,
        IReadOnlyList<LevelProperty> alternative)
    {
        var result = original.ToList();
        foreach (var prefix in new[] { "ehf_", "ddl_", "wle_", "pbr_" })
        {
            if (!alternative.Bool(prefix + "blendoverride")) continue;
            result.RemoveAll(field => field.Name.StartsWith(prefix, StringComparison.Ordinal));
            result.Add(new(prefix + "override", "boolproperty", null, 0, [], 1));
            result.AddRange(alternative.Where(field => field.Name.StartsWith(prefix, StringComparison.Ordinal)));
        }
        return result;
    }

    private void ReadEnvironmentBlends(string alias, AssetCatalog catalog, LogicalPackageStream logical,
        Dictionary<int, AssetCatalogEntry> byIndex, int owner, IReadOnlyList<LevelProperty> volume, Environment basis)
    {
        var references = volume.Objects("blenddatas");
        if (references.Length is 0 or > 64) return;
        var candidates = new List<Environment>();
        foreach (var index in references.Distinct())
        {
            if (!byIndex.TryGetValue(index, out var item) ||
                !item.ClassName.Equals("efenvironmentblenddata", StringComparison.OrdinalIgnoreCase) ||
                catalog.Exports[index - 1].OuterIndex != owner || item.SerialSize is <= 0 or > 1048576) continue;
            var fields = LevelProperties.Read(Bytes(logical, item), catalog.Names, out _);
            if (fields == null || BlendName(fields.Find("kismetbindname")) is not { } name) continue;
            IReadOnlyList<LevelProperty>? settings = null;
            if (fields.Bool("pps_blendoverride"))
            {
                if (fields.Find("pps_settings") is not { StructName: "postprocesssettings" } tag) continue;
                settings = LevelProperties.ReadAt(tag.Value, catalog.Names, 0, out int end);
                if (settings == null || end != tag.Value.Length) continue;
            }
            var local = BlendFields(basis.Data, fields);
            var lut = OverridesPostSetting(settings, "colorgrading_lookuptable")
                ? Reference(catalog, settings!.Object("colorgrading_lookuptable"), alias) : basis.Lut;
            // Keep a named endpoint for inspection. No clock, gate, trigger or
            // server-side branch is inferred from an animation's skill number.
            candidates.Add(basis with
            {
                Name = basis.Name + " · " + name, Blend = name, Data = local, Lut = lut,
                BlendSettings = settings, Enabled = false, Switches = [],
                Cubemap = local.Bool("pbr_override") ? ObjectName(Reference(catalog, local.Object("pbr_environmentcubemap"), alias)) : null,
            });
        }
        foreach (var group in candidates.GroupBy(c => c.Blend, StringComparer.OrdinalIgnoreCase))
            if (group.Count() == 1) _environments.Add(group.First());
    }
}
