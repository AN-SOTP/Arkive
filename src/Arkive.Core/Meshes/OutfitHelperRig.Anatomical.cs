using System.Numerics;
using Arkive.Core.Proportions;

namespace Arkive.Core.Meshes;

internal static partial class OutfitHelperRig
{
    internal const string AnatomicalRoute = "WavewearHelperRigV3";

    internal static Helper[] Tuned(Physics.AnatomicalMotion? motion)
    {
        if (motion is null) return Anatomical;
        if (!motion.Valid) throw new InvalidDataException("Invalid belly or thigh response.");
        return Anatomical.Select((h, i) =>
        {
            var factor = (i < 2 ? motion.Belly : motion.Thighs) / 100f;
            return h with { Travel = h.Travel * factor, Stiffness = h.Stiffness / Math.Max(.5f, factor) };
        }).ToArray();
    }

    // Each pair follows the same point in the rest pose. Keep the original
    // animation blend by splitting each parent's weight only onto its own child.
    internal static readonly Helper[] Anatomical =
    [
        new("bip001-spine", 5.4f, 64, 8), new("bip001-pelvis", 5.4f, 64, 8),
        new("bip001-l-thigh", 5, 76, 7), new("b_thightwist_l_01", 5, 76, 7),
        new("bip001-r-thigh", 5, 76, 7), new("b_thightwist_r_01", 5, 76, 7)
    ];
    // A split lower piece has no spine weights. Keep the same controller names and
    // anchors as the dress but do not allocate an unused spine child in its palette.
    internal static Helper[] ForPiece(bool lower) => lower ? Anatomical[1..] : Anatomical;

    private static Vector3 MassCentre(Dictionary<string, Vector3> rest, string parent, float scale)
    {
        if (parent is "bip001-spine" or "bip001-pelvis")
            return rest["bip001-spine"] + scale * new Vector3(.069f, -.006f, 0);
        var side = parent is "bip001-l-thigh" or "b_thightwist_l_01" ? "l" : "r";
        return Vector3.Lerp(rest[$"bip001-{side}-thigh"], rest[$"bip001-{side}-calf"], .43f)
            + scale * new Vector3(.014f, 0, 0);
    }

    internal sealed class AnatomicalField
    {
        private readonly int count;
        private readonly int skip;
        private readonly int[] parents;
        private readonly float scale;
        private readonly Vector3 waist;
        private readonly (Vector3 Start, Vector3 Axis)[] legs;
        private readonly int[] hits = new int[Anatomical.Length];
        private readonly HashSet<Vector3> train = [];
        private readonly Dictionary<(bool Loose, int X, int Y, int Z), List<Vector3>> fixedRows = [];

        private (int X, int Y, int Z) Cell(Vector3 v)
        {
            var p = v / (.06f * scale);
            return ((int)MathF.Floor(p.X), (int)MathF.Floor(p.Y), (int)MathF.Floor(p.Z));
        }

        internal AnatomicalField(GlbContainer glb, bool lower)
        {
            skip = lower ? 1 : 0;
            var (rest, names) = BodyProportionEngine.RestBones(glb);
            count = names.Length;
            parents = Anatomical.Select(h => Array.IndexOf(names, h.Parent)).ToArray();
            scale = rest["bip001-head"].Y;
            if (parents.Contains(-1) || !float.IsFinite(scale) || scale is < .6f or > 2.5f)
                throw new InvalidDataException("Missing anatomical bindings or invalid scale.");
            waist = MassCentre(rest, Anatomical[0].Parent, scale);
            legs = new[] { "l", "r" }.Select(side =>
            {
                var start = rest[$"bip001-{side}-thigh"];
                var axis = rest[$"bip001-{side}-calf"] - start;
                if (!float.IsFinite(axis.Length()) || axis.Length() < .1f)
                    throw new InvalidDataException("Invalid thigh axis.");
                return (start, axis);
            }).ToArray();

            // Topology compilation expands shared vertex arrays per material.
            // Identify the flowing layer and saturated skin rows in source space,
            // not by compiler vertex ID (which differs from the preview ID).
            var blocked = new HashSet<Vector3>();
            foreach (var primitive in glb.Json["meshes"]![0]!["primitives"]!.AsArray())
            {
                var attr = primitive!["attributes"]!;
                var pos = glb.Accessor((int)attr["POSITION"]!);
                var skin = glb.Accessor((int)attr["WEIGHTS_0"]!);
                var indices = glb.Accessor((int)primitive["indices"]!);
                var material = (string)glb.Json["materials"]![(int)primitive["material"]!]!["name"]!;
                bool loose = material.Contains("_trn_dress", StringComparison.OrdinalIgnoreCase);
                if (pos is not { Components: 3, ComponentType: 5126 } || skin.Components != 4 ||
                    pos.Count != skin.Count || indices.Components != 1)
                    throw new InvalidDataException("Unexpected anatomical source layout.");
                for (int k = 0; k < indices.Count; k++)
                {
                    int i = glb.ReadInt(indices, k, 0);
                    if ((uint)i >= pos.Count) throw new InvalidDataException("Invalid surface index.");
                    var v = new Vector3(glb.ReadFloat(pos, i, 0), glb.ReadFloat(pos, i, 1), glb.ReadFloat(pos, i, 2));
                    if (loose) train.Add(v);
                    if (glb.ReadWeight(skin, i, 3) <= 0 || !blocked.Add(v)) continue;
                    var (x, y, z) = Cell(v);
                    var key = (loose, x, y, z);
                    if (!fixedRows.TryGetValue(key, out var rows)) fixedRows.Add(key, rows = []);
                    rows.Add(v);
                }
            }
        }

