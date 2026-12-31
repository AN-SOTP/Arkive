using System.Numerics;
using Arkive.Core.Discovery;
using Arkive.Core.Particles;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Arkive.App;

public sealed partial class NativeParticleRenderer
{
    private sealed partial class Pass
    {
        // The angle-based pass takes positive view depth in centimetres in G,
        // a tiled field of random unit vectors and a view ray whose Z is 1.
        private const string OcclusionSource = """
            cbuffer Settings : register(b0) {
                float4 centre, tile, projection, radius, halo, remap, fade, limit;
            };
            struct V { float2 uv : TEXCOORD0; float3 ray : TEXCOORD1; float4 pos : SV_Position; };
            V OcclusionVS(uint i : SV_VertexID) {
                V o;
                o.uv = float2((i<<1)&2,i&2);
                o.ray = float3((o.uv-centre.zw)/projection.xy,1);
                o.pos = float4(o.uv*float2(2,-2)+float2(-1,1),0,1);
                return o;
            }
            // Three corners of a full-resolution 2x2 footprint. The client
            // derives the fourth. Clamp the last row/column for odd dimensions.
            struct D {
                float2 a : TEXCOORD0; float2 b : TEXCOORD1;
                float2 c : TEXCOORD2; float4 pos : SV_Position;
            };
            D DownsampleVS(uint i : SV_VertexID) {
                D o;
                float2 uv = float2((i<<1)&2,i&2);
                float2 mid = uv * centre.zw;
                o.a = mid-centre.xy;
                o.b = mid+float2(centre.x,-centre.y);
                o.c = mid+float2(-centre.x,centre.y);
                o.pos = float4(uv*float2(2,-2)+float2(-1,1),0,1);
                return o;
            }
            """;

        internal static readonly Lazy<Task> OcclusionWarmup = NativeShaders.Warmup(OcclusionSource,
            "OcclusionVS", "DownsampleVS");

        private ID3D11VertexShader? _occlusionVertex, _downsampleVertex;
        private ID3D11PixelShader? _occlusionDepth, _occlusionPixel, _coarsePixel;
        private ID3D11RenderTargetView? _coarseTarget;
        private ID3D11ShaderResourceView? _coarseInput;
        private ID3D11Buffer? _coarseConstants, _fineConstants, _depthConversion, _footprint;
        private bool _closeupOcclusion;
        private ID3D11RenderTargetView? _distanceTarget, _occlusionTarget;
        private ID3D11ShaderResourceView? _distanceInput, _occlusionInput, _rotationTile;
        private ID3D11Buffer? _occlusionSettings;
        private ID3D11SamplerState? _nearestClamp, _nearestWrap;
        private bool _occlusionUnavailable;
        private uint _occlusionWidth, _occlusionHeight;

