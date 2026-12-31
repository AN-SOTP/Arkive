using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using Arkive.App;

/// <summary>A light-header banner (Marian) recolours the header, and choosing another banner gives the theme's header back.</summary>
internal static class BannerHeaderChecks
{
    // Render the real header on its own without starting the game index or mod library.
    public static void Capture(string root, string output)
    {
        var settings = new ArkiveSettingsStore(Path.Combine(root, "cache", "arkive-settings.json"));
        foreach (var id in new[] { "Serca", "Belgardin" })
        {
            settings.Save(new ArkiveSettings { Theme = "Dark", BannerArtwork = id });
            var window = new MainWindow(root) { Left = 0, Top = 0 };
            try
            {
                var banner = (DialogHeader.Banner)window.FindResource("DialogBanner");
                Program.Check(banner.Definition.Id == id && banner.Image.Width > 0 &&
                    window.BannerArtworkBrush.ImageSource == banner.Image, $"Could not restore {id} header.");
                var header = window.WorkspaceBanner;
                foreach (var (width, height) in new[] { (1024, 86), (1440, 116), (1920, 86) })
                {
                    header.Height = height;
                    window.BannerArtworkSurface.Width = Math.Min(655, width * .47);
                    Program.Invoke<object?>(window, "SetBannerCrop", banner.Definition);
                    header.Measure(new Size(width, height));
                    header.Arrange(new Rect(0, 0, width, height));
                    header.UpdateLayout();
                    Program.CaptureElement(header, output, $"{id}-{width}.png");
                }
            }
            finally { window.Close(); }
            Console.WriteLine($"PASS: restored and rendered {id} at three header sizes.");
        }
    }

    public static void Verify()
    {
        var manager = typeof(MainWindow).Assembly.GetType("Arkive.App.BannerArtworkManager")!;
        var all = ((System.Collections.IEnumerable)manager.GetProperty("Artwork", BindingFlags.Static | BindingFlags.Public)!.GetValue(null)!)
            .Cast<object>().ToArray();
        bool Light(object artwork) => (bool)artwork.GetType().GetProperty("LightHeader")!.GetValue(artwork)!;
        string Id(object artwork) => (string)artwork.GetType().GetProperty("Id")!.GetValue(artwork)!;
        var apply = manager.GetMethod("ApplyPalette", BindingFlags.Static | BindingFlags.Public)!;
        Color Brush(string key) => ((SolidColorBrush)Application.Current.FindResource(key)).Color;
        Color HeaderText() => Brush("HeaderTextBrush");

        var other = all.First(artwork => !Light(artwork));
        apply.Invoke(null, [other, "Light"]);
        var themeHeader = HeaderText();
        var themeBorder = Brush("HeaderButtonBorderBrush");
        var marian = all.Single(artwork => Id(artwork) == "MarianLastAffection");
        apply.Invoke(null, [marian, "Light"]);
        Program.Check(Light(marian) && HeaderText() != themeHeader,
            "The Marian banner did not give the header its light colours.");
        apply.Invoke(null, [other, "Light"]);
        Program.Check(HeaderText() == themeHeader && Brush("HeaderButtonBorderBrush") == themeBorder,
            "Choosing another banner after Marian kept Marian's light header colours.");
        Console.WriteLine("PASS: the Marian banner lights the header, and another banner gives the theme's header back");
    }
}
