using System.Numerics;

namespace Arkive.Core.BossAttacks;

public static partial class BossArenas
{
    /// <summary>
    /// Stage floors held in animated levels. Only restore complete assemblies at the encounter,
    /// never the rest of the cinematic level or a copy at another altitude.
    /// </summary>
    public static int[] StageFloor(BossPlacement spawn, IReadOnlyList<(string Key, int Material, Matrix4x4 Transform)> pieces)
    {
        IEnumerable<int> Near(string suffix, float height = .35f) =>
            Enumerable.Range(0, pieces.Count).Where(i =>
            {
                var delta = pieces[i].Transform.Translation - spawn.Origin;
                return pieces[i].Material >= 0 && Math.Abs(delta.Y) < height && delta.LengthSquared() < 32 * 32 &&
                       pieces[i].Key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
            });
        Vector3 Pivot(int index) => pieces[index].Transform.Translation;
        switch (spawn.ZoneId, spawn.NpcId)
        {
            case (37022, 493604):
            {
                // The Phantom Legion Queen stands on a 12 by 16 checkerboard.
                var tiles = Near(".bg_rhd_palacedp_floor01e_sm").ToArray();
                if (tiles.Length != 192) return [];
                var minimum = tiles.Select(Pivot).Aggregate(Vector3.Min);
                var cells = new HashSet<(int, int)>();
                foreach (var tile in tiles)
                {
                    var at = (Pivot(tile) - minimum) / 1.28f;
                    var x = (int)MathF.Round(at.X);
                    var z = (int)MathF.Round(at.Z);
                    if (x is < 0 or >= 12 || z is < 0 or >= 16 || Math.Abs(at.X - x) > .02f ||
                        Math.Abs(at.Z - z) > .02f || !cells.Add((x, z))) return [];
                }
                return tiles;
            }
            case (37022, 493605):
            {
                // The first bridge combines plates, pavement, trim and the centre ornament.
                (string Name, int Count)[] bridge = [
                    (".bg_lut_memonast_modulea_sm_sup", 13), (".bg_lut_memonast_moduleb_sm_ljd", 2),
                    (".bg_atm_leonhart_churchfloor02a_sm", 22), (".bg_atm_leonhart_churchfloor04_sm_lkj", 4),
                    (".bg_rhd_palacedp_floor05_sm_khg", 3), (".bg_rhd_palacedp_floor06_sm_khg", 5),
                    (".bg_rhd_palacedp_floor06a_sm_khg", 1)];
                var floor = new List<int>();
                foreach (var (key, count) in bridge)
                {
                    var plates = Near(key).ToArray();
                    if (plates.Length != count || plates.Select(i => pieces[i].Transform).Distinct().Count() != count) return [];
                    floor.AddRange(plates);
                }
                return floor.ToArray();
            }
            case (37022, 493606):
            {
                // The second bridge is fractured for the meteor. Its chunk pivots can be
                // eleven metres below the walkable surface. There is also a distant copy.
                var floor = new int[43];
                for (var n = 0; n < floor.Length; n++)
                {
                    var matches = Near($".bg_cine_rhd_palacedp_floormeteo_sm{n:D2}", 12).ToArray();
                    if (matches.Length != 1) return [];
                    floor[n] = matches[0];
                }
                return floor;
            }
            case (37112, _):
            {
                // Lazaram's eight removable sectors have separate top and underside meshes
                // at the same pivots. The permanent centre and outer frame are already solid.
                var sectors = Near(".bg_vol_itchaos_floor01d_damage01_sm").ToArray();
                var tops = Near(".bg_vol_itchaos_floor01e_sm").ToArray();
                if (sectors.Length != 8 || tops.Length != 8) return [];
                var centre = sectors.Aggregate(Vector3.Zero, (sum, i) => sum + Pivot(i)) / 8;
                var occupied = new HashSet<int>();
                foreach (var sector in sectors)
                {
                    var offset = Pivot(sector) - centre;
                    var angle = MathF.Atan2(offset.Z, offset.X) * (4 / MathF.PI);
                    var eighth = (int)MathF.Round(angle);
                    if (Math.Abs(offset.Length() - 10.08f) > .1f || Math.Abs(angle - eighth) > .02f ||
                        !occupied.Add(eighth & 7) || tops.Count(i => Vector3.DistanceSquared(Pivot(sector), Pivot(i)) < .01f) != 1)
                        return [];
                }
                return [.. sectors, .. tops];
            }
            default: return [];
        }
    }
}
