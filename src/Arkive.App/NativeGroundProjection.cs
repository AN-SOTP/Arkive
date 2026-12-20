using System.Numerics;
using Vortice.Direct3D;
using Vortice.Direct3D11;

namespace Arkive.App;

public sealed partial class NativeParticleRenderer
{
    private sealed partial class Pass
    {
        private ID3D11RenderTargetView? _floorTarget;
        private ID3D11ShaderResourceView? _floorDepth;
        private ID3D11RenderTargetView[]? _arenaTargets;
        private ID3D11VertexShader? _warningVertex;
        private ID3D11PixelShader? _warningPixel;
        private ID3D11RenderTargetView? _groundFxView;
        private ID3D11ShaderResourceView? _groundFxInput;
        private ID3D11PixelShader? _groundFxPixel;

        private const string ProjectionSource = SceneShader + """
            Texture2D<float> floorDepth : register(t10);
            Texture2D groundEffects : register(t11);
            cbuffer Plane : register(b6) { float sourceY, terrain; float4 fan, decalDepth; };
            float3 floorPoint(float4 screen) {
                float z = floorDepth.Load(int3(screen.xy,0));
                clip(z>0 ? 1 : -1);
                float2 ndc = screen.xy*viewport.xy*float2(2,-2)+float2(-1,1);
                float4 world = mul(float4(ndc,z,1),inverseVP);
                return world.xyz/world.w;
            }
            float4 ProjectFx(float4 screen : SV_Position) : SV_Target {
                float3 world;
                if (terrain) world = floorPoint(screen);
                else {
                    float2 ndc = screen.xy*viewport.xy*float2(2,-2)+float2(-1,1);
                    float4 nearPos = mul(float4(ndc,.5,1),inverseVP);
                    float3 ray = nearPos.xyz-eye.xyz*nearPos.w;
                    clip(abs(ray.y)-.000001);
                    float t = (sourceY-eye.y)/ray.y;
                    clip(t);
                    world = eye.xyz+ray*t;
                }
                if (fan.w>0) {
                    float2 d = world.xz-fan.xy;
                    clip(dot(d,float2(cos(fan.z),sin(fan.z)))-length(d)*cos(fan.w));
                }
                if (!terrain) return groundEffects.Load(int3(screen.xy,0));
                float opacity = 1;
                if (decalDepth.y > 0) {
                    float depth = sourceY - world.y;
                    float2 span = float2(depth-decalDepth.x,decalDepth.y-depth);
                    clip(span);
                    float2 fade = decalDepth.zw > 0 ? saturate(span / max(.0001,decalDepth.zw)) : 1;
                    opacity = min(fade.x,fade.y);
                }
                world.y = sourceY;
                float4 p = mul(float4(world,1),viewProjection);
                clip(p.w-.0001);
                float2 uv = p.xy/p.w*float2(.5,-.5)+.5;
                clip(min(uv,1-uv));
                return groundEffects.SampleLevel(filtered,uv,0) * opacity;
            }
            cbuffer Warning : register(b2) {
                float4 placement, shape, lineColour, fill;
            };
            float4 WarningVS(uint id : SV_VertexID) : SV_Position {
                float2 lo = 1, hi = -1;
                float2 x = placement.zw, y = float2(-x.y,x.x);
                [unroll] for (uint i=0; i<8; i++) {
                    float2 local = shape.w ? float2(i&1 ? shape.x : 0, i&2 ? shape.z : -shape.z)
                                           : float2(i&1 ? shape.x : -shape.x, i&2 ? shape.x : -shape.x);
                    float2 centre = placement.xy+local.x*x+local.y*y;
                    float height = platform.x + (i&4 ? platform.y : -platform.y);
                    float4 p = mul(float4(centre.x,height,centre.y,1),viewProjection);
                    lo = min(lo,p.xy/max(.0001,p.w));
                    hi = max(hi,p.xy/max(.0001,p.w));
                }
                return float4(lerp(lo-viewport.xy*4,hi+viewport.xy*4,float2(id&1,id>>1)),0,1);
            }
            float4 WarningPS(float4 screen : SV_Position) : SV_Target {
                float2 p = floorPoint(screen).xz-placement.xy;
                float2 d = float2(dot(p,placement.zw),dot(p,float2(-placement.w,placement.z)));
                float along = shape.w ? d.x : length(d);
                float edge = shape.x-along;
                if (shape.w) edge = min(edge,min(d.x,shape.z-abs(d.y)));
                else {
                    if (shape.y>0) edge = min(edge,along-shape.y);
                    if (shape.z<3.14159) {
                        float2 ray = float2(cos(shape.z),sin(shape.z));
                        float2 q = float2(d.x,abs(d.y));
                        float side = q.x*ray.y-q.y*ray.x;
                        edge = min(edge,dot(ray,q)<0 ? sign(side)*along : side);
                    }
                }
                float pixel = clamp(fwidth(edge),.001,.16);
                float outline = saturate(1-abs(edge)/pixel)*lineColour.a;
                float progress = shape.w ? shape.x*fill.y : lerp(shape.y,shape.x,fill.y);
                float area = 1-(1-fill.x)*(1-(along<=progress ? fill.z : 0));
                float alpha = 1-(1-outline)*(1-area*saturate(.5+edge/pixel));
                return float4(lineColour.rgb,alpha);
            }
            """;

