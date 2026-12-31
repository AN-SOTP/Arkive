using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Arkive.App;
using Arkive.Core.Mods;
using static Program;

internal static class DialogChecks
{
    public static async Task VerifyAsync(string? captures)
    {
        var host = new Window
        {
            Width = 1220, Height = 790, Top = -5000, Left = -5000,
            WindowStartupLocation = WindowStartupLocation.Manual, ShowInTaskbar = false, ShowActivated = false
        };
        host.Show();
        try
        {
            void Theme(string name, string theme = "Dark")
            {
                AppearanceManager.Apply(theme, false);
                BannerArtworkManager.ApplyPalette(BannerArtworkManager.Artwork.Single(a => a.Id == name), theme);
            }

            void CaptureDialog(Window dialog, string name, bool artwork = false)
            {
                dialog.UpdateLayout();
                var frame = (FrameworkElement)dialog.Template.FindName("Frame", dialog);
                Check(frame.ActualWidth >= 300 && frame.ActualHeight >= 100, $"No surface for {name}");
                CheckHeader(dialog, artwork);
                if (captures is null) return;
                Directory.CreateDirectory(captures);
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(frame.ActualWidth), (int)Math.Ceiling(frame.ActualHeight),
                    96, 96, PixelFormats.Pbgra32);
                bitmap.Render(frame);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var output = File.Create(Path.Combine(captures, name + ".png"));
                encoder.Save(output);
            }

            T Inspect<T>(Func<T> show, Action<DialogWindow> inspect, Window? owner = null)
            {
                Exception? error = null;
                var visited = false;
                host.Dispatcher.InvokeAsync(() =>
                {
                    var dialog = Application.Current.Windows.OfType<DialogWindow>().Single(w => w.IsVisible && w.Owner == (owner ?? host));
                    try
                    {
                        visited = true;
                        dialog.Left = -5000;
                        dialog.Top = -5000;
                        dialog.UpdateLayout();
                        inspect(dialog);
                    }
                    catch (Exception exception) { error = exception; }
                    finally { if (dialog.IsVisible) dialog.Close(); }
                }, DispatcherPriority.ApplicationIdle);
                var result = show();
                if (error is not null) throw new InvalidOperationException("Dialog checks failed.", error);
                Check(visited, "The modal was never shown.");
                return result;
            }

            static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            static ArkiveModPackagePlan Package(string name) =>
                new(name + ".upk", name, null, null, ArkiveModPackageAction.Restore, false, null, [], [], "Restore the verified original.");
            var changes = new[] { Package("pc_wr_f_basebody"), Package("pc_dk_av_basebody") };
            var plan = new ArkiveModApplyPlan(ArkiveModConflictResolver.Resolve([]), changes, [], []);
            var overlaps = Enumerable.Range(1, 12).Select(i => new OverlapComparison(
                i == 1 ? "Wavewear (Slayer)" : $"Moonlight outfit · Version {i}",
                i == 1 ? "Wavewear (Guardianknight)" : $"Nightwear preset · Outfit {i}", i == 1 ? 4 : 2, i == 12)).ToArray();
            Theme("KazerosAscendant");
            var settings = new AppearanceSettingsWindow("Dark", false, false)
            {
                Owner = host, ShowActivated = false, Top = -5000, Left = -5000, WindowStartupLocation = WindowStartupLocation.Manual
            };
            settings.Show();
            CaptureDialog(settings, "settings");
            Check(settings.ReleaseNotesButton.IsVisible && !string.IsNullOrWhiteSpace(ReleaseNotes.Content),
                "No release notes for this build.");
            Inspect(() => { Click(settings.ReleaseNotesButton); return true; }, dialog =>
            {
                CaptureDialog(dialog, "release-notes", artwork: true);
                Check(dialog.Title.Contains(ReleaseNotes.VersionText) && dialog.Body.Children.Count > 0 &&
                    dialog.Footer.IsVisible && !Descendants<TextBlock>(dialog).Any(t => t.Text.Contains("**") ||
                        t.Text.StartsWith("> ", StringComparison.Ordinal) || t.Text.Contains('`')),
                    "The release text, version or footer was not displayed correctly.");
                foreach (var quote in ReleaseNotes.Content!.Split('\n').Where(l => l.StartsWith("> ", StringComparison.Ordinal)))
                {
                    var expected = quote[2..].Trim().Replace("**", "").Replace("`", "");
                    var labels = dialog.Body.Children.OfType<Border>().Select(b => b.Child).OfType<TextBlock>()
                        .Select(t => string.Concat(t.Inlines.OfType<System.Windows.Documents.Run>().Select(r => r.Text))).ToArray();
                    Check(labels.Contains(expected), $"Missing release note callout. Rendered labels: {string.Join(" | ", labels)}");
                }
                dialog.MaxHeight = 380;
                dialog.UpdateLayout();
                Check(dialog.Scroller.ScrollableHeight > 0 && dialog.Footer.IsVisible, "Long notes hid the close action.");
                Click(dialog.Actions.Children.OfType<Button>().Single(b => b.IsDefault));
            }, settings);
            Console.WriteLine("PASS: Settings reopens this version's offline release notes with themed header and fixed actions");
            settings.Close();
            var pack = new ModPackWindow(false, "Outfits", [new("one", "Moonlight outfit", "Enabled", true)])
            {
                Owner = host, ShowActivated = false, Top = -5000, Left = -5000, WindowStartupLocation = WindowStartupLocation.Manual
            };
            pack.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            CaptureDialog(pack, "pack");
            var action = Descendants<Button>(pack).Single(b => b.IsDefault);
            Check(Descendants<AccessText>(action).Single().Foreground == action.Foreground &&
                action.Foreground == pack.FindResource("AccentTextBrush"), "Pack caption lost its accent contrast.");
            pack.Close();
            Check(!Inspect(() => ModApplyDialogs.Review(host, plan, overlaps), dialog =>
            {
                CaptureDialog(dialog, "apply");
                Check(dialog.Actions.Children.OfType<Button>().Single(b => b.IsDefault).Content as string == "Cancel", "Apply defaulted to writing.");
                Inspect(() => { Click((Button)dialog.Links.Children[0]); return true; }, child => CaptureDialog(child, "details"), dialog);
                Inspect(() => { Click(dialog.Body.Children.OfType<Button>().Single()); return true; }, child =>
                {
                    CaptureDialog(child, "overlaps");
                    var grid = child.Body.Children.OfType<DataGrid>().Single();
                    Check(grid.Items.Count == 12, "Overlap rows truncated.");
                    var search = Descendants<TextBox>(child.Body).Single();
                    search.Text = "guardianknight";
                    Check(grid.Items.Count == 1, "Could not search overridden mods.");
                    search.Text = "slayer";
                    Check(grid.Items.Count == 1, "Could not search winning mods.");
                }, dialog);
                Click(Descendants<DialogHeader>(dialog).Single().Dismiss);
            }), "Closing the review confirmed it.");
            var mixed = plan with
            {
                Packages = [
                    changes[0] with { Action = ArkiveModPackageAction.Rebuild, RestoreFirst = true },
                    changes[1] with { Action = ArkiveModPackageAction.Install },
                    Package("pc_wr_av_197"),
                    Package("Game tables") with { PhysicalPackageName = "data2.lpk", Action = ArkiveModPackageAction.Rebuild, TargetEntryCount = 2 },
                    Package("Item looks") with { PhysicalPackageName = "data4.lpk", Action = ArkiveModPackageAction.Rebuild, TargetEntryCount = 1 }]
            };
            Theme("MarianLastAffection", "Light");
            Check(Inspect(() => ModApplyDialogs.Review(host, mixed, overlaps), d =>
            {
                CaptureDialog(d, "mixed");
                Click((Button)d.Actions.Children[1]);
            }), "Explicit confirmation failed.");
            Theme("Thaemine", "Black");
            Check(!Inspect(() => ModApplyDialogs.Blocked(host, plan with { BlockingProblems = ["Game files changed since the last check."] }),
                d => CaptureDialog(d, "blocked", artwork: true)), "A blocked plan was confirmed.");
            var success = new ArkiveModApplyResult(plan, changes.Select(p =>
                new ArkiveModPackageOutcome(p.PhysicalPackageName, p.Action, true, "Original package restored.")).ToArray(),
                0, 0, 0, 2, TimeSpan.FromSeconds(1.3));
            Inspect(() => ModApplyDialogs.Result(host, success), d => CaptureDialog(d, "complete"));
            var failure = success with
            {
                Plan = mixed, Packages = [
                    new(changes[0].PhysicalPackageName, ArkiveModPackageAction.Rebuild, true, "Installed and verified.") { Verified = true },
                    new("data2.lpk", ArkiveModPackageAction.Rebuild, false, "The file is in use.")]
            };
            Check(Inspect(() => ModApplyDialogs.Result(host, failure), d =>
            {
                CaptureDialog(d, "incomplete", artwork: true);
                Check(d.Title == "Apply incomplete", "A partial result looked successful.");
                Click((Button)d.Actions.Children[1]);
            }), "The retry path should request a preview.");
            Theme("Echidna");
            Check(!Inspect(() => LibraryDialogs.Delete(host, [("Moonlight outfit", @"mods\Moonlight outfit.arkive", true)]),
                d => CaptureDialog(d, "delete")), "Closing deleted a mod.");
            Check(!Inspect(() => LibraryDialogs.Delete(host, [
                ("Moonlight outfit · Balanced", @"mods\Moonlight outfit - Balanced.arkive", false),
                ("Moonlight outfit · Alternate", @"mods\Moonlight outfit - Alternate.arkive", true)]), d =>
            {
                CaptureDialog(d, "delete-pair");
                Check(!Descendants<ListBox>(d.Body).Any(), "A deletion summary allowed selection.");
                var rows = Descendants<ItemsControl>(d.Body).Single();
                Check(rows.Items.Count == 2 && !Descendants<Button>(rows).Any(b => b.IsVisible) &&
                      !Descendants<TextBlock>(rows).Any(b => b.Text == "Delete") &&
                      Descendants<TextBlock>(rows).Any(b => b.Text == "Unsaved edits") &&
                      Descendants<ScrollViewer>(rows).Single().ScrollableHeight == 0, "Misleading actions or clipped summary.");
                Check(d.Actions.Children.OfType<Button>().Single(b => b.IsDefault).Content as string == "Cancel",
                    "Delete should default to Cancel.");
            }), "Closing deleted multiple mods.");
            Check(!Inspect(() => LibraryDialogs.Delete(host, Enumerable.Range(1, 100)
                .Select(i => ($"Outfit {i}", $"mods/Outfit {i}.arkive", false)).ToArray()), d =>
            {
                var list = Descendants<ItemsControl>(d.Body).Single();
                var scroll = Descendants<ScrollViewer>(list).Single();
                Check(scroll.ScrollableHeight > 0 && list.ItemContainerGenerator.ContainerFromIndex(99) == null,
                    "Long mod lists should scroll and virtualise.");
                scroll.ScrollToBottom();
                d.UpdateLayout();
                Check(list.ItemContainerGenerator.ContainerFromIndex(99) != null, "Last mod not reachable.");
            }), "Closing deleted a long list.");
            var share = () => LibraryDialogs.Share(host, "Moonlight outfit", "Moonlight outfit.arkive");
            Check(Inspect(share, d => CaptureDialog(d, "share")) == MessageBoxResult.Cancel, "Closing shared a mod.");
            Check(Inspect(share, d =>
            {
                d.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(d)!, 0, Key.Escape)
                    { RoutedEvent = Keyboard.KeyDownEvent });
                Check(!d.IsVisible, "Escape did not close a prompt.");
            }) == MessageBoxResult.Cancel, "Escape selected a sharing action.");
            Check(Inspect(share, d => Click((Button)d.Actions.Children[1])) == MessageBoxResult.No, "Share saved copy saved edits.");
            Check(Inspect(share, d => Click((Button)d.Actions.Children[2])) == MessageBoxResult.Yes, "Save and share ignored edits.");
            Theme("Brelshaza");
            Check(!Inspect(() => AudioDialogs.Replace(host, "bgm_jukebox_m01_2d_play", 1, "Open Seas (piano).wav",
                TimeSpan.FromSeconds(220), TimeSpan.FromSeconds(245), true, 2, null, ["bgm_jukebox_m01_3d_play"]),
                d => CaptureDialog(d, "sound")), "Closing replaced audio.");
            Inspect(() => AudioDialogs.ChooseAgain(host, "At the End of the Abyss.wav", "flac"), d => CaptureDialog(d, "export"));
            Inspect(() => LibraryDialogs.Import(host, ["Moonlight outfit.arkive", "Crystalline armour.arkive"]), d => CaptureDialog(d, "import"));
            Check(!Inspect(() => LibraryDialogs.Replace(host, "This mod was made on this computer.", "Moonlight outfit.arkive",
                new("Moonlight outfit.arkive", "1.2.0", "1.3.0")), d => CaptureDialog(d, "replace")), "Closing replaced a mod.");
            Inspect(() => LibraryDialogs.Restore(host, [new("Explore", "pc_wr_av_197", "Restore", "restore")], 1, 2), d => CaptureDialog(d, "restore"));
            Theme("Kazeros");
            Check(Inspect(() => ArkiveDialog.Show(host, "Do you want to continue?", "Replace texture", MessageBoxButton.YesNo, MessageBoxImage.Question),
                d => CaptureDialog(d, "question")) == MessageBoxResult.No, "Closing answered Yes.");
            Inspect(() => ArkiveDialog.Show(host, "Choose a different file.", "File already exists", image: MessageBoxImage.Warning),
                d => CaptureDialog(d, "warning"));
            Inspect(() => ArkiveDialog.Show(host, "Check your mods now?", "Lost Ark was updated", MessageBoxButton.YesNo,
                MessageBoxImage.Information, showArtwork: true), d => CaptureDialog(d, "update", artwork: true));
            Inspect(() => ArkiveDialog.Show(host, "Arkive is up to date.", "Application updates", image: MessageBoxImage.Information),
                d =>
                {
                    CaptureDialog(d, "information");
                    CheckPalettes(d, artwork: false);
                });
            Theme("Kazeros");
            var message = new string('x', 5000);
            Inspect(() => ArkiveDialog.Show(host, message, "Long error", MessageBoxButton.OK, MessageBoxImage.Error), d =>
            {
                Check(d.Scroller.ScrollableHeight > 0 && d.Footer.IsVisible, "Long messages need reachable actions.");
                CheckPalettes(d, artwork: true);
            });
            Theme("Thaemine");
            var reported = 0;
            var result = await ApplyProgressDialog.Run(host, plan, async progress =>
            {
                var dialog = Application.Current.Windows.OfType<DialogWindow>().Single(w => w.IsVisible);
                dialog.Left = dialog.Top = -5000;
                dialog.Close();
                Check(dialog.IsVisible && !Descendants<DialogHeader>(dialog).Single().Dismiss.IsVisible, "Closed a running operation.");
                progress.Report(new ArkiveModApplyProgress(1, 4, "pc_wr_f_basebody", "Restoring the verified original package…")
                    { Stage = ArkiveModApplyStage.Restoring });
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                CaptureDialog(dialog, "progress");
                Check(Descendants<TextBlock>(dialog).Any(t => t.Text == "Stage 2 of 4 · Restore originals"),
                    "Progress heading does not match the current stage.");
                return success;
            }, _ => reported++);
            Check(result == success && reported == 1, "Progress or apply result missing.");
            Console.WriteLine("PASS: Arkive dialogs, ownership, negative close, nested plan review, search, progress, partial results and all banner themes.");
        }
        finally { host.Close(); }
    }

    private static void CheckPalettes(Window dialog, bool artwork)
    {
        foreach (var theme in new[] { "Black", "Light", "Dark" })
        {
            AppearanceManager.Apply(theme, false);
            foreach (var banner in BannerArtworkManager.Artwork)
            {
                BannerArtworkManager.ApplyPalette(banner, theme);
                dialog.UpdateLayout();
                CheckHeader(dialog, artwork);
            }
        }
    }

    internal static void CheckHeader(Window dialog, bool artwork)
    {
        var header = Descendants<DialogHeader>(dialog).Single();
        var banner = (DialogHeader.Banner)dialog.FindResource("DialogBanner");
        Check(((SolidColorBrush)header.Frame.BorderBrush).Color == banner.Definition.Accent,
            "Header did not follow the selected accent.");
        Check(header.TitleText.Foreground == dialog.FindResource(banner.Definition.LightHeader ? "HeaderTextBrush" : "TextPrimaryBrush"),
            "Header did not follow the selected theme.");
        if (artwork)
            Check(header.Artwork.IsVisible && header.Artwork.Fill is ImageBrush brush && brush.ImageSource == banner.Image,
                $"Missing or stale artwork in {dialog.Title}.");
        else
            Check(header.Artwork.Visibility == Visibility.Collapsed && header.Artwork.Fill is null &&
                double.IsPositiveInfinity(header.TitleText.MaxWidth), $"Unexpected artwork or reserved space in {dialog.Title}.");
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject node) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
}
