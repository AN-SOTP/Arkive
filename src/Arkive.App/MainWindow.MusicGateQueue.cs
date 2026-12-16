using System.Windows;
using Arkive.Core.Audio;

namespace Arkive.App;

public partial class MainWindow
{
    private sealed record GateFilter(int Gate, bool Hidden = false)
    {
        public override string ToString() => Gate == 0 ? "All gates" : Hidden ? "Gate 2 + hidden" : $"Gate {Gate}";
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
                    options.Add(new(gate.Key));
                    if (gate.Any(e => e.Raid is { Denouement: true, Section: 5 })) options.Add(new(gate.Key, true));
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
        (MusicGate.SelectedItem is GateFilter { Hidden: true } || !RaidMusic.InRoute(item, false));

    private void UpdateGateButton()
    {
        if (SelectedMusic is not { Raid.Gate: > 0 } entry || !ActivityCollection)
        {
            MusicQueueGate.Visibility = Visibility.Collapsed;
            return;
        }
        MusicQueueGate.Visibility = Visibility.Visible;
        MusicQueueGate.Content = HiddenRoute(entry) ? "+ Queue hidden route" : $"+ Queue gate {entry.Raid.Gate}";
        MusicQueueGate.ToolTip = $"Append the full gate from {entry.Album} in estimated order, ignoring search and stage filters. " +
            "Omits skips, setup events and repeated cues. Uses Loop plays and turns off shuffle and single-track repeat.";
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
        int first = _queue.Count;
        foreach (var item in gate)
        {
            var version = item.Versions[0];
            _queue.Add(new(item, version, version.Loops ? plays : 1));
        }
        MusicJoin.IsChecked = true;
        MusicShuffle.IsChecked = false;
        if (MusicRepeat.SelectedIndex is 1 or 3) MusicRepeat.SelectedIndex = 0;
        SaveMusicQueue();
        MusicQueue.SelectedIndex = first;
        MusicQueue.ScrollIntoView(_queue[first]);
        MusicPlayQueue.BringIntoView();
        MusicCount.Text = $"Added {gate.Count} cues for gate {selected.Raid.Gate}{(hidden ? " including the hidden route" : "")}. " +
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
            _queueIndex < 0 || _order.Count < 2 || MusicRepeat.SelectedIndex is 1 or 3 ||
            frame >= music.Frames || music.Frames - frame > 20 * music.Rate) return;
        int next = _queueIndex + 1;
        if (next == _order.Count && MusicRepeat.SelectedIndex != 2) return;
        var pick = _order[next % _order.Count];
        if (!pick.Entry.IsActivity || ReferenceEquals(pick, _attemptedNext)) return;
        _attemptedNext = pick;
        _ = PreparePhaseAsync(pick, false, fromQueue: true);
    }
}
