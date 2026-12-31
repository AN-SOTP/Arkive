using System.Buffers.Binary;
using Arkive.Core.Archives;
using Arkive.Core.Discovery;

namespace Arkive.Core.Assets;

/// <summary>Preview-only resolution of a cooked, package-local LocAssetRedirector.
/// The default must agree with every locale listed. No suffix or folder guessing.</summary>
public static class LocalizedAsset
{
    public static AssetCatalogEntry? Resolve(AssetCatalog catalog, LogicalPackageStream stream,
        AssetCatalogEntry redirect, string expectedClass)
    {
        if (!redirect.ClassName.Equals("LocAssetRedirector", StringComparison.OrdinalIgnoreCase) ||
            redirect.SerialSize is <= 0 or > 65536 || redirect.SerialOffset < 0 ||
            redirect.SerialOffset > stream.Length - redirect.SerialSize) return null;
        var bytes = new byte[redirect.SerialSize];
        stream.Position = redirect.SerialOffset;
        stream.ReadExactly(bytes);
        return Destination(catalog, bytes, expectedClass);
    }

    internal static AssetCatalogEntry? Destination(AssetCatalog catalog, ReadOnlySpan<byte> bytes, string expectedClass)
    {
        var properties = LevelProperties.ReadAt(bytes, catalog.Names, 4, out var end);
        if (properties == null || end > bytes.Length - 8) return null;
        // Native tail: default object, count, then FString, object and a tag
        // (plus a selector for named entries). Default-only redirects omit the array tag.
        var target = BinaryPrimitives.ReadInt32LittleEndian(bytes[end..]);
        int count = BinaryPrimitives.ReadInt32LittleEndian(bytes[(end + 4)..]);
        if (target <= 0 || count is < 0 or > 128) return null;
        if (properties is [{ Name: "destinationlocobjectinfolist", Type: "arrayproperty", Value.Length: >= 4 } list])
        {
            if (BinaryPrimitives.ReadInt32LittleEndian(list.Value) != count) return null;
        }
        else if (properties.Count != 0 || count != 0) return null;
        var tail = bytes[(end + 8)..];
        for (var i = 0; i < count; i++)
        {
            if (tail.Length < 9) return null;
            var length = BinaryPrimitives.ReadInt32LittleEndian(tail);
            var size = length < 0 ? -2L * length : length;
            var stride = length == 0 ? 9 : 10;
            if (size > tail.Length - stride || BinaryPrimitives.ReadInt32LittleEndian(tail[(4 + (int)size)..]) != target)
                return null;
            tail = tail[(stride + (int)size)..];
        }
        if (!tail.IsEmpty) return null;
        return catalog.Assets.FirstOrDefault(entry => entry.ExportIndex == target &&
            entry.ClassName.Equals(expectedClass, StringComparison.OrdinalIgnoreCase));
    }
}
