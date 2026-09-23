using System.Collections.Concurrent;
using WhisperDesk.Core;
using Native = WhisperDesk.Core.Tests.WindowsOwnedProcessLifecycleTests.ScriptedNative;

namespace WhisperDesk.Core.Tests;

public sealed class OwnedProcessResourceTests
{
    [Theory]
    [InlineData("partial", true, 4242, false)]
    [InlineData("null_thread", true, 4242, false)]
    [InlineData("partial", true, 4242, true)]
    [InlineData("valid", false, 0, false)]
    [InlineData("valid", false, -1, false)]
    [InlineData("null_thread", false, 4242, false)]
    [InlineData("invalid_thread", false, 4242, false)]
    [InlineData("null_process", false, 4242, false)]
    [InlineData("invalid_process", false, 4242, false)]
    public async Task PartialCreateAndInvalidIdentityNeverAcquireResourceIdentity(string shape, bool createFailed, int pid, bool waitFailed)
    {
        var native = new Native { CreateShape = shape, CreatedProcessId = pid, FailureAt = createFailed ? waitFailed ? "create,wait-parent" : "create" : null,
            SignalParentOnTerminateProcess = true, BlockParentWaitFailure = waitFailed, ActiveProcesses = 0 };
        var query = new Query(); var capture = NewCapture(); var owner = Owner(native, query, capture);
        Assert.Equal(OwnedProcessStartStatus.Failed, (await owner.StartAsync()).Status);
        Assert.Equal(OwnedProcessFault.ProcessCreateFailed, owner.Fault);
        var hasProcess = shape is not ("null_process" or "invalid_process");
        if (waitFailed)
        {
            // Establish create failure first, then release the independent wait failure.
            Assert.True(native.ParentWaitFailureBlocked.Wait(TimeSpan.FromSeconds(3)));
            native.AllowParentWaitFailure.Set();
            Assert.True(native.TerminateProcessCalled.Wait(TimeSpan.FromSeconds(3)));
            Assert.False(owner.RetirementConfirmed.IsCompleted); Assert.Equal(0, native.CloseCount(native.ProcessHandle));
            Assert.Equal(OwnedRetirementObservationKind.Unconfirmed, (await owner.ObserveRetirementAsync(TimeSpan.Zero)).Kind);
            Assert.True(native.AllAcquiredHandlesRemainUnclosed());
        }
        else
        {
            var retirement = await owner.RetirementConfirmed.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(hasProcess ? OwnedRetirementKind.CreatedChildTreeExited : OwnedRetirementKind.NoChildCreated, retirement.Kind);
            Assert.True(native.AllAcquiredHandlesReleasedExactlyOnce());
        }
        Assert.Equal(hasProcess ? 1 : 0, native.TerminateProcessCalls); Assert.Equal(0, native.AssignCalls); Assert.Equal(0, native.ResumeCalls);
        capture.Capture(ResourceBoundary.Settled, owner); var raw = capture.Freeze();
        Assert.Equal("process_not_created", raw.AcquisitionStatus); Assert.Null(raw.ProcessGeneration); Assert.Empty(query.Calls);
        Assert.All(new[] { raw.CreatedSuspended, raw.BeforeLoad, raw.AfterLoad, raw.BeforeStart, raw.Settled, raw.ExitObserved }, Assert.Null);
    }
    [Fact]
    public async Task UnsupportedPlatformHasNoNativeResourceCallsOrFabricatedGeneration()
    {
        var native = new Native { Supported = false }; var query = new Query(); var capture = NewCapture();
        var owner = Owner(native, query, capture); Assert.Equal(OwnedProcessFault.PlatformUnsupported, (await owner.StartAsync()).Fault);
        await owner.RetirementConfirmed.WaitAsync(TimeSpan.FromSeconds(3)); var snapshot = capture.Freeze();
        Assert.Equal("platform_unsupported", snapshot.AcquisitionStatus); Assert.Null(snapshot.ProcessGeneration); Assert.Null(snapshot.CreatedSuspended); Assert.Empty(query.Calls);
    }
    [Fact]
    public async Task ExactCreatedHandleIsSampledBeforeResumeAndExitSurvivesShortStartup()
    {
        var query = new Query(); var capture = NewCapture();
        var native = new Native { SignalParentOnResume = true, ActiveProcesses = 0, BlockThreadClose = true };
        native.OnResume = () => { Assert.Equal(2, query.Calls.Count); Assert.All(query.Calls, h => Assert.Equal(native.ProcessHandle, h)); };
        var owner = Owner(native, query, capture); var start = owner.StartAsync();
        Assert.True(native.ThreadCloseBlocked.Wait(TimeSpan.FromSeconds(3)));
        try { await owner.ParentExit.WaitAsync(TimeSpan.FromSeconds(3)); Assert.False(start.IsCompleted); }
        finally { native.AllowThreadClose.Set(); }
        Assert.Equal(OwnedProcessStartStatus.Started, (await start).Status);
        await owner.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        var snapshot = capture.Freeze();
        Assert.NotNull(snapshot.CreatedSuspended); Assert.NotNull(snapshot.ExitObserved); Assert.NotEqual(Guid.Empty, snapshot.ProcessGeneration);
        Assert.Null(snapshot.Settled); Assert.Equal(OwnedProcessFault.None, owner.Fault);
        Assert.True(native.AllAcquiredHandlesReleasedExactlyOnce());
        owner.SampleResources(capture, ResourceBoundary.BeforeStart); Assert.Equal(4, query.Calls.Count);
        Assert.Same(snapshot, capture.Freeze());
    }

