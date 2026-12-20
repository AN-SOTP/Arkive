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
        MusicPhaseChecks.CheckAudio(root);
        var sound = new SoundEvent("bgm_login_ocean", "s_bgm_all", 42, [2, 1]);
        var v = new MusicVersion("Intro → loop", sound, [new(1), new(2)], true);
        var cue = new MusicTimeline(v, [new(8000, 1, [11, 12]), new(8000, 1, [21, 22, 23])], 2);
        var audio = new MusicOutput(cue);
        var buffer = new byte[48];
        Check(audio.WaveFormat.BitsPerSample == 32 && audio.WaveFormat.SampleRate == 8000 &&
              audio.Read(buffer, 0, buffer.Length) == 32 &&
              MemoryMarshal.Cast<byte, float>(buffer.AsSpan(0, 32)).ToArray().Select(s => s * 32768)
                .SequenceEqual((float[])[11, 12, 21, 22, 23, 21, 22, 23]),
            "Intro, loop count or end incorrect");
        audio.Frame = 1;
        audio.Repeat(1, 4);
        Check(audio.Read(buffer, 0, buffer.Length) == 48 &&
              MemoryMarshal.Cast<byte, float>(buffer.AsSpan()).ToArray().Select(s => s * 32768)
                .SequenceEqual((float[])[12, 21, 22, 12, 21, 22, 12, 21, 22, 12, 21, 22]),
            "A–B loop failed across a buffer boundary");
        audio.Repeat(-1, -1);
        audio.Frame = 6;
        Check(audio.Read(buffer, 0, buffer.Length) == 8 && audio.Read(buffer, 0, buffer.Length) == 0, "Seek or stop failed");

        var packages = Directory.CreateDirectory(Path.Combine(root, "Packages")).FullName;
        var catalog = SoundCatalog.Build(Directory.CreateDirectory(SoundCatalog.AudioRootFor(packages)).FullName, []);
        var entries = new List<MusicEntry>();
        var formats = new Dictionary<uint, WemFormat>();
        const uint sharedLeft = 39102960;
        formats.Add(sharedLeft, new(WemFormat.WwiseVorbis, 2, 44100, 44100 * 199));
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
                var source = i < 2 && label == "3D L" ? sharedLeft : id;
                return new MusicVersion(label, new SoundEvent(name, "s_music_global3", SoundCatalog.WwiseId(name), [source]), [new(source)]);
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
            Task LoadMusic() => (Task)typeof(MainWindow).GetMethod("OpenMusicAsync", Private)!.Invoke(window, null)!;
            window.Width = 980;
            var missingIndex = LoadMusic();
            window.UpdateLayout();
            var bar = window.MusicProgress;
            Check(bar.IsVisible && !bar.IsIndeterminate && bar.Value is > 0 and < 100 &&
                Math.Abs(bar.ActualWidth - window.MusicGrid.ActualWidth) < 1, "Loading bar did not span the music table");
            await missingIndex;
            Check(!bar.IsVisible && window.SoundProgress.Visibility != Visibility.Visible &&
                window.MusicCount.Text.Contains("index"), "Missing index left a progress bar or lost the hint");
            window.Width = 1320;
            Set("_soundCatalog", catalog);
            Set("_soundCatalogRoot", catalog.AudioRoot);
            await LoadMusic();
            window.UpdateLayout();
            Check(bar.IsVisible && bar.Value == 100 && Math.Abs(bar.ActualWidth - window.MusicGrid.ActualWidth) < 1,
                "The loaded catalogue did not fill the progress bar");
            var tableTop = window.MusicGrid.TranslatePoint(new Point(), window).Y;
            await UntilAsync(() => !bar.IsVisible);
            window.UpdateLayout();
            Check(window.MusicGrid.TranslatePoint(new Point(), window).Y == tableTop, "Hiding progress moved the track list");
            window.ShowMusic(library, catalog);
            window.UpdateLayout();
            Check(window.MusicGrid.Items.Count == 351, "Music was truncated");
            window.MusicSearch.Text = entries[0].Versions[1].Sound.Name;
            window.MusicQueueResults.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(window.MusicQueue.Items.Count == 1 && ((MusicPick)window.MusicQueue.Items[0]).Version == entries[0].Versions[1],
                "Queue results lost the exact event version");
            window.MusicVersions.SelectedIndex = 2;
            window.MusicQueueResults.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(((MusicPick)window.MusicQueue.Items[1]).Version == entries[0].Versions[2],
                "Queue results ignored the manual selection");
            Invoke("ClearQueue");
            window.MusicSearch.Text = sharedLeft.ToString();
            window.MusicVersions.SelectedIndex = 2;
            window.MusicQueueResults.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(window.MusicQueue.Items.OfType<MusicPick>().Select(p => p.Version)
                .SequenceEqual([entries[0].Versions[2], entries[1].Versions[1]]),
                "Queue results lost the manual override, the unselected source match or the search order");
            Invoke("ClearQueue");
            window.MusicSearch.Clear();
            Check(window.MusicHeader.Score.IsVisible, "All music lost its musical staff");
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
            window.MusicQueueResults.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(window.MusicQueue.Items.OfType<MusicPick>().Single().Version == entries[0].Versions[2],
                "Queue results lost the favourite version");
            Invoke("ClearQueue");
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
            Check(window.MusicLayouts.IsVisible && !window.MusicHeader.IsVisible && !window.MusicHero.IsVisible,
                "The Jukebox displayed a collection banner or an empty cover when artwork was unavailable");
            window.MusicCoverView.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            window.UpdateLayout();
            Check(window.MusicGallery.IsVisible && window.MusicGallery.Items.Count == 8 && !window.MusicGrid.IsVisible &&
                window.MusicGallery.ContextMenu == window.MusicGrid.ContextMenu, "Cover view lost the list actions or album filter");
            window.MusicGallery.SelectedIndex = 2;
            Check(window.MusicGrid.SelectedIndex == 2 && window.MusicTitle.Text == entries[2].Title,
                "Cover selection did not reach the player");
            window.MusicListView.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(window.MusicGrid.IsVisible && window.MusicGrid.SelectedIndex == 2 && window.MusicGallery.ItemsSource == null,
                "List view reset the selection or kept building hidden covers");
            window.MusicGrid.SelectedIndex = 0;
            Invoke("MusicAddAll_Click", button, new RoutedEventArgs());
            window.MusicQueue.SelectedIndex = 1;
            Invoke("MoveMusic", -1);
            Check(window.MusicQueue.Items.Count == 8 && ((MusicPick)window.MusicQueue.Items[0]).Entry == entries[1], "Queue order failed");
            window.MusicAlbum.SelectedIndex = 0;
            window.MusicCoverView.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            window.UpdateLayout();
            window.MusicGallery.SelectedIndex = 349;
            window.MusicGallery.ScrollIntoView(window.MusicGallery.SelectedItem);
            await UntilAsync(() => window.MusicGallery.ItemContainerGenerator.ContainerFromIndex(349) != null);
            Check(window.MusicGallery.ItemContainerGenerator.ContainerFromIndex(0) == null &&
                window.MusicGrid.SelectedIndex == 349, "Cover grid generated off-screen rows or lost the final track");
            window.MusicGallery.SelectedIndex = 0;
            window.MusicListView.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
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
            void TogglePlayerStar() => window.PlayingFavourite.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(window.PlayingFavourite.IsChecked == true && window.PlayingFavourite.IsEnabled, "Player missed the favourite version");
            TogglePlayerStar();
            Check(window.PlayingFavourite.IsChecked == false && active.Star == "" && window.MusicGrid.SelectedIndex == 1 &&
                window.MusicGrid.SelectedItem is MusicRow { Star: "" } && ReferenceEquals(active, window.MusicGrid.Items[0]),
                "Player star changed the browsed recording or rebuilt the library");
            TogglePlayerStar();
            Check(window.PlayingFavourite.IsChecked == true && active.Star == "★" && window.MusicFavourite.Content as string == "☆ Favourite",
                "Playing and selected favourites were confused");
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
            var pinned = order.ToArray();
            window.MusicQueueAdd.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(order.Take(pinned.Length).SequenceEqual(pinned) && order.Distinct().Count() == 10 &&
                queue.Items.Cast<MusicPick>().SequenceEqual(order), "Append reshuffled the order or combined duplicates");
            void UndoEdit() => window.MusicQueueUndo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var beforeCleanup = order.ToArray();
            Invoke("RemoveDuplicates_Click", button, new RoutedEventArgs());
            Check(order.Count == 8 && order[0] == pinned[0], "Removing duplicates lost Play next or left a duplicate");
            UndoEdit();
            Check(window.MusicShuffle.IsChecked == true && order.SequenceEqual(beforeCleanup),
                "Undo did not restore the exact shuffled occurrences");
            queue.SelectedIndex = 9;
            Invoke("MusicRemove_Click", button, new RoutedEventArgs());
            Check(order.SequenceEqual(pinned), "Removing a duplicate changed a different occurrence");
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
            TogglePlayerStar();
            Check(window.PlayingFavourite.IsChecked == false && window.MusicSearch.Text == "Nightmare" &&
                window.MusicGrid.Items.Count == 2, "Starring a hidden track cleared the filter");
            TogglePlayerStar();
            window.MusicReveal.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(window.MusicReveal.Visibility == Visibility.Collapsed && window.MusicVersions.SelectedIndex == 2 &&
                window.MusicGrid.SelectedItem is MusicRow { Activity: "Playing" }, "Current song not restored");
            Invoke("SetMusicActivity", "Paused");
            Check(window.MusicGrid.SelectedItem is MusicRow { Activity: "Paused" } && window.MusicToggle.ToolTip as string == "Play", "Pause state missing");
            window.MusicStars.IsChecked = true;
            window.MusicStars.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            TogglePlayerStar();
            Check(window.MusicGrid.Items.Count == 0 && window.PlayingFavourite.IsChecked == false, "Unstar left a stale favourite");
            TogglePlayerStar();
            Check(window.MusicGrid.Items.Count == 1 && window.MusicVersions.SelectedIndex == 2 &&
                window.MusicGrid.SelectedItem is MusicRow { Activity: "Paused", Star: "★" }, "Paused player did not restore the exact favourite");
            window.MusicStars.IsChecked = false;
            window.MusicStars.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Invoke("SetMusicActivity", "Playing");
            Check(window.MusicToggle.ToolTip as string == "Pause", "Playing state missing");
            window.MusicSection.SelectedItem = "Jukebox";
            window.MusicGrid.SelectedIndex = 2;
            var single = new MusicTimeline(entries[0].Versions[2], [new(8000, 1, new short[8000 * 199])], 1);
            var previewOutput = new MusicOutput(single) { Frame = 8000 * 68 };
            Set("_musicOutput", previewOutput);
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
            var symbols = new HashSet<string>();
            foreach (var level in new[] { 0, .2, .6, 1 })
            {
                slider.Value = level;
                Check(window.MusicVolumeIcon.Data is { } icon && !icon.IsEmpty() && symbols.Add(icon.ToString()),
                    $"Missing or unchanged speaker at {level:P0}");
            }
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
            double waveWidth = window.MusicWave.ActualWidth;
            Invoke("PreviewMusicPosition", waveWidth / 2, false);
            window.UpdateLayout();
            Check(window.MusicHover.IsVisible && !window.MusicHover.IsHitTestVisible && window.MusicHoverTime.Text == "1:39.5" &&
                previewOutput.Frame == 8000 * 68, "Time preview moved playback or blocked the waveform");
            if (shots != null) Capture(window, shots, "music-hover.png");
            Invoke("PreviewMusicPosition", -20d, false);
            Check(window.MusicHoverTime.Text == "0:00.0" && Canvas.GetLeft(window.MusicHoverBadge) == 0, "Hover before track start");
            Invoke("PreviewMusicPosition", waveWidth + 20, false);
            Check(window.MusicHoverTime.Text == "3:19.0" && Canvas.GetLeft(window.MusicHoverBadge) + window.MusicHoverBadge.Width <= waveWidth,
                "Time preview escaped the right edge");
            Invoke("PreviewMusicPosition", waveWidth / 2, true);
            Check(previewOutput.Frame == single.Frames / 2, "Seek and preview disagree");
            previewOutput.Frame = 8000 * 68;
            Invoke("MusicSeek_Leave", window.MusicWave, null!);
            Check(!window.MusicHover.IsVisible, "Time preview remained after pointer exit");
            Invoke("UpdateMusicClock");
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
            Check(window.MusicQueueToggle.IsVisible && window.MusicPlayQueue.IsVisible &&
                window.MusicQueueFooter.ActualWidth >= 260 && window.PlayerQueue.IsVisible,
                "Queue controls missing at minimum size");
            window.MusicQueueToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            Check(queue.IsVisible && queue.ActualHeight > 120 && !window.MusicDetailsScroll.IsVisible,
                "Opening the queue did not give it the available height");
            if (shots != null) Capture(window, shots, "music-small-queue.png");
            window.MusicGrid.SelectedIndex = 1;
            window.UpdateLayout();
            Check(window.MusicDetailsScroll.IsVisible && !queue.IsVisible && window.MusicPlayQueue.IsVisible,
                "Returning to track details hid the queue footer");
            window.MusicGrid.SelectedIndex = 0;
            window.MainTabControl.SelectedItem = window.SoundsTab;
            window.UpdateLayout();
            Check(window.MusicBar.IsVisible, "Leaving Music hid playback");
            window.PlayerQueue.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            Check(window.MusicTab.IsSelected && queue.IsVisible && window.MusicPlayQueue.IsVisible,
                "Player queue shortcut did not open the queue from another page");
            window.MusicQueueToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.MainTabControl.SelectedItem = window.SoundsTab;
            TogglePlayerStar();
            Check(window.PlayingFavourite.IsChecked == false && window.SoundsTab.IsSelected, "Player star switched tabs");
            TogglePlayerStar();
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
            Check(!window.PlayingFavourite.IsEnabled && window.PlayingFavourite.IsChecked == false, "Stopped player retained its star");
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
            window.MusicFavourite.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(window.PlayingFavourite.IsChecked == false, "Queued phase changed the current player's star");
            var targetPick = new MusicPick(raid, phase, 1);
            Invoke("ArmPhase", output, targetPick, next, peaks, 0, false);
            window.UpdateLayout();
            Check(window.PhaseStatus.Text.Contains("0:35") && window.PhaseStrip.IsVisible, "Phase countdown was incorrect");
            if (shots != null) Capture(window, shots, "music-phase.png");
            window.PhaseCancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(!window.PhaseStrip.IsVisible && output.Snapshot().Exit < 0, "Cancel left a scheduled switch");
            Invoke("ArmPhase", output, targetPick, next, peaks, 0, false);
            window.PhaseNow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(output.Read(new byte[4400], 0, 4400) == 4400, "Device ran dry across the fade");
            Invoke("UpdateMusicClock");
            Check(output.Music == next && !window.PhaseStrip.IsVisible && window.PlayingTitle.Text == raid.Title &&
                window.MusicGrid.SelectedItem is MusicRow { Activity: "Playing" }, "Transition did not update the player or marker");
            Check(window.PlayingFavourite.IsChecked == true, "Player star did not follow the new phase");
            TogglePlayerStar();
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
            var stream = new byte[queued.WaveFormat.BlockAlign * (current.Frames - queued.Frame + 12)];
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
            var normal = Scene("04_m11_1_scene_clear_normal", "Raging Sandstorm Within Illusions · Solo / Normal", 10003);
            var hidden = Scene("04_m12_2_scene_clear_tohiddengate", "Beyond the Storm · Hard+", 10004);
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
            Check(window.MusicGate.SelectedItem.ToString()!.Contains("Solo / Normal") &&
                window.MusicQueueGate.Content.ToString()!.Contains("Solo / Normal"), "Missing Solo / Normal selection");
            Check(window.MusicGrid.Items.OfType<MusicRow>().Select(r => r.Entry).SequenceEqual([entry, meet, change, normal]),
                "Gate 2 filter included hidden-route music or lost its ending");
            window.MusicGate.SelectedIndex = 2;
            Check(window.MusicGate.SelectedItem.ToString()!.Contains("Hard+") &&
                window.MusicQueueGate.Content.ToString()!.Contains("Hard+"), "Missing Hard+ selection");
            bool HasEvidence(string label) => window.MusicEvidence.Children.OfType<StackPanel>()
                .Any(p => p.Children.OfType<TextBlock>().Any(t => t.Text == label));
            void FollowLink(MusicDestination link) => Invoke("MusicDestination_Click", new Button { DataContext = link }, new RoutedEventArgs());
            Check(HasEvidence("Listening arrangement") && !HasEvidence("Scene reference"),
                "A gate arrangement implied confirmed scene timing");
            FollowLink(window.MusicDestinations.Items.OfType<MusicDestination>().Single());
            Check(window.MusicGate.SelectedIndex == 2 && window.MusicBack.IsVisible, "A shared gate link switched to Solo / Normal");
            window.MusicBack.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.MusicQueueGate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            Check(queue.Items.OfType<MusicPick>().Select(p => p.Entry).SequenceEqual([entry, meet, change, hidden, extra, ending]),
                "Gate 2 hidden queue mixed in the normal ending or misplaced Falling Castle");
            if (shots != null) Capture(window, shots, "music-gate.png");
            var history = order.Take(2).ToArray();
            var successor = order[3];
            Invoke("FollowQueue", order[2], false);
            Check(window.MusicQueueTotal.Text == "10:18" && order[0].DurationLabel == "1:40" &&
                window.MusicQueueProgress.Text.Contains("3 of 6") && window.MusicQueueProgress.Text.Contains("6:57 left"),
                $"Incorrect queue duration or position {window.MusicQueueTotal.Text} {window.MusicQueueProgress.Text}");
            Invoke("ClearPlayed_Click", button, new RoutedEventArgs());
            Check(order.Count == 4 && order[0].Entry == change && order[0].Current && order[1] == successor,
                "Clearing history lost the current track or changed its successor");
            UndoEdit();
            var restoredOrder = order.ToArray();
            queue.SelectedIndex = 0;
            Invoke("MusicBottom_Click", button, new RoutedEventArgs());
            Check(order.SequenceEqual(restoredOrder.Skip(1).Append(history[0])), "Move to bottom swapped unrelated tracks");
            Invoke("MusicTop_Click", button, new RoutedEventArgs());
            Check(order.SequenceEqual(restoredOrder) && order.Take(2).SequenceEqual(history),
                "Move to top or undo lost the queue history");
            window.MusicShuffle.IsChecked = true;
            Invoke("SyncQueue");
            Check(order.Take(2).SequenceEqual(history) && order[2].Entry == change, "Shuffle moved history or the playing cue");
            window.MusicShuffle.IsChecked = false;
            Invoke("SyncQueue");
            queue.SelectedIndex = 2;
            Invoke("MusicRemove_Click", button, new RoutedEventArgs());
            MusicPick? Step(int delta) => (MusicPick?)typeof(MainWindow).GetMethod("QueueStep", Private)!.Invoke(window, [delta, false]);
            Check(Step(1) == successor && Step(-1) == history[1] && window.MusicUpNext.Text.Contains(successor.Entry.Title),
                "Removing the playing cue lost the next cue or history");
            Invoke("FollowQueue", new MusicPick(extra, extra.Versions[0], 1), true);
            Check(Step(1)?.Entry == ending && queue.SelectedIndex == 3, "Library phase switch restarted the queue");
            Invoke("StopMusic");
            Invoke("ClearQueue");
            Check(window.MusicQueueUndo.IsVisible && queue.Items.Count == 0, "Clearing the queue also hid Undo");
            UndoEdit();
            Check(order.Count == 5 && order[^1].Entry == ending && !window.MusicQueueUndo.IsVisible, "Clear queue could not be undone");
            Invoke("ClearQueue");
            Console.WriteLine("PASS: queue durations, history, duplicate removal, moves and undo");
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
            window.MusicAlbum.SelectedItem = album;
            Check(window.MusicSection.SelectedIndex == 0 && window.MusicGate.Items.Count == 4,
                "All music did not offer both gates and the hidden ending");
            window.MusicGate.SelectedIndex = 3;
            Check(window.MusicGrid.Items.OfType<MusicRow>().Select(r => r.Entry)
                .SequenceEqual([entry, meet, change, hidden, extra, ending]),
                "All music lost hidden-route filtering or cue order");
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
            void AddCue(string group, string name, string id, uint source)
            {
                var evt = new SoundEvent("bgm_" + id, "s_bgm", source, [source]);
                activities.Add(new(id, name, group, "Battle", [new("Timed cue", evt, [new(source)])]));
            }
            AddCue("Raids", "Legion Raid · Akkan", "pandemcl_ed_01_m05_battle_maurg", 10007);
            AddCue("Raids", "Legion Raid · Akkan", "pandemcl_ed_02_m05_battle_illiakan1stphase", 10008);
            AddCue("Raids", "Legion Raid · Akkan", "pandemcl_ed_02_m10_battle_illiakan2ndphase", 10009);
            AddCue("Abyssal Dungeons", "Kayangel", "hgnellasia_ed_m06_battle_tien", 10010);
            AddCue("Abyssal Dungeons", "Kayangel", "cradleel_ed_m04_battle_priuna_in", 10011);
            AddCue("Abyssal Dungeons", "Kayangel", "cradleel_ed_m07_battle_lauriel_1stphase", 10012);
            activities.Add(new("Arrival", "Sea of Indolence", "Abyssal Dungeons", "Entrance",
                [new("Cue", new("bgm_gatepara_c_01_m00_mscene_start", "s_bgm_ocean2", 55, [10006]), [new(10006)])]));
            window.ShowMusic((MusicLibrary)Activator.CreateInstance(typeof(MusicLibrary), Private, null,
                [activities, formats, null], null)!, catalog);
            Check(window.MusicGate.Visibility == Visibility.Collapsed && window.MusicStage.Visibility == Visibility.Collapsed,
                "All music should start without activity filters");
            foreach (var term in new[] { "Thaemine G4", "Thaemine Gate 4", "gate:4 Thaemine" })
            {
                window.MusicSearch.Text = term;
                Check(window.MusicGrid.Items.Count == 1 && window.MusicGrid.SelectedItem is MusicRow { Entry.Raid.Gate: 4 }
                    && window.MusicQueueGate.IsVisible, $"Gate search did not resolve {term}");
            }
            window.MusicSearch.Clear();
            foreach (var name in new[] { "Legion Raid · Akkan", "Kayangel" })
            {
                window.MusicAlbum.SelectedItem = name;
                window.UpdateLayout();
                Check(window.MusicGate.IsVisible && window.MusicGate.Items.Count == 4 && window.MusicGate.SelectedIndex == 0 &&
                    window.MusicStage.IsVisible && window.MusicHeader.Subtitle.Text == "All gates", $"Missing gates in All music for {name}");
                window.MusicGate.SelectedIndex = 3;
                Check(window.MusicGrid.Items.Count == 1 && window.MusicGrid.SelectedItem is MusicRow { Entry.Raid.Gate: 3 } &&
                    window.MusicHeader.Category.Text.EndsWith("GATE 3") && window.MusicQueueGate.IsVisible,
                    $"All music did not activate the selected gate for {name}");
                window.MusicSearch.Text = "no matching cue";
                Check(window.MusicGrid.Items.Count == 0 && window.MusicGate.Items.Count == 4 && window.MusicGate.SelectedIndex == 3,
                    "Search reset the selected gate");
                window.MusicSearch.Clear();
            }
            window.MusicStage.SelectedIndex = 1;
            window.MusicAlbum.SelectedIndex = 0;
            Check(window.MusicGate.Visibility == Visibility.Collapsed && window.MusicStage.Visibility == Visibility.Collapsed &&
                window.MusicStage.SelectedIndex == 0 && window.MusicGrid.Items.Count == activities.Count, "All music kept stale activity filters");
            foreach (var name in new[] { "Kayangel", "Ivory Tower of Chaos" })
            {
                var overview = MusicArtwork.For("All music", name);
                Check(overview.Portrait == null && Enumerable.Range(1, 3).All(g =>
                    MusicArtwork.For("Abyssal Dungeons", name, g) is { Portrait: not null } gate &&
                    (overview.Panorama ?? overview.Scene) != (gate.Panorama ?? gate.Scene)),
                    $"The {name} overview should have a distinct landscape with bosses reserved for gates");
            }
            window.MusicSection.SelectedItem = "Raids";
            Check(window.MusicGate.Visibility == Visibility.Collapsed, "Mixed activities displayed one shared gate list");
            window.MusicAlbum.SelectedItem = "Legion Raid · Thaemine";
            Check(window.MusicGate.Items.Count == 5 && window.MusicGate.Visibility == Visibility.Visible,
                "Thaemine should offer four gates and All gates");
            window.UpdateLayout();
            Check(!window.MusicHeader.Score.IsVisible, "The library score leaked onto raid artwork");
            Check(window.MusicHeader.IsVisible && window.MusicHeader.Subtitle.Text == "All gates" &&
                MusicArtwork.For("Raids", "Legion Raid · Thaemine").Panorama == "thaemine-darkness-unleashed",
                "The full raid needs the wide illustration");
            window.MusicGate.SelectedIndex = 3;
            Check(window.MusicHeader.Subtitle.Text == "Thaemine the Lightqueller", "Missing Gate 3 appearance");
            window.MusicGate.SelectedIndex = 4;
            Check(window.MusicHeader.Subtitle.Text == "Darkness Legion Commander Thaemine" &&
                MusicArtwork.For("Raids", "Legion Raid · Thaemine", 4).Portrait == "bossmon_img_31",
                "Gate change left the previous portrait");
            Check(MusicArtwork.For("Raids", album, 1).Portrait != MusicArtwork.For("Raids", album, 2).Portrait &&
                MusicArtwork.For("Raids", album, 2).Caption == "Archdemon Kazeros", "Denouement lost the second form");
            Check(window.MusicGrid.Items.Count == 1 && window.MusicEvent.Text.Contains("_04_"), "Gate 4 returned the wrong music");
            window.MusicSection.SelectedItem = "Abyssal Dungeons";
            window.MusicAlbum.SelectedItem = "Sea of Indolence";
            Check(window.MusicGate.Visibility == Visibility.Collapsed && window.MusicGrid.Items.Count == 1 &&
                window.MusicQueueGate.Visibility == Visibility.Collapsed, "A single-stage dungeon inherited a gate or route");
            Check(window.MusicHeader.Title.Text == "Sea of Indolence" && window.MusicHeader.Portrait.Source == null &&
                MusicArtwork.For("Abyssal Dungeons", "Sea of Indolence").Portrait == null, "A location inherited a boss");
            Check(MusicArtwork.For("Areas", "Elgacia").Caption == "Ereonnor" &&
                MusicArtwork.For("Areas", "New album").Scene.Length != 0, "Missing area or shared banner");
            MusicEntry Place(string title, int zone, string place, bool scene = false)
            {
                var evt = new SoundEvent("bgm_" + title, "s_bgm_bern_a", 1, [10000]);
                var link = new MusicReference(zone, place, "level", "map", evt.Set + "." + evt.Name, "object",
                    Track: scene ? 42 : null, Seconds: scene ? 36.4 : null, Scene: scene ? "Meeting" : null);
                return new(title, "North Vern", "Areas", "", [new("Version", evt, [new(10000)])]) { Assignments = [link] };
            }
            var places = new List<MusicEntry> { Place("other", 11121, "Vern Castle Plaza"), Place("office", 11102, "Vern Castle"),
                Place("market", 11102, "Vern Castle"), Place("story", 11102, "Vern Castle", true) };
            window.ShowMusic((MusicLibrary)Activator.CreateInstance(typeof(MusicLibrary), Private, null,
                [places, formats, null], null)!, catalog);
            window.MusicSection.SelectedItem = "By location";
            window.MusicAlbum.SelectedItem = "Vern Castle · 11102";
            window.MusicLocationType.SelectedIndex = 1;
            Check(window.MusicGrid.Items.Count == 2 && window.MusicEvent.Text == "bgm_market" &&
                window.MusicGrid.Items.OfType<MusicRow>().All(r => r.Place is { Zone: 11102, IsScene: false }),
                "A shared recording lost a location or inherited a scene");
            var before = window.MusicQueue.Items.Count;
            window.MusicQueueResults.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(window.MusicQueue.Items.Count == before + 1, "Area aliases queued the same recording twice");
            window.MusicLocationType.SelectedIndex = 2;
            Check(window.MusicGrid.Items.Count == 1 && window.MusicDetails.Text.Contains("Meeting") &&
                window.MusicEvent.Text == "bgm_story", "Site filter selected a different event with the same audio");
            Check(window.MusicWhere.IsVisible && window.MusicDestinations.Items.Count == 4 && HasEvidence("Scene reference") &&
                !HasEvidence("Area reference"), "The scene did not distinguish shared audio from its own references");
            FollowLink(window.MusicDestinations.Items.OfType<MusicDestination>().Single(d => d.Entry == places[0]));
            Check(window.MusicEvent.Text == "bgm_other" && window.MusicAlbum.SelectedItem as string == "Vern Castle Plaza · 11121" &&
                window.MusicLocationType.SelectedIndex == 1 && HasEvidence("Area reference") && !HasEvidence("Scene reference"),
                "A shared recording link did not open the specific area event");
            window.MusicBack.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(window.MusicEvent.Text == "bgm_story" && window.MusicLocationType.SelectedIndex == 2 &&
                window.MusicDetails.Text.Contains("Meeting") && !window.MusicBack.IsVisible, "Back lost the selected story scene");
            Console.WriteLine("PASS: Jukebox layouts, gate portraits, area events, scene links and shared recordings");
            Set("_savedQueue", savedQueue);
            window.ShowMusic(library, catalog);
            Invoke("SaveMusicQueue");
            Console.WriteLine("PASS: volume rail endpoints, marker help, gate queue, cancellation and player handoff");
            Console.WriteLine("PASS: raid playlists, linked cues, full cycles and sequence filters");
            Console.WriteLine("PASS: no package load, row highlights, hidden track reveal, tab return, player and context favourites and clipped waveform");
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
