using System.Buffers.Binary;
using System.Numerics;
using Arkive.Core.Proportions;

namespace Arkive.Core.Physics;

/// <summary>Transfer only a stock outfit's secondary weights. Intentionally restricted to single-LOD,
/// common-buffer topology replacements exported in Arkive axes, on the same rig as the reference.</summary>
public static partial class OutfitMotionTransfer
{
    public sealed record Result(byte[] Glb, int ChestVertices, int HipVertices);
    private readonly record struct Influence(int Bone, float Weight);

    private sealed class Skin
    {
        public readonly GlbContainer Glb;
        public readonly string[] Names;
        public readonly int[] Parents;
        public readonly float[] InverseBind;
        public readonly Vector3[] Positions;
        private readonly AccessorView joints, weights;
        public Skin(byte[] bytes, bool replacement)
        {
            Glb = GlbContainer.Parse(bytes);
            var json = Glb.Json;
            var nodes = json["nodes"]!;
            var skin = json["skins"]![0]!;
            var ids = skin["joints"]!.AsArray().Select(n => (int)n!).ToArray();
            Names = ids.Select(id => BodyProportionEngine.BoneName((string)nodes[id]!["name"]!).ToLowerInvariant()).ToArray();
            var order = ids.Select((node, index) => (node, index)).ToDictionary(p => p.node, p => p.index);
            Parents = Enumerable.Repeat(-1, ids.Length).ToArray();
            for (int i = 0; i < ids.Length; i++)
                foreach (var child in nodes[ids[i]]!["children"]?.AsArray() ?? [])
                    if (order.TryGetValue((int)child!, out var index)) Parents[index] = i;
            var bind = Glb.Accessor((int)skin["inverseBindMatrices"]!);
            if (bind is not { ComponentType: 5126, Components: 16 } || bind.Count != ids.Length)
                throw new InvalidDataException("Invalid skin bind matrices.");
            InverseBind = Enumerable.Range(0, bind.Count * 16).Select(i => Glb.ReadFloat(bind, i / 16, i % 16)).ToArray();
            var meshes = json["meshes"]!.AsArray();
            var sets = meshes[0]!["primitives"]!.AsArray().Select(p => p!["attributes"]!)
                .Select(a => (P: (int)a["POSITION"]!, J: (int)a["JOINTS_0"]!, W: (int)a["WEIGHTS_0"]!)).Distinct().ToArray();
            if (sets.Length != 1 || replacement && meshes.Count != 1)
                throw new InvalidDataException("Expected one shared vertex set and a single replacement LOD.");
            var positions = Glb.Accessor(sets[0].P);
            joints = Glb.Accessor(sets[0].J);
            weights = Glb.Accessor(sets[0].W);
            if (positions is not { ComponentType: 5126, Components: 3 } ||
                joints is not { ComponentType: 5123, Components: 4 } ||
                weights is not { ComponentType: 5126, Components: 4 } ||
                joints.Count != positions.Count || weights.Count != positions.Count)
                throw new InvalidDataException("Expected Arkive float weights and ushort joints.");
            Positions = new Vector3[positions.Count];
            for (var i = 0; i < Positions.Length; i++)
                Positions[i] = new(Glb.ReadFloat(positions, i, 0), Glb.ReadFloat(positions, i, 1), Glb.ReadFloat(positions, i, 2));
        }

        public Influence[] Read(int i)
        {
            var row = Enumerable.Range(0, 4)
                .Select(k => new Influence(Glb.ReadInt(joints, i, k), Glb.ReadWeight(weights, i, k))).ToArray();
            if (!float.IsFinite(Positions[i].LengthSquared()) ||
                row.Any(x => !float.IsFinite(x.Weight) || x.Weight < 0 || x.Weight > 0 && (uint)x.Bone >= Names.Length) ||
                Math.Abs(row.Sum(x => x.Weight) - 1) > .005f)
                throw new InvalidDataException($"Invalid position or skin at vertex {i}.");
            return row.Where(x => x.Weight > 0).ToArray();
        }

        public void Write(int i, Influence[] values)
        {
            for (var k = 0; k < 4; k++)
            {
                var v = k < values.Length ? values[k] : default;
                BinaryPrimitives.WriteUInt16LittleEndian(Glb.Bin.AsSpan(joints.Offset + i * joints.Stride + k * 2), checked((ushort)v.Bone));
                Glb.WriteFloat(weights, i, k, v.Weight);
            }
        }
    }

    public static Result Restore(byte[] stock, byte[] replacement) => RestoreMissing(stock, replacement, true, true);