    [Theory]
    [InlineData(false)][InlineData(true)]
    public async Task QueryFailureAndManagedExceptionNeverBecomeLifecycleFault(bool throws)
    {
        var query = new Query { Fail = true, Throw = throws }; var capture = NewCapture();
        var native = new Native { SignalParentOnResume = true, ActiveProcesses = 0 };
        var owner = Owner(native, query, capture); await owner.StartAsync();
        Assert.Equal(0, (await owner.Completion.WaitAsync(TimeSpan.FromSeconds(3))).ExitCode);
        var snapshot = capture.Freeze();
        Assert.Equal("query_failed", snapshot.CreatedSuspended!.Cpu.Status); Assert.Null(snapshot.CreatedSuspended.Cpu.Kernel100ns);
        Assert.NotNull(snapshot.CreatedSuspended.Cpu.BeginTicks); Assert.Equal("query_failed", snapshot.ExitObserved!.Memory.Status);
        Assert.Equal(OwnedProcessFault.None, owner.Fault);
    }

    [Fact]
    public async Task QueryBarrierPreventsFreezeExitAndHandleCloseUntilQuerySettles()
    {
        var native = new Native { ActiveProcesses = 0 }; var query = new Query(); var capture = NewCapture(); var owner = Owner(native, query, capture);
        await owner.StartAsync(); query.Block = true;
        var sampling = Task.Run(() => capture.Capture(ResourceBoundary.BeforeLoad, owner));
        Assert.True(query.Entered.Wait(TimeSpan.FromSeconds(3)));
        native.ParentSignaled = true;
        var freezing = Task.Run(() => owner.EndResourceSession(capture));
        try
        {
            Assert.False(freezing.IsCompleted); Assert.False(owner.RetirementConfirmed.IsCompleted);
            Assert.Equal(0, native.CloseCount(native.ProcessHandle));
        }
        finally { query.Release.Set(); }
        await Task.WhenAll(sampling, freezing).WaitAsync(TimeSpan.FromSeconds(3));
        await owner.RetirementConfirmed.WaitAsync(TimeSpan.FromSeconds(3));
        var count = query.Calls.Count; owner.SampleResources(capture, ResourceBoundary.Settled); Assert.Equal(count, query.Calls.Count);
        Assert.Equal(1, native.CloseCount(native.ProcessHandle));
    }

