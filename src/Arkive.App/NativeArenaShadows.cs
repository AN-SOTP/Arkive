using System.Numerics;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Arkive.App;

public sealed partial class NativeParticleRenderer
{
    private sealed partial class Pass
    {
        private const uint ShadowSize = 2048;
        private ID3D11Texture2D? _staticShadow, _dynamicShadow;
        private ID3D11DepthStencilView? _shadowView;
        private ID3D11ShaderResourceView? _shadowMap;
        private ID3D11Buffer? _shadowCamera, _shadowParticleCamera;
        private ID3D11SamplerState? _shadowSampler;

        private void DrawShadows(NativeSceneFrame scene, Vector4[] frame, NativeParticleFrame particles,
            ParticleEditorAssets assets, CancellationToken token)
        {
            if (arena == null) return;
            bool directional = (_mapEnvironment ?? arena.Lighting).SunBrightness > 0 && frame[75].Y > 0;
            if (_shadowCamera == null || _mapShadowDirty)
            {
                _mapShadowDirty = false;
                var centre = _mapView == null ? Vector3.Zero : Rgb(_mapView.Focus);
                var light = directional ? Vector3.Normalize(new Vector3(frame[75].X, frame[75].Y, frame[75].Z)) : Vector3.UnitY;
                var up = MathF.Abs(light.Y) > .98f ? Vector3.UnitZ : Vector3.UnitY;
                var vp = Matrix4x4.CreateLookAt(centre + light * 80, centre, up) *
                         Matrix4x4.CreateOrthographic(72, 72, .1f, 160);
                var data = (Vector4[])frame.Clone();
                var matrices = System.Runtime.InteropServices.MemoryMarshal.Cast<Vector4, Matrix4x4>(data.AsSpan(0, 8));
                matrices[0] = vp;
                Matrix4x4.Invert(vp, out matrices[1]);
                data[8] = new(centre + light * 80, 1);
                if (_shadowCamera == null) _shadowCamera = Keep(device.CreateBuffer<Vector4>(data, BindFlags.ConstantBuffer));
                else context.UpdateSubresource(data, _shadowCamera);
                // The game mesh factories take centimetres; the scene and its light projection use metres.
                var particleView = Matrix4x4.CreateScale(.01f) * vp;
                Vector4[] view = [new(particleView.M11, particleView.M12, particleView.M13, particleView.M14),
                    new(particleView.M21, particleView.M22, particleView.M23, particleView.M24),
                    new(particleView.M31, particleView.M32, particleView.M33, particleView.M34),
                    new(particleView.M41, particleView.M42, particleView.M43, particleView.M44), new(light * 8000, 1)];
                _shadowParticleCamera ??= Keep(device.CreateBuffer<Vector4>(view, BindFlags.ConstantBuffer));
                _dynamicShadow ??= Keep(device.CreateTexture2D(Format.R32_Typeless, ShadowSize, ShadowSize, mipLevels: 1,
                    bindFlags: BindFlags.DepthStencil | BindFlags.ShaderResource));
                _shadowView ??= Keep(device.CreateDepthStencilView(_dynamicShadow,
                    new DepthStencilViewDescription(DepthStencilViewDimension.Texture2D, Format.D32_Float)));
                _shadowMap ??= Keep(device.CreateShaderResourceView(_dynamicShadow,
                    new ShaderResourceViewDescription(ShaderResourceViewDimension.Texture2D, Format.R32_Float, 0, 1)));
                var sampler = SamplerDescription.LinearClamp;
                sampler.Filter = Filter.ComparisonMinMagLinearMipPoint;
                sampler.ComparisonFunc = ComparisonFunction.LessEqual;
                _shadowSampler ??= Keep(device.CreateSamplerState(sampler));
                if (directional)
                {
                    _staticShadow ??= Keep(device.CreateTexture2D(Format.D32_Float, ShadowSize, ShadowSize, mipLevels: 1, bindFlags: BindFlags.DepthStencil));
                    using var depth = device.CreateDepthStencilView(_staticShadow);
                    using var mask = device.CreatePixelShader(NativeShaders.Compile(ZoneSource, "ShadowPS"));
                    context.ClearDepthStencilView(depth, DepthStencilClearFlags.Depth, 1, 0);
                    SetShadowTarget(depth);
                    CullScenery(vp);
                    context.IASetInputLayout(_arenaLayout);
                    context.VSSetShader(_arenaVs);
                    context.PSSetShader(mask);
                    context.PSSetSampler(1, _tile!);
                    DrawBatches(_arenaDraws);
                    context.IASetInputLayout(_groundLayout);
                    context.VSSetShader(_groundVs);
                    context.PSSetShader(null);
                    foreach (var draw in _ground)
                    {
                        context.IASetVertexBuffer(0, draw.Vertices, GroundStride);
                        context.IASetIndexBuffer(draw.Indices, Format.R16_UInt, 0);
                        context.DrawIndexed(draw.Count, 0, 0);
                    }
                    context.ClearState();
                }
            }
            if (directional && _staticShadow != null) context.CopyResource(_dynamicShadow!, _staticShadow);
            else context.ClearDepthStencilView(_shadowView!, DepthStencilClearFlags.Depth, 1, 0);
            SetShadowTarget(_shadowView!);
            DrawSections(scene, SurfacePass.Opaque);
            var budget = (_verticesLeft, _drawsLeft, _submittedLeft);
            DrawSolidEmitters(particles, assets, null, token, _shadowParticleCamera);
            (_verticesLeft, _drawsLeft, _submittedLeft) = budget;
            context.ClearState();
        }

        private void SetShadowTarget(ID3D11DepthStencilView target)
        {
            context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            context.RSSetState(_raster ??= device.CreateRasterizerState(RasterizerDescription.CullNone));
            context.OMSetRenderTargets(Array.Empty<ID3D11RenderTargetView>(), target);
            context.RSSetViewport(0, 0, ShadowSize, ShadowSize);
            context.VSSetConstantBuffer(1, _shadowCamera!);
        }

        private void BindShadows()
        {
            if (_shadowMap == null) return;
            context.PSSetConstantBuffer(5, _shadowCamera!);
            context.PSSetShaderResource(15, _shadowMap);
            context.PSSetSampler(2, _shadowSampler!);
        }
    }
}
