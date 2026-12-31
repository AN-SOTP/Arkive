using System.Text.RegularExpressions;

namespace Arkive.Core.Viewer.Shaders;

/// <summary>Varyings verified against a material's paired GPU skin vertex program.</summary>
public sealed record SkinShaderLayout(int UvSets, bool TangentUp, bool ClipPosition)
{
    public static SkinShaderLayout? Read(byte[] vertex, byte[] pixel)
    {
        if (DxbcStageSignature.Read(vertex, false) is not { } inputs ||
            DxbcStageSignature.Read(vertex, true) is not { } outputs ||
            DxbcStageSignature.Read(pixel, false) is not { } consumer ||
            !DxbcStageSignature.Covers(outputs, consumer) ||
            !inputs.Any(p => p.Name == "BLENDINDICES") || !inputs.Any(p => p.Name == "BLENDWEIGHT"))
            return null;
        var code = DxbcDisassembler.Disassemble(vertex);
        int Register(int index)
        {
            foreach (var p in outputs)
                if (p.Name == "TEXCOORD" && p.Index == index) return p.Register;
            return -1;
        }
        // The vertex factory sends rows X and Z of tangent-to-world. The pixel
        // shader reconstructs row Y by crossing them and applying the determinant.
        if (Register(10) >= 0 || Register(11) >= 0)
        {
            if (Register(10) != 0 || Register(11) != 1 ||
                !Regex.IsMatch(code, @"\bmov o0\.xyz, r\d+\.xzwx\b") ||
                !Regex.IsMatch(code, @"\bmul o1\.w, r\d+\.w, cb0\[\d+\]\.w\b")) return null;
        }
        if (!code.Contains($"mov o{Register(6)}.w, l(1.000000)", StringComparison.Ordinal)) return null;

        // Each register packs two UV sets, the second with reversed components.
        // Verify the copies, including zero padding for an odd number of sets.
        int sets = 0;
        for (int i = 0; i < 2 && Register(i) >= 0; i++)
        {
            int source = inputs.FirstOrDefault(p => p.Name == "TEXCOORD" && p.Index == 2 * i).Register;
            string target = $"o{Register(i)}";
            if (source == 0 || !code.Contains($"mov {target}.xy, v{source}.xyxx", StringComparison.Ordinal))
                return null;
            sets++;
            if (code.Contains($"mov {target}.zw, l(0,0,0,0)", StringComparison.Ordinal)) break;
            if (!code.Contains($"mov {target}.zw, v{source + 1}.yyyx", StringComparison.Ordinal)) return null;
            sets++;
        }
        // In the base pass the sky vector is world +Z in the tangent frame.
        // Directional lighting reuses this semantic for world position.
        int up = Register(7);
        bool tangentUp = up >= 0 && Regex.Matches(code,
            $@"\bdp3 o{up}\.[xyz], r\d+\.xyzx, cb0\[\d+\]\.xyzx\b").Count == 3;
        // Some permutations forward the exact clip position, others pass the
        // unprojected world position. The semantic alone cannot distinguish them.
        var position = outputs.FirstOrDefault(p => p.Name == "SV_POSITION");
        var clip = Regex.Match(code, $@"\bmov o{position.Register}\.xyzw, (r\d+\.xyzw)\b");
        bool clipPosition = clip.Success && new[] { Register(5), Register(7) }.Any(r => r >= 0 &&
            code.Contains($"mov o{r}.xyzw, {clip.Groups[1].Value}", StringComparison.Ordinal));
        return new(sets, tangentUp, clipPosition);
    }
}
