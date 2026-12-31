using System.Security.Cryptography;
using System.Text.Json;
using Arkive.Core.Audio;
using Arkive.Core.GameData;
using Arkive.Core.LoginScreens;
using Arkive.Core.Mods;

namespace Arkive.Core.Tweaks;

public sealed record AudioLimitsState(bool Sliders, bool Mixer, bool Supported)
{
    public bool Installed => Sliders && Mixer;
    public bool HasChanges => Sliders || Mixer;
}

public sealed class TweakAudioLimits(ArkiveModLibrary library, string dataRoot, IModDeploymentProcessGuard guard)
{
    private const string LegacyModId = "0da6e79eb0864df19453cff8090ef3ac";
    private const string MixerName = "EMSFH0FGFGLDYV9YV2V21H.pck";
    private const string StockMixer = "75AEAA0AE1CE2FA055938A13AD62E38E935B95E1788994D09C4CEDABE3B66FC5";
    private const string ExtendedMixer = "79EC2D704F58AD9861C58E532AF415B7E8F78F9C9F1BD48165B477D52AB53BCF";
    private const string StockTable = "810F0CC887B12E4305D630DDBFD40BD445483EFFA6681A4BC7DDE2DECDB49293";
    private const string ExtendedTable = "F0A8C552593FD1642937723F78756334FA1F4442A85C1D433102825C6164A84E";

    // The same seven SystemOption rows can occur in different data2 archives.
    // Never use one build's output or rollback hash to verify another build.
    internal static string? ExtendedFor(string original) => original switch
    {
        StockTable => ExtendedTable,
        // Steam 27780391
        "DD5F316EE088755312B1ECCA376C396B755394EDAB3212566B97DFFC654AD638" =>
            "B5E9D5D3B0FFD68ADCA5204C94EABB227B39C3A3381943A2A73BFFEBA1563548",
        _ => null
    };

    private static readonly (int Key, string Bus, int[] Offsets)[] Channels =
    [
        (1002, "SystemVoice", [18520]),
        (1004, "UI", [14623, 16588, 17924, 18106, 18836, 18954, 19144, 19280]),
        (1006, "Music", [14403, 15933, 21662, 25476, 27715]),
        (1008, "Dialogue", [21112, 25897]),
        (1010, "Ambients", [13226]),
        (1012, "SFX", [3024, 4064, 6190, 6707, 7162, 7605, 10775, 12366, 12917, 14513,
                       17004, 17446, 19660, 20272, 20482, 20618, 20914]),
        (1028, "Jukebox", [24784])
    ];

    internal static IReadOnlyList<GameDataCellEdit> Limits { get; } = Channels.Select(channel =>
        new GameDataCellEdit("EFTable_SystemOption.db", "SystemOption",
            new Dictionary<string, JsonElement> { ["PrimaryKey"] = JsonSerializer.SerializeToElement(channel.Key) },
            "Max", JsonSerializer.SerializeToElement(140), JsonSerializer.SerializeToElement(100))).ToArray();

    internal static bool IsLegacyMod(ArkiveModFileManifest manifest) =>
        LegacyModId.Equals(manifest.ModId, StringComparison.OrdinalIgnoreCase) &&
        manifest is { Assets.Count: 0, Looks: null, NightmareWarnings: null, GameData: { } data } && IsPlayback(data.Edits);

    internal static bool IsLegacyInstall(GameDataArchiveState state) =>
        state.OriginalSha256 == StockTable && state.AppliedSha256 == ExtendedTable && IsPlayback(state.Edits);

    internal const string Conflict = "A game table mod changes the same playback limits. Remove Audio Limits in Customise → Tweaks or disable the conflicting mod.";

    private static readonly HashSet<string> LimitKeys = Limits.Select(edit => edit.CellKey).ToHashSet(StringComparer.Ordinal);
    internal static bool Overlaps(IEnumerable<GameDataCellEdit> edits) => edits.Any(edit => LimitKeys.Contains(edit.CellKey));

    private static bool IsPlayback(IReadOnlyList<GameDataCellEdit> edits) =>
        edits.Count == Limits.Count && Limits.All(limit => edits.Any(edit =>
            edit.CellKey == limit.CellKey && JsonElement.DeepEquals(edit.Value, limit.Value) &&
            JsonElement.DeepEquals(edit.Original, limit.Original)));

