using System.Text.Json.Nodes;

namespace Arkive.Core.Extraction;

/// <summary>
/// How well the skeleton of an animation glTF matches the bones of a mesh glTF: clips play on the mesh only when the
/// bones have the same names, the same parents and the same rest poses.
/// </summary>
/// <param name="Bones">Bones in the animation file.</param>
/// <param name="Matched">Of those, the ones the mesh file has a bone of the same name for.</param>
/// <param name="SameParent">Of the matched ones, those whose parent has the same name in both files.</param>
/// <param name="LargestPositionDifference">The largest difference between two rest positions, in metres on one axis.</param>
/// <param name="LargestRotationDifference">The largest difference between two rest rotations, in one quaternion number (q and -q count as equal).</param>
/// <param name="Differing">Up to twelve bones that are missing, hang from another parent, or rest more than the tolerances apart.</param>
public sealed record AnimationSkeletonAgreement(
    int Bones,
    int Matched,
    int SameParent,
    double LargestPositionDifference,
    double LargestRotationDifference,
    IReadOnlyList<string> Differing)
{
    /// <summary>Rest positions further apart than this (in metres, plus a hundred-thousandth of the position itself) count as different.</summary>
    public const double PositionTolerance = 1e-5;

    /// <summary>Rest rotations further apart than this in any quaternion number count as different.</summary>
    public const double RotationTolerance = 1e-5;

    /// <summary>True when every bone is in the mesh file with the same parent and the same rest pose.</summary>
    public bool Agrees => Bones > 0 && Matched == Bones && SameParent == Bones && Differing.Count == 0;

    /// <summary>
    /// Compares every bone of an animation glTF with the node of the same name in a mesh glTF. The mesh file prints
    /// its numbers with about six digits, which the tolerances allow for.
    /// </summary>
    /// <exception cref="InvalidDataException">A file is not glTF JSON.</exception>
    public static AnimationSkeletonAgreement Compare(string meshGltfPath, string animationGltfPath)
    {
        var mesh = ReadJoints(meshGltfPath, jointsOnly: true);
        var animation = ReadJoints(animationGltfPath, jointsOnly: true);
        int matched = 0, sameParent = 0;
        double position = 0, rotation = 0;
        var differing = new List<string>();
        foreach (var (name, bone) in animation)
        {
            if (!mesh.TryGetValue(name, out var other))
            {
                if (differing.Count < 12) differing.Add($"{name}: not in the mesh file");
                continue;
            }
            matched++;
            var parents = string.Equals(bone.Parent, other.Parent, StringComparison.Ordinal);
            if (parents) sameParent++;
            double positionDifference = 0, allowed = PositionTolerance;
            for (var axis = 0; axis < 3; axis++)
            {
                positionDifference = Math.Max(positionDifference, Math.Abs(bone.Translation[axis] - other.Translation[axis]));
                allowed = Math.Max(allowed, PositionTolerance + Math.Abs(other.Translation[axis]) * 1e-5);
            }
            double same = 0, opposite = 0;
            for (var number = 0; number < 4; number++)
            {
                same = Math.Max(same, Math.Abs(bone.Rotation[number] - other.Rotation[number]));
                opposite = Math.Max(opposite, Math.Abs(bone.Rotation[number] + other.Rotation[number]));
            }
            var rotationDifference = Math.Min(same, opposite);
            position = Math.Max(position, positionDifference);
            rotation = Math.Max(rotation, rotationDifference);
            if ((!parents || positionDifference > allowed || rotationDifference > RotationTolerance) && differing.Count < 12)
                differing.Add(!parents
                    ? $"{name}: parent {bone.Parent ?? "(none)"} here, {other.Parent ?? "(none)"} in the mesh file"
                    : $"{name}: rest pose differs by {positionDifference:G3} m and {rotationDifference:G3}");
        }
        return new AnimationSkeletonAgreement(animation.Count, matched, sameParent, position, rotation, differing);
    }

    private sealed record Bone(string? Parent, double[] Translation, double[] Rotation);

    // The joints of a file's skins by name, each with its parent's name when that is a joint too.
    private static Dictionary<string, Bone> ReadJoints(string gltfPath, bool jointsOnly)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(File.ReadAllText(gltfPath)); }
        catch (System.Text.Json.JsonException exception)
        {
            throw new InvalidDataException($"{Path.GetFileName(gltfPath)} is not glTF JSON: {exception.Message}", exception);
        }
        var nodes = root?["nodes"] as JsonArray ?? throw new InvalidDataException($"{Path.GetFileName(gltfPath)} has no nodes.");
        var joints = new HashSet<int>();
        foreach (var skin in root?["skins"] as JsonArray ?? [])
            foreach (var joint in skin?["joints"] as JsonArray ?? [])
                if (joint is not null) joints.Add(joint.GetValue<int>());
        var parentOf = new Dictionary<int, int>();
        for (var index = 0; index < nodes.Count; index++)
            foreach (var child in nodes[index]?["children"] as JsonArray ?? [])
                if (child is not null) parentOf[child.GetValue<int>()] = index;
        var bones = new Dictionary<string, Bone>(StringComparer.Ordinal);
        for (var index = 0; index < nodes.Count; index++)
        {
            if (jointsOnly && !joints.Contains(index)) continue;
            var node = nodes[index];
            var name = node?["name"]?.GetValue<string>() ?? string.Empty;
            var parent = parentOf.TryGetValue(index, out var parentIndex) && joints.Contains(parentIndex)
                ? nodes[parentIndex]?["name"]?.GetValue<string>()
                : null;
            bones.TryAdd(name, new Bone(parent, Numbers(node?["translation"], [0, 0, 0]), Numbers(node?["rotation"], [0, 0, 0, 1])));
        }
        return bones;
    }

    private static double[] Numbers(JsonNode? value, double[] fallback) =>
        value is JsonArray array && array.Count == fallback.Length ? array.Select(item => item!.GetValue<double>()).ToArray() : fallback;
}
