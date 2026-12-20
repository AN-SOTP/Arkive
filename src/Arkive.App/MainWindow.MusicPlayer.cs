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
    private WasapiOut? _musicDevice;
    private MusicOutput? _musicOutput;
    private MusicPick? _playing;
    private CancellationTokenSource? _musicRequest;
    private DispatcherTimer? _musicTimer;
    private double[]? _peaks;
    private int _a = -1, _b = -1;
    private bool _seeking;
    // _queue keeps the saved order. _order is what the listener sees and what the transport follows.
    private readonly List<MusicPick> _queue = [];
    private readonly List<MusicPick> _order = [];
    private int _queueIndex = -1;
    private bool _shuffling;
    private MusicPick? _playNext;
    // When the playing occurrence is removed or a phase takes a detour, keep the gap it left.
    private int? _resumeQueueAt;
    private int NextQueueIndex => _resumeQueueAt ?? (_queueIndex + 1);

    private IReadOnlyList<SavedMusicPick> _savedQueue = [];

    private void RestoreMusicQueue(MusicLibrary library)
    {
        _undoQueue = null;
        _resumeQueueAt = null;
        _playNext = null;
        _queue.Clear();
        if (_savedQueue.Count > 0)
        {
            var versions = library.Entries.SelectMany(entry => entry.Versions.Select(v => new MusicPick(entry, v, 1)))
                .DistinctBy(p => p.Version.Key).ToDictionary(p => p.Version.Key);
            foreach (var saved in _savedQueue)
                if (saved?.Key != null && versions.TryGetValue(saved.Key, out var pick))
                    _queue.Add(new(pick.Entry, pick.Version, Math.Clamp(saved.Plays, 1, 16)));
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
        var selection = MusicQueue.SelectedItem as MusicPick;
        var shuffle = MusicShuffle.IsChecked == true;
        if (_queue.Count == 0)
        {
            _resumeQueueAt = null;
            _playNext = null;
        }
        if (!shuffle || !_shuffling)
        {
            if (_shuffling && _resumeQueueAt is int gap && gap < _order.Count)
                _resumeQueueAt = Math.Max(0, _queue.IndexOf(_order[gap]));
            _order.Clear();
            _order.AddRange(_queue);
            if (shuffle)
            {
                // Enabling shuffle preserves the part already heard, including the playing occurrence.
                int first = _resumeQueueAt ?? (_order.FindIndex(p => p == _playing) + 1);
                Random.Shared.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_order)[first..]);
            }
        }
        else
        {
            // Shuffle just the new batch. Editing the queue must not replay history or displace Play next.
            var added = _queue.ToHashSet();
            _order.RemoveAll(p => !added.Remove(p));
            var first = _order.Count;
            _order.AddRange(added);
            Random.Shared.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_order)[first..]);
        }
        _shuffling = shuffle;
        _queueIndex = _order.FindIndex(p => p == _playing);
        if (_queueIndex >= 0) _resumeQueueAt = null;
        if (_playNext != null && shuffle && _order.Remove(_playNext))
        {
            var insert = _order.FindIndex(p => p == _playing) + 1;
            _order.Insert(_resumeQueueAt ?? insert, _playNext);
            _queueIndex = insert - 1;
        }
        MeasureQueue();
        MusicQueue.ItemsSource = _order.ToArray();
        MusicQueue.SelectedItem = selection != null && _order.Contains(selection) ? selection : _playing;
        if (MusicQueue.SelectedItem != null) MusicQueue.ScrollIntoView(MusicQueue.SelectedItem);
        MusicJoin.Visibility = _queue.Count(p => p.Entry.IsActivity) >= 2 ? Visibility.Visible : Visibility.Collapsed;
        MusicQueueButtons.Visibility = PlayerQueue.Visibility = _order.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MusicQueueUndo.Visibility = _undoQueue == null ? Visibility.Collapsed : Visibility.Visible;
        MusicQueueFooter.Visibility = _order.Count > 0 || _undoQueue != null ? Visibility.Visible : Visibility.Collapsed;
        if (_order.Count == 0) ShowQueue(false);
        if (_joiningQueue && _attemptedNext != QueueStep(1, false)) InvalidateQueueJoin();
        UpdateQueueHint();
    }

    private void ClearQueue()
    {
        if (_queue.Count == 0) return;
        BeforeQueueEdit();
        _queue.Clear();
        SaveMusicQueue();
    }
    private void MusicClear_Click(object sender, RoutedEventArgs e) => ClearQueue();
    private void MusicShuffle_Click(object sender, RoutedEventArgs e) => SyncQueue();
    private void MusicAdd_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedPick is { } pick) AppendMusic(pick);
    }

    private void AppendMusic(MusicPick pick)
    {
        BeforeQueueEdit();
        _queue.Add(new(pick.Entry, pick.Version, pick.Plays));
        SaveMusicQueue();
        MusicCount.Text = $"Added {pick.Entry.Title}  ·  {_queue.Count:N0} in queue.";
    }

    private void MusicAddAll_Click(object sender, RoutedEventArgs e)
    {
        BeforeQueueEdit();
        var plays = MusicPlays.SelectedItem is int number ? number : 1;
        int start = _queue.Count;
        var rows = MusicGrid.Items.OfType<MusicRow>();
        if (SpecificLocation && _music != null)
            rows = rows.GroupBy(r => _music.Recording(r.Entry)).Select(g => g.FirstOrDefault(r => r == MusicGrid.SelectedItem) ?? g.First());
        foreach (var row in rows)
            _queue.Add(VisiblePick(row, plays));
        SaveMusicQueue();
        MusicCount.Text = $"Added {_queue.Count - start:N0} tracks  ·  {_queue.Count:N0} in queue.";
    }

    private void MusicRemove_Click(object sender, RoutedEventArgs e)
    {
        if (MusicQueue.SelectedItem is not MusicPick removed) return;
        BeforeQueueEdit();
        int index = MusicQueue.SelectedIndex;
        if (removed == _playing) _resumeQueueAt = index;
        else if (index < _resumeQueueAt) _resumeQueueAt--;
        if (removed == _playNext) _playNext = null;
        _queue.Remove(removed);
        _order.RemoveAt(index);
        SaveMusicQueue();
        MusicQueue.SelectedIndex = Math.Min(index, _order.Count - 1);
    }

    private void MusicUp_Click(object sender, RoutedEventArgs e) => MoveMusic(-1);
    private void MusicDown_Click(object sender, RoutedEventArgs e) => MoveMusic(1);
    private void MusicTop_Click(object sender, RoutedEventArgs e) => MoveMusic(-MusicQueue.SelectedIndex);
    private void MusicBottom_Click(object sender, RoutedEventArgs e) => MoveMusic(_order.Count - 1 - MusicQueue.SelectedIndex);
    private void MoveMusic(int delta)
    {
        var index = MusicQueue.SelectedIndex;
        int next = index + delta;
        if (delta == 0 || index < 0 || next < 0 || next >= _queue.Count) return;
        BeforeQueueEdit();
        var item = _order[index];
        int a = _queue.IndexOf(_order[index]), b = _queue.IndexOf(_order[next]);
        _queue.RemoveAt(a);
        _queue.Insert(b, item);
        _order.RemoveAt(index);
        _order.Insert(next, item);
        if (_resumeQueueAt is int gap)
        {
            if (index < gap) gap--;
            if (next < gap) gap++;
            _resumeQueueAt = gap;
        }
        _playNext = null;
        SaveMusicQueue();
        MusicQueue.SelectedIndex = next;
        MusicQueue.ScrollIntoView(_order[next]);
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

    private MusicPick? QueueStep(int delta, bool manual)
    {
        if (_order.Count == 0) return null;
        int next = _resumeQueueAt is int gap ? (delta > 0 ? gap : gap - 1) :
            _queueIndex < 0 ? 0 : _queueIndex + delta;
        if (next >= _order.Count || next < 0)
        {
            if (!manual && MusicRepeat.SelectedIndex != 2) return null;
            next = (next + _order.Count) % _order.Count;
        }
        return _order[next];
    }

    private void FollowQueue(MusicPick pick, bool phase = false)
    {
        var index = _order.IndexOf(pick);
        if (phase && index < 0 && (_queueIndex >= 0 || _resumeQueueAt.HasValue))
        {
            // A phase picked in the library has no queue identity. Prefer its next matching occurrence.
            _resumeQueueAt = NextQueueIndex;
            index = _order.FindIndex(NextQueueIndex, p => p.Version.Key == pick.Version.Key && p.Plays == pick.Plays);
        }
        if (!phase || index >= 0) _resumeQueueAt = null;
        _queueIndex = index;
        _playing = index >= 0 ? _order[index] : pick;
        _playNext = null;
        if (index >= 0)
        {
            MusicQueue.SelectedIndex = index;
            MusicQueue.ScrollIntoView(_playing);
        }
        UpdateQueueHint();
    }

    private void StepMusic(int delta, bool manual)
    {
        if (_order.Count > 0)
        {
            if (QueueStep(delta, manual) is { } next) _ = PlayMusicAsync(next);
        }
        else if (manual && MusicGrid.Items.Count > 0)
        {
            // At the end of a track the activity marker clears, but the player still
            // knows which row Next and Previous should start from.
            var row = _activeMusicRow ?? (_playing == null ? null : RowFor(_playing.Entry));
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
        FollowQueue(pick);
        SetMusicActivity("Preparing");
        MusicBar.Visibility = Visibility.Visible;
        PlayingTitle.Text = pick.Entry.Title;
        PlayingHint.Text = "Preparing audio…";
        PlayingHint.ToolTip = null;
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
            var provider = new MusicOutput(timeline, peaks.Max()) { Volume = MusicVolume.Value };
            _musicOutput = provider;
            var device = new WasapiOut(NAudio.CoreAudioApi.AudioClientShareMode.Shared, true, 100);
            _musicDevice = device;
            device.Init(provider);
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
            DescribeMusicOutput(timeline);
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

    private void DescribeMusicOutput(MusicTimeline timeline)
    {
        var ceiling = _musicOutput?.Ceiling ?? 1;
        PlayingHint.ToolTip = $"{PlayingHint.Text}\n{timeline.Rate:N0} Hz · {timeline.Channels} ch · 32-bit float · WASAPI shared\n" +
            (timeline.ConvertedRate ? "Rate converted for a shared playback clock." : "Native sample rate.") +
            (MusicVolume.Value > ceiling ? $"\nGain limited to {20 * Math.Log10(ceiling):0.00} dB to prevent clipping." : "") +
            "\nWindows and the output device may process playback.";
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
        PlayingHint.ToolTip = null;
        Log($"Music playback failed. {ex}");
    }
    private void MusicVolume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_musicOutput is not { } output) return;
        output.Volume = e.NewValue;
        DescribeMusicOutput(output.Music);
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
        _queueIndex = -1;
        _resumeQueueAt = null;
        _playNext = null;
        SetMusicActivity("");
        MusicToggle.IsEnabled = false;
        _peaks = null;
        _a = _b = -1;
        _seeking = false;
        MusicWave.ReleaseMouseCapture();
        MusicHover.Visibility = Visibility.Collapsed;
        MusicPeaks.Data = null;
        MusicMarkers.Children.Clear();
        MusicElapsed.Rect = new Rect(0, 0, 0, 30);
        MusicHeadOffset.X = 0;
        MusicClock.Text = MusicPosition.Text = "";
        MusicBar.Visibility = Visibility.Collapsed;
        UpdateQueueHint();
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
        UpdateQueueProgress(music, frame);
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
        if (MusicQueue != null) UpdateQueueHint();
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
        PreviewMusicPosition(e.GetPosition(MusicWave).X, true);
    }
    private void MusicSeek_Move(object sender, MouseEventArgs e)
    {
        PreviewMusicPosition(e.GetPosition(MusicWave).X, _seeking && e.LeftButton == MouseButtonState.Pressed);
    }
    private void MusicSeek_Leave(object sender, MouseEventArgs e)
    {
        if (!_seeking) MusicHover.Visibility = Visibility.Collapsed;
    }
    private void MusicSeek_End(object sender, MouseButtonEventArgs e)
    {
        if (!_seeking) return;
        PreviewMusicPosition(e.GetPosition(MusicWave).X, true);
        MusicWave.ReleaseMouseCapture();
    }
    private void MusicSeek_LostCapture(object sender, MouseEventArgs e)
    {
        _seeking = false;
        if (!MusicWave.IsMouseOver) MusicHover.Visibility = Visibility.Collapsed;
        UpdatePhaseControls();
    }
    private void PreviewMusicPosition(double x, bool seek)
    {
        var width = MusicWave.ActualWidth;
        if (_musicOutput is not { } output || width < 1) return;
        var music = output.Music;
        x = Math.Clamp(x, 0, width);
        int frame = Math.Min(music.Frames - 1, (int)(x / width * music.Frames));
        long tenths = (frame * 10L + music.Rate / 2) / music.Rate;
        MusicHoverTime.Text = $"{tenths / 600}:{tenths / 10 % 60:00}.{tenths % 10}";
        Canvas.SetLeft(MusicHoverLine, Math.Min(x, width - 1));
        Canvas.SetLeft(MusicHoverBadge, Math.Clamp(x - MusicHoverBadge.Width / 2, 0, Math.Max(0, width - MusicHoverBadge.Width)));
        MusicHover.Visibility = Visibility.Visible;
        if (!seek) return;
        output.Frame = frame;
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
                var half = peak == 0 ? 0.5 : Math.Max(1, Math.Sqrt(Math.Min(1, peak)) * 14);
                ctx.BeginFigure(new Point(x, 15 - half), false, false);
                ctx.LineTo(new Point(x, 15 + half), true, false);
            }
        }
        geometry.Freeze();
        MusicPeaks.Data = geometry;
        DrawMusicMarkers();
        if (MusicWave.IsMouseOver || _seeking) PreviewMusicPosition(Mouse.GetPosition(MusicWave).X, false);
        else MusicHover.Visibility = Visibility.Collapsed;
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
