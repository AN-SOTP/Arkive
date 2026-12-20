using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Arkive.App;
using Arkive.Core.Discovery;
using static Program;

internal static class LibraryChecks
{
    public static async Task CaptureAsync(MainWindow window, string packages, string index, string metadata, string shots)
    {
        window.Show();
        await Task.Delay(500);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        void Set(string name, object value) => typeof(MainWindow).GetField(name, flags)!.SetValue(window, value);
        object? Call(string name, params object[] args) => typeof(MainWindow).GetMethod(name, flags)!.Invoke(window, args);
        Set("_packageIndexStore", new PackageIndexStore(index));
        Call("ConfigureLibraryRoot", packages, false);
        var mapping = await Task.Run(() => GameAssetMetadataIndex.Load(metadata));
        Set("_gameMetadataIndex", mapping);
        Call("PopulateLibraryArchetypeFilter", mapping);
        Control<TabControl>(window, "MainTabControl").SelectedItem = Control<TabItem>(window, "LibraryTab");
        Control<Expander>(window, "LibrarySetupExpander").IsExpanded = false;
        var rows = Control<DataGrid>(window, "LibraryGrid");
        void Click(string name) => Control<CheckBox>(window, name).RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        var kind = Control<ComboBox>(window, "LibraryKindComboBox");
        var query = Control<TextBox>(window, "LibrarySearchTextBox");
        async Task Search(string text, int category)
        {
            query.Text = text;
            kind.SelectedIndex = category;
            await (Task)Call("ApplyLibraryFilterAsync", "library UI check")!;
            Console.WriteLine($"{text}: {rows.Items.Count}");
            Check(rows.Items.Count > 0, $"No results for {text}");
            rows.SelectedIndex = text.StartsWith("Azure", StringComparison.Ordinal) ? 3 : 0;
            window.UpdateLayout();
        }
        async Task WaitForPicture(string? source = null)
        {
            var control = Control<ContentControl>(window, "LibraryInspectorImage");
            await UntilAsync(() => control.Content != null, () => "No image or fallback", TimeSpan.FromSeconds(40));
            Console.WriteLine(control.Content);
            if (source is not null)
            {
                var value = control.Content!;
                Check(value.GetType().GetProperty("Image")!.GetValue(value) is System.Windows.Media.Imaging.BitmapSource { IsFrozen: true }
                      && value.GetType().GetProperty("Source")!.GetValue(value)?.ToString() == source, $"Missing {source}.");
            }
            await Task.Delay(700);
        }

        await Search("Azure Scales of Dawn", 3);
        await WaitForPicture("Item icon");
        await WorkspaceChecks.CaptureAtAsync(window, shots, "list.png", 1584, 960);
        Click("GalleryMode");
        var gallery = Control<ListBox>(window, "LibraryGallery");
        window.UpdateLayout();
        var first = (ListBoxItem)gallery.ItemContainerGenerator.ContainerFromIndex(0);
        var width = first.ActualWidth;
        var zoom = Control<Slider>(window, "LibraryZoom");
        zoom.Value = zoom.Maximum;
        window.UpdateLayout();
        Check(first.ActualWidth > width && ReferenceEquals(gallery.SelectedItem, rows.SelectedItem), "Gallery zoom lost the selection or did not reflow.");
        zoom.Value = 182;
        await Task.Delay(1600);
        await WorkspaceChecks.CaptureAtAsync(window, shots, "gear.png", 1584, 960);
        await Search("Chestpiece", 3);
        await WaitForPicture();
        await Task.Delay(2400);
        await WorkspaceChecks.CaptureAtAsync(window, shots, "gallery.png", 1584, 960);
        var last = gallery.Items[^1];
        gallery.SelectedItem = last;
        gallery.ScrollIntoView(last);
        await Task.Delay(450);
        Check(gallery.ItemContainerGenerator.ContainerFromItem(last) is ListBoxItem, "Cannot reach final gallery row.");
        Check(gallery.ItemContainerGenerator.ContainerFromIndex(0) is null, "Gallery did not virtualize.");
        await Search("pc_dl_av_192b_dress", 1);
        await WaitForPicture("Texture");
        await WorkspaceChecks.CaptureAtAsync(window, shots, "textures.png", 1584, 960);
        await Search("pc_dl_av_192b", 0);
        var material = rows.Items.Cast<object>().First(i => i.ToString()!.Contains("pc_dl_av_192b_dress01_mi,"));
        rows.SelectedItem = material;
        Control<TabItem>(window, "LibraryRelatedTab").IsSelected = true;
        await UntilAsync(() => Control<TextBlock>(window, "LibraryRelatedHint").Text == "LINKED TEXTURES IN RESULTS");
        Check(Control<ItemsControl>(window, "LibraryRelated").Items.Cast<object>().Any(i => i.ToString()!.Contains("pc_dl_av_192b_dress01_d,")),
            "Missing material input texture.");
        await Task.Delay(800);
        await WorkspaceChecks.CaptureAtAsync(window, shots, "mixed.png", 1584, 960);
        Click("ListMode");
        await Search("pc_dl_av_205_upper_sk", 3);
        await WaitForPicture("2 appearances");
        Check(Control<ItemsControl>(window, "LibraryLooks").Items.Count == 2, "Shared mesh appearances missing.");
        await WorkspaceChecks.CaptureAtAsync(window, shots, "compact.png", 980, 680);
        Check(Control<ScrollViewer>(window, "LibraryInspector").IsVisible, "Inspector hidden");
        await Search("pc_dl_av_192b", 0);
        Control<Expander>(window, "LibraryDiscoveryExpander").IsExpanded = true;
        Control<CheckBox>(window, "TechnicalColumns").IsChecked = true;
        Click("TechnicalColumns");
        await WorkspaceChecks.CaptureAtAsync(window, shots, "technical.png", 1584, 960);
        Click("ListMode");
        await Search("mn_cdkcn_04_sk", 3);
        var mesh = rows.Items.Cast<object>().First(i => string.Equals((string?)i.GetType().GetProperty("ObjectName")!.GetValue(i), "mn_cdkcn_04_sk", StringComparison.OrdinalIgnoreCase));
        rows.SelectedItem = mesh;
        var request = (Arkive.Core.Viewer.ModelViewerRequest)Call("ToModelViewerRequest", mesh)!;
        var viewer = (ModelViewerWindow)Call("CreateModelViewerWindow", new Func<int, Arkive.Core.Viewer.ModelViewerRequest?>(_ => null))!;
        viewer.LibraryThumbnail = (item, bytes) => Call("SaveLibraryStill", item, bytes);
        viewer.WindowStartupLocation = WindowStartupLocation.Manual;
        viewer.ShowInTaskbar = viewer.ShowActivated = false;
        viewer.Left = viewer.Top = -10000;
        viewer.Width = 920;
        viewer.Height = 772;
        viewer.Show();
        try
        {
            await viewer.ShowObjectAsync(request);
            DialogChecks.CheckHeader(viewer, artwork: false);
            var picture = Control<ContentControl>(window, "LibraryInspectorImage");
            await UntilAsync(() => picture.Content?.ToString()?.Contains("Cached render") == true,
                () => "The native viewer did not return a mesh still.", TimeSpan.FromSeconds(35));
            Control<Grid>(window, "LibraryWorkspace").ColumnDefinitions[2].Width = new GridLength(.73, GridUnitType.Star);
            await WorkspaceChecks.CaptureAtAsync(window, shots, "boss.png", 1584, 960);
        }
        finally { viewer.Close(); }
        window.Close();
    }
}
