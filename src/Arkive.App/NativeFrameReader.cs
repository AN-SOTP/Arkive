using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Arkive.Core.Viewer;

namespace Arkive.App;

// Wire order is shared with writeFrame in native-frame.js. Parse only a private copy of the WebView buffer.
internal ref struct NativeFrameReader(ReadOnlySpan<byte> data)
{
    private ReadOnlySpan<byte> _data = data;

    private ReadOnlySpan<byte> Take(int bytes)
    {
        if ((uint)bytes > _data.Length) throw new InvalidDataException("Truncated particle frame.");
        var slice = _data[..bytes];
        _data = _data[bytes..];
        return slice;
    }

    private int Int() => BitConverter.ToInt32(Take(4));
    private float Float() => BitConverter.ToSingle(Take(4));
    private int Count(int limit)
    {
        int n = Int();
        return n >= 0 && n <= limit ? n : throw new InvalidDataException("Invalid particle count.");
    }

    private string Name()
    {
        int bytes = Count(1024);
        return Encoding.UTF8.GetString(Take((bytes + 3) & ~3)[..bytes]);
    }

    private float[] Floats(int n) => MemoryMarshal.Cast<byte, float>(Take(n * 4)).ToArray();

    public NativeParticleFrame Read(ref byte[] depth, ref byte[] colour, NativeParticleMesh[] previous)
    {
        var version = Int();
        var reuse = (version & 16) != 0;
        var hints = (version & 32) != 0;
        bool export = (version & 64) != 0;
        bool extraUvs = (version & 128) != 0;
        bool sockets = (version & 256) != 0;
        bool resolve2x = (version & 512) != 0;
        bool fans = (version & 1024) != 0;
        bool turns = (version & 2048) != 0;
        version &= ~(16 | 32 | 64 | 128 | 256 | 512 | 1024 | 2048);
        if (version is not (1 or 3 or 5 or 7 or 13 or 15)) throw new InvalidDataException("Unknown particle frame version.");
        if (export && (version & 2) == 0) throw new InvalidDataException("Export requires a native scene.");
        var output = export ? (NativeOutput)Count(6) : NativeOutput.Live;
        int slot = export ? Count(4095) : 0;
        bool baking = output is >= NativeOutput.Albedo and <= NativeOutput.Lit;
        int width = Count(baking ? 2048 : NativeParticleFrame.MaxWidth);
        int height = Count(baking ? 2048 : NativeParticleFrame.MaxHeight);
        if (width == 0 || height == 0) throw new InvalidDataException("Empty scene.");
        if (resolve2x && (export || (version & 2) == 0 || ((width | height) & 1) != 0))
            throw new InvalidDataException("Invalid supersampled scene.");
        float aspect = Float(), time = Float();
        var view = Floats(16);
        var projection = Floats(16);
        var shaders = new (string Material, string Factory)[hints ? Count(128) : 0];
        for (int i = 0; i < shaders.Length; i++) shaders[i] = (Name(), Name());
        var meshes = new NativeParticleMesh[Count(1024)];
        int remaining = 2_400_000;
        for (int i = 0; i < meshes.Length; i++)
        {
            int prior = reuse ? Count(previous.Length) : 0;
            int stride = extraUvs && prior == 0 ? Int() : 20;
            if (stride is not (20 or 24)) throw new InvalidDataException("Invalid mesh vertex stride.");
            var mesh = meshes[i] = prior > 0 ? previous[prior - 1] :
                new(Floats(Count(remaining)), MemoryMarshal.Cast<byte, int>(Take(Count(120000) * 4)).ToArray()) { Stride = stride };
            remaining -= mesh.Vertices.Length + mesh.Indices.Length;
            if (remaining < 0) throw new InvalidDataException("Particle mesh budget exceeded.");
            if (prior == 0) mesh.Validate();
        }
        var histories = new Matrix4x4[(version & 8) == 0 ? 0 : Count(1024)][];
        for (int i = 0; i < histories.Length; i++)
        {
            var poses = Take(Count(7201) * 64);
            foreach (float value in MemoryMarshal.Cast<byte, float>(poses))
                if (!float.IsFinite(value)) throw new InvalidDataException("Invalid emitter pose.");
            histories[i] = MemoryMarshal.Cast<byte, Matrix4x4>(poses).ToArray();
        }
        var groups = new NativeParticleGroup[Count(1024)];
        for (int i = 0; i < groups.Length; i++)
        {
            groups[i] = new(Name(), Name(), Floats(16), Int(), Floats(Count(NativeParticleGroup.MaxBeamWords)), Floats(Count(16384)),
                Int(), Floats(3), Floats(3), Float(), Floats(2), [Int(), Int()], Int() != 0);
            if (fans && Count(1) == 1)
            {
                var fan = new Vector4(Float(), Float(), Float(), Float());
                if ((version & 2) == 0 || !float.IsFinite(fan.X + fan.Y + fan.Z) ||
                    !(fan.W > MathF.PI / 2 && fan.W < MathF.PI)) throw new InvalidDataException("Invalid ground effect fan.");
                groups[i].Fan = fan;
            }
            if (turns && groups[i].Mesh)
            {
                var turn = new Quaternion(Float(), Float(), Float(), Float());
                if (turn.LengthSquared() is not (>= .999f and <= 1.001f))
                    throw new InvalidDataException("Invalid particle mesh orientation.");
                groups[i].MeshTurn = Quaternion.Normalize(turn);
            }
            if ((version & 4) == 0) continue;
            groups[i].Depth = Float();
            int id = Count(int.MaxValue);
            if (id == 0) continue;
            if (groups[i].Instances.Length != 0) throw new InvalidDataException("Unexpected particle instances.");
            int seed = Int(), tick = Count(int.MaxValue - 1), stop = Count(int.MaxValue);
            float ground = Float();
            var anchor = NativeParticleFrame.Matrix(MemoryMarshal.Cast<byte, float>(Take(64)));
            int generation = (version & 8) == 0 ? 0 : Int();
            int history = (version & 8) == 0 ? 0 : Count(histories.Length);
            groups[i].Simulation = new(id, seed, tick, stop, ground, anchor, generation, history == 0 ? null : histories[history - 1]);
        }
        if ((version & 2) != 0)
        {
            var transforms = new Matrix4x4[sockets ? Count(512) : 0];
            for (int i = 0; i < transforms.Length; i++) transforms[i] = NativeParticleFrame.Matrix(Floats(16));
            var scene = ReadScene();
            if (!_data.IsEmpty) throw new InvalidDataException("Extra scene data.");
            return new(view, projection, aspect, time, groups, meshes, 0, width, height, null, null)
                { Scene = scene, Shaders = shaders, Output = output, BakeSlot = slot, Sockets = transforms, Resolve2x = resolve2x };
        }
        int bytes = width * height * 4;
        if (_data.Length != bytes * 2) throw new InvalidDataException("Incomplete scene buffers.");
        if (depth.Length != bytes) depth = new byte[bytes];
        if (colour.Length != bytes) colour = new byte[bytes];
        Take(bytes).CopyTo(depth);
        Take(bytes).CopyTo(colour);
        return new(view, projection, aspect, time, groups, meshes, 0, width, height, depth, colour);
    }

    private NativeSceneFrame ReadScene()
    {
        float ground = Float();
        var background = Floats(3);
        var streams = new float[Count(64)][];
        for (int i = 0; i < streams.Length; i++)
        {
            var vertices = streams[i] = Floats(Count(8_000_000));
            if (vertices.Length == 0 || vertices.Length % 30 != 0) throw new InvalidDataException("Invalid scene vertices.");
        }
        var sectionCount = Count(256);
        var sections = new NativeSection[streams.Length == 0 ? 0 : sectionCount];
        var poses = new NativePose?[sectionCount];
        for (int i = 0; i < sectionCount; i++)
        {
            if (streams.Length > 0)
            {
                var stream = Count(streams.Length - 1);
                var slot = Count(4095);
                var indices = MemoryMarshal.Cast<byte, int>(Take(Count(2_000_000) * 4)).ToArray();
                if (indices.Length == 0 || indices.Length % 3 != 0 || indices.Any(n => (uint)n >= streams[stream].Length / 30))
                    throw new InvalidDataException("Invalid scene indices.");
                sections[i] = new(stream, slot, indices);
            }
            if (Count(1) == 0) continue;
            var matrix = Floats(32);
            int length = Int();
            var bones = length switch
            {
                >= 0 and <= 16000 => Floats(length),
                < 0 when length >= -i && poses[-1 - length] is { } source => source.Bones,
                _ => throw new InvalidDataException("Invalid skeleton reference.")
            };
            var constants = Floats(Count(16384));
            if (bones.Length % 16 != 0 || constants.Length % 4 != 0) throw new InvalidDataException("Invalid pose.");
            poses[i] = new(matrix, bones, constants);
        }
        var overlays = new NativeOverlay[Count(1024)];
        for (int i = 0; i < overlays.Length; i++)
        {
            var kind = Count(NativeOverlay.Ground);
            var vertices = Floats(Count(kind == NativeOverlay.Ground ? 16 : 4_000_000));
            if (kind == NativeOverlay.Ground ? vertices.Length != 16 || !Array.TrueForAll(vertices, float.IsFinite)
                : kind == 3 ? vertices.Length != 4 : vertices.Length % 7 != 0)
                throw new InvalidDataException("Invalid overlay vertices.");
            overlays[i] = new(kind, vertices);
        }
        var lights = Floats(Count(32) * 8);
        var mode = Count(0x1F0FF);
        if ((mode >> 8 & 31) > 16) throw new InvalidDataException("Invalid shader output.");
        if ((mode >> 2 & 7) > 5) throw new InvalidDataException("Invalid material mode.");
        var backdrop = Count(2);
        var blur = Float();
        var sun = Floats(3);
        var colour = Floats(3);
        if (!float.IsFinite(blur) || blur is < 0 or > 1 || !sun.All(float.IsFinite) || !colour.All(float.IsFinite))
            throw new InvalidDataException("Invalid scene lighting.");
        var orbit = (mode & 0x10000) != 0 ? Float() : 0;
        if (!float.IsFinite(orbit) || orbit is < 0 or > 100000) throw new InvalidDataException("Invalid camera distance.");
        Vector3? grade = null;
        if ((mode & 0x4000) != 0)
        {
            var adjustments = new Vector3(Float(), Float(), Float());
            if (!float.IsFinite(adjustments.LengthSquared())) throw new InvalidDataException("Invalid image adjustments.");
            grade = Vector3.Clamp(adjustments, new(-3, 0, 0), new(3, 2, 3));
        }
        var lighting = new NativeLighting(mode & 3, backdrop, blur, sun, colour, ReadMap(environment: true), ReadMap())
        {
            Flags = (mode >> 2 & 31) | ((mode & 0x2000) != 0 ? NativeLighting.Legacy : 0),
            Channel = mode >> 8 & 31,
            Creator = (mode & 0x8000) != 0,
            Grade = grade,
            Map = (mode & 128) == 0 ? null : ReadMapOptions()
        };
        return new(ground, background, streams, sections, poses, overlays, lights, lighting) { OrbitDistance = orbit };
    }

    private NativeProbe? ReadMap(bool environment = false)
    {
        var kind = Count(environment ? 5 : 4);
        if (kind == 0) return null;
        if (kind == 1) throw new InvalidDataException("Unsupported reflection source.");
        int width = Count(2048), height = Count(1536);
        var values = Floats(6);
        if (width < 1 || height < 1 || !values.All(float.IsFinite) ||
            kind == 2 && (width != 1 || height != 1) || kind == 3 && height != width * 6)
            throw new InvalidDataException("Invalid native reflection source.");
        if (kind == 5)
        {
            if (width != GameEnvironmentCube.Size || height != width * 6) throw new InvalidDataException("Invalid game cubemap.");
            var bytes = Take(GameEnvironmentCube.Length);
            foreach (float coefficient in MemoryMarshal.Cast<byte, float>(bytes[(6 * GameEnvironmentCube.FaceBytes)..]))
                if (!float.IsFinite(coefficient)) throw new InvalidDataException("Invalid sky lighting.");
            return new(kind, width, height, values, bytes.ToArray());
        }
        return new(kind, width, height, values, Take(width * height * 4).ToArray());
    }
    private int[] MapIndices() => MemoryMarshal.Cast<byte, int>(Take(Count(2_000_000) * 4)).ToArray();
    private NativeMapOptions ReadMapOptions()
    {
        var options = new NativeMapOptions(Count(65536) - 1, Count(1) != 0, Float(), Floats(3), Floats(8),
            MapIndices(), MapIndices(), MapIndices(), MapIndices());
        if (!float.IsFinite(options.Clip) || !options.Focus.All(float.IsFinite) || !options.Tint.All(float.IsFinite)
            || options.Hidden.Length % 2 != 0) throw new InvalidDataException("Invalid map settings.");
        return options;
    }
}

