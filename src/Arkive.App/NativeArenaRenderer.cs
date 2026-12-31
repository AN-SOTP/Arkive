using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using Arkive.Core.BossAttacks;
using Arkive.Core.Discovery;
using Arkive.Core.Textures;
using Arkive.Core.Viewer;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Arkive.App;

public sealed record NativeArena(ZoneMapScene Map, string Directory, BossPlacement Spawn)
{
    public bool FullMap { get; init; }
    internal ArenaEffects? Effects { get; init; }
    public ZoneSceneEnvironment Lighting
    {
        get
        {
            // Limit combat triggers and named blend states to the chosen
            // deployment and a matching volume at the encounter's position.
            var selected = Map.Environments[ZoneMapSceneBuilder.LightingAt(Map.Environments, Spawn.Origin,
                FullMap ? null : Spawn.EnvironmentEvent, FullMap ? null : Spawn.EnvironmentBlend)];
            if (!FullMap && selected.Cubemap == null && Map.Fluids.FirstOrDefault(f => f.Cubemap != null &&
                f.Near(Spawn.Origin, 1)) is { Cubemap: { } cube }) return selected with { Cubemap = cube };
            return selected;
        }
    }
}

public sealed partial class NativeParticleRenderer
{
    private sealed partial class Pass
    {
        private const string ArenaShader = """
            cbuffer ZoneMaterial : register(b2) {
                float4 tint, glowTint, parameters, maps, strengths, powers, detail, brightness, metalTint, metalRoughness, reflection;
                float4 legacyTint, legacyParams, levelXY, gameSurface;
                float4 coatParams, coatTint, coatAxis, opacityControls;
            };
            Texture2D packedSurface : register(t5);
            Texture2D fineNormal : register(t6);
            Texture2D reflectionMap : register(t7);
            Texture2D overlayDiffuse : register(t27);
            Texture2D overlayNormal : register(t28);
            Texture2D opacityMap : register(t34);
            SamplerState tile : register(s1);
            cbuffer MapEdit : register(b6) {
                float4 targetTint, tintSelection, drawOptions;
            };
            float3 recolour(float3 base, uint bit) {
                if ((uint(drawOptions.x) & bit) == 0) return base;
                float3 c = pow(saturate(base),1/2.2);
                float high = max(c.r,max(c.g,c.b));
                float d = high-min(c.r,min(c.g,c.b)), s = d/max(high,.0001);
                float h = c.r == high ? (c.g-c.b)/max(d,.0001) : c.g == high ?
                    (c.b-c.r)/max(d,.0001)+2 : (c.r-c.g)/max(d,.0001)+4;
                float distance = abs(frac((h*60-tintSelection.y)/360+.5)*360-180);
                float weight = tintSelection.x < .5 ? 1 : tintSelection.x > 1.5 ?
                    saturate((.25-s)/.12)*saturate((high-.5)/.25) :
                    saturate((tintSelection.z+12-distance)/12)*saturate((s-.08)/.12);
                float peak = max(.0001,max(targetTint.x,max(targetTint.y,targetTint.z)));
                float3 changed = lerp(c,high*targetTint.rgb/peak,targetTint.w)*(1+tintSelection.w);
                return pow(max(0,lerp(c,changed,weight)),2.2);
            }
            struct ZoneVertex {
                float3 pos : POSITION;
                float4 normal : NORMAL;
                float4 tangent : TANGENT;
                float4 colour : COLOR0;
                float2 uv : TEXCOORD0;
                float2 baked : TEXCOORD1;
                float4 x : INSTANCE0;
                float4 y : INSTANCE1;
                float4 z : INSTANCE2;
                float4 w : INSTANCE3;
                float4 place : INSTANCE4;
            };
            struct ZonePixel {
                float4 pos : SV_Position;
                float3 world : TEXCOORD0;
                float3 n : TEXCOORD1;
                float4 uv : TEXCOORD2;
                float4 tangent : TEXCOORD3;
                float2 paint : TEXCOORD4;
                nointerpolation float winding : TEXCOORD5;
            };
            ZonePixel ZoneVS(ZoneVertex i) {
                ZonePixel o;
                float3x3 world = float3x3(i.x.xyz,i.y.xyz,i.z.xyz);
                o.world = mul(i.pos,world)+i.w.xyz;
                o.pos = mul(float4(o.world,1),viewProjection);
                float3 scale = float3(dot(world[0],world[0]),dot(world[1],world[1]),dot(world[2],world[2]));
                o.n = normalize(mul(i.normal.xyz/max(scale,1e-9),world));
                float3 t = mul(i.tangent.xyz,world);
                o.winding = sign(determinant(world));
                o.tangent = float4(t*rsqrt(max(1e-16,dot(t,t))),i.tangent.w*o.winding);
                o.uv = float4(i.uv,i.baked*i.place.xy+i.place.zw);
                o.paint = i.colour.ra;
                return o;
            }
            ZonePixel SkyVS(ZoneVertex i) {
                ZonePixel o = ZoneVS(i);
                if (!drawOptions.w) o.pos.z = o.pos.w;
                return o;
            }
            float2 materialUv(float2 uv) { return uv*tint.w*float2(1,legacyParams.w); }
            // Mesh indices are counterclockwise. The shared CullNone state
            // reports clockwise as front. A single draw can mix both signs
            // of scale, so reverse the test per instance, including shadows.
            void cullBackFace(ZonePixel i, bool clockwise) {
                if (opacityControls.z && (clockwise == (i.winding >= 0))) discard;
            }
            void ShadowPS(ZonePixel i, bool clockwise : SV_IsFrontFace) {
                cullBackFace(i,clockwise);
                if (parameters.w && maps.x) clip(emission.Sample(tile,materialUv(i.uv.xy)).a-parameters.w);
            }
            float4 SkyPS(ZonePixel i) : SV_Target {
                float2 uv = materialUv(i.uv.xy);
                float4 base = maps.x ? emission.Sample(tile,uv) : 0;
                float4 glow = maps.z ? albedo.Sample(tile,uv) : 0;
                float3 fill = zoneAmbient.rgb*3.14159 + sunColour.rgb*.12;
                float3 sky = recolour(base.rgb,1)*tint.rgb*max(.12,fill)+recolour(glow.rgb,1)*glowTint.rgb;
                return float4(fogged(sky,i.world),saturate(max(base.a,glow.a)*detail.w));
            }
            struct ReflectionSurface {
                float4 normal : SV_Target2;
                float4 response : SV_Target3;
                float4 fallback : SV_Target4;
            };
            float3 zoneShade(ZonePixel i, float3 base, float3 n, float r, float metal, float3 ao, float specular, float3 glow,
                             out ReflectionSurface surfaceInfo) {
                surfaceInfo = (ReflectionSurface)0;
                // Match the direct light response of the game's PBR base pass.
                // Only filter the reflection lobe on those materials.
                float realWeight = gameSurface.x ? 1 : -1;
                float materialR = r;
                r = filteredRoughness(r,n);
                float rawR = gameSurface.x ? materialR : r;
                float3 v = normalize(eye.xyz-i.world);
                bool baked = maps.w && !drawOptions.z;
                uint channels = asuint(glowTint.w);
                bool localKey = !baked && (channels & asuint(lightCount.y)) != 0;
                // A channel with only upward-facing lights cannot key the top of the arena floor.
                // Use the geometric normal so normal-map detail does not toggle the sun per pixel.
                if (lightCount.z && i.n.y > .9 && (channels & asuint(lightCount.w)) == 0) localKey = false;
                float3 fill = baked ? pow(depth.Sample(filtered,i.uv.zw).rgb,2) :
                    zoneAmbient.rgb*(.725+.275*n.y)+irradiance(n)*(localKey ? 1/3.14159 : 1);
                if (lightCount.z && !any(sunColour.rgb))
                    fill = max(fill, zoneAmbient.rgb*3.14159*(.725+.275*n.y));
                if (!baked) fill += skyIrradiance(n,channels);
                bool sunlit = (channels & asuint(skyCount.y)) != 0;
                float shadow = visibility(i.world,n);
                // Broad sky bounce for the raid platforms. Leave punctual lights, particles,
                // emissive surfaces and the post-process curve in their authored ranges.
                float floorWeight = saturate(i.n.y) * (1-smoothstep(1,6,abs(i.world.y-platform.x)));
                float3 bounce = arenaBounce.rgb * lerp(.16,1,floorWeight) *
                    (.45+.55*saturate(n.y)) * lerp(.82,1,shadow);
                if (!baked && skyCount.z > 0) {
                    float3 uv = volumeCoordinates(i.world);
                    float4 sample = volumeTerm(uv.xy,10);
                    float3 up = max(0,sample.rgb)/max(.0001,sample.a);
                    float weight = uv.z*sample.a*floorWeight;
                    // Calibrated fills are for sets with no useful static lightmap.
                    // In particular the two outer Kazeros arenas have baked gold
                    // and red light while the middle set is outside the volume.
                    if (any(bounce)) {
                        float3 chroma = up/max(.001,dot(up,float3(.2126,.7152,.0722)));
                        float3 local = dot(bounce,float3(.2126,.7152,.0722))*chroma;
                        bounce = lerp(bounce,max(up,local),weight*arenaLighting.x);
                    } else fill = lerp(fill,max(fill,up),weight);
                }
                // Grazing fill on Death Incarnate's ridged platform. Follow
                // the projected sun direction as the camera or spawn rotates.
                if (arenaLighting.y > 0) {
                    float rim = saturate(dot(n,normalize(float3(sun.x,.20,sun.z))));
                    fill *= arenaLighting.y;
                    bounce *= .05+3*rim;
                }
                fill += bounce;
                float3 lit = localKey || !sunlit ? 0 : localResponse(base,rawR,metal,n,v,sun.xyz,specular,0,realWeight)*sunColour.rgb*shadow;
                lit += mapLighting(i.world,base,rawR,metal,n,v,channels,specular,0,realWeight);
                float3 f0 = lerp(.08*specular,base,metal);
                float3 fresnel = envSpecular(f0,r,saturate(dot(n,v)));
                lit += base*(1-metal)*(1-fresnel)*fill*ao;
                lit += particleLighting(i.world,base,rawR,metal,n,v,specular,0,realWeight);
                float3 reflected = probe(environment,cubeParams.w ? reflect(-v,n) : normalize(lerp(reflect(-v,n),n,r*r)),r);
                reflected = max(0,lerp(.5,reflected,reflection.w))*reflection.rgb*brightness.w;
                if (lightCount.z && !any(sunColour.rgb) && brightness.w > 0)
                    reflected = max(reflected, zoneAmbient.rgb*metal*reflection.rgb*(.725+.275*n.y));
                if (arenaLighting.z > 0) reflected *= arenaLighting.z;
                lit += (reflected + bounce*metal*reflection.rgb)*fresnel*ao;
                if (arenaLighting.w > 0) lit *= arenaLighting.w;
                if (localKey || !any(sunColour.rgb)) lit *= lerp(.65,1,shadow);
                #ifdef ARENA_REFLECTIONS
                // Store only the variable part of the specular term. Keep diffuse,
                // direct lighting, constant bias, emissive colour and fog intact.
                float3 spec = fresnel * ao * ((localKey || !any(sunColour.rgb)) ? lerp(.65,1,shadow) : 1);
                spec *= saturate(fogged(1,i.world)-fogged(0,i.world));
                surfaceInfo.normal = float4(n,r);
                surfaceInfo.response = float4(spec*reflection.rgb*brightness.w*reflection.w,1);
                float3 bias = max(0,.5*(1-reflection.w)*reflection.rgb*brightness.w);
                surfaceInfo.fallback = float4(spec*max(0,reflected-bias),1);
                #endif
                return fogged(lit+glow,i.world);
            }
            float receiver(float3 world, float z) {
                float3 n = cross(ddx(world),ddy(world));
                return abs(world.y-platform.x) <= platform.y && n.y*n.y >= .5*dot(n,n) ? z : 0;
            }
            float4 ZonePS(ZonePixel i, bool clockwise : SV_IsFrontFace, out float floorDepth : SV_Target1
                    #ifdef ARENA_REFLECTIONS
                    , out ReflectionSurface surfaceInfo
                    #endif
                    ) : SV_Target {
                #ifndef ARENA_REFLECTIONS
                ReflectionSurface surfaceInfo;
                #endif
                surfaceInfo = (ReflectionSurface)0;
                cullBackFace(i,clockwise);
                floorDepth = receiver(i.world,i.pos.z);
                if (drawOptions.w) clip(drawOptions.w-i.world.y);
                if (lightCount.z && i.world.y > platform.x + .6) {
                    float3 axis = float3(0,platform.x+1,0)-eye.xyz;
                    float along = dot(i.world-eye.xyz,axis)/max(.001,dot(axis,axis));
                    if (along > 0 && along < .97) {
                        float3 delta = i.world-eye.xyz-along*axis;
                        float radius = min(2.4,.18*length(axis))*(.55+.45*along);
                        clip(dot(delta,delta)-radius*radius);
                    }
                }
                float2 uv = materialUv(i.uv.xy);
                float4 texel = maps.x ? emission.Sample(tile,uv) : 1;
                texel.rgb = recolour(texel.rgb,1);
                if (drawOptions.y) texel.rgb *= float3(1,.72,.42);
                if (parameters.w) clip(texel.a-parameters.w);
                bool pbr = gameSurface.x > 0;
                float luminance = dot(texel.rgb,float3(.30,.59,.11));
                float3 base = lerp(luminance,texel.rgb,brightness.z)*tint.rgb;
                float3 orm = float3(1,parameters.xy);
                if (strengths.w) {
                    float3 raw = packedSurface.Sample(tile,uv).rgb;
                    if (pbr) {
                        // BG_Base_PBR scales each channel before its power. Metal regions
                        // have an optional second response to the same raw green channel.
                        orm = pow(abs(raw*strengths.xyz),powers.xyz);
                        if (gameSurface.x > 1)
                            orm.g = lerp(orm.g,pow(abs(raw.g*metalRoughness.x),metalRoughness.y),saturate(orm.b));
                        orm = saturate(orm);
                    } else {
                        raw = pow(saturate(raw),powers.xyz);
                        orm = saturate(float3(1-(1-raw.x)*strengths.x,raw.yz*strengths.yz));
                        orm.g = lerp(orm.g,saturate(pow(orm.g,metalRoughness.y)*metalRoughness.x),orm.b);
                    }
                }
                if (pbr) {
                    base *= metalRoughness.z;
                    if (gameSurface.y >= 0) {
                        float3 coloured = lerp(luminance,texel.rgb,gameSurface.z)*metalTint.rgb*gameSurface.y;
                        base = lerp(base,coloured,orm.b);
                    }
                }
                float3 n = normalize(i.n);
                if (maps.y || detail.x || coatParams.x || legacyParams.x > 0) {
                    float3 dx = ddx(i.world), dy = ddy(i.world);
                    float2 ux = ddx(uv), uy = ddy(uv);
                    float3 a = cross(dy,n), b = cross(n,dx);
                    float3 t = a*ux.x+b*uy.x, bit = a*ux.y+b*uy.y;
                    float s = rsqrt(max(1e-16,max(dot(t,t),dot(bit,bit))));
                    t *= s;
                    bit *= -s;
                    // Follow the authored tangent seams, including mirrored islands
                    // and negative-scale instances. Keep derivatives for missing frames.
                    float3 tangent = i.tangent.xyz - n*dot(n,i.tangent.xyz);
                    if (abs(i.tangent.w) > .5 && dot(tangent,tangent) > 1e-10) {
                        t = normalize(tangent);
                        bit = cross(n,t)*sign(i.tangent.w);
                    }
                    float2 normalUv = metalRoughness.w == 1 ? i.uv.xy : uv;
                    float4 normalSample = maps.y ? surface.Sample(tile,normalUv) : float4(.5,.5,1,1);
                    float2 rawNormal = normalSample.rg*2-1;
                    float2 xy = rawNormal*parameters.z;
                    if (detail.x) xy += (fineNormal.Sample(tile,uv*detail.y).rg*2-1)*detail.z;
                    if (metalRoughness.w) xy *= i.paint.y;
                    float2 depthXY = metalRoughness.w || legacyParams.x > 0 ? rawNormal : xy;
                    float z = sqrt(saturate(1-dot(depthXY,depthXY)))+.00001;
                    float3 localNormal = normalize(float3(xy,z));
                    float3 geometric = n;
                    n = normalize(n*localNormal.z+t*localNormal.x+bit*localNormal.y);
                    if (coatParams.x) {
                        // The overlay has its own unscaled UV set. The painted
                        // variant uses red, while alpha controls normal intensity.
                        float2 coatUv = i.uv.xy*coatParams.y;
                        float4 layer = overlayDiffuse.Sample(tile,coatUv);
                        float x = coatParams.x > 1 ? 1-i.paint.x :
                            .5*(dot(n,coatAxis.xyz)+1)+coatAxis.w;
                        float slope = saturate(localNormal.z*localNormal.z*texel.a);
                        float edge = (coatParams.z < 0 ? slope : 1-slope)*layer.a*layer.a;
                        float sharp = abs(coatParams.z)-1;
                        x *= 1+edge*sharp;
                        float amount = saturate(lerp((x-sharp)/(1-sharp),x,edge));
                        float3 colour = layer.rgb*coatTint.rgb;
                        colour = lerp(dot(colour,float3(.30,.59,.11)),colour,coatTint.w);
                        base = lerp(base,colour,amount);
                        float3 bump = float3(0,0,1);
                        if (coatParams.w >= 0) {
                            float2 raw = overlayNormal.Sample(tile,coatUv).rg*2-1;
                            bump = float3(raw*coatParams.w,sqrt(saturate(1-dot(raw,raw)))+.00001);
                        }
                        float3 blend = lerp(localNormal,bump,amount*.65);
                        n = normalize(geometric*blend.z+t*blend.x+bit*blend.y);
                    }
                    if (legacyParams.x > 0) {
                        // The 2D reflection is masked by the normal alpha before lighting.
                        // The PBR branch also receives the environment probe.
                        float3 ray = reflect(normalize(i.world-eye.xyz), n);
                        float2 coord;
                        if (legacyParams.z > 0) {
                            float2 offset = ray.xz*legacyParams.y + eye.xz*.03;
                            coord = levelXY.zw + offset.x*levelXY.xy + offset.y*float2(-levelXY.y,levelXY.x);
                        } else {
                            float2 local = float2(dot(ray,t),dot(ray,bit));
                            coord = lerp(uv,local*.5+.25,.75);
                        }
                        float3 sampleColour = reflectionMap.Sample(tile,coord).rgb*legacyTint.rgb;
                        float3 delta = sampleColour*(1+legacyTint.w)-legacyTint.w;
                        float amount = legacyParams.x*normalSample.a;
                        base = gameSurface.w > 0 ? lerp(base,sampleColour,amount)
                            : max(0,(base+amount*saturate(delta))*(1-amount*saturate(-delta)));
                    }
                }
                if (pbr) base = saturate(base*lerp(brightness.y,brightness.x,orm.b));
                else if (strengths.w) base *= lerp(brightness.y*metalRoughness.z,brightness.x*metalTint.rgb,orm.b);
                else base *= metalRoughness.z;
                float3 occlusion = pbr ? multiBounce(orm.r,base) : orm.rrr;
                float4 light = maps.z ? albedo.Sample(tile,uv) : 0;
                light.rgb = recolour(light.rgb,1);
                // BG_Base_TRN and BG_Base_PBR_TRN sample a separate opacity
                // texture in the original UV set and use both normals at grazing angles.
                float mask = opacityControls.x ? opacityMap.Sample(tile,i.uv.xy).r : (maps.x ? texel.a : light.a);
                float alpha = mask * detail.w;
                if (opacityControls.y > 0) {
                    float3 view = normalize(eye.xyz-i.world);
                    float grazing = (1-abs(dot(normalize(i.n),view)))*(1-abs(dot(n,view)));
                    alpha *= lerp(1,grazing,opacityControls.y);
                }
                alpha = saturate(alpha);
                if (metalTint.w && !maps.y && !strengths.w && !detail.x)
                    return float4(fogged(base*.35*maps.x+light.rgb*glowTint.rgb,i.world),alpha);
                return float4(zoneShade(i,base,n,max(.04,orm.g),orm.b,occlusion,powers.w,light.rgb*glowTint.rgb,surfaceInfo),
                    metalTint.w ? alpha : 1);
            }
            cbuffer Ground : register(b4) { float4 layers[8], layerParams[8], layerRotation[8]; };
            Texture2D groundMaps[8] : register(t7);
            Texture2D groundNormals[8] : register(t16);
            struct GroundVertex {
                float3 pos : POSITION;
                float3 n : NORMAL;
                float2 uv : TEXCOORD0;
                float4 a : COLOR0;
                float4 b : COLOR1;
            };
            struct GroundPixel {
                float4 pos : SV_Position;
                float3 world : TEXCOORD0;
                float3 n : TEXCOORD2;
                float2 uv : TEXCOORD1;
                float4 a : COLOR0;
                float4 b : COLOR1;
            };
            GroundPixel GroundVS(GroundVertex i) {
                GroundPixel o;
                o.pos = mul(float4(i.pos,1),viewProjection);
                o.world = i.pos;
                o.n = i.n;
                o.uv = i.uv;
                o.a = i.a;
                o.b = i.b;
                return o;
            }
            float4 GroundPS(GroundPixel p, out float floorDepth : SV_Target1
                    #ifdef ARENA_REFLECTIONS
                    , out ReflectionSurface surfaceInfo
                    #endif
                    ) : SV_Target {
                #ifndef ARENA_REFLECTIONS
                ReflectionSurface surfaceInfo;
                #endif
                surfaceInfo = (ReflectionSurface)0;
                floorDepth = receiver(p.world,p.pos.z);
                if (drawOptions.w) clip(drawOptions.w-p.world.y);
                float3 colour = 0;
                float total = 0, wet = 0, spec = 0;
                float2 normal = 0;
                float2 dx = ddx(p.uv), dy = ddy(p.uv);
                [unroll] for (int j=0; j<8; j++) {
                    float weight = j<4 ? p.a[j%4] : p.b[j%4];
                    float4 settings = layerParams[j];
                    if (settings.w) wet += weight;
                    else if (weight>0) {
                        float k = layers[j].w;
                        float2 cs = layerRotation[j].xy;
                        float2x2 rotation = float2x2(cs.x,-cs.y,cs.y,cs.x);
                        float2 uv = mul(rotation,p.uv)*k;
                        float2 du = mul(rotation,dx)*k, dv = mul(rotation,dy)*k;
                        float3 texel = k ? groundMaps[j].SampleGrad(tile,uv,du,dv).rgb : 1;
                        texel = recolour(texel,1u<<j);
                        colour += lerp(texel,dot(texel,float3(.299,.587,.114)),settings.x)*layers[j].rgb*weight;
                        if (settings.y) {
                            float2 xy = groundNormals[j].SampleGrad(tile,uv,du,dv).rg*2-1;
                            normal += mul(xy,rotation)*settings.y*weight;
                        }
                        spec += settings.z*weight;
                        total += weight;
                    }
                }
                float3 n = normalize(p.n);
                float3 tangent = ddx(p.world)*dy.y-ddy(p.world)*dx.y;
                tangent -= n*dot(n,tangent);
                tangent *= rsqrt(max(1e-16,dot(tangent,tangent)))*sign(dx.x*dy.y-dx.y*dy.x);
                normal *= (1-.9*wet)/max(total,.001);
                n = normalize(n+tangent*normal.x+cross(n,tangent)*normal.y);
                float3 base = total>0 ? colour/total : layers[0].rgb*(layers[0].w ? groundMaps[0].SampleGrad(tile,p.uv*layers[0].w,dx*layers[0].w,dy*layers[0].w).rgb : 1);
                float r = lerp(clamp(.9-.1*spec/max(total,.001),.4,.9),.27,wet);
                ZonePixel i = (ZonePixel)0;
                i.world = p.world;
                i.n = p.n;
                float reflectance = total>0 ? saturate(.5*spec/total) : .5;
                float3 selected = drawOptions.y ? float3(.0103,.006,.0018) : 0;
                return float4(zoneShade(i,base*(1-.5*wet),n,r,0,1,reflectance,selected,surfaceInfo),1);
            }
            """;

