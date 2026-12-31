using System.Collections.Concurrent;
using System.IO;
using System.Numerics;
using System.Text.Json;
using Arkive.Core.Discovery;
using Arkive.Core.Particles;
using Arkive.Core.Viewer;
using Arkive.Core.Viewer.Shaders;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Arkive.App;

public sealed class NativeSceneSource(string json, string directory) : IDisposable
{
    // Opt in at model loading time. Boss encounters and map previews share
    // this renderer but must not inherit the player selection scene.
    internal bool PlayerCloseup { get; init; }
    internal CharacterCreatorLighting? Creator { get; init; }
    internal static bool IsPlayerModel(ModelViewerRequest request) =>
        request.ClassName.Equals("SkeletalMesh", StringComparison.OrdinalIgnoreCase) &&
        request.ObjectName.StartsWith("PC_", StringComparison.OrdinalIgnoreCase);

    public string Json { get; } = json;
    public string Directory { get; } = directory;
    private NativeParticleRenderer? _idle;
    private bool _disposed;

    internal NativeParticleRenderer? Take(ShaderCacheIndex? index, string root, NativeArena? arena)
    {
        var renderer = _idle;
        _idle = null;
        if (renderer == null || renderer.Matches(index, root, arena)) return renderer;
        renderer.Dispose();
        return null;
    }

    internal void Return(NativeParticleRenderer renderer)
    {
        if (_disposed || _idle != null) renderer.Dispose();
        else _idle = renderer;
    }

    public void Dispose()
    {
        _disposed = true;
        _idle?.Dispose();
        _idle = null;
    }
}
internal sealed class NativeSceneException(string message, Exception inner) : Exception(message, inner);