    private static string Hash(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    private static string MixerPath(string game) => Path.Combine(game, "ReleasePC", "WwiseAudioPackage", MixerName);

    public AudioLimitsState Inspect(ArkiveModLibraryManifest? manifest)
    {
        if (manifest?.GamePackagesDirectory is not { } packages ||
            LoginScreenService.EfGameFromPackages(packages) is not { } game)
            return new(false, false, false);

        var archive = new GameDataArchive(game, dataRoot, guard);
        var target = archive.Current();
        var path = MixerPath(game);
        var mixer = File.Exists(path) && new FileInfo(path).Length == 37060 ? Hash(path) : null;
        return new(target.AudioLimits, mixer == ExtendedMixer, mixer is StockMixer or ExtendedMixer);
    }

    public async Task ApplyAsync(bool install)
    {
        var manifest = await library.LoadAsync();
        if (manifest.GamePackagesDirectory is not { } packages ||
            LoginScreenService.EfGameFromPackages(packages) is not { } game)
            throw new InvalidOperationException("Choose the game's Packages folder first.");

        var archive = new GameDataArchive(game, dataRoot, guard);
        archive.RefuseWhileRunning();
        var path = MixerPath(game);
        var originalMix = Hash(path);
        if (originalMix is not (StockMixer or ExtendedMixer))
            throw new InvalidDataException("The game's mixer has changed. Audio Limits cannot safely replace it.");
        var state = archive.LoadState();
        var previous = state is null ? GameDataTarget.GameOwn :
            new GameDataTarget(state.Language, state.Edits) { AudioLimits = state.AudioLimits };
        // Steam can replace data2 while leaving the extended mixer in place.
        // Removing that half needs only the verified mixer and its original backup.
        if (!install && !previous.AudioLimits && originalMix == ExtendedMixer)
        {
            EnsureBackup(path, originalMix);
            ReplaceMixer(path, originalMix, StockMixer, archive);
            if (Hash(path) != StockMixer) throw new InvalidDataException("Mixer restoration verification failed.");
            return;
        }
        var originalTable = Hash(archive.ArchivePath);
        var stock = state?.OriginalSha256 ?? originalTable;
        if (ExtendedFor(stock) is not { } extended || (state != null && state.AppliedSha256 != originalTable))
            throw new InvalidDataException("This version of data2.lpk is not supported by Audio Limits. No changes were made.");
        if (install && (previous.Edits.Count != 0 || previous.Language != null ||
            manifest.Mods.Any(mod => mod.Enabled && mod.Manifest.GameData is not null)))
            throw new InvalidOperationException("Restore the language and disable and apply other game table mods before installing Audio Limits.");

        var targetMix = install ? ExtendedMixer : StockMixer;
        var targetTable = install ? extended : stock;
        if (originalMix != targetMix) EnsureBackup(path, originalMix);

        var changedTable = false;
        var changedMixer = false;
        try
        {
            if (previous.AudioLimits != install)
            {
                await archive.WriteAudioLimitsAsync(previous with { AudioLimits = install }, originalTable,
                    previous.Edits.Count == 0 && previous.Language == null ? targetTable : null);
                changedTable = true;
            }
            if (previous.Edits.Count == 0 && previous.Language == null && Hash(archive.ArchivePath) != targetTable)
                throw new InvalidDataException("Settings archive verification failed.");
            if (originalMix != targetMix)
            {
                ReplaceMixer(path, originalMix, targetMix, archive);
                changedMixer = true;
            }
            if (Hash(path) != targetMix) throw new InvalidDataException("Mixer verification failed.");
        }
        catch
        {
            try
            {
                if (changedMixer) ReplaceMixer(path, targetMix, originalMix, archive);
            }
            finally
            {
                if (changedTable) await archive.WriteAudioLimitsAsync(previous, archive.LoadState()?.AppliedSha256 ?? stock, originalTable);
            }
            throw;
        }
    }

    private string Backup => Path.Combine(dataRoot, "backups", "audio-limits", StockMixer, MixerName);

    private void EnsureBackup(string path, string current)
    {
        if (current == StockMixer && !File.Exists(Backup))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Backup)!);
            File.Copy(path, Backup);
        }
        if (!File.Exists(Backup) || Hash(Backup) != StockMixer)
            throw new InvalidDataException("The original mixer backup is missing or damaged.");
    }

    private void ReplaceMixer(string path, string current, string target, GameDataArchive archive)
    {
        var stage = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (target == StockMixer) File.Copy(Backup, stage);
            else File.WriteAllBytes(stage, ExtendMixer(Backup));
            if (Hash(stage) != target || Hash(path) != current)
                throw new InvalidDataException("Mixer verification failed before replacement.");
            archive.RefuseWhileRunning();
            File.Move(stage, path, true);
        }
        finally
        {
            File.Delete(stage);
        }
    }

    private static byte[] ExtendMixer(string path)
    {
        var package = WwisePackage.Read(path);
        if (package.Entries.Count != 1 || package.Entries[0] is not { DataOffset: 80, Size: 36976 } bank ||
            bank.Id != SoundCatalog.WwiseId("Init"))
            throw new InvalidDataException("Unexpected Init bank.");
        var bytes = WwiseAudioFile.ReadAll(path);
        foreach (var (_, bus, offsets) in Channels)
        foreach (var offset in offsets)
        {
            var curve = bytes.AsSpan(checked((int)bank.DataOffset + offset));
            if (BitConverter.ToUInt32(curve) != SoundCatalog.WwiseId(bus) ||
                curve[6] != 0 || curve[11] != 2 || BitConverter.ToUInt16(curve[12..]) != 2 ||
                BitConverter.ToSingle(curve[26..]) != 100 || BitConverter.ToSingle(curve[30..]) != 0)
                throw new InvalidDataException($"Unexpected {bus} mixer curve.");
            // Extend the original linear slope from (0, -1) through (100, 0).
            BitConverter.TryWriteBytes(curve[26..], 140f);
            BitConverter.TryWriteBytes(curve[30..], 0.4f);
        }
        return WwiseAudioFile.Scramble(bytes);
    }
}
