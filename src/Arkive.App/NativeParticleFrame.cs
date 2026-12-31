using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using Arkive.Core.Particles;
using Arkive.Core.Viewer.Shaders;

namespace Arkive.App;

public sealed record NativeParticleFrame(float[] View, float[] Projection, float Aspect, float Time,
    NativeParticleGroup[] Groups, NativeParticleMesh[] Meshes, int Omitted, int Width, int Height, byte[]? Depth, byte[]? Colour)
{
    internal const int MaxWidth = 3840, MaxHeight = 2160;
    internal NativeSceneFrame? Scene { get; init; }
    internal NativeOutput Output { get; init; }
    internal bool Resolve2x { get; init; }
    internal int BakeSlot { get; init; }
    internal bool Baking => Output is >= NativeOutput.Albedo and <= NativeOutput.Lit;
    internal (string Material, string Factory)[] Shaders { get; init; } = [];
    internal Matrix4x4[] Sockets { get; init; } = [];

    internal static Matrix4x4 Matrix(ReadOnlySpan<float> m)
    {
        if (m.Length != 16) throw new InvalidDataException("Invalid matrix size.");
        foreach (float v in m)
            if (!float.IsFinite(v)) throw new InvalidDataException("Invalid camera or emitter matrix.");
        return new(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7],
            m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15]);
    }

    internal static readonly Matrix4x4 UnrealAxes = new(1, 0, 0, 0, 0, 0, 1, 0, 0, 1, 0, 0, 0, 0, 0, 1);

    internal Vector4[] ViewConstants(bool worldSpace = false, bool unrealAxes = true)
    {
        var m = Matrix(Projection);
        var clip = new Matrix4x4(m.M11, 0, 0, 0, 0, m.M22, 0, 0, 0, 0, (m.M33 - 1) / 2, -1, 0, 0, m.M43 * 50, 0);
        var camera = Vector3.Zero;
        if (worldSpace)
        {
            var view = unrealAxes ? UnrealAxes * Matrix(View) : Matrix(View);
            view.Translation *= 100;
            if (!Matrix4x4.Invert(view, out var inverse)) throw new InvalidDataException("Invalid view.");
            camera = inverse.Translation;
            clip = view * clip;
        }
        return [new(clip.M11, clip.M12, clip.M13, clip.M14), new(clip.M21, clip.M22, clip.M23, clip.M24),
            new(clip.M31, clip.M32, clip.M33, clip.M34), new(clip.M41, clip.M42, clip.M43, clip.M44), new(camera, 1)];
    }

    internal float[] SceneConstants(float[] values)
    {
        var m = Matrix(Projection);
        var cb = (float[])values.Clone();
        if (cb.Length >= 4)
        {
            cb[0] = cb[2] = cb[3] = 0.5f;
            cb[1] = -0.5f;
        }
        if (cb.Length >= 8)
        {
            cb[4] = cb[5] = 0;
            cb[6] = 2 / (100 * m.M43);
            cb[7] = (1 - m.M33) / (100 * m.M43);
        }
        return cb;
    }
}

public sealed record NativeParticleMesh(float[] Vertices, int[] Indices)
{
    public int Stride { get; init; } = 20;
    internal int VertexCount => Vertices.Length / Stride;
    internal bool Valid { get; private set; }

    internal static NativeParticleMesh? FromParticle(ParticleMeshGeometry mesh, Quaternion turn)
    {
        // Ambient mesh draws use the same stream layout as native-frame.js.
        // Keep them small and unambiguous. Multi-material meshes must be
        // split at section boundaries by the normal skill/attack path.
        if (mesh.Sections is not [{ TriangleCount: > 0 and <= 4096 } section] || mesh.Positions.Length > 8192)
            return null;
        int stride = mesh.TexCoords.Length > 2 ? 24 : 20;
        var vertices = new float[mesh.Positions.Length * stride];
        for (int i = 0; i < mesh.Positions.Length; i++)
        {
            var v = vertices.AsSpan(i * stride, stride);
            new Vector4(Vector3.Transform(mesh.Positions[i], turn) * 100, 1).CopyTo(v);
            Vector4.Transform(mesh.Tangents[i], turn).CopyTo(v[4..]);
            new Vector4(Vector3.Transform(mesh.Normals[i], turn), 1).CopyTo(v[8..]);
            for (int c = 0; c < 4; c++)
                v[12 + c] = mesh.Colours == null ? 1 : mesh.Colours[i * 4 + c] / 255f;
            for (int j = 0; j < Math.Min(4, mesh.TexCoords.Length); j++)
                mesh.TexCoords[j][i].CopyTo(v[(16 + j * 2)..]);
        }
        var indices = new int[section.TriangleCount * 3];
        for (int i = 0; i < indices.Length; i++) indices[i] = mesh.Indices[section.FirstIndex + i];
        var packed = new NativeParticleMesh(vertices, indices) { Stride = stride };
        packed.Validate();
        return packed.Valid ? packed : null;
    }

