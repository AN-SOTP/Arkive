using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Arkive.Core.Archives;
using Arkive.Core.Viewer.Shaders;

internal sealed class ShaderProbe : IDisposable
{
    private readonly IntPtr _device;
    private readonly CreateShader _vertex;
    private readonly CreateShader _pixel;

    private ShaderProbe()
    {
        const uint warp = 5, sdk = 7;
        Marshal.ThrowExceptionForHR(D3D11CreateDevice(0, warp, 0, 0, 0, 0, sdk, out _device, 0, 0));
        var table = Marshal.ReadIntPtr(_device);
        _vertex = Marshal.GetDelegateForFunctionPointer<CreateShader>(Marshal.ReadIntPtr(table, 12 * IntPtr.Size));
        _pixel = Marshal.GetDelegateForFunctionPointer<CreateShader>(Marshal.ReadIntPtr(table, 15 * IntPtr.Size));
    }

    public static object Run(string releaseDirectory, string cacheDirectory)
    {
        if (!OperatingSystem.IsWindows()) throw new NotSupportedException("Direct3D 11 requires Windows.");
        using var device = new ShaderProbe();
        var index = ShaderCacheIndex.LoadOrBuild(releaseDirectory, Path.Combine(cacheDirectory, "game-shader-index.json"),
            null, ChunkProtectionProviderFactory.CreateWesternGlobal());
        if (index.Document.Maps.Count == 0) throw new InvalidDataException("No shader maps found in ReleasePC.");
        var stages = new Dictionary<(string Id, bool Vertex), bool>();
        var signatures = new Dictionary<(string Id, bool Vertex), DxbcStageParameter[]?>();
        var failures = new SortedDictionary<string, int>();
        var factories = new SortedDictionary<string, Counts>(StringComparer.Ordinal);
        foreach (var map in index.Document.Maps.OrderBy(m => m.CacheIndex))
        {
            if (map.VertexFactoryPixelShaders is null) continue;
            foreach (var (factory, pixel) in map.VertexFactoryPixelShaders)
            {
                if (!factories.TryGetValue(factory, out var counts)) factories[factory] = counts = new Counts();
                counts.PixelReferences++;
                var pixelValid = Validate(pixel, false, map.CacheIndex);
                if (map.VertexFactoryVertexShaders?.GetValueOrDefault(factory) is not { } vertex) continue;
                counts.Paired++;
                if (!Validate(vertex, true, map.CacheIndex) || !pixelValid) continue;
                counts.BothStagesValid++;
                if (signatures[(vertex, true)] is not { } outputs || signatures[(pixel, false)] is not { } inputs)
                    counts.UnknownSignatures++;
                else if (DxbcStageSignature.Covers(outputs, inputs)) counts.InputsCovered++;
                else counts.InputMismatches++;
            }
        }
        return new
        {
            Maps = index.Document.Maps.Count,
            UniqueVertices = stages.Keys.Count(s => s.Vertex),
            UniquePixels = stages.Keys.Count(s => !s.Vertex),
            FailedStages = stages.Values.Count(valid => !valid),
            Failures = failures,
            Factories = factories
        };

        bool Validate(string id, bool vertex, int cache)
        {
            if (stages.TryGetValue((id, vertex), out var valid)) return valid;
            var bytes = index.ReadShader(id, cache);
            var reason = bytes is null ? "absent" : "invalid container";
            valid = false;
            if (bytes is { Length: >= 32 } && bytes.AsSpan(0, 4).SequenceEqual("DXBC"u8))
            {
                var size = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(24));
                // A null output validates bytecode without retaining a shader per permutation.
                if (size >= 32 && size <= bytes.Length)
                {
                    var hr = (vertex ? device._vertex : device._pixel)(device._device, bytes, size, 0, 0);
                    valid = hr == 1;
                    if (valid) signatures[(id, vertex)] = DxbcStageSignature.Read(bytes.AsSpan(0, (int)size), vertex);
                    reason = $"0x{hr:X8}";
                }
            }
            if (!valid)
            {
                var key = (vertex ? "Vertex " : "Pixel ") + reason;
                failures[key] = failures.GetValueOrDefault(key) + 1;
            }
            return stages[(id, vertex)] = valid;
        }
    }

    private sealed class Counts
    {
        public int PixelReferences { get; set; }
        public int Paired { get; set; }
        public int BothStagesValid { get; set; }
        public int InputsCovered { get; set; }
        public int InputMismatches { get; set; }
        public int UnknownSignatures { get; set; }
    }

    public void Dispose() => Marshal.Release(_device);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateShader(IntPtr device, byte[] bytes, nuint length, IntPtr linkage, IntPtr output);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(IntPtr adapter, uint driver, IntPtr software, uint flags,
        IntPtr featureLevels, uint count, uint sdkVersion, out IntPtr device, IntPtr featureLevel, IntPtr context);
}