public sealed partial class NativeParticleRenderer
{
    private sealed partial class Pass
    {
        private const string SceneShader = """
            cbuffer Pose : register(b0) {
                row_major float4x4 model, bindPose;
            };
            Buffer<float4> joints : register(t8);
            cbuffer Frame : register(b1) {
                row_major float4x4 viewProjection, inverseVP;
                float4 eye;
                float4 bg;
                float4 viewport;
                float4 lights[64];
                float4 sun;
                float4 sunColour;
                float4 zoneAmbient, zoneFog, zoneFogColour, oppositeFog, cue, platform;
                float4 character, sceneClock;
            };
            struct Vertex {
                float3 pos : POSITION;
                float3 n : NORMAL;
                float4 t : TANGENT;
                float4 uv : TEXCOORD0;
                float4 uv2 : TEXCOORD1;
                float4 colour : COLOR0;
                float4 indices : BLENDINDICES;
                float4 weights : BLENDWEIGHT;
            };
            cbuffer Export : register(b7) { float4 bakeTile; };
            float4 projectVertex(Vertex i, float4 w) {
                return bakeTile.z > 0 ? float4((i.uv.xy + bakeTile.xy)*2-1,.5,1) : mul(w,viewProjection);
            }
            void skin(Vertex i, out float4 w, out float3 n, out float3 t) {
                float4x4 bones = 0;
                [unroll] for (int j=0; j<4; j++) {
                    uint k = (uint)i.indices[j] * 4;
                    bones += float4x4(joints[k], joints[k+1], joints[k+2], joints[k+3]) * i.weights[j];
                }
                float4x4 transform = mul(mul(bindPose, bones), model);
                w = mul(float4(i.pos,1), transform);
                float3x3 a = (float3x3)transform;
                float3x3 cofactor = float3x3(cross(a[1],a[2]),cross(a[2],a[0]),cross(a[0],a[1]));
                n = normalize(mul(i.n,cofactor) * (dot(a[0],cofactor[0]) < 0 ? -1 : 1));
                t = mul(i.t.xyz, a);
                t = normalize(t-n*dot(n,t));
            }
            struct Flat { float4 pos : SV_Position; float4 c : COLOR; };
            Flat Overlay(float3 p : POSITION, float4 c : COLOR) {
                Flat o;
                o.pos = mul(float4(p,1),viewProjection);
                o.c = c;
                return o;
            }
            float4 Paint(Flat p) : SV_Target { return p.c; }
            float4 Quad(uint id : SV_VertexID) : SV_Position {
                return float4(float2((id<<1)&2,id&2)*float2(2,-2)+float2(-1,1),0,1);
            }
            Texture2D emission : register(t0);
            Texture2D surface : register(t1);
            Texture2D albedo : register(t2);
            Texture2D depth : register(t3);
            Texture2D environment : register(t4);
            TextureCube gameEnvironment : register(t25);
            cbuffer Incident : register(b8) { float4 cubeParams, shR, shG, shB, shR2, shG2, shB2, shFinal, incidentOverride; };
            Texture2D backdrop : register(t5);
            Texture2D materialData : register(t6);
            Texture2D characterLight : register(t7);
            Texture2D<float2> occlusion : register(t14);
            Texture2D bakedPosition : register(t24);
            SamplerState filtered : register(s0);
            cbuffer ShadowFrame : register(b5) { row_major float4x4 lightProjection; };
            Texture2D<float> shadowDepth : register(t15);
            SamplerComparisonState shadowFilter : register(s2);
            // A creator key is a point light. Its position and falloff occupy
            // the otherwise unused platform vector outside of arenas.
            float3 primaryDirection(float3 world) {
                if (character.w <= 0) return sun.xyz;
                float3 delta = platform.xyz-world;
                return delta * rsqrt(max(1e-8,dot(delta,delta)));
            }
            float primaryFalloff(float3 world) {
                if (character.w <= 0) return 1;
                float3 delta = platform.xyz-world;
                float range = 1-dot(delta,delta)*character.w;
                return range <= 0 ? 0 : pow(range,platform.w);
            }
            float visibility(float3 world, float3 n) {
                // Offset grazing surfaces by the radius of the comparison filter in world units.
                float cosine = saturate(dot(n,primaryDirection(world)));
                float normalBias = character.y > 0 ? character.y * (1 + 1.5 * sqrt(1 - cosine*cosine)) : .035;
                float4 projected = mul(float4(world+n*normalBias,1),lightProjection);
                if (projected.w <= 0) return 1;
                float3 p = projected.xyz / projected.w;
                float edge = max(abs(p.x),abs(p.y));
                if (edge>=1 || p.z<=0 || p.z>=1) return 1;
                float2 uv = p.xy*float2(.5,-.5)+.5;
                float bias = character.w > 0 ? max(2e-7,(1-p.z)*normalBias/projected.w*.5) : .00025+.00055*(1-cosine);
                // Combine adjacent taps of a 1:3:4:3:1 tent in the comparison sampler.
                // Nine bilinear comparisons cover a five-texel kernel that follows the subpixel centre.
                uint w,h;
                shadowDepth.GetDimensions(w,h);
                float2 resolution = float2(w,h);
                float2 texel = uv*resolution-.5;
                float2 f = frac(texel), origin = floor(texel)+.5;
                float2 weights[3] = { 4-3*f, float2(7,7), 1+3*f };
                float2 taps[3] = { -2+(3-2*f)/weights[0], (3+f)/7, 2+f/weights[2] };
                float lit = 0;
                [unroll] for (int y=0; y<3; ++y)
                    [unroll] for (int x=0; x<3; ++x) {
                        float2 sampleUV = (origin+float2(taps[x].x,taps[y].y))/resolution;
                        lit += weights[x].x*weights[y].y*shadowDepth.SampleCmpLevelZero(shadowFilter,sampleUV,p.z-bias);
                    }
                return lerp(lit/144,1,smoothstep(.90,1,edge));
            }
            float3 fogColour(float3 ray) {
                // The terminator is the angle of equal contribution, not a
                // hard cutoff. UE3's per-pixel pass raises the cosine lobe
                // to a power, using world up when no sun is active.
                float3 direction = any(sunColour.rgb) ? sun.xyz : float3(0,1,0);
                float toward = pow(saturate(.5+.499*dot(ray,direction)),oppositeFog.w);
                return lerp(oppositeFog.rgb,zoneFogColour.rgb,toward);
            }
            float3 probeTint(float3 light, float3 d);
            // Three r160 PMREM: 256px faces, then smaller levels and six extra roughness bands.
            float3 radiance(Texture2D atlas, float3 d, float level) {
                float3 a = abs(d);
                float2 uv;
                float face, lower;
                if (a.y >= max(a.x,a.z)) {
                    uv = float2(-d.x, d.y > 0 ? -d.z : d.z) / max(a.y,1e-7);
                    face = 1; lower = d.y < 0;
                } else if (a.x > a.z) {
                    uv = float2(d.x > 0 ? d.z : -d.z, d.y) / a.x;
                    face = 0; lower = d.x < 0;
                } else {
                    uv = float2(d.z > 0 ? -d.x : d.x, d.y) / a.z;
                    face = 2; lower = d.z < 0;
                }
                float size = exp2(max(4,level));
                float2 tile = float2(face,lower)*size + float2(48*max(0,4-level),1024-4*size);
                float3 light = atlas.SampleLevel(filtered, (tile + 1 + (uv*.5+.5)*(size-2)) / float2(768,1024), 0).rgb;
                return probeTint(light,d);
            }
            // Avoid tinting an unassigned arena with the default sunset probe.
            float3 probeTint(float3 light, float3 d) {
                if (incidentOverride.w) return light*incidentOverride.rgb;
                if (zoneAmbient.w == 2) {
                    float3 ambient = zoneAmbient.rgb*3.14159;
                    // Height fog attenuates the ray downstream. Its inscattering
                    // colour is not the radiance of an unassigned reflection probe.
                    float3 tint = ambient/max(.001,max(ambient.x,max(ambient.y,ambient.z)));
                    return max(ambient,dot(light,float3(.2126,.7152,.0722))*tint);
                }
                return light;
            }
            struct MapLight { float4 position, colour, axis, cone; };
            struct SkyLight { float4 upper, lower; };
            cbuffer MapLights : register(b3) {
                float4 lightCount; MapLight lamps[32]; float4 arenaBounce;
                float4 skyCount; SkyLight hemispheres[8]; float4 arenaLighting;
            };
            // Baked UE3 character lighting, sampled in arena-local coordinates.
            // Each plane is a coefficient image. Sample at LOD 0, clamping to
            // texel centres so bilinear filtering never crosses into another plane.
            Texture2D volumeLight : register(t26);
            float3 volumeCoordinates(float3 p) {
                float2 d = abs(p.xz);
                float edge = 1 - smoothstep(.42,.50,max(d.x,d.y)*skyCount.w);
                float2 uv = clamp(.5 + p.xz*skyCount.w,skyCount.z*.5,1-skyCount.z*.5);
                return float3(uv,edge);
            }
            float4 volumeTerm(float2 uv,float plane) {
                return volumeLight.SampleLevel(filtered,float2(uv.x,(uv.y+plane)/11),0);
            }
            float4 actorIndirect(float3 pos,float3 n,float contrast) {
                float3 uv = volumeCoordinates(pos);
                float4 mean = volumeTerm(uv.xy,0);
                float3 light = volumeTerm(uv.xy,1).rgb*n.x + volumeTerm(uv.xy,2).rgb*n.y
                             + volumeTerm(uv.xy,3).rgb*n.z + volumeTerm(uv.xy,4).rgb*n.x*n.x
                             + volumeTerm(uv.xy,5).rgb*n.y*n.y + volumeTerm(uv.xy,6).rgb*n.z*n.z
                             + volumeTerm(uv.xy,7).rgb*n.x*n.y + volumeTerm(uv.xy,8).rgb*n.y*n.z
                             + volumeTerm(uv.xy,9).rgb*n.z*n.x;
                return float4(max(0,mean.rgb+light*contrast)/max(.0001,mean.w),mean.w*uv.z);
            }
            float3 skyIrradiance(float3 n, uint channels) {
                // The legacy base pass squares each hemisphere's half-Lambert weight.
                float2 w = saturate(.5 + float2(.5,-.5)*n.y);
                w *= w;
                float3 sum = 0;
                [loop] for (int i=0; i<(int)skyCount.x; i++) {
                    SkyLight sky = hemispheres[i];
                    if ((asuint(sky.upper.w) & channels) != 0)
                        sum += w.x*sky.upper.rgb + w.y*sky.lower.rgb;
                }
                return sum;
            }
            float3 cubeDirection(float3 d) {
                d.xz = d.xz*cubeParams.x + float2(-d.z,d.x)*cubeParams.y;
                return d;
            }
            float3 gameReflection(float3 d, float r) {
                float4 rgbm = gameEnvironment.SampleLevel(filtered,cubeDirection(d),saturate(r)*5);
                return probeTint(rgbm.rgb * (6*rgbm.a*cubeParams.z),d);
            }
            float3 irradiance(float3 n) {
                if (!cubeParams.w) return radiance(environment,n,-2);
                if (cubeParams.w == 2) return gameReflection(n,1);
                float4 d = float4(cubeDirection(n),1);
                float4 q = d.yyzx * d.xzzz;
                float3 l = float3(dot(shR,d),dot(shG,d),dot(shB,d))
                         + float3(dot(shR2,q),dot(shG2,q),dot(shB2,q)) + shFinal.rgb*(d.x*d.x-d.y*d.y);
                return probeTint(max(0,l)*cubeParams.z,n);
            }
            float3 probe(Texture2D atlas, float3 dir, float r, bool sky = false) {
                if (!sky && cubeParams.w) return gameReflection(dir,r);
                float mip = r >= .8 ? 3-5*r : r >= .4 ? 5-7.5*r :
                            r >= .21 ? 2+(.4-r)/.095 : min(8,-2*log2(max(.001,1.16*r)));
                float level = floor(mip);
                float3 reflected = lerp(radiance(atlas,dir,level),radiance(atlas,dir,min(8,level+1)),frac(mip));
                if (lightCount.z && !any(sunColour.rgb))
                    reflected = max(reflected, zoneAmbient.rgb*3.14159*(.725+.275*dir.y));
                return reflected;
            }
            float3 decode(float2 oct) {
                float2 xy = oct * 2 - 1;
                float3 n = float3(xy, 1 - abs(xy.x) - abs(xy.y));
                n.xy -= sign(xy)*saturate(-n.z);
                return normalize(n);
            }
            float3 envSpecular(float3 f0, float r, float nv, bool game = false) {
                float4 c = r*float4(-1,-.0275,-.572,.022)+float4(1,.0425,1.04,-.04);
                float a = min(c.x*c.x,exp2(-9.28*nv))*c.x+c.y;
                float2 ab = float2(-1.04,1.04)*a+c.zw;
                float3 singleBounce = saturate(f0*ab.x+ab.y*saturate(50*f0.g));
                if (game) return singleBounce;
                float lost = saturate(1-ab.x-ab.y);
                float3 average = f0+(1-f0)/21;
                return saturate(singleBounce / max(.001,1-lost*average));
            }
            float filteredRoughness(float r, float3 n) {
                float3 dx = ddx(n), dy = ddy(n);
                return sqrt(saturate(r*r+min(.08,.125*(dot(dx,dx)+dot(dy,dy)))));
            }
            float3 direct(float3 base, float rough, float metal, float3 n, float3 v, float3 light, float specular = .5) {
                float3 l = normalize(light);
                float3 h = normalize(v+l);
                float nh = saturate(dot(n,h)), nl = saturate(dot(n,l)), nv = saturate(dot(n,v));
                float a = max(.005,rough*rough), a2=a*a;
                float x = nh*nh*(a2-1)+1;
                float d = a2/max(1e-6,x*x);
                float k = (rough+1)*(rough+1)/8;
                float vis = 1/(4*lerp(nv,1,k)*lerp(nl,1,k));
                float3 f = lerp(.08*specular,base,metal);
                f += (1-f)*pow(1-saturate(dot(h,v)),5);
                return ((1-metal)*base*(1-f)+d*vis*f)*nl/3.14159;
            }
            // The client's directional, point and spot programs share the model-0 RealPBR lobe.
            // Apply falloff outside it and convert to the viewer's light units once.
            float3 realDirect(float3 base, float rough, float metal, float specular,
                              float3 n, float3 v, float3 l, float thickness, float weight) {
                float nl = saturate(dot(n, l));
                float nv = min(1, abs(dot(n, v)) + 1e-5);
                float3 halfVector = v + l;
                float3 h = halfVector * rsqrt(max(1e-12, dot(halfVector, halfVector)));
                float nh = saturate(dot(n, h));
                float a = rough * rough;
                float d = 1 + nh * (nh * (a * a) - nh);
                float distribution = a * a / max(1e-16, 3.14159265 * d * d);
                float visibility = .5 / max(1e-10, nv * lerp(nl, 1, a) + nl * lerp(nv, 1, a));
                float3 f0 = lerp(.08 * specular, base, metal);
                float edge = 1 - saturate(dot(v, h));
                float f = edge * edge * edge * edge * edge;
                float3 F = (1 - f) * f0 + f * saturate(50 * f0.g) * (max(1 - rough, f0) - f0);
                float limit = 3 / (dot(F, float3(.30, .59, .11)) + .0001);
                float3 spec = F * min(distribution * visibility, limit);
                float3 diffuse = base * (1 - metal) * (1 - F);
                float back = saturate(dot(v, -normalize(l + .35 * n)));
                float transmission = min(1, back * back * back + .1);
                return weight * ((diffuse + 3.14159265 * spec) * nl + base * (1 - metal) * thickness * transmission);
            }
            float3 multiBounce(float ao, float3 colour) {
                float3 a = 2.0404 * colour - .3324;
                float3 b = -4.7951 * colour + .6417;
                float3 c = 2.7552 * colour + .6903;
                return max(ao, ((a * ao + b) * ao + c) * ao);
            }
            // Negative tags distinguish authored RealPBR data (-2) from ordinary surfaces (-1).
            // A successful light shader writes its own non-negative alpha, including zero on opaque skin.
            float4 RealPbrTag() : SV_Target { return float4(0,0,0,-2); }
            // A zero lighting weight is valid. Only a negative value selects the legacy lobe.
            float3 localResponse(float3 base, float r, float metal, float3 n, float3 v, float3 l,
                                 float specular, float thickness, float weight) {
                if (weight >= 0)
                    return realDirect(base,r,metal,specular,n,v,l,thickness,weight) / 3.14159265;
                return direct(base,r,metal,n,v,l,specular);
            }
            float3 particleLighting(float3 pos, float3 base, float r, float metal, float3 n, float3 v,
                                    float specular = .5, float thickness = 0, float weight = -1) {
                float3 sum = 0;
                for (int j=0; j<(int)viewport.z; j++) {
                    float4 light = lights[j*2];
                    float3 dir = light.xyz-pos;
                    float d2 = dot(dir,dir);
                    if (d2 < 1e-8 || d2 >= light.w*light.w) continue;
                    if (dot(n,dir) <= 0 && (weight < 0 || thickness <= 0)) continue;
                    float attenuation = 1-d2/(light.w*light.w);
                    float4 colour = lights[j*2+1];
                    float falloff = colour.w == 2 ? attenuation * attenuation : pow(attenuation, max(.001, colour.w));
                    sum += colour.rgb * falloff * localResponse(base,r,metal,n,v,dir*rsqrt(d2),specular,thickness,weight);
                }
                return sum;
            }
            float3 mapLighting(float3 pos, float3 base, float r, float metal, float3 n, float3 v, uint channels, float specular = .5, float thickness = 0, float weight = -1) {
                float3 sum = 0;
                [loop] for (int i=0; i<(int)lightCount.x; i++) {
                    MapLight lamp = lamps[i];
                    if ((asuint(lamp.cone.z) & channels) == 0) continue;
                    float3 l = -lamp.axis.xyz;
                    float intensity = 1;
                    if (lamp.position.w > 0) {
                        float3 delta = lamp.position.xyz-pos;
                        float d2 = dot(delta,delta);
                        float range = 1-d2*lamp.position.w;
                        if (range<=0 || d2<1e-8) continue;
                        l = delta*rsqrt(d2);
                        intensity = pow(range,lamp.colour.w);
                        if (lamp.cone.y > 0) {
                            float spot = saturate((dot(l,-lamp.axis.xyz)-lamp.cone.x)*lamp.cone.y);
                            intensity *= spot*spot;
                        }
                    }
                    if (intensity > 0 && (dot(n,l) > 0 || (weight >= 0 && thickness > 0)))
                        sum += localResponse(base,r,metal,n,v,l,specular,thickness,weight)*lamp.colour.rgb*intensity;
                }
                return sum;
            }
            float3 fogged(float3 lit, float3 world) {
                float3 delta = world-eye.xyz;
                float dist = max(.0001,length(delta));
                // In Boss Attacks the orbit camera can pull well behind the player
                // camera. Integrate fog from the corresponding point on this ray.
                float travel = max(0,dist-sceneClock.y-zoneFog.z);
                if (travel <= 0 || zoneFog.x <= 0) return lit;
                // Integrate exponential height along the full ray. The
                // start distance shortens optical length only. The level
                // values use a thousand UE units, ten viewer metres.
                float slope = max(0,zoneFog.y)*.1;
                float fogEye = eye.y + delta.y*(sceneClock.y/dist);
                float start = clamp((zoneFogColour.w-fogEye)*slope,-60,32);
                float end = clamp((zoneFogColour.w-world.y)*slope,-60,32);
                float depthScale = abs(end-start)<.001 ? exp2(start)*.69314718 :
                    (exp2(end)-exp2(start))/(end-start);
                float amount = min(1-exp2(-zoneFog.x*.1*travel*depthScale),zoneFog.w);
                return lerp(lit,fogColour(delta/dist),saturate(amount));
            }
            float contactVisibility(float2 uv, float distance) {
                uint w,h;
                occlusion.GetDimensions(w,h);
                float2 texel = uv*float2(w,h)-.5;
                int2 center = int2(round(texel));
                float2 total = 0;
                // A depth-aware tent avoids leaking occlusion over a silhouette.
                [unroll] for (int y=-1;y<=1;y++) [unroll] for (int x=-1;x<=1;x++) {
                    int2 pixel = center+int2(x,y);
                    float2 d = max(0,1.5-abs(texel-pixel));
                    float2 tap = occlusion.Load(int3(pixel,0));
                    float weight = d.x*d.y*saturate(1-abs(distance-tap.y)/max(.65,distance*.018));
                    total += float2(tap.x,1)*weight;
                }
                return total.y > .001 ? saturate(total.x/total.y) : 1;
            }
            float4 shadeMaterial(float4 p, out float z, bool opaque) {
                int3 at = int3(p.xy,0);
                float2 ndc = p.xy * viewport.xy * float2(2,-2) + float2(-1,1);
                z = depth.Load(at).x;
                float4 wp = mul(float4(ndc,z,1),inverseVP);
                float3 pos = bakeTile.z > 0 ? bakedPosition.Load(at).xyz : wp.xyz / wp.w;
                float3 v = normalize(eye.xyz-pos);
                if (z >= 1) {
                    if (eye.w < 0) return 0;
                    float3 c = bg.rgb;
                    if (zoneAmbient.w > 0 && sun.w == 1) {
                        float3 horizon = probe(environment,-v,.18);
                        float height = saturate(-v.y);
                        float3 skyLight = lerp(fogColour(-v),zoneAmbient.rgb*3.14159,sqrt(height));
                        float scatter = pow(saturate(dot(-v,sun.xyz)),16);
                        float3 sky = zoneAmbient.w == 1 && any(horizon) ? horizon : skyLight;
                        return float4(fogged(sky+sunColour.rgb*scatter*.025,eye.xyz-v*800),1);
                    }
                    if (sun.w == 1) c = probe(environment,-v,sunColour.w);
                    if (sun.w == 2) c = probe(backdrop,-v,sunColour.w,true);
                    float dist = (eye.y-bg.w)/v.y;
                    if (dist>0 && zoneAmbient.w == 0) {
                        pos = eye.xyz - v*dist;
                        float4 clip = mul(float4(pos,1),viewProjection);
                        if (clip.z > 0 && clip.z < clip.w) z = clip.z/clip.w;
                    }
                    return float4(c,1);
                }
                float4 m = surface.Load(at);
                if (eye.w > 1) {
                    int channel = int(eye.w)-2;
                    float4 output = channel < 4 ? emission.Load(at) : channel < 8 ? m : channel < 12 ? albedo.Load(at) : materialData.Load(at);
                    return float4(saturate(output[channel % 4]).xxx,1);
                }
                float3 n = decode(m.xy).xzy;
                float4 colour = albedo.Load(at);
                float3 base = max(0, colour.rgb);
                float4 data = materialData.Load(at);
                float4 key = character.x > 0 ? characterLight.Load(at) : float4(0,0,0,-1);
                uint packed = (uint)round(saturate(data.w)*255);
                bool pbr = key.a < -1.5 && (packed >> 5) == 0;
                // Some maps omit actor lighting channels. Keep the existing character mask in that case.
                uint channels = pbr && (packed & 31) != 0 ? packed & 31 : 6u;
                float specular = pbr ? saturate(colour.a) : .5;
                float antialiased = filteredRoughness(clamp(m.z,.04,1),n);
                float r = pbr ? saturate(m.z) : antialiased, metal = saturate(m.w);
                float3 lit = base;
                if (viewport.w != 2) {
                    float3 ambient = irradiance(n);
                    float shadow = (zoneAmbient.w > 0 || character.y > 0) && any(sunColour.rgb) ? visibility(pos,n) : 1;
                    if (zoneAmbient.w > 0) {
                        float2 settings = lerp(platform.zw,float2(sunColour.w,bg.w),shadow);
                        float3 sky = zoneAmbient.rgb*3.14159 + sunColour.rgb*.12 + arenaBounce.rgb*arenaBounce.w;
                        float3 skyLight = skyIrradiance(n,channels);
                        float3 indirect = ambient+sky*(.725+.275*n.y)+skyLight;
                        float3 fallback = max(0,lerp(sky*.725,indirect,settings.y));
                        if (skyCount.z > 0) {
                            float4 baked = actorIndirect(pos,n,settings.y);
                            float3 local = baked.rgb + skyLight + (cubeParams.w ? ambient : 0);
                            fallback = lerp(fallback,local,baked.a);
                        }
                        ambient = fallback*settings.x;
                    }
                    if (viewport.w != 3) ambient += lerp(float3(.051,.051,.065),1,.5+.5*n.y)*1.2/3.14159;
                    float3 reflected = pbr ? reflect(-v,n) : normalize(lerp(reflect(-v,n), n, r*r));
                    float3 f0 = lerp(.08*specular,base,metal);
                    float nv = saturate(dot(n,v));
                    // Filter unresolved normal variation only in the reflection lobe. The direct
                    // game light and the exported surface retain the material's actual roughness.
                    float reflectionRoughness = pbr ? max(r,antialiased) : r;
                    float3 fresnel = envSpecular(f0,reflectionRoughness,nv,pbr && cubeParams.w != 0);
                    float3 diffuse = base*(1-metal);
                    float3 reflection = probe(environment,reflected,reflectionRoughness)*fresnel;
                    if (pbr) {
                        float ao = saturate(data.y);
                        float specAo = saturate(pow(max(.00001,nv+ao),r*r)+ao-1);
                        ambient *= multiBounce(ao,base);
                        reflection *= multiBounce(specAo,dot(f0,float3(.30,.59,.11)));
                    }
                    // Only modulate indirect light. Direct lights, emissive, layers
                    // and baked material channels must stay independent of the screen.
                    if (opaque && character.z > 0) {
                        float contact = character.z > 1.5 ? saturate(occlusion.Load(at).x)
                            : contactVisibility(p.xy*viewport.xy,100/max(1e-6,wp.w));
                        // The client's AO lighting pass compensates for colour
                        // bleeding using the same multi-bounce curve as RealPBR.
                        ambient *= multiBounce(contact,saturate(base));
                        reflection *= lerp(1,multiBounce(contact,saturate(f0)),reflectionRoughness);
                    }
                    float weight = pbr ? data.z : -1;
                    lit = diffuse*(1-fresnel)*ambient + reflection + particleLighting(pos,base,r,metal,n,v,specular,data.x,weight);
                    float3 l = viewport.w == 1 ? v : primaryDirection(pos);
                    float3 primary = viewport.w == 1 ? float3(2.6,2.6,2.6) : sunColour.rgb*(shadow*primaryFalloff(pos));
                    if ((pbr && (channels & 6u) == 0) || (zoneAmbient.w > 0 && (asuint(skyCount.y) & channels) == 0))
                        primary = 0;
                    if (key.a >= 0) lit += key.rgb * primary / 3.14159265;
                    else if (pbr) lit += realDirect(base,r,metal,specular,n,v,l,data.x,data.z) * primary / 3.14159265;
                    else lit += direct(base,r,metal,n,v,l)*primary;
                    if (zoneAmbient.w > 0 || character.w > 0)
                        lit += mapLighting(pos,base,r,metal,n,v,channels,specular,data.x,weight);
                    if (viewport.w == 0 && character.w == 0) {
                        float3 fill = normalize(float3(-4,1,2)), rim = normalize(float3(0,3,-4));
                        float3 tint = float3(.59,.65,.8);
                        if (pbr) {
                            lit += realDirect(base,r,metal,specular,n,v,fill,data.x,data.z)*tint/3.14159265;
                            lit += realDirect(base,r,metal,specular,n,v,rim,data.x,data.z)/3.14159265;
                        } else {
                            lit += direct(base,r,metal,n,v,fill,specular)*tint;
                            lit += direct(base,r,metal,n,v,rim,specular);
                        }
                    }
                }
                float3 glow = max(0,emission.Load(at).rgb);
                if (cue.a > 0) {
                    float rim = 1 - saturate(abs(dot(n,v)));
                    float edge = max(max(depth.Load(at, int2(-1,0)).x, depth.Load(at, int2(1,0)).x),
                                     max(depth.Load(at, int2(0,-1)).x, depth.Load(at, int2(0,1)).x)) >= 1 ? 1 : 0;
                    float highlight = max(edge,rim*rim);
                    glow += lerp(cue.rgb,1,.24*highlight) * cue.a * (.42 + 3.5*highlight);
                }
                if (zoneAmbient.w > 0) return float4(fogged(lit+glow,pos),1);
                return float4(lit+glow,1);
            }
            float4 Shade(float4 p : SV_Position, out float z : SV_Depth) : SV_Target {
                return shadeMaterial(p,z,true);
            }
            // Hair cards may overlap within the same material section. Peel
            // in hardware depth, before the client resolves each card's opacity.
            void PeelDepth(float4 p : SV_Position) {
                if (p.z <= emission.Load(int3(p.xy,0)).x) discard;
            }
            float4 ShadeLayer(float4 p : SV_Position, out float z : SV_Depth) : SV_Target {
                float opacity = saturate(abs(emission.Load(int3(p.xy,0)).w));
                clip(depth.Load(int3(p.xy,0)).x < 1 ? 1 : -1);
                return float4(shadeMaterial(p,z,false).rgb,opacity);
            }
            """;

