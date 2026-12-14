using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Arkive.App;
using Arkive.Core.Audio;
using Arkive.Core.Mods;
using static Program;

/// <summary>
/// The Sounds tab's favourites (right-click to add or remove, a star, Favourites Only, saved with the settings) and the
/// sound window's volume, which the next sound window opens with. Made-up sound names, no game files.
/// </summary>
internal static class SoundFavouriteChecks
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static async Task VerifyAsync(string root, string? screenshotDirectory)
    {
        var data = Path.Combine(root, "sound-favourites");
        Directory.CreateDirectory(Path.Combine(data, "cache"));
        var settingsPath = Path.Combine(data, "cache", "arkive-settings.json");
        File.WriteAllText(settingsPath, JsonSerializer.Serialize(new { SoundFavourites = new[] { " demo_battle_theme ", "DEMO_BATTLE_THEME", "" } }));

        var window = Open(data);
        try
        {
            var grid = Control<DataGrid>(window, "SoundResultsGrid");
            var toggle = Control<ToggleButton>(window, "SoundFavouritesOnlyToggle");
            var status = Control<TextBlock>(window, "SoundStatusText");
            WorkspaceChecks.Open(window, "Explore");
            var sounds = Control<Panel>(window, "WorkspacePages").Children.OfType<Button>().Single(b => b.Content as string == "Sounds");
            sounds.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            Check(sounds.Tag as string == "Current" && Control<TabItem>(window, "SoundsTab").IsSelected,
                "Explore did not open the Sounds page.");
            Check(toggle.Content as string == "★ Favourites Only" && toggle.IsChecked != true && toggle.IsVisible,
                "The Sounds tab has no Favourites Only button, or it starts on.");
            Check(grid.Columns[0].Header as string == "★", "The sound list has no favourite column.");
            Check(Favourites(window).SetEquals(["demo_battle_theme"]), "Saved favourites were not read back as one clean name.");

            Show(window, [Row("demo_battle_theme", "2:14", "Music", favourite: true), Row("demo_footstep_grass", "0.6 s", "Effect"),
                Row("demo_voice_greeting", "1.8 s", "Voice")], favouritesOnly: false);
            Check(status.Text.Contains("right-click one to add it to your favourites", StringComparison.Ordinal),
                $"The count line does not say how to add a favourite: {status.Text}");
            grid.SelectedIndex = 1;
            var menu = MenuFor(window, grid);
            Check(menu.Header as string == "Add to Favourites", $"A sound that is not a favourite offers \"{menu.Header}\".");
            menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(Rows(grid).Single(row => row.Name == "demo_footstep_grass") is { IsFavourite: true, Star: "★" } &&
                  (grid.SelectedItem as SoundRow)?.Name == "demo_footstep_grass",
                "Adding a favourite did not mark its row at once, or lost the selection.");
            Check(MenuFor(window, grid).Header as string == "Remove from Favourites", "A favourite does not offer Remove from Favourites.");
            Check(Saved(settingsPath).Favourites.SequenceEqual(["demo_battle_theme", "demo_footstep_grass"]), "The new favourite was not saved.");
            Console.WriteLine("PASS: right-clicking a sound adds or removes it as a favourite, marks it with a star and saves it");

            toggle.IsChecked = true;
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await UntilAsync(() => !Busy(window), () => "The Sounds tab stayed busy after Favourites Only was turned on.");
            Check(Saved(settingsPath).Only, "Favourites Only was not saved.");
            // Without the game's sounds the search stops at the catalog, so the favourites are shown as a search would.
            Show(window, Rows(grid).Where(row => row.IsFavourite).ToArray(), favouritesOnly: true);
            Check(grid.Items.Count == 2 && status.Text.StartsWith("2 favourite sound(s)", StringComparison.Ordinal),
                $"Favourites Only does not count the favourites: {status.Text}");
            if (screenshotDirectory is not null) Capture(window, screenshotDirectory, "sounds-favourites.png");
            grid.SelectedIndex = 0;
            MenuFor(window, grid).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(Rows(grid).Select(row => row.Name).SequenceEqual(["demo_footstep_grass"]) && status.Text.StartsWith("1 favourite sound(s)", StringComparison.Ordinal),
                "Removing a favourite while Favourites Only is on did not take its row away at once.");
            MenuFor(window, grid).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(grid.Items.Count == 0 && status.Text == "No favourite sounds yet. Right-click a sound to add it.",
                $"With no favourites left, the list does not say how to add one: {status.Text}");
            Check(MenuOpens(window, grid) is false, "The favourite menu opens with no sound selected.");
            // Searching with no favourites gives the same hint, without needing the game's sounds.
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(status.Text == "No favourite sounds yet. Right-click a sound to add it.", $"Favourites Only with no favourites says: {status.Text}");
            Console.WriteLine("PASS: Favourites Only shows the favourites with their count, drops a removed one at once and explains when there are none");

            grid.ItemsSource = new[] { Row("demo_battle_theme", "2:14", "Music") };
            grid.SelectedIndex = 0;
            MenuFor(window, grid).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        }
        finally
        {
            window.Close();
        }

        var reopened = Open(data);
        try
        {
            Check(Control<ToggleButton>(reopened, "SoundFavouritesOnlyToggle").IsChecked == true &&
                  Favourites(reopened).SetEquals(["demo_battle_theme"]),
                "Favourites or Favourites Only were not restored when Arkive opened again.");
            Console.WriteLine("PASS: favourites and Favourites Only are restored when Arkive opens again");
        }
        finally
        {
            reopened.Close();
        }

        await VerifyVolumeAsync(root, screenshotDirectory);
    }

    private static async Task VerifyVolumeAsync(string root, string? screenshotDirectory)
    {
        var audio = Path.Combine(root, "sound-volume", "WwiseAudioPackage");
        Directory.CreateDirectory(audio);
        var catalog = SoundCatalog.Build(audio, []);
        var replacements = new SoundReplacementService(Path.Combine(root, "sound-volume"), new LostArkProcessGuard());
        var preview = new SoundPreviewService(Path.Combine(root, "sound-volume"));
        SoundWindow OpenSound(string name)
        {
            var sound = new SoundWindow(catalog, new SoundEvent(name, "demo_set", SoundCatalog.WwiseId(name), []), replacements, preview, _ => { })
            {
                Left = -5000, Top = -5000, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
            };
            sound.Show();
            return sound;
        }
        static Slider Volume(Window window) => window.FindName("VolumeSlider") as Slider ?? throw new InvalidOperationException("Missing VolumeSlider.");

        var first = OpenSound("demo_battle_theme");
        Check(Math.Abs(Volume(first).Value - 0.8) < 1e-9, $"The first sound window did not open at the usual volume: {Volume(first).Value}");
        Volume(first).Value = 0.35;
        first.Close();
        var second = OpenSound("demo_voice_greeting");
        try
        {
            await UntilAsync(() => second.IsLoaded, () => "The sound window did not load.");
            Check(Math.Abs(Volume(second).Value - 0.35) < 1e-9, $"Another sound window did not keep the chosen volume: {Volume(second).Value}");
            if (screenshotDirectory is not null) Capture(second, screenshotDirectory, "sound-volume.png");
        }
        finally
        {
            second.Close();
        }
        Console.WriteLine("PASS: the volume chosen in one sound window is where the next one opens");
    }

    private static MainWindow Open(string data)
    {
        var window = new MainWindow(data)
        {
            Width = 1440, Height = 900, Left = -5000, Top = -5000, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
        };
        window.Show();
        return window;
    }

    private static SoundRow Row(string name, string length, string kind, bool favourite = false) =>
        new(new SoundEvent(name, "demo_set", SoundCatalog.WwiseId(name), [1, 2]), length, kind, string.Empty) { IsFavourite = favourite };

    private static SoundRow[] Rows(DataGrid grid) => grid.Items.OfType<SoundRow>().ToArray();

    private static void Show(MainWindow window, IReadOnlyList<SoundRow> rows, bool favouritesOnly) =>
        typeof(MainWindow).GetMethod("ShowSoundRows", Private)!.Invoke(window, [rows, "all", favouritesOnly, null]);

    private static HashSet<string> Favourites(MainWindow window) =>
        (HashSet<string>)typeof(MainWindow).GetProperty("FavouriteSounds", Private)!.GetValue(window)!;

    private static bool Busy(MainWindow window) => (bool)typeof(MainWindow).GetField("_soundBusy", Private)!.GetValue(window)!;

    /// <summary>Opens the list's right-click menu as Windows would and gives its one item.</summary>
    private static MenuItem MenuFor(MainWindow window, DataGrid grid)
    {
        Check(MenuOpens(window, grid), "The favourite menu did not open for the selected sound.");
        return (MenuItem)grid.ContextMenu.Items[0];
    }

    private static bool MenuOpens(MainWindow window, DataGrid grid)
    {
        var opening = (ContextMenuEventArgs)Activator.CreateInstance(typeof(ContextMenuEventArgs), Private, null, [grid, true], null)!;
        grid.RaiseEvent(opening);
        return !opening.Handled;
    }

    private static (string[] Favourites, bool Only) Saved(string path)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        return (json.RootElement.GetProperty("SoundFavourites").EnumerateArray().Select(item => item.GetString()!).ToArray(),
            json.RootElement.GetProperty("SoundFavouritesOnly").GetBoolean());
    }
}
