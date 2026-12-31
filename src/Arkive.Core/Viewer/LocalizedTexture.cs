using System.Buffers.Binary;
using Arkive.Core.Assets;
using Arkive.Core.Discovery;

namespace Arkive.Core.Viewer;

internal static class LocalizedTexture
{
    // Resolve the instance's exact parameter, not a similarly named image in
    // another package. A genuinely empty parameter keeps its inherited default.
    internal static (string Package, string Object)? ImportedTexture(
        AssetCatalog catalog, ReadOnlySpan<byte> material, string parameter)
    {
        if (LevelProperties.Read(material, catalog.Names, out _) is not { } properties) return null;
        foreach (var item in properties.Structs("textureparametervalues", catalog.Names))
        {
            if (!parameter.Equals(item.Text("parametername"), StringComparison.OrdinalIgnoreCase)) continue;
            var reference = item.Object("parametervalue");
            if (reference >= 0 || reference < -catalog.Imports.Count) return null;
            var import = catalog.Imports[-reference - 1];
            if (!import.ClassName.Resolve(catalog.Names).Equals("texture2d", StringComparison.OrdinalIgnoreCase)) return null;
            var outer = import.OuterIndex;
            for (int depth = 0; depth < 16 && outer < 0 && outer >= -catalog.Imports.Count; depth++)
            {
                var parent = catalog.Imports[-outer - 1];
                if (parent.OuterIndex == 0 && parent.ClassName.Resolve(catalog.Names).Equals("package", StringComparison.OrdinalIgnoreCase))
                    return (parent.ObjectName.Resolve(catalog.Names), import.ObjectName.Resolve(catalog.Names));
                outer = parent.OuterIndex;
            }
            return null;
        }
        return null;
    }

    // Observed Western layout: object header, None, local export index, zero.
    // Never guess a language suffix or interpret unknown layouts as pointers.
    internal static AssetCatalogEntry? Destination(IReadOnlyList<UnrealNameEntry> names,
        IReadOnlyList<AssetCatalogEntry> assets, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != 20 || LevelProperties.ReadAt(bytes, names, 4, out var end) is not { Count: 0 }
            || end != 12 || BinaryPrimitives.ReadInt32LittleEndian(bytes[16..]) != 0) return null;
        var index = BinaryPrimitives.ReadInt32LittleEndian(bytes[12..]);
        return index > 0 ? assets.FirstOrDefault(a => a.ExportIndex == index && a.Kind == AssetKind.Texture &&
            a.ClassName.Equals("texture2d", StringComparison.OrdinalIgnoreCase)) : null;
    }
}