        private readonly record struct ZoneVertex(Vector3 Position, uint Normal, uint Uv, uint Baked, uint Tangent, uint Colour);
        private readonly record struct Placement(Matrix4x4 Transform, Vector4 Place);
        private sealed record LocalProbe(ID3D11ShaderResourceView View, ID3D11Buffer Incident);
        private sealed record ZoneDraw(ID3D11Buffer Vertices, ID3D11Buffer Indices, ZoneInstances Instances,
            ZoneSceneSection Section, ID3D11Buffer Material, ID3D11ShaderResourceView?[] Textures, int MaterialId,
            LocalProbe? Probe = null);

        private readonly record struct Bounds(Vector3 Centre, Vector3 Extent)
        {
            public bool Visible(ReadOnlySpan<Vector4> planes)
            {
                foreach (var plane in planes)
                {
                    var n = new Vector3(plane.X, plane.Y, plane.Z);
                    if (Vector3.Dot(n, Centre) + plane.W + Vector3.Dot(Vector3.Abs(n), Extent) < 0) return false;
                }
                return true;
            }
        }

        private sealed class ZoneInstances(ID3D11Buffer buffer, Placement[] all, Bounds[] bounds, int batch, int priority)
        {
            public int Batch => batch;
            public HashSet<int>? Hidden { get; set; }
            private readonly Placement[] _visible = new Placement[all.Length];
            private float[]? _depths;
            private bool _all = true;
            public bool Transparent { get; set; }
            public int Priority => priority;
            public float Depth(uint index) => _depths?[index] ?? 0;
            public ID3D11Buffer Buffer => buffer;
            public uint Count { get; private set; } = (uint)all.Length;

