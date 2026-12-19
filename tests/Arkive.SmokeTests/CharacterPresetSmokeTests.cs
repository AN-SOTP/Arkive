using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using Arkive.Core.Outfits;
using Arkive.Core.Viewer;
using Snappier;

namespace Arkive.SmokeTests;

internal static class CharacterPresetSmokeTests
{
    public static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("Character Studio validates both character preset blocks and preserves opaque bytes", Parser),
        new("Character Studio never replaces original files, occupied slots or library copies", Library),
        new("Character Studio uses ordered customization rules and actual texture paths", Rules),
        new("Character Studio gives mod material values precedence over preset colours and textures", Overrides),
        new("Character Studio reads face controls, eye colours and makeup without modifying the preset", Appearance),
        new("Character Studio blends native morph positions and normals by source vertex", Deltas),
        new("Character Studio maps named low, neutral and high facial animation keys", Rig),
    ];

    private static byte[] FileData(int length = 211, int secondary = 56, Action<byte[]>? edit = null)
    {
        var a = new byte[length];
        a[1] = 24;
        a[16] = 40;
        a[17] = 204;
        a[18] = 102;
        a[19] = 51;
        a[^1] = 1;
        edit?.Invoke(a);
        var first = Snappy.CompressToArray(a);
        var last = Snappy.CompressToArray(new byte[secondary]);
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        writer.Write(0xffff0003);
        writer.Write(3);
        writer.Write("KORKOR12345"u8);
        writer.Write(111);
        writer.Write(first.Length);
        writer.Write(last.Length);
        writer.Write(first);
        writer.Write(last);
        return bytes.ToArray();
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is ArgumentException or InvalidDataException or IOException) { return; }
        throw new InvalidOperationException("Invalid preset operation succeeded.");
    }

    private static void Parser()
    {
        var file = FileData();
        var p = CharacterPreset.Parse(file);
        Assert(p is { Region: "KOR", FamilyId: 111, Face: 24, Hair: 41, HairColour: "#3366CC", Voice: 2 }, "Decoded wrong fields.");
        var western = p.Copy(true);
        Assert(CharacterPreset.Parse(western).Region == "USA" && western.AsSpan(11).SequenceEqual(file.AsSpan(11)) &&
            western.AsSpan(0, 8).SequenceEqual(file.AsSpan(0, 8)), "Only the header region may change.");
        file[8] = 0;
        Assert(p.Copy()[8] == 'K', "Source memory must not be retained.");
        Assert(CharacterPreset.Parse(FileData(210)) is { Legacy: true, Voice: null }, "No legacy voice field.");
        Reject(() => CharacterPreset.Parse(file));
        Reject(() => CharacterPreset.Parse(FileData(212)));
        Reject(() => CharacterPreset.Parse(FileData(211, 57)));
        Reject(() => CharacterPreset.Parse([.. western, 0]));
        for (var end = 0; end < western.Length; end++)
            Reject(() => CharacterPreset.Parse(western.AsSpan(0, end)));

        foreach (var at in new[] { 0, 4, 8, 23, 27, 31, 31 + BinaryPrimitives.ReadInt32LittleEndian(western.AsSpan(23)) })
        {
            var broken = western.ToArray();
            broken[at] ^= 255;
            Reject(() => CharacterPreset.Parse(broken));
        }
    }

    private static void Appearance()
    {
        var raw = FileData(edit: a =>
        {
            a[1] = 1;
            a[33] = 255;
            a[44] = 255;
            a[47] = 1;
            a[74] = 3;
            a[78] = 90;
            BinaryPrimitives.WriteSingleLittleEndian(a.AsSpan(86), 0.75f);
            BinaryPrimitives.WriteSingleLittleEndian(a.AsSpan(150), 0.25f);
        });
        var preset = CharacterPreset.Parse(raw);
        Assert(preset.Face == 1 && preset.FacialControls.Count == 17 &&
            preset.FacialControls["ADD_Eye_ScaleH_UI"] == 0.75f &&
            preset.FacialControls["ADD_MouthLip_Height_UI"] == 0.25f, "Slider layout.");
        Assert(preset.Colours["var_eye_iriscolor_ui"][2] == 1 && preset.Colours["var_eye_iriscolorleft_ui"][0] == 1 &&
            preset.Scalars["var_eye_useordeyecolor_bool_ui"] == 1, "Separate iris colours.");
        Assert(preset.Textures["var_makeup_liptexture_ui"] == (12, 4) &&
            preset.Colours["var_makeup_lipcolor_ui"][3] == 90 / 255f && raw.SequenceEqual(preset.Copy()), "Makeup opacity.");
        foreach (var invalid in new[] { float.NaN, float.PositiveInfinity, -1f, 2f })
            Reject(() => CharacterPreset.Parse(FileData(edit: a => BinaryPrimitives.WriteSingleLittleEndian(a.AsSpan(90), invalid))));
        var parts = new CharacterParts(null, new Dictionary<string, string>
        {
            ["lip"] = "PC_WR_F_Lip_02_D", ["eye"] = "PC_MG_22_EYEiris_D", ["exact"] = "PC_SP_EyeIris_03_D",
            ["other"] = "PKG.Tex.PC_WR_F_Lip_02_D"
        }).ResolveCosmetics(["cc_wr_f_lip_02", "pc_mg_22_eyeiris_d_loc_int", "pc_sp_eyeiris_03_d", "cc_sp_eyeiris_03_d"]);
        Assert(parts.FaceTextures["lip"] == "cc_wr_f_lip_02" && parts.FaceTextures["eye"].EndsWith("_loc_int") &&
            parts.FaceTextures["exact"].StartsWith("pc_") && parts.FaceTextures["other"].StartsWith("PKG."), "Scoped aliases.");
    }

    private static void Deltas()
    {
        var positions = new Vector3[2];
        var normals = new Vector3[2];
        byte[] delta = [.. BitConverter.GetBytes(2f), .. BitConverter.GetBytes(3f), .. BitConverter.GetBytes(-4f),
            255, 0, 128, 128, 1, 0, 0, 0];
        StudioFace.Accumulate(delta, 0.25f, positions, normals);
        StudioFace.Accumulate(delta, 0.5f, positions, normals);
        Assert(positions[0] == Vector3.Zero && Vector3.Distance(positions[1], new(0.015f, -0.03f, 0.0225f)) < 1e-6f &&
            normals[1].X == 0.75f && normals[1].Z == -0.75f, "Wrong morph basis or weight.");
        Reject(() => StudioFace.Accumulate(delta.AsSpan(1), 1, positions, normals));
        delta[16] = 2;
        Reject(() => StudioFace.Accumulate(delta, 1, positions, normals));
    }

    private static void Rig()
    {
        static byte[] Text(string s) => [.. BitConverter.GetBytes(s.Length + 1), .. Encoding.ASCII.GetBytes(s), 0];
        const string control = "ADD_Eye_Height_UI";
        byte[] face = [.. Text("MM_Test_UI"), .. BitConverter.GetBytes(0.8f), .. Text(control), .. BitConverter.GetBytes(0.5f)];
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write(Text("pkg.ani.test"));
        writer.Write(Text("AnimSet"));
        writer.Write(1);
        writer.Write(Text(control));
        writer.Write(1);
        writer.Write(3);
        foreach (var v in new[] { -3f, 1f, 7f }) { writer.Write(0f); writer.Write(0f); writer.Write(v); }
        writer.Write(1);
        foreach (var v in new[] { 0f, 0f, 0f, 1f }) writer.Write(v);
        writer.Write(1);
        foreach (var v in new[] { 1f, 1f, 1f }) writer.Write(v);
        foreach (var (slider, y) in new[] { (0.25f, -0.02f), (0.5f, 0f), (1f, 0.06f) })
        {
            var shape = FaceShape.Read(face, buffer.ToArray(), new Dictionary<string, float> { [control] = slider });
            Assert(shape.Morphs["mm_test_ui"] == 0.8f && shape.Controls == 1 &&
                Math.Abs(shape.Offsets.Single().Translation.Y - y) < 1e-6f, "Incorrect face track sampling.");
        }
        Assert(FaceShape.Read(face, buffer.ToArray()[..^1], new Dictionary<string, float>()).Controls == 0,
            "Truncated face track used.");
    }

    private static void Library()
    {
        var root = Directory.CreateTempSubdirectory("StudioPresets-").FullName;
        try
        {
            var library = new CharacterPresetLibrary(root);
            var preset = CharacterPreset.Parse(FileData());
            library.Add("새벽", preset);
            foreach (var invalid in new[] { "", "..", "../escape", "a/b", "a:b", "새벽" })
                Reject(() => library.Add(invalid, preset));
            Assert(library.List().SequenceEqual(["새벽"]) && library.Open("새벽").Copy().SequenceEqual(preset.Copy()), "Saved original.");
            var output = Path.Combine(root, "copy.cus");
            library.ExportWestern(output, preset);
            Assert(CharacterPreset.Open(output).Region == "USA", "Western export.");
            Reject(() => library.ExportWestern(output, preset));
            var slots = Directory.CreateDirectory(Path.Combine(root, "EFGame", "Customizing"));
            Reject(() => library.ExportWestern(Path.Combine(slots.FullName, "slot0.cus"), preset));
            Assert(!slots.EnumerateFiles().Any(), "No slot should be written.");
            Reject(() => library.ExportWestern(Path.Combine(root, "legacy.cus"), CharacterPreset.Parse(FileData(210))));
            Reject(() => library.Remove("새벽", CharacterPreset.Open(output)));
            library.Remove("새벽", preset);
            Assert(library.List().Length == 0 && File.Exists(output), "Remove only the saved copy.");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void Overrides()
    {
        const string tint = "var_base_haircolor_base_ui", diffuse = "var_headbase_diffusetexture_ui";
        var preset = CharacterPreset.Parse(FileData());
        var parts = new CharacterParts(null, new Dictionary<string, string> { [diffuse] = "pkg.tex.face_d" });
        var recipe = new MaterialRecipePlan("", "", default, null, "", null, null, null, null, null, null, false,
            [], new Dictionary<string, string>(), false, null, []);
        var material = new ModelViewerMaterial(0, "test", null, "", [], "", "", true, false, 0,
            new Dictionary<string, float>(), new Dictionary<string, float[]> { [tint] = [0, 0, 0, 1] },
            new Dictionary<string, string> { [diffuse] = "default" }, new Dictionary<string, string>(), recipe, recipe);
        var scene = new ModelViewerScene(1, default, new("a", "a", "a", "", "", 0, default), "", null, "",
            [], [], [], null, [material], [new("face_d", "", 1, 1, "", 1)], null, [], 0, "");
        var mod = new ModelViewerMaterialEdit(new Dictionary<string, float>(),
            new Dictionary<string, float[]> { [tint] = [1, 0, 0, 1] }, new Dictionary<string, string> { [diffuse] = "custom" });
        var changes = new Dictionary<string, ModelViewerMaterialEdit>();
        var edits = new ModelViewerEdits("", null, new Dictionary<string, string>(), changes, []);
        ModelViewerMaterialEdit Preview(bool hair) => StudioPreview.WithAppearance(scene, edits, preset, parts, hair, [], []).Materials["test"];
        Assert(Preview(true).Vectors[tint][2] > .5f && Preview(false).Textures[diffuse] == "face_d", "Apply preset values.");
        changes["test"] = mod;
        Assert(Preview(true).Vectors[tint][2] == 0 && Preview(false).Textures[diffuse] == "custom", "Respect mod overrides.");
    }

    private static void Rules()
    {
        static byte[] Text(string s) => [.. BitConverter.GetBytes(s.Length + 1), .. Encoding.ASCII.GetBytes(s), 0];
        static byte[] Row(string name) => [.. Text(name), .. Text("icons"), .. Text("class"), 1, 0, 0, 0];
        byte[] rules = [2, 0, 0, 0, .. Row("EFDLItem_46_Hair"), .. Row("EFDLItem_52_Hair")];
        Assert(CharacterAppearance.HairReference(rules, 1, 2) == "EFDLItem_52_Hair", "Use ordered look, not a filename guess.");
        Assert(CharacterAppearance.HairReference(rules, 1, 3) is null &&
            CharacterAppearance.HairReference(rules[..^1], 0, 2) is null, "Reject incomplete or stale rules.");
        const string key = "var_headbase_diffusetexture_ui";
        byte[] record = [.. Text(key), .. Text("CC"), .. Text("faec_d"), .. Text("pkg.tex.face_d"), .. Text("Texture2D")];
        Assert(CharacterAppearance.FaceTextures(record)[key] == "pkg.tex.face_d", "Prefer typed object path to display name.");
    }
}
