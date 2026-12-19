using System.Buffers.Binary;
using Snappier;

namespace Arkive.Core.Outfits;

public sealed class CharacterPreset
{
    private const int HeaderSize = 31;
    private const int MaxSize = 4096;
    private readonly byte[] _file;

    public string Region { get; }
    public int FamilyId { get; }
    public bool Legacy => Voice is null;
    public int Face { get; }
    public int Hair { get; }
    public int? Voice { get; }
    public string HairColour { get; }
    public IReadOnlyDictionary<string, float> FacialControls { get; }
    internal IReadOnlyDictionary<string, float[]> Colours { get; }
    internal IReadOnlyDictionary<string, float> Scalars { get; }
    internal IReadOnlyDictionary<string, (int Category, int Position)> Textures { get; }

    private static readonly string[] Controls =
    [
        "eye_scaleh", "eye_scalev", "eye_width", "eye_height", "eye_angle",
        "eyebrow_height", "eyebrow_angle", "cheekbone_pull", "cheekbone_height",
        "jaw_scale", "jaw_height", "jaw_pull", "jaw_angle",
        "nose_scale", "nose_length", "nose_height", "mouthlip_height"
    ];

    private CharacterPreset(byte[] file, string region, int family, ReadOnlySpan<byte> appearance)
    {
        _file = file;
        Region = region;
        FamilyId = family;
        Face = appearance[1];
        Hair = appearance[16] + 1;
        HairColour = $"#{appearance[19]:X2}{appearance[18]:X2}{appearance[17]:X2}";
        Voice = appearance.Length == 211 ? appearance[210] + 1 : null;
        var controls = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < Controls.Length; i++)
            controls[$"add_{Controls[i]}_ui"] = Slider(appearance, 86 + i * 4);
        FacialControls = controls;
        Colours = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["var_base_skincolor_ui"] = Colour(appearance, 4),
            ["var_base_haircolor_base_ui"] = Colour(appearance, 17),
            ["var_eye_basecolor_ui"] = Colour(appearance, 29),
            ["var_eye_iriscolor_ui"] = Colour(appearance, 33),
            ["var_eye_basecolorleft_ui"] = Colour(appearance, 38),
            ["var_eye_iriscolorleft_ui"] = Colour(appearance, 42),
            ["var_eye_browcolor_ui"] = Colour(appearance, 52),
            ["var_makeup_eyelinecolor_ui"] = Colour(appearance, 57),
            ["var_makeup_eyeshadowcolor_ui"] = Colour(appearance, 61),
            ["var_makeup_cheekcolor_ui"] = Colour(appearance, 66),
            ["var_base_skinfrecklecolor_ui"] = Colour(appearance, 70),
            ["var_makeup_lipcolor_ui"] = Colour(appearance, 75),
            ["var_headdeco_decalcolor_ui"] = Colour(appearance, 82)
        };
        Scalars = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
        {
            ["var_base_skinspecularintensity_ui"] = Slider(appearance, 8),
            ["var_headbase_overlaynormalintensity_ui"] = Slider(appearance, 12),
            ["var_base_hairspecularintensity_ui"] = Slider(appearance, 21),
            ["var_base_hairspecularpower_ui"] = Slider(appearance, 25),
            ["var_eye_useordeyecolor_bool_ui"] = appearance[47] == 1 ? 1 : 0,
            ["var_eye_irissize_ui"] = Slider(appearance, 48)
        };
        Textures = new Dictionary<string, (int, int)>
        {
            ["var_eye_iristexture_ui"] = (9, appearance[37] + 1),
            ["var_eye_iristextureleft_ui"] = (9, appearance[46] + 1),
            ["var_makeup_eyetexture_ui"] = (10, appearance[56] + 1),
            ["var_makeup_cheektexture_ui"] = (11, appearance[65] + 1),
            ["var_makeup_liptexture_ui"] = (12, appearance[74] + 1)
        };
    }

    private static float Slider(ReadOnlySpan<byte> data, int at)
    {
        var value = BinaryPrimitives.ReadSingleLittleEndian(data[at..]);
        return value is >= 0 and <= 1 ? value : throw new InvalidDataException("Invalid appearance control.");
    }

    private static float[] Colour(ReadOnlySpan<byte> data, int at)
    {
        static float Linear(byte value) => MathF.Pow(value / 255f, 2.2f);
        return [Linear(data[at + 2]), Linear(data[at + 1]), Linear(data[at]), data[at + 3] / 255f];
    }

    public static CharacterPreset Open(string path)
    {
        using var file = File.OpenRead(path);
        CheckSize(file.Length);
        var data = new byte[file.Length];
        file.ReadExactly(data);
        return Parse(data);
    }

    private static void CheckSize(long size)
    {
        if (size is <= HeaderSize or > MaxSize)
            throw new InvalidDataException("Unexpected preset size. Open an extracted .cus file.");
    }

    public static CharacterPreset Parse(ReadOnlySpan<byte> data)
    {
        CheckSize(data.Length);
        if (BinaryPrimitives.ReadUInt32LittleEndian(data) != 0xffff0003 ||
            BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) != 3)
            throw new InvalidDataException("Unrecognised character preset header.");

        var tag = data.Slice(8, 3);
        var region = tag.SequenceEqual("USA"u8) ? "USA" : tag.SequenceEqual("KOR"u8) ? "KOR" :
            throw new InvalidDataException("Only Western (USA) and Korean (KOR) presets are supported.");
        var family = BinaryPrimitives.ReadInt32LittleEndian(data[19..]);
        var a = BinaryPrimitives.ReadInt32LittleEndian(data[23..]);
        var b = BinaryPrimitives.ReadInt32LittleEndian(data[27..]);
        if (family <= 0 || a <= 0 || b <= 0 || HeaderSize + (long)a + b != data.Length)
            throw new InvalidDataException("Incomplete or invalid character preset.");

        var first = data.Slice(HeaderSize, a);
        var second = data[(HeaderSize + a)..];
        var length = Snappy.GetUncompressedLength(first);
        Span<byte> appearance = stackalloc byte[211];
        if (length is not (210 or 211) || Snappy.GetUncompressedLength(second) != 56 ||
            Snappy.Decompress(first, appearance) != length || Snappy.Decompress(second, stackalloc byte[56]) != 56)
            throw new InvalidDataException("Unsupported character preset layout.");

        return new CharacterPreset(data.ToArray(), region, family, appearance[..length]);
    }

    public byte[] Copy(bool western = false)
    {
        var bytes = _file.ToArray();
        if (western) "USA"u8.CopyTo(bytes.AsSpan(8));
        return bytes;
    }
}