        private ID3D11Buffer? PrepareOcclusion(Matrix4x4 projection, Matrix4x4 view, float? creatorPower)
        {
            // Both client kernels reconstruct positions from perspective depth.
            if (_occlusionUnavailable || index == null || projection.M11 <= 0 || projection.M22 <= 0 ||
                projection.M34 != -1 || projection.M44 != 0 || projection.M43 >= 0 ||
                _width < 4 || _height < 4) return null;
            var post = (_mapEnvironment ?? arena?.Lighting)?.PostProcess;
            float power = creatorPower ?? post?.OcclusionPower ?? ZonePostProcess.DefaultOcclusionPower;
            if (power <= 0) return null;
            if (_occlusionPixel == null)
            {
                try
                {
                    if (arena == null && source?.PlayerCloseup == true && !index.CloseupDown.IsEmpty && !index.CloseupUp.IsEmpty)
                    {
                        try
                        {
                            _occlusionDepth = Keep(device.CreatePixelShader(index.CloseupDepth.Span));
                            _coarsePixel = Keep(device.CreatePixelShader(index.CloseupDown.Span));
                            _occlusionPixel = Keep(device.CreatePixelShader(index.CloseupUp.Span));
                            _closeupOcclusion = true;
                        }
                        catch (SharpGen.Runtime.SharpGenException) { } // Fall back to the ordinary scene kernel.
                    }
                    if (!_closeupOcclusion)
                    {
                        if (index.AngleOcclusion.IsEmpty) { _occlusionUnavailable = true; return null; }
                        _occlusionDepth = Keep(device.CreatePixelShader(index.DepthRange.Span));
                        _occlusionPixel = Keep(device.CreatePixelShader(index.AngleOcclusion.Span));
                    }
                    _occlusionVertex = Keep(device.CreateVertexShader(NativeShaders.Compile(OcclusionSource, "OcclusionVS", "vs_5_0")));
                    _downsampleVertex = Keep(device.CreateVertexShader(NativeShaders.Compile(OcclusionSource, "DownsampleVS", "vs_5_0")));
                    _nearestClamp = Keep(device.CreateSamplerState(SamplerDescription.PointClamp));
                    _nearestWrap = Keep(device.CreateSamplerState(SamplerDescription.PointWrap));
                    // Stable stratified rotations. Never advance a random seed when
                    // playback is paused, when seeking or when exporting a frame.
                    var tile = new Vector4[64];
                    for (int i = 0; i < tile.Length; i++)
                    {
                        float z = _closeupOcclusion ? 0 : ((i * 37) % 64 + .5f) / 32 - 1;
                        float r = MathF.Sqrt(1 - z*z), theta = i * 2.3999632f;
                        tile[i] = new Vector4(MathF.Cos(theta)*r, MathF.Sin(theta)*r, z, 1)*.5f + new Vector4(.5f);
                    }
                    using var texture = device.CreateTexture2D(Format.R32G32B32A32_Float, 8, 8, mipLevels: 1, bindFlags: BindFlags.ShaderResource);
                    context.UpdateSubresource(tile, texture, 0, 8*16);
                    _rotationTile = Keep(device.CreateShaderResourceView(texture));
                }
                catch (SharpGen.Runtime.SharpGenException)
                {
                    _occlusionUnavailable = true;
                    return null;
                }
            }
            if (_occlusionInput == null)
            {
                _occlusionWidth = (_width + 1) / 2;
                _occlusionHeight = (_height + 1) / 2;
                void Target(Format format, out ID3D11RenderTargetView output, out ID3D11ShaderResourceView input, bool full = false)
                {
                    using var texture = device.CreateTexture2D(format,
                        full ? _width : _occlusionWidth, full ? _height : _occlusionHeight, mipLevels: 1,
                        bindFlags: BindFlags.RenderTarget | BindFlags.ShaderResource);
                    _sceneTargets.Add(output = device.CreateRenderTargetView(texture));
                    _sceneTargets.Add(input = device.CreateShaderResourceView(texture));
                }
                if (_closeupOcclusion)
                {
                    Target(Format.R16G16B16A16_Float, out _distanceTarget, out _distanceInput);
                    Target(Format.R16_Float, out _coarseTarget, out _coarseInput);
                    Target(Format.R16_Float, out _occlusionTarget, out _occlusionInput, full: true);
                }
                else
                {
                    Target(Format.R32G32_Float, out _distanceTarget, out _distanceInput);
                    Target(Format.R16G16_Float, out _occlusionTarget, out _occlusionInput);
                }
            }
            float inverse = 1/(projection.M43*100);
            Vector4[] conversion = [default, new(0,0,inverse,-projection.M33*inverse)];
            Vector4[] footprint = [new(.5f/_width,.5f/_height,2f*_occlusionWidth/_width,2f*_occlusionHeight/_height)];
            _depthConversion = Buffer(conversion, BindFlags.ConstantBuffer, 48);
            _footprint = Buffer(footprint, BindFlags.ConstantBuffer, 49);
            if (_closeupOcclusion) PrepareCloseupConstants(projection, view, creatorPower ?? 2);

            // Authored radius, halo rejection and distance fade are in Unreal units.
            // Limit the projected kernel for close inspection of small models.
            Vector4[] parameters = [
                new(0,0,.5f,.5f), new(_occlusionWidth/8f,_occlusionHeight/8f,0,0),
                new(projection.M11*.5f,-projection.M22*.5f,projection.M33,projection.M43*100),
                new(70,0,15,0), new(.015f,0,0,0),
                new(power,1,0,arena == null ? .1f : 0), new(1500,1f/(200000-1500),0,0),
                new(.12f/Math.Max(.1f,projection.M22),0,0,0)
            ];
            return Buffer(parameters, BindFlags.ConstantBuffer, 45);
        }

