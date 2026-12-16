using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Arkive.App;
using Arkive.Core.Audio;
using static Program;

internal static class MusicChecks
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    public static async Task VerifyAsync(string root, string? shots)
    {
        MusicPhaseChecks.CheckAudio();
        var sound = new SoundEvent("bgm_login_ocean", "s_bgm_all", 42, [2, 1]);
        var v = new MusicVersion("Intro → loop", sound, [new(1), new(2)], true);
        var cue = new MusicTimeline(v, [new(8000, 1, [11, 12]), new(8000, 1, [21, 22, 23])], 2);
        var audio = new MusicOutput(cue);
        var buffer = new byte[24];
        Check(audio.Read(buffer, 0, buffer.Length) == 16 &&
              MemoryMarshal.Cast<byte, short>(buffer.AsSpan(0, 16)).SequenceEqual((short[])[11, 12, 21, 22, 23, 21, 22, 23]),
            "Intro, loop count or end incorrect");
        audio.Frame = 1;
        audio.Repeat(1, 4);
        Check(audio.Read(buffer, 0, buffer.Length) == 24 &&
              MemoryMarshal.Cast<byte, short>(buffer.AsSpan()).SequenceEqual((short[])[12, 21, 22, 12, 21, 22, 12, 21, 22, 12, 21, 22]),
            "A–B loop failed across a buffer boundary");
        audio.Repeat(-1, -1);
        audio.Frame = 6;
        Check(audio.Read(buffer, 0, buffer.Length) == 4 && audio.Read(buffer, 0, buffer.Length) == 0, "Seek or stop failed");

        var packages = Directory.CreateDirectory(Path.Combine(root, "Packages")).FullName;
        var catalog = SoundCatalog.Build(Directory.CreateDirectory(SoundCatalog.AudioRootFor(packages)).FullName, []);
        var entries = new List<MusicEntry>();
        var formats = new Dictionary<uint, WemFormat>();
        string[] names = ["Phantom Astalgia", "Concerto of the Abyss", "Shadow of Nightmare", "Primordial Nightmare",
            "Thaemine the Lightqueller", "Apocalypse Poem", "Thaemine, Conqueror of Stars", "Apocalypse Poem",
            "Open Seas", "Song of Valor", "Sweet Dreams, My Dear (Acoustic Guitar Ver.)"];
        for (uint i = 0; i < 350; i++)
        {
            uint id = 10000 + i;
            formats.Add(id, new(WemFormat.WwiseVorbis, 2, 44100, 44100 * (199 - i % 32)));
            var variants = new[] { "2D", "3D L", "3D S" }.Select(label =>
            {
                string name = $"bgm_global_jukebox_m{i + 71}_{label.Replace(' ', '_').ToLowerInvariant()}_play";
                return new MusicVersion(label, new SoundEvent(name, "s_music_global3", SoundCatalog.WwiseId(name), [id]), [new(id)]);
            }).ToArray();
            entries.Add(new(i < names.Length ? names[i] : $"Track {i}", i < 8 ? "Legion Raid" : "Main Theme",
                "Jukebox", $"#{i + 5013}", variants, i + 5013));
        }
        entries.Add(new("Login Ocean", "Login themes", "Login", "", [v]));
        var library = (MusicLibrary)Activator.CreateInstance(typeof(MusicLibrary), Private, null, [entries, formats, null], null)!;
        var data = Directory.CreateDirectory(Path.Combine(root, "music-ui")).FullName;
        var window = new MainWindow(data)
        {
            Width = 1320, Height = 860, Left = -5000, Top = -5000, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual
        };
        void Set(string field, object? value) => typeof(MainWindow).GetField(field, Private)!.SetValue(window, value);
        void Invoke(string method, params object[] args) => typeof(MainWindow).GetMethod(method, Private)!.Invoke(window, args);
        try
        {
            window.Show();
            await Task.Delay(400);
            await UntilAsync(() => window.WorkspaceContent.IsEnabled && !window.BusyOverlay.IsVisible);
            WorkspaceChecks.Open(window, "Explore");
            var button = Control<Panel>(window, "WorkspacePages").Children.OfType<Button>().Single(b => b.Content as string == "Music");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            Check(window.MusicTab.IsSelected, "Music destination missing");
            Check(typeof(MainWindow).GetMethod("ViewsFor", Private)!.Invoke(window, [window.MusicTab]) is Array { Length: 0 },
                "Opening Music scheduled package workspace work");
            Set("_libraryRootPath", packages);
            Set("_soundCatalog", catalog);
            window.ShowMusic(library, catalog);
            window.UpdateLayout();
            Check(window.MusicGrid.Items.Count == 351, "Music was truncated");
            window.MusicSearch.Text = "Apocalypse Poem";
            Check(window.MusicGrid.Items.Count == 2, "Duplicate titles were combined");
            window.MusicSearch.Text = "Phantom";
            window.MusicVersions.SelectedIndex = 2;
            Check(window.MusicEvent.Text.EndsWith("_3d_s_play"), "Variant selection did not update");
            var opening = (ContextMenuEventArgs)Activator.CreateInstance(typeof(ContextMenuEventArgs), Private, null, [window.MusicGrid, true], null)!;
            window.MusicGrid.RaiseEvent(opening);
            Check(!opening.Handled && window.MusicStarMenu.Header as string == "Add to favourites", "Missing Music context menu");
            var item = window.MusicStarMenu;
            item.Style ??= (Style)window.FindResource(typeof(MenuItem));
            item.ApplyTemplate();
            var slot = (FrameworkElement)item.Template.FindName("MenuIconSlot", item);
            Check(slot.Visibility == Visibility.Collapsed, "An iconless context menu reserved empty space");
            item.Icon = new TextBlock { Text = "★" };
            Check(slot.Visibility == Visibility.Visible, "Shared menu template hid a real icon");
            item.Icon = null;
            item.IsCheckable = true;
            Check(slot.Visibility == Visibility.Visible, "Shared menu template hid a checkmark column");
            item.IsCheckable = false;
            window.MusicStarMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            window.MusicSearch.Text = "";
            window.MusicStars.IsChecked = true;
            window.MusicStars.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(window.MusicGrid.Items.Count == 1 && window.MusicVersions.SelectedIndex == 2, "Favourite version was lost");
            Check(window.MusicStars.Content.ToString()!.Contains("Favourites only"), "Music favourites filter was unclear");
            window.MusicAlbum.SelectedItem = "Main Theme";
            Check(window.MusicGrid.Items.Count == 0 && window.MusicCount.Text.Contains("No favourites"), "Favourites filter ignored album or gave no guidance");
            window.MusicAlbum.SelectedIndex = 0;
            window.MusicSearch.Text = "Nightmare";
            Check(window.MusicGrid.Items.Count == 0, "Favourites filter ignored search");
            window.MusicSearch.Clear();
            Check(window.MusicGrid.Items.Count == 1 && window.MusicVersions.SelectedIndex == 2, "Clearing search lost a favourite version");
            window.MusicStars.IsChecked = false;
            window.MusicStars.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            window.MusicSection.SelectedItem = "Intro + loop";
            Check(window.MusicGrid.Items.Count == 1 && window.MusicPlays.IsEnabled, "Sequence filter failed");
            window.MusicSection.SelectedItem = "Jukebox";
            window.MusicAlbum.SelectedItem = "Legion Raid";
            Check(window.MusicGrid.Items.Count == 8, "Wrong album results");
            Invoke("MusicAddAll_Click", button, new RoutedEventArgs());
            window.MusicQueue.SelectedIndex = 1;
            Invoke("MoveMusic", -1);
            Check(window.MusicQueue.Items.Count == 8 && ((MusicPick)window.MusicQueue.Items[0]).Entry == entries[1], "Queue order failed");
            window.MusicAlbum.SelectedIndex = 0;
            Set("_playing", new MusicPick(entries[0], entries[0].Versions[2], 1));
            window.MusicToggle.IsEnabled = true;
            Invoke("SetMusicActivity", "Playing");
            var active = (MusicRow)window.MusicGrid.Items[0];
            window.UpdateLayout();
            var target = (DataGridRow)window.MusicGrid.ItemContainerGenerator.ContainerFromIndex(1);
            var rightClick = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Right)
                { RoutedEvent = UIElement.PreviewMouseRightButtonDownEvent, Source = target };
            Invoke("MusicGrid_RightClick", window.MusicGrid, rightClick);
            Invoke("MusicGrid_DoubleClick", window.MusicGrid, rightClick);
            Check(window.MusicGrid.SelectedIndex == 1 && active.Activity == "Playing", "Right-click played or targeted the wrong recording");
            var queue = window.MusicQueue;
            queue.ContextMenu.PlacementTarget = queue;
            queue.SelectedIndex = 0;
            var queueOpening = (ContextMenuEventArgs)Activator.CreateInstance(typeof(ContextMenuEventArgs), Private, null, [queue, true], null)!;
            queue.RaiseEvent(queueOpening);
            Check(!queueOpening.Handled && window.QueueStarMenu.Header as string == "Add to favourites", "Queue menu did not target this version");
            window.QueueStarMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(window.MusicGrid.Items.OfType<MusicRow>().Single(row => row.Entry == entries[1]).Star == "★", "Queue favourite was not applied");
            window.QueueStarMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            active = (MusicRow)window.MusicGrid.Items[0];
            window.MusicShuffle.IsChecked = true;
            Invoke("MusicNextInQueue_Click", button, new RoutedEventArgs());
            var order = (List<MusicPick>)typeof(MainWindow).GetField("_order", Private)!.GetValue(window)!;
            Check(queue.Items.Count == 9 && ReferenceEquals(order[0], queue.Items[0]) && order[0].Entry == entries[1],
                "Play next did not insert the requested recording under shuffle");
            queue.SelectedIndex = 0;
            window.MusicShuffle.IsChecked = false;
            Invoke("MusicRemove_Click", button, new RoutedEventArgs());
            Check(active.Activity == "Playing" && ((MusicRow)window.MusicGrid.SelectedItem).Activity == "", "Selection stole playback highlight");
            window.MainTabControl.SelectedItem = window.SoundsTab;
            window.MainTabControl.SelectedItem = window.MusicTab;
            window.UpdateLayout();
            Check(ReferenceEquals(active, window.MusicGrid.SelectedItem) && window.MusicVersions.SelectedIndex == 2,
                "Tab return rebuilt rows or lost the current recording");
            window.MusicSearch.Text = "Nightmare";
            Check(window.MusicReveal.Visibility == Visibility.Visible && active.Activity == "", "No way back from a filtered list");
            window.MusicReveal.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(window.MusicReveal.Visibility == Visibility.Collapsed && window.MusicVersions.SelectedIndex == 2 &&
                window.MusicGrid.SelectedItem is MusicRow { Activity: "Playing" }, "Current song not restored");
            Invoke("SetMusicActivity", "Paused");
            Check(window.MusicGrid.SelectedItem is MusicRow { Activity: "Paused" } && window.MusicToggle.ToolTip as string == "Play", "Pause state missing");
            Invoke("SetMusicActivity", "Playing");
            Check(window.MusicToggle.ToolTip as string == "Pause", "Playing state missing");
            window.MusicSection.SelectedItem = "Jukebox";
            window.MusicGrid.SelectedIndex = 2;
            var single = new MusicTimeline(entries[0].Versions[2], [new(8000, 1, new short[8000 * 199])], 1);
            Set("_musicOutput", new MusicOutput(single) { Frame = 8000 * 68 });
            Set("_peaks", Enumerable.Range(0, 480).Select(i => Math.Abs(Math.Sin(i * .92) * Math.Cos(i * .07))).ToArray());
            window.MusicBar.Visibility = Visibility.Visible;
            window.PlayingTitle.Text = names[0];
            window.PlayingHint.Text = "Legion Raid · 3D S";
            window.UpdateLayout();
            Invoke("DrawMusicWave");
            window.MusicClock.Text = "1:08 / 3:19";
            if (shots != null) Capture(window, shots, "music.png");
            var slider = window.MusicVolume;
            var track = (Track)slider.Template.FindName("PART_Track", slider);
            var grip = (Border)track.Thumb.Template.FindName("Grip", track.Thumb);
            double Edge() => grip.TranslatePoint(new Point(), window.VolumeRail).X;
            double volume = slider.Value;
            slider.Value = slider.Minimum;
            window.UpdateLayout();
            Check(Math.Abs(Edge()) < .51 && slider.FocusVisualStyle == null, $"Gap or focus border at zero. Left {Edge()}");
            slider.Value = slider.Maximum;
            window.UpdateLayout();
            Check(Math.Abs(Edge() + grip.ActualWidth - window.VolumeRail.ActualWidth) < .51,
                $"Gap at full volume. Right {Edge() + grip.ActualWidth} of {window.VolumeRail.ActualWidth}");
            slider.Value = volume;
            Check(window.MusicPosition.ToolTip?.ToString()?.Contains("Track") == true, "Missing track definition");
            Check(Math.Abs(window.MusicElapsed.Rect.Width - window.MusicWave.ActualWidth * 68 / 199) < .01 &&
                window.MusicPeaks.Data != null, "Progress does not clip the played waveform");
            window.Width = 2370;
            window.Height = 910;
            await Task.Delay(120);
            window.UpdateLayout();
            window.MusicClock.Text = "1:08 / 3:19";
            if (shots != null) Capture(window, shots, "music-wide.png");
            window.Width = 980;
            window.Height = 680;
            await Task.Delay(120);
            window.UpdateLayout();
            await UntilAsync(() => !window.BusyOverlay.IsVisible);
            window.MusicClock.Text = "1:08 / 3:19";
            if (shots != null) Capture(window, shots, "music-small.png");
            Check(window.MusicGrid.ActualHeight > 110 && window.MusicWave.ActualWidth > 100, "Library collapsed at minimum size");
            window.MainTabControl.SelectedItem = window.SoundsTab;
            window.UpdateLayout();
            Check(window.MusicBar.IsVisible, "Leaving Music hid playback");
            // Keep the simulated click offline. StepMusic still changes the selection before loading audio.
            Set("_musicCatalog", null);
            Invoke("SetMusicActivity", "");
            var savedOrder = order.ToArray();
            order.Clear();
            Invoke("StepMusic", 1, true);
            Check(window.MusicGrid.SelectedIndex == 1, "Next lost the source row after playback ended");
            order.AddRange(savedOrder);
            Set("_musicCatalog", catalog);
            Invoke("StopMusic");
            Check(window.MusicGrid.Items.OfType<MusicRow>().All(r => r.Activity == ""), "Stopped recording still marked");
            window.Width = 1440;
            window.Height = 900;
            window.MainTabControl.SelectedItem = window.MusicTab;
            var phase = new MusicVersion("Full cycle · 11 segments",
                new("bgm_valhatrond_ed_04_m04_battle_kamen", "s_bgm_commanderraid", 4, [10000,10001]),
                [new(10000, ExitMs: 88000, Repetitions: 5), new(10001, ExitMs: 45000), new(10000, ExitMs: 88000, Repetitions: 5)], true, 0);
            var raid = new MusicEntry("Thaemine battle", "Legion Raid · Thaemine", "Raids", "Gate 4 · 04 · Battle",
                [phase]) { RaidPlaylists = [70] };
            var controller = new MusicEntry("Valhatrond Ed 04", raid.Album, "Raids", "Gate 4 · Cue",
                [new("Clip · 10000", new("valhatrond_ed_04", "s_bgm_commanderraid", 5, [10000]), [new(10000)])])
                { RaidPlaylists = [70,80] };
            var ready = new MusicVersion("Intro → loop", new("bgm_valhatrond_ed_04_m02_ready", "s_bgm_commanderraid", 6, [10002,10003]),
                [new(10002, ExitMs: 156000), new(10003, ExitMs: 93000)], true);
            var openingCue = new MusicEntry("Thaemine · Ready", raid.Album, "Raids", "Gate 4 · 02 · Ready", [ready]) { RaidPlaylists = [75] };
            var demo = (MusicLibrary)Activator.CreateInstance(typeof(MusicLibrary), Private, null,
                [new List<MusicEntry> { controller, raid, openingCue }, formats, null], null)!;
            var savedQueue = typeof(MainWindow).GetField("_savedQueue", Private)!.GetValue(window);
            window.ShowMusic(demo, catalog);
            window.MusicSection.SelectedItem = "Raids";
            window.MusicStage.SelectedItem = window.MusicStage.Items.OfType<ComboBoxItem>().Single(c => c.Content as string == "Multi-playlist");
            window.UpdateLayout();
            Check(window.MusicGrid.Items.Count == 1 && window.MusicRelated.Items.Count == 1 &&
                ((MusicLink)window.MusicRelated.Items[0]).Pick.Version == phase, "Multi-playlist events did not offer linked raid cues");
            window.MusicRelated.SelectedIndex = 0;
            window.MusicRelated.ContextMenu.PlacementTarget = window.MusicRelated;
            ((MenuItem)window.MusicRelated.ContextMenu.Items[1]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(ReferenceEquals(window.MusicVersions.SelectedItem, phase) && window.MusicDetails.Text.Contains("full sequence"),
                "Related cue did not open the entire cycle");
            window.MusicSection.SelectedItem = "Raids";
            window.MusicStage.SelectedItem = window.MusicStage.Items.OfType<ComboBoxItem>().Single(c => c.Content as string == "Sequences");
            Check(window.MusicGrid.Items.Count == 2, "Raid sequence filter failed");
            window.MusicStage.SelectedIndex = 0;
            window.MusicGrid.SelectedItem = window.MusicGrid.Items.OfType<MusicRow>().First(r => r.Entry == raid);
            var current = new MusicTimeline(ready, [new(1000, 1, new short[156000]),new(1000, 1, new short[93000])], 1);
            var next = new MusicTimeline(phase, [new(1000, 1, new short[88000]),new(1000, 1, new short[45000]),new(1000, 1, new short[88000])], 1);
            var output = new MusicOutput(current) { Frame = 121000 };
            Set("_musicOutput", output);
            Set("_playing", new MusicPick(openingCue, ready, 1));
            var peaks = Enumerable.Range(0, 800).Select(i => Math.Abs(Math.Sin(i * .45) * Math.Cos(i * .023))).ToArray();
            Set("_peaks", peaks);
            window.MusicBar.Visibility = Visibility.Visible;
            window.PlayingTitle.Text = openingCue.Title;
            window.PlayingHint.Text = "Legion Raid · Intro → loop";
            window.MusicToggle.IsEnabled = true;
            Invoke("SetMusicActivity", "Playing");
            window.UpdateLayout();
            Invoke("DrawMusicWave");
            Check(window.MusicPhaseExit.IsEnabled && window.MusicPhasePanel.IsVisible, "Phase controls unreachable");
            Check(window.MusicMarkers.Children.OfType<Grid>().Any(marker => marker.IsHitTestVisible &&
                    marker.ToolTip.ToString()!.Contains("loop begins")) && window.MusicPosition.ToolTip?.ToString()?.Contains("Intro") == true,
                "Intro marker and position label were missing their explanations");
            if (shots != null) Capture(window, shots, "music-phase-controls.png");
            var targetPick = new MusicPick(raid, phase, 1);
            Invoke("ArmPhase", output, targetPick, next, peaks, 0, false);
            window.UpdateLayout();
            Check(window.PhaseStatus.Text.Contains("0:35") && window.PhaseStrip.IsVisible, "Phase countdown was incorrect");
            if (shots != null) Capture(window, shots, "music-phase.png");
            window.PhaseCancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(!window.PhaseStrip.IsVisible && output.Snapshot().Exit < 0, "Cancel left a scheduled switch");
            Invoke("ArmPhase", output, targetPick, next, peaks, 0, false);
            window.PhaseNow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(output.Read(new byte[2200], 0, 2200) == 2200, "Device ran dry across the fade");
            Invoke("UpdateMusicClock");
            Check(output.Music == next && !window.PhaseStrip.IsVisible && window.PlayingTitle.Text == raid.Title &&
                window.MusicGrid.SelectedItem is MusicRow { Activity: "Playing" }, "Transition did not update the player or marker");
            window.MusicGrid.SelectedItem = window.MusicGrid.Items.OfType<MusicRow>().First(r => r.Entry == openingCue);
            Check(window.PhaseResume.IsVisible && window.PhaseResume.Content.ToString()!.Contains("2:02"), "Playlist position was lost");
            Invoke("MusicA_Click", button, new RoutedEventArgs());
            Check(!window.MusicPhaseNow.IsEnabled, "A–B marker was ignored");
            Invoke("MusicResetAB_Click", button, new RoutedEventArgs());
            Check(window.MusicPhaseNow.IsEnabled, "Clearing A–B did not release the phase controls");
            Invoke("StopMusic");
            Check(window.MusicGate.Visibility == Visibility.Collapsed, "Gate list appeared without a selected activity");
            window.MusicSearch.Text = "battle";
            window.MusicShuffle.IsChecked = true;
            window.MusicRepeat.SelectedIndex = 1;
            window.MusicQueueGate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            Check(window.MusicQueueGate.IsVisible && window.MusicJoin.IsVisible && window.MusicJoin.IsChecked == true &&
                window.MusicShuffle.IsChecked == false && window.MusicRepeat.SelectedIndex == 0 &&
                queue.Items.OfType<MusicPick>().Select(p => p.Entry).SequenceEqual([openingCue, raid]),
                "Queue gate lost a filtered cue, added an unnumbered controller or used the wrong order");
            var queued = new MusicOutput(current) { Frame = 121000 };
            Set("_musicOutput", queued);
            Set("_playing", order[0]);
            Invoke("SyncQueue");
            Invoke("SetMusicActivity", "Playing");
            Set("_joiningQueue", true);
            Invoke("ArmPhase", queued, order[1], next, peaks, 0, false);
            Check(queued.Snapshot().Exit == current.Frames && window.PhaseStatus.Text.Contains("Next in queue"),
                "A queue transition was scheduled at an intermediate segment exit");
            window.MusicJoin.IsChecked = false;
            window.MusicJoin.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(queued.Snapshot().Exit < 0, "Disabling joins left a scheduled cue");
            window.MusicJoin.IsChecked = true;
            Set("_joiningQueue", true);
            Invoke("ArmPhase", queued, order[1], next, peaks, 0, false);
            var stream = new byte[2 * (current.Frames - queued.Frame + 12)];
            Check(queued.Read(stream, 0, stream.Length) == stream.Length, "Gate cue playback stopped between entries");
            Invoke("UpdateMusicClock");
            Check(window.PlayingTitle.Text == raid.Title && window.MusicQueue.SelectedIndex == 1 && queued.Frame == 12 &&
                window.MusicMarkers.Children.OfType<Grid>().Any(m => m.ToolTip.ToString()!.Contains("Segment")),
                "Queue selection, timeline or segment marker did not follow the automatic handoff");
            Invoke("StopMusic");
            const string album = "Kazeros Raid · Denouement · Final Day";
            MusicEntry Scene(string name, string title, uint source)
            {
                var evt = new SoundEvent("bgm_death_" + name, "s_bgm_kazerothraid_finalact", source, [source]);
                var position = RaidMusic.Position(evt.Name);
                return new(title, album, "Raids", position.OrderLabel + "Cutscene",
                    [new("Timed cue", evt, [new(source, ExitMs: (source - 9900) * 1000)])]);
            }
            var ending = Scene("06_m01_scene_fallingcastle", "Diaspero Collapses · Falling Castle", 10006);
            var normal = Scene("04_m11_1_scene_clear_normal", "Raging Sandstorm Within Illusions · Normal ending", 10003);
            var hidden = Scene("04_m12_2_scene_clear_tohiddengate", "Beyond the Storm · Hidden route", 10004);
            var extra = Scene("05_m01_scene_entry", "Land of Death and Order", 10005);
            var entry = Scene("04_m01_scene_entry", "Abyssal Horn Rises", 10000);
            var meet = Scene("04_m04_scene_meetkazeroth", "Archdemon Kazeros", 10001);
            var change = Scene("04_m07_scene_to3rdphase", "To the Flickering Land", 10002);
            var scenes = new List<MusicEntry> { ending, normal, hidden, entry, extra, meet, change };
            window.MusicSearch.Clear();
            window.ShowMusic((MusicLibrary)Activator.CreateInstance(typeof(MusicLibrary), Private, null,
                [scenes, formats, null], null)!, catalog);
            window.MusicSection.SelectedItem = "Raids";
            window.MusicAlbum.SelectedItem = album;
            window.MusicGate.SelectedIndex = 1;
            Check(window.MusicGrid.Items.OfType<MusicRow>().Select(r => r.Entry).SequenceEqual([entry, meet, change, normal, ending]),
                "Gate 2 filter included hidden-route music or lost its ending");
            window.MusicGate.SelectedIndex = 2;
            window.MusicQueueGate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            Check(queue.Items.OfType<MusicPick>().Select(p => p.Entry).SequenceEqual([entry, meet, change, hidden, extra, ending]),
                "Gate 2 hidden queue mixed in the normal ending or misplaced Falling Castle");
            if (shots != null) Capture(window, shots, "music-gate.png");
            var aliased = new MusicVersion("Timed loop", new("bgm_death_03_m01_scene_entry_skipend",
                "s_bgm_kazerothraid_finalact", 52, [10000]), [new(10000, ExitMs: 113500)], true) { PlaylistId = 28611325 };
            var restored = new MusicVersion("Resumed · Timed loop", new("bgm_death_03_m02_ready",
                "s_bgm_kazerothraid_finalact", 53, [10000]), [new(10000, ExitMs: 113500)], true)
                { PlaylistId = 28611325, ResumedPlaylist = 28611325 };
            var skip = new MusicEntry("Stairs of Worship · Skip", album, "Raids", "Gate 1 · 03.01 · Skip", [aliased]);
            var prepare = new MusicEntry("Abyss Lord Kazeros · Ready", album, "Raids", "Gate 1 · 03.02 · Ready", [restored]);
            scenes.AddRange([skip, prepare]);
            var combined = (MusicLibrary)Activator.CreateInstance(typeof(MusicLibrary), Private, null, [scenes, formats, null], null)!;
            window.ShowMusic(combined, catalog);
            window.MusicSection.SelectedItem = "Raids";
            window.MusicAlbum.SelectedItem = album;
            window.MusicGate.SelectedIndex = 1;
            window.UpdateLayout();
            Check(window.MusicGate.IsVisible && window.MusicGrid.Items.Count == 1 && window.MusicUses.Items.Count == 2 &&
                window.MusicEvent.Text == prepare.EventName && window.MusicPurpose.Text.Contains("Resumes") &&
                !window.MusicInspect.IsEnabled, "Shared gate music did not open on the ready event");
            if (shots != null) Capture(window, shots, "music-events.png");
            window.MusicUses.SelectedIndex = 1;
            Check(window.MusicEvent.Text == skip.EventName && window.MusicPurpose.Text.Contains("skipped") &&
                window.MusicInspect.IsEnabled, "Selecting a shared recording did not update its event and inspection target");
            var aliasPick = new MusicPick(skip, aliased, 1);
            Set("_playing", aliasPick);
            Invoke("SetMusicActivity", "Playing");
            window.MusicSearch.Text = "ready";
            Check(window.MusicGrid.SelectedItem is MusicRow { Activity: "Playing" } && !window.MusicReveal.IsVisible,
                "Playing marker did not follow another use of the same music");
            Invoke("RevealMusic", aliasPick, true);
            Check(window.MusicEvent.Text == skip.EventName, "Reveal discarded the source event");
            Invoke("StopMusic");
            window.MusicSearch.Clear();
            var activities = Enumerable.Range(1, 4).Select(gate =>
            {
                var evt = new SoundEvent($"bgm_valhatrond_ed_{gate:00}_m02_ready", "s_bgm_commanderraid",
                    (uint)gate, [(uint)(10000 + gate)]);
                return new MusicEntry($"Thaemine · Gate {gate}", "Legion Raid · Thaemine", "Raids", $"Gate {gate} · Ready",
                    [new("Timed loop", evt, [new((uint)(10000 + gate))], true)]);
            }).ToList();
            activities.Add(new("Arrival", "Sea of Indolence", "Abyssal Dungeons", "Entrance",
                [new("Cue", new("bgm_gatepara_c_01_m00_mscene_start", "s_bgm_ocean2", 55, [10006]), [new(10006)])]));
            window.ShowMusic((MusicLibrary)Activator.CreateInstance(typeof(MusicLibrary), Private, null,
                [activities, formats, null], null)!, catalog);
            window.MusicSection.SelectedItem = "Raids";
            Check(window.MusicGate.Visibility == Visibility.Collapsed, "Mixed activities displayed one shared gate list");
            window.MusicAlbum.SelectedItem = "Legion Raid · Thaemine";
            Check(window.MusicGate.Items.Count == 5 && window.MusicGate.Visibility == Visibility.Visible,
                "Thaemine should offer four gates and All gates");
            window.MusicGate.SelectedIndex = 4;
            Check(window.MusicGrid.Items.Count == 1 && window.MusicEvent.Text.Contains("_04_"), "Gate 4 returned the wrong music");
            window.MusicSection.SelectedItem = "Abyssal Dungeons";
            window.MusicAlbum.SelectedItem = "Sea of Indolence";
            Check(window.MusicGate.Visibility == Visibility.Collapsed && window.MusicGrid.Items.Count == 1 &&
                window.MusicQueueGate.Visibility == Visibility.Collapsed, "A single-stage dungeon inherited a gate or route");
            Set("_savedQueue", savedQueue);
            window.ShowMusic(library, catalog);
            Invoke("SaveMusicQueue");
            Console.WriteLine("PASS: volume rail endpoints, marker help, gate queue, cancellation and player handoff");
            Console.WriteLine("PASS: raid playlists, linked cues, full cycles and sequence filters");
            Console.WriteLine("PASS: no package load, row highlights, hidden track reveal, tab return, context favourites and clipped waveform");
            Console.WriteLine("PASS: music library, favourites, variants, filtering, queue, transport, seeking, repeats and A–B");
        }
        finally { window.Close(); }
        var reopened = new MainWindow(data)
        {
            Left = -5000, Top = -5000, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual
        };
        try
        {
            reopened.Show();
            reopened.ShowMusic(library, catalog);
            Check(reopened.MusicQueue.Items.Count == 8 &&
                  ((MusicPick)reopened.MusicQueue.Items[0]).Entry == entries[1], "Queue changed on restart");
            reopened.MusicStars.IsChecked = true;
            reopened.MusicStars.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(reopened.MusicGrid.Items.Count == 1 && reopened.MusicEvent.Text.EndsWith("_3d_s_play"),
                $"Saved favourite did not resolve to the preferred recording. Count {reopened.MusicGrid.Items.Count}, event {reopened.MusicEvent.Text}");
            Console.WriteLine("PASS: queue and favourite version restored on restart");
        }
        finally { reopened.Close(); }
    }
}
