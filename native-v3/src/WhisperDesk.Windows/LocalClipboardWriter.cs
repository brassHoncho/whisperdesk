using Windows.ApplicationModel.DataTransfer;
using WhisperDesk.Core;

namespace WhisperDesk.Windows;

public enum LocalClipboardWriteStatus
{
    Copied,
    Busy,
    Unavailable,
    CopiedPersistenceUnconfirmed,
}

public sealed class LocalClipboardWriter
{
    private readonly TerminalOperations _lifetime;
    private readonly Func<DataPackage, ClipboardContentOptions, bool> _publish;
    private readonly Action _flush;
    private readonly int _ownerThreadId;

    public LocalClipboardWriter(TerminalOperations lifetime)
        : this(lifetime, (package, options) => Clipboard.SetContentWithOptions(package, options), Clipboard.Flush)
    {
    }

    internal LocalClipboardWriter(
        TerminalOperations lifetime,
        Func<DataPackage, ClipboardContentOptions, bool> publish,
        Action flush)
    {
        _lifetime = lifetime;
        _publish = publish;
        _flush = flush;
        _ownerThreadId = Environment.CurrentManagedThreadId;
    }

    public LocalClipboardWriteStatus Write(string text)
    {
        if (Environment.CurrentManagedThreadId != _ownerThreadId) return LocalClipboardWriteStatus.Unavailable;
        using var admission = _lifetime.Enter();
        if (admission is null) return LocalClipboardWriteStatus.Unavailable;

        try
        {
            var package = new DataPackage();
            package.SetText(text);
            var options = new ClipboardContentOptions
            {
                IsAllowedInHistory = false,
                IsRoamable = false,
            };
            if (!_publish(package, options)) return LocalClipboardWriteStatus.Busy;
            try
            {
                _flush();
                return LocalClipboardWriteStatus.Copied;
            }
            catch
            {
                return LocalClipboardWriteStatus.CopiedPersistenceUnconfirmed;
            }
        }
        catch
        {
            return LocalClipboardWriteStatus.Unavailable;
        }
    }
}
