using System.Numerics;
using Arkive.Core.Particles;
using Arkive.Core.Physics;
using Arkive.Core.Proportions;

namespace Arkive.SmokeTests;

internal static class PhysicsSmokeTests
{
    public static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("physics: native outfit response is bounded and versioned separately from collision fitting", TestMotion),
        new("fits a body capsule to a reshaped body: grown all round, or moved toward a one-sided change", TestFit),
        new("writes a fitted capsule's radius and centre as same-size value patches", TestPatches),
        new("finds the physics asset each class's outfit pieces are worn with", TestTargets),
        new("keeps Match physics in an upscale mod's tags and marks physics mods as format 4", TestSettingsAndFormat),
        new("lets the most recently saved upscale's physics win at the same priority instead of blocking", TestPhysicsTie),
    ];

    private const float Radius = 10;

    // A pelvis capsule 10 cm round, its axis along the bone's Z, at the bone itself.
    private static PhysicsAssetReport Report() => new("x.upk", new string('0', 64),
        new AssetCatalogEntry(4, "pc_test_00_physics", "mesh.pc_test_00_physics", "physicsasset", AssetKind.PhysicsAsset, 100, 0),
        new string('0', 64),
        [
            new PhysicsShape(0, "bip001-pelvis", true, PhysicsShapeKind.Capsule, 0,
                new AssetCatalogEntry(5, "rb_bodysetup_0", "mesh.rb_bodysetup_0", "rb_bodysetup", AssetKind.Object, 636, 1000),
                new string('A', 64), Matrix4x4.Identity, Radius, 0, 245, 333),
            new PhysicsShape(1, "b_skirt_f_02", false, PhysicsShapeKind.Box, 0,
                new AssetCatalogEntry(6, "rb_bodysetup_1", "mesh.rb_bodysetup_1", "rb_bodysetup", AssetKind.Object, 636, 2000),
                new string('B', 64), Matrix4x4.Identity, 0, 0, 245, -1),
        ]);

    /// <summary>A ring of pelvis vertices around the capsule, each pushed out by <paramref name="push"/> (cm) at its angle.</summary>
    private static (byte[] Before, byte[] After) Ring(Func<float, float> push, string bone = "bip001-pelvis")
    {
        var before = new List<(Vector3, int)>();
        var after = new List<(Vector3, int)>();
        for (var step = 0; step < 48; step++)
        {
            var angle = step * MathF.Tau / 48;
            var radial = new Vector3(MathF.Cos(angle), MathF.Sin(angle), 0);
            // The game's bone space in cm; the GLB is (x, z, y) in metres.
            static Vector3 Glb(Vector3 game) => new Vector3(game.X, game.Z, game.Y) / 100;
            before.Add((Glb(radial * Radius), 0));
            after.Add((Glb(radial * (Radius + push(angle))), 0));
        }
        (string, Vector3)[] bones = [(bone, Vector3.Zero)];
        return (ProportionSmokeTests.BuildMesh(bones, [.. before]), ProportionSmokeTests.BuildMesh(bones, [.. after]));
    }

    private static void TestFit()
    {
        var uniform = new BodyPhysicsFitter(Report());
        var (before, after) = Ring(_ => 2);
        uniform.Add(before, after);
        var grown = uniform.Result().Shapes.Single();
        Assert(grown.Bone == "bip001-pelvis" && Math.Abs(grown.RadiusChange - 2) < 0.05f && grown.CentreShift.Length() < 0.05f,
            $"a body made 2 cm fuller all round grew its capsule by {grown.RadiusChange} and moved it {grown.CentreShift}");

        // Fuller only towards -Y (one side, as buttocks pushed back are): the capsule moves that way as well as growing.
        var oneSided = new BodyPhysicsFitter(Report());
        (before, after) = Ring(angle => MathF.Sin(angle) < 0 ? 3 * -MathF.Sin(angle) : 0);
        oneSided.Add(before, after);
        var moved = oneSided.Result().Shapes.Single();
        Assert(moved.ShiftY < -0.5f && Math.Abs(moved.ShiftX) < 0.1f && moved.RadiusChange > 0.3f,
            $"a one-sided change moved the capsule by {moved.CentreShift} and grew it by {moved.RadiusChange}");

        var unchanged = new BodyPhysicsFitter(Report());
        (before, _) = Ring(_ => 0);
        unchanged.Add(before, before);
        Assert(unchanged.Result().IsEmpty, "an unchanged body changed its physics");

        // Hair and hanging cloth collide with the body; they are not part of it.
        var hanging = new BodyPhysicsFitter(Report());
        (before, after) = Ring(_ => 2, "b_skirt_f_02");
        hanging.Add(before, after);
        Assert(hanging.Result().IsEmpty, "skirt vertices were fitted as the body");
    }

    private static void TestPatches()
    {
        var report = Report();
        var fit = new BodyPhysicsFit([new BodyPhysicsShapeChange("bip001-pelvis", PhysicsShapeKind.Capsule, 0, 2, 0, -1.5f, 0, 40)]);
        var patches = PhysicsAssets.Patches(report, fit);
        Assert(patches.Count == 2, $"{patches.Count} patches were written for one capsule");
        var radius = patches.Single(patch => patch.Property == "radius");
        var centre = patches.Single(patch => patch.Property == "tm");
        Assert(radius.ValueOffset == 333 && radius.Original.SequenceEqual([Radius]) && radius.Value.SequenceEqual([Radius + 2]) &&
               radius.ExportIndex == 5 && radius.SourceExportSha256 == new string('A', 64),
            "the radius patch does not write the grown radius into its body");
        // Each matrix row is stored with its fourth value first: the centre is floats 13 to 15.
        Assert(centre.ValueOffset == 245 + 13 * 4 && centre.Value.SequenceEqual([0, -1.5f, 0]), "the centre patch is not at the transform's last row");
        var shrink = new BodyPhysicsFit([new BodyPhysicsShapeChange("bip001-pelvis", PhysicsShapeKind.Capsule, 0, -9, 0, 0, 0, 40)]);
        Assert(PhysicsAssets.Patches(report, shrink).Single().Value[0] == Radius / 2, "a capsule was shrunk below half its radius");
        var bytes = new byte[636];
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(333), Radius);
        var written = ParticleEffects.ApplyPatches(bytes, [radius]);
        Assert(written.Length == bytes.Length && BinaryPrimitives.ReadSingleLittleEndian(written.AsSpan(333)) == Radius + 2,
            "the radius was not written in place");
    }

    private static void TestTargets()
    {
        Assert(BodyPhysicsTargets.ForPiece("pc_wr_f_av_226a_lower_sk") == new BodyPhysicsTarget("pc_wr_f_00", "pc_wr_f_00_physics") &&
               BodyPhysicsTargets.ForPiece("pc_wbk_f_00_upper_sk")?.ObjectName == "pc_wr_f_00_physics" &&
               BodyPhysicsTargets.ForPiece("pc_dl_av_151_upper_sk")?.ObjectName == "pc_dl_00_physics" &&
               BodyPhysicsTargets.ForPiece("pc_gn_f_av_120_lower_sk")?.ObjectName == "pc_gn_f_00_physics" &&
               BodyPhysicsTargets.ForPiece("pc_fbm_m_00_upper_sk")?.ObjectName == "pc_ft_m_00_physics" &&
               BodyPhysicsTargets.ForPiece("pc_dk_av_101_dress_sk")?.ObjectName == "pc_dk_00_physics" &&
               BodyPhysicsTargets.ForPiece("pc_sp_m_av_010_upper_sk")?.ObjectName == "pc_sp_m_00_physics",
            "a class's outfit pieces were matched to another class's physics");
        Assert(BodyPhysicsTargets.ForPiece("mn_cuas_01_sk") is null, "an NPC was given a player physics asset");
    }

    private static void TestMotion()
    {
        var response = new OutfitMotion(1.5f);
        var tuned = response with { Stiffness = 1.25f, Damping = .75f };
        Assert(tuned.Valid && tuned.Scale("springstiffness", 60) == 50 && tuned.Scale("springdamping", 4) == 3 &&
               tuned.Scale("maxdisplacement", 4) == 6 && !(tuned with { Damping = float.NaN }).Valid &&
               !(tuned with { Stiffness = 0 }).Valid, "invalid spring tuning or travel coupling");
        Assert(response.Valid && response.Scale("springstiffness", 60) == 40 &&
            response.Scale("maxdisplacement", 4) == 6, "incorrect spring settings");
        foreach (var invalid in new[] { float.NaN, float.PositiveInfinity, .49f, 1f, 2.01f })
            Assert(!new OutfitMotion(invalid).Valid, "accepted unsupported response");
        try
        {
            response.Scale("gravityscale", 1);
            throw new Exception("Allowed an unrelated property.");
        }
        catch (InvalidDataException) { }
        var fit = new BodyPhysicsFit([]) { Motion = response };
        Assert(!fit.IsEmpty, "discarded motion-only recipe");
        var target = new ArkiveModAssetTarget("pc_test", "example.upk", OutfitMotion.GroupClass,
            "control", 1, new string('0', 64), new string('1', 64));
        var asset = new ArkiveModFileAsset(new string('1', 32), UnifiedPackageAssetKind.PhysicsAsset, "Motion", target, [])
            { Physics = new ArkiveModPhysicsData(fit, []) };
        var manifest = ArkiveModAuthoringService.CreateManifest(new string('f', 32), new ArkiveModMetadata("test", "1"),
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch) with { Assets = [asset] };
        Assert(ArkiveModFileFormat.VersionFor(manifest) == 7, "motion must not be silently read by old clients");
        var advanced = manifest with { Assets = [asset with {
            Target = target with { ObjectName = OutfitMotionResolver.Hips },
            Physics = new ArkiveModPhysicsData(fit with { Motion = tuned }, []) }] };
        Assert(ArkiveModFileFormat.VersionFor(advanced) == 8, "advanced tuning needs a distinct format");
        var extra = asset with { Physics = new ArkiveModPhysicsData(fit with
            { Motion = response with { ExtraSprings = true } }, []) };
        var trial = manifest with { Assets = [extra] };
        Assert(ArkiveModFileFormat.VersionFor(trial) == 9, "helper rigs need a distinct format");
        Assert(ArkiveModFileService.ComputeContentSha256(asset) != ArkiveModFileService.ComputeContentSha256(extra),
            "helper controllers must not reuse a cached hip-only build");
        var helpers = OutfitMotionTransfer.HelperPreview().Springs;
        var strong = extra with { Physics = new ArkiveModPhysicsData(fit with
            { Motion = response with { ExtraSprings = true, StrongHelpers = true } }, []) };
        Assert(ArkiveModFileFormat.VersionFor(trial with { Assets = [strong] }) == 10 &&
            ArkiveModFileService.ComputeContentSha256(strong) != ArkiveModFileService.ComputeContentSha256(extra),
            "the stronger recipe must not reuse the previous helper build");
        Assert(!(response with { StrongHelpers = true }).Valid, "strong helpers require extra springs");
        var boosted = OutfitMotionTransfer.HelperPreview(true).Springs;
        var probes = extra with { Physics = new ArkiveModPhysicsData(fit with
            { Motion = response with { ExtraSprings = true, ProbeMode = MotionProbeMode.Active } }, []) };
        var frozen = probes with { Physics = new ArkiveModPhysicsData(fit with
            { Motion = response with { ExtraSprings = true, ProbeMode = MotionProbeMode.Disabled } }, []) };
        Assert(ArkiveModFileFormat.VersionFor(trial with { Assets = [probes] }) == 11 &&
            ArkiveModFileFormat.VersionFor(trial with { Assets = [frozen] }) == 11 &&
            new[] { extra, strong, probes, frozen }.Select(ArkiveModFileService.ComputeContentSha256).Distinct().Count() == 4 &&
            OutfitMotionTransfer.HelperPreview(probes: true).Springs.All(s => s.TravelCm == 10) &&
            !(response with { ProbeMode = MotionProbeMode.Active }).Valid,
            "marker controls must remain independently selectable and cacheable");
        var controlled = extra with { Physics = new ArkiveModPhysicsData(fit with
            { Motion = response with { ExtraSprings = true, ProbeMode = MotionProbeMode.Controlled } }, []) };
        var rig = OutfitMotionTransfer.ControlledPreview();
        Assert(ArkiveModFileFormat.VersionFor(trial with { Assets = [controlled] }) == 12 &&
            ArkiveModFileService.ComputeContentSha256(controlled) != ArkiveModFileService.ComputeContentSha256(probes) &&
            rig.Drivers is [{ Bone: "b_skirt_l_04", Axis: 0 }, { Bone: "bip001-spine_901", Axis: 2 }] &&
            rig.Springs.Count == 5 && rig.Springs.All(s => s.Bone != "bip001-spine_904") &&
            rig.Springs.Single(s => s.Bone == "bip001-spine_902").Stiffness >
                rig.Springs.Single(s => s.Bone == "bip001-spine_903").Stiffness,
            "controlled probes need distinct bindings, a passive reference and a separate cache key");
        var anatomical = extra with { Physics = new ArkiveModPhysicsData(fit with
            { Motion = response with { ExtraSprings = true, AnatomicalHelpers = true } }, []) };
        var wearable = OutfitMotionTransfer.HelperPreview(anatomical: true);
        var verified = wearable with { SupportsAnatomical = true };
        var bellyOnly = new BodyMotionSettings { Belly = 100 };
        var thighOnly = new BodyMotionSettings { Thighs = 200 };
        ArkiveModFileAsset Independent(BodyMotionSettings settings) => extra with
        {
            Physics = new ArkiveModPhysicsData(fit with { Motion = verified.Recipe(settings) }, [])
        };
        Assert(verified.Changed(bellyOnly) && !wearable.Changed(bellyOnly) &&
            verified.Recipe(bellyOnly) is { Valid: true, Response: 1, Independent: { Belly: 100, Thighs: 0 } } &&
            verified.Recipe(thighOnly) is { Valid: true, Response: 1, Independent: { Belly: 0, Thighs: 200 } } &&
            !verified.Recipe(new() { Thighs = 201 }).Valid && !verified.Recipe(new() { Belly = -1 }).Valid &&
            !verified.Recipe(new()).ExtraSprings && !wearable.Recipe(thighOnly).ExtraSprings &&
            ArkiveModFileFormat.VersionFor(trial with { Assets = [Independent(bellyOnly)] }) == 16 &&
            new[] { Independent(bellyOnly), Independent(thighOnly), anatomical }
                .Select(ArkiveModFileService.ComputeContentSha256).Distinct().Count() == 3,
            "independent motion must respect verified meshes, bounds, format and per-channel cache keys");
        var transplant = new ArkiveModFileAsset(new string('b', 32), UnifiedPackageAssetKind.SkeletalMesh,
            "Swimwear", target with { ObjectName = "pc_wr_f_av_142a_upper_sk" }, [])
            { Mesh = new ArkiveModMeshData("SwimwearBodyV1", null) };
        var pair = trial with { Assets = [transplant, anatomical] };
        var trousers = transplant with { Target = target with { ObjectName = "pc_wr_f_av_142a_lower_sk" } };
        var donorOnly = transplant with { Mesh = new ArkiveModMeshData("SwimwearNaturewearV1", null) };
        Assert(ArkiveModFileFormat.VersionFor(pair) == 15 &&
            ArkiveModFileFormat.VersionFor(pair with { Assets = [donorOnly] }) == 14 &&
            OutfitMotionTransfer.SavedHelpers(transplant, pair) is { Part: 1 } &&
            OutfitMotionTransfer.SavedHelpers(trousers, pair) is { Part: 0 } &&
            OutfitMotionTransfer.SavedHelpers(donorOnly, pair) is null &&
            OutfitMotionTransfer.SavedHelpers(transplant, manifest) is null,
            "Transplants must be versioned and apply the extra springs only to the lower mesh.");
        Assert(ArkiveModFileFormat.VersionFor(trial with { Assets = [anatomical] }) == 13 &&
            new[] { strong, controlled, anatomical }.Select(ArkiveModFileService.ComputeContentSha256).Distinct().Count() == 3 &&
            !(response with { AnatomicalHelpers = true }).Valid &&
            !(response with { ExtraSprings = true, AnatomicalHelpers = true, ProbeMode = MotionProbeMode.Active }).Valid &&
            !(response with { ExtraSprings = true, AnatomicalHelpers = true, StrongHelpers = true }).Valid &&
            wearable.Drivers.Count == 0 && wearable.Springs.Count == 6 &&
            wearable.Springs.Select(s => s.Bone).Distinct().Count() == 6 &&
            wearable.Springs.Chunk(2).All(pair => pair[0] with { Bone = pair[1].Bone } == pair[1]) &&
            rig.Drivers.All(d => d.PeriodSeconds == .65f),
            "marker-free paired helpers must be distinct from the controlled and strong recipes");
        Assert(helpers.Select(s => s.TravelCm).SequenceEqual(new[] { 3f, 2f, 2f }) &&
               boosted.Select(s => s.TravelCm).SequenceEqual(new[] { 4.2f, 4f, 4f }) &&
               boosted.Select((s, i) => s with { TravelCm = helpers[i].TravelCm }).SequenceEqual(helpers),
            "helper profiles must preserve the same bindings and stiffness");
        Assert(helpers.Count == 3 && helpers.Select(s => s.Bone).Distinct().Count() == 3 &&
               helpers.All(s => s.TranslateX && s.TranslateY && s.TranslateZ &&
                   !s.RotateX && !s.RotateY && !s.RotateZ && s.TravelCm is > 0 and <= 3),
            "expected three independent translation-only springs");
        foreach (int version in new[] { 8, 9 })
        {
            try
            {
                ArkiveModFileService.ValidateManifest(trial with { FormatVersion = version });
                throw new Exception("Allowed helper springs on an unsupported controller group.");
            }
            catch (ArkiveModRefusalException ex) when (ex.Code == "ARK053") { }
        }
        try
        {
            ArkiveModFileService.ValidateManifest(advanced with { FormatVersion = 7 });
            throw new Exception("Allowed tuned springs in an old response-only mod.");
        }
        catch (ArkiveModRefusalException ex) when (ex.Code == "ARK052") { }
        try
        {
            ArkiveModFileService.ValidateManifest(manifest with { FormatVersion = 4 });
            throw new Exception("Allowed motion in a legacy physics mod.");
        }
        catch (ArkiveModRefusalException ex) when (ex.Code == "ARK051") { }
    }

    private static void TestSettingsAndFormat()
    {
        var warrior = BodyProfiles.All.First(profile => profile.Id == "female-warrior");
        var settings = new BodyProportionModSettings(warrior, new Dictionary<string, double> { ["chest"] = 25 }, default, MatchPhysics: true);
        var tags = BodyProportionModTags.Write(settings);
        Assert(BodyProportionModTags.Read(tags, null) is { MatchPhysics: true } &&
               BodyProportionModTags.Read(BodyProportionModTags.Write(settings with { MatchPhysics = false }), null) is { MatchPhysics: false },
            "Match physics did not survive the mod's tags");
        Assert(BodyProportionModTags.Description(settings, ["pc_wr_f_av_226a_upper_sk"]).Contains("physics match", StringComparison.Ordinal),
            "the description does not say the physics match");
        var physics = new ArkiveModFileAsset("a", UnifiedPackageAssetKind.PhysicsAsset, "physics",
            new ArkiveModAssetTarget("pc_wr_f_00", "x.upk", "physicsasset", "pc_wr_f_00_physics", 1, new string('0', 64), new string('0', 64)), []);
        var manifest = ArkiveModAuthoringService.CreateManifest(new string('a', 32), new ArkiveModMetadata("m", "1.0.0"),
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow) with { Assets = [physics] };
        Assert(ArkiveModFileFormat.VersionFor(manifest) == ArkiveModFileFormat.PhysicsFormatVersion &&
               ArkiveModFileFormat.VersionFor(manifest with { Assets = [] }) == 1,
            "physics mods are not written as format 4");
    }

    private static void TestPhysicsTie()
    {
        ArkiveModLibraryEntry Mod(string name, int priority, DateTimeOffset saved, UnifiedPackageAssetKind kind)
        {
            var asset = new ArkiveModFileAsset("a", kind, name,
                new ArkiveModAssetTarget("pc_wr_f_00", "VC2N892NX2H00FGREHFEB00X.upk", kind == UnifiedPackageAssetKind.PhysicsAsset ? "physicsasset" : "skeletalmesh",
                    "pc_wr_f_00_physics", 2161, new string('0', 64), new string('0', 64)), []);
            var id = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(name))).ToLowerInvariant();
            var manifest = ArkiveModAuthoringService.CreateManifest(id, new ArkiveModMetadata(name, "1.0.0"), saved, saved) with { Assets = [asset] };
            return new ArkiveModLibraryEntry(id, name + ".arkive", "", 0, saved, true, priority, ArkiveModOrigin.Created, manifest, []);
        }
        var older = Mod("upscale 226a", 0, DateTimeOffset.UnixEpoch, UnifiedPackageAssetKind.PhysicsAsset);
        var newer = Mod("upscale 142c", 0, DateTimeOffset.UnixEpoch.AddDays(1), UnifiedPackageAssetKind.PhysicsAsset);
        var resolution = ArkiveModConflictResolver.Resolve([older, newer]);
        var target = resolution.Targets.Single();
        Assert(resolution.EnabledOverlaps() is [{ Tied: false }] &&
               resolution.ConflictsFor(older.ModId).Single().Outcome.Contains("save time", StringComparison.Ordinal),
            "the overlap warning disagrees with the physics winner");
        Assert(!target.IsBlockingTie && target.Winner?.ModId == newer.ModId, "two upscale mods' physics at one priority block each other");
        var higher = ArkiveModConflictResolver.Resolve([older with { Priority = 2 }, newer]).Targets.Single();
        Assert(higher.Winner?.ModId == older.ModId, "a higher priority no longer wins over a newer upscale's physics");
    }
}
