using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace Arkive.App;

internal static class ViewerTheme
{
    private static readonly (string Name, string Brush)[] Brushes =
    [
        ("bg", "AppBackgroundBrush"), ("panel", "SurfaceBrush"), ("panel2", "SurfaceAltBrush"),
        ("control", "ControlBackgroundBrush"), ("control-hover", "ControlHoverBrush"), ("control-pressed", "ControlPressedBrush"),
        ("line", "BorderBrush"), ("line-strong", "BorderStrongBrush"),
        ("text", "TextPrimaryBrush"), ("muted", "TextSecondaryBrush"),
        ("accent", "AccentBrush"), ("accent-hover", "AccentHoverBrush"), ("accent-pressed", "AccentPressedBrush"),
        ("accent-text", "AccentTextBrush"), ("sel", "SelectionBrush"), ("sel-text", "SelectionTextBrush"),
    ];

    private static event Action? Changed;
    private static string _theme = "dark";

    public static void Update(string? effectiveTheme)
    {
        _theme = effectiveTheme == "Light" ? "light" : "dark";
        Changed?.Invoke();
    }

    public static void Connect(Window owner, CoreWebView2 core)
    {
        void Send()
        {
            try { core.PostWebMessageAsJson(Message()); }
            catch (InvalidOperationException) { } // The browser can close before the window does.
        }

        core.DOMContentLoaded += (_, _) => Send();
        Changed += Send;
        owner.Closed += (_, _) => Changed -= Send;
    }

    internal static string Message()
    {
        var colours = new Dictionary<string, string>();
        foreach (var (name, key) in Brushes)
        {
            if (Application.Current.TryFindResource(key) is not System.Windows.Media.SolidColorBrush { Color: var colour }) continue;
            colours[name] = colour.A == 255
                ? $"#{colour.R:x2}{colour.G:x2}{colour.B:x2}"
                : FormattableString.Invariant($"rgba({colour.R}, {colour.G}, {colour.B}, {colour.A / 255.0:0.###})");
        }
        return JsonSerializer.Serialize(new { type = "theme", theme = _theme, colours });
    }
}