    internal void Validate()
    {
        Valid = Stride is 20 or 24 && VertexCount > 0 && Vertices.Length % Stride == 0 &&
            !Indices.AsSpan().ContainsAnyExceptInRange(0, VertexCount - 1);
    }
}

public sealed record NativeParticleGroup(string Material, string Factory, float[] Matrix, int MeshIndex,
    float[] Instances, float[] Constants, int Alignment, float[] U, float[] V, float Lift, float[] Pivot, int[] Frames, bool Blend)
{
    public const int Stride = CascadeEmitter.Stride;
    internal const int MaxBeamWords = CascadeProgram.MaxBeamPoints * Stride;
    internal NativeEmitterRequest? Simulation { get; set; }
    internal float Depth { get; set; }
    internal Vector4? Fan { get; set; }
    internal Vector4? DecalDepth { get; init; }
    internal int? SimulatedCount { get; init; }
    internal int Sheets { get; init; } = 1;
    internal Vector2[]? UvSizes { get; init; }
    internal bool ScaleUV { get; init; }
    internal bool MeshAtlas { get; init; }
    internal Quaternion MeshTurn { get; set; } = Quaternion.Identity;
    public int Count => SimulatedCount ?? Instances.Length / Stride;
    public bool Mesh => MeshIndex >= 0;
    private bool Instanced => Factory == "fparticleinstancedmeshvertexfactory";
    public bool Decal => Factory == "flocaldecalvertexfactory" && !Mesh;
    public bool Ribbon => !Mesh && (Factory.StartsWith("fparticlebeamtrail", StringComparison.Ordinal) ||
        Factory.StartsWith("distort:fparticlebeamtrail", StringComparison.Ordinal));

    // Values shared with particle-sim.js. Mode 4 is PSA_Velocity with an EPAL plane lock.
    internal bool Planar => Alignment is 2 or 4;

    internal bool Supported(DxbcStageParameter[] inputs)
    {
        if (Instances.Length % Stride != 0 || Count < 1 || Count > (Ribbon ? CascadeProgram.MaxBeamPoints : CascadeEmitter.Limit) ||
            Count * Stride > Instances.Length ||
            Constants.Length > 16384 || Constants.Length % 4 != 0) return false;
        foreach (float value in Constants)
            if (!float.IsFinite(value)) return false;
        foreach (float value in Instances.AsSpan(0, Count * Stride))
            if (!float.IsFinite(value)) return false;
        if (UvSizes != null)
        {
            if (UvSizes.Length < Count) return false;
            foreach (var size in UvSizes.AsSpan(0, Count))
                if (!float.IsFinite(size.LengthSquared())) return false;
        }
        if ((UvSizes != null || MeshAtlas) && Frames is not [> 0 and <= 4096, > 0 and <= 4096]) return false;
        if (Decal) return Alignment == 2 && U.Length == 3 && V.Length == 3 &&
            inputs.All(p => p.Name is "POSITION" or "TANGENT" or "NORMAL" or "COLOR");
        if (Ribbon && Count < 2) return false;
        if (Mesh) return (Instanced || Factory == "flocalvertexfactory") && inputs.All(p =>
            p.Name is "POSITION" or "TANGENT" or "NORMAL" or "COLOR" ||
            p.Name == "TEXCOORD" && p.Index >= 0 && p.Index <= (Instanced ? 4 : 3));
        return Alignment is >= 0 and <= 4 && U.Length == 3 && V.Length == 3 && Pivot.Length == 2 &&
            Frames is [> 0 and <= 4096, > 0 and <= 4096] && Factory.StartsWith("fparticle", StringComparison.Ordinal) &&
            inputs.Any(p => p.Name == "BLENDWEIGHT") && inputs.All(p =>
                p.Name is "POSITION" or "NORMAL" or "TANGENT" or "BLENDWEIGHT" || p is { Name: "TEXCOORD", Index: >= 0 and <= 3 });
    }

    private static Vector4 Row(float[] values, int at) => new(values[at], values[at + 1], values[at + 2], values[at + 3]);
    private static Vector3 Point(float[] values, int at) => new(values[at], values[at + 1], values[at + 2]);

    internal float? GroundPlane(float platform = 0)
    {
        if (!Planar || Mesh || Ribbon || Count is < 1 or > CascadeEmitter.Limit || Count * Stride > Instances.Length ||
            U.Length != 3 || V.Length != 3) return null;
        var transform = NativeParticleFrame.Matrix(Matrix);
        var u = Vector3.TransformNormal(Point(U, 0), transform);
        var v = Vector3.TransformNormal(Point(V, 0), transform);
        var normal = Vector3.Normalize(Vector3.Cross(u, v));
        if (!(MathF.Abs(normal.Y) > .99999f)) return null;
        var lift = Lift == 0 ? 0 : Lift * .01f * Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitY, transform)).Y;
        var y = Vector3.Transform(Point(Instances, 0), transform).Y;
        if (!float.IsFinite(y + lift) || Math.Min(MathF.Abs(y), MathF.Abs(y - platform)) > (Decal || Lift > 0 || Fan != null ? .20f : .025f)) return null;
        for (int i = 0; i < Count * Stride; i += Stride)
        {
            if (!Decal && Instances[i + 15] != 0) return null;
            if (MathF.Abs(Vector3.Transform(Point(Instances, i), transform).Y - y) > .005f) return null;
        }
        return y + lift;
    }

    internal const int ConstantVectors = 32;
    internal Vector4[] VertexConstants(Matrix4x4 transform, bool distortion = false, Vector4[]? scratch = null)
    {
        var cb = scratch ?? new Vector4[ConstantVectors];
        if (scratch != null) Array.Clear(cb);
        // Exponential fog divides by height falloff even at zero density. Keep that denominator finite.
        void NoFog(int start)
        {
            cb[start].Y = 0.00001f;
            cb[start + 1].W = 1;
            cb[start + 4].X = 1;
        }
        if (Instanced)
        {
            NoFog(2);
            return cb;
        }
        cb[0].X = cb[1].Y = cb[2].Z = cb[3].W = cb[4].W = 1;
        if (Mesh)
        {
            cb[5].X = cb[6].Y = cb[7].Z = 1;
            NoFog(8);
            return cb;
        }
        var horizontal = Planar ? Vector3.Normalize(Vector3.TransformNormal(Point(U, 0), transform)) : Vector3.UnitX;
        var vertical = Planar ? Vector3.Normalize(Vector3.TransformNormal(Point(V, 0), transform)) : Vector3.UnitY;
        cb[6] = new(-vertical, 0);
        cb[7] = new(-horizontal, 0);
        if (Ribbon)
        {
            cb[8].X = 2;
            if (distortion) Array.Copy(cb, 6, cb, 5, 3);
            else NoFog(9);
            return cb;
        }
        var axis = Alignment == 3 ? Vector3.Normalize(Vector3.TransformNormal(Point(U, 0), transform)) : Vector3.UnitY;
        cb[13] = new(-axis, -1);
        cb[15] = Alignment switch { 1 => Vector4.UnitY, 3 => Vector4.UnitZ, _ => Vector4.UnitX };
        var pivot = Factory.Contains("offsetcenter", StringComparison.Ordinal);
        if (pivot) cb[16] = new(0.5f - Pivot[0], 0.5f + Pivot[1], 0, 0);
        if (distortion)
        {
            Array.Copy(cb, 6, cb, 5, 11);
            return cb;
        }
        NoFog(Decal ? 18 : pivot ? 17 : 16);
        return cb;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void WriteSprites(Matrix4x4 transform, DxbcStageParameter[] inputs, Vector3 eye, Span<Vector4> vertices, bool sceneColour = false, bool additive = false)
    {
        var unit = new Vector3(transform.M11, transform.M12, transform.M13).Length();
        var lift = Lift == 0 ? Vector3.Zero : Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitY, transform)) * Lift;
        ReadOnlySpan<int> corners = [0, 1, 2, 0, 2, 3];
        var at = 0;
        for (var i = 0; i < Count * Stride; i += Stride)
        {
            // Some screen-copy shaders derive opacity entirely from UVs. A faded sprite must
            // not stamp the unlit background over earlier particles. Keep the other quads in order.
            if (sceneColour && Instances[i + 7] <= 0)
            {
                vertices.Slice(at, 6 * inputs.Length).Clear();
                at += 6 * inputs.Length;
                continue;
            }
            var center = Vector3.Transform(Point(Instances, i), transform);
            var size = Row(Instances, i + 12);
            var toEye = eye - center;
            center += toEye * (size.W * unit / Math.Max(1e-6f, toEye.Length()));
            if (Lift != 0) center += lift;
            var velocity = Vector3.TransformNormal(Point(Instances, i + 16), transform);
            if (velocity.LengthSquared() < 1e-9f) velocity = Vector3.UnitY;
            // The factory rotates the UV corner (Y down); the simulation rotates the plane (Y up).
            var rotation = -Instances[i + 3];
            if (Alignment == 4)
            {
                // Keep the locked face and turn the card within it. The velocity factory
                // alone would roll the card toward the camera. Work in emitter space so
                // orbiting the camera or moving the socket cannot change its heading.
                var motion = Point(Instances, i + 16);
                float u = Vector3.Dot(motion, Point(U, 0)), v = Vector3.Dot(motion, Point(V, 0));
                if (u * u + v * v > 1e-12f) rotation = MathF.Atan2(u, v);
            }
            // Signed tints (e.g. the Archdemon's cast ring) subtract a black plane from a
            // floating-point target. Additive light has a zero floor, but no upper HDR limit.
            var tint = Row(Instances, i + 4);
            if (additive) tint = Vector4.Max(tint, new Vector4(0, 0, 0, tint.W));
            foreach (var corner in corners)
            {
                var x = corner >= 2 ? 1 : 0;
                var y = corner is 1 or 2 ? 1 : 0;
                if (size.X < 0) x = 1 - x;
                if (size.Y < 0) y = 1 - y;
                Vector2 Uv(float frame)
                {
                    var cell = (int)MathF.Max(0, frame) % (Frames[0] * Frames[1]);
                    return new((cell % Frames[0] + x) / (float)Frames[0], (cell / Frames[0] + y) / (float)Frames[1]);
                }
                var uv = UvSizes == null ? Uv(size.Z) : AtlasUv(i, new(x, y));
                var next = UvSizes == null ? Uv(Instances[i + 19]) : uv;
                foreach (var input in inputs)
                    vertices[at++] = (input.Name, input.Index) switch
                    {
                        ("POSITION", _) => new(center, 1),
                        ("NORMAL", _) => new(center - velocity, 1),
                        ("TANGENT", _) => new(Math.Abs(size.X) * unit, Math.Abs(size.Y) * unit, 1, 0),
                        ("BLENDWEIGHT", _) => new(rotation, corner, 0, 0),
                        ("TEXCOORD", 0) => new(uv.X, uv.Y, next.X, next.Y),
                        ("TEXCOORD", 1) => tint,
                        ("TEXCOORD", 2) => new(Blend && UvSizes == null ? size.Z - MathF.Floor(size.Z) : 0, 0, 0, 0),
                        _ => Row(Instances, i + 8)
                    };
            }
        }
    }

    private int Steps(int i) => SimulatedCount.HasValue && Instances[i + 18] == 0 ? 0 : Math.Clamp((int)Instances[i + 18], 1, 26);

    internal int RibbonVertexCount()
    {
        var total = 0;
        for (var i = 0; i + Stride < Count * Stride; i += Stride) total += Steps(i) * 6;
        return total * Sheets;
    }

    internal void WriteRibbon(Matrix4x4 transform, DxbcStageParameter[] inputs, Span<Vector4> vertices)
    {
        static Vector3 JoinTangent(Vector3 a, Vector3 b)
        {
            var x = a.Length();
            var y = b.Length();
            return x == 0 || y == 0 ? a + b : (a * y + b * x) / (x + y);
        }

        var at = 0;
        var unit = new Vector3(transform.M11, transform.M12, transform.M13).Length();
        Vector3 Position(int i) => Vector3.Transform(Point(Instances, i), transform);
        Vector3 Up(int i) => SimulatedCount.HasValue ? Vector3.TransformNormal(
            new(Instances[i + 3], Instances[i + 13], Instances[i + 14]), transform) : default;
        ReadOnlySpan<int> corners = [0, 1, 2, 0, 2, 3];
        for (var i = 0; i + Stride < Count * Stride; i += Stride)
        {
            var j = i + Stride;
            var steps = Steps(i);
            if (steps == 0) continue;
            var start = Position(i);
            var end = Position(j);
            var up0 = Up(i);
            var up1 = Up(j);
            var m0 = i > 0 && Steps(i - Stride) > 0 ? JoinTangent(start - Position(i - Stride), end - start) : end - start;
            var m1 = j + Stride < Count * Stride && Steps(j) > 0 ? JoinTangent(end - start, Position(j + Stride) - end) : end - start;
            var c = 3 * (end - start) - 2 * m0 - m1;
            var b = m0 + m1 - 2 * (end - start);
            for (var sheet = 0; sheet < Sheets; sheet++)
            for (var k = 0; k < steps; k++)
            foreach (var corner in corners)
            {
                var t = (k + (corner >= 2 ? 1 : 0)) / (float)steps;
                var v = corner is 1 or 2 ? 1f : 0f;
                var center = start + t * (m0 + t * (c + t * b));
                var axis = m0 + t * (2 * c + 3 * t * b);
                if (axis.LengthSquared() < 1e-10f) axis = end - start;
                axis = axis.LengthSquared() < 1e-10f ? Vector3.UnitX : Vector3.Normalize(axis);
                var side = Vector3.Lerp(up0, up1, t);
                if (side.LengthSquared() < 1e-10f) side = Vector3.Cross(axis, -center);
                if (side.LengthSquared() < 1e-10f)
                    side = Vector3.Cross(axis, Math.Abs(axis.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX);
                if (sheet != 0) side = Vector3.Transform(side, Quaternion.CreateFromAxisAngle(axis, MathF.PI * sheet / Sheets));
                var width = Math.Abs(float.Lerp(Instances[i + 12], Instances[j + 12], t)) * unit;
                var position = center + Vector3.Normalize(side) * ((v - 0.5f) * width);
                var uv = Vector4.Lerp(Row(Instances, i + 16), Row(Instances, j + 16), t);
                foreach (var input in inputs)
                    vertices[at++] = (input.Name, input.Index) switch
                    {
                        ("POSITION", _) => new(position, 1),
                        ("NORMAL", _) => new(position - axis, 1),
                        ("TEXCOORD", 0) => new(uv.X, v, uv.Y, v),
                        ("TEXCOORD", 1) => Vector4.Lerp(Row(Instances, i + 4), Row(Instances, j + 4), t),
                        ("TEXCOORD", 2) => Vector4.Lerp(Row(Instances, i + 8), Row(Instances, j + 8), t),
                        _ => Vector4.Zero
                    };
            }
        }
    }

    internal Vector4[] DecalVertices(Matrix4x4 transform, DxbcStageParameter[] inputs, int instance, out Vector4[] cb)
    {
        cb = VertexConstants(transform);
        var i = instance * Stride;
        var origin = Vector3.Transform(Point(Instances, i), transform);
        var (sin, cos) = MathF.SinCos(Instances[i + 3]);
        var u = Vector3.TransformNormal(Point(U, 0), transform);
        var v = Vector3.TransformNormal(Point(V, 0), transform);
        var x = (cos * u + sin * v) * Instances[i + 12];
        var y = (sin * u - cos * v) * Instances[i + 13];
        if (x.LengthSquared() < 1e-8f || y.LengthSquared() < 1e-8f) return [];
        var n = Vector3.Normalize(Vector3.Cross(x, y));
        origin += Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitY, transform)) * Lift;
        // The local decal factory projects positions relative to its origin, not the receiver's baked UVs.
        var du = -x / x.LengthSquared();
        var dv = -y / y.LengthSquared();
        cb[5] = new(du.X, dv.X, 0, 0);
        cb[6] = new(du.Y, dv.Y, 0, 0);
        cb[7] = new(du.Z, dv.Z, 0, 0);
        cb[9] = new(origin, 1);
        cb[11] = new(Vector3.Normalize(x), 0);
        cb[12] = new(Vector3.Normalize(y), 0);
        cb[13] = new(n, 0);
        cb[14] = new(0, 1, 0, 0);
        cb[15] = Vector4.UnitX;
        cb[16] = Vector4.UnitY;
        cb[17] = Vector4.UnitZ;
        var vertices = new Vector4[6 * inputs.Length];
        var at = 0;
        var color = Row(Instances, i + 4);
        ReadOnlySpan<int> corners = [0, 1, 2, 0, 2, 3];
        foreach (var corner in corners)
        {
            var p = origin + x * (corner >= 2 ? 0.5f : -0.5f) + y * (corner is 1 or 2 ? 0.5f : -0.5f);
            foreach (var input in inputs)
                vertices[at++] = input.Name switch
                {
                    "POSITION" => new(p, 1),
                    "NORMAL" => new(n * 0.5f + new Vector3(0.5f), 1),
                    "TANGENT" => new(Vector3.Normalize(x) * 0.5f + new Vector3(0.5f), 1),
                    _ => new(color.Z, color.Y, color.X, color.W)
                };
        }
        return vertices;
    }

    internal bool LocalMesh => Mesh && Factory == "flocalvertexfactory";

    // The instanced factory reads colour, origin and three transformed basis vectors
    // separately. Atlas particles still need per-particle UVs in the vertex stream.
    internal const int InstanceVectors = 5;
    internal bool InstanceStream => Mesh && Instanced && !MeshAtlas;
    internal static int InstanceSlot(DxbcStageParameter input) => input switch
    {
        { Name: "COLOR", Index: 1 } => 0,
        { Name: "TEXCOORD", Index: >= 1 and <= 4 } => input.Index,
        _ => -1
    };

    private Vector2 AtlasUv(int start, Vector2 uv)
    {
        var grid = new Vector2(Frames[0], Frames[1]);
        var extent = Mesh && !ScaleUV ? Vector2.One : Vector2.One / grid;
        if (UvSizes != null)
        {
            var size = UvSizes[start / Stride];
            if (size.X != 0) extent.X = size.X / grid.X;
            if (size.Y != 0) extent.Y = size.Y / grid.Y;
            return new Vector2(Instances[start + (Mesh ? 3 : 14)], Instances[start + 19]) / grid + uv * extent;
        }
        int cell = (int)Math.Max(0, Instances[start + 3]) % (Frames[0] * Frames[1]);
        return new Vector2(cell % Frames[0], cell / Frames[0]) / grid + uv * extent;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal Vector4[] MeshVertices(NativeParticleMesh mesh, Matrix4x4 transform, DxbcStageParameter[] inputs, int instance,
        out Vector4[] constants, bool prepareVertices = true, Vector4[]? scratch = null)
    {
        constants = [];
        var start = instance * Stride;
        var q = Row(Instances, start + 15);
        var scale = Point(Instances, start + 12);
        var placement = Matrix4x4.CreateFromQuaternion(new(q.X, q.Y, q.Z, q.W)) *
            Matrix4x4.CreateTranslation(Point(Instances, start)) * transform;
        var world = Matrix4x4.CreateScale(scale) * placement;
        // A flat receiver may deliberately have zero thickness. Only the normal transform needs an inverse.
        static float NonZero(float x) => MathF.CopySign(MathF.Max(MathF.Abs(x), 1e-4f), x);
        var basis = Matrix4x4.CreateScale(NonZero(scale.X), NonZero(scale.Y), NonZero(scale.Z)) * placement;
        // UE3 applies the type-data turn before the particle's nonuniform scale.
        // Keep vertices shared for local and instanced factories.
        if (MeshTurn != Quaternion.Identity)
        {
            var turn = Matrix4x4.CreateFromQuaternion(MeshTurn);
            world = turn * world;
            basis = turn * basis;
        }
        if (!Matrix4x4.Invert(basis, out var inverse)) return [];
        var normalTransform = Matrix4x4.Transpose(inverse);
        if (InstanceStream)
        {
            constants = scratch ?? new Vector4[InstanceVectors];
            constants[0] = Row(Instances, start + 4);
            constants[1] = new(world.Translation, 0);
            constants[2] = new(world.M11, world.M12, world.M13, 0);
            constants[3] = new(world.M21, world.M22, world.M23, 0);
            constants[4] = new(world.M31, world.M32, world.M33, 0);
            if (!prepareVertices) return [];
            world = normalTransform = basis = Matrix4x4.Identity;
        }
        else if (LocalMesh)
        {
            // The local factory takes positions through LocalToWorld, but the camera ray through
            // WorldToLocal before projecting it onto the original (unscaled) tangent frame.
            constants = VertexConstants(transform, scratch: scratch);
            constants[0] = new(world.M11, world.M12, world.M13, 0);
            constants[1] = new(world.M21, world.M22, world.M23, 0);
            constants[2] = new(world.M31, world.M32, world.M33, 0);
            constants[3] = new(world.Translation, 1);
            constants[4].W = basis.GetDeterminant() < 0 ? -1 : 1;
            constants[5] = new(inverse.M11, inverse.M12, inverse.M13, 0);
            constants[6] = new(inverse.M21, inverse.M22, inverse.M23, 0);
            constants[7] = new(inverse.M31, inverse.M32, inverse.M33, 0);
            if (!prepareVertices) return [];
            world = normalTransform = basis = Matrix4x4.Identity;
        }
        var data = mesh.Vertices;
        bool expand = MeshAtlas && mesh.Indices.Length > 0;
        var count = expand ? mesh.Indices.Length : mesh.VertexCount;
        var vertices = new Vector4[count * inputs.Length];
        var at = 0;
        for (var i = 0; i < count; i++)
        {
            var v = (expand ? mesh.Indices[i] : i) * mesh.Stride;
            var normal = Vector3.Normalize(Vector3.TransformNormal(Point(data, v + 8), normalTransform));
            var tangent = Vector3.Normalize(Vector3.TransformNormal(Point(data, v + 4), basis));
            foreach (var input in inputs)
                vertices[at++] = input.Name switch
                {
                    "POSITION" => new(Vector3.Transform(Point(data, v), world), 1),
                    "NORMAL" => new(normal * 0.5f + new Vector3(0.5f), data[v + 7] * 0.5f + 0.5f),
                    "TANGENT" => new(tangent * 0.5f + new Vector3(0.5f), 1),
                    "COLOR" when Instanced && input.Index == 1 => Row(Instances, start + 4),
                    "COLOR" => new(data[v + 14], data[v + 13], data[v + 12], data[v + 15]),
                    "TEXCOORD" when Instanced && input.Index == 1 => Vector4.Zero,
                    "TEXCOORD" when Instanced && input.Index == 2 => Vector4.UnitX,
                    "TEXCOORD" when Instanced && input.Index == 3 => Vector4.UnitY,
                    "TEXCOORD" when Instanced && input.Index == 4 => Vector4.UnitZ,
                    "TEXCOORD" when MeshAtlas && input.Index == 0 => new(AtlasUv(start, new(data[v + 16], data[v + 17])), 0, 0),
                    "TEXCOORD" when 16 + input.Index * 2 >= mesh.Stride => Vector4.Zero,
                    _ => new(data[v + 16 + input.Index * 2], data[v + 17 + input.Index * 2], 0, 0)
                };
        }
        return vertices;
    }
}