            public void Cull(ID3D11DeviceContext context, ReadOnlySpan<Vector4> planes, Vector4 forward)
            {
                var count = 0;
                if (Transparent && bounds.Length != 0) _depths ??= new float[all.Length];
                for (var i = 0; i < all.Length; i++)
                {
                    if (Hidden?.Contains(i) == true || bounds.Length != 0 && !bounds[i].Visible(planes)) continue;
                    if (_depths != null) _depths[count] = -Vector4.Dot(new Vector4(bounds[i].Centre, 1), forward);
                    _visible[count++] = all[i];
                }
                if (_depths != null && count > 0)
                {
                    Array.Sort(_depths, _visible, 0, count);
                }
                if (count > 0 && (count < all.Length || Transparent && count > 1))
                {
                    context.UpdateSubresource(_visible, buffer);
                    _all = false;
                }
                else if (count == all.Length && !_all)
                {
                    context.UpdateSubresource(all, buffer);
                    _all = true;
                }
                Count = (uint)count;
            }
        }

        private readonly List<ZoneInstances> _scenery = [];
        private Matrix4x4 _lastCamera;

        private void CullScenery(Matrix4x4 camera)
        {
            if (camera == _lastCamera) return;
            var x = new Vector4(camera.M11, camera.M21, camera.M31, camera.M41);
            var y = new Vector4(camera.M12, camera.M22, camera.M32, camera.M42);
            var z = new Vector4(camera.M13, camera.M23, camera.M33, camera.M43);
            var w = new Vector4(camera.M14, camera.M24, camera.M34, camera.M44);
            ReadOnlySpan<Vector4> planes = [w + x, w - x, w + y, w - y, z, w - z];
            foreach (var batch in _scenery) batch.Cull(context, planes, w);
            SortTranslucency(w);
            _lastCamera = camera;
        }

        private readonly List<ZoneDraw> _arenaDraws = [];
        private readonly List<ZoneDraw> _glassDraws = [];
        private readonly List<ZoneDraw> _skyDraws = [];
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private readonly record struct GroundVertex(Vector3 Position, Vector2 Uv, ulong Weights, Vector3 Normal);
        private const int GroundStride = 40;
        private sealed record GroundDraw(ID3D11Buffer Vertices, ID3D11Buffer Indices, uint Count,
            ID3D11Buffer Layers, ID3D11ShaderResourceView?[] Textures, int Tile);
        private readonly List<GroundDraw> _ground = [];
        private ID3D11VertexShader? _groundVs;
        private ID3D11PixelShader? _groundPs;
        private ID3D11InputLayout? _groundLayout;
        private ID3D11Buffer? _groundMaterial;
        private bool _hdrScene, _floorFound, _intactPlatform;
        private float _platformHeight;
        public ArenaHeightField? HeightField { get; private set; }
        private ID3D11VertexShader? _skyVs;
        private ID3D11PixelShader? _skyPs;
        private ID3D11DepthStencilState? _skyDepth;
        private ID3D11InputLayout? _arenaLayout;
        private ID3D11VertexShader? _arenaVs;
        private ID3D11PixelShader? _arenaPs;
        private ID3D11SamplerState? _tile;
        private ID3D11ShaderResourceView? _zoneLut;
        private ID3D11Buffer? _zoneGrade;
        private ID3D11Buffer? _mapLights;
        private ID3D11ShaderResourceView? _volumeIrradiance;
        private int _mapLightCount;

        private static Vector3 Rgb(float[] colour) => new(colour[0], colour[1], colour[2]);
        private static Vector3 LinearRgb(float[] colour)
        {
            static float Linear(float c) => c <= .04045f ? c / 12.92f : MathF.Pow((c + .055f) / 1.055f, 2.4f);
            return new(Linear(colour[0]), Linear(colour[1]), Linear(colour[2]));
        }

