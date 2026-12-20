using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Arkive.Core.Audio;
using NAudio.Wave;

namespace Arkive.App;

public partial class MainWindow
{
    private WaveOutEvent? _musicDevice;
    private MusicOutput? _musicOutput;
    private MusicPick? _playing;
    private CancellationTokenSource? _musicRequest;
    private DispatcherTimer? _musicTimer;
    private double[]? _peaks;
    private int _a = -1, _b = -1;
    private bool _seeking;
    private readonly List<MusicPick> _queue = [];
    private readonly List<MusicPick> _order = [];
    private int _queueIndex = -1;

    private IReadOnlyList<SavedMusicPick> _savedQueue = [];

    private void RestoreMusicQueue(MusicLibrary library)
    {
        _queue.Clear();
        if (_savedQueue.Count > 0)
        {
            var versions = library.Entries.SelectMany(entry => entry.Versions.Select(v => new MusicPick(entry, v, 1)))
                .DistinctBy(p => p.Version.Key).ToDictionary(p => p.Version.Key);
            foreach (var saved in _savedQueue)
                if (saved?.Key != null && versions.TryGetValue(saved.Key, out var pick))
                    _queue.Add(pick with { Plays = Math.Clamp(saved.Plays, 1, 16) });
        }
        SyncQueue();
    }

    private void SaveMusicQueue()
    {
        _savedQueue = _queue.Select(p => new SavedMusicPick(p.Version.Key, p.Plays)).ToArray();
        SyncQueue();
        TrySaveSettings("music queue");
    }

