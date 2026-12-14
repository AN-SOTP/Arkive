using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Arkive.Core.Particles;
using Arkive.Core.Viewer;

namespace Arkive.App;

internal sealed partial class NativeCascade
{
    private NativeSceneSource? _scene;
    private float[][] _streams = [];
    private NativeSection[] _sections = [];
    private Dictionary<string, int>? _bones;

    private NativeParticleActor CreateActor(NativeSceneFrame frame, Matrix4x4[] sockets)
    {
        if (_bones == null)
        {
            _bones = new(StringComparer.OrdinalIgnoreCase);
            if (_scene != null)
            {
                using var json = JsonDocument.Parse(_scene.Json);
                if (json.RootElement.TryGetProperty("bones", out var list))
                    foreach (var bone in list.Deserialize<ModelViewerBone[]>(ModelViewerSceneService.JsonOptions) ?? [])
                        _bones.TryAdd(bone.Name, bone.Index);
            }
        }
        return new(_streams, _sections, frame.Poses, sockets, _bones);
    }
}

internal sealed class NativeParticleActor(float[][] streams, NativeSection[] sections, NativePose?[] poses,
    Matrix4x4[] sockets, IReadOnlyDictionary<string, int> bones) : IParticleActor
{
    public bool TrySample(ParticleActorSource source, Vector3 sample, out Vector3 worldPosition, out Quaternion rotation)
    {
        worldPosition = default;
        rotation = Quaternion.Identity;
        if (source.Socket)
        {
            if (sockets.Length == 0) return false;
            var socket = sockets[(int)(sample.X * sockets.Length)];
            worldPosition = socket.Translation;
            return Matrix4x4.Decompose(socket, out _, out rotation, out _);
        }
        if (poses.Length != sections.Length || sections.Length == 0) return false;
        int total = 0;
        for (int i = 0; i < sections.Length; i++)
            if (poses[i] is { } pose && source.Static == (pose.Bones.Length == 0)) total += sections[i].Indices.Length;
        if (total == 0) return false;
        int choice = Math.Min(total - 1, (int)(sample.X * total));
        for (int i = 0; i < sections.Length; i++)
        {
            if (poses[i] is not { } pose || source.Static != (pose.Bones.Length == 0)) continue;
            var section = sections[i];
            if (choice >= section.Indices.Length) { choice -= section.Indices.Length; continue; }
            var stream = streams[section.Stream];
            var indices = section.Indices;
            int start = choice - choice % 3;
            if (source.Bones.Count > 0 && !Allowed(source, stream, indices[choice]))
            {
                int retry = 0;
                do
                {
                    if (++retry > Math.Min(100, indices.Length)) return false;
                    choice = (choice + 1) % indices.Length;
                } while (!Allowed(source, stream, indices[choice]));
                start = choice - choice % 3;
            }
            if (!source.Surface && !source.Orient) worldPosition = Point(stream, indices[choice], pose);
            else
            {
                var a = Point(stream, indices[start], pose);
                var b = Point(stream, indices[start + 1], pose);
                var c = Point(stream, indices[start + 2], pose);
                worldPosition = source.Surface ? Vector3.Lerp(a, Vector3.Lerp(b, c, sample.Y), MathF.Sqrt(sample.Z))
                    : choice == start ? a : choice == start + 1 ? b : c;
                var normal = Vector3.Cross(b - a, c - a);
                if (source.Orient && normal.LengthSquared() > 1e-12f)
                    rotation = Quaternion.CreateFromRotationMatrix(Matrix4x4.CreateWorld(Vector3.Zero,
                        Vector3.Normalize(b - a), Vector3.Normalize(normal)));
            }
            return float.IsFinite(worldPosition.LengthSquared());
        }
        return false;
    }

    private bool Allowed(ParticleActorSource source, float[] stream, int index)
    {
        int start = 30 * index;
        foreach (var name in source.Bones)
            if (bones.TryGetValue(name, out int id))
                for (int j = 0; j < 4; j++)
                    if (stream[start + 26 + j] > 0 && (int)stream[start + 22 + j] == id) return true;
        return false;
    }

    private static Vector3 Point(float[] stream, int index, NativePose pose)
    {
        var matrices = MemoryMarshal.Cast<float, Matrix4x4>(pose.Transform);
        var joints = MemoryMarshal.Cast<float, Matrix4x4>(pose.Bones);
        var vertex = stream.AsSpan(30 * index, 30);
        var point = new Vector3(vertex[..3]);
        if (!joints.IsEmpty)
        {
            var bind = Vector3.Transform(point, matrices[1]);
            point = Vector3.Zero;
            for (int j = 0; j < 4; j++)
            {
                int joint = (int)vertex[22 + j];
                if ((uint)joint < joints.Length) point += Vector3.Transform(bind, joints[joint]) * vertex[26 + j];
            }
        }
        return Vector3.Transform(point, matrices[0]);
    }
}
