using Microsoft.UI.Xaml.Controls;
using WhisperDesk.Windows;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private readonly LocalClipboardWriter _clipboard;

    private LocalClipboardWriteStatus Copy(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            (AppMessage.Title, AppMessage.Message, AppMessage.Severity) =
                ("Nothing to copy", "This item has no usable text.", InfoBarSeverity.Warning);
            AppMessage.IsOpen = true;
            return LocalClipboardWriteStatus.Unavailable;
        }
        var status = _clipboard.Write(text);
        (AppMessage.Title, AppMessage.Message, AppMessage.Severity) = status switch
        {
            LocalClipboardWriteStatus.Copied =>
                ("Copied", "Text copied. Windows clipboard history and roaming are disabled for this copy.", InfoBarSeverity.Success),
            LocalClipboardWriteStatus.Busy =>
                ("Clipboard busy", "Another app is using the clipboard. Try Copy again.", InfoBarSeverity.Warning),
            LocalClipboardWriteStatus.CopiedPersistenceUnconfirmed =>
                ("Copied with a warning", "Text was copied, but persistence after WhisperDesk closes could not be confirmed. Paste it before closing or try Copy again.", InfoBarSeverity.Warning),
            _ =>
                ("Copy unavailable", "The clipboard is unavailable. Try Copy again.", InfoBarSeverity.Error),
        };
        AppMessage.IsOpen = true;
        return status;
    }
}