        private static float Fade(float x)
        {
            x = Math.Clamp(x, 0, 1);
            return x * x * (3 - 2 * x);
        }

        internal Dictionary<int, float>? Split(Vector3 v, IReadOnlyDictionary<int, float> skin)
        {
            if (skin.Count >= 4 || v.Y > waist.Y + scale * .09f) return null;
            bool loose = train.Contains(v);
            int pair;
            float gain;
            if (v.Y >= waist.Y - scale * .07f)
            {
                pair = 0;
                var d = (v - waist) / scale;
                // A broad front surface with a soft edge, not a sphere through the back.
                float radial = new Vector2(d.Y / .071f, d.Z / .091f).Length();
                gain = .48f * Fade((1 - radial) / .95f) * Fade((d.X + .052f) / .043f)
                    * Fade((.05f - d.X) / .03f);
            }
            else
            {
                int side = v.Z < 0 ? 0 : 1;
                pair = 2 + side * 2;
                var (start, axis) = legs[side];
                float t = Vector3.Dot(v - start, axis) / axis.LengthSquared();
                var d = (v - start - axis * t) / scale;
                // Exclude the groin, knee, opposite leg and hanging train.
                gain = .52f * Fade((t - .10f) / .28f) * Fade((.84f - t) / .34f)
                    * Fade((MathF.Abs(v.Z) / scale - .008f) / .036f)
                    * Fade((.112f - d.Length()) / .046f);
                if (loose) gain *= .43f;
            }
            if (gain < 1f / 255) return null;
            // Bound the influence gradient to nearby four-slot vertices on
            // the same surface. Never let a loose panel pin the skin under it.
            var (cx, cy, cz) = Cell(v);
            for (int x = cx - 1; x <= cx + 1; x++)
            for (int y = cy - 1; y <= cy + 1; y++)
            for (int z = cz - 1; z <= cz + 1; z++)
            {
                if (fixedRows.TryGetValue((loose, x, y, z), out var rows))
                    foreach (var other in rows)
                        gain = Math.Min(gain, Vector3.Distance(v, other) * 10 / scale);
            }
            // Spend the first available slot on the dominant parent. Preserve
            // the total weight of every original animated joint at rest.
            float a = skin.GetValueOrDefault(parents[pair]), b = skin.GetValueOrDefault(parents[pair + 1]);
            int first = a >= b ? pair : pair + 1;
            Dictionary<int, float>? row = null;
            for (int k = 0; k < 2; k++)
            {
                int j = k == 0 ? first : pair + (first == pair ? 1 : 0), p = parents[j];
                if (j < skip) continue;
                float current = skin.GetValueOrDefault(p), amount = gain * current;
                // Use the dominant source when only one slot is free.
                if (skin.Count == 3) amount = Math.Min(gain * (a + b), .8f * current);
                if (amount < 1f / 255 || current - amount < 1f / 255) continue;
                row ??= skin.ToDictionary();
                row[p] = current - amount;
                row.Add(count + j - skip, amount);
                if (!loose) hits[j]++;
                if (row.Count == 4) break;
            }
            return row;
        }

        internal void Validate()
        {
            if (hits.Skip(skip).Any(n => n < 8))
                throw new InvalidDataException($"Insufficient anatomical coverage: {string.Join(", ", hits)}.");
        }
    }
}
