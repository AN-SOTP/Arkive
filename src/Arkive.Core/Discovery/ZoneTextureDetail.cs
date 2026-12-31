namespace Arkive.Core.Discovery;

/// <summary>Use a bounded part of the high-resolution data for the largest nearby
/// surfaces. Keep the original smaller mip chain available for distant geometry.</summary>
public static class ZoneTextureDetail
{
    internal static bool FloorTexture(string key)
    {
        var name = key.AsSpan(key.LastIndexOf('.') + 1);
        return name.Contains("floor", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("_ground", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("_platform", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("_tile", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("_arena", StringComparison.OrdinalIgnoreCase);
    }

    // A smaller mip is width/2 by height/2. Account for each extra compressed
    // block, including rectangular textures, before admitting the larger mip.
    public static int[] FirstMips(IReadOnlyList<ZoneSceneTexture> textures, IReadOnlyList<float> distances,
        long budget = 64L * 1024 * 1024)
    {
        if (textures.Count != distances.Count) throw new ArgumentException("Missing texture distances.", nameof(distances));
        int[] levels = new int[textures.Count];
        var near = new List<int>();
        for (var i = 0; i < textures.Count; i++)
        {
            var t = textures[i];
            if (t.PreviewLimit <= 0 || Math.Max(t.Width, t.Height) <= t.PreviewLimit) continue;
            while ((Math.Max(t.Width, t.Height) >> levels[i]) > t.PreviewLimit) levels[i]++;
            if (distances[i] is >= 0 and <= 48 && t.Format is "DXT1" or "DXT5" or "ATI2") near.Add(i);
        }
        foreach (var i in near.OrderBy(i => distances[i]).ThenBy(i => textures[i].Key, StringComparer.Ordinal))
        {
            var t = textures[i];
            while (levels[i] > 0)
            {
                int level = levels[i] - 1;
                int w = Math.Max(1, t.Width >> level);
                int h = Math.Max(1, t.Height >> level);
                if ((w | h) % 4 != 0) break;
                long cost = (w / 4L) * (h / 4L) * (t.Format == "DXT1" ? 8 : 16);
                if (cost > budget) break;
                budget -= cost;
                levels[i]--;
            }
        }
        return levels;
    }
}