        private readonly List<IDisposable> _sceneResources = [], _geometry = [], _sceneTargets = [];
        private readonly Dictionary<string, ID3D11VertexShader> _skinShaders = [];
        private readonly Dictionary<(int Slot, int Mode), Surface> _materials = [];
        private int _flags;
        private float _materialTime;
        private bool LegacyMaterials => (_flags & NativeLighting.Legacy) != 0;
        private ID3D11RenderTargetView? _lightTarget;
        private ID3D11ShaderResourceView? _lightInput;
        private ID3D11PixelShader? _realPbrTag;
        private ID3D11DepthStencilState? _lightDepth;
        private sealed record DirectionalPass(ID3D11VertexShader Vertex, ID3D11PixelShader Pixel,
            IReadOnlyDictionary<uint, uint[]> Slots, CharacterLightPlan Plan)
        {
            public readonly UniformExpression[] Animated = Plan.Animations.Select(a => a.ToExpression()).ToArray();
        }
        private ID3D11Buffer? _gameProjection;
        private ID3D11Buffer? _sceneLighting;
        private ID3D11DepthStencilState? _onTop;
        private ModelViewerMaterial[]? _slots;
        private ID3D11Buffer[] _streams = [];
        private Section[] _sections = [];
        private ID3D11VertexShader? _quad, _overlay;
        private ID3D11PixelShader? _paint, _shade, _layer;
        private sealed record LayerSurface(ID3D11DepthStencilView Depth, ID3D11ShaderResourceView Input);
        private readonly List<LayerSurface> _layerSurfaces = [];
        private ID3D11PixelShader? _peelDepth;
        private ID3D11InputLayout? _layout, _flatLayout;
        private ID3D11RenderTargetView? _sceneView;
        private ID3D11RenderTargetView[] _gbuffer = [];
        private ID3D11ShaderResourceView[] _inputs = [];
        private ID3D11ShaderResourceView? _environment, _sky;
        private ID3D11SamplerState? _filtered;
        private ID3D11BlendState? _alpha, _noEmission;
        private ID3D11DepthStencilState? _always;
        private sealed record Section(int Stream, int Slot, ID3D11Buffer Indices, uint Count, float[] Samples);
        private sealed record Surface(ModelViewerMaterial? Info, ID3D11VertexShader Vertex, ID3D11PixelShader Pixel,
            IReadOnlyDictionary<uint, uint[]> Slots, bool Transparent, int PassFlag, Preview? Preview = null)
        {
            public bool Deferred => Preview != null || Info?.GameShader?.AlbedoOutput == 3;
            public DirectionalPass? Directional { get; init; }
            public bool RealPbr { get; init; }
            public bool DepthOnlyShadow { get; init; }
            public float[]? PassConstants { get; set; }
            public uint? GlossSlot { get; init; }
            public Vector4[]? Hair { get; init; }
            public bool EyeReflection { get; init; }
        }
        private T Keep<T>(T resource) where T : IDisposable
        {
            _sceneResources.Add(resource);
            return resource;
        }

