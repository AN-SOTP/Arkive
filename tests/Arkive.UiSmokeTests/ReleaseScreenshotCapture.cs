using System.IO;
using System.Windows;
using System.Windows.Controls;
using Arkive.App;
using Arkive.Core.Extraction;
using Arkive.Core.Outfits;
using Arkive.Core.Packages;
using static Program;

/// <summary>
/// Screenshots of the export window and the outfit windows for the README, rendered off screen with made-up names
/// (no game files, no game artwork).
/// </summary>
internal static class ReleaseScreenshotCapture
{
    internal static async Task RunAsync(string destination)
    {
        var kit = new ExtractionWindow(new ExtractionJob(ExtractionMessages.ZoneKitTitle, ExtractionMessages.ZoneKitExplanation("Demo Valley"),
            ExtractionMessages.ZoneKitOptions(), "Demo Valley", (_, _, _, _) => Task.FromResult(string.Empty)), @"D:\Exports");
        await ShowAndCaptureAsync(kit, destination, "zone-kit-export.png");

        var outfit = new OutfitOptionsWindow("Demo hat", "demo_hat_sk",
            new OutfitPieceLookInfo([new OutfitLook("demo.look.1", "demo_hat_sk", ["demo_hat_mi"], [])], Headwear: true, GameTakesPlaceOfHair: false),
            null,
            [
                new OutfitOptionsWindow.MaterialRow("demo_hat_mi", "demo_hat_mi", ["Demo coat", "Demo boots"],
                    new OutfitOwnMaterial("demo_hat_mi", [new PackageObjectLink("demo_spare_mi", "MaterialInstanceConstant", "Engine")]),
                    "Arkive would draw it with demo_spare_mi, the material of an outfit no item in the game uses, and put that material's pictures in this mod, filled from this one's.",
                    own: true),
                new OutfitOptionsWindow.MaterialRow("demo_hat_trim_mi", "demo_hat_trim_mi", [], null, string.Empty, own: false),
            ]);
        await ShowAndCaptureAsync(outfit, destination, "outfit-options.png");

        var textures = new TextureSetWindow("demo_hat", new OutfitTextureSetTargets("demo_hat_d", "demo_hat_n", "demo_hat_m", null));
        await ShowAndCaptureAsync(textures, destination, "texture-set.png");
        Console.WriteLine($"Release screenshots written to {destination}.");
    }

    private static async Task ShowAndCaptureAsync(Window window, string destination, string name)
    {
        window.Left = -5000;
        window.Top = -5000;
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Show();
        try
        {
            await Task.Delay(300);
            Capture(window, destination, name);
        }
        finally
        {
            window.Close();
        }
    }
}
