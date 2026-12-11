using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Shapes;
using static Program;

internal static class ControlThemeChecks
{
    internal static void Verify()
    {
        var box = new CheckBox { IsThreeState = true, Content = "Include" };
        var section = new Expander { Header = "Details", Content = "Expanded" };
        var slider = new Slider { Minimum = 0, Maximum = 10, LargeChange = 2 };
        var viewer = new ScrollViewer
        {
            Width = 210, Height = 100, Content = new Border { Width = 600, Height = 400 },
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        var window = new Window
        {
            ShowActivated = false, ShowInTaskbar = false, Left = -20000, Top = -20000,
            Width = 340, Height = 300, Content = new StackPanel { Children = { box, section, slider, viewer } }
        };
        try
        {
            window.Show();
            window.UpdateLayout();
            var tick = Part<Path>(box, "Tick");
            Check(!tick.IsVisible, "Unchecked boxes still show a tick.");
            box.IsChecked = true;
            var checkedShape = tick.Data;
            Check(tick.IsVisible, "Checked boxes lost their tick.");
            box.IsChecked = null;
            Check(tick.IsVisible && tick.Data != checkedShape, "Mixed and checked states are indistinguishable.");

            var header = Part<ToggleButton>(section, "HeaderSite");
            header.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            Check(section.IsExpanded && Part<ContentPresenter>(section, "ExpandSite").IsVisible,
                "The disclosure button did not open its section.");
            section.IsExpanded = false;
            Check(header.IsChecked == false, "The disclosure arrow did not follow a programmatic collapse.");

            Slider.IncreaseLarge.Execute(null, slider);
            Check(Part<Track>(slider, "PART_Track").Value == 2, "The slider lost keyboard stepping.");
            viewer.ScrollToHorizontalOffset(80);
            viewer.ScrollToVerticalOffset(70);
            window.UpdateLayout();
            var horizontal = Part<Track>(Part<ScrollBar>(viewer, "PART_HorizontalScrollBar"), "PART_Track");
            var vertical = Part<Track>(Part<ScrollBar>(viewer, "PART_VerticalScrollBar"), "PART_Track");
            Check(horizontal.Orientation == Orientation.Horizontal && horizontal.Value == 80 &&
                  horizontal.IncreaseRepeatButton.Command == ScrollBar.PageRightCommand &&
                  vertical.Orientation == Orientation.Vertical && vertical.Value == 70 &&
                  vertical.IncreaseRepeatButton.Command == ScrollBar.PageDownCommand,
                "A scrollbar lost its orientation, thumb binding or page command.");
            Console.WriteLine("PASS: custom check states, disclosure toggles, slider commands and both scroll axes");
        }
        finally { window.Close(); }
    }

    private static T Part<T>(Control control, string name) where T : class =>
        control.Template.FindName(name, control) as T ?? throw new InvalidOperationException($"Missing {name} on {control}.");
}
