namespace WhisperDesk.Core;

/// <summary>
/// Constrains capture to the control observed at invocation. Native capture still
/// establishes the caret/context and independently verifies every safety property.
/// </summary>
public sealed record ExpectedInsertionTarget
{
    public ExpectedInsertionTarget(ulong topWindow, ulong focusedWindow, uint processId,
        ulong processCreationTime, uint guiThreadId)
    {
        if (topWindow == 0 || focusedWindow == 0 || processId == 0 || processCreationTime == 0 || guiThreadId == 0)
            throw new ArgumentException("An expected target requires complete control and process identity.");
        TopWindow = topWindow;
        FocusedWindow = focusedWindow;
        ProcessId = processId;
        ProcessCreationTime = processCreationTime;
        GuiThreadId = guiThreadId;
    }

    public ulong TopWindow { get; }
    public ulong FocusedWindow { get; }
    public uint ProcessId { get; }
    public ulong ProcessCreationTime { get; }
    public uint GuiThreadId { get; }
}
