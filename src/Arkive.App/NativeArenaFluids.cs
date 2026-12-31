using System.Numerics;
using Arkive.Core.Discovery;
using Arkive.Core.Particles;
using Vortice.Direct3D11;

namespace Arkive.App;

public sealed partial class NativeParticleRenderer
{
    private sealed partial class Pass
    {
        // FluidSurfaceActor has no static-mesh sections. Draw its finite simulation
        // plane before the ordinary glass pass. Do not overwrite the floor depth
        // used by warnings, projectors, collisions or the subsequent actor pass.
        private const string FluidShader = """
            cbuffer Fluid : register(b10) {
                float4 fluidOrigin, fluidU, fluidV, fluidMap;
                float4 waterLow, waterHigh, waterHorizon, waterSky, waterPhase;
                float4 normalDrift, phaseDrift, waterFade, waterDetail, waterPbr, waveShape;
                float4 wavelengths, waves[4], waterMaps, waterFoam;
            };
            Texture2D<float> fluidDepth : register(t24);
            struct FluidPixel {
                float4 pos : SV_Position;
                float3 world : TEXCOORD0;
                float2 level : TEXCOORD1;
            };
            float3 waterWaves(float2 world, float time) {
                float3 wave = 0;
                float total = 0;
                [unroll] for (int j=0; j<4; ++j) {
                    float frequency = 6.2831853/wavelengths[j];
                    float phase = frequency*(dot(world*.125,waves[j].xy)+waves[j].w*time);
                    float a,b;
                    sincos(phase*6.2831853,a,b);
                    wave.xy += waves[j].xy*b*waveShape.y/(frequency*waveShape.x);
                    wave.z += pow(saturate(.5+.5*a),1.5)*waves[j].z*2;
                    total += waves[j].z;
                }
                return float3(wave.xy*.002,saturate(wave.z/max(.001,total)));
            }

            FluidPixel FluidVS(uint vertex : SV_VertexID) {
                // Six corners per quad. Concentrate the grid near the camera for
                // the kilometre-wide sheets without tessellating the distant sky.
                uint k = vertex%6, id = vertex/6;
                float2 cell = float2(id%96,id/96) + float2(k==1 || k==3 || k==4, k==2 || k==4 || k==5);
                float2 unit = cell/48-1;
                float2 halfSize = float2(fluidU.w,fluidV.w);
                float3 rel = eye.xyz-fluidOrigin.xyz;
                float2 centre = clamp(float2(dot(rel,fluidU.xyz),dot(rel,fluidV.xyz)),-halfSize,halfSize);
                float2 span = halfSize-sign(unit)*centre;
                float2 close = min(span,clamp(waterFoam.z*96,10,32));
                float2 q = centre+unit*close+sign(unit)*(span-close)*pow(abs(unit),7);
                FluidPixel p;
                p.world = fluidOrigin.xyz+fluidU.xyz*q.x+fluidV.xyz*q.y;
                p.level = fluidMap.zw+q.x*fluidMap.xy+q.y*float2(-fluidMap.y,fluidMap.x);
                float3 displacement = waterWaves(p.level,sceneClock.x);
                p.world += fluidOrigin.w*(fluidU.xyz*displacement.x+fluidV.xyz*displacement.y
                    + normalize(cross(fluidV.xyz,fluidU.xyz))*(displacement.z-.75)*.05);
                p.pos = mul(float4(p.world,1),viewProjection);
                return p;
            }

            float4 FluidPS(FluidPixel p) : SV_Target {
                float time = sceneClock.x;
                float3 view = normalize(eye.xyz-p.world);
                float3 up = normalize(cross(fluidV.xyz,fluidU.xyz));
                float3 wave = waterWaves(p.level,time);
                float2 uv = p.level*.5+wave.xy;
                float2 pan = normalDrift.zw*time;
                float2 baseUv = uv*normalDrift.xy;
                float2 xy;
                if (waterMaps.x) {
                    float2 offset = (surface.Sample(tile,baseUv*.3+pan*.2).rg*2-1)*waterDetail.x;
                    float2 a = surface.Sample(tile,baseUv+pan+offset).rg*2-1;
                    float2 b = surface.Sample(tile,baseUv*1.3-pan+offset).rg*2-1;
                    xy = lerp(a,b,.3+.4*wave.z)*waterDetail.y;
                } else {
                    xy = float2(ddx(wave.z),ddy(wave.z))*12;
                }
                float2 slope = xy*waterDetail.z;
                float3 n = normalize(up+fluidU.xyz*slope.x+fluidV.xyz*slope.y);
                float grazing = saturate(1-dot(n,view));
                float distanceWeight = 1-saturate(distance(eye.xyz,p.world)/waveShape.w);

                // Measure the separation from opaque geometry in metres. Reconstruct
                // both endpoints so the same fade works with orthographic cameras.
                float z = fluidDepth.Load(int3(p.pos.xy,0));
                float2 screen = p.pos.xy*viewport.xy*float2(2,-2)+float2(-1,1);
                float4 samplePos = mul(float4(screen,z,1),inverseVP);
                float thickness = z >= .999999 ? 1e4 :
                    length(samplePos.xyz/max(samplePos.w,1e-7)-p.world);
                float deep = saturate(waterFade.x*saturate(thickness/waterDetail.w));
                float fade = saturate(waterFade.z+pow(deep,waterFade.y));
                float foam = 0;
                if (waterFoam.x && waterFoam.y) {
                    float2 d = float2(-.03,.03)*time;
                    foam = packedSurface.Sample(tile,uv*.2+d).r*fineNormal.Sample(tile,uv*.26-d).r;
                    foam *= saturate(wave.z*wave.z+1-saturate(thickness*2));
                }
                float alpha = saturate(thickness/waterFade.w)*lerp(fade,1,saturate(foam+grazing));
                clip(alpha-.001);

                float sn,cs;
                sincos(waveShape.z,sn,cs);
                float2 rotated = float2(dot(uv,float2(cs,sn)),dot(uv,float2(-sn,cs)));
                float3 tint = waterLow.rgb*waterLow.a;
                if (waterMaps.y) {
                    float2 drift = phaseDrift.zw*time;
                    float2 a = rotated*phaseDrift.xy+drift;
                    float2 b = rotated*phaseDrift.xy*1.37+drift+.47;
                    float3 noise = albedo.Sample(tile,a+albedo.Sample(tile,a*.2).rg+slope).rgb
                                 * albedo.Sample(tile,b+albedo.Sample(tile,b*.2).rg+slope).rgb;
                    float q = 2*distanceWeight*distanceWeight;
                    tint *= 1+noise*noise*waterPhase.rgb*waterPhase.w*q*q*saturate(dot(n,view));
                }
                tint = lerp(tint,waterHigh.rgb*waterHigh.a,(1-deep)*(1-deep));
                tint = lerp(tint,waterHorizon.rgb*waterHorizon.a,grazing);
                float3 ray = reflect(-view,n);
                if (waterMaps.z) {
                    float2 mapped = float2(dot(ray,fluidU.xyz),dot(ray,fluidV.xyz));
                    float angle = atan2(mapped.x,mapped.y);
                    float2 coord = float2(.5-angle/6.2831853+waterPbr.x/12,pow(saturate(length(mapped)),waterPbr.y));
                    float3 sky = emission.Sample(tile,coord+slope*.06).rgb;
                    tint += sky*sky*waterSky.rgb*waterSky.a*saturate(grazing+.5);
                }
                tint = lerp(tint,waterSky.rgb,saturate(foam));
                float rough = filteredRoughness(waterPbr.w,n);
                float3 f0 = lerp(.04,tint,waterPbr.z);
                float3 fresnel = envSpecular(f0,rough,saturate(dot(n,view)));
                float3 lit = tint*(1-waterPbr.z)*(zoneAmbient.rgb+irradiance(n));
                float3 reflected = probe(environment,ray,rough);
                #ifdef ARENA_REFLECTIONS
                float4 hit = screenRay(p.world,n,ray,rough);
                reflected = lerp(reflected,hit.rgb,hit.w);
                #endif
                lit += reflected*fresnel;
                if (any(sunColour.rgb)) lit += direct(tint,rough,waterPbr.z,n,view,sun.xyz,.5)*sunColour.rgb;
                lit += particleLighting(p.world,tint,rough,waterPbr.z,n,view,.5);
                return float4(fogged(lit,p.world),alpha);
            }
            """;

