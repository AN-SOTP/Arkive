using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Arkive.App;
using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.Inspection;
using Arkive.Core.Textures;
using Arkive.Core.Tweaks;
using static Program;

internal static class BuffPriorityChecks
{
    public static void Verify(string root, string? packages, string? shots)
    {
        BuffGroup[] examples =
        [
            new("Adrenaline", "ability_235", 2, 6000, false, [521701, 521702]),
            new("Atropine Potion", "battle_item_01_72", 7, 10000, false, [32380]),
            new("Conviction", "buff_318", 9, 3000, false, [70000060]),
            new("Judgment", "buff_178", 9, 6000, false, [70000062]),
        ];
        GameIconAtlas? atlas = null;
        if (packages != null)
        {
            var protection = ChunkProtectionProviderFactory.CreateWesternGlobal();
            atlas = new(packages, new AssetCatalogReader(null, protection),
                new TextureReconnaissanceService(null, protection), new NativeTextureExportService(null, protection),
                Console.WriteLine, smallIcons: true);
        }
        Task<BuffGroup[]> Load(CancellationToken token) => packages == null ? Task.FromResult(examples)
            : Task.Run(() => BuffPriorityTable.Read(Path.Combine(packages, "..", "..", "data2.lpk"), root, token), token);

        BuffPriorities? saved = null;
        Exception? failure = null;
        var window = new BuffPriorityWindow(new(true, [int.MaxValue]), Load, atlas, value => saved = value,
            "Saved priorities take effect when Buff Icon Stacking is enabled.")
        {
            ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -5000, Top = -5000, ShowInTaskbar = false,
        };
        static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        window.ContentRendered += async (_, _) =>
        {
            try
            {
                await UntilAsync(() => window.SaveButton.IsEnabled, () => window.Status.Text, TimeSpan.FromSeconds(25));
                window.UpdateLayout();
                Check(window.Priorities.Items.Count == 1, "The obsolete pin was silently dropped.");
                Click(window.ResetButton);
                Check(window.Priorities.Items.Count == 0 && window.Upper.Items.Count == 4, "Support-only reset failed.");
                Button Add(int id)
                {
                    window.SearchBox.Text = id.ToString();
                    window.UpdateLayout();
                    return Children<Button>(window.Available).First(b => b.Content is string s && s.StartsWith('+'));
                }
                Click(Add(521701));
                Click(Add(32380));
                Click(Add(70000062));
                Click(window.Suggested);
                window.UpdateLayout();
                Check(window.Priorities.Items.Count == 3 && window.Upper.Items.Count == 7, "Adding a family duplicated its top-row example.");
                if (atlas != null)
                {
                    await UntilAsync(() => Children<Image>(window.Available).Count(i => i.Source != null) >= 7 &&
                        Children<Image>(window.Lower).Count(i => i.Source != null) == 6 &&
                        Children<Image>(window.Upper).Count(i => i.Source != null) == 7,
                        () => "Buff icons did not load. " + window.Status.Text);
                    Console.WriteLine($"Client catalogue: {window.CountLabel.Text}");
                }
                if (shots != null) Capture(window, shots, "buff-picker.png");
                window.SearchBox.Text = "521702";
                window.UpdateLayout();
                var variant = Children<CheckBox>(window.Available).First(b => b.Content?.ToString() == "521702");
                Check(variant.IsChecked == true, "Add all missed a variant.");
                variant.IsChecked = false;
                Click(variant);
                window.UpdateLayout();
                if (atlas != null)
                    await UntilAsync(() => Children<Image>(window.Priorities).Count(i => i.Source != null) == 3 &&
                        Children<Image>(window.Upper).Count(i => i.Source != null) == 7);
                if (shots != null) Capture(window, shots, "buff-variants.png");
                window.KeepSupport.IsChecked = false;
                Click(window.KeepSupport);
                Check(window.Upper.Items.Count == 3, "Disabling support hid personal buffs.");
                window.UpdateLayout();
                var container = window.Priorities.ItemContainerGenerator.ContainerFromItem(window.Available.Items[0]);
                Click(Children<Button>(container).Single(b => b.Content as string == "×"));
                Check(window.Priorities.Items.Count == 2, "Removing a partial group added all its variants.");
                Click(window.SaveButton);
            }
            catch (Exception ex) { failure = ex; window.Close(); }
        };
        var result = window.ShowDialog();
        if (failure != null) throw failure;
        Check(result == true && saved is { KeepSupport: false } && saved.Ids.SequenceEqual([32380, 70000062]),
            "The picker saved the wrong selection.");
        var cancel = new BuffPriorityWindow(saved!, _ => Task.FromResult(examples), null,
            _ => throw new InvalidOperationException("Cancel called Save."), "") { Left = -5000, Top = -5000,
            ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false };
        cancel.ContentRendered += (_, _) => { Click(cancel.ResetButton); cancel.Close(); };
        Check(cancel.ShowDialog() != true && saved!.Ids.Length == 2, "Cancel modified the saved selection.");
    }

    private static IEnumerable<T> Children<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var descendant in Children<T>(child)) yield return descendant;
        }
    }
}
