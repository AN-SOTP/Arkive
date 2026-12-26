using System.IO;
using System.Windows;
using System.ComponentModel;
using Arkive.Core.Assets;
using Arkive.Core.Mods;

namespace Arkive.App;

public partial class MainWindow : Window
{
    private sealed class ModLibraryRow : INotifyPropertyChanged
    {
        public ModLibraryRow(ArkiveModStatus status, string filePath)
        {
            Status = status;
            FilePath = filePath;
        }

        public ArkiveModStatus Status { get; private set; }

        public void Commit(ArkiveModStatus status)
        {
            Status = status;
            _pending = null;
            _pendingSetting = null;
            PropertyChanged?.Invoke(this, new(string.Empty));
        }

        public ArkiveModLibraryEntry Entry => Status.Mod;

        public string FilePath { get; }

        public event PropertyChangedEventHandler? PropertyChanged;
        private ModSetting? _pendingSetting;
        public ModSetting Setting => _pendingSetting ?? ModSetting.From(Entry);
        public void Stage(ModSetting? setting)
        {
            _pendingSetting = setting;
            _pending = null;
            PropertyChanged?.Invoke(this, new(nameof(Enabled)));
            PropertyChanged?.Invoke(this, new(nameof(Priority)));
            PropertyChanged?.Invoke(this, new(nameof(Byline)));
            PropertyChanged?.Invoke(this, new(nameof(State)));
        }

        public bool Enabled => _pendingSetting?.Enabled ?? Entry.Enabled;

        public int Priority => _pendingSetting?.Priority ?? Entry.Priority;

        public string DisplayName => Entry.Manifest.Name;

        public string Version => Entry.Manifest.Version;

        public string Author => string.IsNullOrWhiteSpace(Entry.Manifest.Author) ? "—" : Entry.Manifest.Author!;

        /// <summary>The author as typed, empty when there is none (the list shows a dash).</summary>
        public string AuthorText => Entry.Manifest.Author ?? string.Empty;

        public string Byline => string.Join("  ·  ", new[] { Group?.Pack?.Name, AuthorText, $"Priority {Priority}" }
            .Where(value => !string.IsNullOrWhiteSpace(value)));

        public LibraryPicture? Picture { get; private set; }
        public System.Windows.Media.Imaging.BitmapSource? Artwork => Picture?.Image;
        public string? ArtworkSource => Picture?.Source;
        public bool HasArtwork => Artwork is not null;
        public bool HasCover => ArtworkSource == "Local cover";
        public void SetPicture(LibraryPicture? picture)
        {
            Picture = picture;
            PropertyChanged?.Invoke(this, new(nameof(Artwork)));
            PropertyChanged?.Invoke(this, new(nameof(ArtworkSource)));
            PropertyChanged?.Invoke(this, new(nameof(HasArtwork)));
        }

        public string AssetSummary
        {
            get
            {
                var counts = Entry.Manifest.Assets.GroupBy(asset => asset.Kind)
                    .OrderBy(group => group.Key)
                    .Select(group => $"{group.Count():N0} {KindLabel(group.Key, group.Count())}");
                if (Entry.Manifest.NightmareWarnings != null)
                    counts = counts.Append("Action archive");
                if (Entry.Manifest.GameData is { } data)
                    counts = counts.Append($"{data.Edits.Count:N0} table {(data.Edits.Count == 1 ? "cell" : "cells")}");
                if (Entry.Manifest.Looks is { } looks &&
                    looks.Edits.Select(edit => edit.Entry).Distinct(StringComparer.OrdinalIgnoreCase).Count() is var lookCount)
                    counts = counts.Append($"{lookCount:N0} item {(lookCount == 1 ? "look" : "looks")}");
                return string.Join(", ", counts);
            }
        }

