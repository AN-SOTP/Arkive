using System.IO;
using System.Windows;
using System.Windows.Controls;
using Arkive.Core.Outfits;
using Microsoft.Win32;

namespace Arkive.App;

/// <summary>
/// Chooses the files of a painting tool's texture set (base colour, normal, roughness, metallic, ambient occlusion,
/// opacity) to import into one outfit material's pictures. Picking one file finds the others beside it.
/// </summary>
public partial class TextureSetWindow : Window
{
    public TextureSetWindow(string materialName, OutfitTextureSetTargets targets)
    {
        InitializeComponent();
        Title = $"Import texture set: {materialName}";
        IntroText.Text = "Give Arkive the pictures your painting tool exported and it writes them into this material's pictures the " +
                         "way the game expects: colour with its transparency, the normal map in the game's style, and occlusion, " +
                         "roughness and metallic combined into one picture. Any file can be left out.";
        var parts = new[]
        {
            targets.Colour is null ? null : $"colour ({targets.Colour})",
            targets.Normal is null ? null : $"normal map ({targets.Normal})",
            targets.Combined is null ? null : $"occlusion, roughness and metallic ({targets.Combined})",
            targets.DyeMask is null ? null : $"dye mask ({targets.DyeMask}, set to no dye)",
        }.OfType<string>().ToArray();
        TargetsText.Text = "Pictures of this material in the mod: " + string.Join(", ", parts) + "." +
                           (parts.Length < 4 ? " Add the missing ones to the mod first if your set has files for them." : "");
    }

    /// <summary>The files as the window leaves them.</summary>
    public OutfitTextureSetSource Source => new(Path(BaseColourBox), Path(NormalBox), Path(RoughnessBox), Path(MetallicBox),
        Path(OcclusionBox), Path(OpacityBox))
    {
        NormalIsOpenGl = OpenGlCheckBox.IsChecked == true,
        OcclusionInColour = OcclusionCheckBox.IsChecked == true ? 0.5 : 0,
    };

    private static string? Path(TextBox box) => string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim().Trim('"');

    private void DetectButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Choose one file of the texture set", Filter = "PNG pictures (*.png)|*.png", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        var found = OutfitTextureSet.Detect(dialog.FileName);
        BaseColourBox.Text = found.BaseColour ?? "";
        NormalBox.Text = found.Normal ?? "";
        RoughnessBox.Text = found.Roughness ?? "";
        MetallicBox.Text = found.Metallic ?? "";
        OcclusionBox.Text = found.Occlusion ?? "";
        OpacityBox.Text = found.Opacity ?? "";
        OpenGlCheckBox.IsChecked = found.NormalIsOpenGl;
        MessageText.Visibility = Visibility.Collapsed;
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name } || FindName(name) is not TextBox box) return;
        var dialog = new OpenFileDialog { Title = "Choose the picture", Filter = "PNG pictures (*.png)|*.png", CheckFileExists = true };
        if (File.Exists(Path(box))) dialog.InitialDirectory = System.IO.Path.GetDirectoryName(Path(box));
        if (dialog.ShowDialog(this) == true) box.Text = dialog.FileName;
    }

    private void ImportButton_Click(object sender, RoutedEventArgs e)
    {
        var source = Source;
        var missing = new[] { source.BaseColour, source.Normal, source.Roughness, source.Metallic, source.Occlusion, source.Opacity }
            .OfType<string>().FirstOrDefault(path => !File.Exists(path));
        var problem = !source.Any ? "Choose at least one picture."
            : missing is not null ? $"This file was not found: {missing}"
            : null;
        if (problem is not null)
        {
            MessageText.Text = problem;
            MessageText.Visibility = Visibility.Visible;
            return;
        }
        DialogResult = true;
    }
}
