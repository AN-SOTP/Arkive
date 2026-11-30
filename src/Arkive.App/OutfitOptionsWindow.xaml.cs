using System.Windows;
using System.Windows.Media;
using Arkive.Core.Outfits;

namespace Arkive.App;

/// <summary>
/// The choices for one outfit piece of a mod that are not in its mesh or pictures: whether a headwear takes the place
/// of the character's hair, and which material slots get a material of their own. It also says which other outfits
/// draw each of the piece's materials, since changing a shared picture changes them all.
/// </summary>
public partial class OutfitOptionsWindow : Window
{
    /// <summary>One material slot of the piece.</summary>
    public sealed class MaterialRow(string slot, string name, IReadOnlyList<string> otherLooks, OutfitOwnMaterial? spare, string ownNote, bool own)
    {
        public string Slot { get; } = slot;

        public string Name { get; } = name;

        /// <summary>The material this slot can be drawn with instead, when the game has a spare one of its kind.</summary>
        public OutfitOwnMaterial? Spare { get; } = spare;

        public bool Own { get; set; } = own && spare is not null;

        public string OwnNote { get; } = ownNote;

        public Visibility OwnVisibility => Spare is null ? Visibility.Collapsed : Visibility.Visible;

        public Visibility OwnNoteVisibility => OwnNote.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        public string SharedText => otherLooks.Count switch
        {
            0 => "Only this outfit draws it.",
            1 => "1 other outfit piece in the game draws it too, and would change with its pictures.",
            _ => $"{otherLooks.Count:N0} other outfit pieces in the game draw it too, and would change with its pictures.",
        };

        public string? SharedTip => otherLooks.Count == 0 ? null
            : string.Join("\n", otherLooks.Take(30)) + (otherLooks.Count > 30 ? $"\nand {otherLooks.Count - 30:N0} more" : "");

        public Brush SharedBrush => (Brush)Application.Current.FindResource(otherLooks.Count > 0 ? "WarningTextBrush" : "TextSecondaryBrush");
    }

    private readonly string _meshObject;
    private readonly IReadOnlyList<MaterialRow> _rows;
    private readonly IReadOnlyList<string> _savedKeys;

    public OutfitOptionsWindow(string pieceName, string meshObject, OutfitPieceLookInfo info, OutfitPieceOptions? current,
        IReadOnlyList<MaterialRow> rows)
    {
        InitializeComponent();
        _meshObject = meshObject;
        _rows = rows;
        _savedKeys = current?.SavedLookKeys ?? [];
        Title = $"Outfit options: {pieceName}";
        IntroText.Text = "These choices are saved with the mod and take effect in game when it is applied. They change the " +
                         "outfit's item looks, which Arkive puts back when the mod is turned off.";
        if (info.Looks.Count == 0)
        {
            HeadwearPanel.Visibility = MaterialsPanel.Visibility = Visibility.Collapsed;
            NothingText.Visibility = Visibility.Visible;
            SaveButton.Visibility = Visibility.Collapsed;
            return;
        }
        HeadwearPanel.Visibility = info.Headwear ? Visibility.Visible : Visibility.Collapsed;
        HairCheckBox.IsChecked = info.GameTakesPlaceOfHair || current?.TakesPlaceOfHair == true;
        HairCheckBox.IsEnabled = !info.GameTakesPlaceOfHair;
        HairNoteText.Text = info.GameTakesPlaceOfHair
            ? "The game already hides the character's hair under this headwear."
            : "Tick this for a hairstyle, a wig or anything that would have the character's own hair poking through. " +
              "The game's own hairstyle headwear works this way. Leave it off for hats and masks worn over the hair.";
        MaterialsPanel.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MaterialsList.ItemsSource = rows;
    }

    /// <summary>The piece's choices as the window leaves them.</summary>
    public OutfitPieceOptions Result => new(_meshObject)
    {
        TakesPlaceOfHair = HairCheckBox.IsEnabled && HairCheckBox.IsChecked == true && HeadwearPanel.Visibility == Visibility.Visible,
        OwnMaterials = _rows.Where(row => row.Own && row.Spare is not null).Select(row => row.Spare!).ToArray(),
        SavedLookKeys = _savedKeys,
    };

    private void SaveButton_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
