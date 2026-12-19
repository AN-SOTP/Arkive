using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Arkive.Core.Tweaks;

namespace Arkive.App;

internal partial class BuffPriorityWindow : Window
{
    private static readonly int[] SuggestedIds =
        [521701, 32380, 70000060, 70000062, 522001, 70000100, 170901, 2250700, 600000126, 610010126, 11000020, 211606, 2360031, 212305];

    private readonly HashSet<int> _pins;
    private readonly Func<CancellationToken, Task<BuffGroup[]>> _load;
    private readonly GameIconAtlas? _atlas;
    private readonly Action<BuffPriorities> _save;
    private readonly string _hint;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _worker = new(1);
    private readonly Dictionary<string, Task<BitmapSource?>> _icons = [];
    private Row[] _rows = [], _suggestions = [];
    private int _availableIds;
    private Button _filter;
    private Row? _expanded;
    private bool Support => KeepSupport.IsChecked == true;

    internal BuffPriorityWindow(BuffPriorities saved, Func<CancellationToken, Task<BuffGroup[]>> load,
        GameIconAtlas? atlas, Action<BuffPriorities> save, string hint)
    {
        InitializeComponent();
        // Some builds draw the title in Arkive's own window chrome.
        if (TryFindResource("ArkiveWindowStyle") is Style chrome)
        {
            Style = chrome;
            HeadingText.Visibility = Visibility.Collapsed;
        }
        _load = load;
        _atlas = atlas;
        _save = save;
        _hint = hint;
        _pins = [.. saved.Ids];
        _filter = Suggested;
        KeepSupport.IsChecked = saved.KeepSupport;
        SupportDetail.Text = $"Includes the existing set of {BuffPriorities.SupportIds.Count} support IDs.";
        Loaded += LoadGroups;
        Closed += (_, _) => _lifetime.Cancel();
    }

    private async void LoadGroups(object sender, RoutedEventArgs args)
    {
        var token = _lifetime.Token;
        try
        {
            var groups = await _load(token);
            if (token.IsCancellationRequested) return;
            if (groups.Length == 0) throw new InvalidDataException("No named buffs were found in the game data.");
            var known = groups.SelectMany(g => g.Ids).ToHashSet();
            _availableIds = known.Count;
            // Preserve pins through client changes. A missing entry can still be removed explicitly.
            var missing = _pins.Except(known).Select(id => new BuffGroup("Unavailable in this game version", "", 0, 0, false, [id]));
            _rows = [.. groups.Concat(missing).Select(g => new Row(this, g))];
            _suggestions = [.. SuggestedIds.Select(id => _rows.FirstOrDefault(r => r.Group.Ids.Contains(id))).OfType<Row>().Distinct()];
            if (_suggestions.Length == 0) _filter = All;
            Status.Text = _hint;
            Editor.IsEnabled = SaveButton.IsEnabled = true;
            RefreshList();
            RefreshSelection();
            SearchBox.Focus();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Status.Text = $"Couldn't read buffs. Your settings are unchanged. {ex.Message}";
        }
    }

    private sealed record Variant(int Id, bool Checked);

    private sealed class Row(BuffPriorityWindow window, BuffGroup group) : INotifyPropertyChanged
    {
        public BuffGroup Group => group;
        public string Name => group.Name;
        public string Icon => group.Icon;
        public int Count => group.Ids.Count(window._pins.Contains);
        public bool HasSelection => Count > 0;
        public bool Editable => HasSelection || !group.Support || !window.Support;
        public string Action => !Editable ? "Included" : Count == group.Ids.Length ? "✓ Added" : group.Ids.Length > 1 ? "+ Add all" : "+ Add";
        public Visibility CanExpand => Editable && group.Ids.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility Expanded => CanExpand == Visibility.Visible && window._expanded == this ? Visibility.Visible : Visibility.Collapsed;
        public string VariantLabel => (HasSelection && Count < group.Ids.Length ? $"{Count} / " : "") +
            $"{group.Ids.Length} IDs " + (Expanded == Visibility.Visible ? "⌃" : "⌄");
        public IEnumerable<Variant> Variants => Expanded == Visibility.Visible
            ? group.Ids.OrderByDescending(id => id.ToString() == window.SearchBox.Text.Trim())
                .Select(id => new Variant(id, window._pins.Contains(id))) : [];
        public string SelectionLabel => Count == 1 ? $"ID {group.Ids.First(window._pins.Contains)}"
            : Count == group.Ids.Length ? $"All {Count} variants" : $"{Count} of {group.Ids.Length} variants";
        public string Detail
        {
            get
            {
                var type = group.Support ? "Support" : group.Ids[0] switch
                {
                    70000060 or 70000062 or 70000100 => "Skill rune",
                    11000020 => "Card set",
                    _ => group.Category switch
                    {
                        1 => "Skill effect", 2 => "Engraving", 3 => "Equipment", 7 => "Battle item",
                        10 => "Class effect", _ => "Buff"
                    },
                };
                return group.Ids.Length == 1 || group.Duration <= 0
                    ? $"{type} · ID {group.Ids[0]}" : $"{type} · {group.Duration / 1000.0:0.##}s";
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    private void RefreshList()
    {
        var query = SearchBox.Text.Trim();
        Placeholder.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var button in new[] { Suggested, All, Selected })
            button.SetResourceReference(BackgroundProperty, button == _filter ? "SelectionBrush" : "ControlBackgroundBrush");
        var source = _filter == Suggested ? _suggestions : _filter == Selected ? _rows.Where(r => r.HasSelection) : _rows;
        var matches = source.Where(r => r.Group.Matches(query)).ToArray();
        Available.ItemsSource = matches;
        if (matches.Length > 0) Available.ScrollIntoView(matches[0]);
        CountLabel.Text = _filter == Suggested ? $"{_availableIds:N0} buff IDs" :
            matches.Length == 1 ? "1 result" : $"{matches.Length:N0} results";
        NoMatches.Text = matches.Length > 0 ? "" : _filter == Selected ? "No personal buffs selected." : "No matching buffs.";
    }

    private void RefreshSelection()
    {
        var chosen = _rows.Where(r => r.HasSelection).ToArray();
        Priorities.ItemsSource = chosen;
        PriorityHeading.Text = $"Your priority buffs ({chosen.Length})";
        NoPriorities.Visibility = chosen.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Summary.Text = $"{chosen.Length} {(chosen.Length == 1 ? "buff" : "buffs")} selected" +
            (Support ? "  ·  Support buffs included" : "  ·  Personal selection only");
        Preview(chosen);
    }

    private void Filter_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        _filter = (Button)sender;
        Expand(null);
        RefreshList();
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        _filter = SearchBox.Text.Length == 0 ? Suggested : All;
        RefreshList();
        Expand(int.TryParse(SearchBox.Text, out var id) ? _rows.FirstOrDefault(r => r.Group.Ids.Contains(id)) : null);
    }