        private void BeginGroundEffects(bool terrain)
        {
            if (_groundFxView == null)
            {
                using var layer = device.CreateTexture2D(Hdr, _width, _height, mipLevels: 1,
                    bindFlags: BindFlags.RenderTarget | BindFlags.ShaderResource);
                _sceneTargets.Add(_groundFxView = device.CreateRenderTargetView(layer));
                _sceneTargets.Add(_groundFxInput = device.CreateShaderResourceView(layer));
            }
            context.ClearRenderTargetView(_groundFxView, default);
            context.OMSetRenderTargets(_groundFxView, terrain ? null : _depthView);
        }

        private void ProjectGroundEffects(float height, Vector4? fan, Vector4? decalDepth, bool terrain, ParticleBindings bindings)
        {
            _groundFxPixel ??= Keep(device.CreatePixelShader(NativeShaders.Compile(ProjectionSource, "ProjectFx")));
            context.OMSetRenderTargets(_view!, null);
            context.OMSetBlendState(BlendFor("blend_alphacomposite"));
            context.RSSetState(_raster);
            context.IASetInputLayout(null);
            context.VSSetShader(_quad);
            context.PSSetShader(_groundFxPixel);
            context.PSSetConstantBuffer(1, _sceneLighting!);
            context.PSSetConstantBuffer(6, Buffer(new Vector4[] { new(height, terrain ? 1 : 0, 0, 0), fan ?? default, decalDepth ?? default }, BindFlags.ConstantBuffer, 43));
            if (terrain) context.PSSetShaderResource(10, _floorDepth!);
            context.PSSetShaderResource(11, _groundFxInput!);
            context.PSSetSampler(0, _filtered!);
            context.Draw(3, 0);
            context.PSUnsetShaderResources(10, 2);
            context.OMSetRenderTargets(_view!, _depthView);
            bindings.Shader = null;
        }

        private void DrawGroundWarnings(NativeSceneFrame scene, ID3D11Buffer constants)
        {
            bool bound = false;
            foreach (var overlay in scene.Overlays)
            {
                if (overlay.Kind != NativeOverlay.Ground) continue;
                if (!bound)
                {
                    _warningVertex ??= Keep(device.CreateVertexShader(NativeShaders.Compile(ProjectionSource, "WarningVS", "vs_5_0")));
                    _warningPixel ??= Keep(device.CreatePixelShader(NativeShaders.Compile(ProjectionSource, "WarningPS")));
                    context.OMSetDepthStencilState(_onTop ??= Keep(device.CreateDepthStencilState(DepthStencilDescription.None)));
                    context.OMSetBlendState(_alpha);
                    context.RSSetState(_raster);
                    context.IASetInputLayout(null);
                    context.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
                    context.VSSetShader(_warningVertex);
                    context.PSSetShader(_warningPixel);
                    context.PSSetConstantBuffer(1, constants);
                    context.PSSetShaderResource(10, _floorDepth!);
                    bound = true;
                }
                var data = Buffer(overlay.Vertices, BindFlags.ConstantBuffer, 44);
                context.VSSetConstantBuffer(2, data);
                context.PSSetConstantBuffer(2, data);
                context.Draw(4, 0);
            }
            if (!bound) return;
            context.PSUnsetShaderResources(10, 1);
            context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        }
    }
}