    [Fact]
    public async Task FailedCloseAndDroppedOwnerProduceUnavailableWithoutNativeCalls()
    {
        var native = new Native { SignalParentOnResume = true, ActiveProcesses = 0, FailCloseHandle = true };
        var query = new Query(); var capture = NewCapture(); var owner = Owner(native, query, capture);
        await owner.StartAsync(); await owner.ParentExit.WaitAsync(TimeSpan.FromSeconds(3));
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (native.CloseCount(native.ProcessHandle) == 0 && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.Equal(1, native.CloseCount(native.ProcessHandle)); var count = query.Calls.Count;
        capture.Capture(ResourceBoundary.Settled, owner); var snapshot = capture.Freeze();
        Assert.Equal("handle_unavailable", snapshot.Settled!.Cpu.Status); Assert.Null(snapshot.Settled.Cpu.BeginTicks);
        Assert.Equal(count, query.Calls.Count); Assert.False(owner.RetirementConfirmed.IsCompleted);
        Assert.Equal(OwnedProcessFault.HandleCloseFailed, owner.Fault);
    }

    [Fact]
    public async Task DefaultOffCreatesNoQueryAndUnboundOrReboundCaptureCannotAcquireForeignReadings()
    {
        var native = new Native { SignalParentOnResume = true, ActiveProcesses = 0 }; var query = new Query();
        var owner = Owner(native, query, null); await owner.StartAsync(); await owner.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Empty(query.Calls);
        var unbound = NewCapture(); unbound.Capture(ResourceBoundary.Settled, null); Assert.Null(unbound.Freeze().Settled);
        var foreign = NewCapture(); Assert.True(foreign.BindGeneration(Guid.NewGuid())); owner.BeginResourceSession(foreign);
        owner.SampleResources(foreign, ResourceBoundary.Settled); var snapshot = foreign.Freeze();
        Assert.Equal("process_identity_mismatch", snapshot.AcquisitionStatus); Assert.Null(snapshot.ProcessGeneration); Assert.Null(snapshot.Settled); Assert.Empty(query.Calls);
    }

    [Theory]
    [InlineData("assign")][InlineData("stream")][InlineData("resume")]
    public async Task StartupFailureAfterCreationRetainsTerminalEvidence(string failure)
    {
        var native = new Native { FailureAt = failure, SignalParentOnTerminateProcess = true, ActiveProcesses = 0 };
        var capture = NewCapture(); var owner = Owner(native, new Query(), capture);
        Assert.Equal(OwnedProcessStartStatus.Failed, (await owner.StartAsync()).Status);
        await owner.RetirementConfirmed.WaitAsync(TimeSpan.FromSeconds(3));
        var snapshot = capture.Freeze(); Assert.NotNull(snapshot.CreatedSuspended); Assert.NotNull(snapshot.ExitObserved);
    }

    internal static ResourceSessionCapture NewCapture(string kind = "cli_child") => new(Guid.NewGuid(), kind, TimeProvider.System);
    internal static WindowsOwnedProcess Owner(Native native, IOwnedProcessResourceQuery query, ResourceSessionCapture? capture) =>
        WindowsOwnedProcess.Create(new(@"C:\synthetic\child.exe", []) { ResourceCapture = capture }, null, OwnedProcessOutputMode.CaptureDiagnostics, native, TimeProvider.System, query);
    internal sealed class Query : IOwnedProcessResourceQuery
    {
        internal ConcurrentQueue<nint> Calls { get; } = new();
        internal bool Fail, Throw; internal volatile bool Block;
        internal readonly ManualResetEventSlim Entered = new(false), Release = new(false);
        public bool TryGetCpu(nint handle, out ulong kernel, out ulong user)
        {
            Calls.Enqueue(handle); kernel = (ulong)Calls.Count * 100; user = (ulong)Calls.Count * 200;
            if (Block) { Entered.Set(); if (!Release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException(); }
            if (Throw) throw new IOException("synthetic query failure"); return !Fail;
        }
        public bool TryGetMemory(nint handle, out ulong working, out ulong peak, out ulong commit)
        { Calls.Enqueue(handle); working = 1000; peak = 9000; commit = 2000; if (Throw) throw new IOException(); return !Fail; }
    }
}
