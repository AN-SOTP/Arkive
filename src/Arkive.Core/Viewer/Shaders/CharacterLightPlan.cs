using System.Text.RegularExpressions;

namespace Arkive.Core.Viewer.Shaders;

/// <summary>The GPU skin factory's directional pass has its own texture and parameter layout.</summary>
public sealed record CharacterLightPlan(string ShaderId, float[] Constants,
    IReadOnlyDictionary<string, string> Samplers, IReadOnlyDictionary<string, TextureSamplingInfo> Sampling,
    IReadOnlyDictionary<int, TextureDefault> Defaults, IReadOnlyDictionary<int, int> AnimatedSlots,
    IReadOnlyList<UniformAnimation> Animations)
{
    internal static CharacterLightPlan? Build(ShaderCacheIndex index, ShaderCacheMaterialMap map,
        ShaderMaterialExpressions expressions, ShaderParameterBindings basePass, MaterialInstanceDescription material,
        Func<string, string?> textureUrl, Dictionary<string, string> paths, Dictionary<string, TextureSamplingInfo> settings,
        Dictionary<int, TextureDefault> defaults)
    {
        const string factory = "fgpuskinvertexfactory";
        bool hair = map.FriendlyName.StartsWith("PC_Hair_TRN", StringComparison.OrdinalIgnoreCase);
        if (!hair && map.FriendlyName.ToLowerInvariant() is not ("pbr_base_opa" or "pbr_base_msk")) return null;
        if (map.DirectionalPixels?.GetValueOrDefault(factory) is not string id ||
            map.DirectionalVertices?.GetValueOrDefault(factory) is not string vs ||
            index.ReadBindings(id) is not { } layout ||
            index.ReadShader(id, map.CacheIndex) is not { } code ||
            index.ReadShader(vs, map.CacheIndex) is not { } vertex ||
            DxbcStageSignature.Read(code, false) is not { } inputs ||
            DxbcStageSignature.Read(vertex, true) is not { } outputs ||
            !DxbcStageSignature.Covers(outputs, inputs)) return null;
        var dis = DxbcDisassembler.Disassemble(code);
        var size = Regex.Match(dis, @"dcl_constantbuffer CB0\[(\d+)\]");
        var rgb = Regex.Match(dis, @"mul o0\.xyz, r\d+\.xyzx, cb0\[(\d+)\]\.xyzx");
        if (!size.Success || !rgb.Success || !dis.Contains("CB2[4]", StringComparison.Ordinal) ||
            !dis.Contains("CB1[4]", StringComparison.Ordinal)) return null;
        int count = int.Parse(size.Groups[1].Value), light = int.Parse(rgb.Groups[1].Value);
        if (count is < 3 or > 4096 || light < 2 || light >= count) return null;

        var constants = new float[4 * count];
        var animated = new Dictionary<int, int>();
        var animations = new List<UniformAnimation>();
        float[]? Vector(string name) => material.Vectors.GetValueOrDefault(name);
        float? Scalar(string name) => material.Scalars.TryGetValue(name, out var v) ? v : null;
        void Animate(UniformExpression expression, int dest, int width) =>
            animations.Add(new(dest, width, UniformAnimation.Bind(expression, Vector, Scalar)));
        bool specular = false;
        float[] Evaluate(UniformExpression e) => UniformExpressionEvaluator.Evaluate(e, Vector, Scalar);
        for (int i = 0; i < Math.Min(expressions.Vectors.Count, layout.VectorRegisters.Count); i++)
        {
            int reg = layout.VectorRegisters[i];
            if (reg < 0) continue;
            if (reg < 2 || reg >= light) return null;
            var expression = expressions.Vectors[i];
            Evaluate(expression).CopyTo(constants, 4 * reg);
            if (!UniformAnimation.UsesTime(expression)) continue;
            if (i >= basePass.VectorRegisters.Count || basePass.VectorRegisters[i] < 0)
                Animate(expression, 4 * reg, 4);
            else for (int j = 0; j < 4; j++) animated[4 * reg + j] = 4 * basePass.VectorRegisters[i] + j;
        }
        for (int i = 0; i < Math.Min(expressions.Scalars.Count, 4 * layout.ScalarRegisters.Count); i++)
        {
            int reg = layout.ScalarRegisters[i / 4];
            if (reg < 0) continue;
            if (reg < 2 || reg >= light) return null;
            int dest = 4 * reg + i % 4;
            var expression = expressions.Scalars[i];
            constants[dest] = Evaluate(expression)[0];
            if (expression is UniformScalarParameter s &&
                s.Name.Equals(hair ? "specular_intensity" : "skin_specular_intensity", StringComparison.OrdinalIgnoreCase))
                specular = true;
            if (!UniformAnimation.UsesTime(expression)) continue;
            if (i / 4 >= basePass.ScalarRegisters.Count || basePass.ScalarRegisters[i / 4] < 0)
                Animate(expression, dest, 1);
            else animated[dest] = 4 * basePass.ScalarRegisters[i / 4] + i % 4;
        }
        if (!specular) return null;
        // Unit white light. The resolve applies the scene's colour, intensity and shadow once.
        Array.Fill(constants, 1f, light * 4, 3);
        if (hair)
        {
            if (!Regex.IsMatch(dis, @"mul o0\.w, r\d+\.\w, cb0\[1\]\.w")) return null;
            constants[7] = 1;
        }
        var samplers = new Dictionary<string, string>();
        var sampling = new Dictionary<string, TextureSamplingInfo>();
        var neutral = new Dictionary<int, TextureDefault>();
        for (int i = 0; i < layout.TextureSlots.Count; i++)
        {
            int slot = layout.TextureSlots[i];
            if (slot < 0) continue;
            if (i >= expressions.Textures.Count || expressions.Textures[i] is not UniformTexture texture) return null;
            int source = i < basePass.TextureSlots.Count ? basePass.TextureSlots[i] : -1;
            string from = $"ark_gt{source}", to = $"ark_gt{slot}";
            if (texture.Parameter == "texture_brdf")
            {
                if (!material.Textures.TryGetValue(texture.Parameter, out var name) || textureUrl(name) is not string url) return null;
                samplers[to] = url;
                sampling[to] = new(false, null, null, "TA_Clamp", "TA_Clamp");
            }
            else if (paths.TryGetValue(from, out var path))
            {
                samplers[to] = path;
                if (!settings.TryGetValue(from, out var info)) return null;
                sampling[to] = info;
            }
            else if (defaults.TryGetValue(source, out var fallback)) neutral[slot] = fallback;
            else return null;
        }
        return new(id, constants, samplers, sampling, neutral, animated, animations);
    }
}
