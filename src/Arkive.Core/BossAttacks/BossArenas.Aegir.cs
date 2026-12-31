using System.Numerics;
using Arkive.Core.Discovery;

namespace Arkive.Core.BossAttacks;

public static partial class BossArenas
{
    // The main actor only spawns once. Work from the mechanic markers in the
    // same zone, not from their action files or absolute map coordinates.
    private static IEnumerable<BossPlacement> AegirPlatforms(IReadOnlyList<BossPlacement> placements)
    {
        var markers = placements.Where(p => p.ZoneId == 37512).Distinct().ToArray();
        if (markers.Where(p => p.NpcId == 485300).ToArray() is not [var main]) yield break;
        var ends = markers.Where(p => p.NpcId == 485325).ToArray();
        // Each 12 x 24 m split room has a pair of opposed markers along the
        // short axis. Validate the pairs independently of deployment order.
        var rooms = (from a in ends where a.Facing == main.Facing
                     from b in ends where Math.Abs(a.Facing - b.Facing) == 180
                     let delta = Vector3.TransformNormal(a.Origin - b.Origin, main.ToLocalRotation)
                     where Math.Abs(delta.X) < .1f && Math.Abs(delta.Y) < .05f &&
                         Math.Abs(delta.Z) is > 11 and < 11.5f
                     orderby a.Origin.X descending
                     select (a, b)).ToArray();
        if (ends.Length == 4 && rooms.Length == 2 &&
            rooms.SelectMany(p => new[] { p.a, p.b }).Distinct().Count() == 4)
        {
            for (var i = 0; i < rooms.Length; i++)
            {
                var (a, b) = rooms[i];
                yield return a with { Origin = (a.Origin + b.Origin) / 2,
                    Platform = i == 0 ? ArenaPlatform.SplitA : ArenaPlatform.SplitB };
            }
        }

        // Phase three is a separate storey. The giant's central footprint
        // shares its pivot with 485330 and is surrounded by 8 inward headings.
        if (markers.Where(p => p.NpcId == 485324).ToArray() is not [var centre] ||
            markers.Where(p => p.NpcId == 485330).ToArray() is not [var anchor] ||
            Vector3.Distance(centre.Origin, anchor.Origin) > .05f) yield break;
        var feet = markers.Where(p => p.NpcId == 485323).ToArray();
        if (feet.Length != 8 || feet.Select(p => p.Facing).Distinct().Count() != 8) yield break;
        foreach (var foot in feet)
        {
            var delta = Vector3.TransformNormal(centre.Origin - foot.Origin, foot.ToLocalRotation);
            if (foot.Facing < 0 || foot.Facing >= 360 || foot.Facing % 45 != 0 ||
                Math.Abs(delta.Y) > .1f || Math.Abs(delta.Z) > .3f ||
                !(foot.Facing % 90 == 0 ? delta.X is > 7 and < 7.5f : delta.X is > 4.8f and < 5.4f)) yield break;
        }
        yield return centre with { Platform = ArenaPlatform.Intact };
    }

    // The end state has a masked disk and a translucent normal layer. Only
    // retire Transition_Before once both replacement draws are available.
    public static bool HasDistortedFloor(ZoneMapScene map, BossPlacement spawn)
    {
        if (spawn is not { ZoneId: 37512, NpcId: 485300, EnvironmentBlend: "Light" }) return false;
        var opaque = 0;
        var translucent = 0;
        foreach (var batch in map.Batches)
        {
            if (batch.Materials is not [var id] || (uint)id >= map.Materials.Count ||
                (uint)batch.Mesh >= map.Meshes.Count || !map.Meshes[batch.Mesh].Key.Equals(
                    "bg_rad_egir_c.bg_rad_egir_floor02a_sm", StringComparison.OrdinalIgnoreCase)) continue;
            var material = map.Materials[id];
            if (material is not { AfterTransition: true, BaseShader: true, Diffuse: >= 0, Surface.Pbr: not null }) continue;
            if (material.Translucent && material.Normal >= 0) translucent++;
            else if (!material.Translucent && material.Masked) opaque++;
        }
        return opaque == 1 && translucent == 1;
    }

    // Floor01c is always present. Each additional band has four edges and
    // four corners, all rotating about its pivot. Never fill a partial set.
    public static int[] AegirFloor(BossPlacement spawn,
        IReadOnlyList<(string Key, int Material, Matrix4x4 Transform)> pieces)
    {
        if (spawn is not { ZoneId: 37512, NpcId: 485324, Platform: ArenaPlatform.Intact or ArenaPlatform.Inner })
            return [];
        var selected = new List<int>();
        int? material = null;
        foreach (var suffix in spawn.Platform == ArenaPlatform.Intact ? "defg" : "de")
        {
            var key = $"bg_rad_egir_a.bg_rad_egir_floor01{suffix}_sm";
            var corners = new HashSet<(int, int)>();
            foreach (var (index, part) in pieces.Index())
            {
                if (!part.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
                var t = part.Transform;
                var distance = Vector3.DistanceSquared(t.Translation, spawn.Origin);
                if (distance > .3f * .3f) continue;
                if (!float.IsFinite(distance) || !float.IsFinite(t.M11) || !float.IsFinite(t.M13) ||
                    !float.IsFinite(t.M22) || !float.IsFinite(t.M31) || !float.IsFinite(t.M33)) return [];
                material ??= part.Material;
                if (part.Material < 0 || material != part.Material || Math.Abs(t.Translation.Y - spawn.Origin.Y) > .1f ||
                    Math.Abs(Math.Abs(t.M11) - .7071f) > .01f || Math.Abs(Math.Abs(t.M13) - .7071f) > .01f ||
                    Math.Abs(t.M22 - 1) > .01f || Math.Abs(t.M31 + t.M13) > .01f || Math.Abs(t.M33 - t.M11) > .01f ||
                    !corners.Add((Math.Sign(t.M11), Math.Sign(t.M13)))) return [];
                selected.Add(index);
            }
            if (corners.Count != 4) return [];
        }
        return selected.ToArray();
    }
}
