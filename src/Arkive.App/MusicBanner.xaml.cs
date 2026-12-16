using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Arkive.App;

public partial class MusicBanner : UserControl
{
    private MusicArtwork? _art;
    private MusicPicture? _picture;

    public MusicBanner() => InitializeComponent();

    internal void Describe(string tag, string title, MusicArtwork art)
    {
        Category.Text = tag.ToUpperInvariant();
        Title.Text = title;
        Subtitle.Text = art.Caption == title ? "" : art.Caption;
        Subtitle.Visibility = Subtitle.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void Display(MusicArtwork? art, MusicPicture? picture)
    {
        _art = art;
        _picture = picture;
        Backdrop.Background = Scene.Background = null;
        Score.Visibility = art?.Score == true ? Visibility.Visible : Visibility.Collapsed;
        // Both colours follow the art. Bound their lightness for bright scenes and dark themes alike.
        var tint = picture?.Tint ?? Colors.Gray;
        SolidColorBrush Tone(int floor, double scale) => new(Color.FromRgb(
            (byte)(floor + scale * tint.R), (byte)(floor + scale * tint.G), (byte)(floor + scale * tint.B)));
        Frame.Background = Tone(13, .11);
        Category.Foreground = Tone(155, .39);
        Portrait.Source = picture?.Portrait;
        Halo.Visibility = picture?.Portrait == null ? Visibility.Collapsed : Visibility.Visible;
        Compose();
    }

    private void Frame_SizeChanged(object sender, SizeChangedEventArgs e) => Compose();

    private void Compose()
    {
        double width = Frame.ActualWidth, height = Frame.ActualHeight;
        if (width <= 0 || height <= 0) return;
        bool narrow = width < 565, compact = height < 110;
        int padding = narrow ? 12 : width < 750 ? 17 : 24;
        // On compact views longer gate names can run over the bright part of the picture.
        LabelShade.Width = width * .66;
        LabelShade.Opacity = Math.Clamp((780 - width) / 560, 0, .55);
        Labels.Margin = new Thickness(padding, 0, 0, 0);
        Labels.MaxWidth = Math.Max(0, width * (_art?.Portrait == null ? .74 : .59) - padding);
        Title.FontSize = compact ? 18 : narrow ? 21 : width < 750 ? 24 : 30;
        Title.MaxHeight = compact ? 26 : Title.FontSize * 2.7;
        Category.FontSize = narrow ? 10 : 11.5;
        Subtitle.FontSize = narrow ? 12 : 13;

        if (Score.Visibility == Visibility.Visible)
        {
            Score.Width = Math.Min(width * .60, height * 5);
            Score.Margin = new Thickness(width * .47 - Score.Width / 2, 0, 0, 0);
        }
        if (_picture?.Background is { } image && _art != null)
        {
            // Keep the entire focal area in frame even on ultrawide displays.
            var ideal = width * (_art.Portrait != null || _art.Panorama != null ? .84 : .79);
            Scene.Width = Math.Min(ideal, height * _art.MaxAspect);
            if (_picture.Backdrop is { } backdrop)
            {
                Backdrop.Width = width - Scene.Width * .76;
                Backdrop.Opacity = Math.Clamp((ideal - Scene.Width) / width * 2, 0, .64);
                Backdrop.Background = new ImageBrush(backdrop) { Stretch = Stretch.UniformToFill };
            }
            double w = Math.Min(image.Width, image.Height * Scene.Width / height);
            double h = w * height / Scene.Width;
            Scene.Background = new ImageBrush(image)
            {
                Stretch = Stretch.Fill, ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect((image.Width - w) / 2, (image.Height - h) * _picture.Position / 100, w, h)
            };
        }
        if (_picture?.Portrait is not { } boss || _art == null) return;
        bool card = _art.Portrait?.StartsWith("card_") == true;
        double scale = Math.Min(card ? 1 : .94, Math.Min(width * .55 / boss.PixelWidth, height * 1.6 / boss.PixelHeight));
        Portrait.Width = boss.PixelWidth * scale;
        Portrait.Height = boss.PixelHeight * scale;
        Canvas.SetLeft(Portrait, width * (narrow ? .81 : width < 750 ? .77 : .73) - Portrait.Width / 2);
        Canvas.SetTop(Portrait, Math.Min(0, Math.Max(height - Portrait.Height, height * .47 - _art.Focus * scale)));
        double fade = card ? .31 : narrow ? .28 : .13;
        Portrait.OpacityMask = new LinearGradientBrush(new GradientStopCollection
        {
            new(Colors.Transparent, 0), new(Colors.Black, fade), new(Colors.Black, 1 - fade), new(Colors.Transparent, 1)
        }, 0);
    }
}
