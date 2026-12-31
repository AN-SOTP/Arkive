using System.Numerics;
using Arkive.Core.Particles;
using Vortice.Direct3D11;

namespace Arkive.App;

public sealed partial class NativeParticleRenderer
{
    private sealed partial class Pass
    {
        // The G-buffer belongs to the scene's opaque pass only until ShadeScene.
        // The frozen colour, hit mask and two lighting terms fit those same four
        // textures. Transparent layers clear them again before use.
        private const string ReflectionShader = """
            cbuffer ReflectionSettings : register(b11) {
                float4 traceSettings; // max roughness, steps, strength, filter
            };
            Texture2D<float> traceDepth : register(t29);
            Texture2D traceColour : register(t30);
            Texture2D traceNormal : register(t31);
            Texture2D traceResponse : register(t32);
            Texture2D traceFallback : register(t33);

            float4 rayPosition(float3 screen) {
                float2 ndc = screen.xy*float2(2,-2)+float2(-1,1);
                return mul(float4(ndc,screen.z,1),inverseVP);
            }
            // Interpolate projected depth along the projected line. Inverse
            // projection at a crossing gives metric thickness with either lens.
            float4 screenRay(float3 world, float3 n, float3 ray, float rough) {
                float strength = traceSettings.z*(1-smoothstep(.6,1,rough/max(.001,traceSettings.x)));
                if (strength < .001 || dot(n,ray) <= .015) return 0;
                float bias = clamp(distance(eye.xyz,world)*max(viewport.x,viewport.y),.015,.15);
                float4 origin = mul(float4(world+n*bias,1),viewProjection);
                float4 slope = mul(float4(ray,0),viewProjection);
                float lengthLimit = 36;
                if (slope.w < 0) lengthLimit = min(lengthLimit,(origin.w-.02)/(-slope.w));
                if (lengthLimit <= bias || origin.w <= 0) return 0;
                float4 finish = origin+slope*lengthLimit;
                float3 a = origin.xyz/origin.w;
                float3 b = finish.xyz/max(.001,finish.w);
                a.xy = a.xy*float2(.5,-.5)+.5;
                b.xy = b.xy*float2(.5,-.5)+.5;
                float3 step = b-a;
                float2 edge = abs(float2(step.x>0,step.y>0)-a.xy)/max(abs(step.xy),.000001);
                float2 extent = abs(step.xy)/viewport.xy;
                float span = max(extent.x,extent.y);
                if (span < 2 || any(a.xy<0) || any(a.xy>1)) return 0;
                float last = min(1,min(edge.x,edge.y));
                float pixels = span*last;
                if (pixels < 2) return 0;
                // A rough lobe covers more than one texel. Fewer steps and the
                // short refinement below retain the crossing at a lower cost.
                int count = (int)max(3,round(min(ceil(pixels),traceSettings.y)*(.85-.55*rough)));
                float previous = 0;
                float3 q;
                [loop] for (int k=1; k<=count; k++) {
                    // Sub-quadratic stride gives thin objects and near contacts
                    // more samples without an unbounded per-pixel loop.
                    float t = float(k)/count;
                    float next = last*(t*(.18+.82*t));
                    q = a+step*next;
                    if (q.z >= 1 || q.z <= 0) break;
                    float hit = traceDepth.Load(int3(q.xy/viewport.xy,0));
                    if (hit < q.z) {
                        float l = previous, h = next;
                        [unroll] for (int j=0;j<3;j++) {
                            float m = (l+h)*.5;
                            float3 samplePos = a+step*m;
                            if (traceDepth.Load(int3(samplePos.xy/viewport.xy,0))<samplePos.z) h=m;
                            else l=m;
                        }
                        q = a+step*h;
                        // Compare in metres. Use point samples throughout so
                        // silhouettes cannot introduce an interpolated surface.
                        hit = traceDepth.Load(int3(q.xy/viewport.xy,0));
                        float4 hitPoint = rayPosition(float3(q.xy,hit));
                        float4 predicted = rayPosition(q);
                        if (hitPoint.w <= 0 || predicted.w <= 0 || hit >= 1) return 0;
                        float3 landing = hitPoint.xyz/hitPoint.w;
                        float range = distance(world,landing);
                        float error = distance(landing,predicted.xyz/predicted.w);
                        float tolerance = .08+range*.025+2*bias;
                        if (error >= tolerance || range < bias*2 || dot(landing-world,n) < 0) return 0;
                        float2 border = min(q.xy,1-q.xy);
                        float coverage = saturate(min(border.x,border.y)*18) * saturate(1-error/tolerance)
                            * saturate((36-range)*.125) * saturate((range-2*bias)/(3*bias));
                        float3 light = traceColour.SampleLevel(filtered,q.xy,0).rgb;
                        if (traceSettings.w) {
                            float2 blur = viewport.xy*min(7,rough*rough*h*span*.18);
                            light = .5*light+.125*(
                                traceColour.SampleLevel(filtered,q.xy+blur,0).rgb+
                                traceColour.SampleLevel(filtered,q.xy-blur,0).rgb+
                                traceColour.SampleLevel(filtered,q.xy+blur*float2(1,-1),0).rgb+
                                traceColour.SampleLevel(filtered,q.xy+blur*float2(-1,1),0).rgb);
                        }
                        return float4(light,strength*coverage);
                    }
                    previous = next;
                }
                return 0;
            }

            float4 ReflectPS(float4 p : SV_Position) : SV_Target {
                int3 texel = int3(p.xy,0);
                float4 material = traceNormal.Load(texel);
                if (material.w <= 0 || material.w >= traceSettings.x) discard;
                float3 response = traceResponse.Load(texel).rgb;
                if (max(response.x,max(response.y,response.z)) < .01) discard;
                float2 uv = p.xy*viewport.xy;
                float z = traceDepth.Load(texel);
                float4 hitPoint = rayPosition(float3(uv,z));
                float4 front = rayPosition(float3(uv,0));
                float3 world = hitPoint.xyz/max(.000001,hitPoint.w);
                float3 incoming = normalize(world-front.xyz/max(.000001,front.w));
                float3 n = normalize(material.xyz);
                float4 hit = screenRay(world,n,reflect(incoming,n),material.w);
                if (hit.w < .001) discard;
                float4 before = traceColour.Load(texel);
                float3 replaced = hit.rgb*response-traceFallback.Load(texel).rgb;
                return float4(max(0,before.rgb+replaced*hit.w),before.a);
            }
            """;

