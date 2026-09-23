using System.Globalization;

namespace WhisperDesk.Core;

internal interface IVadPipePort : IDisposable
{
    string Name { get; }
    Stream Duplex { get; }
    Task WaitForConnectionAsync(CancellationToken token);
    void Authenticate(int processId);
}

internal interface IVadChildPort : IAsyncDisposable
{
    Task<OwnedProcessStartResult> StartAsync(CancellationToken token);
    Task<OwnedParentExit> ParentExit { get; }
    Task<OwnedProcessRetirement> RetirementConfirmed { get; }
    void RequestStop();
}

// The only replaceable boundaries are Windows resources and time, never client/wire state.
internal interface IVadWindowsBindings
{
    IVadRuntimeLease CreateLease(VadRuntimeDescriptor descriptor);
    IVadPipePort CreatePipe();
    IVadChildPort CreateChild(VadRuntimeDescriptor descriptor, string pipeName);
}

internal sealed class VadWindowsBindings : IVadWindowsBindings
{
    public IVadRuntimeLease CreateLease(VadRuntimeDescriptor descriptor) =>
        OperatingSystem.IsWindows() ? new VadRuntimeLease(descriptor) : throw new PlatformNotSupportedException();
    public IVadPipePort CreatePipe() => new Pipe(OwnedChildPrivatePipe.Create("whisperdesk-vad-"));
    public IVadChildPort CreateChild(VadRuntimeDescriptor descriptor, string pipeName) =>
        new Child(CreateOwnedProcess(Path.GetFullPath(descriptor.ExecutablePath), pipeName));

    internal static string ProcessWorkingDirectory
    {
        get
        {
            var canonical = Path.GetFullPath(Environment.SystemDirectory);
            _ = VadNativePath.ForIo(canonical);
            return canonical;
        }
    }

    internal static WindowsOwnedProcess CreateOwnedProcess(string executablePath, string pipeName) =>
        WindowsOwnedProcess.Create(new ProcessRequest(VadNativePath.ForIo(executablePath),
            ["--pipe", pipeName, "--parent-pid", Environment.ProcessId.ToString(CultureInfo.InvariantCulture)]),
            VadNativePath.ForIo(ProcessWorkingDirectory), OwnedProcessOutputMode.DiscardBytes);

    private sealed class Pipe(OwnedChildPrivatePipe pipe) : IVadPipePort
    {
        public string Name => pipe.Name;
        public Stream Duplex => pipe.Stream;
        public Task WaitForConnectionAsync(CancellationToken token) => pipe.Stream.WaitForConnectionAsync(token);
        public void Authenticate(int processId) => pipe.Authenticate(processId);
        public void Dispose() => pipe.Dispose();
    }
    private sealed class Child(WindowsOwnedProcess child) : IVadChildPort
    {
        public Task<OwnedProcessStartResult> StartAsync(CancellationToken token) => child.StartAsync(token);
        public Task<OwnedParentExit> ParentExit => child.ParentExit;
        public Task<OwnedProcessRetirement> RetirementConfirmed => child.RetirementConfirmed;
        public void RequestStop() => child.RequestStop();
        public ValueTask DisposeAsync() => child.DisposeAsync();
    }
}