    private void SyncQueue()
    {
        InvalidateQueueJoin();
        MusicJoin.Visibility = _queue.Count(p => p.Entry.IsActivity) >= 2 ? Visibility.Visible : Visibility.Collapsed;
        MusicQueue.ItemsSource = _queue.ToArray();
        _order.Clear();
        _order.AddRange(_queue);
        if (MusicShuffle.IsChecked == true)
        {
            Random.Shared.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_order));
            var current = _order.FindIndex(p => ReferenceEquals(p, _playing));
            if (current > 0) (_order[0], _order[current]) = (_order[current], _order[0]);
        }
        _queueIndex = _order.FindIndex(x => ReferenceEquals(x, _playing));
        if (_queueIndex >= 0) MusicQueue.SelectedIndex = _queue.FindIndex(p => ReferenceEquals(p, _playing));
    }

    private void ClearQueue() { _queue.Clear(); SaveMusicQueue(); }
    private void MusicClear_Click(object sender, RoutedEventArgs e) => ClearQueue();
    private void MusicShuffle_Click(object sender, RoutedEventArgs e) => SyncQueue();
    private void MusicAdd_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedPick is { } pick) AppendMusic(pick);
    }

    private void AppendMusic(MusicPick pick)
    {
        _queue.Add(pick with { });
        SaveMusicQueue();
        MusicCount.Text = $"Added {pick.Entry.Title}  ·  {_queue.Count:N0} in queue.";
    }

    private void MusicAddAll_Click(object sender, RoutedEventArgs e)
    {
        var plays = MusicPlays.SelectedItem is int number ? number : 1;
        foreach (var row in MusicGrid.Items.OfType<MusicRow>())
            _queue.Add(VisiblePick(row, plays));
        SaveMusicQueue();
        MusicCount.Text = $"Added {MusicGrid.Items.Count:N0} tracks  ·  {_queue.Count:N0} in queue.";
    }

    private void MusicRemove_Click(object sender, RoutedEventArgs e)
    {
        if (MusicQueue.SelectedIndex < 0) return;
        _queue.RemoveAt(MusicQueue.SelectedIndex);
        SaveMusicQueue();
    }

    private void MusicUp_Click(object sender, RoutedEventArgs e) => MoveMusic(-1);
    private void MusicDown_Click(object sender, RoutedEventArgs e) => MoveMusic(1);
    private void MoveMusic(int delta)
    {
        var index = MusicQueue.SelectedIndex;
        int next = index + delta;
        if (index < 0 || next < 0 || next >= _queue.Count) return;
        (_queue[next], _queue[index]) = (_queue[index], _queue[next]);
        SaveMusicQueue();
        MusicQueue.SelectedIndex = next;
    }

    private void MusicQueuePlay_Click(object sender, RoutedEventArgs e)
    {
        if (_order.Count > 0) _ = PlayMusicAsync(_order[0]);
    }
    private void Queue_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(MusicQueue, source) is ListBoxItem { Content: MusicPick pick }) _ = PlayMusicAsync(pick);
    }
    private void Queue_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && MusicQueue.SelectedItem is MusicPick pick) { e.Handled = true; _ = PlayMusicAsync(pick); }
    }
    private void Related_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(MusicRelated, source) is ListBoxItem { Content: MusicLink item }) _ = PlayMusicAsync(item.Pick);
    }
    private void Related_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && MusicRelated.SelectedItem is MusicLink item) { e.Handled = true; _ = PlayMusicAsync(item.Pick); }
    }
    private void MusicPlay_Click(object sender, RoutedEventArgs e) => PlaySelectedMusic();
    private void MusicGrid_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is DependencyObject el && ItemsControl.ContainerFromElement((ItemsControl)sender, el) is DataGridRow or ListBoxItem)
            PlaySelectedMusic();
    }
    private void MusicSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; PlaySelectedMusic(); }
    }
    private void MusicGrid_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; PlaySelectedMusic(); }
        if (e.Key == Key.Space)
        {
            e.Handled = true;
            if (_musicDevice == null) PlaySelectedMusic();
            else ToggleMusic();
        }
    }

    private void PlaySelectedMusic()
    {
        if (SelectedPick is { } pick) _ = PlayMusicAsync(pick);
    }

    private void MusicNext_Click(object sender, RoutedEventArgs e) => StepMusic(1, true);
    private void MusicPrevious_Click(object sender, RoutedEventArgs e) => StepMusic(-1, true);

    private void StepMusic(int delta, bool manual)
    {
        if (_order.Count > 0)
        {
            int next = _queueIndex < 0 ? 0 : _queueIndex + delta;
            if (next >= _order.Count || next < 0)
            {
                if (!manual && MusicRepeat.SelectedIndex != 2) return;
                next = (next + _order.Count) % _order.Count;
            }
            _ = PlayMusicAsync(_order[next]);
        }
        else if (manual && MusicGrid.Items.Count > 0)
        {
            // At the end of a track the activity marker clears, but the player still
            // knows which row Next and Previous should start from.
            var row = _activeMusicRow ?? MusicGrid.Items.OfType<MusicRow>().FirstOrDefault(r => _playing != null && SameRecording(r.Entry, _playing.Entry));
            int current = row == null ? (delta < 0 ? 0 : -1) : MusicGrid.Items.IndexOf(row);
            int n = MusicGrid.Items.Count;
            MusicGrid.SelectedIndex = (current + n + delta) % n;
            ScrollMusicSelection();
            PlaySelectedMusic();
        }
    }

    private async Task PlayMusicAsync(MusicPick pick)
    {
        if (_musicCatalog is not { } catalog || _musicLifetime.IsCancellationRequested) return;
        StopMusic();
        _playing = pick;
        SetMusicActivity("Preparing");
        _queueIndex = _order.FindIndex(x => ReferenceEquals(x, pick));
        if (_queueIndex >= 0)
        {
            MusicQueue.SelectedIndex = _queue.FindIndex(x => ReferenceEquals(x, pick));
            MusicQueue.ScrollIntoView(pick);
        }
        MusicBar.Visibility = Visibility.Visible;
        PlayingTitle.Text = pick.Entry.Title;
        PlayingHint.Text = "Preparing audio…";
        MusicToggle.IsEnabled = false;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_musicLifetime.Token);
        _musicRequest = request;
        var token = request.Token;
        try
        {
            var timeline = await MusicTimeline.LoadAsync(pick.Version, pick.Plays, catalog, SoundPreview, token);
            var peaks = await Task.Run(() => timeline.Peaks(800, token), token);
            token.ThrowIfCancellationRequested();
            _peaks = peaks;
            var provider = new MusicOutput(timeline);
            _musicOutput = provider;
            var device = new WaveOutEvent { DesiredLatency = 100, NumberOfBuffers = 3 };
            _musicDevice = device;
            device.Init(provider);
            device.Volume = (float)MusicVolume.Value;
            device.PlaybackStopped += (_, args) => Dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(device, _musicDevice)) return;
                if (device.PlaybackState != PlaybackState.Stopped) return;
                _musicTimer?.Stop();
                UpdateMusicClock();
                if (PhasePending) ResetPhase();
                SetMusicActivity("");
                UpdateMusicClock();
                if (args.Exception != null) PlayingHint.Text = args.Exception.Message;
                else if (provider.Frame >= provider.Music.Frames) StepMusic(1, false);
            });
            ApplyRepeat();
            DrawMusicWave();
            PlayingHint.Text = $"{pick.Entry.Album} · {pick.Version.Label}";
            MusicToggle.IsEnabled = true;
            _musicTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(80), DispatcherPriority.Background,
                (_, _) => UpdateMusicClock(), Dispatcher);
            ToggleMusic();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            MusicPlaybackError(ex);
        }
        finally { if (_musicRequest == request) _musicRequest = null; }
    }

    private void MusicToggle_Click(object sender, RoutedEventArgs e) => ToggleMusic();
    private void PauseMusic()
    {
        if (_musicRequest != null) { StopMusic(); return; }
        if (_musicDevice?.PlaybackState != PlaybackState.Playing) return;
        try
        {
            _musicDevice.Pause();
            _musicTimer?.Stop();
            SetMusicActivity("Paused");
        }
        catch (Exception ex) { MusicPlaybackError(ex); }
    }

    private void ToggleMusic()
    {
        if (_musicDevice == null || _musicOutput == null) return;
        if (_musicDevice.PlaybackState == PlaybackState.Playing) { PauseMusic(); return; }
        try
        {
            if (_musicDevice.PlaybackState == PlaybackState.Stopped && _musicOutput.Frame >= _musicOutput.Music.Frames) _musicOutput.Frame = 0;
            _musicDevice.Play();
            _musicTimer?.Start();
            SetMusicActivity("Playing");
        }
        catch (Exception ex) { MusicPlaybackError(ex); }
    }

    private void MusicPlaybackError(Exception ex)
    {
        StopMusic();
        MusicBar.Visibility = Visibility.Visible;
        PlayingHint.Text = MusicCount.Text = $"Playback unavailable. {ex.Message}";
        Log($"Music playback failed. {ex}");
    }
    private void MusicVolume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        try { if (_musicDevice != null) _musicDevice.Volume = (float)e.NewValue; }
        catch (Exception ex) { MusicPlaybackError(ex); }
    }
    private void MusicStop_Click(object sender, RoutedEventArgs e) => StopMusic();
    private void StopMusic()
    {
        _musicRequest?.Cancel();
        _musicRequest = null;
        _musicTimer?.Stop();
        var device = _musicDevice;
        _musicDevice = null;
        try { device?.Dispose(); }
        catch (Exception ex) { Log($"Music device close failed. {ex}"); }
        _musicOutput = null;
        _attemptedNext = null;
        _phasePositions.Clear();
        ResetPhase();
        _playing = null;
        SetMusicActivity("");
        MusicToggle.IsEnabled = false;
        _peaks = null;
        _a = _b = -1;
        _seeking = false;
        MusicWave.ReleaseMouseCapture();
        MusicPeaks.Data = null;
        MusicMarkers.Children.Clear();
        MusicElapsed.Rect = new Rect(0, 0, 0, 30);
        MusicHeadOffset.X = 0;
        MusicClock.Text = MusicPosition.Text = "";
        MusicBar.Visibility = Visibility.Collapsed;
    }

    private void CloseMusic()
    {
        _musicLifetime.Cancel();
        StopMusic();
    }

    private static string MusicTime(double seconds) => $"{(int)(seconds / 60)}:{(int)seconds % 60:00}";
    private void UpdateMusicClock()
    {
        if (_musicOutput is not { } output) return;
        var (music, frame, _, mixing) = output.Snapshot();
        SyncPhase(music, frame, mixing);
        TryJoinNextCue(music, frame);
        bool outro = frame == music.Frames && music.TailFrames > 0 && _musicActivity.Length > 0;
        double x = (double)frame / music.Frames * MusicWave.ActualWidth;
        MusicElapsed.Rect = new Rect(0, 0, x, 30);
        MusicHeadOffset.X = Math.Min(x, Math.Max(0, MusicWave.ActualWidth - 1)) - 4;
        MusicClock.Text = $"{MusicTime((double)frame / music.Rate)} / {MusicTime(music.Seconds)}";
        MusicPosition.Text = _a >= 0 ? $"A {MusicTime((double)_a / music.Rate)}  ·  " +
            (_b > _a ? $"B {MusicTime((double)_b / music.Rate)}" : "Choose B") :
            outro ? "Outro" : frame < music.IntroFrames ? "Intro" : _playing?.Version.Loops == true ?
            $"Loop {Math.Min(music.Plays, 1 + (frame - music.IntroFrames) / music.LoopFrames)} / {music.Plays}" : "Track";
        MusicPosition.ToolTip = _a >= 0 ? "A and B mark the start and end of a repeating passage. Use × to clear them." :
            outro ? "Outro · The final segment is ringing out after its exit marker." :
            frame < music.IntroFrames ? "Intro · The opening plays once before the repeating section." :
            _playing?.Version.Loops == true ? "Loop · Current pass and total passes through the repeating section. A pass can contain several segments." :
            "Track · This recording plays through once. Use Repeat to play it again.";
    }

    private void MusicRepeat_Changed(object sender, SelectionChangedEventArgs e) => ApplyRepeat();
    private void MusicA_Click(object sender, RoutedEventArgs e)
    {
        InvalidateQueueJoin();
        if (_musicOutput == null || PhasePending) return;
        _a = _musicOutput.Frame;
        _b = -1;
        ApplyRepeat();
    }
    private void MusicB_Click(object sender, RoutedEventArgs e)
    {
        if (_musicOutput == null) return;
        if (_a < 0 || _musicOutput.Frame <= _a) { PlayingHint.Text = "Mark A before B."; return; }
        _b = _musicOutput.Frame;
        ApplyRepeat();
    }
    private void MusicResetAB_Click(object sender, RoutedEventArgs e)
    {
        _a = _b = -1;
        ApplyRepeat();
    }
    private void ApplyRepeat()
    {
        if (_musicOutput is not { } output) return;
        InvalidateQueueJoin();
        var music = output.Music;
        if (_a >= 0 && _b > _a) output.Repeat(_a, _b);
        else if (MusicRepeat.SelectedIndex == 1) output.Repeat(0, music.Frames);
        else if (MusicRepeat.SelectedIndex == 3) output.Repeat(music.IntroFrames, music.Frames, carryTail: true);
        else output.Repeat(-1, -1);
        UpdatePhaseControls();
        DrawMusicMarkers();
        UpdateMusicClock();
    }

    private void MusicSeek_Start(object sender, MouseButtonEventArgs e)
    {
        if (_musicOutput == null || PhasePending && !CancelPhase()) return;
        _attemptedNext = null;
        _seeking = MusicWave.CaptureMouse();
        SeekMusic(e);
    }
    private void MusicSeek_Move(object sender, MouseEventArgs e)
    {
        if (_seeking && e.LeftButton == MouseButtonState.Pressed) SeekMusic(e);
    }
    private void MusicSeek_End(object sender, MouseButtonEventArgs e)
    {
        if (_seeking) SeekMusic(e);
        _seeking = false;
        MusicWave.ReleaseMouseCapture();
        UpdatePhaseControls();
    }
    private void SeekMusic(MouseEventArgs e)
    {
        if (_musicOutput is not { } output || MusicWave.ActualWidth < 1) return;
        var fraction = Math.Clamp(e.GetPosition(MusicWave).X / MusicWave.ActualWidth, 0, 1);
        output.Frame = (int)(fraction * (output.Music.Frames - 1));
        UpdateMusicClock();
    }
    private void MusicWave_SizeChanged(object sender, SizeChangedEventArgs e) => DrawMusicWave();
    private void DrawMusicWave()
    {
        if (_peaks is not { Length: > 0 } peaks || _musicOutput == null || MusicWave.ActualWidth < 1) return;
        var width = MusicWave.ActualWidth;
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            int bars = Math.Clamp((int)(width / 3), 1, peaks.Length);
            for (int i = 0; i < bars; i++)
            {
                double peak = 0;
                for (int j = i * peaks.Length / bars; j < (i + 1) * peaks.Length / bars; j++)
                    peak = Math.Max(peak, peaks[j]);
                var x = Math.Round(width * (i + .5) / bars);
                var half = peak == 0 ? 0.5 : Math.Max(1, Math.Sqrt(peak) * 14);
                ctx.BeginFigure(new Point(x, 15 - half), false, false);
                ctx.LineTo(new Point(x, 15 + half), true, false);
            }
        }
        geometry.Freeze();
        MusicPeaks.Data = geometry;
        DrawMusicMarkers();
        UpdateMusicClock();
    }

    private void DrawMusicMarkers()
    {
        if (_musicOutput is not { } output) return;
        var width = MusicWave.ActualWidth;
        MusicMarkers.Children.Clear();
        var audio = output.Music;
        void Mark(int frame, string colour, string explanation)
        {
            if (frame < 0) return;
            var hit = new Grid
            {
                Width = 10, Height = 30, Background = Brushes.Transparent,
                ToolTip = $"{MusicTime((double)frame / audio.Rate)} · {explanation}"
            };
            ToolTipService.SetInitialShowDelay(hit, 200);
            var line = new Border { Width = 2 };
            line.SetResourceReference(Border.BackgroundProperty, colour);
            hit.Children.Add(line);
            Canvas.SetLeft(hit, Math.Clamp(width * frame / audio.Frames, 1, Math.Max(1, width - 1)) - 5);
            MusicMarkers.Children.Add(hit);
        }
        bool dense = audio.Boundaries.Count * 8 > width;
        for (int i = 1; i < audio.Boundaries.Count; i++)
        {
            int boundary = audio.Boundaries[i];
            bool loop = boundary >= audio.IntroFrames && (boundary - audio.IntroFrames) % audio.LoopFrames == 0;
            if (loop)
                Mark(boundary, "InfoTextBrush", boundary == audio.IntroFrames ? "Intro ends and the loop begins." :
                    $"Loop {(boundary - audio.IntroFrames) / audio.LoopFrames + 1} begins.");
            else if (!dense) Mark(boundary, "InfoTextBrush", $"Segment {i + 1} begins within this sequence.");
        }
        if (_phase is { Fade: false } phase && phase.Timeline != audio)
            Mark(phase.Exit, "AccentBrush", $"Switch to {phase.Pick.Entry.Title}.");
        Mark(_a, "WarningTextBrush", "A · Start of the repeat selection.");
        Mark(_b, "WarningTextBrush", "B · End of the repeat selection.");
    }
}