        private ID3D11PixelShader? _reflect;
        private ID3D11Buffer? _traceSettings;

        private void PrepareReflections()
        {
            if (arena?.Map.Reflections is not { } s) return;
            _reflect = Keep(device.CreatePixelShader(NativeShaders.Compile(SceneShader + ReflectionShader, "ReflectPS")));
            _traceSettings = Keep(device.CreateBuffer<Vector4>([
                new(s.RoughnessLimit, Math.Clamp(MathF.Round(8+s.Quality*.4f), 8, 48), s.Intensity, s.Filter ? 1 : 0)
            ], BindFlags.ConstantBuffer));
        }

        private void DrawReflections()
        {
            context.OMSetRenderTargets(_sceneView!, null);
            context.CopyResource(_sampled!, _depth!);
            using (var snapshot = _gbuffer[5].Resource) context.CopyResource(snapshot, _colour!);
            context.OMSetBlendState(null);
            context.IASetInputLayout(null);
            context.VSSetShader(_quad);
            context.PSSetShader(_reflect);
            context.PSSetConstantBuffer(11, _traceSettings!);
            context.PSSetShaderResource(29, _textures[(ParticleShaderPlanner.SceneDepth, false)]);
            context.PSSetShaderResource(30, _inputs[3]);
            for (uint i = 0; i < 3; i++) context.PSSetShaderResource(31+i, _inputs[i]);
            context.Draw(3, 0);
            // Liquid surfaces also trace against the frozen opaque scene.
            context.PSUnsetShaderResources(31, 3);
            context.OMSetRenderTargets(_sceneView!, _depthView);
            context.IASetInputLayout(_arenaLayout);
        }
    }
}
