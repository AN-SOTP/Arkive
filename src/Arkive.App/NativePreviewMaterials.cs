using System.IO;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using Arkive.Core.Viewer;
using Vortice.D3DCompiler;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Arkive.App;

public sealed partial class NativeParticleRenderer
{
    private sealed partial class Pass
    {
        private sealed record Preview(string[] Paths, Vector4[] Values);
        private ID3D11VertexShader? _previewVertex;
        private readonly Dictionary<string, ID3D11PixelShader> _recipeShaders = [];

        private void EnsureLayout(byte[] code)
        {
            const Format four = Format.R32G32B32A32_Float;
            _layout ??= Keep(device.CreateInputLayout([
                new("POSITION", 0, Format.R32G32B32_Float, 0, 0), new("NORMAL", 0, Format.R32G32B32_Float, 12, 0),
                new("TANGENT", 0, four, 24, 0), new("TEXCOORD", 0, four, 40, 0),
                new("TEXCOORD", 1, four, 56, 0), new("COLOR", 0, four, 72, 0),
                new("BLENDINDICES", 0, four, 88, 0), new("BLENDWEIGHT", 0, four, 104, 0)], code));
        }

        private readonly ID3D11RasterizerState?[] _modelRaster = new ID3D11RasterizerState?[4];

        private ID3D11RasterizerState ModelRaster(bool both)
        {
            var wire = (_flags & 8) != 0;
            var key = (both ? 1 : 0) | (wire ? 2 : 0);
            if (_modelRaster[key] is { } cached) return cached;
            // GLTF triangles wind counterclockwise. Culling clockwise fronts instead inverts SV_IsFrontFace.
            var desc = both ? RasterizerDescription.CullNone : RasterizerDescription.CullBack;
            desc.FrontCounterClockwise = true;
            if (wire) desc.FillMode = FillMode.Wireframe;
            return _modelRaster[key] = Keep(device.CreateRasterizerState(desc));
        }

        private const string PreviewInput = """
            struct Input {
                float4 pos : SV_Position;
                float4 uv : TEXCOORD0;
                float3 n : NORMAL;
                float4 tangent : TANGENT;
                float4 colour : COLOR;
            };
            """;

        private const string PreviewVertex = """
            Input PreviewVS(Vertex i) {
                Input o;
                float4 w; float3 t;
                skin(i,w,o.n,t);
                o.pos = projectVertex(i,w);
                o.tangent = float4(t,i.t.w);
                o.uv = i.uv;
                o.colour = i.colour;
                return o;
            }
            """;

        private const string RecipeShader = """
            SamplerState linearWrap : register(s0);
            float3 ark_srgb(float3 c) {
                return lerp(c/12.92,pow(max(0,(c+.055)/1.055),2.4),step(.04045,c));
            }
            float4 ark_srgb(float4 c) { return float4(ark_srgb(c.rgb),c.a); }
            float ark_srgb(float c) { return ark_srgb(c.xxx).x; }
            float2 vec2(float c) { return c.xx; }
            float3 vec3(float c) { return c.xxx; }
            float4 vec4(float c) { return c.xxxx; }
            float2 vec2(float a,float b) { return float2(a,b); }
            float3 vec3(float a,float b,float c) { return float3(a,b,c); }
            float3 vec3(float2 a,float b) { return float3(a,b); }
            float3 vec3(float a,float2 b) { return float3(a,b); }
            float4 vec4(float a,float b,float c,float d) { return float4(a,b,c,d); }
            float4 vec4(float3 a,float b) { return float4(a,b); }
            float4 vec4(float a,float3 b) { return float4(a,b); }
            float4 vec4(float2 a,float2 b) { return float4(a,b); }
            float4 vec4(float2 a,float b,float c) { return float4(a,b,c); }
            float4 vec4(float a,float2 b,float c) { return float4(a,b,c); }
            float4 vec4(float a,float b,float2 c) { return float4(a,b,c); }
            struct Output { float4 glow : SV_Target0; float4 surface : SV_Target2; float4 base : SV_Target3; };
            Output PS(Input i, bool front : SV_IsFrontFace) {
                float2 vUv = i.uv.xy, ark_vUv1 = i.uv.zw;
                float3 n = normalize(i.n);
            """;

        private static string Expression(string? code, string fallback)
        {
            if (string.IsNullOrEmpty(code)) return fallback;
            if (code.Length > 65536 || Regex.IsMatch(code, @"[^a-zA-Z0-9_., ()+*/-]|//|/\*"))
                throw new InvalidDataException("Invalid recipe expression.");
            return Regex.Replace(code.Replace("mix(", "lerp(").Replace("fract(", "frac("),
                @"texture2D\((ark_t\d+), vUv\)", "$1.Sample(linearWrap,vUv)");
        }

