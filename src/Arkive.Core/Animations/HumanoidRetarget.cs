using System.Numerics;
using Arkive.Core.Extraction;

namespace Arkive.Core.Animations;

internal readonly record struct JointPose(Vector3 Position, Quaternion Rotation)
{
    public JointPose Child(JointPose local) => new(Position + Vector3.Transform(local.Position, Rotation),
        Quaternion.Normalize(Rotation * local.Rotation));
}

internal sealed record SourceJoint(string Name, int Id, int Parent, JointPose Rest);
internal sealed record HumanoidTake(SourceJoint[] Bones, JointPose[][] Samples, double Seconds);

/// <summary>Fit one sampled, Y-up humanoid to the selected character, in model space.</summary>
internal static class HumanoidRetarget
{
    private static string Key(string name)
    {
        name = name[(name.LastIndexOfAny([':', '|']) + 1)..];
        var key = new string(name.Where(char.IsAsciiLetterOrDigit).ToArray()).ToLowerInvariant();
        if (key.StartsWith("mixamorig", StringComparison.Ordinal))
            key = key[9..].TrimStart("0123456789".ToCharArray());
        return key;
    }

    private static Dictionary<int, int> Map(SourceJoint[] bones, AnimationSkeleton rig)
    {
        var lookup = bones.Select((b, i) => (Name: Key(b.Name), Index: i)).ToLookup(x => x.Name, x => x.Index);
        var source = new Dictionary<int, int>();
        void Pair(string name, bool required, params string[] aliases)
        {
            int target = rig.IndexOf("bip001-" + name);
            var matches = aliases.Append("bip001-" + name).SelectMany(a => lookup[Key(a)]).Distinct().ToArray();
            if (matches.Length > 1)
                throw new InvalidDataException($"Multiple source joints match {name}. Export one character per file.");
            if (target <= 0 || matches.Length == 0)
            {
                if (required) throw new InvalidDataException(target <= 0 ? $"The target has no {name} track."
                    : $"Missing source joint: {aliases[0]}. Use a humanoid skeleton with Mixamo, Unreal or Bip001 bone names.");
                return;
            }
            source.Add(target, matches[0]);
        }
        Pair("pelvis", true, "hips", "pelvis");
        Pair("spine", true, "spine", "spine_01");
        Pair("spine1", false, "spine1", "spine_02");
        Pair("spine2", false, "spine2", "spine_03");
        Pair("neck", false, "neck", "neck_01");
        Pair("head", true, "head");
        foreach (var (p, s) in new[] { ("l", "Left"), ("r", "Right") })
        {
            Pair($"{p}-clavicle", false, s + "Shoulder", "clavicle_" + p);
            Pair($"{p}-upperarm", true, s + "Arm", "upperarm_" + p);
            Pair($"{p}-forearm", true, s + "ForeArm", "lowerarm_" + p);
            Pair($"{p}-hand", true, s + "Hand", "hand_" + p);
            Pair($"{p}-thigh", true, s + "UpLeg", "thigh_" + p);
            Pair($"{p}-calf", true, s + "Leg", "calf_" + p);
            Pair($"{p}-foot", true, s + "Foot", "foot_" + p);
            Pair($"{p}-toe0", false, s + "ToeBase", "ball_" + p);
            string[] fingers = ["Thumb", "Index", "Middle", "Ring", "Pinky"];
            for (int f = 0; f < fingers.Length; f++)
                for (int j = 0; j < 3; j++)
                    Pair($"{p}-finger{f}{(j == 0 ? "" : j.ToString())}", false,
                        $"{s}Hand{fingers[f]}{j + 1}", $"{fingers[f]}_0{j + 1}_{p}");
        }

        // Helpers may intervene, but each matched chain must belong to the same body.
        var parents = bones.ToDictionary(b => b.Id, b => b.Parent);
        foreach (var (index, input) in source)
        {
            int parent = rig.Bones[index].ParentIndex;
            while (parent >= 0 && !source.ContainsKey(parent)) parent = rig.Bones[parent].ParentIndex;
            if (parent < 0) continue;
            int ancestor = bones[input].Parent;
            int expected = bones[source[parent]].Id;
            for (int depth = 0; depth < bones.Length && ancestor != expected; depth++)
            {
                if (!parents.TryGetValue(ancestor, out int next)) break;
                ancestor = next;
            }
            if (ancestor != expected)
                throw new InvalidDataException($"Unexpected source hierarchy for {bones[input].Name}. Check the limb and parent bones.");
        }
        return source;
    }

    private static Vector3 Direction(Vector3 v) => v.LengthSquared() > 1e-12f && float.IsFinite(v.LengthSquared())
        ? Vector3.Normalize(v) : throw new InvalidDataException("Degenerate source bind pose. Export the full rest skeleton.");

    private static Quaternion Align(Vector3 from, Vector3 to)
    {
        var a = Direction(from);
        var b = Direction(to);
        var q = new Quaternion(Vector3.Cross(a, b), 1 + Math.Clamp(Vector3.Dot(a, b), -1, 1));
        if (q.LengthSquared() < 1e-10f) throw new InvalidDataException("A limb is reversed in the source bind pose.");
        return Quaternion.Normalize(q);
    }