        private void ReleaseSceneTargets()
        {
            _floorTarget = null;
            _floorDepth = null;
            _arenaTargets = null;
            _groundFxView = null;
            _groundFxInput = null;
            foreach (var resource in _sceneTargets) resource.Dispose();
            _sceneTargets.Clear();
            _layerSurfaces.Clear();
            _lightTarget = null;
            _lightInput = null;
            _distanceTarget = _occlusionTarget = _coarseTarget = null;
            _distanceInput = _occlusionInput = _coarseInput = null;
            _sceneView = null;
        }

        private void PrepareMaterials()
        {
            if (source == null) throw new InvalidDataException("Missing model.");
            if (_slots == null)
            {
                using var json = JsonDocument.Parse(source.Json);
                _slots = json.RootElement.GetProperty("materials").Deserialize<ModelViewerMaterial[]>(ModelViewerSceneService.JsonOptions)!;
                byte[] Compile(string entry, string type = "ps_5_0") =>
                    NativeShaders.Compile(SceneShader, entry, type);
                _quad = Keep(device.CreateVertexShader(Compile("Quad", "vs_5_0")));
                _filtered = Keep(device.CreateSamplerState(SamplerDescription.LinearClamp));
                var flat = Compile("Overlay", "vs_5_0");
                _overlay = Keep(device.CreateVertexShader(flat));
                _flatLayout = Keep(device.CreateInputLayout([
                    new("POSITION", 0, Format.R32G32B32_Float, 0, 0),
                    new("COLOR", 0, Format.R32G32B32A32_Float, 12, 0)], flat));
                _paint = Keep(device.CreatePixelShader(Compile("Paint")));
                _shade = Keep(device.CreatePixelShader(Compile("Shade")));
                _layer = Keep(device.CreatePixelShader(Compile("ShadeLayer")));
                _alpha = Keep(device.CreateBlendState(BlendDescription.NonPremultiplied));
                // Suppress the base pass's own lighting without discarding opacity or leaving glow from a previous surface.
                var noEmission = BlendDescription.Opaque;
                noEmission.IndependentBlendEnable = true;
                var zeroRgb = new BlendDescription(Blend.Zero, Blend.Zero, Blend.One, Blend.Zero);
                noEmission.RenderTarget[0] = zeroRgb.RenderTarget[0];
                _noEmission = Keep(device.CreateBlendState(noEmission));
                var always = DepthStencilDescription.Default;
                always.DepthFunc = ComparisonFunction.Always;
                _always = Keep(device.CreateDepthStencilState(always));
            }
        }

        private void PrepareScene()
        {
            PrepareMaterials();
            if (_sceneView != null) return;
            var outputs = new ID3D11RenderTargetView[6];
            var inputs = new ID3D11ShaderResourceView[4];
            for (var i = 0; i < inputs.Length; i++)
            {
                using var tex = device.CreateTexture2D(Hdr, _width, _height, mipLevels: 1,
                    bindFlags: BindFlags.ShaderResource | BindFlags.RenderTarget);
                var slot = i == 0 ? 0 : i == 3 ? 5 : i + 1;
                _sceneTargets.Add(outputs[slot] = device.CreateRenderTargetView(tex));
                _sceneTargets.Add(inputs[i] = device.CreateShaderResourceView(tex));
            }
            _gbuffer = outputs;
            _inputs = inputs;
            _sceneTargets.Add(_sceneView = device.CreateRenderTargetView(_colour!));
            if (arena is { FullMap: false })
            {
                using var floor = device.CreateTexture2D(Format.R32_Float, _width, _height, mipLevels: 1,
                    bindFlags: BindFlags.RenderTarget | BindFlags.ShaderResource);
                _sceneTargets.Add(_floorTarget = device.CreateRenderTargetView(floor));
                _sceneTargets.Add(_floorDepth = device.CreateShaderResourceView(floor));
                _arenaTargets = [_sceneView, _floorTarget];
            }
            if (arena?.Map.Reflections != null)
                _arenaTargets = [_sceneView, _floorTarget!, _gbuffer[0], _gbuffer[2], _gbuffer[3]];
        }

        private LayerSurface CreateLayerSurface()
        {
            using var texture = device.CreateTexture2D(Format.R32_Typeless, _width, _height, mipLevels: 1,
                bindFlags: BindFlags.DepthStencil | BindFlags.ShaderResource);
            var depth = device.CreateDepthStencilView(texture,
                new DepthStencilViewDescription(DepthStencilViewDimension.Texture2D, Format.D32_Float));
            _sceneTargets.Add(depth);
            var input = device.CreateShaderResourceView(texture,
                new ShaderResourceViewDescription(ShaderResourceViewDimension.Texture2D, Format.R32_Float, 0, 1));
            _sceneTargets.Add(input);
            return new(depth, input);
        }

        private Surface Resolve(int slot)
        {
            var shading = _flags & 7;
            var modeKey = _flags & (7 | NativeLighting.Legacy);
            if (_materials.TryGetValue((slot, modeKey), out var cached)) return cached;
            var info = _slots!.ElementAtOrDefault(slot);
            if (shading != 0 || info?.GameShader is not { } plan || index?.ReadShader(plan.ShaderId) is not { } bytes ||
                DxbcStageSignature.Read(bytes, false) is not { } inputs)
                return _materials[(slot, modeKey)] = PreviewSurface(info, slot, shading);
            var vertex = SkinVertex(inputs, info.Name, false, LegacyMaterials ? null : plan.SkinLayout);
            var assembly = DxbcDisassembler.Disassemble(bytes);
            var flag = LegacyMaterials || !plan.MaterialMap.Contains("AutoSorting", StringComparison.OrdinalIgnoreCase)
                ? -1 : plan.SortingSlot ?? CharacterShaderLayout.SortingSlot(assembly) ?? -1;
            var mode = info.BlendMode.ToLowerInvariant();
            var forward = mode is "blend_additive" or "blend_alphacomposite" or "blend_modulate" or "blend_modulateandadd";
            var transparent = mode.Contains("translucent", StringComparison.Ordinal) || forward;
            var slots = DxbcGlslTranslator.SamplerSlots(assembly);
            // Older cached plans omit the engine LUT. A zero read poisons even the independent emissive term.
            if (DxbcGlslTranslator.EnvironmentBrdfSlot(assembly) is int brdf && !plan.Samplers.ContainsKey($"ark_gt{brdf}") &&
                plan.Defaults?.ContainsKey(brdf) != true)
            {
                var defaults = plan.Defaults?.ToDictionary() ?? [];
                defaults[brdf] = TextureDefault.NeutralBrdf;
                info = info with { GameShader = plan with { Defaults = defaults } };
            }
            var directional = LegacyMaterials ? null : ResolveDirectional(info);
            return _materials[(slot, modeKey)] = new(info, vertex, Keep(device.CreatePixelShader(bytes)),
                slots, transparent, flag)
            {
                GlossSlot = GlossSlot(info, slots.Keys),
                EyeReflection = !LegacyMaterials && HasEyeReflection(info),
                Hair = directional == null ? HairLighting(info) : null,
                Directional = directional,
                // An opaque pixel program without coverage or depth changes cannot affect a shadow map.
                DepthOnlyShadow = !transparent && !info.Masked &&
                    !assembly.Contains("discard", StringComparison.OrdinalIgnoreCase) &&
                    !assembly.Contains("oDepth", StringComparison.OrdinalIgnoreCase) &&
                    !assembly.Contains("oMask", StringComparison.OrdinalIgnoreCase),
                RealPbr = !LegacyMaterials && plan.RealPbr
            };
        }

