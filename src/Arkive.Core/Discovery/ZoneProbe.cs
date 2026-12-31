using System.Numerics;
using Arkive.Core.Assets;
using Arkive.Core.Viewer;

namespace Arkive.Core.Discovery;

/// <summary>Component-local PBR environment. The tint is linear and belongs to
/// the captured incoming light, independent of diffuse colour and scene grading.</summary>
public sealed record ZoneProbe(string Texture, float Angle, float Red, float Green, float Blue)
{
    internal static ZoneProbe? Read(IReadOnlyList<LevelProperty> fields, Func<int, string?> reference)
    {
        // Some components repeat one probe per slot. A mixed list has no
        // unambiguous component-wide setting, so keep the level environment.
        var refs = fields.Objects("pbrenvironmentmapoverrides");
        if (refs.Length == 0 || refs[0] == 0 || refs.Any(r => r != refs[0]) ||
            reference(refs[0]) is not { Length: > 0 } key || !key.Contains('.')) return null;
        float angle = fields.Float("pbrenvironmentcubemapangleoverride") ??
            fields.Int("pbrenvironmentcubemapangleoverride") ?? 0;
        var tint = fields.Vector4("pbrenvironmentcoloroverride") ?? Vector4.One;
        if (!float.IsFinite(angle) || !float.IsFinite(tint.LengthSquared())) return null;
        tint = Vector4.Clamp(tint, Vector4.Zero, new Vector4(64));
        return new(key.ToLowerInvariant(), angle % 360, tint.X, tint.Y, tint.Z);
    }
}

public sealed partial class ZoneMapSceneBuilder
{
    private readonly Dictionary<string, byte[]> _captures = new(StringComparer.OrdinalIgnoreCase);

    private async Task ReadComponentProbesAsync(CancellationToken token)
    {
        var keys = _placements.Select(p => p.Probe?.Texture).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal).Take(32);
        foreach (var group in keys.GroupBy(k => k.Split('.')[0]))
        {
            if (!packageFiles.TryGetValue(group.Key, out var file)) continue;
            AssetCatalog? catalog = null;
            foreach (var key in group)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    catalog ??= new AssetCatalogReader(protectionProvider: protectionProvider).Read(file);
                    var capture = await GameEnvironmentCube.ReadAsync(file, catalog, key[(key.LastIndexOf('.')+1)..],
                        protectionProvider, token).ConfigureAwait(false);
                    if (capture?.Length == GameEnvironmentCube.Length) _captures.Add(key, capture);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or
                    ArgumentException or InvalidOperationException or UnauthorizedAccessException or IndexOutOfRangeException)
                {
                    // Optional component capture. Use the same fallback as an
                    // unassigned component, without losing the rest of this map.
                }
            }
        }
    }
}