        public string Packages => string.Join(", ", Entry.Manifest.Assets
            .Select(asset => asset.Target.PackageAlias)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(alias => alias, StringComparer.OrdinalIgnoreCase)
            .Concat(Entry.Manifest.GameData is null ? [] : ["Game tables (data2.lpk)"])
            .Concat(Entry.Manifest.NightmareWarnings is null ? [] : ["Actions (data3.lpk)"])
            .Concat(Entry.Manifest.Looks is null ? [] : ["Item looks (data4.lpk)"]));

        public bool AuthoringPending { get; init; }
        public IReadOnlyList<ModUpdateIssue> CheckedIssues { get; init; } = [];
        private IEnumerable<ModUpdateIssue> Findings => CheckedIssues.Where(i => i.Affects(Status));
        public bool NeedsGameUpdate => Enabled && Findings.Any(i => i.NeedsRebase);
        public bool NeedsAttention => Enabled && (Status.PartiallyApplied || Status.FileMissing || Findings.Any());
        public string StateDetails => string.Join("\n", new[] { State,
                NeedsGameUpdate ? "Rebase required for changed assets." : null,
                Status.PartiallyApplied ? $"{Status.InstalledCount:N0} of {Status.WinningCount:N0} active components installed. Missing: {Status.MissingComponents}" : null }
            .Where(line => line != null).Concat(Findings.Select(i => $"{i.Component}: {i.Reason}").Distinct().Take(6)));

        public string State => _pendingSetting is not null ? "Saving…" : !Enabled || Status.FileMissing ? Status.State :
            AuthoringPending || Status.ModifiedLocally ? "Unsaved edits" :
            Status.PartiallyApplied ? "Partially applied" : NeedsGameUpdate ? "Needs game update" :
            Status.TiedCount > 0 ? Status.State : Findings.Any(i => i.Blocked) ? "Needs review" :
            Findings.Any() && !Status.InGame ? "Needs reapplying" : Status.State;

        public bool PartiallyOverriddenPending => Status.OverriddenCount > 0 && State == "Ready to apply";

        public string Conflicts => Status.ConflictSummary;

        public string FileName => Entry.FileName;
        private string? _assetNames;
        public string AssetNames => _assetNames ??= string.Join('\n', Entry.Manifest.Assets.Select(
            a => $"{a.DisplayName} {a.Target.PackageAlias} {a.Target.ObjectName}"));

        public UnifiedPackageAssetKind? PrimaryKind => Entry.Manifest.Assets.FirstOrDefault()?.Kind;

        public string Origin => Entry.Origin switch
        {
            ArkiveModOrigin.Migrated => "Converted package project",
            ArkiveModOrigin.Created => "Created in Arkive",
            _ => "Imported",
        };

        public bool HasActiveAssets => Status.StillInGame;

        // Each row is a snapshot. Count a mod once even when it has edits and pending installs.
        private bool? _pending;
        public bool HasPendingChanges => _pending ??= Enabled
            ? AuthoringPending || Status.ModifiedLocally ||
              (!Status.InGame && Status.WinningCount > 0 && Status.TiedCount == 0)
            : HasActiveAssets;

        /// <summary>The pack this mod is listed under, or the run of mods outside packs it sits in.</summary>
        public ModListGroup Group { get; set; } = null!;

        private static string KindLabel(UnifiedPackageAssetKind kind, int count) =>
            count == 1 ? AssetTypes.For(kind).Singular : AssetTypes.For(kind).Plural;
    }

    private sealed class ModAssetRow
    {
        public ModAssetRow(ArkiveModAssetStatus status) => Status = status;

        public ArkiveModAssetStatus Status { get; }

        public string Kind => AssetTypes.For(Status.Asset.Kind).Title;
        public string FullDetails =>
            $"{Kind} · {DisplayName}\nObject: {ObjectName}\nSource UPK: {Package}\n" +
            (Route.Length == 0 ? "" : $"Change: {Route}\n") +
            $"Priority: {Resolution}\nSetup: {Setup} · Game: {InGame}" +
            (LocalChanges.Length == 0 ? "" : $"\n{LocalChanges}");

        public string DisplayName => Status.Asset.DisplayName;