        private ID3D11VertexShader SkinVertex(DxbcStageParameter[] inputs, string name, bool directional, SkinShaderLayout? layout)
        {
            var key = $"{directional}:{layout?.UvSets}:{layout?.TangentUp}:{layout?.ClipPosition}:" +
                string.Join(",", inputs.Select(p => $"{p.Name}{p.Index}:{p.Register}:{p.Mask}"));
            if (!_skinShaders.TryGetValue(key, out var vertex))
            {
                var vs = SkinVertexSource(inputs, directional, layout);
                var code = Compiler.Compile(vs, "VS", "NativeSkin", "vs_5_0", ShaderFlags.OptimizationLevel0).ToArray();
                if (DxbcStageSignature.Read(code, true) is not { } signature || !DxbcStageSignature.Covers(signature, inputs))
                    throw new InvalidDataException($"Unsupported vertex signature for {name}.");
                _skinShaders[key] = vertex = Keep(device.CreateVertexShader(code));
                EnsureLayout(code);
            }
            return vertex;
        }

        private static string SkinVertexSource(DxbcStageParameter[] inputs, bool directional, SkinShaderLayout? layout)
        {
            string Uv(string field, int first) => layout == null ? field
                : layout.UvSets <= first ? "float4(0,0,0,0)"
                : layout.UvSets == first + 1 ? $"float4({field}.xy,0,0)" : $"{field}.xywz";
            var fields = new List<string>();
            var assign = new List<string>();
            foreach (var p in inputs)
            {
                if (p.Name.StartsWith("SV_", StringComparison.Ordinal)) continue;
                var semantic = p.Name + p.Index;
                var value = semantic switch
                {
                    // Unreal X/Z are viewer X/Y. The Y/Z swap reverses the determinant.
                    "TEXCOORD10" when layout != null => "float4(t.x,b.x,n.x,0)",
                    "TEXCOORD11" when layout != null => "float4(t.y,b.y,n.y,-i.t.w)",
                    "TEXCOORD10" => "float4(t.xzy,0)",
                    "TEXCOORD11" => "float4(n.xzy,-i.t.w)",
                    "TEXCOORD0" => Uv("i.uv", 0),
                    "TEXCOORD1" => Uv("i.uv2", 2),
                    "TEXCOORD4" when directional => "float4(dot(l,t),dot(l,b),dot(l,n),1)",
                    "TEXCOORD5" when directional && layout != null => "float4(0,0,0,0)",
                    "TEXCOORD5" when directional => "float4(0,0,0,1)",
                    "TEXCOORD7" when directional && layout?.ClipPosition == true => "clip",
                    "TEXCOORD7" when directional => "float4(w.xzy*100,1)",
                    "TEXCOORD4" => "float4(0,0,0,1)",
                    "TEXCOORD5" when layout?.ClipPosition == true => "clip",
                    "TEXCOORD5" => "float4(w.xzy*100,1)",
                    "TEXCOORD6" when layout != null => "float4(dot(v,t),dot(v,b),dot(v,n),1)",
                    "TEXCOORD6" => "float4(dot(v,t),dot(v,b),dot(v,n),0)",
                    "TEXCOORD7" when layout?.TangentUp == true => "float4(t.y,b.y,n.y,0)",
                    "TEXCOORD7" => "float4(v.xzy,0)",
                    "COLOR0" => "i.colour",
                    "COLOR1" => "float4(0,0,0,0)",
                    _ => throw new InvalidDataException("Unsupported scene input " + semantic)
                };
                fields.Add($"float4 f{p.Register} : {semantic};");
                assign.Add($"o.f{p.Register} = {value};");
            }
            return SceneShader + "\nstruct Result { " + string.Join(" ", fields) + """
                 float4 pos : SV_Position; };
                Result VS(Vertex i) {
                    float4 w; float3 n,t;
                    skin(i,w,n,t);
                    float3 b = cross(n,t)*i.t.w;
                    float3 v = (eye.xyz-w.xyz)*100;
                    // Perspective W is a distance in UE centimetres. For orthographic
                    // projection W remains 1. A UV bake only changes raster position.
                    float4 clip = mul(w,viewProjection) * (any(viewProjection._14_24_34) ? 100 : 1);
                    float3 l = viewport.w == 1 ? normalize(v) : primaryDirection(w.xyz);
                    Result o;
                    o.pos = projectVertex(i,w);
                """ + string.Join(" ", assign) + " return o; }";
        }

        private DirectionalPass? ResolveDirectional(ModelViewerMaterial info)
        {
            if (info.GameShader?.Directional is not { } light || index?.ReadShader(light.ShaderId) is not { } bytes ||
                DxbcStageSignature.Read(bytes, false) is not { } inputs) return null;
            try
            {
                var slots = DxbcGlslTranslator.SamplerSlots(DxbcDisassembler.Disassemble(bytes));
                var vertex = SkinVertex(inputs, info.Name, true, light.SkinLayout);
                return new(vertex, Keep(device.CreatePixelShader(bytes)), slots, light);
            }
            catch (InvalidDataException)
            {
                // A new light input contract must not invalidate a supported base pass.
                return null;
            }
        }

        private void Upload(NativeSceneFrame scene)
        {
            foreach (var item in _geometry) item.Dispose();
            _geometry.Clear();
            ID3D11Buffer UploadBuffer<T>(T[] data, BindFlags flags) where T : unmanaged
            {
                var buffer = device.CreateBuffer<T>(data, flags);
                _geometry.Add(buffer);
                return buffer;
            }
            _streams = scene.Streams.Select(data => UploadBuffer(data, BindFlags.VertexBuffer)).ToArray();
            _sections = scene.Sections.Select(s =>
            {
                var count = Math.Min(32, s.Indices.Length);
                var samples = new float[count * 30];
                for (int i = 0; i < count; i++)
                    Array.Copy(scene.Streams[s.Stream], s.Indices[i * s.Indices.Length / count] * 30, samples, i * 30, 30);
                return new Section(s.Stream, s.Slot, UploadBuffer(s.Indices, BindFlags.IndexBuffer), (uint)s.Indices.Length, samples);
            }).ToArray();
        }

        private static float SectionDepth(Section section, NativePose pose, Matrix4x4 view)
        {
            Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
            return SampleSection(section, pose, view, ref min, ref max);
        }

        private static float SampleSection(Section section, NativePose pose, Matrix4x4 view, ref Vector3 min, ref Vector3 max)
        {
            var matrices = System.Runtime.InteropServices.MemoryMarshal.Cast<float, Matrix4x4>(pose.Transform);
            var bones = System.Runtime.InteropServices.MemoryMarshal.Cast<float, Matrix4x4>(pose.Bones);
            var transform = matrices[0] * view;
            var data = section.Samples;
            float z = 0;
            for (int i = 0; i < data.Length; i += 30)
            {
                var point = new Vector3(data[i], data[i + 1], data[i + 2]);
                if (!bones.IsEmpty)
                {
                    var bind = Vector3.Transform(point, matrices[1]);
                    point = Vector3.Zero;
                    for (int j = 0; j < 4; j++)
                    {
                        var bone = (int)data[i + 22 + j];
                        if ((uint)bone < bones.Length) point += Vector3.Transform(bind, bones[bone]) * data[i + 26 + j];
                    }
                }
                point = Vector3.Transform(point, transform);
                min = Vector3.Min(min, point);
                max = Vector3.Max(max, point);
                z += point.Z;
            }
            return data.Length == 0 ? 0 : z / (data.Length / 30);
        }

