using System.Windows;
using System.Windows.Controls;
using Arkive.Core.Mods;

namespace Arkive.App;

public partial class MainWindow
{
    private ModProfileStore Profiles => new(_arkiveModLibrary.StateDirectory);

    private void RememberAppliedProfile(ArkiveModApplyPlan plan)
    {
        try { Profiles.RememberApplied(plan.Resolution.Mods); }
        catch (Exception ex) when (ArkiveModApplyService.IsOperational(ex))
        {
            Log($"Last applied profile not saved: {ex}");
            StatusText.Text = "Could not save the Last applied profile. See Diagnostics.";
        }
    }

    private async void ModProfiles_Click(object sender, RoutedEventArgs e)
    {
        if (!ModLibraryIdle) return;
        try
        {
            var store = Profiles;
            var data = store.Load();
            var dialog = new DialogWindow(this, "Mod profiles", width: 610);
            var save = dialog.Add(new Button { Content = "Save current selection as…", HorizontalAlignment = HorizontalAlignment.Left }, 0);
            var list = dialog.Add(new ComboBox {
                ToolTip = "Choose a profile to review its changes." });
            var summary = dialog.Add(DialogWindow.Text("", 15, bold: true), 12);
            var diff = dialog.Add(new TextBox { IsReadOnly = true, MaxHeight = 214, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(9) }, 8);
            var actions = dialog.Add(new WrapPanel(), 6);
            var update = new Button { Content = "Overwrite with current selection" };
            var remove = new Button { Content = "Delete profile" };
            actions.Children.Add(update);
            actions.Children.Add(remove);
            dialog.Hint("Profiles store switches and priorities, not files or tweaks. Switching changes the selection only. Apply changes updates the game.");
            dialog.Choice("Close", MessageBoxResult.Cancel);
            var load = dialog.Choice("Use profile", MessageBoxResult.Yes, true);
            var missing = _modLibraryRows.Where(r => r.Status.FileMissing).Select(r => r.Entry.ModId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            ModProfileReview? review = null;

            void Review()
            {
                var selected = list.SelectedItem as ModProfile;
                var editable = selected != null && selected != data.LastApplied;
                update.IsEnabled = remove.IsEnabled = editable;
                actions.Visibility = editable ? Visibility.Visible : Visibility.Collapsed;
                review = selected?.Review(_arkiveModLibraryManifest, missing);
                load.IsEnabled = review?.Changes.Count > 0;
                summary.Text = selected == null ? "Save your first profile to switch between setups." :
                    $"{selected.Mods.Count(m => m.Enabled)} enabled when saved  ·  {review!.Changes.Count} {(review.Changes.Count == 1 ? "change" : "changes")}  ·  {selected.SavedAt.ToLocalTime():g}";
                diff.Visibility = selected == null ? Visibility.Collapsed : Visibility.Visible;
                diff.Text = review is { Notes.Count: > 0 } ? string.Join(Environment.NewLine, review.Notes)
                    : "Your selection already matches this profile.";
                diff.ScrollToHome();
            }

            void Reload(string? name)
            {
                data = store.Load();
                var items = data.Saved.ToList();
                if (data.LastApplied != null) items.Add(data.LastApplied);
                list.ItemsSource = items;
                list.Visibility = items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
                list.SelectedItem = items.Find(p => p.Name == name) ?? items.FirstOrDefault();
                Review();
            }

            void Save(ModProfile? replace)
            {
                var prompt = new DialogWindow(dialog, replace is null ? "New profile" : "Overwrite profile");
                prompt.Add(DialogWindow.Text(replace is null ? "Profile name" : $"Replace “{replace.Name}” with the current selection?"));
                var name = prompt.Add(new TextBox { MaxLength = 64, Text = replace?.Name ?? "",
                    Visibility = replace is null ? Visibility.Visible : Visibility.Collapsed }, 8);
                if (replace is null) prompt.ContentRendered += (_, _) => name.Focus();
                if (!prompt.Confirm(replace is null ? "Save profile" : "Overwrite")) return;
                try
                {
                    var profile = ModProfile.Capture(name.Text, _arkiveModLibraryManifest.Mods);
                    store.Save(profile, replace is not null);
                    Reload(profile.Name);
                }
                catch (Exception ex) when (ArkiveModApplyService.IsOperational(ex)) { Error(dialog, ex); }
            }

            void Delete()
            {
                if (list.SelectedItem is not ModProfile selected || selected == data.LastApplied) return;
                var prompt = new DialogWindow(dialog, "Delete profile");
                prompt.Add(DialogWindow.Text($"Delete “{selected.Name}”? This keeps your mods and the current selection."));
                if (!prompt.Confirm("Delete profile", destructive: true)) return;
                try { store.Delete(selected.Name); Reload(null); }
                catch (Exception ex) when (ArkiveModApplyService.IsOperational(ex)) { Error(dialog, ex); }
            }

            save.Click += (_, _) => Save(null);
            update.Click += (_, _) => Save(list.SelectedItem as ModProfile);
            remove.Click += (_, _) => Delete();
            list.SelectionChanged += (_, _) => Review();
            Reload(null);
            if (dialog.Ask() == MessageBoxResult.Yes && ModLibraryIdle && review != null && list.SelectedItem is ModProfile picked)
                await StageSelection(review.Changes, $"Selected profile “{picked.Name}”.");
        }
        catch (Exception ex) when (ArkiveModApplyService.IsOperational(ex)) { Error(this, ex); }

        static void Error(Window owner, Exception ex) =>
            ArkiveDialog.Show(owner, ex.Message, "Mod profiles", MessageBoxButton.OK, MessageBoxImage.Error);
    }
}
