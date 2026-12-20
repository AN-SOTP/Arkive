using System.Windows;

namespace Arkive.App;

/// <summary>Common Arkive messages. Keep the original result contract for callers that branch on Yes or No.</summary>
internal static class ArkiveDialog
{
    public static MessageBoxResult Show(Window owner, string message, string title = "Arkive",
        MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage image = MessageBoxImage.None,
        MessageBoxResult defaultResult = MessageBoxResult.None, bool showArtwork = false)
    {
        var (category, symbol, tone) = image switch
        {
            MessageBoxImage.Error => ("Error", "alert", "Danger"),
            MessageBoxImage.Warning => ("Attention", "alert", "Warning"),
            MessageBoxImage.Question => ("Confirmation", "help", "Info"),
            _ => ("Information", "file", "Info")
        };
        var dialog = new DialogWindow(owner, title, category, symbol, message.Length > 360 ? 674 : 546)
        {
            ShowArtwork = image == MessageBoxImage.Error || showArtwork
        };
        dialog.AllowCopy(message);
        var paragraphs = message.ReplaceLineEndings("\n").Split("\n\n", 2);
        if (tone != "Info") dialog.Note(tone, "", paragraphs[0]);
        else dialog.Add(DialogWindow.Text(paragraphs[0], paragraphs.Length == 2 ? 16 : 14, bold: paragraphs.Length == 2));
        if (paragraphs.Length == 2) dialog.Add(DialogWindow.Text(paragraphs[1]));
        switch (buttons)
        {
            case MessageBoxButton.OK:
                dialog.Choice("OK", MessageBoxResult.OK, true);
                break;
            case MessageBoxButton.YesNo:
                dialog.Choice("No", MessageBoxResult.No, isDefault: defaultResult != MessageBoxResult.Yes);
                dialog.Choice("Yes", MessageBoxResult.Yes, true, isDefault: defaultResult == MessageBoxResult.Yes);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(buttons));
        }
        return dialog.Ask();
    }
}
