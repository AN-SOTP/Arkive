using System.Buffers.Binary;
using Arkive.Core.Assets;
using Arkive.Core.Particles;
using Arkive.Core.Physics;
using Arkive.Core.Packages;
using Arkive.Core.Validation;

namespace Arkive.Core.Meshes;

public sealed partial class SkeletalMeshStagedUpkService
{
    // Only the verified Wavewear 237a group. Don't accept export bytes, offsets, class names
    // or object references from a mod. Clone the game's existing, owned action/spring pair.
    internal async Task<(string File, string Hash, string Receipt, PackageImportsStagedUpkResult? Imports)> AddOutfitSpringsAsync(
        string input, string inputHash, string directory, OutfitMotion motion, CancellationToken token)
    {
        bool controlled = motion.ProbeMode == MotionProbeMode.Controlled;
        PackageImportsStagedUpkResult? imported = null;
        var oscillator = new PackageObjectReference([new("engine", "package", "core"), new("skelcontroloscillate", "class", "core")]);
        if (controlled)
        {
            imported = await BuildImportsAsync(new PackageImportsStagedUpkRequest(input, inputHash,
                Path.GetFileName(input), "pc_dl_av_237a", [oscillator], Path.Combine(directory, "driver"))
                { ExtraNames = OscillatorFields }, token).ConfigureAwait(false)
                ?? throw new InvalidDataException("Expected an unmodified Wavewear class table.");
            input = imported.OutputUpkPath;
            inputHash = imported.Manifest.OutputPackageSha256;
        }
        var c = _catalogReader.Read(input);
        var s = c.Summary;
        int count = s.ExportCount;
        const int width = 68, groupIndex = 11, actionIndex = 1, springIndex = 14;
        var helpers = motion.AnatomicalHelpers ? OutfitHelperRig.Tuned(motion.Independent) : controlled ? OutfitHelperRig.Controlled[..^1] :
            OutfitHelperRig.Profile(motion.StrongHelpers, motion.ProbeMode != MotionProbeMode.None);
        // First run the two independent oscillators, then their followers and the free probes.
        if (controlled) helpers = [new(OutfitHelperRig.ReferenceDriver, 0, 0, 0) { Number = 0 },
            helpers[3], helpers[4], helpers[5], helpers[0], helpers[1], helpers[2]];
        byte enabled = motion.ProbeMode == MotionProbeMode.Disabled ? (byte)0 : (byte)1;
        int added = 2 * helpers.Length;
        if (count != 87 || s.Generations.Count != 1 || s.Generations[0].ExportCount != count ||
            s.Generations[0].NetObjectCount != count || s.DependsOffset != s.ExportOffset + count * width ||
            s.HeaderSize != s.DependsOffset + count * 4 || s.ImportExportGuidsOffset != s.HeaderSize ||
            s.ThumbnailTableOffset != 0 || s.ImportGuidsCount != 0 || s.ExportGuidsCount != 0 ||
            s.CompressedChunks.Count == 0 || c.Exports.Any(e => e.NetObjectCounts.Count != 0) ||
            c.Assets[groupIndex - 1].ObjectName != OutfitMotionResolver.Hips ||
            c.Assets[actionIndex - 1].ClassName != "efactionskelcontrol" ||
            c.Assets[springIndex - 1].ClassName != "efskelcontrol_spring" ||
            c.Exports[actionIndex - 1].OuterIndex != groupIndex || c.Exports[springIndex - 1].OuterIndex != actionIndex ||
            await HashFileAsync(input, token).ConfigureAwait(false) != inputHash)
            throw new InvalidDataException("Unexpected Wavewear controller catalogue.");
        var original = await ReadLogicalAsync(s, token).ConfigureAwait(false);
        if (original.AsSpan(s.DependsOffset, count * 4).IndexOfAnyExcept((byte)0) >= 0)
            throw new InvalidDataException("Unexpected dependency map.");

        byte[] Bytes(int index)
        {
            var e = c.Exports[index - 1];
            var data = original.AsSpan(e.SerialOffset, e.SerialSize).ToArray();
            if (Int(data, 0) != index - 1 || ParticlePropertyStream.Read(data, c.Names) is null)
                throw new InvalidDataException("Expected properties-only controller exports with sequential net indices.");
            return data;
        }

        int end = checked(s.HeaderSize + added * (width + 4));
        using var image = new MemoryStream();
        image.Write(original);
        int Append(byte[] data)
        {
            while (image.Length % 4 != 0) image.WriteByte(0);
            int at = checked((int)image.Position);
            image.Write(data);
            return at;
        }
        var moved = new Dictionary<int, int>();
        int covered = c.Exports.Min(e => e.SerialOffset);
        // Import growth relocates whole actions, leaving at most an action's worth of padding.
        if (covered < s.HeaderSize || covered - s.HeaderSize >= (controlled ? 97 : 1))
            throw new InvalidDataException("Unexpected padding before action exports.");
        foreach (var export in c.Exports.Where(e => e.SerialOffset < end).OrderBy(e => e.SerialOffset))
        {
            var type = c.Assets[export.TableIndex - 1].ClassName;
            if (export.SerialOffset != covered || type != "efactionskelcontrol" &&
                !(controlled && type is "efdata_skelcontrolgroup" or "efskelcontrol_spring"))
                throw new InvalidDataException("Growing the controller table would overwrite an unknown export.");
            moved.Add(export.TableIndex, Append(Bytes(export.TableIndex)));
            covered += export.SerialSize;
        }
        if (covered < end) throw new InvalidDataException("Unexpected export table gap.");
        var group = Bytes(groupIndex);
        var list = Field(group, "skelcontrollist");
        if (ParticlePropertyStream.ReadObjectArray(group, list) is not [1, 2] || list.ValueOffset != 28)
            throw new InvalidDataException("Unexpected hip action order.");
        int after = list.ValueOffset + list.Size;
        var expanded = new byte[group.Length + added * 2];
        group.AsSpan(0, after).CopyTo(expanded);
        group.AsSpan(after).CopyTo(expanded.AsSpan(after + added * 2));
        Put(expanded, list.ValueOffset - 8, list.Size + added * 2);
        Put(expanded, list.ValueOffset, 2 + added / 2);
        var entries = new List<(int Template, int Owner, int Number, int Offset, byte[] Data, bool Driver)>();
        for (int j = 0; j < helpers.Length; j++)
        {
            var h = helpers[j];
            var bone = h.Reference(c);
            int action = count + 1 + 2 * j, spring = action + 1;
            Put(expanded, after + j * 4, action);
            var a = Bytes(actionIndex);
            Put(a, 0, action - 1);
            a[Field(a, "enable").ValueOffset] = motion.Independent != null && h.Travel == 0 ? (byte)0 : enabled;
            Put(a, Field(a, "skelcontrol").ValueOffset, spring);
            Bone(a, "affectbonename", bone);
            entries.Add((actionIndex, groupIndex, 901 + j, Append(a), a, false));
            if (controlled && j < 2)
            {
                var drive = Oscillator(c, spring - 1, bone, j == 0);
                entries.Add((springIndex, action, 901 + j, Append(drive), drive, true));
                continue;
            }

            var b = Bytes(springIndex);
            Put(b, 0, spring - 1);
            Bone(b, "controlname", bone);
            foreach (string axis in new[] { "brotatex", "brotatey", "brotatez" })
                b[Field(b, axis).ValueOffset] = 0;
            b[Field(b, "btranslatex").ValueOffset] = 1;
            Put(b, Field(b, "maxdisplacement").ValueOffset, BitConverter.SingleToInt32Bits(h.Travel));
            Put(b, Field(b, "springstiffness").ValueOffset, BitConverter.SingleToInt32Bits(h.Stiffness));
            Put(b, Field(b, "springdamping").ValueOffset, BitConverter.SingleToInt32Bits(h.Damping));
            entries.Add((springIndex, action, 901 + j, Append(b), b, false));
        }
        int groupOffset = Append(expanded);
        var output = image.ToArray();
        int Table(int i) => s.ExportOffset + width * (i - 1);
        foreach (var (i, at) in moved) Put(output, Table(i) + 36, at);
        Put(output, Table(groupIndex) + 32, expanded.Length);
        Put(output, Table(groupIndex) + 36, groupOffset);
        for (int j = 0; j < entries.Count; j++)
        {
            var entry = entries[j];
            int at = Table(count + j + 1);
            original.AsSpan(Table(entry.Template), width).CopyTo(output.AsSpan(at));
            if (entry.Driver)
            {
                Put(output, at, oscillator.FindImport(c) ?? throw new InvalidDataException("Missing oscillator class."));
                Put(output, at + 12, c.Names.Single(n => n.Value == oscillator.ObjectName).Index);
            }
            Put(output, at + 8, entry.Owner);
            Put(output, at + 16, entry.Number);
            Put(output, at + 32, entry.Data.Length);
            Put(output, at + 36, entry.Offset);
        }
        int depends = Table(count + added + 1);
        output.AsSpan(depends, (count + added) * 4).Clear();
        int flags = 16 + Int(original, 12);
        var changes = new List<long>();
        void Summary(int at, int expected, int value)
        {
            if (Int(original, at) != expected) throw new InvalidDataException("Unexpected package summary layout.");
            Put(output, at, value);
            changes.Add(at);
        }
        Summary(8, s.HeaderSize, end);
        Summary(flags + 12, count, count + added);
        Summary(flags + 28, s.DependsOffset, depends);
        Summary(flags + 32, s.HeaderSize, end);
        Summary(flags + 68, count, count + added);
        Summary(flags + 76, count, count + added);
        changes.AddRange(Steps(s.ExportOffset, end));

        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, Path.GetFileName(input));
        var build = await BuildCompressedAppendAsync(input, s, output, changes, path, token).ConfigureAwait(false);
        var result = _catalogReader.Read(path);
        if (PackageValidator.Validate(result.Summary).Any(issue => issue.Severity == ValidationSeverity.Error) ||
            !result.Names.SequenceEqual(c.Names) || !result.Imports.SequenceEqual(c.Imports) ||
            result.Exports.Count != count + added || result.Summary.Generations.Single().NetObjectCount != count + added)
            throw new InvalidDataException("Invalid staged controller package.");
        await VerifyPhysicalChunksAsync(input, path, result.Summary, build.Chunks, token).ConfigureAwait(false);
        var bytes = await ReadLogicalAsync(result.Summary, token).ConfigureAwait(false);
        if (!bytes.AsSpan().SequenceEqual(build.ExpectedLogical) ||
            await HashFileAsync(input, token).ConfigureAwait(false) != inputHash)
            throw new InvalidDataException("Controller package did not round-trip.");
        foreach (var e in c.Exports)
        {
            int i = e.TableIndex;
            var expected = i == groupIndex ? expanded.AsSpan() : original.AsSpan(e.SerialOffset, e.SerialSize);
            var actual = result.Exports[i - 1];
            int at = i == groupIndex ? groupOffset : moved.GetValueOrDefault(i, e.SerialOffset);
            if (!ExportsEquivalent(e with { SerialOffset = at, SerialSize = expected.Length }, actual) ||
                !expected.SequenceEqual(bytes.AsSpan(actual.SerialOffset, actual.SerialSize)))
                throw new InvalidDataException($"Controller growth unexpectedly changed export {i}.");
        }
        for (int j = 0; j < entries.Count; j++)
        {
            var entry = entries[j];
            var actual = result.Exports[count + j];
            if (actual.OuterIndex != entry.Owner || actual.ObjectName.Number != entry.Number ||
                actual.ClassIndex != (entry.Driver ? oscillator.FindImport(result) : c.Exports[entry.Template - 1].ClassIndex) ||
                !bytes.AsSpan(actual.SerialOffset, actual.SerialSize).SequenceEqual(entry.Data))
                throw new InvalidDataException("New action or spring has a bad owner, name or class.");
        }
        VerifyHelperSprings(result, bytes, helpers, enabled);
        var hash = await HashFileAsync(path, token).ConfigureAwait(false);
        var receipt = Path.Combine(directory, "arkive-extra-springs.json");
        await SaveJsonAtomicAsync(receipt, new { Input = inputHash, Output = hash, Moved = moved,
            Group = groupIndex, Added = added, Springs = helpers, Enabled = enabled }, token).ConfigureAwait(false);
        return (path, hash, receipt, imported);

