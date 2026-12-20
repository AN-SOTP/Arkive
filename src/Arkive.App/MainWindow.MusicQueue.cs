using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Arkive.Core.Audio;

namespace Arkive.App;

public partial class MainWindow
{
    private MusicPick? _markedQueueItem;
    private sealed record QueueSnapshot(MusicPick[] Saved, MusicPick[] Ordered, MusicPick? Playing, MusicPick? Selection,
        MusicPick? PlayNext, int? Gap, bool Shuffle, bool Join, int Repeat);
    private QueueSnapshot? _undoQueue;
    private double[] _queueSeconds = [0];
    private int _lastQueueSecond = -1;

    private void BeforeQueueEdit()
    {
        _undoQueue = new([.. _queue], [.. _order], _playing, MusicQueue.SelectedItem as MusicPick,
            _playNext, _resumeQueueAt, _shuffling, MusicJoin.IsChecked == true, MusicRepeat.SelectedIndex);
    }

    private void UndoQueue_Click(object sender, RoutedEventArgs e)
    {
        if (_undoQueue is not { } previous) return;
        _undoQueue = null;
        InvalidateQueueJoin();
        _queue.Clear();
        _queue.AddRange(previous.Saved);
        _order.Clear();
        _order.AddRange(previous.Ordered);
        _shuffling = previous.Shuffle;
        MusicShuffle.IsChecked = previous.Shuffle;
        _resumeQueueAt = _playing == previous.Playing ? previous.Gap : null;
        _playNext = _playing == previous.Playing ? previous.PlayNext : null;
        MusicJoin.IsChecked = previous.Join;
        SaveMusicQueue();
        MusicRepeat.SelectedIndex = previous.Repeat;
        MusicQueue.SelectedItem = previous.Selection ?? _playing;
        ShowQueue(_order.Count != 0);
        MusicCount.Text = "Last queue edit undone.";
    }

    private void QueueOptions_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void ClearPlayed_Click(object sender, RoutedEventArgs e)
    {
        int played = _resumeQueueAt ?? Math.Max(0, _queueIndex);
        RemoveOccurrences(_order.Take(played).ToHashSet(), "played");
    }

    private void RemoveDuplicates_Click(object sender, RoutedEventArgs e)
    {
        if (_music == null) return;
        // Preserve distinct versions and loop counts. Prefer the occurrence already playing.
        var duplicates = _order.GroupBy(p => (Key: p.Version == p.Entry.Versions[0]
                ? _music.Recording(p.Entry).Events[0].Versions[0].Key : p.Version.Key, p.Plays))
            .SelectMany(g =>
            {
                var keep = g.FirstOrDefault(p => p == _playing) ?? g.FirstOrDefault(p => p == _playNext) ?? g.First();
                return g.Where(p => p != keep);
            }).ToHashSet();
        RemoveOccurrences(duplicates, "duplicate");
    }

    private void RemoveOccurrences(HashSet<MusicPick> remove, string kind)
    {
        if (remove.Count == 0)
        {
            MusicCount.Text = $"No {kind} tracks to remove.";
            return;
        }
        BeforeQueueEdit();
        if (_resumeQueueAt is int gap) _resumeQueueAt = gap - _order.Take(gap).Count(remove.Contains);
        if (_playNext != null && remove.Contains(_playNext)) _playNext = null;
        _queue.RemoveAll(remove.Contains);
        _order.RemoveAll(remove.Contains);
        SaveMusicQueue();
        MusicCount.Text = $"Removed {remove.Count:N0} {kind} " + (remove.Count == 1 ? "track." : "tracks.");
    }

    private static string QueueTime(double seconds)
    {
        if (!double.IsFinite(seconds)) return "—";
        long n = (long)Math.Max(0, seconds);
        return n >= 3600 ? $"{n / 3600}:{n / 60 % 60:00}:{n % 60:00}" : $"{n / 60}:{n % 60:00}";
    }