    public static AuthoredMotion Convert(HumanoidTake take, AnimationSkeleton rig, AnimationTranslationRule rule,
        float hz, CancellationToken token, out int mapped)
    {
        var source = Map(take.Bones, rig);
        mapped = source.Count;
        int Bone(string suffix) => rig.IndexOf("bip001-" + suffix);
        int pelvis = Bone("pelvis");
        bool move = rule.Animates(rig.Bones[pelvis].Name, false);
        var rest = AnimationGltfWriter.RestPose(rig).Select(x => new JointPose(x.Position, x.Rotation)).ToArray();
        var bind = new JointPose[rest.Length];
        bind[0] = rest[0];
        for (int i = 1; i < rest.Length; i++) bind[i] = bind[rig.Bones[i].ParentIndex].Child(rest[i]);

        // Both poses are Y-up in metres. Derive facing from the hips, not the file exporter.
        int left = Bone("l-thigh"), right = Bone("r-thigh");
        Vector3 Across(Vector3 v) => Direction(v with { Y = 0 });
        var a = Across(take.Bones[source[left]].Rest.Position - take.Bones[source[right]].Rest.Position);
        var b = Across(bind[left].Position - bind[right].Position);
        var yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(Vector3.Cross(a, b).Y, Vector3.Dot(a, b)));
        Vector3 Rotate(Vector3 v) => Vector3.Transform(v, yaw);
        Vector3 Origin(int i) => Rotate(take.Bones[source[i]].Rest.Position);
        if (Origin(Bone("head")).Y <= Origin(pelvis).Y)
            throw new InvalidDataException("Expected an upright humanoid bind pose.");
        var contacts = new List<int>();
        var correction = new Quaternion[rest.Length];
        Array.Fill(correction, Quaternion.Identity);
        float sourceLength = 0, targetLength = 0;

        foreach (string side in new[] { "l-", "r-" })
        {
            void Aim(string start, string end, bool leg)
            {
                int joint = Bone(side + start), tip = Bone(side + end);
                Vector3 to = Origin(tip) - Origin(joint);
                Vector3 from = bind[tip].Position - bind[joint].Position;
                correction[joint] = Align(from, to);
                if (leg)
                {
                    sourceLength += to.Length();
                    targetLength += from.Length();
                }
            }
            Aim("thigh", "calf", true);
            Aim("calf", "foot", true);
            Aim("upperarm", "forearm", false);
            Aim("forearm", "hand", false);
            foreach (int i in source.Keys)
            {
                var name = rig.Bones[i].Name;
                if (i == Bone(side + "hand") || name.StartsWith("bip001-" + side + "finger", StringComparison.OrdinalIgnoreCase))
                    correction[i] = correction[Bone(side + "forearm")];
            }
            contacts.Add(Bone(side + "foot"));
            int toe = Bone(side + "toe0");
            if (source.ContainsKey(toe)) contacts.Add(toe);
        }

        float scale = targetLength / sourceLength;
        foreach (var (i, s) in source)
            correction[i] = Quaternion.Inverse(yaw * take.Bones[s].Rest.Rotation) * correction[i] * bind[i].Rotation;

        var world = new JointPose[rest.Length];
        world[0] = bind[0];
        int frames = take.Samples.Length;
        var tracks = rig.Bones.Select(bone => new MotionTrack(bone.Name,
            Enumerable.Repeat(bone.Rotation, frames).ToArray(), Enumerable.Repeat(bone.Position, frames).ToArray())).ToArray();
        for (int f = 0; f < frames; f++)
        {
            token.ThrowIfCancellationRequested();
            var sample = take.Samples[f];
            Vector3 Delta(int i) => Rotate(sample[source[i]].Position - take.Bones[source[i]].Rest.Position) * scale;
            for (int i = 1; i < rest.Length; i++)
            {
                var parent = world[rig.Bones[i].ParentIndex];
                world[i] = parent.Child(rest[i]);
                if (!source.TryGetValue(i, out int s)) continue;
                var rotation = Quaternion.Normalize(yaw * sample[s].Rotation * correction[i]);
                world[i] = world[i] with { Rotation = rotation };
                if (move && i == pelvis) world[i] = world[i] with { Position = bind[i].Position + Delta(i) };
                var q = Quaternion.Normalize(Quaternion.Inverse(parent.Rotation) * rotation);
                var key = new Quaternion(-q.X, q.Z, -q.Y, q.W);
                var keys = tracks[i].Rotations;
                keys[f] = f > 0 && Quaternion.Dot(key, keys[f - 1]) < 0 ? -key : key;
            }

            // Preserve ankle/toe height relative to the bind pose, including jumps. Never move the root.
            if (move)
            {
                float dy = float.NegativeInfinity;
                foreach (var k in contacts)
                    dy = MathF.Max(dy, bind[k].Position.Y + Delta(k).Y - world[k].Position.Y);
                var parent = world[rig.Bones[pelvis].ParentIndex];
                var pos = Vector3.Transform(world[pelvis].Position + Vector3.UnitY * dy - parent.Position,
                    Quaternion.Inverse(parent.Rotation));
                tracks[pelvis].Positions[f] = new Vector3(pos.X, -pos.Z, pos.Y) * 100;
            }
        }
        return AuthoredMotion.FromBaked(new(frames, hz, tracks), rig);
    }
}
