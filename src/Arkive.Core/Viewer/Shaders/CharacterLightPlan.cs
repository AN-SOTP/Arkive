using System.Text.RegularExpressions;

namespace Arkive.Core.Viewer.Shaders;

/// <summary>The GPU skin factory's directional pass has its own texture and parameter layout.</summary>
public sealed record CharacterLightPlan(string ShaderId, float[] Constants,
    IReadOnlyDictionary<string, string> Samplers, IReadOnlyDictionary<string, TextureSamplingInfo> Sampling,
    IReadOnlyDictionary<int, TextureDefault> Defaults, IReadOnlyDictionary<int, int> AnimatedSlots,
    IReadOnlyList<UniformAnimation> Animations)
{
    public SkinShaderLayout? SkinLayout { get; init; }

    internal static CharacterLightPlan? Build(ShaderCacheIndex index, ShaderCacheMaterialMap map,
        ShaderMaterialExpressions expressions, ShaderParameterBindings basePass, MaterialInstanceDescription material,
        Func<string, string?> textureUrl, Dictionary<string, string> paths, Dictionary<string, TextureSamplingInfo> settings,
        Dictionary<int, TextureDefault> defaults)
    {
        const string factory = "fgpuskinvertexfactory";
        string family = map.FriendlyName.ToLowerInvariant();
        bool hair = family is "pc_hair_trn" or "pc_hair_trn_autosorting" or "pc_hair_msk"
            or "npc_hair_trn" or "npc_hair_trn_autosorting" or "npc_hair_msk";
        bool reflection = family is "pbr_base_msk_reflection" or "pbr_base_trn_reflection";
        bool eye = family is "pc_eye_msk" or "pc_eye_opa";
        bool lashes = family == "pc_eyelashes_trn";
        bool fur = family == "preset_fur_trn_autosorting";
        if (!hair && !reflection && !eye && !lashes && !fur && family is not ("pbr_base_opa" or "pbr_base_msk")) return null;
        if (map.DirectionalPixels?.GetValueOrDefault(factory) is not string id ||
            map.DirectionalVertices?.GetValueOrDefault(factory) is not string vs ||
            index.ReadBindings(id) is not { } layout ||
            index.ReadShader(id, map.CacheIndex) is not { } code ||
            index.ReadShader(vs, map.CacheIndex) is not { } vertex ||
            SkinShaderLayout.Read(vertex, code) is not { } skinLayout) return null;
        var dis = DxbcDisassembler.Disassemble(code);
        var size = Regex.Match(dis, @"dcl_constantbuffer CB0\[(\d+)\]");
        var rgb = Regex.Match(dis, @"mul o0\.xyz, r\d+\.xyzx, cb0\[(\d+)\]\.xyzx");
        if (!size.Success || !rgb.Success || !dis.Contains(lashes || fur ? "CB2[5]" : "CB2[4]", StringComparison.Ordinal) ||
            dis.Contains("CB1[", StringComparison.Ordinal) && !dis.Contains("CB1[4]", StringComparison.Ordinal) ||
            Regex.IsMatch(dis, @"dcl_constantbuffer CB(?:[3-9]|\d\d)\[")) return null;
        int count = int.Parse(size.Groups[1].Value), light = int.Parse(rgb.Groups[1].Value);
        if (count is < 3 or > 4096 || light < 2 || light >= count) return null;

        // The world-position permutations may reserve two engine vectors.
        // NPC hair and the reflection family put material parameters at b0[1].
        int first = layout.VectorRegisters.Concat(layout.ScalarRegisters).Where(v => v >= 0)
            .DefaultIfEmpty(-1).Min();
        if (eye)
        {
            // No leading camera vectors. The last register gates the optional
            // screen shadow lookup, which is handled by the scene resolve.
            if (first != 0 || count != 14 || light != 12 || dis.Contains("CB1[", StringComparison.Ordinal) ||
                !dis.Contains("cb0[13].x", StringComparison.Ordinal)) return null;
        }
        else if (lashes || fur)
        {
            // These diffuse materials use the optional specular override colour.
            // Accept only the observed unmodified RGB read, with no extra samplers.
            if (dis.Contains("CB1[", StringComparison.Ordinal) || light != count - 1 ||
                !Regex.IsMatch(dis, @"\bmul r\d+\.(?:xyz|yzw), r\d+\.[xyzw]{4}, cb2\[4\]\.(?:xyzx|xxyz)\b") ||
                (lashes ? first != 1 || count != 5 : first != 2)) return null;
        }
        else if (first != 2 && !(first == 1 && (reflection || hair))) return null;
        var constants = new float[4 * count];
        var animated = new Dictionary<int, int>();
        var animations = new List<UniformAnimation>();
        float[]? Vector(string name) => material.Vectors.GetValueOrDefault(name);
        float? Scalar(string name) => material.Scalars.TryGetValue(name, out var v) ? v : null;
        void Animate(UniformExpression expression, int dest, int width) =>
            animations.Add(new(dest, width, UniformAnimation.Bind(expression, Vector, Scalar)));
        bool recognized = false;
        float[] Evaluate(UniformExpression e) => UniformExpressionEvaluator.Evaluate(e, Vector, Scalar);
        for (int i = 0; i < Math.Min(expressions.Vectors.Count, layout.VectorRegisters.Count); i++)
        {
            int reg = layout.VectorRegisters[i];
            if (reg < 0) continue;
            if (reg < first || reg >= light) return null;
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
            if (reg < first || reg >= light) return null;
            int dest = 4 * reg + i % 4;
            var expression = expressions.Scalars[i];
            constants[dest] = Evaluate(expression)[0];
            if (expression is UniformScalarParameter scalar)
            {
                string name = scalar.Name.ToLowerInvariant();
                recognized |= lashes ? name == "opacity" && reg == 3
                    : fur ? name == "normaltex_intensity"
                    : eye ? name == "specular_intensity" && reg == 9
                    : hair ? name == "specular_intensity" : reflection ? name == "reflection_intensity"
                    : name is "skin_specular_intensity" or "pbr_specular_intensity";
            }
            if (!UniformAnimation.UsesTime(expression)) continue;
            if (i / 4 >= basePass.ScalarRegisters.Count || basePass.ScalarRegisters[i / 4] < 0)
                Animate(expression, dest, 1);
            else animated[dest] = 4 * basePass.ScalarRegisters[i / 4] + i % 4;
        }
        if (!recognized) return null;
        // Unit white light. The resolve applies the scene's colour, intensity and shadow once.
        Array.Fill(constants, 1f, light * 4, 3);
        if (lashes)
        {
            // Two-sided facing multiplier, then the engine's fade.
            if (!dis.Contains("is_front_face", StringComparison.Ordinal) ||
                !dis.Contains("cb0[0].x", StringComparison.Ordinal) ||
                !Regex.IsMatch(dis, @"mul o0\.w, r\d+\.[xyzw], cb0\[0\]\.y\b")) return null;
            constants[0] = constants[1] = 1;
        }
        else if (family.Contains("_trn", StringComparison.Ordinal))
        {
            // Use the pass's own opacity multiplier. In a masked pass this
            // component may belong to a material parameter and must be left alone.
            int fade = first - 1;
            if (!Regex.IsMatch(dis, $@"mul o0\.w, r\d+\.[xyzw], cb0\[{fade}\]\.w\b")) return null;
            constants[4 * fade + 3] = 1;
        }
        else if (!dis.Contains("mov o0.w, l(0)", StringComparison.Ordinal)) return null;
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
            else if (eye && texture.Parameter == null && slot == 4 && source == 4 &&
                     CharacterShaderLayout.ReadsStateAtlas(dis, slot) &&
                     constants[0] == 0 && constants[1] == 0 && constants[2] == 0 &&
                     !animated.Keys.Any(k => k < 4) && !animations.Any(a => a.Slot < 4))
            {
                // No active state tint and no named atlas on this eye parent.
                // Never borrow a texture from another character.
                neutral[slot] = TextureDefault.Transparent;
            }
            else return null;
        }
        return new(id, constants, samplers, sampling, neutral, animated, animations)
        {
            SkinLayout = skinLayout
        };
    }
}