    // Suffix totals make clock updates constant-time even for the whole catalogue.
    private void MeasureQueue()
    {
        _queueSeconds = new double[_order.Count + 1];
        for (int i = _order.Count - 1; i >= 0; i--)
        {
            var pick = _order[i];
            var length = (_music?.DurationMs(pick.Version, pick.Plays) ?? 0) / 1000;
            if (length <= 0) length = double.NaN;
            pick.DurationLabel = double.IsFinite(length) ? FormatLength(TimeSpan.FromSeconds(length)) : "—";
            _queueSeconds[i] = length + _queueSeconds[i + 1];
        }
        MusicQueueTotal.Text = QueueTime(_queueSeconds[0]);
    }

    private void UpdateQueueProgress(MusicTimeline? music, int frame)
    {
        if (_order.Count == 0 || _queueSeconds.Length != _order.Count + 1) return;
        int second = music == null ? 0 : frame / music.Rate;
        if (second == _lastQueueSecond) return;
        _lastQueueSecond = second;
        if (_queueIndex < 0 && !_resumeQueueAt.HasValue)
        {
            MusicQueueProgress.Text = "One pass · includes selected loops";
            return;
        }
        string position = _queueIndex >= 0 ? $"Track {_queueIndex + 1} of {_order.Count}" : "Off queue";
        double left = music == null ? _queueSeconds[_queueIndex >= 0 ? _queueIndex : NextQueueIndex] :
            _queueSeconds[NextQueueIndex] + (music.Frames - frame) / (double)music.Rate;
        string remaining = _a >= 0 && _b > _a ? "Repeating A–B" : MusicRepeat.SelectedIndex switch
        {
            1 => "Repeating track",
            3 => "Repeating loop",
            2 => $"{QueueTime(left)} this pass",
            _ => $"{QueueTime(left)} left"
        };
        MusicQueueProgress.Text = $"{position}  ·  {remaining}";
    }

    private void UpdateQueueHint()
    {
        if (_markedQueueItem != _playing)
        {
            if (_markedQueueItem != null) _markedQueueItem.Current = false;
            _markedQueueItem = _playing;
            if (_markedQueueItem != null) _markedQueueItem.Current = true;
        }

        var next = QueueStep(1, false);
        MusicUpNext.Text = _order.Count == 0 ? "Queue empty" :
            _playing != null && _b > _a && _a >= 0 ? "Repeating A–B" :
            _playing != null && MusicRepeat.SelectedIndex is 1 or 3 ? "Repeating · " + _playing.Label :
            next == null ? "End of queue" : "Up next · " + next.Label;
        PlayerQueue.ToolTip = $"Show queue ({_order.Count:N0})\n{MusicUpNext.Text}";
        MusicQueueHeading.Text = (_shuffling ? "Shuffled queue" : "Queue") + $" ({_order.Count:N0})";
        _lastQueueSecond = -1;
        UpdateQueueProgress(_musicOutput?.Music, _musicOutput?.Frame ?? 0);
        MusicQueueToggle.Content = MusicQueueView.Visibility == Visibility.Visible
            ? "Track details" : $"Queue ({_order.Count:N0})";
    }

    private void ShowQueue(bool show)
    {
        show &= _order.Count > 0;
        MusicQueueView.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        MusicDetailsScroll.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        UpdateQueueHint();
        if (show && MusicQueue.SelectedItem != null) MusicQueue.ScrollIntoView(MusicQueue.SelectedItem);
    }

    private void MusicQueueToggle_Click(object sender, RoutedEventArgs e) =>
        ShowQueue(MusicQueueView.Visibility != Visibility.Visible);

    private void PlayerQueue_Click(object sender, RoutedEventArgs e)
    {
        if (!WorkspaceContent.IsEnabled) return;
        MainTabControl.SelectedItem = MusicTab;
        ShowQueue(true);
    }
}