        public string ObjectName => Status.Asset.Target.ObjectName;

        public string Package => $"{Status.Asset.Target.PackageAlias} ({Status.Asset.Target.PhysicalPackageName})";

        public string Resolution => Status.Outcome switch
        {
            ArkiveModAssetOutcome.Winning => Status.Competitor is null
                ? "Active"
                : $"Wins over {Status.Competitor.ModName} (priority {Status.Competitor.Priority:N0})",
            ArkiveModAssetOutcome.Overridden => Status.Competitor is null
                ? "Overridden"
                : $"Overridden by {Status.Competitor.ModName} (priority {Status.Competitor.Priority:N0})",
            ArkiveModAssetOutcome.Tied => Status.Competitor is null
                ? "Tied — set a priority"
                : $"Tied with {Status.Competitor.ModName} — set a priority",
            _ => "Mod disabled",
        };

        public string Setup => Status.Setup switch
        {
            ArkiveModSetupState.Ready => "Set up",
            ArkiveModSetupState.EditMissing => "Working copy missing — re-set up on apply",
            _ => "Not set up yet — happens on apply",
        };

        public string InGame => Status.InGame switch
        {
            true => "In game",
            false when Status.Outcome == ArkiveModAssetOutcome.Winning => "Not in game yet",
            _ => "—",
        };

        public string LocalChanges => Status.ModifiedLocally ? "Unsaved local changes" : string.Empty;

        public string Route => Status.Asset switch
        {
            { Texture: { } texture } => $"{texture.PixelFormat} {texture.Width}x{texture.Height}",
            { Mesh.ImportRoute: "TopologyReplacement" } => "Variable-size topology",
            { Mesh: not null } => "Same-size deformation",
            { Material: { } material } => $"{ChangedParameterCount(material):N0} changed parameter(s)",
            _ => string.Empty,
        };

        private static int ChangedParameterCount(ArkiveModMaterialData material) =>
            material.Scalars.Count(item => item.Changed) +
            material.Vectors.Count(item => item.Changed) +
            material.Textures.Count(item => item.Changed) +
            (material.Parent?.Changed == true ? 1 : 0);
    }

    /// <summary>
    /// A heading in the Mods list. For a pack it shows the pack's switch, name and state; consecutive mods outside packs
    /// share a group with no heading, so the list reads as before.
    /// </summary>
    private sealed class ModListGroup(ArkiveModPack? pack) : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public void NotifySelection()
        {
            PropertyChanged?.Invoke(this, new(nameof(OnState)));
            PropertyChanged?.Invoke(this, new(nameof(Summary)));
        }

        public ArkiveModPack? Pack { get; } = pack;

        public bool IsPack => Pack is not null;

        public List<ModLibraryRow> Rows { get; } = [];

        public string Title => Pack?.Name ?? string.Empty;

        /// <summary>On when every mod is on, off when none is, and part-way (shown as a filled box) otherwise.</summary>
        public bool? OnState => Rows.All(row => row.Enabled) ? true : Rows.Any(row => row.Enabled) ? null : false;

        public string Summary => Rows.Count(row => row.Enabled) switch
        {
            0 => $"Pack of {Rows.Count:N0} mods · all off",
            var on when on == Rows.Count => $"Pack of {Rows.Count:N0} mods · all on",
            var on => $"Pack of {Rows.Count:N0} mods · {on:N0} on",
        };

        /// <summary>Set when a mod of this pack changes the same assets as an enabled mod outside it.</summary>
        public string Warning
        {
            get;
            set
            {
                if (field == value) return;
                field = value;
                PropertyChanged?.Invoke(this, new(nameof(Warning)));
            }
        } = string.Empty;