        private NativeMapOptions? _mapView;
        private ZoneSceneEnvironment? _mapEnvironment;
        private readonly Vector4[] _editValues = new Vector4[3];
        private bool _mapShadowDirty;

        private void UpdateMapView(NativeArena level, NativeMapOptions? next, CancellationToken token)
        {
            var map = level.Map;
            if (next == null || next.Environment >= map.Environments.Count || next.Visible.Length != map.Batches.Count ||
                next.Layers.Length != map.Terrain.Count || next.Materials.Length != map.Materials.Count)
                throw new InvalidDataException("Map controls do not match the loaded level.");
            var previous = _mapView;
            _mapView = next;
            var env = map.Environments[next.Environment < 0 ? map.Environment : next.Environment];
            bool moved = previous == null || !next.Focus.AsSpan().SequenceEqual(previous.Focus);
            bool changed = _mapEnvironment != env;
            _mapEnvironment = env;
            if (changed && string.IsNullOrEmpty(env.Cubemap))
            {
                // There is no upload when a volume has no probe. Drop the previous volume's reflection.
                _environment?.Dispose();
                _environment = null;
                _gameCube = false;
            }
            if (_arenaLayout == null) UploadArena(level, token);
            else
            {
                if (changed) UploadGrade(level, token);
                if (moved) UploadLights(level);
            }
            if (moved || changed || previous == null || !next.Hidden.AsSpan().SequenceEqual(previous.Hidden) ||
                !next.Visible.AsSpan().SequenceEqual(previous.Visible))
            {
                _lastCamera = default;
                _mapShadowDirty = true;
                var hidden = new Dictionary<int, HashSet<int>>();
                for (int j = 0; j < next.Hidden.Length; j += 2)
                {
                    var batch = next.Hidden[j];
                    if (!hidden.TryGetValue(batch, out var set)) hidden[batch] = set = [];
                    set.Add(next.Hidden[j+1]);
                }
                foreach (var batch in _scenery) batch.Hidden = hidden.GetValueOrDefault(batch.Batch);
            }
            _editValues[0] = new(next.Tint);
            _editValues[1] = new(next.Tint.AsSpan(4));
        }

        private void BindMapEdit(int mask, bool selected)
        {
            var view = _mapView!;
            _editValues[2] = new(mask, selected ? 1 : 0, view.Baked ? 0 : 1, view.Clip < 1e9f ? view.Clip : 0);
            var edit = Buffer(_editValues, BindFlags.ConstantBuffer, 42);
            context.PSSetConstantBuffer(6, edit);
            context.VSSetConstantBuffer(6, edit);
        }

        private static void WriteLamp(Vector4[] data, ref int index, ZoneSceneLight light, Vector3 offset,
            Matrix4x4? worldToLocal = null)
        {
            var outer = MathF.Cos(Math.Clamp(light.OuterCone, 0, 89.9f) * MathF.PI / 180);
            var inner = MathF.Cos(Math.Clamp(light.InnerCone, 0, 89.9f) * MathF.PI / 180);
            data[index++] = new(offset, light.Radius > 0 ? 1 / (light.Radius * light.Radius) : 0);
            data[index++] = new(LinearRgb(light.Colour) * light.Brightness, light.Falloff);
            var direction = Rgb(light.Direction);
            data[index++] = new(worldToLocal is { } r ? Vector3.TransformNormal(direction, r) : direction, 0);
            data[index++] = new(outer, light.OuterCone > 0 ? 1 / Math.Max(.0001f, inner - outer) : 0,
                BitConverter.UInt32BitsToSingle(light.Channels), 0);
        }

        // Keep the cbuffer layout shared by the creator rig and the arena passes.
        private const int SkyCapacity = 8;
        private const int BounceIndex = 1 + 32 * 4;
        private const int MapLightVectors = BounceIndex + 3 + SkyCapacity * 2;

        private uint _lightReceivers;
        private void UploadLights(NativeArena level)
        {
            var focus = _mapView == null ? Vector3.Zero : Rgb(_mapView.Focus);
            var rotation = level.Spawn.ToLocalRotation;
            var target = Vector3.TransformNormal(focus, Matrix4x4.Transpose(rotation)) + level.Spawn.Origin;
            var lights = ZoneSceneLight.ForView(level.Map.Lights, target, _lightReceivers, 32);
            var data = new Vector4[MapLightVectors];
            var skyCount = Math.Min(level.Map.SkyLights.Count, SkyCapacity);
            float step = _volumeIrradiance == null ? 0 : 1f / ZoneLightVolume.Side;
            data[BounceIndex + 1] = new(skyCount, BitConverter.UInt32BitsToSingle(level.Map.SunChannels),
                step, step / ZoneLightVolume.Spacing);
            for (var i = 0; i < skyCount; i++)
            {
                var light = level.Map.SkyLights[i];
                data[BounceIndex + 2 + 2 * i] = new(LinearRgb(light.Upper) * light.UpperBrightness,
                    BitConverter.UInt32BitsToSingle(light.Channels));
                data[BounceIndex + 3 + 2 * i] = new(LinearRgb(light.Lower) * light.LowerBrightness, 0);
            }
            // Linear indirect radiance and the fraction incident on the character.
            // Calibrated against ordinary combat frames, independent of map-viewer lighting.
            if (!level.FullMap)
                data[BounceIndex] = level.Spawn.ZoneId switch
                {
                    37551 when level.Spawn.NpcId == 460050 => new(2.25f, 1.86f, 2.62f, .36f), // Corvus
                    37551 => new(3.3f, 2.65f, 3.8f, .33f), // Sanctum of Frost
                    37543 when level.Spawn.NpcId == 486122 => new(.3f, 1.06f, 3.08f, .31f),
                    37543 when level.Spawn.NpcId == 486123 => new(3.9f, 3.25f, 2.98f, .22f),
                    37543 => new(3.5f, 2.55f, .75f, .27f), // Final Day, Abyss Lord opening
                    37512 when level.Spawn is { NpcId: 485300, EnvironmentBlend: null } => new(1.2f, .9f, .72f, .12f),
                    37545 when level.Spawn.Platform == ArenaPlatform.Ruined => new(.67f, .12f, .02f, .24f),
                    37545 => new(3.65f, 2.6f, 1.54f, .19f), // Land of Death and Order
                    _ => default
                };
            // X blends light volume chroma into the floor. Y controls the
            // indirect component under grazing light, Z the probe response,
            // and W the surface exposure (before emissive and fog). Zero
            // leaves each optional correction off, including in Zone Viewer.
            data[^1] = level.FullMap ? Vector4.UnitX : level.Spawn switch
            {
                { ZoneId: 37543, NpcId: 486123 } => new(.1f, 0, 0, 0),
                { ZoneId: 37543, NpcId: 486121 } => new(.5f, 0, 0, 0),
                { ZoneId: 37545, Platform: ArenaPlatform.Ruined } => new(0, .035f, .045f, 0),
                { ZoneId: 37545 } => new(.4f, .35f, 0, 0),
                { ZoneId: 37512, NpcId: 485300, EnvironmentBlend: "Light" }
                    when BossArenas.HasDistortedFloor(level.Map, level.Spawn) => new(1, 0, 0, .09f),
                _ => Vector4.UnitX
            };
            uint directionalChannels = 0, overheadChannels = 0;
            var index = 1;
            foreach (var light in lights)
            {
                var offset = Vector3.TransformNormal(Rgb(light.Position) - level.Spawn.Origin, rotation);
                // An unbaked set with its own directional channel already has a key light.
                if (light.Radius == 0 && (light.Channels & 7) == 0)
                {
                    directionalChannels |= light.Channels;
                    if (light.Direction[1] < 0 && light.Brightness > 0) overheadChannels |= light.Channels;
                }
                WriteLamp(data, ref index, light, offset, rotation);
            }
            _mapLightCount = (index - 1) / 4;
            data[0].X = _mapLightCount;
            data[0].Y = BitConverter.UInt32BitsToSingle(directionalChannels);
            data[0].Z = level.FullMap ? 0 : 1;
            data[0].W = BitConverter.UInt32BitsToSingle(overheadChannels);
            if (_mapLights == null) _mapLights = Keep(device.CreateBuffer<Vector4>(data, BindFlags.ConstantBuffer));
            else context.UpdateSubresource(data, _mapLights);
        }

        private void UploadGrade(NativeArena level, CancellationToken token)
        {
            var env = _mapEnvironment ?? level.Lighting;
            if (_zoneLut != null)
            {
                _sceneResources.Remove(_zoneLut);
                _zoneLut.Dispose();
                _zoneLut = null;
            }
            if (env.Lut is { } name && Path.GetDirectoryName(Path.GetFullPath(name, level.Directory)) == Path.Combine(level.Directory, "t")
                && name.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                var path = Path.Combine(level.Directory, name);
                if (File.Exists(path) && new FileInfo(path).Length < 65536 &&
                    PngRgbaCodec.ReadAsync(path, token).GetAwaiter().GetResult() is { Width: 256, Height: 16 } lut)
                {
                    using var map = device.CreateTexture2D(Format.R8G8B8A8_UNorm, 256, 16, mipLevels: 1, bindFlags: BindFlags.ShaderResource);
                    context.UpdateSubresource(lut.Pixels, map, 0, 1024);
                    _zoneLut = Keep(device.CreateShaderResourceView(map));
                }
            }
            var post = env.PostProcess;
            Vector4[] grade = [
                new(Rgb(env.Shadows), env.Desaturation),
                new(Rgb(env.Midtones), _zoneLut == null ? 0 : 1),
                new(Rgb(env.Highlights), 1),
                new(Rgb(post.ColourScale), Math.Clamp(post.ToneScale, 0, 16)),
                new(LinearRgb(post.BloomTint), Math.Clamp(post.BloomScale, 0, 16)),
                new(Math.Clamp(post.BloomThreshold, 0, 64), Math.Clamp(post.ToneRange, 1, 64),
                    Math.Clamp(post.BloomKernelSize / 16, 0, 32), Math.Clamp(post.BloomScreenBlendThreshold, 0, 65504)),
                new(Math.Clamp(post.ToneToe, 0, 1), 0, 0, 0)
            ];
            if (_zoneGrade == null) _zoneGrade = Keep(device.CreateBuffer<Vector4>(grade, BindFlags.ConstantBuffer));
            else context.UpdateSubresource(grade, _zoneGrade);
        }

