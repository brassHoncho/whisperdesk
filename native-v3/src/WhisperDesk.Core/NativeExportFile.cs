using Microsoft.Win32.SafeHandles;

namespace WhisperDesk.Core;

internal sealed class NativeExportFile
{
    private readonly SafeFileHandle _handle;
    private readonly NativeExportTestHooks? _testHooks;
    private bool _closed;

    private NativeExportFile(FileStream stream, NativeExportTestHooks? testHooks)
    {
        Stream = stream;
        _handle = stream.SafeFileHandle;
        _testHooks = testHooks;
    }

    internal FileStream Stream { get; }

    internal static NativeExportFile Create(string path, NativeExportTestHooks? testHooks)
    {
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);
        return new NativeExportFile(stream, testHooks);
    }

    internal CaptureArtifact CaptureIdentity()
    {
        var reader = _testHooks?.IdentityReader;
        return reader is null
            ? CaptureHandleIdentityReader.Read(_handle).ToArtifact()
            : reader(Stream);
    }

    internal async ValueTask CloseAsync()
    {
        if (_closed) return;
        _closed = true;
        Exception? failure = null;
        try
        {
            await Stream.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failure = error;
        }
        finally
        {
            try { _handle.Dispose(); }
            catch (Exception error) { failure ??= error; }
        }

        try
        {
            if (_testHooks?.AfterOutputClosedAsync is not null)
                await _testHooks.AfterOutputClosedAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failure ??= error;
        }

        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