        private void PrepareTextures(NativeSceneFrame scene, CancellationToken token, Action? prepareArena = null)
        {
            _flags = scene.Lighting.Flags;
            PrepareMaterials();
            var pending = new HashSet<(string Path, bool Srgb)>();
            for (int i = 0; i < scene.Sections.Length; i++)
            {
                if (scene.Poses[i] == null) continue;
                var material = Resolve(scene.Sections[i].Slot);
                if (material.Preview != null) continue;
                var plan = material.Info!.GameShader!;
                Collect(material.Slots.Keys, plan.Samplers, plan.Sampling);
                if (material.Directional is { } directional)
                    Collect(directional.Slots.Keys, directional.Plan.Samplers, directional.Plan.Sampling);
            }
            void Collect(IEnumerable<uint> slots, IReadOnlyDictionary<string, string> samplers,
                IReadOnlyDictionary<string, TextureSamplingInfo>? sampling)
            {
                foreach (var slot in slots)
                {
                    var name = "ark_gt" + slot;
                    if (!samplers.TryGetValue(name, out var path)) continue;
                    var srgb = sampling?.GetValueOrDefault(name) is { } info && TexturePropertyProbe.SamplesSrgb(info);
                    var relative = Uri.UnescapeDataString(path);
                    if (!_textures.ContainsKey(("model:" + relative, srgb))) pending.Add((relative, srgb));
                }
            }
            if (pending.Count == 0)
            {
                prepareArena?.Invoke();
                return;
            }
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var ready = new BlockingCollection<((string Path, bool Srgb) Key, ImageData Image)>(6);
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
                CancellationToken = stop.Token
            };
            var decode = Task.Run(() =>
            {
                try
                {
                    Parallel.ForEach(pending, options, key =>
                    {
                        if (Decode(key.Path, true, 2048) is { } image)
                            ready.Add((("model:" + key.Path, key.Srgb), image), stop.Token);
                    });
                }
                finally { ready.CompleteAdding(); }
            });
            try
            {
                prepareArena?.Invoke();
                foreach (var (key, image) in ready.GetConsumingEnumerable(token))
                    UploadTexture(key, image);
            }
            finally
            {
                stop.Cancel();
                try { decode.GetAwaiter().GetResult(); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
            token.ThrowIfCancellationRequested();
        }

        private void UpdateMap(ref ID3D11ShaderResourceView? view, NativeProbe? probe)
        {
            if (probe == null) return;
            using var map = device.CreateTexture2D(Hdr, NativeLighting.Width, NativeLighting.Height, mipLevels: 1,
                bindFlags: BindFlags.ShaderResource | BindFlags.RenderTarget);
            FilterEnvironment(probe, map);
            var next = device.CreateShaderResourceView(map);
            view?.Dispose();
            view = next;
        }

        private void DrawSolidEmitters(NativeParticleFrame frame, ParticleEditorAssets assets,
            HashSet<NativeParticleGroup>? solids, CancellationToken token, ID3D11Buffer? camera = null)
        {
            foreach (var group in frame.Groups)
            {
                if (!group.Mesh || assets.Textures.GetValueOrDefault(group.Material)?.Shader is not { } material ||
                    !material.CanDrawSurface(group.Factory)) continue;
                token.ThrowIfCancellationRequested();
                // The surface normal must be in the same world space as the character, not particle view space.
                camera ??= Buffer(frame.ViewConstants(true), BindFlags.ConstantBuffer, 17);
                if (DrawGroup(group, frame, assets, Matrix4x4.CreateScale(100) * NativeParticleFrame.UnrealAxes, camera, camera) == null)
                    solids?.Add(group);
            }
        }

        private void DrawScene(NativeParticleFrame frame, NativeSceneFrame scene, ParticleEditorAssets assets,
            HashSet<NativeParticleGroup> solids, CancellationToken token)
        {
            PrepareScene();
            if (scene.Streams.Length > 0) Upload(scene);
            _flags = scene.Lighting.Flags;
            if (scene.Poses.Length != _sections.Length) throw new InvalidDataException("Missing model geometry.");
            if (scene.Streams.Length > 0) PrepareTextures(scene, token);
            var view = NativeParticleFrame.Matrix(frame.View);
            var projection = NativeParticleFrame.Matrix(frame.Projection);
            projection.M33 = (projection.M33 - 1) / 2;
            projection.M43 *= 0.5f;
            var vp = view * projection;
            if (!Matrix4x4.Invert(vp, out var inverse) || !Matrix4x4.Invert(view, out var cam))
                throw new InvalidDataException("Invalid native scene camera.");
            var light = scene.Lighting;
            _materialTime = frame.Time;
            UpdateEnvironment(light.Environment);
            UpdateMap(ref _sky, light.Sky);
            if (_environment == null && scene.Poses.Length > 0 || light.Background == 2 && _sky == null)
                throw new InvalidDataException("Missing native environment map.");
            var values = new Vector4[85];
            values[84].X = frame.Time;
            var matrices = System.Runtime.InteropServices.MemoryMarshal.Cast<Vector4, Matrix4x4>(values.AsSpan(0, 8));
            matrices[0] = vp;
            matrices[1] = inverse;
            values[8] = new(cam.Translation, frame.Output == NativeOutput.Transparent ? -1 : 1 + light.Channel);
            values[9] = new(scene.Background[0], scene.Background[1], scene.Background[2], scene.Ground - 0.005f);
            values[10] = new(1f / _width, 1f / _height, scene.Lights.Length / 8, light.Mode);
            scene.Lights.CopyTo(System.Runtime.InteropServices.MemoryMarshal.Cast<Vector4, float>(values.AsSpan(11)));
            values[75] = new(light.Sun[0], light.Sun[1], light.Sun[2], light.Background);
            values[76] = new(light.Colour[0], light.Colour[1], light.Colour[2], light.Blur);
            if (scene.Overlays.FirstOrDefault(o => o.Kind == 3)?.Vertices is { Length: 4 } flash)
                values[81] = new Vector4(flash);
            if (arena != null)
            {
                if (arena.FullMap) UpdateMapView(arena, light.Map, token);
                PrepareArena(arena, values, token);
                if (!arena.FullMap) values[84].Y = Math.Max(0, scene.OrbitDistance - _arenaCameraDistance);
            }
            if ((_flags & 7) is 3 or 4) values[10].W = 2;
            _poseViews.Clear();
            _gameProjection = scene.Poses.Length == 0 ? null : Buffer(frame.ViewConstants(true), BindFlags.ConstantBuffer, 18);
            if (frame.Baking)
            {
                _bakeConstants = Buffer(values, BindFlags.ConstantBuffer, 20);
                return;
            }
            bool creator = light.Creator && arena == null && source?.Creator != null && !LegacyMaterials &&
                light.Mode == 0 && light.Channel == 0 && (_flags & 15) is 0 or 1;
            if (creator) PrepareCreatorLights(source!.Creator!, values);
            if (!LegacyMaterials && light.Mode != 2 && light.Channel == 0)
                for (int i = 0; i < _sections.Length; i++)
                    if (scene.Poses[i] != null && Resolve(_sections[i].Slot) is { RealPbr: true } or { Directional: not null })
                    {
                        values[83].X = 1;
                        break;
                    }
            _occlusionSettings = values[83].X > 0 && (_flags & 15) == 0 && light.Mode is 0 or 3
                ? PrepareOcclusion(projection, view, creator ? source?.Creator?.OcclusionPower : null) : null;
            if (_occlusionSettings != null) values[83].Z = _closeupOcclusion ? 2 : 1;
            DrawShadows(scene, values, frame, assets, token);
            var constants = _sceneLighting = Buffer(values, BindFlags.ConstantBuffer, 20);
            context.VSSetConstantBuffer(1, constants);
            context.RSSetViewport(0, 0, _width, _height);
            context.ClearDepthStencilView(_depthView!, DepthStencilClearFlags.Depth, 1, 0);
            foreach (var target in _gbuffer)
                if (target != null) context.ClearRenderTargetView(target, new Color4(0, 0, 0, 0));
            context.OMSetRenderTargets(_gbuffer, _depthView);
            context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            DrawSections(scene, SurfacePass.Opaque);
            DrawSolidEmitters(frame, assets, solids, token);
            context.VSSetConstantBuffer(1, constants);
            context.OMSetBlendState(null);
            if (values[83].X > 0) DrawCharacterLights(scene, _depthView!);
            ShadeScene(constants);
            if (arena != null) DrawArena(constants, vp);
            if (_floorDepth != null) DrawGroundWarnings(scene, constants);
            var layers = _layers;
            layers.Clear();
            _forwardLayers.Clear();
            for (int i = 0; i < _sections.Length; i++)
            {
                if (scene.Poses[i] is not { } pose || Resolve(_sections[i].Slot) is not { Transparent: true } material) continue;
                var list = material.Deferred ? layers : _forwardLayers;
                list.Add((SectionDepth(_sections[i], pose, view), i));
            }
            layers.Sort();
            _forwardLayers.Sort();
            int next = 0;
            void DrawForward(float until)
            {
                if (next >= _forwardLayers.Count || _forwardLayers[next].Depth > until) return;
                context.OMSetDepthStencilState(_depthState ??= device.CreateDepthStencilState(DepthStencilDescription.DepthRead));
                while (next < _forwardLayers.Count && _forwardLayers[next].Depth <= until)
                    DrawSections(scene, SurfacePass.Emissive, _forwardLayers[next++].Index);
            }
            foreach (var layer in layers)
            {
                DrawForward(layer.Depth);
                DrawTransparentSection(scene, layer.Index, constants, values[83].X > 0);
            }
            DrawForward(float.PositiveInfinity);
            context.OMSetDepthStencilState(_depthState ??= device.CreateDepthStencilState(DepthStencilDescription.DepthRead));
            DrawOverlays(scene);
            context.ClearState();
            context.CopyResource(_sampled!, _depth!);
        }

        private void DrawTransparentSection(NativeSceneFrame scene, int index, ID3D11Buffer constants, bool lighting)
        {
            var material = Resolve(_sections[index].Slot);
            int count = 1;
            if (lighting && source?.PlayerCloseup == true && material.Directional != null &&
                material.Info?.GameShader?.MaterialMap.ToLowerInvariant() is "pc_hair_trn" or "pc_hair_trn_autosorting")
            {
                // Bound the extra surfaces to 32 MiB at all supported resolutions.
                count += (int)Math.Min(3u, (8u * 1024 * 1024) / (_width * _height));
            }
            while (_layerSurfaces.Count < count) _layerSurfaces.Add(CreateLayerSurface());
            if (count > 1)
            {
                _peelDepth ??= Keep(device.CreatePixelShader(NativeShaders.Compile(SceneShader, "PeelDepth")));
                context.OMSetDepthStencilState(null);
                for (int i = 0; i < count; i++)
                {
                    var view = _layerSurfaces[i].Depth;
                    context.OMSetRenderTargets(System.Array.Empty<ID3D11RenderTargetView>(), view);
                    context.ClearDepthStencilView(view, DepthStencilClearFlags.Depth, 1, 0);
                    DrawSections(scene, SurfacePass.Peel, index, i == 0 ? null : _layerSurfaces[i-1].Input);
                }
                context.PSUnsetShaderResources(0, 1);
            }
            // Use exactly the same transform for peeling and material evaluation.
            // The original opaque depth still rejects layers behind the face.
            for (int i = count - 1; i >= 0; i--)
            {
                var layer = _layerSurfaces[i];
                context.OMSetRenderTargets(_gbuffer, layer.Depth);
                if (count == 1) context.ClearDepthStencilView(layer.Depth, DepthStencilClearFlags.Depth, 1, 0);
                context.OMSetDepthStencilState(count == 1 ? null : _lightDepth);
                context.OMSetBlendState(null);
                foreach (var target in _gbuffer)
                    if (target != null) context.ClearRenderTargetView(target, new Color4(0, 0, 0, 0));
                DrawSections(scene, SurfacePass.Layer, index);
                if (lighting) DrawCharacterLights(scene, layer.Depth, index);
                ShadeScene(constants, material.Info?.BlendMode ?? "blend_translucent", layer.Input);
            }
        }

        // Keep light output separate from scene colour, opacity and baked material data. Replay only
        // visible surfaces after depth is final, including the corresponding pass for a sorted layer.
        private void DrawCharacterLights(NativeSceneFrame scene, ID3D11DepthStencilView depth, int only = -1)
        {
            if (_lightTarget == null)
            {
                using var texture = device.CreateTexture2D(Hdr, _width, _height, mipLevels: 1,
                    bindFlags: BindFlags.ShaderResource | BindFlags.RenderTarget);
                _sceneTargets.Add(_lightTarget = device.CreateRenderTargetView(texture));
                _sceneTargets.Add(_lightInput = device.CreateShaderResourceView(texture));
                var equal = DepthStencilDescription.DepthRead;
                equal.DepthFunc = ComparisonFunction.Equal;
                _lightDepth ??= Keep(device.CreateDepthStencilState(equal));
                _realPbrTag ??= Keep(device.CreatePixelShader(NativeShaders.Compile(SceneShader, "RealPbrTag", "ps_5_0")));
            }
            context.ClearRenderTargetView(_lightTarget, new Color4(0, 0, 0, -1));
            context.OMSetRenderTargets(_lightTarget, depth);
            context.OMSetDepthStencilState(_lightDepth);
            context.OMSetBlendState(null);
            context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            DrawSections(scene, SurfacePass.Directional, only);
        }

        private void PrepareCreatorLights(CharacterCreatorLighting rig, Vector4[] values)
        {
            var key = rig.Lights[0];
            var position = Rgb(key.Position);
            values[75] = new(position.LengthSquared() > 1e-8f ? Vector3.Normalize(position) : Vector3.UnitY, 0);
            values[76] = new(LinearRgb(key.Colour) * key.Brightness, 0);
            values[82] = new(position, key.Falloff);
            values[83].W = 1 / (key.Radius * key.Radius);

            // The stage never changes during this renderer's lifetime. Keep its
            // other lights separate from the budget for animated particle lights.
            if (_mapLights != null) return;
            var data = new Vector4[MapLightVectors];
            int offset = 1;
            for (int i = 1; i < rig.Lights.Length; i++)
            {
                var light = rig.Lights[i];
                WriteLamp(data, ref offset, light, Rgb(light.Position));
            }
            data[0].X = rig.Lights.Length - 1;
            _mapLights = Keep(device.CreateBuffer<Vector4>(data, BindFlags.ConstantBuffer));
        }

        private void ShadeScene(ID3D11Buffer constants, string? mode = null, ID3D11ShaderResourceView? layerInput = null)
        {
            bool layer = mode != null;
            if (!layer)
            {
                context.CopyResource(_sampled!, _depth!);
                if (_occlusionSettings != null) DrawOcclusion();
            }
            BindShadows();
            if (_mapLights != null) context.PSSetConstantBuffer(3, _mapLights);
            context.OMSetRenderTargets(_sceneView!, _depthView);
            if (!layer && _occlusionSettings != null) context.PSSetShaderResource(14, _occlusionInput!);
            context.OMSetDepthStencilState(layer ? _depthState ??= device.CreateDepthStencilState(DepthStencilDescription.DepthRead) : _always);
            if (layer) context.OMSetBlendState(BlendFor(mode!));
            context.RSSetState(_raster ??= device.CreateRasterizerState(RasterizerDescription.CullNone));
            context.IASetInputLayout(null);
            context.VSSetShader(_quad);
            context.PSSetShader(layer ? _layer : _shade);
            context.PSSetConstantBuffer(1, constants);
            for (uint i = 0; i < 3; i++) context.PSSetShaderResource(i, _inputs[i]);
            context.PSSetShaderResource(3, layer ? layerInput! : _textures[(ParticleShaderPlanner.SceneDepth, false)]);
            BindEnvironment();
            if (_sky != null) context.PSSetShaderResource(5, _sky);
            context.PSSetShaderResource(6, _inputs[3]);
            if (_lightInput != null) context.PSSetShaderResource(7, _lightInput);
            if (_volumeIrradiance != null) context.PSSetShaderResource(26, _volumeIrradiance);
            context.PSSetSampler(0, _filtered!);
            context.Draw(3, 0);
            context.PSUnsetShaderResources(0, 27);
        }

        private void DrawOverlays(NativeSceneFrame scene)
        {
            context.IASetInputLayout(_flatLayout);
            context.VSSetShader(_overlay);
            context.RSSetState(_raster);
            foreach (var overlay in scene.Overlays)
            {
                if (overlay.Kind is 3 or NativeOverlay.Ground || overlay.Vertices.Length == 0) continue;
                context.PSSetShader(_paint);
                context.OMSetBlendState(_alpha);
                context.OMSetDepthStencilState(overlay.Kind == 4
                    ? _onTop ??= Keep(device.CreateDepthStencilState(DepthStencilDescription.None)) : _depthState);
                context.IASetPrimitiveTopology(overlay.Kind switch { 1 or 4 => PrimitiveTopology.LineList, 2 => PrimitiveTopology.LineStrip, _ => PrimitiveTopology.TriangleList });
                context.IASetVertexBuffer(0, Buffer(overlay.Vertices, BindFlags.VertexBuffer), 28);
                context.Draw((uint)overlay.Vertices.Length / 7, 0);
            }
        }

        private readonly Dictionary<ID3D11Buffer, ID3D11ShaderResourceView> _bones = [];
        private readonly Dictionary<float[], ID3D11ShaderResourceView> _poseViews = [];
        private readonly List<(float Depth, int Index)> _layers = [];
        private readonly List<(float Depth, int Index)> _forwardLayers = [];
        private static readonly float[] Identity = [1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1];
        private enum SurfacePass { Opaque, Layer, Emissive, Bake, Coverage, Directional, Shadow, Peel }

        private void DrawSections(NativeSceneFrame scene, SurfacePass pass, int only = -1, ID3D11ShaderResourceView? peelAfter = null)
        {
            var baking = pass is SurfacePass.Bake or SurfacePass.Coverage;
            int end = only < 0 ? scene.Poses.Length : only + 1;
            for (int i = Math.Max(0, only); i < end; i++)
            {
                if (scene.Poses[i] is not { } pose) continue;
                var section = _sections[i];
                var material = Resolve(section.Slot);
                bool lighting = pass == SurfacePass.Directional;
                if (lighting && !material.RealPbr && material.Directional == null) continue;
                var translucent = baking ? material.Transparent : lighting ? only >= 0 : pass is not (SurfacePass.Opaque or SurfacePass.Shadow);
                if (!baking && translucent != material.Transparent && (translucent || material.PassFlag < 0)) continue;
                if (!baking && translucent && material.Deferred != (pass is SurfacePass.Layer or SurfacePass.Peel || lighting)) continue;
                bool depthOnly = pass == SurfacePass.Peel || pass == SurfacePass.Shadow && material.DepthOnlyShadow;
                if (lighting || depthOnly || pass == SurfacePass.Coverage) context.OMSetBlendState(null);
                else if (pass == SurfacePass.Emissive) context.OMSetBlendState(BlendFor(material.Info!.BlendMode));
                else context.OMSetBlendState(material.Preview == null && !material.EyeReflection && material.Info?.GameShader is
                    { AlbedoOutput: 3, Unlit: false, EmitsSceneColour: false } ? _noEmission : null);
                context.VSSetConstantBuffer(0, Buffer(pose.Transform, BindFlags.ConstantBuffer, 21));
                var bones = pose.Bones.Length > 0 ? pose.Bones : Identity;
                if (!_poseViews.TryGetValue(bones, out var view))
                {
                    var joints = Buffer(bones, BindFlags.ShaderResource, (uint)_poseViews.Count);
                    if (!_bones.TryGetValue(joints, out view))
                        _bones[joints] = view = Keep(device.CreateShaderResourceView(joints,
                            new ShaderResourceViewDescription(ShaderResourceViewDimension.Buffer, Format.R32G32B32A32_Float,
                                0, joints.Description.ByteWidth / 16)));
                    _poseViews.Add(bones, view);
                }
                context.VSSetShaderResource(8, view);
                context.PSUnsetConstantBuffers(0, 14);
                context.PSUnsetShaderResources(0, 16);
                context.PSUnsetSamplers(0, 16);
                if (lighting)
                {
                    if (material.Directional is { } light) BindDirectional(light, pose);
                }
                else if (!depthOnly && pass != SurfacePass.Coverage)
                {
                    if (material.Preview is { } preview) BindPreview(preview);
                    else BindGame(material, pose, translucent);
                }
                var twoSided = baking || material.Info?.TwoSided == true || (_flags & 16) != 0 || (_flags & 7) >= 3;
                context.RSSetState(ModelRaster(twoSided));
                context.IASetInputLayout(_layout);
                context.IASetVertexBuffer(0, _streams[section.Stream], 120);
                context.IASetIndexBuffer(section.Indices, Format.R32_UInt, 0);
                context.VSSetShader(lighting ? material.Directional?.Vertex ?? material.Vertex :
                    pass == SurfacePass.Coverage ? _coverageVertex : material.Vertex);
                if (peelAfter != null) context.PSSetShaderResource(0, peelAfter);
                context.PSSetShader(peelAfter != null ? _peelDepth : depthOnly ? null : lighting ? material.Directional?.Pixel ?? _realPbrTag :
                    pass == SurfacePass.Coverage ? _coveragePixel : material.Pixel);
                context.DrawIndexed(section.Count, 0, 0);
                if (!lighting && !depthOnly && (baking || material.Directional == null) && pass is not (SurfacePass.Coverage or SurfacePass.Shadow) &&
                    (material.GlossSlot != null || (!baking && material.Hair != null)))
                    DrawGloss(material, section.Count, baking);
            }
        }

        private ID3D11BlendState? _glossWrite;
        private ID3D11BlendState? _hairWrite;
        private ID3D11PixelShader? _hairShader;
        private ID3D11DepthStencilState? _glossDepth;
        private ID3D11VertexShader? _glossVertex;
        private readonly Dictionary<(uint Texture, uint Sampler), ID3D11PixelShader> _glossShaders = [];

        private static Vector4[]? HairLighting(ModelViewerMaterial info)
        {
            if (info.GameShader is not { WritesSurface: true, Unlit: false, EmitsSceneColour: false } ||
                !info.RootMaterial.Contains("hair", StringComparison.OrdinalIgnoreCase) ||
                !info.Scalars.TryGetValue("specular_power", out var power) ||
                !info.Vectors.TryGetValue("rimlight_color", out var rim) || rim.Length < 3) return null;
            float gain = info.Scalars.GetValueOrDefault("var_base_hairspecularintensity_ui", 1);
            // For strands without a verified directional pass, tint the fallback
            // highlight with the dye to avoid flat grey ribbons.
            var dye = Vector3.One;
            if (info.Vectors.GetValueOrDefault("var_base_haircolor_base_ui") is [var red, var green, var blue, ..])
                dye = Vector3.SquareRoot(Vector3.Clamp(new(red, green, blue), Vector3.Zero, Vector3.One));
            return [new Vector4(rim[0], rim[1], rim[2], info.Scalars.GetValueOrDefault("rimlight_power", 2)),
                new Vector4(power, gain * info.Scalars.GetValueOrDefault("specular_intensity", 1),
                    info.Scalars.GetValueOrDefault("subspecular_power", power), gain * info.Scalars.GetValueOrDefault("subspecular_intensity")),
                new Vector4(dye, 0)];
        }

        private void DrawGloss(Surface material, uint count, bool baking)
        {
            if (_glossVertex == null)
            {
                var sourceCode = SceneShader + PreviewInput + PreviewVertex;
                _glossVertex = Keep(device.CreateVertexShader(Compiler.Compile(sourceCode, "PreviewVS", "NativeGloss",
                    "vs_5_0", ShaderFlags.OptimizationLevel0).ToArray()));
                var depth = DepthStencilDescription.DepthRead;
                depth.DepthFunc = ComparisonFunction.Equal;
                _glossDepth = Keep(device.CreateDepthStencilState(depth));
                var blend = BlendDescription.Opaque;
                blend.IndependentBlendEnable = true;
                for (int i = 0; i < 6; i++)
                    blend.RenderTarget[i].RenderTargetWriteMask = i == 2 ? ColorWriteEnable.Blue : ColorWriteEnable.None;
                _glossWrite = Keep(device.CreateBlendState(blend));
                blend.RenderTarget[2].RenderTargetWriteMask = ColorWriteEnable.None;
                blend.RenderTarget[0].RenderTargetWriteMask = ColorWriteEnable.Red | ColorWriteEnable.Green | ColorWriteEnable.Blue;
                _hairWrite = Keep(device.CreateBlendState(blend));
            }
            ID3D11PixelShader? shader;
            if (!baking && material.Hair is { } hair)
            {
                // Reconstruct the two strand highlights separately from the engine's unavailable lighting buffers.
                _hairShader ??= Keep(device.CreatePixelShader(NativeShaders.Compile(SceneShader + PreviewInput + """
                    cbuffer Hair : register(b2) { float4 rim, spec, dye; };
                    float4 Strands(Input i) : SV_Target {
                        float2 ndc = i.pos.xy * viewport.xy * float2(2,-2) + float2(-1,1);
                        float4 world = mul(float4(ndc,i.pos.z,1),inverseVP);
                        float3 v = normalize(eye.xyz-world.xyz/world.w);
                        float3 n = normalize(i.n);
                        float3 strand = normalize(cross(n,i.tangent.xyz))*i.tangent.w;
                        float3 l = viewport.w == 1 ? v : primaryDirection(world.xyz/world.w);
                        float3 halfDir = normalize(v+l);
                        float2 d = float2(dot(normalize(strand+.08*n),halfDir),dot(normalize(strand-.18*n),halfDir));
                        float2 lobes = pow(saturate(1-d*d),max(1,spec.xz)*.5);
                        float3 light = sunColour.rgb * primaryFalloff(world.xyz/world.w) *
                            saturate(dot(n,l)) * dot(lobes,spec.yw) * .12;
                        light += rim.rgb * pow(saturate(1-abs(dot(n,v))),max(.1,rim.a));
                        return float4(viewport.w == 2 || eye.w > 1 ? 0 : light*dye.rgb,0);
                    }
                    """, "Strands", "ps_5_0")));
                shader = _hairShader;
                context.PSSetConstantBuffer(1, _sceneLighting!);
                context.PSSetConstantBuffer(2, Buffer(hair, BindFlags.ConstantBuffer, 22));
            }
            else if (material.GlossSlot is not uint slot || material.Slots[slot] is not [var sampler, ..]) return;
            else if (!_glossShaders.TryGetValue((slot, sampler), out shader))
            {
                var code = PreviewInput + $$"""
                    Texture2D spec : register(t{{slot}});
                    SamplerState filterSpec : register(s{{sampler}});
                    float4 Gloss(Input i) : SV_Target2 {
                        return float4(0,0,1-spec.Sample(filterSpec,i.uv.xy).a,0);
                    }
                    """;
                _glossShaders[(slot, sampler)] = shader = Keep(device.CreatePixelShader(NativeShaders.Compile(code, "Gloss", "ps_5_0")));
            }
            context.VSSetShader(_glossVertex);
            context.PSSetShader(shader);
            context.OMSetDepthStencilState(_glossDepth);
            context.OMSetBlendState(shader == _hairShader ? _hairWrite : _glossWrite);
            context.DrawIndexed(count, 0, 0);
            context.OMSetDepthStencilState(baking ? _always : null);
            context.OMSetBlendState(null);
        }

        private static bool HasEyeReflection(ModelViewerMaterial info)
        {
            // Only this permutation mixes signed tangent-space reflection with unsigned
            // eye UVs. Do not reinterpret arbitrary material registers on other shaders.
            return info.RootMaterial.Equals("pc_eye_opa", StringComparison.OrdinalIgnoreCase) &&
                info.TextureUrls.TryGetValue("texture_tdspecular", out var texture) &&
                info.GameShader is { WritesSurface: true, Unlit: false, AlbedoOutput: 3 } plan &&
                plan.Samplers.Values.Contains(texture) && plan.ConstantBuffers.TryGetValue("ark_cb0", out var c) &&
                c.Length == 64 && c[12] == 0 && c[13] == 0 &&
                info.Scalars.TryGetValue("tdspecular_size_x", out var x) && x == c[8] &&
                info.Scalars.TryGetValue("tdspecular_size_y", out var y) && y == c[9] &&
                info.Scalars.TryGetValue("tdspecular_uv_offset", out var mix) && mix == c[44];
        }

        private static uint? GlossSlot(ModelViewerMaterial info, IEnumerable<uint> textures)
        {
            // Older specular/gloss shaders bake reflections into o0, but write a constant (1,0) for the deferred surface.
            if (info.GameShader is not { WritesSurface: true, Unlit: false } plan ||
                !plan.Function.Contains("ark_o2.zw = (uvec4(0u, 0u, 1065353216u, 0u)).zw;", StringComparison.Ordinal) ||
                !info.TextureUrls.TryGetValue("texture_specular", out var path) ||
                !plan.Inputs.Any(i => i.Semantic == "TEXCOORD" && i.Index == 0)) return null;
            foreach (uint slot in textures)
            {
                var name = "ark_gt" + slot;
                if (plan.Samplers.GetValueOrDefault(name) == path && plan.Sampling?.GetValueOrDefault(name)?.Format == "pf_dxt5")
                    return slot;
            }
            return null;
        }

        private void BindGame(Surface material, NativePose pose, bool translucent)
        {
            var plan = material.Info!.GameShader!;
            foreach (var (key, data) in plan.ConstantBuffers)
            {
                var slot = uint.Parse(key.AsSpan(6));
                var cb = slot == 0 ? pose.Constants : data;
                if (slot >= 14 || cb.Length != data.Length) throw new InvalidDataException("Invalid model constants.");
                if (slot == 1 && cb.Length == 16 && _gameProjection != null)
                {
                    context.PSSetConstantBuffer(1, _gameProjection);
                    continue;
                }
                if (slot == 2 && cb.Length >= 4 && plan.ConstantBuffers.GetValueOrDefault("ark_cb1")?.Length == 16)
                {
                    cb = (float[])data.Clone();
                    cb[0] = cb[2] = cb[3] = .5f;
                    cb[1] = -.5f;
                }
                // Masked two-sided hair multiplies its face sign by the engine's handedness before normalising.
                var handedness = slot == 0 && material.Info.Masked && material.Info.TwoSided &&
                    (material.Hair != null || material.Directional != null && material.Info.RootMaterial.Contains("hair", StringComparison.OrdinalIgnoreCase)) &&
                    plan.FirstParameterRegister > 0 && cb.Length > 0 && cb[0] == 0;
                if (slot == 0 && (handedness || material.PassFlag >= 0 || material.EyeReflection || plan.RoughnessFloorSlot != null))
                {
                    // The shadow, opaque and translucent passes share the same incoming pose.
                    var values = material.PassConstants ??= new float[cb.Length];
                    cb.CopyTo(values, 0);
                    if (handedness) values[0] = 1;
                    if (material.EyeReflection && plan.SkinLayout == null)
                    {
                        // Only fall back to centred iris UVs when we cannot
                        // reconstruct the factory's tangent-space eye vector.
                        values[44] = 0;
                        values[12] = (1 - values[8]) * .5f;
                        values[13] = (1 - values[9]) * .5f;
                    }
                    if ((uint)material.PassFlag < values.Length) values[material.PassFlag] = translucent ? 0 : 1;
                    if (plan.RoughnessFloorSlot is int floor && (uint)floor < values.Length)
                        values[floor] = LegacyMaterials ? 1 : 0;
                    cb = values;
                }
                context.PSSetConstantBuffer(slot, Buffer(cb, BindFlags.ConstantBuffer, 24 + slot));
            }
            BindTextures(material.Slots, plan.Samplers, plan.Sampling, plan.Defaults);
        }

        private void BindDirectional(DirectionalPass light, NativePose pose)
        {
            var plan = light.Plan;
            for (int i = 0; i < light.Animated.Length; i++)
            {
                var animation = plan.Animations[i];
                var value = UniformExpressionEvaluator.Evaluate(light.Animated[i], _ => null, _ => null, _materialTime);
                Array.Copy(value, 0, plan.Constants, animation.Slot, animation.Width);
            }
            foreach (var (to, from) in plan.AnimatedSlots)
                if ((uint)from < pose.Constants.Length) plan.Constants[to] = pose.Constants[from];
            context.PSSetConstantBuffer(0, Buffer(plan.Constants, BindFlags.ConstantBuffer, 24));
            context.PSSetConstantBuffer(1, _gameProjection!);
            context.PSSetConstantBuffer(2, Buffer(LightScreen, BindFlags.ConstantBuffer, 26));
            BindTextures(light.Slots, plan.Samplers, plan.Sampling, plan.Defaults);
        }

        // Neutral diffuse and specular overrides for materials reading b2[3:4].
        private static readonly float[] LightScreen = [.5f,-.5f,.5f,.5f, 0,0,0,0, 0,0,0,0, 0,0,0,1, 0,0,0,1];

        private void BindTextures(IReadOnlyDictionary<uint, uint[]> slots, IReadOnlyDictionary<string, string> samplers,
            IReadOnlyDictionary<string, TextureSamplingInfo>? settings, IReadOnlyDictionary<int, TextureDefault>? defaults)
        {
            BindDefaults(defaults, slots);
            foreach (var (slot, registers) in slots)
            {
                var name = "ark_gt" + slot;
                if (!samplers.TryGetValue(name, out var path)) continue;
                var sampling = settings?.GetValueOrDefault(name);
                var texture = Texture(Uri.UnescapeDataString(path), sampling != null && TexturePropertyProbe.SamplesSrgb(sampling), true);
                if (texture == null) throw new InvalidDataException($"Missing material texture {path}.");
                var desc = SamplerDescription.AnisotropicWrap;
                desc.AddressU = Address(sampling?.AddressX);
                desc.AddressV = Address(sampling?.AddressY);
                if (!_samplers.TryGetValue(desc, out var sampler)) _samplers[desc] = sampler = device.CreateSamplerState(desc);
                foreach (var register in registers) context.PSSetSampler(register, sampler);
                context.PSSetShaderResource(slot, texture);
            }
        }
    }
}