    /// <summary>Validate the editable replacement against the target rig without transferring any weights.</summary>
    public static void ValidateReplacement(byte[] stock, byte[] replacement, CancellationToken token = default) =>
        RestoreMissing(stock, replacement, false, false, token);

    public static Result RestoreMissing(byte[] stock, byte[] replacement, bool restoreChest, bool restoreHips,
        CancellationToken token = default, byte[]? lowerReference = null)
    {
        var donor = new Skin(stock, false);
        var target = new Skin(replacement, true);
        if (!donor.Names.SequenceEqual(target.Names) || !donor.Parents.SequenceEqual(target.Parents) ||
            !donor.InverseBind.Zip(target.InverseBind).All(m => Math.Abs(m.First - m.Second) <= .0001f))
            throw new InvalidDataException("Stock and replacement must use the same ordered skeleton, hierarchy and bind pose.");
        var before = target.Positions.Select((_, i) => target.Read(i)).ToArray();
        if (!restoreChest && !restoreHips) return new Result(replacement, 0, 0);
        var samples = donor.Positions.Select((_, i) => donor.Read(i)).ToArray();
        var chest = restoreChest ? Region(true) : 0;
        var hips = restoreHips && lowerReference is not null && !before.Any(row =>
            row.Any(v => target.Names[v.Bone].StartsWith("b_hipmorphing_", StringComparison.Ordinal))) &&
            HipMotionSurface.Project(lowerReference, replacement, token) is { } projected
            ? TransferHips(projected) : restoreHips ? Region(false) : 0;
        return new Result(chest + hips == 0 ? replacement : target.Glb.ToBytes(), chest, hips);

        int TransferHips(float[] projected)
        {
            var left = Array.IndexOf(target.Names, "b_hipmorphing_l_01");
            var right = Array.IndexOf(target.Names, "b_hipmorphing_r_01");
            int l = 0, r = 0;
            for (int i = 0; i < projected.Length; i++)
            {
                var weight = projected[i];
                if (weight < .5f / 255) continue;
                var baseRow = before[i].OrderByDescending(v => v.Weight).ToArray();
                if (baseRow.Length == 4 && baseRow[3].Weight > .06f) continue;
                var joint = target.Positions[i].Z < 0 ? left : right;
                var scale = (1 - weight) / baseRow.Take(3).Sum(v => v.Weight);
                target.Write(i, [.. baseRow.Take(3).Select(v => v with { Weight = v.Weight * scale }), new(joint, weight)]);
                if (joint == left) l++; else r++;
            }
            if (l == 0 || r == 0) throw new InvalidDataException("Incomplete lower body reference.");
            return l + r;
        }

        int Region(bool upper)
        {
            bool Dynamic(Influence v) => donor.Names[v.Bone] switch
            {
                "b_l_bust_00" or "b_r_bust_00" or "b_l_bust_01" or "b_r_bust_01" or
                    "b_l_bust_03" or "b_r_bust_03" => upper,
                "b_hipmorphing_l_01" or "b_hipmorphing_r_01" => !upper,
                _ => false,
            };
            bool Base(Influence v) => upper ? donor.Names[v.Bone] is "bip001-spine2" or "bip001-spine1" :
                donor.Names[v.Bone] is "bip001-pelvis" or "b_hip_l_01" or "b_hip_r_01" or
                    "b_thightwist_l_01" or "b_thightwist_r_01" or "bip001-l-thigh" or "bip001-r-thigh";
            if (before.Any(row => row.Any(Dynamic))) return 0;

            var active = samples.Select((row, i) => (row, i)).Where(x => x.row.Any(Dynamic)).ToArray();
            if (active.Length == 0) return 0;
            // Use the weighted region for vertical bounds. Reject stray points through the opposite side of the torso.
            float Depth(Vector3 p) => upper ? p.X : -p.X;
            var area = active.Select(x => donor.Positions[x.i]).Where(p => Depth(p) > 0).ToArray();
            if (area.Length == 0) throw new InvalidDataException("No usable motion reference in Arkive axes.");
            var lo = area.Min(p => p.Y) - .012f;
            var hi = area.Max(p => p.Y) + .012f;
            var width = area.Max(p => Math.Abs(p.Z)) + .012f;
            bool Inside(Vector3 p) => p.Y >= lo && p.Y <= hi && Math.Abs(p.Z) <= width && Depth(p) > (upper ? -.025f : .035f);
            bool Anchored(Influence[] row) => row.Where(v => Base(v) || Dynamic(v)).Sum(v => v.Weight) >= .65f;
            var from = Enumerable.Range(0, samples.Length).Where(i => Inside(donor.Positions[i]) && Anchored(samples[i])).ToArray();
            var to = Enumerable.Range(0, before.Length).Where(i => Inside(target.Positions[i]) && Anchored(before[i])).ToArray();
            float Reach(Vector3[] points, int[] indices) =>
                indices.Select(i => Depth(points[i])).Order().ElementAt((int)(indices.Length * .97));
            if (to.Length == 0 || from.Length == 0) throw new InvalidDataException("Missing matching body region.");
            var scale = Math.Clamp(Reach(donor.Positions, from) / Reach(target.Positions, to), .65f, 1.45f);
            const float radius = .024f;
            (int X, int Y, int Z) Cell(Vector3 p) =>
                ((int)MathF.Floor(p.X / radius), (int)MathF.Floor(p.Y / radius), (int)MathF.Floor(p.Z / radius));
            var grid = from.ToLookup(j => Cell(donor.Positions[j]));
            IEnumerable<int> Nearby(Vector3 p)
            {
                var (x, y, z) = Cell(p);
                for (int a = -1; a <= 1; a++)
                for (int b = -1; b <= 1; b++)
                for (int c = -1; c <= 1; c++)
                    foreach (var j in grid[(x + a, y + b, z + c)]) yield return j;
            }
            var changed = 0;
            var assigned = new HashSet<int>();
            foreach (var i in to)
            {
                token.ThrowIfCancellationRequested();
                var p = target.Positions[i];
                p.X *= scale;
                // Include zero-motion neighbours in the kernel to taper the boundary. Both garment layers
                // and the underlying skin sample the same field, independent of UV cuts.
                var weights = new Dictionary<int, float>();
                float sum = 0;
                foreach (var j in Nearby(p))
                {
                    var d2 = Vector3.DistanceSquared(p, donor.Positions[j]);
                    if (d2 >= radius * radius) continue;
                    var falloff = 1 - d2 / (radius * radius);
                    var k = falloff * falloff;
                    sum += k;
                    foreach (var v in samples[j])
                        if (Dynamic(v) && (upper || donor.Names[v.Bone] == (p.Z < 0 ? "b_hipmorphing_l_01" : "b_hipmorphing_r_01")))
                            weights[v.Bone] = weights.GetValueOrDefault(v.Bone) + k * v.Weight;
                }
                if (sum <= 0 || weights.Count == 0) continue;
                var taper = upper ? 1 : .84f * Math.Clamp(Math.Abs(p.Z) / .009f, 0, 1);
                var added = weights.Select(w => new Influence(w.Key, w.Value / sum * taper))
                    .Where(w => w.Weight >= 1f / 255).OrderByDescending(v => v.Weight).ToArray();
                var keep = before[i].OrderByDescending(v => v.Weight).ToArray();
                // Preserve significant animation influences; do not steal a slot from cloth or fingers.
                var slots = 4 - keep.Count(v => !Base(v) || v.Weight > .025f);
                var n = Math.Min(added.Length, slots);
                if (n == 0) continue;
                var retained = keep.OrderByDescending(v => !Base(v)).Take(4 - n).ToArray();
                var total = retained.Where(Base).Sum(v => v.Weight);
                var available = 1 - retained.Where(v => !Base(v)).Sum(v => v.Weight);
                var amount = Math.Min(added.Sum(v => v.Weight), available - 1f / 255);
                if (total <= 0 || amount <= 0) continue;
                var chosen = added.Take(n).Sum(v => v.Weight);
                var next = retained.Select(v => Base(v) ? new Influence(v.Bone, v.Weight * (available - amount) / total) : v)
                    .Concat(added.Take(n).Select(v => new Influence(v.Bone, v.Weight * amount / chosen)))
                    .OrderByDescending(v => v.Weight).ToArray();
                if (next.Length > 4 || next.Any(v => !float.IsFinite(v.Weight) || v.Weight <= 0) ||
                    Math.Abs(next.Sum(v => v.Weight) - 1) > .00001f)
                    throw new InvalidDataException("Invalid skin weights after motion transfer.");
                target.Write(i, next);
                foreach (var v in added.Take(n)) assigned.Add(v.Bone);
                changed++;
            }
            if (!assigned.SetEquals(active.SelectMany(x => x.row).Where(Dynamic).Select(v => v.Bone)))
                throw new InvalidDataException("Not all weighted motion bones found matching vertices.");
            return changed;
        }
    }
}