        private void PrepareArena(NativeArena level, Vector4[] values, CancellationToken token)
        {
            if (_arenaLayout == null) UploadArena(level, token);
            var env = _mapEnvironment ?? level.Lighting;
            values[82] = new(_platformHeight, .20f, env.CharacterShadowedIndirect, env.CharacterShadowedContrast);
            var sun = Vector3.TransformNormal(-Rgb(env.SunDirection), level.Spawn.ToLocalRotation);
            values[9] = new(LinearRgb(env.FogColour) * .8f, env.CharacterContrast);
            values[10].W = 3;
            values[75] = new(sun.LengthSquared() > 0 ? sun : Vector3.UnitY, level.FullMap ? values[75].W : 1);
            values[76] = new(LinearRgb(env.SunColour) * (env.SunBrightness * 1.6f), env.CharacterIndirect);
            var ambient = !level.FullMap && env.SunBrightness == 0 ? Rgb(env.AmbientColour) : LinearRgb(env.AmbientColour) * .35f;
            values[77] = new(ambient / MathF.PI,
                !level.FullMap && string.IsNullOrEmpty(env.Cubemap) ? 2 : 1);
            values[78] = new(env.FogDensity, env.FogHeightFalloff, env.FogStart, env.FogMaxOpacity);
            if (_mapView?.Environment == -1) values[78].X = 0;
            values[79] = new(LinearRgb(env.FogColour) * env.FogBrightness, env.FogHeight - level.Spawn.Origin.Y);
            values[80] = new(env.OppositeFogColour is { } opposite
                ? LinearRgb(opposite) * env.OppositeFogBrightness : LinearRgb(env.FogColour) * env.FogBrightness,
                FogExponent(env.FogTerminatorAngle));
        }

        internal static float FogExponent(float degrees)
        {
            var cosine = MathF.Cos(Math.Clamp(degrees, 0, 180) * (MathF.PI / 180));
            return -1 / MathF.Log2(.5f + .499f * cosine);
        }

