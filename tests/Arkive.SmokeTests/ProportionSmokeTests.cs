using System.Numerics;
using Arkive.Core.Proportions;
using Arkive.Core.Physics;

namespace Arkive.SmokeTests;

internal static class ProportionSmokeTests
{
    public static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("lists only player outfit pieces and the tuned NPCs for proportion editing", TestPlayerPieceNames),
        new("reshapes a player mesh by body area and keeps unaffected vertices", TestBodyAreas),
        new("saves, reloads and limits body proportion presets per body", TestPresets),
        new("keeps an upscale mod's sliders in its tags and reads older mods from their description", TestModSettings),
        new("keeps a body-wide upscale mod's description within the mod file's limit", TestLongDescription),
        new("holds back reshaping that would fold the surface onto itself", TestFoldGuard),
        new("makes the buttocks taller or shorter without pushing them out", TestButtocksHeight),
        new("keeps close rear fabric over thigh-weighted skin without moving the skin", TestSeatFit),
        new("pairs numbered Simple Upscale tops without crossing unrelated outfits", TestPairs),
        new("restores missing motion regions independently without changing the mesh", TestRestore),
        new("shapes the abdomen and thighs locally and round-trips a dense preset", TestContours),
        new("scales soft contours symmetrically without closing the gap or moving joints", TestSoftContours),
        new("keeps soft contours continuous across clothes and anatomical helper joints", TestSoftLayers),
        new("tapers soft contours through the ribs and upper chest without moving the shoulders", TestTorsoContour),
    ];

    private static void TestRestore()
    {
        var bones = new (string, Vector3)[] { ("bip001-pelvis", default), ("bip001-spine2", default),
            ("b_l_bust_01", default), ("b_r_bust_01", default), ("b_hipmorphing_l_01", default), ("b_hipmorphing_r_01", default) };
        byte[] Make(bool donor) => BuildMesh(bones, [
            (new(.086f,.92f,-.04f), donor ? 2 : 1), (new(.086f,.92f,.04f), donor ? 3 : 1),
            (new(-.09f,.7f,-.05f), donor ? 4 : 0), (new(-.09f,.7f,.05f), donor ? 5 : 0)]);
        var stock = Make(true);
        var original = Make(false);
        var chest = OutfitMotionTransfer.RestoreMissing(stock, original, true, false);
        var hips = OutfitMotionTransfer.Restore(stock, chest.Glb);
        var both = OutfitMotionTransfer.Restore(stock, original);
        var repeat = OutfitMotionTransfer.Restore(stock, both.Glb);
        OutfitMotionTransfer.ValidateReplacement(stock, both.Glb);
        Assert(ReferenceEquals(OutfitMotionTransfer.RestoreMissing(stock, original, false, false).Glb, original),
            "a shape-only import should retain the exact input");
        Assert(chest is { ChestVertices: 2, HipVertices: 0 } && hips is { ChestVertices: 0, HipVertices: 2 } &&
            both.Glb.SequenceEqual(hips.Glb) && ReferenceEquals(repeat.Glb, both.Glb) &&
            Positions(original).SequenceEqual(Positions(both.Glb)), "restoration changed existing weights, positions or the wrong region");
        bones[0].Item1 = "wrong-rig";
        try { OutfitMotionTransfer.ValidateReplacement(stock, Make(false)); throw new Exception("Accepted custom mesh on incompatible rig."); }
        catch (InvalidDataException) { }
        try { OutfitMotionTransfer.Restore(stock, Make(false)); throw new Exception("Accepted incompatible rig."); }
        catch (InvalidDataException) { }
    }

    private static void TestSoftLayers()
    {
        var bones = new (string, Vector3)[] { ("bip001-pelvis", new(0,.734f,0)), ("bip001-spine", new(0,.81f,0)),
            ("bip001-head", new(0,1.152f,0)), ("bip001-spine_900", new(.06f,.8f,0)),
            ("b_skirt_l_01", default), ("b_av_237d_line_00", default), ("bip001-pelvis_900", default) };
        var p = new Vector3(.07f, .79f, -.05f);
        var glb = BuildMesh(bones, [(p,1), (p,3), (p,4), (p,5), (p,6)], parentLink: (1,3));
        float[] Field(bool follow) => BodyProportionEngine.Build(glb, new(follow, false)).Meshes[0].Offsets["bellyFat"];
        var offsets = Field(true);
        Assert(offsets[0] > 0 && offsets[0] == offsets[3] && offsets[0] == offsets[6] && offsets[0] == offsets[9] &&
            offsets[12] == 0, "the helper or loose surface separated, or an unrelated numbered bone was included");
        var fixedCloth = Field(false);
        Assert(fixedCloth[0] == offsets[0] && fixedCloth[6] == 0 && fixedCloth[9] == 0, "loose clothing setting ignored");
    }

    private static void TestTorsoContour()
    {
        foreach (var profile in BodyProfiles.Players)
        {
            float height = (float)profile.HeadHeight, pelvis = (float)profile.PelvisHeight;
            float At(float y) => pelvis + y * height;
            var glb = BuildMesh([("bip001-pelvis", new(0, pelvis, 0)), ("bip001-head", new(0, height, 0)),
                ("bip001-spine", new(0, At(.07f), 0)), ("bip001-spine2", new(0, At(.21f - (float)profile.Chest.Up), 0)),
                ("bip001-neck", new(0, At(.30f), 0)), ("b_l_bust_02", default), ("b_r_bust_04", default),
                ("bip001-l-clavicle", default), ("bip001-r-upperarm", default), ("b_coat_01", default)], [
                (new(.07f, At(.06f), 0), 2), (new(.07f, At(.14f), 0), 3), (new(.07f, At(.21f), -.03f), 5),
                (new(.07f, At(.21f), .03f), 6), (new(.07f, At(.25f), 0), 3), (new(.07f, At(.30f), 0), 3),
                (new(.05f, At(.23f), -.14f * height), 7), (new(.07f, At(.21f), .03f), 8),
                (new(.08f, At(.21f), .03f), 9), (new(-.06f, At(.21f), 0), 3)]);
            var settings = new Dictionary<string, double> { ["bellyFat"] = 100 };
            var offsets = BodyProportionEngine.Build(glb, BodyProportionFollow.All, profile).Meshes[0].Offsets["bellyFat"];
            var batch = BodyProportionEngine.Build(glb, BodyProportionFollow.All, profile, settings: settings);
            Assert(offsets.SequenceEqual(batch.Meshes[0].Offsets["bellyFat"]) &&
                offsets[0] > offsets[3] && offsets[3] > offsets[6] && offsets[6] > offsets[12] && offsets[12] > 0 &&
                offsets[6] == offsets[9] && offsets[8] == -offsets[11] && offsets[9] == offsets[24] &&
                offsets.AsSpan(15, 9).IndexOfAnyExcept(0f) == -1 && offsets[27] == 0,
                $"unexpected belly-to-chest taper, symmetry or layer separation for {profile.Id}");
        }
    }

    private static void TestSoftContours()
    {
        var bones = new (string, Vector3)[] { ("bip001-pelvis", new(0,.734f,0)), ("bip001-spine", new(0,.81f,0)),
            ("bip001-head", new(0,1.152f,0)), ("bip001-l-thigh", new(0,.734f,-.065f)),
            ("bip001-l-calf", new(0,.43f,-.065f)), ("bip001-r-thigh", new(0,.734f,.065f)),
            ("bip001-r-calf", new(0,.43f,.065f)), ("bip001-l-hand", new(0,.82f,-.26f)) };
        var glb = BuildMesh(bones, [
            (new(.07f,.79f,0),1), (new(.07f,.79f,.054f),1), (new(.07f,.79f,-.054f),1),
            (new(.06f,.62f,.1f),5), (new(.06f,.62f,-.1f),3), (new(.01f,.62f,.003f),5),
            (new(.05f,.43f,.07f),6), (new(.07f,.79f,.048f),7), (new(.02f,.62f,0),0),
            (new(-.06f,.62f,.065f),5), (new(.08f,.79f,0),0)]);
        var model = BodyProportionEngine.Build(glb, default);
        var original = Positions(glb);
        Vector3[] At(double value) => Positions(BodyProportionEngine.Apply(glb, model,
            new Dictionary<string, double> { ["bellyFat"] = value, ["thighFat"] = value }));
        var full = At(100);
        Assert(full[0].X > original[0].X && full[1].Z > original[1].Z && full[3].Z > original[3].Z &&
            full[3].X > original[3].X && full[9].X < original[9].X, "incomplete soft volume");
        foreach (var k in new[] { -40, 0, 15, 50, 75, 100 })
        {
            var p = At(k);
            Assert(p[1].X == p[2].X && p[1].Z == -p[2].Z && p[3].Z == -p[4].Z && p[3].X == p[4].X,
                "a mirrored leg or waist compressed unevenly");
            Assert(p[5].Z >= original[5].Z * .5f && p[6] == original[6] && p[7] == original[7] && p[8] == original[8] &&
                Math.Abs(p[10].X - p[0].X - .01f) < 1e-6f, "gap, knee, hand, seam or layer clearance changed");
            for (int i = 0; i < p.Length; i++)
                Assert(Vector3.Distance(p[i], original[i] + (full[i] - original[i]) * (k / 100f)) < 1e-6f, "uneven slider response");
        }
    }

    private static void TestContours()
    {
        var warrior = BodyProfiles.All.First(p => p.Id == "female-warrior");
        var mesh = BuildMesh([("bip001-pelvis", new(0, .734f, 0)), ("bip001-spine", new(0, .8f, 0)),
            ("bip001-head", new(0, 1.15f, 0)), ("bip001-r-thigh", new(0, .734f, .06f)),
            ("bip001-r-calf", new(0, .4f, .06f))],
            [(new(.08f,.77f,0),1), (new(0,.59f,.012f),3), (new(0,.59f,.11f),3),
             (new(.05f,.59f,.06f),3), (new(.06f,.4f,.06f),4)]);
        var fields = BodyProportionEngine.Build(mesh, default, warrior).Meshes[0].Offsets;
        Assert(fields["bellyLower"][0] > fields["bellyUpper"][0] && fields["innerThigh"][5] is < 0 and >= -.012f &&
            fields["outerThigh"][8] > 0 && fields["frontThigh"][9] > 0 && fields["frontThigh"][12] == 0,
            "a contour ignored its landmark, crossed the centre seam or reached the knee");
        foreach (var profile in BodyProfiles.Players)
        {
            var values = profile.Zones.ToDictionary(z => z.Id, z => z.Minimum + .25);
            var settings = new BodyProportionModSettings(profile, values, BodyProportionFollow.All)
            {
                Motion = new(100, 100) { ChestStiffness = 95, HipsStiffness = 120, HipsDamping = 135 },
                MotionOutfit = "pc_wr_f_av_237a"
            };
            var tags = BodyProportionModTags.Write(settings);
            var saved = BodyProportionModTags.Read(tags, null);
            Assert(tags.Count <= 32 && tags.All(t => t.Length <= 40) && saved?.Motion == settings.Motion &&
                saved.Settings.Count == values.Count && values.All(v => saved.Settings[v.Key] == v.Value), "dense slider values lost");
        }
    }

    private static void TestPairs()
    {
        BodyProportionPieceRequest Piece(string name) => new(name, "", name);
        var groups = BodyProportionPairs.Group([
            Piece("pc_wr_f_00_upper2_sk"), Piece("pc_wr_f_00_lower_sk"), Piece("pc_wr_f_00_lower2_sk"),
            Piece("pc_wr_f_00-1_upper_sk"), Piece("pc_wr_f_34_upper_sk"), Piece("pc_wr_f_00_head_sk")
        ]).ToDictionary(group => group.Key, group => group.ToArray());
        Assert(groups.Count == 4 && groups[2].SequenceEqual([0, 2]) && groups[1].SequenceEqual([1, 3]) &&
               groups[4].Length == 1 && groups[5].Length == 1, "unrelated pieces paired or numbered match ignored");
    }

    private static void TestSeatFit()
    {
        var bones = new (string, Vector3)[] {
            ("bip001-pelvis", new(0, .734f, 0)), ("bip001-head", new(0, 1.152f, 0)),
            ("bip001-r-thigh", new(-.070f, .734f, .05f)), ("bip001-r-calf", new(-.070f, .45f, .05f)),
            ("skirt01", new(0, .734f, .05f))
        };
        byte[] Pair(int bone, float x) => BuildMesh(bones,
            [(new(-.080f,.71f,.02f),2), (new(-.080f,.71f,.08f),2), (new(-.080f,.77f,.05f),2),
             (new(x,.72f,.04f),bone), (new(x,.72f,.06f),bone), (new(x,.75f,.05f),bone)], withSeatClothing: true);
        var mesh = Pair(0, -.083f);
        var baseline = Positions(mesh);
        var model = BodyProportionEngine.Build(mesh, default);
        var offsets = model.Meshes[0].Offsets;
        Assert(offsets["thighDepth"][9] < -.005f, "pelvis-weighted clothing did not follow thigh depth");
        Assert(offsets["thighs"][9] == offsets["thighDepth"][9], "thigh size and depth disagree");
        var settings = new Dictionary<string, double> { ["thighDepth"] = 35 };
        var result = Positions(BodyProportionEngine.Apply(mesh, model, settings));
        Assert(Math.Abs(result[0].X - (baseline[0].X - .0035f)) < 1e-6f, "the fit changed body depth");
        Assert(result[3].X < result[0].X, "skin broke through the rear fabric");
        Assert(result[3].X < baseline[3].X && result[3].Y == baseline[3].Y && result[3].Z == baseline[3].Z,
            "the fit should only add rear clearance");
        Assert(BodyProportionEngine.Build(Pair(0, -.15f), default).Meshes[0].Offsets["thighs"][9] == 0,
            "a distant drape should be left alone");
        Assert(BodyProportionEngine.Build(Pair(4, -.083f), default).Meshes[0].Offsets["thighs"][9] == 0,
            "the loose clothing opt-out should be respected");

        var separate = mesh.ToArray();
        var material = "pc_wr_f_av_basebody_lower_mi"u8;
        "pc_wr_f_av_basebody_upper_mi"u8.CopyTo(separate.AsSpan(separate.AsSpan().IndexOf(material)));
        var detached = BodyProportionEngine.Build(separate, default);
        Assert(detached.Meshes[0].Offsets["thighDepth"][9] == 0, "invented a lower surface");
        var lower = BuildMesh(bones,
            [(new(-.080f,.71f,.02f),2), (new(-.080f,.71f,.08f),2), (new(-.080f,.77f,.05f),2)]);
        var fitted = BodyProportionEngine.Build(separate, default, lower: (lower, BodyProportionEngine.Build(lower, default)));
        Assert(fitted.Meshes[0].Offsets["thighDepth"][9] == offsets["thighDepth"][9],
            "separate lower piece and integrated skin produced different fits");
        var sparseLower = BodyProportionEngine.Build(lower, default, settings: settings);
        var sparse = BodyProportionEngine.Build(separate, default, lower: (lower, sparseLower), settings: settings);
        Assert(BodyProportionEngine.Apply(separate, sparse, settings).SequenceEqual(
            BodyProportionEngine.Apply(separate, fitted, settings)), "preset-only fit lost its lower anchor");
    }

    private static void TestButtocksHeight()
    {
        // A tiny female warrior mesh: a vertex on the left buttock above its fullest point, one below it, one on the chest.
        var glb = BuildMesh(
            [("bip001-pelvis", new(0, 0.734f, 0)), ("bip001-spine", new(0, 0.80f, 0)), ("bip001-spine2", new(0.02f, 0.90f, 0)),
             ("bip001-head", new(0, 1.152f, 0))],
            [(new(-0.10f, 0.77f, -0.046f), 0), (new(-0.10f, 0.73f, -0.046f), 0), (new(0.10f, 0.948f, -0.044f), 2)]);
        var model = BodyProportionEngine.Build(glb, default);
        Assert(model.Profile.Zones.Any(zone => zone.Id == "buttocksHeight" && zone.Group == "Hips and buttocks"),
            "the buttocks height slider is not offered");
        Assert(model.AffectedZones.Contains("buttocksHeight"), "buttocks height does not affect the buttocks");
        var original = Positions(glb);
        var taller = Positions(BodyProportionEngine.Apply(glb, model, new Dictionary<string, double> { ["buttocksHeight"] = 80 }));
        var shorter = Positions(BodyProportionEngine.Apply(glb, model, new Dictionary<string, double> { ["buttocksHeight"] = -50 }));
        Assert(taller[0].Y > original[0].Y + 0.002f && taller[1].Y < original[1].Y - 0.001f,
            "a taller buttock does not stretch up above and down below its fullest point");
        Assert(shorter[0].Y < original[0].Y && shorter[1].Y > original[1].Y, "a shorter buttock does not pull in from above and below");
        for (var vertex = 0; vertex < 2; vertex++)
            Assert(taller[vertex].X == original[vertex].X && taller[vertex].Z == original[vertex].Z,
                "buttocks height pushed the buttocks out or sideways");
        Assert(taller[2] == original[2], "buttocks height moved the chest");
    }

    private static void TestPlayerPieceNames()
    {
        Assert(BodyProfiles.IsReshapeable("pc_wr_f_av_226a_upper_sk"), "a Slayer top is a player outfit piece");
        Assert(BodyProfiles.IsReshapeable("pc_sp_av_236b_dress_sk"), "a one-piece outfit is a player outfit piece");
        Assert(BodyProfiles.IsReshapeable("pc_sp_av_108-1_lower_sk"), "a variant bottom is a player outfit piece");
        Assert(!BodyProfiles.IsReshapeable("pc_wr_f_av_226a_head_sk"), "headwear is not offered");
        Assert(!BodyProfiles.IsReshapeable("pc_sp_av_213c_face1_sk"), "faces are not offered");
        Assert(!BodyProfiles.IsReshapeable("np_lrsa_01_sk"), "other NPCs are not offered");
        Assert(BodyProfiles.IsReshapeable("mn_sden_00_sk") && BodyProfiles.ForObjectName("mn_sden_00_sk")?.Id == "npc-echidna",
            "Echidna is offered with her own tuning");
        Assert(BodyProfiles.IsReshapeable("mn_cuas_00-5_sk"), "a Brelshaza variant is offered");
        Assert(!BodyProfiles.IsReshapeable("mn_cuas_00_sk_fx") && !BodyProfiles.IsReshapeable("mn_sden_00_wing_sk"),
            "effect and wing meshes of those NPCs are not offered");
        Assert(!BodyProfiles.IsReshapeable("mn_bogg_00_sk"), "monsters are not offered");
        Assert(BodyProfiles.ForObjectName("pc_wbk_f_av_137_upper_sk")?.Id == "female-warrior", "Slayer outfits use the female warrior body");
        Assert(BodyProfiles.ForObjectName("pc_gn_f_av_141a_dress_sk")?.Id == "female-assassin", "female gunners share the assassin body");
        Assert(BodyProfiles.ForObjectName("pc_ft_m_av_008_upper_sk")?.Id == "male-gunner", "male martial artists share the male gunner body");
        Assert(BodyProfiles.ForObjectName("pc_dk_av_179_upper_sk")?.Id == "guardianknight" &&
               BodyProfiles.ForObjectName("pc_ddk_03_upper_sk")?.Id == "guardianknight",
            "Guardianknight outfits and class gear use the Guardianknight body");
        Assert(BodyProfiles.ForObjectName("pc_dl_av_236a_upper_sk")?.Id == "female-assassin" &&
               BodyProfiles.ForObjectName("pc_ddm_hr_01_upper_sk")?.Id == "female-assassin",
            "Assassin and Shadowhunter outfits keep the assassin body");
        // Both bodies share one skeleton (pelvis 0.738, head 1.143 in the game files), so the mesh name decides.
        var skeleton = new Dictionary<string, Vector3>
        {
            ["bip001-pelvis"] = new(-0.01f, 0.7383f, 0),
            ["bip001-head"] = new(0, 1.1431f, 0),
        };
        Assert(BodyProfiles.Detect(skeleton, "pc_dk_av_179_lower_sk")?.Id == "guardianknight" &&
               BodyProfiles.Detect(skeleton, "pc_dl_av_236a_lower_sk")?.Id == "female-assassin" &&
               BodyProfiles.Detect(skeleton)?.Id == "female-assassin",
            "the shared skeleton is told apart by mesh name and stays the assassin's without one");
        Assert(BodyProfiles.AnimSetName(BodyProfiles.Players.Single(profile => profile.Id == "guardianknight")) == "pc_dk_00_ani",
            "Guardianknight previews with its own animations");
        Assert(BodyProfiles.OutfitStem("pc_sp_av_108-1_upper_sk") == BodyProfiles.OutfitStem("pc_sp_av_108-1_lower_sk"),
            "a top and bottom of one outfit share a stem");
        Assert(BodyProfiles.OutfitStem("pc_sp_av_108-1_upper_sk") != BodyProfiles.OutfitStem("pc_sp_av_108-2_upper_sk"),
            "alternative versions of an outfit do not share a stem");
    }

    private static void TestModSettings()
    {
        var warrior = BodyProfiles.All.First(profile => profile.Id == "female-warrior");
        var tags = BodyProportionModTags.Write(new BodyProportionModSettings(warrior,
            new Dictionary<string, double> { ["chest"] = 25, ["buttocksProjection"] = -12.5, ["waist"] = 0 }, new BodyProportionFollow(true, false)));
        Assert(tags.All(tag => tag.Length <= 40) && !tags.Any(tag => tag.Contains("waist", StringComparison.Ordinal)),
            "upscale tags are too long or keep sliders at 0: " + string.Join(", ", tags));
        var read = BodyProportionModTags.Read([.. tags, "outfit"], "anything");
        Assert(read is { Profile.Id: "female-warrior", Follow: { LooseClothing: true, Hair: false } } &&
               read.Settings.Count == 2 && read.Settings["chest"] == 25 && read.Settings["buttocksProjection"] == -12.5,
            "upscale settings did not survive the tags");
        Assert(BodyProportionModTags.Others([.. tags, "outfit"]).SequenceEqual(["outfit"]), "other tags were not kept apart");
        Assert(!read!.Motion.Changed, "legacy saved shapes must not change any springs");
        foreach (var motion in new[] { new Arkive.Core.Physics.BodyMotionSettings(150, 175), new(50, 100), new(100, 200),
            new() { Belly = 200 }, new() { Thighs = 125 }, new(120, 140) { Belly = 100, Thighs = 80, HipsDamping = 90 } })
        {
            var withMotion = read with { Motion = motion, MotionOutfit = "pc_wr_f_av_237b" };
            var encoded = BodyProportionModTags.Write(withMotion);
            var decoded = BodyProportionModTags.Read(encoded, null);
            Assert(encoded.All(t => t.Length <= 40) && decoded?.Motion == motion &&
                   decoded.MotionOutfit == "pc_wr_f_av_237b", "motion controls or their preview outfit failed to round-trip");
        }
        Assert(BodyProportionModTags.Read([.. tags, "upscale:motion=0:300"], null)?.Motion.Changed == false,
            "invalid response values accepted");
        var old = BodyProportionModTags.Read(null,
            "Body proportions for Female Warrior: Size +40%, Height +50%, Belly +30%, Buttocks size +10%; " +
            "loose clothing follows the body; hair follows the body. Pieces: pc_wr_f_av_173b_lower_sk, pc_wr_f_av_173b_upper_sk.");
        Assert(old is { Profile.Id: "female-warrior", Follow: { LooseClothing: true, Hair: true } } && old.Settings["chest"] == 40 &&
               old.Settings["chestHeight"] == 50 && old.Settings["belly"] == 30 && old.Settings["buttocks"] == 10 && old.Settings.Count == 4,
            "an older upscale mod's sliders were not read from its description");
        Assert(BodyProportionModTags.Read(["outfit"], "A recoloured dress.") is null, "an ordinary mod was taken for an upscale mod");
        Assert(read!.EveryOutfit is false && BodyProportionModTags.Read(BodyProportionModTags.Write(read with { EveryOutfit = true }), null)
                   is { EveryOutfit: true }, "a body-wide upscale mod's scope did not survive the tags");
        Assert(BodyProportionModTags.Read(tags, null, "preset 2 · every Female Warrior outfit") is { EveryOutfit: true } &&
               BodyProportionModTags.Read(tags, null, "nightwear female warrior upscale") is { EveryOutfit: false },
            "an older body-wide upscale mod was not known by its name");
    }

    private static void TestFoldGuard()
    {
        var glb = BuildMesh(
            [("bip001-pelvis", new(0, 0.734f, 0)), ("bip001-spine", new(0, 0.80f, 0)), ("bip001-spine2", new(0.02f, 0.90f, 0)),
             ("bip001-head", new(0, 1.152f, 0)), ("bip001-l-thigh", new(0, 0.734f, -0.06f)), ("bip001-l-calf", new(0, 0.40f, -0.06f)),
             ("bip001-l-foot", new(0, 0.07f, -0.06f))],
            [(new(0.10f, 0.948f, -0.044f), 2), (new(0, 0.55f, -0.12f), 4), (new(0.02f, 0.05f, -0.06f), 6)]);
        var original = Positions(glb);
        // Offsets that push the first point almost onto the second, as opposite pushes meeting at a crease do.
        var offsets = new float[9];
        var push = (original[1] - original[0]) * 0.95f;
        (offsets[0], offsets[1], offsets[2]) = (push.X, push.Y, push.Z);
        var warrior = BodyProfiles.All.First(profile => profile.Id == "female-warrior");
        var model = new BodyProportionModel(warrior, BodyProportionFollow.All,
            [new BodyProportionMeshBasis(0, "test", 3, new Dictionary<string, float[]> { ["chest"] = offsets })], 0, 0);
        var reshaped = Positions(BodyProportionEngine.Apply(glb, model, new Dictionary<string, double> { ["chest"] = 100 }));
        var length = Vector3.Distance(original[0], original[1]);
        Assert(Vector3.Distance(reshaped[0], reshaped[1]) >= length * BodyProportionEngine.MinimumEdgeShare - 1e-4f,
            $"an edge folded to {Vector3.Distance(reshaped[0], reshaped[1]) / length:P0} of its length");
        Assert(Vector3.Distance(reshaped[0], original[0]) > 0.01f, "the guarded point no longer moves at all");
        var gentle = Positions(BodyProportionEngine.Apply(glb, model, new Dictionary<string, double> { ["chest"] = 20 }));
        Assert(Vector3.Distance(gentle[0], original[0] + push * 0.2f) < 1e-5f, "a move that folds nothing was held back");
    }

    private static void TestLongDescription()
    {
        var warrior = BodyProfiles.All.First(profile => profile.Id == "female-warrior");
        var settings = new BodyProportionModSettings(warrior, new Dictionary<string, double> { ["chest"] = 25, ["hips"] = -10 }, BodyProportionFollow.All);
        var few = BodyProportionModTags.Description(settings, ["pc_wr_f_av_173b_upper_sk", "pc_wr_f_av_173b_lower_sk"]);
        Assert(few.Contains("Pieces: pc_wr_f_av_173b_upper_sk, pc_wr_f_av_173b_lower_sk.", StringComparison.Ordinal) &&
               few.StartsWith("Body proportions for Female Warrior: Size +25%, Hips -10%; loose clothing follows the body; hair follows the body.", StringComparison.Ordinal),
            "a small upscale mod's description changed: " + few);
        var pieces = Enumerable.Range(0, 600).Select(index => $"pc_wr_f_av_{index / 2:000}a_{(index % 2 == 0 ? "upper" : "lower")}_sk").ToArray();
        var many = BodyProportionModTags.Description(settings, pieces);
        Assert(many.Length < 8000 && many.Contains("600 pieces of 300 outfits.", StringComparison.Ordinal),
            $"a body-wide description is {many.Length} characters: {many[..Math.Min(200, many.Length)]}");
        Assert(BodyProportionModTags.Read(null, many) is { Settings.Count: 2 } read && read.Settings["chest"] == 25 && read.Settings["hips"] == -10,
            "a body-wide mod's sliders could not be read back from its description");
    }

    private static void TestPresets()
    {
        var store = new BodyProportionPresetStore(Path.Combine(fixtureDirectory, "presets"));
        var saved = store.Save(new BodyProportionPreset(" My Slayer ", "female-warrior",
            new Dictionary<string, double> { ["chest"] = 30, ["thighs"] = 500, ["neck"] = 0, ["nonsense"] = 5 },
            LooseClothingFollows: true, HairFollows: false, DateTimeOffset.Now));
        store.Save(new BodyProportionPreset("Other body", "male-warrior", new Dictionary<string, double> { ["chest"] = 10 },
            true, true, DateTimeOffset.Now));
        var loaded = store.Load("female-warrior");
        Assert(loaded is [{ Name: "My Slayer" } preset] && preset.Settings.Count == 2 && preset.Settings["thighs"] == 60 &&
               preset.Follow == new BodyProportionFollow(true, false),
            "a preset was not saved trimmed, limited to its sliders and with its follow options");
        Assert(store.Load().Count == 2, "presets of other bodies were lost");
        store.Save(saved with { Settings = new Dictionary<string, double> { ["chest"] = 45 }, Motion = new(130, 85) });
        Assert(store.Load("female-warrior") is [{ Motion: { Chest: 130, Hips: 85 } } updated] && updated.Settings["chest"] == 45,
            "saving under the same name did not replace the preset");
        store.Delete(saved);
        Assert(store.Load("female-warrior").Count == 0, "deleting a preset left it behind");
    }

    private static void TestBodyAreas()
    {
        // A tiny female warrior mesh: a vertex on the chest, one on the left thigh and one on the foot.
        var glb = BuildMesh(
            [("bip001-pelvis", new(0, 0.734f, 0)), ("bip001-spine", new(0, 0.80f, 0)), ("bip001-spine2", new(0.02f, 0.90f, 0)),
             ("bip001-head", new(0, 1.152f, 0)), ("bip001-l-thigh", new(0, 0.734f, -0.06f)), ("bip001-l-calf", new(0, 0.40f, -0.06f)),
             ("bip001-l-foot", new(0, 0.07f, -0.06f))],
            [(new(0.10f, 0.948f, -0.044f), 2), (new(0, 0.55f, -0.12f), 4), (new(0.02f, 0.05f, -0.06f), 6)]);
        var model = BodyProportionEngine.Build(glb, default);
        Assert(model.Profile.Id == "female-warrior", $"the skeleton was detected as {model.Profile.Id}");
        Assert(model.AffectedZones.Contains("chest") && model.AffectedZones.Contains("thighs"), "chest and thighs are affected");
        foreach (var zone in model.Profile.Zones)
        {
            var single = new Dictionary<string, double> { [zone.Id] = 19 };
            var fixedPreset = BodyProportionEngine.Build(glb, default, settings: single);
            Assert(BodyProportionEngine.Apply(glb, fixedPreset, single).SequenceEqual(
                BodyProportionEngine.Apply(glb, model, single)), $"batch output differs for {zone.Id}");
        }

        var neutral = Positions(BodyProportionEngine.Apply(glb, model, new Dictionary<string, double> { ["chest"] = 0 }));
        var original = Positions(glb);
        Assert(neutral.SequenceEqual(original), "zero settings change nothing");

        var half = Positions(BodyProportionEngine.Apply(glb, model, new Dictionary<string, double> { ["chest"] = 50, ["thighs"] = 30 }));
        var full = Positions(BodyProportionEngine.Apply(glb, model, new Dictionary<string, double> { ["chest"] = 100, ["thighs"] = 60 }));
        Assert(full[0].X > original[0].X + 0.005f, "a bigger chest moves the chest forward");
        Assert(Vector3.Distance(full[1], original[1]) > 0.01f, "thicker thighs move the thigh outward");
        Assert(full[2] == original[2], "the foot does not move");
        for (var vertex = 0; vertex < 3; vertex++)
            Assert(Vector3.Distance(full[vertex] - original[vertex], (half[vertex] - original[vertex]) * 2) < 1e-5f,
                "offsets scale linearly with the setting");
        var clamped = Positions(BodyProportionEngine.Apply(glb, model, new Dictionary<string, double> { ["thighs"] = 1000 }));
        var maximum = Positions(BodyProportionEngine.Apply(glb, model, new Dictionary<string, double> { ["thighs"] = 60 }));
        Assert(clamped[1] == maximum[1], "settings are limited to the slider's range");
    }

    private static Vector3[] Positions(byte[] glb)
    {
        var jsonLength = BinaryPrimitives.ReadInt32LittleEndian(glb.AsSpan(12));
        var json = JsonNode.Parse(glb.AsSpan(20, jsonLength))!;
        var accessor = json["accessors"]![(int)json["meshes"]![0]!["primitives"]![0]!["attributes"]!["POSITION"]!]!;
        var view = json["bufferViews"]![(int)accessor["bufferView"]!]!;
        var bin = 20 + jsonLength + 8 + (int)view["byteOffset"]!;
        return Enumerable.Range(0, (int)accessor["count"]!).Select(vertex => new Vector3(
            BinaryPrimitives.ReadSingleLittleEndian(glb.AsSpan(bin + vertex * 12)),
            BinaryPrimitives.ReadSingleLittleEndian(glb.AsSpan(bin + vertex * 12 + 4)),
            BinaryPrimitives.ReadSingleLittleEndian(glb.AsSpan(bin + vertex * 12 + 8)))).ToArray();
    }

    /// <summary>A skinned triangle, optionally with a second material over it.</summary>
    internal static byte[] BuildMesh((string Name, Vector3 Position)[] bones, (Vector3 Position, int Bone)[] vertices,
        bool withSeatClothing = false, (int Parent, int Child)? parentLink = null)
    {
        var bin = new MemoryStream();
        var writer = new BinaryWriter(bin);
        foreach (var (_, rest) in bones.Select(bone => (bone.Name, bone.Position)))
            foreach (var value in new[] { 1f, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, -rest.X, -rest.Y, -rest.Z, 1 }) writer.Write(value);
        var positions = (int)bin.Length;
        foreach (var (position, _) in vertices) { writer.Write(position.X); writer.Write(position.Y); writer.Write(position.Z); }
        var joints = (int)bin.Length;
        foreach (var (_, bone) in vertices) { writer.Write((ushort)bone); writer.Write((ushort)0); writer.Write((ushort)0); writer.Write((ushort)0); }
        var weights = (int)bin.Length;
        foreach (var _ in vertices) { writer.Write(1f); writer.Write(0f); writer.Write(0f); writer.Write(0f); }
        var indices = (int)bin.Length;
        writer.Write((ushort)0); writer.Write((ushort)1); writer.Write((ushort)2); writer.Write((ushort)0);
        if (withSeatClothing)
        {
            writer.Write((ushort)3); writer.Write((ushort)4); writer.Write((ushort)5); writer.Write((ushort)0);
        }
        var length = (int)bin.Length;
        var nodes = new JsonArray(bones.Select(bone => (JsonNode)new JsonObject { ["name"] = bone.Name }).ToArray());
        if (parentLink is { } link) nodes[link.Parent]!["children"] = new JsonArray(link.Child);
        nodes.Add(new JsonObject { ["name"] = "mesh", ["mesh"] = 0, ["skin"] = 0 });
        JsonObject View(int offset, int size) => new() { ["buffer"] = 0, ["byteOffset"] = offset, ["byteLength"] = size };
        JsonObject Accessor(int view, int type, string shape, int count) => new() { ["bufferView"] = view, ["componentType"] = type, ["type"] = shape, ["count"] = count };
        var json = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0" },
            ["nodes"] = nodes,
            ["skins"] = new JsonArray(new JsonObject { ["joints"] = new JsonArray(Enumerable.Range(0, bones.Length).Select(i => (JsonNode)i).ToArray()), ["inverseBindMatrices"] = 0 }),
            ["meshes"] = new JsonArray(new JsonObject
            {
                ["name"] = "test_LOD0",
                ["primitives"] = new JsonArray(new JsonObject
                {
                    ["attributes"] = new JsonObject { ["POSITION"] = 1, ["JOINTS_0"] = 2, ["WEIGHTS_0"] = 3 },
                    ["indices"] = 4,
                }),
            }),
            ["buffers"] = new JsonArray(new JsonObject { ["byteLength"] = length }),
            ["bufferViews"] = new JsonArray(View(0, positions), View(positions, joints - positions), View(joints, weights - joints),
                View(weights, indices - weights), View(indices, length - indices)),
            ["accessors"] = new JsonArray(Accessor(0, 5126, "MAT4", bones.Length), Accessor(1, 5126, "VEC3", vertices.Length),
                Accessor(2, 5123, "VEC4", vertices.Length), Accessor(3, 5126, "VEC4", vertices.Length), Accessor(4, 5123, "SCALAR", 3)),
        };
        if (withSeatClothing)
        {
            json["materials"] = new JsonArray(new JsonObject { ["name"] = "pc_wr_f_av_basebody_lower_mi" },
                new JsonObject { ["name"] = "dress" });
            var primitives = json["meshes"]![0]!["primitives"]!.AsArray();
            primitives[0]!["material"] = 0;
            var garment = primitives[0]!.DeepClone();
            garment["material"] = 1;
            garment["indices"] = 5;
            primitives.Add(garment);
            var triangle = Accessor(4, 5123, "SCALAR", 3);
            triangle["byteOffset"] = 8;
            json["accessors"]!.AsArray().Add(triangle);
        }
        var jsonBytes = Encoding.UTF8.GetBytes(json.ToJsonString());
        var jsonPadded = (jsonBytes.Length + 3) & ~3;
        var binPadded = (length + 3) & ~3;
        var glb = new byte[12 + 8 + jsonPadded + 8 + binPadded];
        BinaryPrimitives.WriteUInt32LittleEndian(glb, 0x46546C67);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(8), (uint)glb.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(12), (uint)jsonPadded);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(16), 0x4E4F534A);
        jsonBytes.CopyTo(glb, 20);
        glb.AsSpan(20 + jsonBytes.Length, jsonPadded - jsonBytes.Length).Fill((byte)' ');
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(20 + jsonPadded), (uint)binPadded);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(24 + jsonPadded), 0x004E4942);
        bin.ToArray().CopyTo(glb, 28 + jsonPadded);
        return glb;
    }
}
