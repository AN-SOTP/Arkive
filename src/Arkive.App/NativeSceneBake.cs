using System.IO;
using System.Numerics;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Arkive.App;

public sealed partial class NativeParticleRenderer
{
    private sealed partial class Pass
    {
        private ID3D11Buffer? _bakeConstants;
        private ID3D11VertexShader? _coverageVertex;
        private ID3D11PixelShader? _coveragePixel, _bakePixel;

        private const string BakeShader = SceneShader + """

            struct Footprint { float4 pos : SV_Position; float3 world : TEXCOORD0; };
            Footprint CoverageVS(Vertex i) {
                float4 w; float3 n,t;
                skin(i,w,n,t);
                Footprint o;
                o.pos = projectVertex(i,w);
                o.world = w.xyz;
                return o;
            }
            void CoveragePS(Footprint f, out float4 position : SV_Target0, out float mask : SV_Target1) {
                position = float4(f.world,1);
                mask = 1;
            }
            float4 BakePS(float4 p : SV_Position) : SV_Target {
                int3 at = int3(p.xy,0);
                if (depth.Load(at).x >= 1) return 0;
                float4 e = emission.Load(at);
                float opacity = bakeTile.w >= 2 ? saturate(abs(e.a)) : 1;
                if (bakeTile.z == 3) return float4(saturate(surface.Load(at).zw),0,opacity);
                float3 c = bakeTile.w == 1 || bakeTile.w == 3 ? e.rgb : albedo.Load(at).rgb;
                if (bakeTile.z == 4) {
                    float z;
                    c = Shade(p,z).rgb;
                }
                return float4(saturate(c),opacity);
            }
            """;

        private NativeParticleResult Bake(NativeParticleFrame frame, Span<byte> output, CancellationToken token)
        {
            var scene = frame.Scene!;
            var sections = Enumerable.Range(0, _sections.Length)
                .Where(i => _sections[i].Slot == frame.BakeSlot && scene.Poses[i] != null).ToArray();
            if (sections.Length == 0) throw new InvalidDataException("Missing UV bake geometry.");
            var material = Resolve(frame.BakeSlot);
            int flags = (material.Deferred ? 0 : 1) | (material.Transparent ? 2 : 0);
            _coverageVertex ??= Keep(device.CreateVertexShader(NativeShaders.Compile(BakeShader, "CoverageVS", "vs_5_0")));
            _coveragePixel ??= Keep(device.CreatePixelShader(NativeShaders.Compile(BakeShader, "CoveragePS", "ps_5_0")));
            _bakePixel ??= Keep(device.CreatePixelShader(NativeShaders.Compile(BakeShader, "BakePS", "ps_5_0")));
            using var position = device.CreateRenderTargetView(_target!);
            using var positions = device.CreateShaderResourceView(_target!);
            using var mask = device.CreateTexture2D(Format.R8_UNorm, _width, _height, mipLevels: 1, bindFlags: BindFlags.RenderTarget);
            using var coverage = device.CreateRenderTargetView(mask);
            context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            context.VSSetConstantBuffer(1, _bakeConstants);
            context.ClearRenderTargetView(coverage, new Color4(0, 0, 0, 0));
            context.OMSetRenderTargets([position, coverage], null);
            DrawTiles(SurfacePass.Coverage);
            context.ClearDepthStencilView(_depthView!, DepthStencilClearFlags.Depth, 1, 0);
            foreach (var target in _gbuffer)
                if (target != null) context.ClearRenderTargetView(target, new Color4(0, 0, 0, 0));
            context.OMSetRenderTargets(_gbuffer, _depthView);
            context.OMSetDepthStencilState(_always);
            DrawTiles(SurfacePass.Bake);
            var format = frame.Output == NativeOutput.Surface ? Format.R8G8B8A8_UNorm : Format.R8G8B8A8_UNorm_SRgb;
            using var result = device.CreateTexture2D(format, _width, _height, mipLevels: 1, bindFlags: BindFlags.RenderTarget);
            using var targetView = device.CreateRenderTargetView(result);
            context.OMSetRenderTargets(targetView, null);
            context.OMSetBlendState(null);
            context.CopyResource(_sampled!, _depth!);
            context.IASetInputLayout(null);
            context.VSSetShader(_quad);
            context.PSSetShader(_bakePixel);
            context.PSSetConstantBuffer(1, _bakeConstants);
            context.PSSetConstantBuffer(7, Tile(0, 0));
            for (uint i = 0; i < 3; i++) context.PSSetShaderResource(i, _inputs[i]);
            context.PSSetShaderResource(3, _textures[(Arkive.Core.Particles.ParticleShaderPlanner.SceneDepth, false)]);
            context.PSSetShaderResource(4, _environment!);
            context.PSSetShaderResource(24, positions);
            context.PSSetSampler(0, _filtered!);
            context.Draw(3, 0);
            context.ClearState();
            int bytes = frame.Width * frame.Height * 4;
            ReadBake(result, format, frame.Width * 4, output[..bytes]);
            ReadBake(mask, Format.R8_UNorm, frame.Width, output[bytes..]);
            return new(null, "UV bake", 0, 0, true);

            ID3D11Buffer Tile(int x, int y) => Buffer(new[] { new Vector4(x, y, (int)frame.Output, flags) }, BindFlags.ConstantBuffer, 39);
            void DrawTiles(SurfacePass pass)
            {
                int[] offsets = [0, -1, 1];
                foreach (var x in offsets)
                foreach (var y in offsets)
                {
                    token.ThrowIfCancellationRequested();
                    context.VSSetConstantBuffer(7, Tile(x, y));
                    foreach (var i in sections) DrawSections(scene, pass, i);
                }
            }
        }

        private void ReadBake(ID3D11Texture2D sourceTexture, Format format, int stride, Span<byte> output)
        {
            using var staging = device.CreateTexture2D(format, _width, _height, mipLevels: 1,
                bindFlags: BindFlags.None, usage: ResourceUsage.Staging, cpuAccessFlags: CpuAccessFlags.Read);
            context.CopyResource(staging, sourceTexture);
            var mapped = context.Map(staging, 0, MapMode.Read);
            try
            {
                int pitch = checked((int)mapped.RowPitch);
                var data = mapped.AsSpan(checked(pitch * (int)_height));
                for (int y = 0; y < _height; y++) data.Slice(pitch * y, stride).CopyTo(output[(stride * y)..]);
            }
            finally { context.Unmap(staging, 0); }
        }
    }
}
