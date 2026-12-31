using Arkive.Core.Outfits;
using Arkive.Core.Skills;

namespace Arkive.SmokeTests;

internal static class OutfitLookSmokeTests
{
    public static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("reads an item look and changes, adds and checks its material slots", TestLookPatch),
        new("links a Swimwear item look only to its matching Naturewear motion group", TestMotionLink),
        new("writes item looks into data4.lpk and puts the game's file back byte for byte", TestLookArchive),
        new("resolves item looks between mods, notices a game update and rebases the mod", TestLookMods),
        new("post-patch repair restores only the missing outfit archive and rejects a stale review", TestLookRepair),
        new("points a swapped piece's look at the donor's materials and their dyed versions", TestSwapLooks),
        new("outfit swap previews missing colour variants and lost dye references without writing", TestSwapLookPreview),
        new("gives a swapped piece's colour variant look the donor's matching variant", TestSwapLookVariants),
        new("turns an outfit piece's options into item look changes and mesh links, and undoes them", TestPieceOptions),
        new("tells a picture that stores transparency from one that stores none", TestPngTransparency),
        new("finds a painting tool's texture set by its file endings and packs it the way an outfit material draws it", TestTextureSet),
        new("offers a spare material only when it is the same kind and its extra pictures can be switched off", TestSpareMaterialRules),
    ];

    private sealed class NoGame : IModDeploymentProcessGuard
    {
        public IReadOnlyList<string> FindBlockingProcesses() => [];
    }

    private const string UpperEntry = OutfitLooks.Folder + "EFDLItem_PC_T_Upper.PC_T_Upper.loa";
    private const string DonorEntry = OutfitLooks.Folder + "EFDLItem_PC_D_Upper.PC_D_Upper.loa";

    private static string Mat(string name) => $"MaterialInstanceConstant'{name.Split('_')[0]}_{name.Split('_')[1]}.Mat.{name}'";

    // A look laid out as the game's are: a header, the mesh, its materials, a few values, a setting per slot, the dyed
    // materials and a tail of flags.
    private static byte[] Look(string mesh, string[] materials, string[] dyes, int[]? settings = null)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        void Text(string text)
        {
            if (text.Length == 0) { writer.Write(0); return; }
            writer.Write(text.Length + 1);
            writer.Write(Encoding.ASCII.GetBytes(text));
            writer.Write((byte)0);
        }
        writer.Write(1f); writer.Write(26); writer.Write(0);
        Text(mesh.Replace("_SK", "") + ".look");
        foreach (var value in settings ?? [4, 0, 4, 4, 0, 0, 0, 0, 0, 0, 0, 0]) writer.Write(value);
        Text("None"); writer.Write(1); Text("CEFData_PartsMeshCuttingRule");
        for (var i = 0; i < 4; i++) writer.Write(0);
        Text($"SkeletalMesh'{mesh.Split('_')[0]}_{mesh.Split('_')[1]}.Mesh.{mesh}'");
        writer.Write(materials.Length);
        foreach (var material in materials) Text(material);
        foreach (var value in new[] { 0, 0, 0, 0, 0, 0, 0, 1, 0 }) writer.Write(value);
        writer.Write(1f); writer.Write(1f); writer.Write(0); writer.Write(0);
        writer.Write(materials.Length);
        foreach (var _ in materials) { Text("None"); writer.Write(new byte[16]); }
        writer.Write(dyes.Length);
        foreach (var dye in dyes) Text(dye);
        foreach (var value in new[] { 1, 1, 1, 0, 1, 1, 1, 0 }) writer.Write(value);
        writer.Write(new byte[80]);
        writer.Flush();
        return stream.ToArray();
    }

    private static byte[] TargetUpper(string extra = "") => Look("PC_T_Upper_SK",
        [Mat("PC_T_Upper_MI"), Mat("PC_T_Upper1_MI" + extra), Mat("PC_B_Base_Upper_MI")],
        [Mat("PC_T_Upper_MI_DYE"), Mat("PC_T_Upper1_MI_DYE"), ""]);

    private static byte[] DonorUpper() => Look("PC_D_Upper_SK",
        [Mat("PC_D_Upper_MI"), Mat("PC_D_Upper1_MI"), Mat("PC_C_Base_Upper_MI")],
        [Mat("PC_D_Upper_MI_DYE"), "", Mat("PC_C_Base_Upper_MI")]);

    private static void TestMotionLink()
    {
        foreach (var part in new[] { "Upper", "Lower" })
        {
            var target = $"PC_WR_F_AV_142A_{part}";
            var entry = $"{OutfitLooks.Folder}EFDLItem_{target}.{target}.loa";
            var material = Mat(target + "_MI");
            var bytes = Look(target + "_SK", [material], [material]);
            var controller = $"EFData_SkelControlGroup'PC_WR_F_AV_237B.Mesh.PC_WR_F_AV_237B_{part}_SkelControl'";
            var edit = new OutfitLookEdit(entry, OutfitLooks.ControllerSlot, controller, "", "", "");
            var output = OutfitLooks.Patch(entry, bytes, [edit]);
            var read = OutfitLooks.Read(entry, output);
            Assert(read?.Controller == controller && read.Materials.Single() == material && read.DyeMaterials.Single() == material &&
                output.Length == bytes.Length + controller.Length + 1 && !edit.Added, "motion link preserved both material lists");
            Refused(() => OutfitLooks.Patch(entry, output, [edit]), "overwriting an existing controller");
            Refused(() => OutfitLooks.Patch(entry, bytes, [edit with { Material = controller.Replace("237B", "237A") }]),
                "unverified donor");
            Refused(() => OutfitLooks.Patch(entry, TargetUpper(), [edit]), "unrelated mesh");
        }
    }

    private static void TestLookPatch()
    {
        var bytes = TargetUpper();
        var look = OutfitLooks.Read(UpperEntry, bytes) ?? throw new InvalidOperationException("The look was not read.");
        Assert(OutfitLooks.ObjectName(look.Mesh) == "PC_T_Upper_SK" && look.Materials.Count == 3 && look.DyeMaterials[2] == "",
            "the look's mesh, materials and empty dyed entry are read");
        var edits = new[]
        {
            new OutfitLookEdit(UpperEntry, 1, Mat("PC_D_Upper_MI"), Mat("PC_D_Upper_MI_DYE"), look.Materials[1], look.DyeMaterials[1]),
            new OutfitLookEdit(UpperEntry, 3, Mat("PC_D_Upper1_MI"), Mat("PC_D_Upper1_MI"), null, null),
            new OutfitLookEdit(UpperEntry, 4, Mat("PC_C_Base_Lower_MI"), Mat("PC_C_Base_Lower_MI"), null, null),
        };
        var patched = OutfitLooks.Patch(UpperEntry, bytes, edits);
        var read = OutfitLooks.Read(UpperEntry, patched) ?? throw new InvalidOperationException("The changed look was not read.");
        Assert(read.Materials.Count == 5 && read.DyeMaterials.Count == 5 && read.Materials[0] == look.Materials[0] &&
               read.Materials[1] == Mat("PC_D_Upper_MI") && read.DyeMaterials[1] == Mat("PC_D_Upper_MI_DYE") &&
               read.Materials[2] == look.Materials[2] && read.Materials[4] == Mat("PC_C_Base_Lower_MI"),
            "the slot is changed and two slots are added after the look's own: " + string.Join(", ", read.Materials));
        Assert(patched.AsSpan(patched.Length - 112).SequenceEqual(bytes.AsSpan(bytes.Length - 112)) &&
               patched.AsSpan(0, 180).SequenceEqual(bytes.AsSpan(0, 180)), "the look before its materials and after its dyed list is unchanged");
        // Putting the slot back and taking the added ones away is the game's look again, byte for byte (no added slots).
        var back = OutfitLooks.Patch(UpperEntry, bytes, [edits[0]]);
        Assert(OutfitLooks.Patch(UpperEntry, back, [edits[0] with
               {
                   Material = look.Materials[1], DyeMaterial = look.DyeMaterials[1], OriginalMaterial = edits[0].Material,
                   OriginalDyeMaterial = edits[0].DyeMaterial,
               }]).SequenceEqual(bytes), "changing a slot and back gives the game's look byte for byte");
        // The look's twelve settings are read, and changed together with a slot without moving anything else.
        Assert(look.Settings == "4 0 4 4 0 0 0 0 0 0 0 0", "the look's settings are read: " + look.Settings);
        var settings = new OutfitLookEdit(UpperEntry, OutfitLooks.SettingsSlot, OutfitLooks.HeadwearReplacingHair, "", look.Settings, "");
        var withSettings = OutfitLooks.Patch(UpperEntry, bytes, [settings, edits[0]]);
        var readSettings = OutfitLooks.Read(UpperEntry, withSettings) ?? throw new InvalidOperationException("The look with changed settings was not read.");
        Assert(readSettings.Settings == OutfitLooks.HeadwearReplacingHair && readSettings.Materials[1] == Mat("PC_D_Upper_MI") &&
               withSettings.Length == back.Length && settings is { Settings: true, Added: false },
            "the settings and a slot are changed in one write");
        Assert(OutfitLooks.Patch(UpperEntry, OutfitLooks.Patch(UpperEntry, bytes, [settings]),
                   [settings with { Material = look.Settings, OriginalMaterial = settings.Material }]).SequenceEqual(bytes),
            "changing the settings and back gives the game's look byte for byte");
        Refused(() => OutfitLooks.Patch(UpperEntry, bytes, [settings with { OriginalMaterial = "4 0 0 0 0 0 0 0 0 0 0 0" }]),
            "settings the game changed since the edit was made");
        Refused(() => OutfitLooks.Patch(UpperEntry, bytes, [settings with { Material = "1 2 3" }]), "settings that are not twelve numbers");
        // An item that cannot be dyed lists only empty dyed entries.
        var plain = Look("PC_T_Upper_SK", [Mat("PC_T_Upper_MI"), Mat("PC_B_Base_Upper_MI")], ["", ""]);
        var plainLook = OutfitLooks.Read(UpperEntry, plain) ?? throw new InvalidOperationException("A look that cannot be dyed was not read.");
        var plainPatched = OutfitLooks.Read(UpperEntry, OutfitLooks.Patch(UpperEntry, plain, [
            new OutfitLookEdit(UpperEntry, 0, Mat("PC_D_Upper_MI"), Mat("PC_D_Upper_MI_DYE"), plainLook.Materials[0], ""),
            new OutfitLookEdit(UpperEntry, 2, Mat("PC_D_Upper1_MI"), Mat("PC_D_Upper1_MI"), null, null)]))!;
        Assert(plainLook.DyeMaterials.All(dye => dye.Length == 0) && plainPatched.Materials.Count == 3 &&
               plainPatched.DyeMaterials[0] == Mat("PC_D_Upper_MI_DYE") && plainPatched.DyeMaterials[1] == "",
            "a look whose dyed entries are all empty is read and changed");
        var undyeable = Look("PC_T_Upper_SK", [Mat("PC_T_Upper_MI")], []);
        var undyeableLook = OutfitLooks.Read(UpperEntry, undyeable) ?? throw new InvalidOperationException("A look with no dyed list was not read.");
        var undyeablePatched = OutfitLooks.Patch(UpperEntry, undyeable, [
            new OutfitLookEdit(UpperEntry, 0, Mat("PC_D_Upper_MI"), Mat("PC_D_Upper_MI_DYE"), undyeableLook.Materials[0], ""),
            new OutfitLookEdit(UpperEntry, 1, Mat("PC_D_Upper1_MI"), Mat("PC_D_Upper1_MI"), null, null)]);
        Assert(undyeableLook.DyeMaterials.SequenceEqual([""]) && OutfitLooks.Read(UpperEntry, undyeablePatched) is { Materials.Count: 2 } read2 &&
               read2.DyeMaterials.All(dye => dye.Length == 0) && read2.Materials[0] == Mat("PC_D_Upper_MI"),
            "a look with no dyed list keeps none and still takes the outfit's materials");
        Refused(() => OutfitLooks.Patch(UpperEntry, TargetUpper("X"), [edits[0]]), "a slot the game changed since the edit was made");
        Refused(() => OutfitLooks.Patch(UpperEntry, bytes, [edits[2]]), "an added slot that does not follow on from the look's own");
        Refused(() => OutfitLooks.Patch(UpperEntry, bytes, [edits[0] with { Slot = 3 }]), "a slot the look does not have");
    }

    private static void TestLookArchive() => InWorkspace((efGame, data) =>
    {
        var path = Path.Combine(efGame, "data4.lpk");
        CreateArchive(path, TargetUpper());
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc));
        var original = File.ReadAllBytes(path);
        var archive = new OutfitLookArchive(efGame, data, new NoGame());
        var game = archive.GameLooks([UpperEntry])[UpperEntry];
        var edits = new[]
        {
            new OutfitLookEdit(UpperEntry, 1, Mat("PC_D_Upper_MI"), Mat("PC_D_Upper_MI_DYE"), game.Materials[1], game.DyeMaterials[1]),
            new OutfitLookEdit(UpperEntry, 3, Mat("PC_D_Upper1_MI"), Mat("PC_D_Upper1_MI"), null, null),
        };
        archive.WriteAsync(edits).GetAwaiter().GetResult();
        Assert(!File.ReadAllBytes(path).SequenceEqual(original) && LiveLook(path).Materials[1] == Mat("PC_D_Upper_MI") &&
               LiveLook(path).Materials.Count == 4, "the changed look is in data4.lpk");
        Assert(archive.GameLooks([UpperEntry])[UpperEntry].Materials.SequenceEqual(game.Materials) && archive.Current().Count == 2,
            "the game's own looks are still read from Arkive's copy, and the changes are recorded");
        using (var other = File.OpenRead(path))
            Assert(LostArkDataArchive.Read(other, LostArkDataArchive.ReadEntries(other).Single(entry => entry.Path.EndsWith("Other.xml")))
                .SequenceEqual(Encoding.UTF8.GetBytes("<other/>")), "the other files in the archive are copied as they are");

        var record = Path.Combine(data, "outfit-looks", "state.json");
        File.Move(record, record + ".pending");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
        Assert(archive.Current().Count == 2, "a pending commit or timestamp change hid the item looks");
        archive.WriteAsync([]).GetAwaiter().GetResult();
        Assert(File.ReadAllBytes(path).SequenceEqual(original) &&
               File.GetLastWriteTimeUtc(path) == new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc) && archive.LoadState() is null,
            "writing no changes puts the game's data4.lpk back byte for byte, date included");

        // A game update writes a new data4.lpk over Arkive's: that is the game's own file now, and the stale copy goes.
        archive.WriteAsync(edits).GetAwaiter().GetResult();
        var backup = archive.LoadState()!.BackupPath;
        CreateArchive(path, TargetUpper("X"));
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 10, 20, 12, 0, 0, DateTimeKind.Utc));
        var updated = File.ReadAllBytes(path);
        Assert(archive.LoadState() is null && archive.Current().Count == 0, "the updated game file is not taken for Arkive's");
        Refused(() => archive.WriteAsync(edits).GetAwaiter().GetResult(), "a change made against the old game look");
        Assert(File.ReadAllBytes(path).SequenceEqual(updated) && !File.Exists(backup), "the refused write left the game's new file, and the old copy went");
        archive.WriteAsync([edits[1]]).GetAwaiter().GetResult();
        archive.WriteAsync([]).GetAwaiter().GetResult();
        Assert(File.ReadAllBytes(path).SequenceEqual(updated), "the updated game file is put back byte for byte too");
    });

    private static void TestLookMods() => InWorkspace((efGame, data) =>
    {
        var path = Path.Combine(efGame, "data4.lpk");
        CreateArchive(path, TargetUpper());
        var service = new OutfitLookModService(new OutfitLookArchive(efGame, data, new NoGame()));
        var game = service.Archive.GameLooks([UpperEntry])[UpperEntry];
        OutfitLookEdit Slot(int slot, string material) =>
            new(UpperEntry, slot, Mat(material), Mat(material + "_DYE"), game.Materials[slot], game.DyeMaterials[slot]);
        var swap = Mod("Swap", 0, [Slot(0, "PC_D_Upper_MI"), new OutfitLookEdit(UpperEntry, 3, Mat("PC_D_Upper1_MI"), Mat("PC_D_Upper1_MI"), null, null)]);
        var other = Mod("Other", 0, [Slot(1, "PC_E_Upper_MI")]);

        var tied = service.Plan([swap, other]);
        Assert(tied.Problems.Any(problem => problem.Contains("same priority", StringComparison.Ordinal)),
            "two mods changing one look at the same priority tie");
        var plan = service.Plan([swap with { Priority = 5 }, other]);
        Assert(plan.Problems.Count == 0 && plan.Changes && plan.Target.Count == 2 && plan.Resolution.Looks.Single().Others.Count == 1,
            "the higher priority mod gets the whole look");
        service.ApplyAsync(plan).GetAwaiter().GetResult();
        var resolution = OutfitLookResolution.Resolve([swap with { Priority = 5 }, other]);
        Assert(resolution.StatusFor(swap.ModId, service.Archive.Current()) is { Winning: 1, InGame: true } &&
               resolution.StatusFor(other.ModId, service.Archive.Current()) is { Overridden: 1 } &&
               !service.Plan([swap with { Priority = 5 }, other]).Changes, "the applied look shows in game and the plan has nothing left to do");

        // The game changes the look's second slot: the mod needs an update, which takes the new originals.
        CreateArchive(path, TargetUpper("X"));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
        var updated = service.Plan([swap]);
        Assert(updated.Problems.Count == 0 && updated.Changes, "a game update to a slot the mod leaves alone needs no update");
        var stale = service.Plan([other]);
        Assert(stale.ModsNeedingUpdate.SetEquals([other.ModId]), "a game update to a slot the mod changes is noticed");
        var rebased = service.Rebase(other);
        Assert(rebased.Updated == 1 && rebased.Looks!.Edits.Single() is { OriginalMaterial: var material, Material: var kept } &&
               material == Mat("PC_T_Upper1_MIX") && kept == Mat("PC_E_Upper_MI"), "the update keeps the mod's material on the new look");
        Assert(service.Plan([other with { Manifest = other.Manifest with { Looks = rebased.Looks } }]).Problems.Count == 0,
            "the updated mod plans cleanly");
        Assert(service.RestoreAsync().GetAwaiter().GetResult() == false, "nothing is restored when the game wrote its own file");
    });

    private static void TestLookRepair() => InWorkspace((efGame, data) =>
    {
        var path = Path.Combine(efGame, "data4.lpk");
        CreateArchive(path, TargetUpper());
        var packages = Path.Combine(efGame, "ReleasePC", "Packages");
        Directory.CreateDirectory(packages);
        var package = Path.Combine(packages, "material-instance.upk");
        WriteMaterialInstancePackage(package);
        var file = ArkiveModTestFixture.AuthorMaterialMod(data, package, "Mixed outfit", 0.8f, null);
        var manifest = ArkiveModFileService.ReadAsync(file).GetAwaiter().GetResult().Manifest;
        var edit = new OutfitLookEdit(UpperEntry, 0, Mat("PC_D_Upper_MI"), Mat("PC_D_Upper_MI_DYE"),
            Mat("PC_T_Upper_MI"), Mat("PC_T_Upper_MI_DYE"));
        ArkiveModFileService.RewriteManifestAsync(file, manifest with { Looks = new([edit]) }).GetAwaiter().GetResult();
        var env = ArkiveModTestFixture.CreateEnvironment(data);
        var mod = env.Library.ImportAsync(file).GetAwaiter().GetResult().Entry;
        env.Library.SetEnabledAsync(mod.ModId, true).GetAwaiter().GetResult();
        var service = new ArkiveModApplyService(
            ArkiveModTestFixture.Context(env, packages) with { GameDataRoot = data, GameProcessGuard = new NoGame() },
            ArkiveModTestFixture.CreateMaterializer(env), ArkiveModTestFixture.Composer());
        Assert(service.ApplyAsync().GetAwaiter().GetResult().Succeeded, "mixed outfit did not install");
        var installed = File.ReadAllBytes(package);
        CreateArchive(path, TargetUpper());
        var plan = service.CheckUpdateAsync().GetAwaiter().GetResult();
        var safe = ArkiveModApplyService.CompatibleRepairs(plan);
        Assert(safe.Packages.Single().PhysicalPackageName == "data4.lpk", "installed package was included in repair");
        // A second update changes only an unrelated slot. The edits still fit, but the review is stale.
        CreateArchive(path, TargetUpper("X"));
        var updated = File.ReadAllBytes(path);
        try
        {
            service.RepairAsync(safe.Fingerprint).GetAwaiter().GetResult();
            throw new InvalidOperationException("a changed archive was repaired without another review");
        }
        catch (ArkiveModRefusalException e) when (e.Code == "APL001") { }
        Assert(File.ReadAllBytes(path).SequenceEqual(updated), "stale review changed item looks");
        safe = ArkiveModApplyService.CompatibleRepairs(service.CheckUpdateAsync().GetAwaiter().GetResult());
        Assert(service.RepairAsync(safe.Fingerprint).GetAwaiter().GetResult().Succeeded &&
               File.ReadAllBytes(package).SequenceEqual(installed) && LiveLook(path).Materials[0] == edit.Material &&
               LiveLook(path).DyeMaterials[0] == edit.DyeMaterial && LiveLook(path).Materials[1] == Mat("PC_T_Upper1_MIX") &&
               service.CheckUpdateAsync().GetAwaiter().GetResult() is { CanApply: true, HasChanges: false },
            "archive repair failed to preserve the installed outfit or the new game slot");
    });

    private static void TestSwapLooks() => InWorkspace((efGame, data) =>
    {
        var path = Path.Combine(efGame, "data4.lpk");
        LostArkDataArchive.Create([new(UpperEntry, TargetUpper()), new(DonorEntry, DonorUpper())], path);
        var archive = new OutfitLookArchive(efGame, data, new NoGame());
        var notes = new List<string>();
        var edits = OutfitSwapLooks.Edits(archive, ["PC_D_Upper_SK"], [SwapPiece()], notes);
        Assert(edits.Count == 3 && notes.Count == 0, $"one slot changed and two added ({edits.Count}): {string.Join(" ", notes)}");
        Assert(edits[0] is { Slot: 0, Added: false } && edits[0].Material == Mat("PC_D_Upper_MI") && edits[0].DyeMaterial == Mat("PC_D_Upper_MI_DYE") &&
               edits[0].OriginalMaterial == Mat("PC_T_Upper_MI"), "the replaced slot takes the donor's material and its dyed version");
        Assert(edits[1] is { Slot: 3, Added: true } && edits[1].DyeMaterial == Mat("PC_D_Upper1_MI") &&
               edits[2] is { Slot: 4, Added: true } && edits[2].Material == Mat("PC_C_Base_Upper_MI"),
            "added slots follow the look's own, a material with no dyed version stands for it");
        archive.WriteAsync(edits).GetAwaiter().GetResult();
        Assert(LiveLook(path).Materials.Count == 5, "the swap's look changes write into data4.lpk");
    });

    private static void TestSwapLookPreview() => InWorkspace((efGame, data) =>
    {
        var path = Path.Combine(efGame, "data4.lpk");
        const string variant = OutfitLooks.Folder + "EFDLItem_PC_T-1_Upper.PC_T-1_Upper.loa";
        LostArkDataArchive.Create([
            new(UpperEntry, TargetUpper()), new(variant, TargetUpper()),
            new(DonorEntry, Look("PC_D_Upper_SK", [Mat("PC_D_Upper_MI"), Mat("PC_D_Upper1_MI")], ["", ""])),
        ], path);
        var before = File.ReadAllBytes(path);
        var notes = OutfitSwapLooks.Preview(new OutfitLookArchive(efGame, data, new NoGame()), ["PC_D_Upper_SK"], [SwapPiece()]);
        Assert(notes.Count(n => n.Contains("variant -1")) == 1 && notes.Any(n => n.Contains("lose a separate dye")),
            $"warn about fallback and lost dye before saving. {string.Join(" ", notes)}");
        Assert(before.SequenceEqual(File.ReadAllBytes(path)), "preview leaves the game archive alone");
        var other = Path.Combine(efGame, "other");
        Directory.CreateDirectory(other);
        LostArkDataArchive.Create([new(UpperEntry, Look("PC_T_Upper_SK",
            [Mat("PC_T_Upper_MI"), Mat("PC_T_Upper1_MI"), Mat("PC_B_Base_Upper_MI")], [])),
            new(DonorEntry, DonorUpper())], Path.Combine(other, "data4.lpk"));
        var plain = OutfitSwapLooks.Preview(new OutfitLookArchive(other, data, new NoGame()), ["PC_D_Upper_SK"], [SwapPiece()]);
        Assert(plain.Any(n => n.Contains("cannot store")) && plain.Any(n => n.Contains("0 of 2")) && plain.Any(n => n.Contains("Body skin uses 1")),
            $"a target with no dye list drops donor references. {string.Join(" ", plain)}");
        Assert(OutfitSwapLooks.Preview(null, [], []).Single().Contains("data4.lpk"), "missing archive is explained");
    });

    private static void TestSwapLookVariants() => InWorkspace((efGame, data) =>
    {
        var path = Path.Combine(efGame, "data4.lpk");
        const string targetVariant = OutfitLooks.Folder + "EFDLItem_PC_T-1_Upper.PC_T-1_Upper.loa";
        const string donorVariant = OutfitLooks.Folder + "EFDLItem_PC_D-1_Upper.PC_D-1_Upper.loa";
        // The -1 colour variants draw the same meshes with their own materials; another -1 piece has a mesh of its own.
        LostArkDataArchive.Create([
            new(UpperEntry, TargetUpper()), new(DonorEntry, DonorUpper()),
            new(targetVariant, Look("PC_T_Upper_SK", [Mat("PC_T-1_Upper_MI"), Mat("PC_T-1_Upper1_MI"), Mat("PC_B_Base_Upper_MI")],
                [Mat("PC_T-1_Upper_MI_DYE"), Mat("PC_T-1_Upper1_MI_DYE"), ""])),
            new(donorVariant, Look("PC_D_Upper_SK", [Mat("PC_D-1_Upper_MI"), Mat("PC_D-1_Upper1_MI"), Mat("PC_C_Base_Upper_MI")],
                [Mat("PC_D-1_Upper_MI_DYE"), "", Mat("PC_C_Base_Upper_MI")])),
            new(OutfitLooks.Folder + "EFDLItem_PC_T-1_Lower.PC_T-1_Lower.loa", Look("PC_T-1_Lower_SK", [Mat("PC_T-1_Lower_MI")], [Mat("PC_T-1_Lower_MI_DYE")])),
        ], path);
        var archive = new OutfitLookArchive(efGame, data, new NoGame());
        Assert(archive.GameLooks("PC_T_Upper_SK").Select(look => look.Entry).SequenceEqual([targetVariant, UpperEntry]),
            "the piece's own look and its variant on the same mesh are found, and the other variant mesh is not");
        Assert(OutfitLooks.Variant(targetVariant, "PC_T_Upper_SK") == "-1" && OutfitLooks.Variant(UpperEntry, "PC_T_Upper_SK") == "",
            "a look's variant is read from its name");
        Assert(OutfitLooks.PackageStem("pc_flm_hr_02_dress_sk_loc_int") == "pc_flm_hr_02" && OutfitLooks.PackageStem("PC_T_Upper_SK") == "PC_T" &&
               OutfitLooks.Variant(OutfitLooks.Folder + "EFDLItem_PC_FBM_HR_01-3_Upper.PC_FBM_HR_01-3_Upper.loa", "pc_fbm_hr_01_upper_sk_loc_int") == "-3",
            "the international client's _loc_int pieces are found by their item's package");
        var notes = new List<string>();
        var edits = OutfitSwapLooks.Edits(archive, ["PC_D_Upper_SK"], [SwapPiece()], notes);
        var variant = edits.Where(edit => edit.Entry == targetVariant).OrderBy(edit => edit.Slot).ToArray();
        Assert(edits.Count(edit => edit.Entry == UpperEntry) == 3 && variant.Length == 3 && notes.Count == 0,
            $"both looks of the mesh are changed ({edits.Count} slots): {string.Join(" ", notes)}");
        Assert(variant[0] is { Slot: 0 } && variant[0].Material == Mat("PC_D-1_Upper_MI") && variant[0].DyeMaterial == Mat("PC_D-1_Upper_MI_DYE") &&
               variant[0].OriginalMaterial == Mat("PC_T-1_Upper_MI"), "the variant's replaced slot takes the donor variant's material");
        Assert(variant[1] is { Slot: 3, Added: true } && variant[1].Material == Mat("PC_D-1_Upper1_MI") && variant[1].DyeMaterial == Mat("PC_D-1_Upper1_MI") &&
               variant[2] is { Slot: 4, Added: true } && variant[2].Material == Mat("PC_C_Base_Upper_MI"),
            "the variant's added slots take the donor variant's materials, the skin stays the donor's");
        archive.WriteAsync(edits).GetAwaiter().GetResult();
        using var stream = File.OpenRead(path);
        var entries = LostArkDataArchive.ReadEntries(stream);
        Assert(OutfitLooks.ForMesh(stream, entries, "PC_T_Upper_SK").All(look => look.Materials.Count == 5),
            "both looks of the mesh are written into data4.lpk");
    });

    private const string HeadEntry = OutfitLooks.Folder + "EFDLItem_PC_T_Head.PC_T_Head.loa";
    private const string OtherHeadEntry = OutfitLooks.Folder + "EFDLItem_PC_X_Head.PC_X_Head.loa";
    private const string HeadSlot = "MaterialInstanceConstant'mat.pc_t_head_mi'";

    private static void TestPieceOptions() => InWorkspace((efGame, data) =>
    {
        // A headwear worn over the hair, whose material another class's headwear draws too.
        int[] overHair = [3, 0, 8, 8, 0, 0, 0, 0, 0, 0, 0, 0];
        var path = Path.Combine(efGame, "data4.lpk");
        LostArkDataArchive.Create(
        [
            new(UpperEntry, TargetUpper()),
            new(HeadEntry, Look("PC_T_Head_SK", [Mat("PC_T_Head_MI")], [Mat("PC_T_Head_MI_DYE")], overHair)),
            new(OtherHeadEntry, Look("PC_X_Head_SK", [Mat("PC_T_Head_MI")], [Mat("PC_T_Head_MI_DYE")], overHair)),
        ], path);
        var archive = new OutfitLookArchive(efGame, data, new NoGame());
        var info = OutfitPieces.Describe(archive, "PC_T_Head_SK");
        Assert(info is { Headwear: true, GameTakesPlaceOfHair: false, Looks.Count: 1 }, "the headwear look is recognised as worn over the hair");
        Assert(!OutfitPieces.Describe(archive, "PC_T_Upper_SK").Headwear, "an upper body look is not headwear");
        Assert(archive.LooksDrawing("pc_t_head_mi").Count == 2 && archive.LooksDrawing("PC_T_Head_MI_DYE").Count == 2 &&
               archive.LooksDrawing("PC_T_Upper_MI").Count == 1 && archive.LooksDrawing("PC_S_Spare_MI").Count == 0,
            "the looks drawing a material are found, also through its dyed version, and a spare material has none");
        Assert(OutfitPieces.SlotObject(HeadSlot) == "pc_t_head_mi" && OutfitPieces.SlotObject(HeadSlot + ".001") == "pc_t_head_mi" &&
               OutfitPieces.IsBodySlot("MaterialInstanceConstant'mat.pc_wr_f_av_basebody_lower_mi'") && !OutfitPieces.IsBodySlot(HeadSlot),
            "slot names give their material, and body skin slots are told apart");

        var spare = new OutfitOwnMaterial(HeadSlot,
        [
            new PackageObjectLink("pc_s_spare", "package", "core"), new PackageObjectLink("Mat", "package", "core"),
            new PackageObjectLink("PC_S_Spare_MI", "materialinstanceconstant", "engine"),
        ]);
        Assert(spare.LookPath == "MaterialInstanceConstant'PC_S_SPARE.Mat.PC_S_Spare_MI'", "an own material is named as looks name materials");
        var piece = new OutfitPieceOptions("PC_T_Head_SK") { TakesPlaceOfHair = true, OwnMaterials = [spare] };
        var notes = new List<string>();
        var edits = OutfitPieces.LookEdits(archive, [piece, new OutfitPieceOptions("PC_T_Upper_SK") { TakesPlaceOfHair = true }], notes);
        Assert(edits.Count == 2 && edits.All(edit => edit.Entry == HeadEntry) &&
               edits.Single(edit => edit.Settings) is { Material: OutfitLooks.HeadwearReplacingHair, OriginalMaterial: "3 0 8 8 0 0 0 0 0 0 0 0" } &&
               edits.Single(edit => !edit.Settings) is { Slot: 0 } material && material.Material == spare.LookPath &&
               material.DyeMaterial == spare.LookPath && material.OriginalMaterial == Mat("PC_T_Head_MI") &&
               notes.Count == 1,
            "the options become one settings change and one material change on the piece's own look, and a look that is not headwear is left alone");
        archive.WriteAsync(edits).GetAwaiter().GetResult();
        using (var stream = File.OpenRead(path))
        {
            var entries = LostArkDataArchive.ReadEntries(stream);
            OutfitLook Live(string entry) => OutfitLooks.Read(entry, LostArkDataArchive.Read(stream, entries.Single(item => item.Path == entry)))!;
            Assert(Live(HeadEntry).Settings == OutfitLooks.HeadwearReplacingHair && Live(HeadEntry).Materials[0] == spare.LookPath &&
                   Live(OtherHeadEntry).Settings == "3 0 8 8 0 0 0 0 0 0 0 0" && Live(OtherHeadEntry).Materials[0] == Mat("PC_T_Head_MI"),
                "the piece's look is changed in data4.lpk and the other outfit's look is not");
        }
        Assert(OutfitPieces.LookEdits(archive, [piece], notes).Count == 2, "the changes are still made against the game's own looks");

        // A later save: an unrelated change stays, the options' earlier changes go, the new ones come in.
        var swap = new OutfitLookEdit(UpperEntry, 1, Mat("PC_D_Upper_MI"), Mat("PC_D_Upper_MI"), Mat("PC_T_Upper1_MI"), Mat("PC_T_Upper1_MI_DYE"));
        var hairOnly = OutfitPieces.LookEdits(archive, [piece with { OwnMaterials = [] }], notes);
        var merged = OutfitPieces.Merge(new ArkiveModLooks([swap, .. edits]), edits.Select(edit => edit.Key), hairOnly);
        Assert(merged is { Edits.Count: 2 } && merged.Edits.Contains(swap) && merged.Edits.Single(edit => edit.Settings).Entry == HeadEntry,
            "turning the own material off takes its look change out and keeps the others");
        Assert(OutfitPieces.Merge(new ArkiveModLooks(edits), edits.Select(edit => edit.Key), []) is null,
            "with every option off the mod has no look changes left");

        // The mesh: the link goes on the slot's material, once, and survives a re-export that drops it.
        var glb = PieceGlb("""{"name":"MaterialInstanceConstant'mat.pc_t_head_mi'","extras":{"arkiveMaterialSlot":0}},{"name":"MaterialInstanceConstant'mat.pc_b_base_upper_mi'"}""");
        Assert(OutfitPieces.MaterialNames(glb).SequenceEqual([HeadSlot, "MaterialInstanceConstant'mat.pc_b_base_upper_mi'"]), "the mesh's slots are read");
        var linked = OutfitPieces.LinkMaterials(glb, piece) ?? throw new InvalidOperationException("the own material was not linked");
        var used = SkeletalMeshMaterialReferences.ReadUsed(linked);
        Assert(used.Count == 1 && used[0].Material.Path == "pc_s_spare.Mat.PC_S_Spare_MI" && used[0].Replaces == HeadSlot,
            "the mesh draws the slot with the own material in the slot's place");
        Assert(OutfitPieces.MaterialNames(linked)[0] == OutfitPieces.LinkName(spare) &&
               OutfitPieces.LinkName(spare) == "MaterialInstanceConstant'pc_s_spare.Mat.PC_S_Spare_MI'",
            "the linked material is named after the own material, so the mesh no longer counts as drawing the game's slot");
        Assert(OutfitPieces.LinkMaterials(linked, piece) is null && OutfitPieces.LinkMaterials(glb, piece with { OwnMaterials = [] }) is null,
            "a linked mesh and a piece with no own materials are left as they are");
        Assert(OutfitPieces.DrawnSlots(glb).SetEquals([HeadSlot, "MaterialInstanceConstant'mat.pc_b_base_upper_mi'"]) &&
               OutfitPieces.DrawnSlots(linked, piece).Contains(HeadSlot) && !OutfitPieces.DrawnSlots(linked).Contains(HeadSlot),
            "the slots a mesh draws are read, a linked material counting as its slot");
        // A modelling tool keeps the material's new name and drops the link: the next save finds it by that name.
        var exported = PieceGlb("""{"name":"MaterialInstanceConstant'pc_s_spare.Mat.PC_S_Spare_MI'"},{"name":"MaterialInstanceConstant'mat.pc_b_base_upper_mi'"}""");
        var relinked = OutfitPieces.LinkMaterials(exported, piece) ?? throw new InvalidOperationException("the re-exported mesh was not linked again");
        Assert(SkeletalMeshMaterialReferences.ReadUsed(relinked) is [{ Replaces: HeadSlot }], "a re-exported mesh gets its link back");
        // Going back to the game's material undoes the link and the name.
        var undone = OutfitPieces.LinkMaterials(linked, piece with { OwnMaterials = [] }) ?? throw new InvalidOperationException("the link was not undone");
        Assert(SkeletalMeshMaterialReferences.ReadUsed(undone).Count == 0 && OutfitPieces.MaterialNames(undone)[0] == HeadSlot,
            "a slot that goes back to the game's material loses its link and gets its name back");
    });

    private static byte[] PieceGlb(string materials)
    {
        var json = Encoding.UTF8.GetBytes("{\"asset\":{\"version\":\"2.0\"},\"materials\":[" + materials +
                                          "],\"meshes\":[{\"primitives\":[{\"attributes\":{},\"material\":0},{\"attributes\":{},\"material\":1}]}]}");
        var padded = (json.Length + 3) & ~3;
        var glb = new byte[20 + padded];
        BinaryPrimitives.WriteUInt32LittleEndian(glb, 0x46546C67);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(8), (uint)glb.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(12), (uint)padded);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(16), 0x4E4F534A);
        json.CopyTo(glb, 20);
        glb.AsSpan(20 + json.Length).Fill((byte)' ');
        return glb;
    }

    private static void TestPngTransparency()
    {
        var folder = Path.Combine(Path.GetTempPath(), "arkive-png-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            // What Arkive writes always has an alpha channel.
            var rgba = Path.Combine(folder, "rgba.png");
            PngRgbaCodec.WriteAsync(rgba, new RgbaImage(2, 2, Enumerable.Repeat((byte)255, 16).ToArray())).GetAwaiter().GetResult();
            Assert(PngRgbaCodec.StoresTransparency(rgba), "a picture with an alpha channel stores transparency");
            // A painting tool's export with no alpha channel: colour type 2 (RGB), and the same with a transparent colour.
            var rgb = Path.Combine(folder, "rgb.png");
            File.WriteAllBytes(rgb, Png(2, []));
            Assert(!PngRgbaCodec.StoresTransparency(rgb), "a picture saved without an alpha channel stores none");
            Assert(PngRgbaCodec.ReadAsync(rgb).GetAwaiter().GetResult().Pixels.Where((_, index) => index % 4 == 3).All(alpha => alpha == 255),
                "and reads back solid everywhere");
            var keyed = Path.Combine(folder, "keyed.png");
            File.WriteAllBytes(keyed, Png(2, [("tRNS", new byte[] { 0, 0, 0, 0, 0, 0 })]));
            Assert(PngRgbaCodec.StoresTransparency(keyed), "a transparent colour counts as stored transparency");
            File.WriteAllBytes(Path.Combine(folder, "not.png"), [1, 2, 3]);
            Assert(!PngRgbaCodec.StoresTransparency(Path.Combine(folder, "not.png")), "a file that is not a PNG stores none");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static void TestTextureSet()
    {
        var folder = Path.Combine(Path.GetTempPath(), "arkive-set-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            static RgbaImage Flat(byte r, byte g, byte b, byte a = 255, int size = 4) =>
                new(size, size, Enumerable.Range(0, size * size).SelectMany(_ => new[] { r, g, b, a }).ToArray());
            void Save(string name, RgbaImage image) => PngRgbaCodec.WriteAsync(Path.Combine(folder, name), image).GetAwaiter().GetResult();
            Save("Suit_BaseColor.png", Flat(200, 100, 50));
            Save("Suit_Normal_OpenGL.png", Flat(128, 200, 255));
            Save("Suit_Roughness.png", Flat(90, 90, 90));
            Save("Suit_Metallic.png", Flat(255, 255, 255));
            Save("Suit_AO.png", Flat(155, 155, 155));
            Save("Other_BaseColor.png", Flat(1, 2, 3));
            Save("Suit_notes.png", Flat(9, 9, 9));
            var set = OutfitTextureSet.Detect(Path.Combine(folder, "Suit_Roughness.png"));
            Assert(Path.GetFileName(set.BaseColour) == "Suit_BaseColor.png" && Path.GetFileName(set.Normal) == "Suit_Normal_OpenGL.png" &&
                   Path.GetFileName(set.Roughness) == "Suit_Roughness.png" && Path.GetFileName(set.Metallic) == "Suit_Metallic.png" &&
                   Path.GetFileName(set.Occlusion) == "Suit_AO.png" && set.Opacity is null && set.NormalIsOpenGl,
                "picking any file of a set finds the others beside it by their endings, leaves other sets alone and notices an OpenGL normal map");
            Assert(OutfitTextureSet.Detect(Path.Combine(folder, "Suit_notes.png")) is { Normal: null } alone &&
                   Path.GetFileName(alone.BaseColour) == "Suit_notes.png",
                "a file with no known ending is taken as the base colour on its own");

            var colour = OutfitTextureSet.Colour(Flat(200, 100, 50), Flat(155, 155, 155), null, 0.5);
            Assert(colour.Pixels[..4].SequenceEqual(new byte[] { 161, 80, 40, 255 }),
                "the colour picture is the base colour darkened by half the occlusion, solid when the set has no opacity");
            Assert(OutfitTextureSet.Colour(Flat(200, 100, 50), null, Flat(7, 7, 7), 0.5).Pixels[..4].SequenceEqual(new byte[] { 200, 100, 50, 7 }),
                "the opacity picture goes into the colour picture's alpha");
            Assert(OutfitTextureSet.Normal(Flat(128, 200, 255), openGl: true).Pixels[1] == 55 &&
                   OutfitTextureSet.Normal(Flat(128, 200, 255), openGl: false).Pixels[1] == 200,
                "an OpenGL normal map has its green turned over, a DirectX one is kept");
            Assert(OutfitTextureSet.Combined(Flat(155, 155, 155), Flat(90, 90, 90), Flat(255, 255, 255), 0.5).Pixels[..4]
                       .SequenceEqual(new byte[] { 205, 90, 255, 255 }) &&
                   OutfitTextureSet.Combined(Flat(155, 155, 155), null, null).Pixels[..4].SequenceEqual(new byte[] { 155, 128, 0, 255 }),
                "the combined picture holds the occlusion's other half in red, roughness in green and metallic in blue, with plain values for missing files");
            var edge = new RgbaImage(8, 1, Enumerable.Range(0, 8).SelectMany(x => new[] { (byte)(x < 4 ? 0 : 255), (byte)0, (byte)0, (byte)255 }).ToArray());
            var soft = OutfitTextureSet.Soften(edge, 1.0);
            Assert(soft.Pixels[0] < 10 && soft.Pixels[3 * 4] is > 40 and < 127 && soft.Pixels[4 * 4] is > 128 and < 215 && soft.Pixels[7 * 4] > 245 &&
                   ReferenceEquals(OutfitTextureSet.Soften(edge, 0), edge),
                "softening spreads a hard edge over its neighbours and leaves the rest, and no softening changes nothing");

            Assert(OutfitTextureSetTargets.Stem("pc_wr_av_197_dress_orm") == "pc_wr_av_197_dress" && OutfitTextureSetTargets.Stem("pc_wr_av_197_dress_m") is null &&
                   OutfitTextureSetTargets.For("PC_WR_AV_197_Dress_D", ["pc_wr_av_197_dress_d", "pc_wr_av_197_dress_n", "pc_wr_av_197_head_orm"])
                       is { Colour: "pc_wr_av_197_dress_d", Normal: "pc_wr_av_197_dress_n", Combined: null, DyeMask: null },
                "a material's pictures in a mod are found by the name they share");
            Assert(OutfitSpareMaterials.Fit(Flat(1, 2, 3, 255, 16), 4, 4).Width == 16 && OutfitSpareMaterials.Fit(Flat(1, 2, 3, 255, 12), 4, 4).Width == 8 &&
                   OutfitSpareMaterials.Fit(Flat(1, 2, 3, 255, 2), 4, 4).Width == 4 && OutfitSpareMaterials.Off(2, 2).Pixels.All(value => value == 0),
                "a picture is sized to its game picture's size, twice it or four times it, never larger than it came, and an off picture is all zero");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static void TestSpareMaterialRules()
    {
        static OutfitMaterialKind Kind(string name, string parent, params string[] slots) =>
            new(name, parent, slots.Select(slot => new OutfitMaterialPicture(slot, $"{name}_{slot}")).ToArray());
        var own = Kind("own", "realpbr_avatarparts_msk", "texture_basecolor", "texture_normal", "texture_orm");
        Assert(OutfitSpareMaterials.Problem(own, Kind("spare", "RealPBR_AvatarParts_MSK", "texture_basecolor", "texture_normal", "texture_orm")) is null &&
               OutfitSpareMaterials.Problem(own, Kind("masked", "realpbr_avatarparts_msk", "texture_basecolor", "texture_normal", "texture_orm",
                   "texture_mask_variation", "texture_emissive")) is null,
            "a material of the same parent with a place for every picture can stand in, also with a part mask or a glow map to switch off");
        Assert(OutfitSpareMaterials.Problem(own, Kind("other", "pbr_base_msk", "texture_basecolor", "texture_normal", "texture_orm")) is not null &&
               OutfitSpareMaterials.Problem(own, Kind("short", "realpbr_avatarparts_msk", "texture_basecolor", "texture_normal")) is not null &&
               OutfitSpareMaterials.Problem(own, Kind("extra", "realpbr_avatarparts_msk", "texture_basecolor", "texture_normal", "texture_orm", "texture_flow")) is not null &&
               OutfitSpareMaterials.Problem(Kind("unknown", "", "texture_basecolor"), Kind("spare", "", "texture_basecolor")) is not null,
            "another kind of material, one missing a picture slot, one with an extra slot Arkive cannot switch off, and an unread parent cannot");
        var pictures = OutfitSpareMaterials.Pictures(own, Kind("masked", "realpbr_avatarparts_msk", "texture_basecolor", "texture_normal", "texture_orm", "texture_mask_variation"));
        Assert(pictures.Count == 4 && pictures.Single(picture => picture.Off) is { Slot: "texture_mask_variation", From: null } &&
               pictures.First() is { Picture: "masked_texture_basecolor", From: "own_texture_basecolor", Off: false },
            "each of the spare's pictures takes the outfit's picture of the same slot, and the part mask is switched off");
        Assert(OutfitSpareMaterials.ClassCode("pc_wr_f_av_213d_dress_sk") == "wr" && OutfitSpareMaterials.ClassCode("PC_DL_AV_213D_Dress_MI") == "dl" &&
               OutfitSpareMaterials.IsDyeTwin("pc_dl_av_213d_dress_mi_dye") && !OutfitSpareMaterials.IsDyeTwin("pc_dl_av_213d_dress_mi"),
            "an asset's class and a dyed twin are read from its name");
        OutfitSpareChoice Choice(string slot, bool spare, params string[] ownPictures) => new(slot,
            new OutfitMaterialKind(slot, "p", ownPictures.Select(picture => new OutfitMaterialPicture(picture, picture)).ToArray()),
            spare ? new OutfitMaterialAsset("p.upk", "p", 1, AssetKind.Material, "MaterialInstanceConstant", "spare", 0, 0) : null, null, null);
        var cloth = Choice("cloth", true, "shared_d", "cloth_n");
        var sheer = Choice("sheer", false, "shared_d", "sheer_n");
        Assert(OutfitSpareMaterials.PicturesLeaving([cloth], [cloth, sheer], new HashSet<string> { "cloth", "sheer" }).SetEquals(["cloth_n"]) &&
               OutfitSpareMaterials.PicturesLeaving([cloth], [cloth, sheer], new HashSet<string> { "cloth" }).SetEquals(["shared_d", "cloth_n"]),
            "a shared picture stays in the mod while the mesh still draws a slot that keeps the game's material, and leaves once it does not");
    }

    private static uint Crc(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    // A 2 by 2 PNG of the given colour type with 8 bits a channel, black, with extra chunks before its pixels.
    private static byte[] Png(byte colourType, (string Type, byte[] Data)[] extra)
    {
        using var stream = new MemoryStream();
        stream.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        void Chunk(string type, byte[] chunk)
        {
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(length, (uint)chunk.Length);
            stream.Write(length);
            var body = Encoding.ASCII.GetBytes(type).Concat(chunk).ToArray();
            stream.Write(body);
            BinaryPrimitives.WriteUInt32BigEndian(length, Crc(body));
            stream.Write(length);
        }
        Chunk("IHDR", [0, 0, 0, 2, 0, 0, 0, 2, 8, colourType, 0, 0, 0]);
        foreach (var (type, chunk) in extra) Chunk(type, chunk);
        using var packed = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(packed, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(new byte[2 * (1 + 2 * (colourType == 2 ? 3 : 4))]);
        Chunk("IDAT", packed.ToArray());
        Chunk("IEND", []);
        return stream.ToArray();
    }

    private static PackageObjectReference Reference(string package, string material) => new([
        new(package, "package", "core"), new("Mat", "package", "core"), new(material, "MaterialInstanceConstant", "engine")]);

    // The target's three slots; the swap draws its first with the donor's cloth and adds the donor's second cloth and skin.
    private static OutfitSwapLookPiece SwapPiece() => new("PC_T_Upper_SK", ["PC_T_Upper_MI", "PC_T_Upper1_MI", "PC_B_Base_Upper_MI"],
        new OutfitSwapMesh
        {
            Positions = [], Normals = [], Tangents = [], Uv0 = [], Uv1 = [], Colours = [], Joints = [], Weights = [],
            Sections = [new(0, []), new(2, []), new(3, []), new(4, [])],
            Materials = ["PC_D_Upper_MI", "PC_T_Upper1_MI", "PC_B_Base_Upper_MI", "PC_D_Upper1_MI", "PC_C_Base_Upper_MI"],
            BoneNames = [], BonePositions = [], BoneParents = [],
            MaterialReferences = new Dictionary<int, SkeletalMeshMaterialReference>
            {
                [0] = new(Reference("PC_D", "PC_D_Upper_MI"), "PC_T_Upper_MI"),
                [3] = new(Reference("PC_D", "PC_D_Upper1_MI"), null),
                [4] = new(Reference("PC_C", "PC_C_Base_Upper_MI"), null),
            },
        });

    private static void Refused(Action action, string what)
    {
        try
        {
            action();
        }
        catch (InvalidDataException)
        {
            return;
        }
        throw new InvalidOperationException($"Arkive did not refuse {what}.");
    }

    private static OutfitLook LiveLook(string path)
    {
        using var stream = File.OpenRead(path);
        var entry = LostArkDataArchive.ReadEntries(stream).Single(item => item.Path.Equals(UpperEntry, StringComparison.OrdinalIgnoreCase));
        return OutfitLooks.Read(entry.Path, LostArkDataArchive.Read(stream, entry))!;
    }

    private static void CreateArchive(string path, byte[] upper)
    {
        // The game writes a new file over the old one.
        File.Delete(path);
        LostArkDataArchive.Create([new("/EFGame_Extra/ClientData/Other.xml", Encoding.UTF8.GetBytes("<other/>")), new(UpperEntry, upper)], path);
    }

    private static ArkiveModLibraryEntry Mod(string name, int priority, IReadOnlyList<OutfitLookEdit> edits)
    {
        var id = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(name))).ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;
        var manifest = new ArkiveModFileManifest(ArkiveModFileFormat.FormatId, ArkiveModFileFormat.LooksFormatVersion, id, name, "1.0.0",
            null, null, null, [], ArkiveModBundleService.WesternGlobalProfile, now, now, "smoke", []) { Looks = new ArkiveModLooks(edits) };
        return new ArkiveModLibraryEntry(id, name + ".arkive", "", 0, now, true, priority, ArkiveModOrigin.Created, manifest, []);
    }

    private static void InWorkspace(Action<string, string> test)
    {
        var root = Path.Combine(Path.GetTempPath(), "arkive-looks-" + Guid.NewGuid().ToString("N"));
        var efGame = Path.Combine(root, "EFGame");
        var data = Path.Combine(root, "data");
        Directory.CreateDirectory(efGame);
        Directory.CreateDirectory(data);
        try
        {
            test(efGame, data);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
