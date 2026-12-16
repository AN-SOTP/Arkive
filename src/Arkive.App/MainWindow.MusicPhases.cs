using System.Windows;
using Arkive.Core.Audio;

namespace Arkive.App;

public partial class MainWindow
{
    private sealed record PreparedPhase(MusicPick Pick, MusicTimeline Timeline, double[] Peaks, int Start,
        int Exit, bool Fade, double ReturnAt);

    private CancellationTokenSource? _phaseLoading;
    private PreparedPhase? _phase;
    private readonly Dictionary<uint, double> _phasePositions = [];
    private bool PhasePending => _phaseLoading != null || _phase != null;
    private bool RaidPlaying => _musicOutput != null && _playing?.Entry.IsActivity == true &&
        _musicActivity is "Playing" or "Paused";

    private bool CanEnterPhase(MusicPick pick) => RaidPlaying && pick.Entry.IsActivity &&
        pick.Version.Key != _playing!.Version.Key &&
        !(SameRecording(pick.Entry, _playing.Entry) && pick.Version == pick.Entry.Versions[0] && _playing.Version == _playing.Entry.Versions[0]) && (!PhasePending || _joiningQueue) && _a < 0 && !_seeking;

    // A playlist ID is meaningful for resuming a timed cue. Raw clips and controllers can have
    // several unrelated clocks, so they always start at the beginning.
    private static uint? PhaseId(MusicPick pick) =>
        pick.Version.PlaylistId ?? (pick.Version.Parts[0].ExitMs.HasValue && pick.Entry.RaidPlaylists is [var id] ? id : null);