internal sealed record NativeMapOptions(int Environment, bool Baked, float Clip, float[] Focus, float[] Tint,
    int[] Visible, int[] Hidden, int[] Layers, int[] Materials);

internal sealed record NativeProbe(int Kind, int Width, int Height, float[] Values, byte[] Pixels);

internal sealed record NativeLighting(int Mode, int Background, float Blur, float[] Sun, float[] Colour,
    NativeProbe? Environment, NativeProbe? Sky)
{
    public const int Legacy = 32;
    public const int Width = 768, Height = 1024;
    public int Flags { get; init; }
    public int Channel { get; init; }
    public bool Creator { get; init; }
    public Vector3? Grade { get; init; }
    public NativeMapOptions? Map { get; init; }
}

internal sealed record NativeSection(int Stream, int Slot, int[] Indices);
internal sealed record NativePose(float[] Transform, float[] Bones, float[] Constants);
internal sealed record NativeOverlay(int Kind, float[] Vertices)
{
    public const int Ground = 5;
}
internal sealed record NativeSceneFrame(float Ground, float[] Background, float[][] Streams, NativeSection[] Sections,
    NativePose?[] Poses, NativeOverlay[] Overlays, float[] Lights, NativeLighting Lighting)
{
    public float OrbitDistance { get; init; }
}