        private ID3D11ShaderResourceView? ArenaTexture(string directory, ZoneSceneTexture item, bool srgb, int first,
            Dictionary<int, byte[]> buffers)
        {
            if (item.Format is not ("DXT1" or "DXT5" or "ATI2") ||
                item.Width is < 1 or > 4096 || item.Height is < 1 or > 4096) return null;
            var path = Path.GetFullPath(item.File, directory);
            if (!string.Equals(Path.GetDirectoryName(path), Path.Combine(directory, "t"), StringComparison.OrdinalIgnoreCase)
                || !path.EndsWith(".dds", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return null;
            using var file = File.OpenRead(path);
            if (file.Length > 24 * 1024 * 1024) return null;
            int length = (int)file.Length;
            if (!buffers.TryGetValue(length, out var bytes))
            {
                bytes = GC.AllocateUninitializedArray<byte>(length);
                if (length >= 85000 && buffers.Keys.Sum() + length <= 8 * 1024 * 1024)
                    buffers.Add(length, bytes);
            }
            file.ReadExactly(bytes);
            var dds = DdsBlockTexture.Parse(path, bytes);
            if (dds.Width != item.Width || dds.Height != item.Height || dds.BytesPerBlock != (item.Format == "DXT1" ? 8 : 16))
                throw new InvalidDataException("Arena texture does not match its scene entry.");
            if (dds.FourCc != item.Format || (uint)first >= dds.MipCount) return null;
            return Keep(UploadMipChain(dds, srgb, first));
        }

        private static bool HasFloor(ReadOnlySpan<Vector3> points, ReadOnlySpan<ushort> indices, Matrix4x4 m)
        {
            for (var i = 0; i + 2 < indices.Length; i += 3)
            {
                var a = Vector3.Transform(points[indices[i]], m);
                var b = Vector3.Transform(points[indices[i + 1]], m) - a;
                var c = Vector3.Transform(points[indices[i + 2]], m) - a;
                var normal = Vector3.Cross(b, c);
                if (Math.Abs(normal.Y) < 1e-6f || normal.Y * normal.Y < .25f * normal.LengthSquared()) continue;
                var u = (a.X * c.Z - a.Z * c.X) / normal.Y;
                var v = (a.Z * b.X - a.X * b.Z) / normal.Y;
                if (u >= 0 && v >= 0 && u + v <= 1 && Math.Abs(a.Y + b.Y * u + c.Y * v) < 2) return true;
            }
            return false;
        }

        private static bool IntersectsFinalDayFloor(ReadOnlySpan<Vector3> points, Matrix4x4 transform)
        {
            foreach (var point in points)
            {
                var p = Vector3.Transform(point, transform);
                if (p.Y is > 0 and < 36 && p.X * p.X + p.Z * p.Z < 21 * 21) return true;
            }
            return false;
        }

        private const string ZoneSource = SceneShader + "\n" + ArenaShader;

        private float _arenaCameraDistance;

        private void UploadArena(NativeArena level, CancellationToken token)
        {
            HeightField = new ArenaHeightField();
            if (!level.FullMap)
            {
                _arenaCameraDistance = ZoneCamera.At(level.Map.Cameras, level.Spawn.Origin).Distance;
                level = level with { Map = BossArenas.CombatScene(level.Map, level.Spawn) };
            }
            var map = level.Map;
            var data = File.ReadAllBytes(Path.Combine(level.Directory, "scene.bin"));
            ReadOnlySpan<T> Read<T>(ZoneSceneRange? range) where T : unmanaged => range == null ? [] :
                MemoryMarshal.Cast<byte, T>(data.AsSpan(checked((int)range.Offset), checked(range.Count * Marshal.SizeOf<T>())));

            if (!level.FullMap)
            {
                var floors = new List<(int, Vector3)>();
                foreach (var batch in map.Batches)
                {
                    if (batch.Layer != "solid" || !map.Meshes[batch.Mesh].Key.Contains("floor", StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (var m in Read<Matrix4x4>(batch.Matrices))
                        if (Vector3.DistanceSquared(m.Translation, level.Spawn.Origin) < 144)
                            floors.Add((batch.Mesh, m.Translation));
                }
                level = level with { Spawn = BossArenas.CombatCentre(level.Spawn, floors) };
            }
            var mapRotation = level.Spawn.ToLocalRotation;
            if (!level.FullMap && map.LightVolume is { Count: > 0, Offset: >= 0 } range &&
                range.Offset <= data.Length - range.Count &&
                ZoneLightVolume.Tile(Read<byte>(range), level.Spawn.Origin, mapRotation, token) is { } samples)
            {
                const int side = ZoneLightVolume.Side;
                using var lightTile = device.CreateTexture2D(Format.R32G32B32A32_Float, side, side * ZoneLightVolume.Planes,
                    mipLevels: 1, bindFlags: BindFlags.ShaderResource);
                context.UpdateSubresource(samples, lightTile, 0, side * 16);
                _volumeIrradiance = Keep(device.CreateShaderResourceView(lightTile));
            }
            UploadGrade(level, token);

            var cache = new Dictionary<(int, bool), ID3D11ShaderResourceView?>();
            // Share the six uploaded faces across components. Only the rotation
            // and linear light tint need a distinct constant buffer per setting.
            var captures = new Dictionary<string, ID3D11ShaderResourceView>();
            var probes = new Dictionary<ZoneProbe, LocalProbe>();
            LocalProbe? ResolveProbe(ZoneProbe? probe)
            {
                if (probe == null) return null;
                if (probes.TryGetValue(probe, out var match)) return match;
                if (!map.Captures.TryGetValue(probe.Texture, out var range) || range.Count != GameEnvironmentCube.Length ||
                    range.Offset < 0 || range.Offset > data.Length - range.Count) return null;
                var bytes = Read<byte>(range);
                if (!captures.TryGetValue(probe.Texture, out var view))
                    captures[probe.Texture] = view = Keep(UploadCube(bytes));
                var angle = (probe.Angle + level.Spawn.Facing) * MathF.PI / 180;
                var constants = IncidentLighting(bytes, angle, 1, new(probe.Red, probe.Green, probe.Blue, 1));
                return probes[probe] = new(view, Keep(device.CreateBuffer<Vector4>(constants, BindFlags.ConstantBuffer)));
            }
            int[]? firstMips = null;
            if (map.Textures.Any(t => t.PreviewLimit > 0))
            {
                var distance = Enumerable.Repeat(float.PositiveInfinity, map.Textures.Count).ToArray();
                foreach (var batch in map.Batches)
                {
                    if (batch.Layer is "sky" or "effect" or "cloud") continue;
                    float near = float.PositiveInfinity;
                    foreach (var placement in Read<Matrix4x4>(batch.Matrices))
                        near = Math.Min(near, Vector3.Distance(placement.Translation, level.Spawn.Origin));
                    void Note(int index)
                    {
                        if ((uint)index < distance.Length) distance[index] = Math.Min(distance[index], near);
                    }
                    foreach (var slot in batch.Materials)
                    {
                        if ((uint)slot >= map.Materials.Count) continue;
                        var m = map.Materials[slot];
                        Note(m.Diffuse); Note(m.Normal); Note(m.Emissive);
                        if (m.Surface is { } profile) { Note(profile.Orm); Note(profile.DetailNormal); }
                        if (m.Overlay is { } overlay) { Note(overlay.Diffuse); Note(overlay.Normal); }
                    }
                }
                firstMips = ZoneTextureDetail.FirstMips(map.Textures, distance);
            }
            var textureBuffers = new Dictionary<int, byte[]>();
            ID3D11ShaderResourceView? Texture(int id, bool srgb)
            {
                if ((uint)id >= map.Textures.Count) return null;
                srgb = map.Textures[id].Srgb ?? srgb;
                if (!cache.TryGetValue((id, srgb), out var view))
                    cache[(id, srgb)] = view = ArenaTexture(level.Directory, map.Textures[id], srgb, firstMips?[id] ?? 0, textureBuffers);
                return view;
            }

            var buffers = new Dictionary<int, (ID3D11Buffer Vertices, ID3D11Buffer Indices)>();
            var colliders = new List<(float Distance, ZoneSceneRange Points, ZoneSceneRange Indices, Matrix4x4 Transform)>();
            // Some destructible platforms have an invisible floor marker and a rotated set of
            // matching sections stored in cinematic levels. Only restore complete sets at the spawn.
            var restored = new Dictionary<int, HashSet<int>>();
            var staged = level.Spawn.ZoneId is 37022 or 37112;
            var astalgia = level.Spawn is { ZoneId: 37094, NpcId: 480814 };
            var aegir = level.Spawn is { ZoneId: 37512, NpcId: 485324, Platform: ArenaPlatform.Intact or ArenaPlatform.Inner };
            if (!level.FullMap && (level.Spawn.ZoneId == 37544 || astalgia || staged || aegir))
            {
                var candidates = new List<(string Key, int Material, Matrix4x4 Transform)>();
                var locations = new List<(int Batch, int Instance)>();
                foreach (var (index, part) in map.Batches.Index())
                {
                    if (part.Layer != "cutscene" || part.Materials.Count == 0) continue;
                    var key = map.Meshes[part.Mesh].Key;
                    if (!key.Contains("floor", StringComparison.OrdinalIgnoreCase) &&
                        !(staged && key.Contains("memonast_module", StringComparison.OrdinalIgnoreCase))) continue;
                    var transforms = Read<Matrix4x4>(part.Matrices);
                    for (var i = 0; i < transforms.Length; i++)
                    {
                        var offset = transforms[i].Translation - level.Spawn.Origin;
                        if (staged ? offset.LengthSquared() > 32 * 32 : astalgia ? offset.LengthSquared() > 20 * 20 :
                            Math.Abs(offset.Y) > .1f || offset.LengthSquared() > 64) continue;
                        candidates.Add((key, part.Materials[0], transforms[i]));
                        locations.Add((index, i));
                    }
                }
                var selected = staged ? BossArenas.StageFloor(level.Spawn, candidates) :
                    aegir ? BossArenas.AegirFloor(level.Spawn, candidates) :
                    astalgia ? BossArenas.AstalgiaFloor(level.Spawn.Origin, candidates) : BossArenas.FinalDayFloor(candidates);
                foreach (var i in selected)
                {
                    var (batch, instance) = locations[i];
                    if (!restored.TryGetValue(batch, out var set)) restored[batch] = set = [];
                    set.Add(instance);
                }
                _intactPlatform = restored.Count != 0;
            }
            var transitioned = !level.FullMap && BossArenas.HasDistortedFloor(map, level.Spawn);
            var platforms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var marker in map.Batches.Where(b => b.Layer == "platform"))
            {
                var key = map.Meshes[marker.Mesh].Key;
                if (!key.EndsWith("_sm", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var transform in Read<Matrix4x4>(marker.Matrices))
                    if (Vector3.DistanceSquared(transform.Translation, level.Spawn.Origin) <= 1)
                        platforms.Add(key[..^3]);
            }
            foreach (var batchId in Enumerable.Range(0, map.Batches.Count).OrderBy(i => map.Batches[i].Layer switch
                { "cutscene" => 1, "support" => 2, _ => 0 }))
            {
                var batch = map.Batches[batchId];
                token.ThrowIfCancellationRequested();
                // Aegir has two animated replacement planes over the static
                // combat floor. Without an active transition show the initial
                // state. Preserve mixed draws and the full map for inspection.
                if (!level.FullMap && batch.Materials.Count > 0 && batch.Materials.All(id =>
                    (uint)id < map.Materials.Count &&
                    (transitioned ? map.Materials[id].BeforeTransition : map.Materials[id].AfterTransition))) continue;
                var clouds = batch.Layer == "cloud";
                var sky = batch.Layer == "sky" || clouds;
                var floorPiece = restored.TryGetValue(batchId, out var floorIndices);
                var platform = !level.FullMap && batch.Layer == "cutscene" && !floorPiece;
                var support = batch.Layer == "support";
                if (support)
                {
                    if (level.FullMap || _floorFound || _intactPlatform || map.Terrain.Count > 0 ||
                        batch.Materials is not [var material] || (uint)material >= map.Materials.Count ||
                        map.Materials[material] is not { Translucent: false, Diffuse: >= 0 }) continue;
                }
                else if (!level.FullMap && !floorPiece && (platform ? _floorFound || restored.Count > 0 :
                    !sky && batch.Layer != "solid")) continue;
                var mesh = map.Meshes[batch.Mesh];
                if (platform && (mesh.Key.Length < 5 || !mesh.Key.EndsWith("_sm", StringComparison.OrdinalIgnoreCase)
                    || !platforms.Contains(mesh.Key[..^4]))) continue;
                var points = Read<Vector3>(mesh.Positions);
                if (points.IsEmpty || mesh.Indices.Count == 0) continue;
                var min = points[0];
                var max = min;
                foreach (var p in points)
                {
                    min = Vector3.Min(min, p);
                    max = Vector3.Max(max, p);
                }
                var transforms = Read<Matrix4x4>(batch.Matrices);
                var remap = Read<Vector4>(batch.LightmapPlaces);
                var instances = new List<Placement>();
                var bounds = new List<Bounds>();
                for (int i = 0; i < transforms.Length; i++)
                {
                    var m = transforms[i];
                    m.Translation -= level.Spawn.Origin;
                    m *= mapRotation;
                    var centre = Vector3.Transform((min + max) * .5f, m);
                    var half = (max - min) * .5f;
                    var extent = Vector3.Abs(Vector3.TransformNormal(Vector3.UnitX * half.X, m))
                        + Vector3.Abs(Vector3.TransformNormal(Vector3.UnitY * half.Y, m))
                        + Vector3.Abs(Vector3.TransformNormal(Vector3.UnitZ * half.Z, m));
                    var distance = Vector3.Max(Vector3.Abs(centre) - extent, Vector3.Zero).LengthSquared();
                    if (!level.FullMap && distance > (sky ? 800 * 800 : 220 * 220)) continue;
                    if (floorIndices != null && !floorIndices.Contains(i)) continue;
                    // Broken phase rubble overlaps the intact floor. Only cull instances
                    // that actually enter the playable disc above its surface.
                    if (level.Spawn.ZoneId == 37544 && !floorPiece && !sky && restored.Count != 0 && distance < 45 * 45 &&
                        centre.Y + extent.Y > 0 && IntersectsFinalDayFloor(points, m)) continue;
                    if (platform && m.Translation.LengthSquared() > 1) continue;
                    if (support && (extent.X < 5 || extent.Z < 5 || extent.Y > Math.Min(extent.X, extent.Z) * .05f ||
                        Math.Abs(centre.Y + extent.Y) > .5f || !HasFloor(points, Read<ushort>(mesh.Indices), m))) continue;
                    if (!_floorFound && !sky && !platform && distance < 4)
                        _floorFound = HasFloor(points, Read<ushort>(mesh.Indices), m);
                    instances.Add(new(m, remap.IsEmpty ? default : remap[i]));
                    if (!sky || clouds) bounds.Add(new(centre, extent));
                    if (support) break;
                }
                if (platform)
                {
                    var quarters = BossArenas.PlatformQuarters(instances.Select(p => p.Transform).ToArray());
                    if (quarters.Length != 4) continue;
                    instances = quarters.Select(i => instances[i]).ToList();
                    bounds = quarters.Select(i => bounds[i]).ToList();
                    _intactPlatform = true;
                }
                if (instances.Count == 0) continue;
                if (!sky) _lightReceivers |= batch.LightingChannels;
                if (!sky)
                    for (var i = 0; i < instances.Count; i++)
                    {
                        var (centre, extent) = bounds[i];
                        var nearest = Vector3.Max(Vector3.Abs(centre) - extent, Vector3.Zero);
                        if (nearest.X <= 64 && nearest.Z <= 64 && centre.Y + extent.Y >= -6 && centre.Y - extent.Y <= 10)
                            colliders.Add((nearest.LengthSquared(), mesh.Positions, mesh.Indices, instances[i].Transform));
                    }
                if (platform) bounds.Clear();
                if (!buffers.TryGetValue(batch.Mesh, out var gpu))
                {
                    var uv = Read<uint>(mesh.Uvs);
                    var normals = Read<uint>(mesh.Normals);
                    var tangents = Read<uint>(mesh.Tangents);
                    var colours = Read<uint>(mesh.Colours);
                    var baked = Read<uint>(mesh.LightmapUvs);
                    var vertices = new ZoneVertex[points.Length];
                    for (int i = 0; i < vertices.Length; i++)
                        vertices[i] = new(points[i], normals.IsEmpty ? 0x7f00u : normals[i], uv[i], baked.IsEmpty ? 0 : baked[i],
                            tangents.Length == points.Length ? tangents[i] : 0, colours.Length == points.Length ? colours[i] : uint.MaxValue);
                    gpu = (Keep(device.CreateBuffer<ZoneVertex>(vertices, BindFlags.VertexBuffer)),
                        Keep(device.CreateBuffer<ushort>(Read<ushort>(mesh.Indices).ToArray(), BindFlags.IndexBuffer)));
                    buffers.Add(batch.Mesh, gpu);
                }
                var all = instances.ToArray();
                var placements = new ZoneInstances(Keep(device.CreateBuffer<Placement>(all, BindFlags.VertexBuffer)), all, bounds.ToArray(), batchId, batch.SortPriority);
                if (bounds.Count > 0 || level.FullMap) _scenery.Add(placements);
                var light = !remap.IsEmpty && mesh.LightmapUvs != null && (uint)batch.Lightmap < map.Lightmaps.Count
                    ? Texture(map.Lightmaps[batch.Lightmap], false) : null;
                foreach (var section in mesh.Sections)
                {
                    if ((uint)section.Material >= batch.Materials.Count) continue;
                    var id = batch.Materials[section.Material];
                    if ((uint)id >= map.Materials.Count) continue;
                    var mat = map.Materials[id];
                    if (mat.Key.StartsWith("lv_navimesh.", StringComparison.OrdinalIgnoreCase)) continue;
                    if (clouds && mat.Cloud is { } cloud)
                    {
                        var cloudBase = Texture(cloud.Diffuse, true);
                        if (cloudBase == null) continue;
                        var cloudNormal = Texture(cloud.Normal, false);
                        var overlay = Texture(cloud.Overlay, true);
                        var mask = Texture(cloud.Mask, false);
                        var settings = CloudConstants(cloud, cloudNormal != null, overlay != null, mask != null, min, max);
                        placements.Transparent = true;
                        _cloudDraws.Add(new(gpu.Vertices, gpu.Indices, placements, section,
                            Keep(device.CreateBuffer<Vector4>(settings, BindFlags.ConstantBuffer)), [cloudBase, cloudNormal, overlay, mask], id));
                        continue;
                    }
                    var colour = Texture(mat.Diffuse, true);
                    var normal = sky ? null : Texture(mat.Normal, false);
                    var emission = Texture(mat.Emissive, true);
                    var surface = sky ? null : mat.Surface;
                    var pbr = surface?.Pbr;
                    var orm = Texture(surface?.Orm ?? -1, false);
                    var detail = Texture(surface?.DetailNormal ?? -1, false);
                    var legacy = sky ? null : mat.Reflection;
                    var reflectionMap = Texture(legacy?.Texture ?? -1, true);
                    var coat = sky ? null : mat.Overlay;
                    var coatColour = Texture(coat?.Diffuse ?? -1, true);
                    var coatNormal = Texture(coat?.Normal ?? -1, false);
                    var opacity = sky ? null : Texture(mat.OpacityMap, false);
                    if (sky && colour == null && emission == null) continue;
                    Vector4[] values = [
                        new(Rgb(mat.Tint) * (colour == null ? LinearRgb(mat.Colour) : Vector3.One), mat.Tiling),
                        new(Rgb(mat.EmissiveColour), BitConverter.UInt32BitsToSingle(batch.LightingChannels)),
                        new(Math.Max(.04f, mat.Roughness), mat.Metalness, mat.NormalStrength, mat.Masked ? (mat.BaseShader ? .3333f : .5f) : 0),
                        new(colour == null ? 0 : 1, normal == null ? 0 : 1, emission == null ? 0 : 1, light == null ? 0 : 1),
                        new(surface?.Occlusion ?? 1, surface?.Roughness ?? 1, surface?.Metalness ?? 1, orm == null ? 0 : 1),
                        new(surface?.OcclusionPower ?? 1, surface?.RoughnessPower ?? 1, surface?.MetalnessPower ?? 1, surface?.Specular ?? .5f),
                        new(detail == null ? 0 : 1, surface?.DetailTiling ?? 1, surface?.DetailStrength ?? 1, mat.Opacity),
                        new(pbr?.MetalBrightness ?? surface?.MetalBrightness ?? 1, surface?.NonMetalBrightness ?? 1, mat.Saturation,
                            pbr != null ? 1 : reflectionMap != null ? 0 : surface?.Reflection ?? 1),
                        new(surface == null ? Vector3.One : Rgb(surface.MetalTint), mat.Translucent ? 1 : 0),
                        new(surface?.MetalRoughness ?? 1, surface?.MetalRoughnessPower ?? 1, surface?.DiffuseBrightness ?? 1, mat.BaseShader ? pbr == null ? 1 : 2 : 0),
                        surface == null || pbr != null ? Vector4.One : new(Rgb(surface.ReflectionTint), surface.ReflectionContrast),
                        legacy == null ? Vector4.Zero : new(Rgb(legacy.Tint), legacy.Contrast),
                        new(reflectionMap == null ? 0 : legacy!.Strength, legacy?.Tiling ?? 1,
                            legacy?.WorldAligned == true ? 1 : 0, mat.TilingYScale),
                        new(mapRotation.M11, mapRotation.M31, level.Spawn.Origin.X * .03f, level.Spawn.Origin.Z * .03f),
                        new(pbr == null ? 0 : pbr.MetalRoughness ? 2 : 1, pbr?.MaskBrightness ?? -1,
                            pbr?.MaskSaturation ?? 1, legacy?.Blend == true ? 1 : 0),
                        coat == null || coatColour == null ? Vector4.Zero :
                            new(coat.Painted ? 2 : 1, coat.Tiling, (coat.Inverted ? -1 : 1)*(coat.Sharpness+1),
                                coatNormal == null ? -1 : coat.NormalStrength),
                        coat == null ? Vector4.One : new(Rgb(coat.Tint), coat.Saturation),
                        coat == null ? Vector4.Zero : new(Vector3.TransformNormal(Rgb(coat.Direction), mapRotation), coat.Bias),
                        new(opacity == null ? 0 : 1, mat.OpacityFalloff,
                            mat.CullBackFaces && !mat.Translucent && !sky ? 1 : 0, 0)
                    ];
                    if (!sky && mat.Translucent && colour == null && emission == null) continue;
                    if (!sky && mat.Translucent) placements.Transparent = true;
                    (sky ? _skyDraws : mat.Translucent ? _glassDraws : _arenaDraws).Add(new(gpu.Vertices, gpu.Indices, placements, section,
                        Keep(device.CreateBuffer<Vector4>(values, BindFlags.ConstantBuffer)), [colour, normal, emission, light, orm, detail, reflectionMap, coatColour, coatNormal, opacity], id,
                        sky ? null : ResolveProbe(batch.Probe)));
                }
            }
            var terrain = new List<int>();
            var normalsAt = new Dictionary<Vector3, Vector3>();
            for (var tileId = 0; tileId < map.Terrain.Count; tileId++)
            {
                var tile = map.Terrain[tileId];
                token.ThrowIfCancellationRequested();
                var points = Read<Vector3>(tile.Positions);
                var uv = Read<Vector2>(tile.Uvs);
                var indices = Read<ushort>(tile.Indices);
                if (points.IsEmpty || indices.IsEmpty || points.Length != uv.Length) continue;
                var near = false;
                foreach (var point in points)
                    if (Vector3.DistanceSquared(point, level.Spawn.Origin) < 200 * 200) { near = true; break; }
                if (!near && !level.FullMap) continue;
                terrain.Add(tileId);
                for (int i = 0; i + 2 < indices.Length; i += 3)
                {
                    var a = points[indices[i]];
                    var b = points[indices[i + 1]];
                    var c = points[indices[i + 2]];
                    var n = Vector3.Cross(b - a, c - a);
                    if (n.Y < 0) n = -n;
                    normalsAt[a] = normalsAt.GetValueOrDefault(a) + n;
                    normalsAt[b] = normalsAt.GetValueOrDefault(b) + n;
                    normalsAt[c] = normalsAt.GetValueOrDefault(c) + n;
                }
            }
            foreach (var tileId in terrain)
            {
                var tile = map.Terrain[tileId];
                token.ThrowIfCancellationRequested();
                var points = Read<Vector3>(tile.Positions);
                var uv = Read<Vector2>(tile.Uvs);
                var indices = Read<ushort>(tile.Indices);
                var weights = Read<byte>(tile.Weights);
                var stride = tile.Layers.Count;
                if (weights.Length != checked(stride * points.Length)) continue;
                var vertices = new GroundVertex[points.Length];
                for (var i = 0; i < points.Length; i++)
                {
                    ulong mask = stride == 0 ? 255u : 0;
                    for (var j = 0; j < Math.Min(stride, 8); j++) mask |= (ulong)weights[i * stride + j] << (8 * j);
                    var normal = Vector3.TransformNormal(normalsAt.GetValueOrDefault(points[i]), mapRotation);
                    vertices[i] = new(Vector3.TransformNormal(points[i] - level.Spawn.Origin, mapRotation), uv[i], mask,
                        normal.LengthSquared() > 1e-12f ? Vector3.Normalize(normal) : Vector3.UnitY);
                }
                var layers = new Vector4[24];
                var views = new ID3D11ShaderResourceView?[16];
                layers[16].X = 1;
                if (stride == 0)
                {
                    var mat = (uint)tile.Material < map.Materials.Count ? map.Materials[tile.Material] : null;
                    views[0] = Texture(mat?.Diffuse ?? -1, true);
                    layers[0] = new(mat == null ? new Vector3(.4f) :
                        Rgb(mat.Tint) * (views[0] == null ? LinearRgb(mat.Colour) : Vector3.One), views[0] == null ? 0 : mat!.Tiling);
                }
                for (var j = 0; j < Math.Min(stride, 8); j++)
                {
                    var layer = tile.Layers[j];
                    views[j] = Texture(layer.Texture, true);
                    layers[j] = new(Rgb(layer.Tint), views[j] == null ? 0 : layer.Tiling);
                    views[8 + j] = Texture(layer.Normal, false);
                    layers[8 + j] = new(layer.Desaturation, views[8 + j] == null ? 0 : layer.NormalStrength,
                        layer.Specular, layer.Name == "layerwet" ? 1 : 0);
                    var rotation = layer.Rotation * MathF.Tau;
                    layers[16 + j] = new(MathF.Cos(rotation), MathF.Sin(rotation), 0, 0);
                }
                _ground.Add(new(Keep(device.CreateBuffer<GroundVertex>(vertices, BindFlags.VertexBuffer)),
                    Keep(device.CreateBuffer<ushort>(indices.ToArray(), BindFlags.IndexBuffer)), (uint)indices.Length,
                    Keep(device.CreateBuffer<Vector4>(layers, BindFlags.ConstantBuffer)), views, tileId));
                var transform = Matrix4x4.CreateTranslation(-level.Spawn.Origin) * mapRotation;
                colliders.Add((0, tile.Positions, tile.Indices, transform));
                if (!_floorFound) _floorFound = HasFloor(points, indices, transform);
            }
            UploadLights(level);
            PrepareFluids(level, Texture);
            if (level.FullMap) { PrepareArenaShaders(); return; }
            if (_arenaDraws.Count == 0 && _ground.Count == 0) throw new InvalidDataException("No static scenery near the recorded spawn.");
            _floorFound |= _intactPlatform;
            var field = HeightField;
            foreach (var force in level.Map.Attractors)
                field.Walls.AddAttractor(Vector3.TransformNormal(Rgb(force.Position) - level.Spawn.Origin, mapRotation),
                    force.Range, force.Strength, force.Exponent);
            var buildSurface = Task.Run(() =>
            {
                var ordered = colliders.OrderBy(c => c.Distance).ToArray();
                foreach (bool detail in new[] { false, true })
                foreach (var collider in ordered)
                {
                    if (detail && field.Walls.Full) return;
                    token.ThrowIfCancellationRequested();
                    field.Add(Read<Vector3>(collider.Points), Read<ushort>(collider.Indices), collider.Transform, detail, token);
                }
            }, token);
            try { PrepareArenaShaders(); }
            finally { buildSurface.GetAwaiter().GetResult(); }
            // Giant bosses stand in a recess beyond the lip. Sample the
            // playable surface ahead without moving their animation origins.
            var ahead = level.Spawn switch
            {
                { ZoneId: 37502, NpcId: 485081 } or { ZoneId: 37072, NpcId: 480904 } => 8,
                { ZoneId: 37092, NpcId: 480811 } => 12, // Primordial Nightmare, centre of the ring
                { ZoneId: 37081, NpcId: 480621 } => 20, // Saydon, beyond the card table
                _ => 0
            };
            if (field.PlatformHeight(ahead) is float height)
            {
                _floorFound = true;
                _platformHeight = height;
            }
        }

        private void PrepareArenaShaders()
        {
            PrepareReflections();
            var source = _reflect == null ? ZoneSource : "#define ARENA_REFLECTIONS\n" + ZoneSource;
            var vertex = NativeShaders.Compile(ZoneSource, "ZoneVS", "vs_5_0");
            _arenaVs = Keep(device.CreateVertexShader(vertex));
            if (_ground.Count > 0)
            {
                var ground = NativeShaders.Compile(ZoneSource, "GroundVS", "vs_5_0");
                _groundVs = Keep(device.CreateVertexShader(ground));
                _groundPs = Keep(device.CreatePixelShader(NativeShaders.Compile(source, "GroundPS")));
                _groundLayout = Keep(device.CreateInputLayout([
                    new("POSITION", 0, Format.R32G32B32_Float, 0, 0),
                    new("NORMAL", 0, Format.R32G32B32_Float, 28, 0),
                    new("TEXCOORD", 0, Format.R32G32_Float, 12, 0),
                    new("COLOR", 0, Format.R8G8B8A8_UNorm, 20, 0),
                    new("COLOR", 1, Format.R8G8B8A8_UNorm, 24, 0)], ground));
                var groundMaterial = new Vector4[19];
                groundMaterial[7].W = 1;
                groundMaterial[10] = Vector4.One;
                groundMaterial[1].W = BitConverter.UInt32BitsToSingle(1);
                _groundMaterial = Keep(device.CreateBuffer<Vector4>(groundMaterial, BindFlags.ConstantBuffer));
            }
            if (_cloudDraws.Count > 0)
            {
                _cloudVs = Keep(device.CreateVertexShader(NativeShaders.Compile(ZoneSource + CloudShader, "CloudVS", "vs_5_0")));
                _cloudPs = Keep(device.CreatePixelShader(NativeShaders.Compile(ZoneSource + CloudShader, "CloudPS")));
            }
            if (_skyDraws.Count > 0 || _glassDraws.Count > 0)
            {
                _skyVs = Keep(device.CreateVertexShader(NativeShaders.Compile(ZoneSource, "SkyVS", "vs_5_0")));
                _skyPs = Keep(device.CreatePixelShader(NativeShaders.Compile(ZoneSource, "SkyPS")));
                var state = DepthStencilDescription.DepthRead;
                state.DepthFunc = ComparisonFunction.Equal;
                _skyDepth = Keep(device.CreateDepthStencilState(state));
            }
            _arenaPs = Keep(device.CreatePixelShader(NativeShaders.Compile(source, "ZonePS")));
            var tile = SamplerDescription.LinearWrap;
            tile.Filter = Filter.Anisotropic;
            tile.MaxAnisotropy = 4;
            _tile = Keep(device.CreateSamplerState(tile));
            static InputElementDescription Instance(uint i) => new("INSTANCE", i, Format.R32G32B32A32_Float,
                i * 16, 1, InputClassification.PerInstanceData, 1);
            _arenaLayout = Keep(device.CreateInputLayout([
                new("POSITION", 0, Format.R32G32B32_Float, 0, 0),
                new("NORMAL", 0, Format.R8G8B8A8_SNorm, 12, 0),
                new("TEXCOORD", 0, Format.R16G16_Float, 16, 0),
                new("TEXCOORD", 1, Format.R16G16_Float, 20, 0),
                new("TANGENT", 0, Format.R8G8B8A8_SNorm, 24, 0),
                new("COLOR", 0, Format.R8G8B8A8_UNorm, 28, 0),
                Instance(0), Instance(1), Instance(2), Instance(3), Instance(4)], vertex));
        }

        private void DrawArena(ID3D11Buffer constants, Matrix4x4 camera)
        {
            CullScenery(camera);
            BindShadows();
            if (_floorTarget != null) context.ClearRenderTargetView(_floorTarget, default);
            if (_reflect != null) context.ClearRenderTargetView(_gbuffer[0], default);
            if (_arenaTargets != null) context.OMSetRenderTargets(_arenaTargets, _depthView);
            context.OMSetDepthStencilState(null);
            context.IASetInputLayout(_arenaLayout);
            context.VSSetShader(_arenaVs);
            context.PSSetShader(_arenaPs);
            context.VSSetConstantBuffer(1, constants);
            context.PSSetConstantBuffer(1, constants);
            context.PSSetSampler(1, _tile!);
            BindEnvironment();
            if (_volumeIrradiance != null) context.PSSetShaderResource(26, _volumeIrradiance);
            DrawBatches(_arenaDraws);
            if (_ground.Count > 0)
            {
                context.IASetInputLayout(_groundLayout);
                context.VSSetShader(_groundVs);
                context.PSSetShader(_groundPs);
                context.PSSetConstantBuffer(2, _groundMaterial!);
                foreach (var draw in _ground)
                {
                    if (_mapView != null)
                    {
                        int mask = _mapView.Layers[draw.Tile];
                        BindMapEdit(mask & 255, (mask & 256) != 0);
                    }
                    context.IASetVertexBuffer(0, draw.Vertices, GroundStride);
                    context.IASetIndexBuffer(draw.Indices, Format.R16_UInt, 0);
                    context.PSSetConstantBuffer(4, draw.Layers);
                    for (uint j = 0; j < 8; j++)
                    {
                        context.PSSetShaderResource(7 + j, draw.Textures[j]!);
                        context.PSSetShaderResource(16 + j, draw.Textures[8 + j]!);
                    }
                    context.DrawIndexed(draw.Count, 0, 0);
                }
                context.IASetInputLayout(_arenaLayout);
            }
            if (_arenaTargets != null) context.OMSetRenderTargets(_sceneView!, _depthView);
            if (_skyDraws.Count > 0)
            {
                context.OMSetDepthStencilState(_skyDepth);
                context.OMSetBlendState(_alpha);
                context.VSSetShader(_skyVs);
                context.PSSetShader(_skyPs);
                DrawBatches(_skyDraws);
                context.OMSetBlendState(null);
            }
            if (_reflect != null) DrawReflections();
            DrawTranslucency();
            context.PSUnsetShaderResources(0, 35);
        }

        private void DrawBatches(List<ZoneDraw> draws)
        {
            LocalProbe? active = null;
            foreach (var draw in draws)
                if (draw.Instances.Count != 0)
                    DrawMesh(draw, 0, draw.Instances.Count, false, ref active);
            if (active != null) BindEnvironment();
        }

        private void DrawMesh(ZoneDraw draw, uint first, uint count, bool cloud, ref LocalProbe? active)
        {
            if (_mapView != null)
            {
                var display = _mapView.Visible[draw.Instances.Batch];
                if (display == 0) return;
                BindMapEdit(_mapView.Materials[draw.MaterialId], display == 2);
            }
            if (!ReferenceEquals(draw.Probe, active))
            {
                active = draw.Probe;
                if (active == null) BindEnvironment();
                else
                {
                    context.PSSetConstantBuffer(8, active.Incident);
                    context.PSSetShaderResource(25, active.View);
                }
            }
            context.IASetVertexBuffer(0, draw.Vertices, 32);
            context.IASetVertexBuffer(1, draw.Instances.Buffer, 80);
            context.IASetIndexBuffer(draw.Indices, Format.R16_UInt, 0);
            if (cloud)
            {
                context.VSSetConstantBuffer(9, draw.Material);
                context.PSSetConstantBuffer(9, draw.Material);
            }
            else context.PSSetConstantBuffer(2, draw.Material);
            for (uint i = 0; i < draw.Textures.Length; i++)
                context.PSSetShaderResource(i < 4 ? i : i < 7 ? i + 1 : i < 9 ? i + 20 : 34, draw.Textures[i]!);
            context.DrawIndexedInstanced((uint)draw.Section.IndexCount, count, (uint)draw.Section.FirstIndex, 0, first);
        }
    }
}