    private void UpdatePhaseControls()
    {
        bool show = RaidPlaying && SelectedMusic?.IsActivity == true && (!PhasePending || _joiningQueue);
        MusicPhasePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show || SelectedPick is not { } pick) return;
        bool enabled = CanEnterPhase(pick);
        MusicPhaseNow.IsEnabled = MusicPhaseExit.IsEnabled = enabled;
        bool timed = _playing!.Version.Parts[0].ExitMs.HasValue;
        MusicPhaseExit.Content = timed ? "At next exit" : "At track end";
        MusicPhaseHint.Text = _a >= 0 ? "Clear A–B in the player to switch phase." :
            !enabled ? "Select another cue or clip to switch without stopping playback." :
            timed ? "Wait for the next segment exit or blend into this recording over one second." :
            "This clip has no exit marker. Switch at its end or crossfade now.";
        PhaseResume.Visibility = Visibility.Collapsed;
        if (enabled && PhaseId(pick) is { } id && _phasePositions.TryGetValue(id, out var seconds) &&
            _music != null && seconds * 1000 < _music.DurationMs(pick.Version, pick.Plays))
        {
            PhaseResume.Content = $"Resume at {MusicTime(seconds)}";
            PhaseResume.IsChecked = pick.Entry.ResumesPlaylist;
            PhaseResume.Visibility = Visibility.Visible;
        }
    }

    private void PhaseExit_Click(object sender, RoutedEventArgs e) => _ = PreparePhaseAsync(SelectedPick, false);
    private void PhaseFade_Click(object sender, RoutedEventArgs e) => _ = PreparePhaseAsync(SelectedPick, true);
    private void PhaseListExit_Click(object sender, RoutedEventArgs e) => _ = PreparePhaseAsync(MusicMenuPick(sender), false);

    private async Task PreparePhaseAsync(MusicPick? pick, bool fade, bool fromQueue = false)
    {
        if (pick == null || _musicOutput is not { } output || _musicCatalog is not { } catalog) return;
        if (!fromQueue && (!CanEnterPhase(pick) || (_joiningQueue && !CancelPhase()))) return;
        double resume = 0;
        if (!fromQueue && PhaseId(pick) is { } id && _phasePositions.TryGetValue(id, out var position) &&
            (SelectedVersion == pick.Version ? PhaseResume.IsChecked == true : pick.Entry.ResumesPlaylist))
            resume = position;
        using var load = CancellationTokenSource.CreateLinkedTokenSource(_musicLifetime.Token);
        var token = load.Token;
        _joiningQueue = fromQueue;
        _phaseLoading = load;
        PhaseDestination.Text = pick.Label;
        PhaseStatus.Text = fromQueue ? "Preparing next cue…" : "Preparing phase…";
        PhaseNow.Visibility = Visibility.Collapsed;
        PhaseCancel.Content = fromQueue ? "Disable joins" : "Cancel";
        PhaseCancel.IsEnabled = true;
        PhaseStrip.Visibility = Visibility.Visible;
        UpdatePhaseControls();
        try
        {
            // Keep the existing WaveOut device and sample clock, including for 48 kHz ↔ 44.1 kHz.
            var timeline = await MusicTimeline.LoadAsync(pick.Version, pick.Plays, catalog, SoundPreview, token, output.WaveFormat.SampleRate);
            var peaks = await Task.Run(() => timeline.Peaks(800, token), token);
            token.ThrowIfCancellationRequested();
            if (_musicOutput != output || !RaidPlaying || _phaseLoading != load) return;
            int start = (int)Math.Round(resume * timeline.Rate);
            if (start >= timeline.Frames) start = timeline.IntroFrames;
            ArmPhase(output, pick, timeline, peaks, start, fade);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                MusicCount.Text = fromQueue
                    ? $"Could not join the next cue. The queue will try normal playback. {ex.Message}"
                    : $"Could not prepare the next phase. {ex.Message}";
                Log($"Music phase failed. {ex}");
            }
        }
        finally
        {
            if (_phaseLoading == load)
            {
                _phaseLoading = null;
                if (_phase == null) ResetPhase();
            }
        }
    }

    private void ArmPhase(MusicOutput output, MusicPick pick, MusicTimeline timeline, double[] peaks, int start, bool fade)
    {
        var previous = output.Music;
        var exit = output.Schedule(timeline, fade, start, atEnd: _joiningQueue);
        if (exit < 0)
        {
            MusicCount.Text = "The exit has already passed. Play the recording again to switch phase.";
            return;
        }
        int resume = exit < previous.Frames ? exit : _playing?.Version.Loops == true ? previous.IntroFrames : 0;
        _phase = new(pick, timeline, peaks, start, exit, fade, (double)resume / previous.Rate);
        PhaseCancel.Content = _joiningQueue ? "Disable joins" : "Cancel";
        PhaseDestination.Text = pick.Label + (start > 0 ? $" · resume at {MusicTime((double)start / timeline.Rate)}" : "");
        PhaseStrip.Visibility = Visibility.Visible;
        UpdatePhaseControls();
        DrawMusicMarkers();
        UpdateMusicClock();
    }

    private void PhaseNow_Click(object sender, RoutedEventArgs e)
    {
        if (_phase is not { Fade: false } pending || _musicOutput is not { } output) return;
        if (!output.CancelChange()) { UpdateMusicClock(); return; }
        _phase = null;
        ArmPhase(output, pending.Pick, pending.Timeline, pending.Peaks, pending.Start, true);
        if (_phase == null) ResetPhase();
    }

    private void PhaseCancel_Click(object sender, RoutedEventArgs e)
    {
        if (_joiningQueue) MusicJoin.IsChecked = false;
        CancelPhase();
    }

    private bool CancelPhase()
    {
        if (_phase != null && _musicOutput?.CancelChange() != true)
        {
            UpdateMusicClock();
            return false;
        }
        ResetPhase();
        DrawMusicMarkers();
        return true;
    }

    private void ResetPhase()
    {
        _joiningQueue = false;
        _phaseLoading?.Cancel();
        _phaseLoading = null;
        _phase = null;
        PhaseStrip.Visibility = Visibility.Collapsed;
        UpdatePhaseControls();
    }

    // Called on the UI thread. The audio thread has already joined the recordings inside a buffer.
    private void SyncPhase(MusicTimeline music, int frame, bool mixing)
    {
        if (_phase is not { } phase) return;
        if (music != phase.Timeline)
        {
            PhaseNow.Visibility = !mixing && !phase.Fade ? Visibility.Visible : Visibility.Collapsed;
            PhaseCancel.IsEnabled = !mixing;
            string point = _joiningQueue ? "Next in queue" : _playing?.Version.Parts[0].ExitMs.HasValue == true ? "Next exit" : "Track end";
            int remaining = (int)Math.Ceiling(Math.Max(0, phase.Exit - frame) / (double)music.Rate);
            PhaseStatus.Text = mixing ? phase.Fade ? "Crossfading…" : "Entering phase…" :
                phase.Fade ? "Crossfade ready" : $"{point} in {MusicTime(remaining)}";
            return;
        }
        if (_playing != null && PhaseId(_playing) is { } oldId)
        {
            // Store positions only for this continuous listening session.
            if (phase.ReturnAt > 0) _phasePositions[oldId] = phase.ReturnAt;
            else _phasePositions.Remove(oldId);
        }
        _phase = null;
        PhaseStrip.Visibility = Visibility.Collapsed;
        _joiningQueue = false;
        _attemptedNext = null;
        _playing = phase.Pick;
        _peaks = phase.Peaks;
        _queueIndex = _order.FindIndex(p => ReferenceEquals(p, phase.Pick));
        if (_queueIndex >= 0)
        {
            MusicQueue.SelectedIndex = _queue.FindIndex(p => ReferenceEquals(p, phase.Pick));
            MusicQueue.ScrollIntoView(phase.Pick);
        }
        PlayingTitle.Text = phase.Pick.Entry.Title;
        PlayingHint.Text = $"{phase.Pick.Entry.Album} · {phase.Pick.Version.Label}";
        UpdatePlayingRow();
        UpdatePhaseControls();
        DrawMusicWave();
    }
}