        ParticleProperty Field(byte[] data, string key) =>
            ParticlePropertyStream.Read(data, c.Names)!.Single(p => p.Name == key);
        void Bone(byte[] data, string key, UnrealNameReference bone)
        {
            int at = Field(data, key).ValueOffset;
            Put(data, at, bone.Index);
            Put(data, at + 4, bone.Number);
        }
        static int Int(byte[] b, int at) => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(at));
        static void Put(byte[] b, int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(at), value);
    }

    private static readonly string[] OscillatorFields =
    [
        "boscillatetranslation", "brandomizeoscillatetranslationposition", "oscillatetranslationperiod",
        "oscillateperiod", "interptype", "abt_cubic", "brandomize", "period",
        "oscillatetranslationmin", "oscillatetranslationmax", "translationspacebonename"
    ];

    // Same property layout as 237C's translation driver, with a fixed interval instead of
    // random interpolation targets. Values are defined here, never copied in from a mod.
    private static byte[] Oscillator(AssetCatalog catalog, int net, UnrealNameReference bone, bool reference)
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        void Ref(UnrealNameReference n) { w.Write(n.Index); w.Write(n.Number); }
        void Name(string name) => Ref(new(catalog.Names.Single(n => n.Value == name).Index, 0));
        void Field(string name, string type, int size)
        {
            Name(name); Name(type); w.Write(size); w.Write(0);
        }
        void Flag(string key, bool value) { Field(key, "boolproperty", 0); w.Write(value); }
        void Endpoint(string name, float sign)
        {
            Field(name, "structproperty", 12); Name("vector");
            // Lateral on the spine, vertical on the unmodified skirt chain.
            w.Write(reference ? sign * OutfitHelperRig.StrokeCm : 0); w.Write(0f);
            w.Write(reference ? 0 : sign * OutfitHelperRig.StrokeCm);
        }
        w.Write(net);
        Flag("boscillatetranslation", true);
        Flag("brandomizeoscillatetranslationposition", false);
        Field("oscillatetranslationperiod", "structproperty", 101);
        Name("oscillateperiod");
        Field("interptype", "byteproperty", 8); Name("alphablendtype"); Name("abt_cubic");
        Flag("brandomize", false);
        Field("period", "floatproperty", 4); w.Write(OutfitHelperRig.PeriodSeconds);
        Name("none");
        Endpoint("oscillatetranslationmin", -1);
        Endpoint("oscillatetranslationmax", 1);
        Field("translationspacebonename", "nameproperty", 8); Ref(bone);
        Field("controlname", "nameproperty", 8); Ref(bone);
        Name("none");
        return stream.ToArray();
    }

    private static void VerifyHelperSprings(AssetCatalog c, byte[] data, OutfitHelperRig.Helper[] helpers, byte enabled)
    {
        byte[] Export(int index)
        {
            var e = c.Exports[index - 1];
            return data.AsSpan(e.SerialOffset, e.SerialSize).ToArray();
        }
        ParticleProperty Field(byte[] b, string key) =>
            (ParticlePropertyStream.Read(b, c.Names) ?? throw new InvalidDataException("Invalid property stream."))
                .Single(p => p.Name == key);
        string Name(byte[] b, string key)
        {
            var at = Field(b, key).ValueOffset;
            return new UnrealNameReference(BitConverter.ToInt32(b, at), BitConverter.ToInt32(b, at + 4)).Resolve(c.Names);
        }
        var group = Export(11);
        var list = ParticlePropertyStream.ReadObjectArray(group, Field(group, "skelcontrollist"));
        if (list is not [1, 2, ..] || !list.Skip(2).SequenceEqual(Enumerable.Range(0, helpers.Length).Select(j => 88 + j * 2)))
            throw new InvalidDataException("Invalid extended hip group.");
        foreach (var (index, spec) in list.Skip(2).Zip(helpers))
        {
            var a = Export(index);
            var b = Export(index + 1);
            float Value(string key) => BitConverter.ToSingle(b, Field(b, key).ValueOffset);
            var expected = helpers.Length == 6 && spec.Travel == 0 ? 0 : enabled;
            if (a[Field(a, "enable").ValueOffset] != expected || BitConverter.ToInt32(a, Field(a, "skelcontrol").ValueOffset) != index + 1 ||
                Name(a, "affectbonename") != spec.Name || Name(b, "controlname") != spec.Name)
                throw new InvalidDataException("Bad probe target.");
            if (helpers.Length == 7 && index is 88 or 90)
            {
                if (c.Assets[index].ClassName != "skelcontroloscillate" ||
                    b[Field(b, "boscillatetranslation").ValueOffset] != 1 ||
                    Field(b, "oscillatetranslationperiod").Child("period") is not { } period ||
                    BitConverter.ToSingle(b, period.ValueOffset) != OutfitHelperRig.PeriodSeconds)
                    throw new InvalidDataException("Invalid oscillator.");
                continue;
            }
            if (Value("maxdisplacement") != spec.Travel || Value("springstiffness") != spec.Stiffness ||
                Value("springdamping") != spec.Damping || b[Field(b, "blimitdisplacement").ValueOffset] != 1)
                throw new InvalidDataException("New spring did not resolve to the expected bone or settings.");
        }
    }
}