        private sealed record FluidLayer(ID3D11Buffer Constants, ID3D11ShaderResourceView?[] Images, Vector3 Centre, int Priority);
        private readonly List<FluidLayer> _water = [];
        private ID3D11VertexShader? _fluidVs;
        private ID3D11PixelShader? _fluidPs;

        private void PrepareFluids(NativeArena level, Func<int, bool, ID3D11ShaderResourceView?> texture)
        {
            var rotation = level.Spawn.ToLocalRotation;
            foreach (var sheet in level.Map.Fluids)
            {
                if (sheet.Water is not { } m || (!level.FullMap && !sheet.Near(level.Spawn.Origin, 150))) continue;
                var mid = texture(m.Normal, false);
                var phase = texture(m.Phase, true);
                var sky = texture(m.Sky, true);
                var foamA = texture(m.FoamA, false);
                var foamB = texture(m.FoamB, false);
                var centre = Rgb(sheet.Centre);
                var u = Rgb(sheet.U);
                var v = Rgb(sheet.V);
                var axisU = Vector3.Normalize(u);
                var constants = new Vector4[]
                {
                    new(Vector3.TransformNormal(centre - level.Spawn.Origin, rotation), sheet.HeightScale),
                    new(Vector3.TransformNormal(axisU, rotation), u.Length()),
                    new(Vector3.TransformNormal(Vector3.Normalize(v), rotation), v.Length()),
                    new(axisU.X, axisU.Z, centre.X, centre.Z),
                    new(m.Low), new(m.High), new(m.Horizon), new(m.SkyColour), new(m.PhaseTint),
                    new(m.NormalScroll), new(m.PhaseScroll), new(m.Fade), new(m.Distortion), new(m.Response), new(m.Shape),
                    new(m.Lengths), new(m.Waves[0]), new(m.Waves[1]), new(m.Waves[2]), new(m.Waves[3]),
                    new(mid != null ? 1 : 0, phase != null ? 1 : 0, sky != null ? 1 : 0, m.Ocean ? 1 : 0),
                    new(foamA != null ? 1 : 0, foamB != null ? 1 : 0, sheet.GridSpacing, 0)
                };
                _water.Add(new(Keep(device.CreateBuffer<Vector4>(constants, BindFlags.ConstantBuffer)),
                    [sky, mid, phase, foamA, foamB], Vector3.TransformNormal(centre - level.Spawn.Origin, rotation), sheet.Priority));
            }
            if (_water.Count == 0) return;
            _fluidVs = Keep(device.CreateVertexShader(NativeShaders.Compile(ZoneSource + FluidShader, "FluidVS", "vs_5_0")));
            string source = level.Map.Reflections == null ? ZoneSource + FluidShader :
                "#define ARENA_REFLECTIONS\n" + ZoneSource + ReflectionShader + FluidShader;
            _fluidPs = Keep(device.CreatePixelShader(NativeShaders.Compile(source, "FluidPS")));
        }

        private void DrawFluid(FluidLayer layer)
        {
            context.VSSetConstantBuffer(10, layer.Constants);
            context.PSSetConstantBuffer(10, layer.Constants);
            for (uint j = 0; j < layer.Images.Length; j++)
                context.PSSetShaderResource(j < 3 ? j : j + 2, layer.Images[j]!);
            context.Draw(6 * 96 * 96, 0);
        }
    }
}
