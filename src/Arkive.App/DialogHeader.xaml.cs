using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Arkive.App;

/// <summary>One title bar for confirmation dialogs, forms and resizable tools. The main window owns the decoded image.</summary>
public partial class DialogHeader : UserControl
{
    internal sealed record Banner(BannerArtworkDefinition Definition, ImageSource Image);

    private static readonly DependencyProperty BannerProperty = DependencyProperty.Register(
        "Banner", typeof(Banner), typeof(DialogHeader),
        new PropertyMetadata(null, (owner, _) => ((DialogHeader)owner).UpdateBanner()));

    public DialogHeader()
    {
        InitializeComponent();
        SetResourceReference(BannerProperty, "DialogBanner");
    }

    private void Header_Loaded(object sender, RoutedEventArgs e)
    {
        var window = Window.GetWindow(this);
        var resize = window.ResizeMode;
        Minimise.Visibility = resize != ResizeMode.NoResize && window.ShowInTaskbar ? Visibility.Visible : Visibility.Collapsed;
        Maximise.Visibility = resize is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip ? Visibility.Visible : Visibility.Collapsed;
        if (window is MainWindow)
        {
            Actions.Visibility = Visibility.Collapsed;
            Frame.Height = 74;
            Layout.Margin = new Thickness(22, 0, 16, 0);
            TitleText.FontSize = 18;
            TitleText.TextWrapping = TextWrapping.Wrap;
        }
        else if (window is DialogWindow prompt)
        {
            Category.Visibility = Visibility.Visible;
            CategoryName.Text = prompt.Category.ToUpperInvariant();
            Symbol.Data = (Geometry)FindResource("Icon." + prompt.Symbol);
            Dismiss.Visibility = prompt.Busy ? Visibility.Collapsed : Visibility.Visible;
            Actions.VerticalAlignment = VerticalAlignment.Top;
            Actions.Margin = new Thickness(0, 12, 0, 0);
            Frame.Height = 94;
            Layout.Margin = new Thickness(24, 0, 12, 0);
            TitleText.FontSize = prompt.Width >= 650 ? 25 : 23;
            TitleText.TextWrapping = TextWrapping.Wrap;
            TitleText.MaxHeight = 62;
            if (prompt.ShowArtwork)
            {
                Artwork.Visibility = Visibility.Visible;
                SizeChanged -= Header_SizeChanged;
                SizeChanged += Header_SizeChanged;
                SetWidth();
            }
        }
        else if (window.SizeToContent == SizeToContent.Height)
        {
            Frame.Height = 62;
            TitleText.FontSize = 19;
            Layout.Margin = new Thickness(18, 0, 12, 0);
        }
        UpdateBanner();
    }

    private void Header_SizeChanged(object sender, SizeChangedEventArgs e) => SetWidth();

    private void SetWidth()
    {
        Artwork.Width = Math.Min(ActualWidth * .60, Frame.Height * 6);
        // Keep long document names on a solid surface.
        TitleText.MaxWidth = Math.Max(80, ActualWidth - Artwork.Width * .65 - Layout.Margin.Left - 28);
        TitleText.HorizontalAlignment = HorizontalAlignment.Left;
    }

    private void Artwork_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateArtwork();

    private void UpdateArtwork()
    {
        if (GetValue(BannerProperty) is not Banner banner || Artwork.ActualWidth <= 0 || Artwork.ActualHeight <= 0) return;
        var image = banner.Image;
        var focus = banner.Definition.Id == "ThaemineCommander" ? .25 : banner.Definition.VerticalFocus;
        var height = Math.Min(1, Artwork.ActualHeight * image.Width / (Artwork.ActualWidth * image.Height));
        Artwork.Fill = new ImageBrush(image)
        {
            Viewbox = new Rect(0, (1 - height) * focus, 1, height),
            Stretch = Stretch.UniformToFill
        };
    }

    private void UpdateBanner()
    {
        if (Artwork.Visibility == Visibility.Visible) UpdateArtwork();
        if (GetValue(BannerProperty) is Banner { Definition.LightHeader: true })
        {
            Tint.Visibility = Visibility.Collapsed;
            Frame.Background = Brushes.AliceBlue;
            TitleText.SetResourceReference(ForegroundProperty, "HeaderTextBrush");
            CategoryName.SetResourceReference(ForegroundProperty, "HeaderMutedTextBrush");
            Symbol.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "HeaderMutedTextBrush");
        }
        else
        {
            Tint.Visibility = Visibility.Visible;
            Frame.SetResourceReference(BackgroundProperty, "SurfaceRaisedBrush");
            TitleText.SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
            CategoryName.SetResourceReference(ForegroundProperty, "InfoTextBrush");
            Symbol.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "InfoTextBrush");
        }
    }

    private void Minimise_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(Window.GetWindow(this));

    private void Maximise_Click(object sender, RoutedEventArgs e)
    {
        var window = Window.GetWindow(this);
        if (window.WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(window);
        else SystemCommands.MaximizeWindow(window);
    }

    private void Dismiss_Click(object sender, RoutedEventArgs e) => Window.GetWindow(this).Close();
}
