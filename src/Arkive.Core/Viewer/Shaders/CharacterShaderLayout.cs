using System.Text.RegularExpressions;

namespace Arkive.Core.Viewer.Shaders;

/// <summary>Recognise engine controls by their use in the compiled base pass. Register numbers vary per permutation.</summary>
public static class CharacterShaderLayout
{
    private static readonly Regex AutoSwitch = new(
        @"\beq (r\d+\.[xyzw]), cb0\[(\d+)\]\.([xyzw])(?:\3{3})?, l\(0(?:\.0+)?\)");
    private static readonly Regex Minimum = new(
        @"\bmax (r\d+\.[xyzw]), \1, cb0\[(\d+)\]\.x\s+min (r\d+)\.z, \1, l\(1\.0+\)");
    private static readonly Regex Destination = new(@"^\s*\w+ (r\d+|o2)\.([xyzw]+), ");

    // State effects take one of eight horizontal cells. A static switch can insert
    // extra texture parameters before this unnamed sample without changing the
    // parent's ReferencedTextures. Do not use an unrelated texture at that index.
    public static bool ReadsStateAtlas(string code, int slot)
    {
        var lines = code.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (!lines[i].StartsWith("sample", StringComparison.Ordinal) ||
                !lines[i].Contains($", t{slot}.", StringComparison.Ordinal)) continue;
            int scales = 0;
            bool fraction = false;
            for (int j = i - 1; j >= Math.Max(0, i - 16); j--)
            {
                if (lines[j].StartsWith("sample", StringComparison.Ordinal)) break;
                if (lines[j].StartsWith("frc ", StringComparison.Ordinal)) fraction = true;
                if (lines[j].Contains(", l(0.125000)", StringComparison.Ordinal)) scales++;
            }
            if (fraction && scales >= 2) return true;
        }
        return false;
    }

    public static int? SortingSlot(string code)
    {
        if (AutoSwitch.Matches(code) is not [var test]) return null;
        var body = code[test.Index..];
        var condition = test.Groups[1].Value;
        if (!body.Contains($"movc o0.w, {condition}, ", StringComparison.Ordinal) ||
            !body.Contains("discard_nz", StringComparison.Ordinal) ||
            !Regex.IsMatch(body, @"\bnot r\d+\.[xyzw], " + Regex.Escape(condition) + @"\s")) return null;
        return int.Parse(test.Groups[2].Value) * 4 + "xyzw".IndexOf(test.Groups[3].Value[0]);
    }

    public static int? RoughnessFloor(string code, int firstParameter)
    {
        if (Minimum.Matches(code) is not [var test]) return null;
        int register = int.Parse(test.Groups[2].Value);
        if (register >= firstParameter) return null;
        string source = test.Groups[3].Value;
        // Only override a clamp that reaches the roughness output without a write to the same component.
        foreach (var line in code[(test.Index + test.Length)..].Split('\n'))
        {
            var dest = Destination.Match(line);
            if (!dest.Success || !dest.Groups[2].Value.Contains('z')) continue;
            if (dest.Groups[1].Value == source) return null;
            if (dest.Groups[1].Value == "o2")
                return line.Trim() == $"mov o2.zw, {source}.zzzw" ? 4 * register : null;
        }
        return null;
    }
}
