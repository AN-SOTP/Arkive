using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Arkive.App;
using static Program;

internal static class ToolTipChecks
{
    public static async Task VerifyAsync(string root, string? shots)
    {
        // Exercise the actual buttons in isolation, without starting the library or loading any game data.
        var main = new MainWindow(root) { Left = 0, Top = 0, Width = 1440, Height = 900 };
        var panel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Left };
        var apply = main.ModLibraryApplyButton;
        var tweaks = main.TweaksInstallAllButton;
        foreach (var button in new[] { apply, tweaks, main.MusicPlay })
        {
            ((Panel)button.Parent).Children.Remove(button);
            button.IsEnabled = true;
            button.HorizontalAlignment = HorizontalAlignment.Left;
            panel.Children.Add(button);
        }
        var normal = new Button { Content = "Preview changes", ToolTip = "Check pc_wr_f_basebody." };
        var disabled = new Button { Style = apply.Style, Content = "Apply", IsEnabled = false, ToolTip = "Waiting for checks." };
        ToolTipService.SetShowOnDisabled(disabled, true);
        var rich = new TextBlock { Text = "Mod library", ToolTip = new TextBlock { Text = "Library path" } };
        panel.Children.Add(normal);
        panel.Children.Add(disabled);
        panel.Children.Add(rich);
        var host = new Window { Left = -5000, Top = -5000, Width = 600, Height = 350, Content = panel,
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual };
        try
        {
            host.Show();
            foreach (var theme in new[] { "Dark", "Black", "Light" })
            {
                AppearanceManager.Apply(theme, compactDensity: false);
                foreach (var banner in BannerArtworkManager.Artwork)
                {
                    BannerArtworkManager.ApplyPalette(banner, theme);
                    host.UpdateLayout();
                    var context = $"{theme} / {banner.Id}";
                    foreach (var owner in new FrameworkElement[] { apply, tweaks, normal, disabled, rich })
                    {
                        var tip = new ToolTip { PlacementTarget = owner, Content = owner.ToolTip, Opacity = 0 };
                        try
                        {
                            tip.IsOpen = true;
                            await Dispatcher.Yield(DispatcherPriority.Loaded);
                            tip.UpdateLayout();
                            if (shots is not null && owner == apply && banner.Id == "KazerosAscendant")
                                Capture(shots, theme, apply, (FrameworkElement)VisualTreeHelper.GetChild(tip, 0));
                            CheckText(tip, "TextPrimaryBrush", $"{context} / {owner.Name} tooltip");
                            if (owner.ToolTip is string text)
                                Check(TextBlocks(tip).Single().Text == text, $"{context} changed the text of {text}.");
                        }
                        finally { tip.IsOpen = false; tip.Content = null; }
                    }
                    foreach (var button in new[] { apply, tweaks, main.MusicPlay })
                        CheckText(button, "AccentTextBrush", $"{context} / {button.Name} caption");
                }
                Console.WriteLine($"PASS: {theme} tooltips and primary captions across {BannerArtworkManager.Artwork.Count} headers.");
            }
        }
        finally { host.Close(); main.Close(); }
    }

    private static void CheckText(FrameworkElement root, string resource, string context)
    {
        var expected = ((SolidColorBrush)root.FindResource(resource)).Color;
        var labels = TextBlocks(root).ToArray();
        Check(labels.Length > 0, $"{context} did not render any text.");
        foreach (var label in labels)
            Check(label.Foreground is SolidColorBrush brush && brush.Color == expected,
                $"{context} rendered {label.Foreground}, expected {expected}.");
        if (root is ToolTip tip)
        {
            static double Luminance(Color c) => .2126 * c.ScR + .7152 * c.ScG + .0722 * c.ScB;
            var background = Luminance(((SolidColorBrush)tip.Background).Color);
            var text = Luminance(expected);
            var contrast = (Math.Max(background, text) + .05) / (Math.Min(background, text) + .05);
            Check(contrast >= 4.5, $"{context} contrast is only {contrast:F1}:1.");
        }
    }

    private static IEnumerable<TextBlock> TextBlocks(DependencyObject node)
    {
        if (node is TextBlock label) yield return label;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            foreach (var child in TextBlocks(VisualTreeHelper.GetChild(node, i))) yield return child;
    }

    private static void Capture(string directory, string theme, Button button, FrameworkElement popup)
    {
        Directory.CreateDirectory(directory);
        var width = Math.Ceiling(Math.Max(button.ActualWidth, popup.ActualWidth)) + 32;
        var height = Math.Ceiling(button.ActualHeight + popup.ActualHeight) + 40;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle((Brush)button.FindResource("SurfaceBrush"), null, new Rect(0, 0, width, height));
            dc.DrawRectangle(new VisualBrush(button), null, new Rect(new Point(16, 16), button.RenderSize));
            dc.DrawRectangle(new VisualBrush(popup), null, new Rect(new Point(16, 24 + button.ActualHeight), popup.RenderSize));
        }
        var bitmap = new RenderTargetBitmap((int)width, (int)height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(directory, $"Tooltip-{theme}.png"));
        encoder.Save(stream);
    }
}