    private void Expand(Row? row)
    {
        var old = _expanded;
        _expanded = row;
        old?.Refresh();
        row?.Refresh();
    }

    private void Expand_Click(object sender, RoutedEventArgs e)
    {
        var row = (Row)((Button)sender).DataContext;
        Expand(_expanded == row ? null : row);
    }

    private void Toggle_Click(object sender, RoutedEventArgs e)
    {
        var row = (Row)((Button)sender).DataContext;
        // Removing a partially selected group from the right must never add its remaining IDs.
        if (ItemsControl.ContainerFromElement(Priorities, (Button)sender) != null || row.Count == row.Group.Ids.Length)
            _pins.ExceptWith(row.Group.Ids);
        else
            _pins.UnionWith(row.Group.Ids);
        Changed(row);
    }

    private void Variant_Click(object sender, RoutedEventArgs e)
    {
        if (_expanded is not { } row || sender is not CheckBox { DataContext: Variant variant } check) return;
        if (check.IsChecked == true) _pins.Add(variant.Id);
        else _pins.Remove(variant.Id);
        Changed(row);
    }

    private void Changed(Row row)
    {
        row.Refresh();
        if (_filter == Selected && !row.HasSelection) RefreshList();
        RefreshSelection();
    }

    private void Support_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _rows.Where(r => r.Group.Support)) row.Refresh();
        RefreshSelection();
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        _pins.Clear();
        KeepSupport.IsChecked = true;
        Expand(null);
        RefreshList();
        RefreshSelection();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _save(new(Support, [.. _pins.Order()]));
            DialogResult = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Status.Text = $"Couldn't save the selection. {ex.Message}";
        }
    }

    private sealed record HudIcon(string Icon, string Name, string Stack, string Timer, string Edge, string Fallback = "?");

    private void Preview(Row[] chosen)
    {
        // Use the same example icons in either row. Only the preview invents timers and stack counts.
        const string gold = "#FFDB78", green = "#B5DC7C";
        HudIcon Sample(Row row, string colour) => new(row.Icon, row.Name, row.Icon == "ability_235" ? "× 6" : "",
            row.Group.Duration is > 0 and < 120000 ? $"{Math.Max(1, row.Group.Duration / 1250)}s" : "", colour);
        var upper = chosen.Where(r => !Support || !r.Group.Support).Select(r => Sample(r, gold)).ToList();
        var lower = _suggestions.Where(r => !r.HasSelection && !r.Group.Support).Take(6).Select(r => Sample(r, green)).ToList();
        foreach (var (icon, time) in new[] { ("buff_839", "18s"), ("buff_837", "8s"), ("buff_840", "3s"), ("buff_838", "5s") })
            if (Support || !chosen.Any(r => r.Icon == icon))
                (Support ? upper : lower).Add(new(icon, "Support buff", "", time, Support ? gold : green));
        if (upper.Count > 11)
            upper = [new("", "More selected buffs", "", "", gold, $"+{upper.Count - 10}"), .. upper.Take(10)];
        lower.Insert(0, new("", "Buff group", "", "", green, "+"));
        Upper.ItemsSource = upper;
        Lower.ItemsSource = lower;
    }

    private async void Icon_Loaded(object sender, RoutedEventArgs e)
    {
        var view = (Image)sender;
        var key = view.DataContext is HudIcon sample ? sample.Icon : view.DataContext as string;
        if (string.IsNullOrEmpty(key) || _atlas == null) return;
        if (!_icons.TryGetValue(key, out var task))
            _icons[key] = task = ReadIconAsync(key, _lifetime.Token);
        try { view.Source = await task; }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private Task<BitmapSource?> ReadIconAsync(string key, CancellationToken token) => Task.Run(async () =>
    {
        await _worker.WaitAsync(token);
        try { return await _atlas!.ReadAsync(key, token); }
        finally { _worker.Release(); }
    }, token);
}
