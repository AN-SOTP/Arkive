using System.IO;
using System.Windows;
using Arkive.Core.Audio;
using Microsoft.Win32;

namespace Arkive.App;

internal sealed record MusicSaveRequest(string Path, MusicTags Tags, int Plays, int Fade, bool Tail);

public partial class MusicExportWindow : Window
{
    private readonly MusicPick _pick;
    internal MusicSaveRequest? Request { get; private set; }

    internal MusicExportWindow(MusicPick pick)
    {
        InitializeComponent();
        _pick = pick;
        Version.Text = $"{pick.Version.Label}  ·  {pick.Version.Sound.Name}";
        TrackTitle.Text = pick.Entry.Title;
        Album.Text = pick.Entry.Album;
        Plays.ItemsSource = Enumerable.Range(1, 16).ToArray();
        Plays.SelectedItem = pick.Plays;
        Plays.IsEnabled = pick.Version.Loops;
        ((System.Windows.Controls.ComboBoxItem)Ending.Items[1]).IsEnabled = pick.Version.Parts[^1].SegmentMs != null;
    }

    private void Choose_Click(object sender, RoutedEventArgs e)
    {
        var ext = Format.SelectedIndex == 1 ? "flac" : "wav";
        var title = TrackTitle.Text.Trim();
        if (title.Length == 0) title = _pick.Entry.Title;
        var name = string.Join("_", title.Split(Path.GetInvalidFileNameChars()));
        var dialog = new SaveFileDialog
        {
            Title = "Save music", FileName = name + "." + ext, AddExtension = true,
            DefaultExt = "." + ext, Filter = $"{ext.ToUpperInvariant()} audio|*.{ext}", OverwritePrompt = true
        };
        while (true)
        {
            if (dialog.ShowDialog(this) != true) return;
            if (Path.GetExtension(dialog.FileName).Equals("." + ext, StringComparison.OrdinalIgnoreCase)) break;
            if (!AudioDialogs.ChooseAgain(this, dialog.FileName, ext)) return;
            dialog.FileName = Path.ChangeExtension(dialog.FileName, ext);
        }
        Request = new(dialog.FileName, new(title, Album.Text.Trim(), _pick.Version.Sound.Name,
            $"{_pick.Version.Label} · {Plays.SelectedItem} pass(es)"), (int)Plays.SelectedItem,
            Ending.SelectedIndex switch { 2 => 3, 3 => 8, _ => 0 }, Ending.SelectedIndex == 1);
        DialogResult = true;
    }
}

public partial class MainWindow
{
    private CancellationTokenSource? _musicExport;

    private async void MusicExport_Click(object sender, RoutedEventArgs e)
    {
        if (_musicExport != null) { _musicExport.Cancel(); return; }
        if (SelectedPick is not { } pick || _musicCatalog is not { } catalog) return;
        var dialog = new MusicExportWindow(pick) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Request is not { } save) return;
        var button = (System.Windows.Controls.Button)sender;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_musicLifetime.Token);
        _musicExport = cancel;
        button.Content = "Cancel export";
        MusicCount.Text = $"Exporting {pick.Entry.Title}…";
        try
        {
            var timeline = await MusicTimeline.LoadAsync(pick.Version, save.Plays, catalog, SoundPreview, cancel.Token);
            await Task.Run(() => MusicExport.Save(save.Path, timeline, save.Tags, save.Fade, save.Tail, true, cancel.Token), cancel.Token);
            MusicCount.Text = $"Saved {save.Path}";
        }
        catch (OperationCanceledException) { MusicCount.Text = "Export cancelled."; }
        catch (Exception ex) { MusicCount.Text = $"Export failed. {ex.Message}"; }
        finally
        {
            _musicExport = null;
            button.Content = "Export…";
        }
    }
}