        public bool IsExpanded { get; set; } = !(pack?.Collapsed ?? false);
    }

    private sealed class ModListGrouping : GroupDescription
    {
        public override object GroupNameFromItem(object item, int level, System.Globalization.CultureInfo culture) =>
            ((ModLibraryRow)item).Group;
    }

    /// <summary>A mod, or a pack counted as one, on one side of an overlap.</summary>
    private sealed record ModOverlapSide(string ModId, string ModName, int Priority, ArkiveModPack? Pack)
    {
        public string Label => Pack is null ? ModName : $"the {Pack.Name} pack";

        public string SentenceLabel => Pack is null ? ModName : $"The {Pack.Name} pack";
    }

    /// <summary>
    /// One line of the overlap warning above the Mods list. Mods of one pack that overlap the same mod share a line,
    /// so a pack reads as one switch here too; a tie is always about two single mods.
    /// </summary>
    private sealed record ModOverlapRow(ModOverlapSide Winner, ModOverlapSide Other, bool Tied, IReadOnlyList<string> SharedAssets)
    {
        public string Text => Tied
            ? $"{Winner.SentenceLabel} and {Other.Label} both change {AssetCount} and have the same priority " +
              $"({Winner.Priority:N0}). Choose which one wins before applying."
            : Winner.Priority == Other.Priority
                ? $"{Winner.SentenceLabel} and {Other.Label} both change {AssetCount}. {Winner.SentenceLabel} wins by save time."
                : Winner.Pack is null && Other.Pack is null
                    ? $"{Winner.SentenceLabel} and {Other.Label} both change {AssetCount}. {Winner.SentenceLabel} wins them " +
                      $"because its priority is higher ({Winner.Priority:N0} over {Other.Priority:N0})."
                    : $"{Winner.SentenceLabel} and {Other.Label} both change {AssetCount}. {Winner.SentenceLabel} wins them " +
                      "because it has the higher priority.";

        public string MakeOtherWinLabel => $"Make {Other.Label} win";

        public string MakeWinnerWinLabel => $"Make {Winner.Label} win";

        public Visibility TiedVisibility => Tied ? Visibility.Visible : Visibility.Collapsed;

        public string ToolTip => "Shared assets: " + string.Join(", ", SharedAssets.Take(12)) +
                                 (SharedAssets.Count > 12 ? $" and {SharedAssets.Count - 12:N0} more" : string.Empty);

        private string AssetCount => SharedAssets.Count == 1 ? "1 asset" : $"{SharedAssets.Count:N0} assets";
    }

    private sealed record ModConflictRow(ArkiveModPairConflict Conflict)
    {
        public string OtherMod => Conflict.OtherModName;

        public string OtherState => Conflict.OtherEnabled ? "Enabled" : "Disabled";

        public string OtherPriority => Conflict.OtherPriority.ToString("N0");

        public string SharedCount => Conflict.SharedObjects.Count.ToString("N0");

        public string Objects => string.Join(", ", Conflict.SharedObjects);

        public string Outcome => Conflict.Outcome;

        public string FullDetails =>
            $"{OtherMod} · {OtherState} · Priority: {OtherPriority}\nOutcome: {Outcome}\nShared assets ({SharedCount}): {Objects}";
    }

    private sealed record ModPlanRow(ArkiveModPackagePlan Plan)
    {
        public string Package => $"{Plan.PackageAlias} ({Plan.PhysicalPackageName})";

        public string Action => Plan.Describe;

        public string Contributors => Plan.Contributors.Count == 0
            ? "—"
            : string.Join(", ", Plan.Contributors.Select(item => item.IsDraft
                ? $"{item.ObjectName} (draft)"
                : $"{item.ObjectName} ← {item.ModName}"));

        public string Setup => Plan.Setups.Count == 0 ? "—" : $"{Plan.Setups.Count:N0} asset(s)";

        public string Reason => Plan.Reason;

        public string FullDetails =>
            $"{Package}\nAction: {Action}\nAssets and winning mods: {Contributors}\nSetup: {Setup}\nReason: {Reason}";
    }

    private static string? ExistingDirectory(string? path) =>
        !string.IsNullOrWhiteSpace(path) && Directory.Exists(path) ? Path.GetFullPath(path) : null;
}
