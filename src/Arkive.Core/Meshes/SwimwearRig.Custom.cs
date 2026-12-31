using System.Numerics;
using Arkive.Core.Inspection;

namespace Arkive.Core.Meshes;

internal static partial class SwimwearRig
{
    // Lower's unused spine has a different bind pose. Anchor the abdomen to the
    // pelvis only. Local offsets below are in the verified 142A bind frames.
    internal static (OutfitHelperRig.Helper Helper, Vector3 Local)[] Helpers(string mesh, bool custom) =>
        !custom || mesh != Lower ? [] :
        [
            (OutfitHelperRig.Anatomical[1], new(.061355f, 0, -.087158f)),
            (OutfitHelperRig.Anatomical[2], new(.146673f, -.000489f, -.017671f)),
            (OutfitHelperRig.Anatomical[3], new(.146673f, -.000708f, -.017663f)),
            (OutfitHelperRig.Anatomical[4], new(.146673f,  .000489f, -.017671f)),
            (OutfitHelperRig.Anatomical[5], new(.146673f,  .000709f, -.017663f))
        ];

    private static float Fade(float x)
    {
        x = Math.Clamp(x, 0, 1);
        return x * x * (3 - 2 * x);
    }

    internal static void TransferSpatial(string mesh, byte[] data, SkeletalMeshNativeLayoutEvidence source,
        Dictionary<uint, SkeletalMeshGlbVertex> vertices, string[] bones)
    {
        bool upper = mesh == Upper;
        var samples = SkeletalMeshSemanticDecoder.DecodeLod(data, source, source.Lods[0]);
        var names = Names(mesh);
        var helpers = Helpers(mesh, true);
        var parents = helpers.Select(h => Array.IndexOf(bones, h.Helper.Parent)).ToArray();
        if (bones.Length != 242 || parents.Contains(-1)) throw new InvalidDataException("Unexpected body rig.");
        var slots = source.Bones.Select(b => Array.IndexOf(names, b.Name)).ToArray();
        var section = source.Lods[0].Sections.Single(s => s.MaterialIndex == 1);
        var pool = samples.Indices.Skip(section.FirstIndex).Take(section.TriangleCount * 3).Distinct()
            .Where(i => Math.Abs(samples.Positions[i].Z) < .15f && (upper
                ? samples.Positions[i].Y is > .875f and < 1.09f && samples.Positions[i].X > -.056f
                : samples.Positions[i].Y is > .615f and < .835f && samples.Positions[i].X < -.027f)).ToArray();
        var counts = new int[helpers.Length + 2];
        var sums = new float[names.Length];
        foreach (var (id, v) in vertices)
        {
            var p = v.Position;
            float z = Math.Abs(p.Z);
            if (z > .18f || (upper ? p.Y is < .89f or > 1.08f || p.X < -.037f : p.Y is < .46f or > .854f)) continue;
            var row = v.SkinWeights.ToDictionary();
            bool left = p.Z < 0;
            if (upper || (p.Y is > .634f and < .819f && p.X < -.042f))
            {
                // Register the larger silhouette with the donor's anatomical envelope.
                // Truncated smooth kernels, split on the sagittal plane; independent of UVs.
                var q = upper ? new Vector3(p.X * .575f, .98f + (p.Y - .973f) * .84f, p.Z * .90f)
                              : new Vector3(p.X * .84f, .733f + (p.Y - .708f) * .82f, p.Z * .81f);
                Array.Clear(sums);
                float sum = 0;
                foreach (int i in pool)
                {
                    var sample = samples.Positions[i];
                    if (sample.Z * p.Z < 0) continue;
                    float d = 1 - Vector3.DistanceSquared(sample, q) / (upper ? .001225f : .0016f);
                    if (d <= 0) continue;
                    float kernel = d * d * d;
                    sum += kernel;
                    for (int k = 0; k < 4; ++k)
                    {
                        int j = slots[samples.Joints[i * 4 + k]];
                        if (j >= 0) sums[j] += samples.Weights[i][k] * kernel;
                    }
                }
                float taper = Fade(z / .018f) * (upper
                    ? Fade((p.X + .027f) / .059f) * Fade((p.Y - .89f) / .05f) * Fade((1.08f - p.Y) / .055f)
                      * Fade((.131f - z) / .036f)
                    : Fade((-.042f - p.X) / .047f) * Fade((p.Y - .634f) / .042f) * Fade((.819f - p.Y) / .061f));
                if (sum > .0001f && taper > 0)
                {
                    var moving = Enumerable.Range(0, sums.Length).Select(i => (Bone: bones.Length+i, Weight: sums[i]*taper/sum))
                        .Where(t => t.Weight >= 1f/255).OrderByDescending(t => t.Weight).Take(upper ? 3 : 1).ToArray();
                    if (moving.Length > 0)
                    {
                        var kept = row.OrderByDescending(k => k.Value).Take(4-moving.Length).ToArray();
                        var scale = (1 - moving.Sum(t => t.Weight)) / kept.Sum(t => t.Value);
                        if (!float.IsFinite(scale) || scale <= 0) throw new InvalidDataException("Bad transfer weights.");
                        row = kept.ToDictionary(t => t.Key, t => t.Value * scale);
                        foreach (var weight in moving) row.Add(weight.Bone, weight.Weight);
                        counts[left ? 0 : 1]++;
                    }
                }
            }

            if (!upper)
            {
                float belly = .44f * Fade(p.X/.045f) * Fade((.854f-p.Y)/.056f)
                    * Fade((p.Y-.717f)/.065f) * Fade((.103f-z)/.077f);
                float leg = .39f * Fade((p.Y-.46f)/.11f) * Fade((.71f-p.Y)/.105f) * Fade((z-.01f)/.034f);
                for (int j = 0; j < helpers.Length && row.Count < 4; ++j)
                {
                    if (!row.TryGetValue(parents[j], out float value)) continue;
                    float amount = value * (j == 0 ? belly : (j <= 2) == left ? leg : 0);
                    if (amount < 1f/255) continue;
                    row[parents[j]] -= amount;
                    row.Add(bones.Length + names.Length + j, amount);
                    counts[2+j]++;
                }
            }
            vertices[id] = v with { SkinWeights = row, InfluenceCount = row.Count };
        }
        if (counts.Any(n => n < 5))
            throw new InvalidDataException($"Incomplete motion transfer for {mesh}: {string.Join(",", counts)}.");
    }
}