        private void PrepareCloseupConstants(Matrix4x4 p, Matrix4x4 view, float power)
        {
            // The client G-buffer stores normals in UE world axes. Our viewer
            // swaps Y and Z, and view space has negative forward Z.
            Vector4 x = new(view.M11, view.M12, -view.M13, 0);
            Vector4 y = new(view.M31, view.M32, -view.M33, 0);
            Vector4 z = new(view.M21, view.M22, -view.M23, 0);
            Vector4 clip = new(.5f,-.5f,.5f,.5f), projection = new(p.M11,p.M22/p.M11,0,0);
            // BG_PCSelect02.CharacterCloseupScene. Radius is inherited from
            // AmbientOcclusionEffect. The two kernel scales, depth bias per
            // pixel and relative weight are estimates of runtime settings.
            const float radius = 25;
            Vector4 remap = new(power,1,.2f,.03f), fade = new(500,1f/(4000-500),0,0);
            Vector4[] coarse = [
                clip, x, y, z, default, new(_occlusionWidth/8f,_occlusionHeight/8f,0,0),
                projection, new(radius,2/(p.M11*_occlusionWidth),0,0), remap
            ];
            Vector4[] fine = [
                clip, new(1f/_occlusionWidth,1f/_occlusionHeight,0,0), x, y, z, default,
                new(_width/8f,_height/8f,0,0), projection, new(radius*.25f,2/(p.M11*_width),.5f,0), remap, fade
            ];
            _coarseConstants = Buffer(coarse, BindFlags.ConstantBuffer, 46);
            _fineConstants = Buffer(fine, BindFlags.ConstantBuffer, 47);
        }

        private void DrawOcclusion()
        {
            context.IASetInputLayout(null);
            context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            context.RSSetState(_raster ??= device.CreateRasterizerState(RasterizerDescription.CullNone));
            context.RSSetViewport(0, 0, _occlusionWidth, _occlusionHeight);
            context.OMSetBlendState(null);
            context.OMSetRenderTargets(_distanceTarget!, null);
            context.VSSetShader(_downsampleVertex!);
            context.VSSetConstantBuffer(0, _footprint!);
            context.PSSetConstantBuffer(0, _footprint!);
            context.PSSetConstantBuffer(2, _depthConversion!);
            context.PSSetSampler(0, _nearestClamp!);
            var depth = _textures[(ParticleShaderPlanner.SceneDepth, false)];
            context.PSSetShaderResource(0, _closeupOcclusion ? _inputs[1] : depth);
            if (_closeupOcclusion)
            {
                context.PSSetShaderResource(1, depth);
                context.PSSetSampler(1, _nearestClamp!);
            }
            context.PSSetShader(_occlusionDepth!);
            context.Draw(3, 0);
            context.VSSetShader(_occlusionVertex!);
            context.VSSetConstantBuffer(0, _occlusionSettings!);
            context.PSSetConstantBuffer(0, _occlusionSettings!);
            context.OMSetRenderTargets(_closeupOcclusion ? _coarseTarget! : _occlusionTarget!, null);
            context.PSSetShaderResource(0, _distanceInput!);
            context.PSSetShaderResource(1, _rotationTile!);
            if (_closeupOcclusion)
            {
                context.PSSetShaderResource(2, depth);
                context.PSSetSampler(2, _nearestWrap!);
                context.PSSetConstantBuffer(0, _coarseConstants!);
                context.PSSetShader(_coarsePixel!);
                context.Draw(3, 0);

                // The second kernel also requires the unfiltered normal and
                // depth at the destination pixel for its edge-aware upsample.
                context.RSSetViewport(0, 0, _width, _height);
                context.OMSetRenderTargets(_occlusionTarget!, null);
                context.PSSetShaderResource(0, depth);
                context.PSSetShaderResource(1, _inputs[1]);
                context.PSSetShaderResource(2, _rotationTile!);
                context.PSSetShaderResource(3, _coarseInput!);
                context.PSSetShaderResource(4, _distanceInput!);
                context.PSSetShaderResource(5, depth);
                context.PSSetSampler(2, _nearestClamp!);
                context.PSSetSampler(3, _nearestClamp!);
                context.PSSetSampler(4, _nearestClamp!);
                context.PSSetSampler(5, _nearestWrap!);
                context.PSSetConstantBuffer(0, _fineConstants!);
            }
            else context.PSSetSampler(1, _nearestWrap!);
            context.PSSetShader(_occlusionPixel!);
            context.Draw(3, 0);
            context.PSUnsetShaderResources(0, 6);
            context.PSUnsetSamplers(0, 6);
            context.PSUnsetConstantBuffers(0, 3);
            context.RSSetViewport(0, 0, _width, _height);
        }
    }
}