        private Surface PreviewSurface(ModelViewerMaterial? info, int slot, int mode)
        {
            if (_previewVertex == null)
            {
                var vs = NativeShaders.Compile(SceneShader + PreviewInput + PreviewVertex, "PreviewVS", "vs_5_0");
                EnsureLayout(vs);
                _previewVertex = Keep(device.CreateVertexShader(vs));
            }
            var plan = mode switch { 2 => info?.StoredTexture, 0 or 1 => info?.Recipe, _ => null };
            var paths = new List<string>();
            var declarations = new StringBuilder(PreviewInput);
            var values = new Vector4[1 + (plan?.Uniforms.Count ?? 0)];
            values[0] = new((float)(slot * .61803398875 % 1), info?.Masked == true
                ? info.OpacityMaskClipValue > 0 ? info.OpacityMaskClipValue : .333f : 0, 0, 0);
            declarations.Append($"cbuffer Params : register(b0) {{ float4 params[{values.Length}]; }};");
            int TextureSlot(string parameter)
            {
                if (paths.Count >= 16 || !info!.TextureUrls.TryGetValue(parameter, out var url))
                    throw new InvalidDataException("Invalid recipe texture.");
                paths.Add(Uri.UnescapeDataString(url));
                return paths.Count - 1;
            }
            var normal = "";
            if (plan != null)
            {
                foreach (var (name, parameter) in plan.Samplers)
                {
                    if (!Regex.IsMatch(name, @"\Aark_t[0-9]+\z")) throw new InvalidDataException("Invalid recipe sampler.");
                    declarations.Append($"Texture2D {name} : register(t{TextureSlot(parameter)});");
                }
                for (int j = 0; j < plan.Uniforms.Count; j++)
                {
                    var u = plan.Uniforms[j];
                    if (!Regex.IsMatch(u.Uniform, @"\Aark_[sv][0-9]+\z")) throw new InvalidDataException("Invalid recipe parameter.");
                    bool vector = u.Kind == "vec4";
                    values[j+1] = vector ? new Vector4(u.Value) : new Vector4(u.Value[0]);
                    declarations.Append($"\n#define {u.Uniform} params[{j+1}].{(vector ? "xyzw" : "x")}\n");
                }
                if (plan.NormalTextureParameter is { } parameterName && info!.TextureUrls.ContainsKey(parameterName))
                {
                    declarations.Append($"Texture2D normalMap : register(t{TextureSlot(parameterName)});");
                    normal = """
                        float3 local = normalMap.Sample(linearWrap,vUv).xyz*2-1;
                        float3 t = normalize(i.tangent.xyz);
                        n = normalize(t*local.x + cross(n,t)*local.y*i.tangent.w*GREEN + n*local.z);
                        """.Replace("GREEN", plan.FlipNormalGreen ? "(-1)" : "1");
                }
            }
            var colour = mode switch
            {
                4 => "i.colour.rgb",
                5 => "float3(.47932,.4452,.39157)",
                _ => Expression(plan?.BaseColorGlsl, ".28+.54*saturate(abs(frac(params[0].x+float3(0,2./3.,1./3.))*6-3)-1)")
            };
            string shader = declarations.Append(RecipeShader).Append(normal).Append($$"""
                float opacity = saturate({{Expression(plan?.OpacityGlsl, "1.0")}});
                clip(opacity-params[0].y);
                float3 base = {{colour}};
                float rough = {{Expression(plan?.RoughnessGlsl, mode == 5 ? ".8" : ".7")}};
                float metal = {{Expression(plan?.MetalnessGlsl, "0")}};
                float3 glow = {{Expression(plan?.EmissiveGlsl, "0")}};
                n *= front ? 1 : -1;
                n = n.xzy;
                n /= max(.00001,dot(abs(n),1));
                float2 oct = n.z < 0 ? (1-abs(n.yx))*float2(n.x<0?-1:1,n.y<0?-1:1) : n.xy;
                Output o;
                o.glow = float4(glow,opacity);
                o.surface = float4(oct*.5+.5,rough,metal);
                o.base = float4(base * saturate({{Expression(plan?.OcclusionGlsl, "1.0")}}),1);
                return o;
            }
            """).ToString();
            if (!_recipeShaders.TryGetValue(shader, out var ps))
                _recipeShaders[shader] = ps = Keep(device.CreatePixelShader(Compiler.Compile(shader, "PS", "ArkiveRecipe", "ps_5_0").ToArray()));
            bool translucent = plan != null && Regex.IsMatch(info!.BlendMode, "Translucent|Additive|Modulate|AlphaComposite", RegexOptions.IgnoreCase);
            return new(info, _previewVertex, ps, new Dictionary<uint, uint[]>(), translucent, -1, new(paths.ToArray(), values));
        }

        private void BindPreview(Preview preview)
        {
            context.PSSetConstantBuffer(0, Buffer(preview.Values, BindFlags.ConstantBuffer, 24));
            var desc = SamplerDescription.AnisotropicWrap;
            if (!_samplers.TryGetValue(desc, out var sampler)) _samplers[desc] = sampler = device.CreateSamplerState(desc);
            context.PSSetSampler(0, sampler);
            for (int i = 0; i < preview.Paths.Length; i++)
            {
                var texture = Texture(preview.Paths[i], false, true) ?? throw new InvalidDataException("Missing preview texture.");
                context.PSSetShaderResource((uint)i, texture);
            }
        }
    }
}
