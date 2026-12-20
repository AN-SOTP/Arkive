using System.Windows;
using Arkive.Core.Audio;

namespace Arkive.App;

public partial class MainWindow
{
    private sealed record GateFilter(int Gate, bool Hidden = false, bool Denouement = false, bool Legacy = false)
    {
        public override string ToString() => Gate == 0 ? "All gates" : Legacy ? $"Original gate {Gate}" : Denouement
            ? Hidden ? "G2 · Hard+" : "G2 · Solo / Normal" : $"Gate {Gate}";
    }

    private void ResetGateFilter()
    {
        var updating = _musicUpdating;
        _musicUpdating = true;
        try
        {
            var options = new List<GateFilter> { new(0) };
            var section = MusicSection.SelectedItem as string;
            _activityGroup = section is "Raids" or "Abyssal Dungeons" ? section : null;
            // Resolve the activity once when changing albums. Search, stage and favourite
            // filters must not remove gates or alter the order of an encounter.
            if (_music != null && (ActivityCollection || section == "All music") &&
                MusicAlbum.SelectedIndex > 0 && MusicAlbum.SelectedItem is string album)
            {
                var activity = SectionEntries().Where(e => e.Album == album && e.IsActivity).ToArray();
                _activityGroup ??= activity.FirstOrDefault()?.Group;
                foreach (var gate in activity.Where(e => e.Raid.Gate > 0).GroupBy(e => e.Raid.Gate).OrderBy(g => g.Key))
                {
                    bool split = gate.Key == 2 && gate.Any(e => e.Raid.Denouement);
                    options.Add(new(gate.Key, Denouement: split, Legacy: RaidMusic.IsLegacy(album)));
                    if (split) options.Add(new(gate.Key, true, true));
                }
            }
            if (!ActivityCollection) MusicStage.SelectedIndex = 0;
            MusicStage.Visibility = ActivityCollection ? Visibility.Visible : Visibility.Collapsed;
            MusicGate.ItemsSource = options;
            MusicGate.SelectedIndex = 0;
            MusicGate.Visibility = options.Count > 2 ? Visibility.Visible : Visibility.Collapsed;
            FitMusicFilters();
        }
        finally { _musicUpdating = updating; }
    }

    private bool HiddenRoute(MusicEntry item) => item.Raid is { Denouement: true, Gate: 2 } &&
        RaidMusic.InRoute(item, true) &&
        (MusicGate.SelectedItem is GateFilter { Hidden: true } || _searchedHardRoute == true || !RaidMusic.InRoute(item, false));

    private void UpdateGateButton()
    {
        if (SelectedMusic is not { Raid.Gate: > 0 } entry || !(ActivityCollection || _searchingGate))
        {
            MusicQueueGate.Visibility = Visibility.Collapsed;
            return;
        }
        MusicQueueGate.Visibility = Visibility.Visible;
        MusicQueueGate.Content = entry.Raid.Legacy ? $"+ Queue legacy G{entry.Raid.Gate}" :
            entry.Raid is { Denouement: true, Gate: 2 }
            ? HiddenRoute(entry) ? "+ Queue G2 · Hard+" : "+ Queue G2 · Solo / Normal" : $"+ Queue gate {entry.Raid.Gate}";
        MusicQueueGate.ToolTip = $"Append the gate listening arrangement from {entry.Album}, ignoring search and stage filters. " +
            (entry.Raid is { Denouement: true, Gate: 2 } ? "Solo / Normal ends at 2-1. Hard+ continues through 2-2 and 2-3. " : "") +
            "Uses Loop plays and turns off shuffle and single-track repeat.";
    }

    private void MusicQueueGate_Click(object sender, RoutedEventArgs e)
    {
        if (_music == null || SelectedMusic is not { } selected) return;
        bool hidden = HiddenRoute(selected);
        var gate = RaidMusic.GateQueue(_music.Entries, selected, hidden);
        if (gate.Count == 0)
        {
            MusicCount.Text = "No numbered, playable cues found for this gate. Queue individual clips instead.";
            return;
        }
        var plays = MusicPlays.SelectedItem is int times ? times : 1;
        BeforeQueueEdit();
        int first = _queue.Count;
        for (int i = 0; i < gate.Count; i++)
        {
            var item = gate[i];
            var version = RaidMusic.QueueVersion(item, i + 1 < gate.Count ? gate[i + 1] : null);
            _queue.Add(new(item, version, version.Loops ? plays : 1));
        }
        MusicJoin.IsChecked = true;
        MusicShuffle.IsChecked = false;
        if (MusicRepeat.SelectedIndex is 1 or 3) MusicRepeat.SelectedIndex = 0;
        SaveMusicQueue();
        ShowQueue(true);
        MusicQueue.SelectedIndex = first;
        MusicQueue.ScrollIntoView(_queue[first]);
        MusicPlayQueue.BringIntoView();
        var route = selected.Raid is { Denouement: true, Gate: 2 } ? hidden ? " (Hard+)" : " (Solo / Normal)" : "";
        var gateLabel = selected.Raid.Legacy ? "original gate" : "gate";
        MusicCount.Text = $"Added {gate.Count} cues for {gateLabel} {selected.Raid.Gate}{route}. " +
            (first == 0 ? "Choose Play queue to start." : "Double-click the selected queue entry to start this gate.");
    }

    private bool _joiningQueue;
    private MusicPick? _attemptedNext;

    private void MusicJoin_Click(object sender, RoutedEventArgs e) => InvalidateQueueJoin();

    private void InvalidateQueueJoin()
    {
        _attemptedNext = null;
        if (_joiningQueue) CancelPhase();
    }

    // Prepare just one upcoming cue. The audio provider owns the exact handoff frame.
    private void TryJoinNextCue(MusicTimeline music, int frame)
    {
        if (!RaidPlaying || PhasePending || _a >= 0 || _seeking || MusicJoin.IsChecked != true ||
            (_queueIndex < 0 && !_resumeQueueAt.HasValue) || _order.Count < 1 || MusicRepeat.SelectedIndex is 1 or 3 ||
            frame >= music.Frames || music.Frames - frame > 20 * music.Rate) return;
        var pick = QueueStep(1, false);
        if (pick == null || pick == _playing || !pick.Entry.IsActivity || pick == _attemptedNext) return;
        _attemptedNext = pick;
        _ = PreparePhaseAsync(pick, false, fromQueue: true);
    }
}
