using System.Numerics;
using Arkive.Core.Discovery;
using Vortice.Direct3D11;

namespace Arkive.App;

public sealed partial class NativeParticleRenderer
{
    private sealed partial class Pass
    {
        // SkyPlane_Cinema_TRN is a finite, translucent surface. Keep the far
        // sky, the depth-tested cloud layer and the combat floor separate.
        private const string CloudShader = """
            cbuffer CloudLayer : register(b9) {
                float4 cloudUV, cloudAmbient, cloudColour, cloudOverlay, cloudRim, cloudLight, cloudDirection;
                float4 cloudFade, cloudMaps, cloudCentre, cloudExtent;
            };
            Texture2D<float> cloudDepth : register(t24);
            struct CloudPixel {
                float4 pos : SV_Position;
                float3 world : TEXCOORD0;
                float2 uv : TEXCOORD1;
                float3 normal : TEXCOORD2;
                nointerpolation float4 bounds : TEXCOORD3;
            };
            CloudPixel CloudVS(ZoneVertex i) {
                ZonePixel v = ZoneVS(i);
                CloudPixel p;
                p.pos = v.pos;
                p.world = v.world;
                p.normal = v.n;
                p.uv = v.uv.xy;
                float3x3 axes = float3x3(i.x.xyz,i.y.xyz,i.z.xyz);
                p.bounds.xyz = mul(cloudCentre.xyz,axes) + i.w.xyz;
                p.bounds.w = max(.001,length(cloudExtent.xyz*float3(length(i.x.xyz),length(i.y.xyz),length(i.z.xyz))));
                return p;
            }
            float4 CloudPS(CloudPixel p) : SV_Target {
                float2 drift = sceneClock.x * cloudUV.zw;
                float2 uv = p.uv*cloudUV.xy;
                float height = emission.Sample(tile,uv+drift*(2.0/3)).a;
                float mask = cloudMaps.z ? depth.Sample(tile,p.uv+drift/3).r : 1;
                float falloff = saturate(1-distance(p.world,p.bounds.xyz)/p.bounds.w);
                float alpha = saturate(cloudFade.x*pow(falloff,cloudFade.z))*(mask*height+cloudFade.y);
                // The cooked fade is 5,000 Unreal units per unit above one.
                // Both depths here are projected metres (100 UU per metre).
                float z = cloudDepth.Load(int3(p.pos.xy,0));
                float2 screen = p.pos.xy*viewport.xy*float2(2,-2)+float2(-1,1);
                float behind = mul(float4(screen,z,1),inverseVP).w;
                float front = mul(float4(p.world,1),viewProjection).w;
                alpha *= saturate((rcp(max(behind,1e-6))-front)/max(.00001,50*(cloudFade.w-1)));
                float3 n = normalize(p.normal);
                float3 dx = ddx(p.world), dy = ddy(p.world);
                float2 ux = ddx(p.uv), uy = ddy(p.uv);
                float3 du = dx*uy.y-dy*ux.y, dv = dy*ux.x-dx*uy.x;
                float handed = sign(ux.x*uy.y-ux.y*uy.x);
                float3 v = normalize(eye.xyz-p.world);
                float3 view = float3(dot(du,v)*handed*rsqrt(max(1e-14,dot(du,du))),
                                    dot(dv,v)*handed*rsqrt(max(1e-14,dot(dv,dv))),dot(n,v));
                uv += drift+view.xy*height*cloudColour.w;
                float3 base = emission.Sample(tile,uv).rgb*cloudColour.rgb;
                float2 xy = cloudMaps.x ? surface.Sample(tile,uv).rg*2-1 : 0;
                float3 local = normalize(float3(xy*cloudDirection.w,sqrt(saturate(1-dot(xy,xy)))+.00001));
                float rim = pow(1-saturate(dot(view,local)),cloudRim.w);
                float3 overlay = cloudMaps.y ? albedo.Sample(tile,p.uv).rgb*cloudOverlay.rgb : 0;
                float3 lit = cloudAmbient.rgb+cloudLight.rgb*saturate(dot(local,cloudDirection.xyz));
                float3 colour = (base+rim*cloudRim.rgb+overlay)*cloudAmbient.w*lit;
                return float4(fogged(colour,p.world),saturate(alpha));
            }
            """;

        private readonly List<ZoneDraw> _cloudDraws = [];
        private ID3D11VertexShader? _cloudVs;
        private ID3D11PixelShader? _cloudPs;

        private static Vector4[] CloudConstants(ZoneCloud cloud, bool normal, bool overlay, bool mask, Vector3 min, Vector3 max)
        {
            var direction = Rgb(cloud.Direction);
            return [
                new Vector4(cloud.Scroll), new(Rgb(cloud.Ambient), cloud.Brightness),
                new(Rgb(cloud.Colour), cloud.BumpOffset), new(Rgb(cloud.OverlayColour), 0),
                new(Rgb(cloud.Rim), cloud.RimPower), new(Rgb(cloud.Light), 0),
                new(direction.LengthSquared() > 1e-8f ? Vector3.Normalize(direction) : Vector3.UnitZ, cloud.NormalStrength),
                new(cloud.Opacity, cloud.Density, cloud.OpacityPower, cloud.DepthBias),
                new(normal ? 1 : 0, overlay ? 1 : 0, mask ? 1 : 0, 0),
                new((min+max)*.5f, 0), new((max-min)*.5f, 0)
            ];
        }
    }
}
