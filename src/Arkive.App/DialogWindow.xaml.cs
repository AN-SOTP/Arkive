using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Path = System.Windows.Shapes.Path;

namespace Arkive.App;

internal sealed record DialogRow(string Symbol, string Name, string State = "", string? Mark = null,
    string Detail = "", string Tone = "Info")
{
    public Geometry Icon => (Geometry)Application.Current.FindResource("Icon." + Symbol);
    public Geometry? StateIcon => Mark is null ? null : (Geometry)Application.Current.FindResource("Icon." + Mark);
    public override string ToString() => string.Join(" · ", new[] { Name, State, Detail }.Where(s => s.Length > 0));
}

/// <summary>Owned prompts share a scrollable body, persistent actions and an explicit negative close result.</summary>
internal partial class DialogWindow : Window
{
    internal string Category { get; }
    internal string Symbol { get; }
    internal bool ShowArtwork { get; init; }
    internal bool Busy { get; set; }
    private MessageBoxResult _answer = MessageBoxResult.Cancel;
    private Button? _default;
    private string? _copyText;

    public DialogWindow(Window? owner, string title, string category = "Mod library", string symbol = "Mods", int width = 546)
    {
        Category = category;
        Symbol = symbol;
        InitializeComponent();
        if (owner is { IsLoaded: true }) Owner = owner;
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Title = title;
        Width = Math.Min(width, SystemParameters.WorkArea.Width - 32);
        MaxHeight = SystemParameters.WorkArea.Height - 36;
        ContentRendered += (_, _) => _default?.Focus();
    }

    internal MessageBoxResult Ask()
    {
        ShowDialog();
        return _answer;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (Busy) e.Cancel = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || Busy) return;
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && _copyText is not null &&
                 Keyboard.FocusedElement is not TextBox)
        {
            e.Handled = true;
            Copy(_copyText);
        }
    }

    internal T Add<T>(T child, int spacing = 17) where T : FrameworkElement
    {
        if (Body.Children.Count != 0) child.Margin = new Thickness(0, spacing, 0, 0);
        Body.Children.Add(child);
        return child;
    }

    internal Button Choice(string text, MessageBoxResult result, bool primary = false,
        string? icon = null, bool destructive = false, bool isDefault = false)
    {
        var b = new Button
        {
            Content = text, MinWidth = 90, MinHeight = 35, FontSize = 13, Padding = new Thickness(16, 6, 16, 6),
            Margin = new Thickness(Actions.Children.Count == 0 ? 0 : 9, 0, 0, 0),
        };
        if (destructive || primary) b.Style = (Style)FindResource(destructive ? "DeleteButton" : "PrimaryButtonStyle");
        Caption(b, icon);
        // The first non-affirmative choice is the close action. In a three-way prompt No can
        // itself perform an action (share the saved copy), so never overwrite Cancel with it.
        if (Actions.Children.Count == 0 && result != MessageBoxResult.Yes) _answer = result;
        if (isDefault || result == MessageBoxResult.OK)
        {
            b.IsDefault = true;
            _default = b;
        }
        b.Click += (_, _) => { _answer = result; Close(); };
        Actions.Children.Add(b);
        return b;
    }

    private void Caption(Button b, string? icon)
    {
        if (icon is null) return;
        b.Tag = FindResource("Icon." + icon);
        b.ContentTemplate = (DataTemplate)FindResource("IconCaption");
    }

    internal Button Link(string text, string icon, Action run)
    {
        var b = new Button { Content = text, Style = (Style)FindResource("DialogLink"), FontSize = 13 };
        Caption(b, icon);
        b.Click += (_, _) => run();
        return b;
    }

    internal bool Confirm(string action, string? icon = null, bool destructive = false, string cancel = "Cancel")
    {
        Choice(cancel, MessageBoxResult.No, isDefault: true);
        Choice(action, MessageBoxResult.Yes, true, icon, destructive);
        return Ask() == MessageBoxResult.Yes;
    }

    internal static TextBlock Text(string text, int size = 14, string brush = "TextPrimaryBrush", bool bold = false)
    {
        var label = new TextBlock
        {
            Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, LineHeight = Math.Ceiling(size * 1.45),
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal
        };
        label.SetResourceReference(ForegroundProperty, brush);
        return label;
    }

    internal static Path Glyph(string symbol, string brush, int size = 17)
    {
        var path = new Path
        {
            Stretch = Stretch.Uniform, Width = size, Height = size, StrokeThickness = 1.4,
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 11, 0)
        };
        path.SetResourceReference(Path.DataProperty, "Icon." + symbol);
        path.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, brush);
        return path;
    }

    internal void Hint(string message, string symbol = "shield")
    {
        Add(new DockPanel { Children = { Glyph(symbol, "TextSecondaryBrush", 15), Text(message, 13, "TextSecondaryBrush") } });
    }

    internal void Note(string tone, string title, string message, string symbol = "alert")
    {
        var panel = new StackPanel();
        if (title.Length != 0) panel.Children.Add(Text(title, 14, tone + "TextBrush", true));
        if (message.Length != 0)
        {
            var label = Text(message);
            if (title.Length != 0) label.Margin = new Thickness(0, 3, 0, 0);
            panel.Children.Add(label);
        }
        var box = Add(new Border
        {
            CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1), Padding = new Thickness(14, 12, 14, 12),
            Child = new DockPanel { Children = { Glyph(symbol, tone + "TextBrush"), panel } }
        });
        box.SetResourceReference(BackgroundProperty, tone + "SurfaceBrush");
        box.SetResourceReference(BorderBrushProperty, tone + "BorderBrush");
    }

    internal void Rows(IEnumerable<DialogRow> rows, int spacing = 12)
    {
        var list = new ListBox
        {
            ItemsSource = rows, ItemContainerStyle = (Style)FindResource("PlanRow"), MaxHeight = 255,
            BorderThickness = new Thickness(0), Padding = new Thickness(0), FontSize = 14
        };
        list.SetResourceReference(BackgroundProperty, "SurfaceAltBrush");
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        VirtualizingPanel.SetScrollUnit(list, ScrollUnit.Pixel);
        var box = Add(new Border
        {
            Child = list, CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1), Padding = new Thickness(2)
        }, spacing);
        box.SetResourceReference(BackgroundProperty, "SurfaceAltBrush");
        box.SetResourceReference(BorderBrushProperty, "BorderStrongBrush");
    }

    internal void Details(string details)
    {
        var expander = Add(new Expander { Header = "Technical details" });
        expander.Expanded += (_, _) =>
        {
            if (expander.Content is not null) return;
            var content = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
            content.Children.Add(new TextBox
            {
                Text = details, IsReadOnly = true, MaxHeight = 180, FontSize = 12, FontFamily = new FontFamily("Consolas"),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.Wrap
            });
            content.Children.Add(Link("Copy details", "copy", () => Copy(details)));
            expander.Content = content;
            Dispatcher.InvokeAsync(expander.BringIntoView, System.Windows.Threading.DispatcherPriority.Loaded);
        };
    }

    internal void AllowCopy(string text)
    {
        _copyText = text;
        Links.Children.Add(Link("Copy", "copy", () => Copy(text)));
    }

    private void Copy(string text)
    {
        try { Clipboard.SetText(text); }
        catch (ExternalException) { Add(Text("The clipboard is busy. Try again.", 13, "WarningTextBrush")); }
    }
}
