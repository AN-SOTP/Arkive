using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Arkive.App;

public partial class MainWindow : Window
{
    private void ApplyBannerArtwork(BannerArtworkDefinition artwork)
    {
        BannerArtworkManager.ApplyPalette(artwork, _effectiveAppearanceTheme);
        var image = ((DialogHeader.Banner)FindResource("DialogBanner")).Image;
        BannerBackdropArtworkBrush.ImageSource = image;
        BannerArtworkBrush.ImageSource = image;
        // Fade before the Commander artwork's upper-right wordmark, even on tall crops.
        var commander = artwork.Id == "ThaemineCommander";
        BannerArtworkTail.Offset = commander ? .81 : .87;
        BannerArtworkEnd.Offset = commander ? .87 : 1;
        SetBannerCrop(artwork);
    }

    private void SetBannerCrop(BannerArtworkDefinition artwork)
    {
        if (BannerArtworkBrush.ImageSource is not { } image || image.Height <= 0) return;
        var height = Math.Min(1, (WorkspaceBanner.Height - WorkspaceBanner.BorderThickness.Bottom) * image.Width / (BannerArtworkSurface.Width * image.Height));
        BannerArtworkBrush.Viewbox = new Rect(0, (1 - height) * artwork.VerticalFocus, 1, height);
    }

    private void ArtworkButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = ArtworkButton, Placement = PlacementMode.Bottom };
        Add("Random on each launch", BannerArtworkManager.RandomPreference);
        menu.Items.Add(new Separator());
        foreach (var artwork in BannerArtworkManager.Artwork) Add(artwork.DisplayName, artwork.Id);
        menu.IsOpen = true;

        void Add(string label, string id)
        {
            var item = new MenuItem { Header = label, IsChecked = _bannerArtworkPreference == id };
            item.Click += (_, _) =>
            {
                _bannerArtworkPreference = id;
                _activeBannerArtwork = BannerArtworkManager.ResolveLaunchSelection(id);
                ApplyBannerArtwork(_activeBannerArtwork);
                TrySaveSettings("header artwork changed");
            };
            menu.Items.Add(item);
        }
    }
}
