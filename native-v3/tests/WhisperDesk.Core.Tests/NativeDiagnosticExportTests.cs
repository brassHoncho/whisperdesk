using System.Text;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

[Collection("NativeDataTransferSerial")]
public sealed class NativeDiagnosticExportTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "WhisperDeskDiagnosticTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void EncodesOnlyInsertionDiagnosticEnumsAndSupportsMissingSnapshot()
    {
        var diagnostic = new InsertionDiagnosticSnapshot(
            InsertionOutcome.SubmittedUnconfirmed,
            InsertionResultReason.ObservationUnconfirmed,
            InsertionRefusalReason.NonEditableTarget,
            OfferRejectionReason.RecordingMismatch,
            Attempted: true,
            Faulted: false);
        var encoded = NativeDiagnosticExport.EncodeForTesting(Snapshot() with { LastInsertionDiagnostic = diagnostic });
        using var document = System.Text.Json.JsonDocument.Parse(encoded);
        var root = document.RootElement;
        Assert.Equal(2, root.GetProperty("schema_version").GetInt32());
        var insertion = root.GetProperty("last_insertion_diagnostic");
        Assert.Equal("submitted_unconfirmed", insertion.GetProperty("outcome").GetString());
        Assert.Equal("observation_unconfirmed", insertion.GetProperty("reason").GetString());
        Assert.Equal("non_editable_target", insertion.GetProperty("adapter_reason").GetString());
        Assert.Equal("recording_mismatch", insertion.GetProperty("offer_rejection").GetString());
        Assert.True(insertion.GetProperty("attempted").GetBoolean());
        Assert.False(insertion.GetProperty("faulted").GetBoolean());
        Assert.False(root.TryGetProperty("transcript", out _));
        Assert.False(root.TryGetProperty("target", out _));

        using var withoutInsertion = System.Text.Json.JsonDocument.Parse(NativeDiagnosticExport.EncodeForTesting(Snapshot()));
        Assert.Equal(System.Text.Json.JsonValueKind.Null,
            withoutInsertion.RootElement.GetProperty("last_insertion_diagnostic").ValueKind);

        using var unknownEnum = System.Text.Json.JsonDocument.Parse(NativeDiagnosticExport.EncodeForTesting(Snapshot() with
        {
            LastInsertionDiagnostic = diagnostic with { Outcome = (InsertionOutcome)int.MaxValue }
        }));
        Assert.Equal("unavailable", unknownEnum.RootElement.GetProperty("last_insertion_diagnostic").GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task RealWriterCreatesExactBoundedPayloadAndRefusesOverwriteWithoutChangingBytes()
    {
        RequireWindows();
        Directory.CreateDirectory(_root);
        var output = Path.Combine(_root, "diagnostic.json");

        var success = await NativeDiagnosticExport.ExportAsync(Snapshot(), output);
        var original = await File.ReadAllBytesAsync(output);
        var refused = await NativeDiagnosticExport.ExportAsync(Snapshot(PrivacyRecentLocalUsage.HistorySaved), output);

        Assert.Equal(new(DiagnosticExportOutcome.Succeeded, DiagnosticExportFailure.None, DiagnosticExportCleanup.NotRequired), success);
        Assert.Equal(NativeDiagnosticExport.EncodeForTesting(Snapshot()), original);
        Assert.InRange(original.Length, 1, NativeDiagnosticExport.MaximumEncodedBytes);
        Assert.Equal(new(DiagnosticExportOutcome.Refused, DiagnosticExportFailure.AlreadyExists, DiagnosticExportCleanup.NotRequired), refused);
        Assert.Equal(original, await File.ReadAllBytesAsync(output));
    }

    [Fact]
    public async Task UnsafeAndNonCanonicalDestinationsAreRefusedWithoutCreation()
    {
        RequireWindows();
        Directory.CreateDirectory(_root);
        var outside = Path.Combine(_root, "outside.json");
        var cases = new[]
        {
            (Path.Combine(_root, "missing", "output.json"), DiagnosticExportFailure.UnsafeDestination),
            (Path.Combine(_root, "..", Path.GetFileName(_root), "traversal.json"), DiagnosticExportFailure.InvalidDestination),
            (Path.Combine(_root, "stream.json") + ":private", DiagnosticExportFailure.InvalidDestination),
            (@"\\?\" + outside, DiagnosticExportFailure.UnsafeDestination),
            (outside.Replace('\\', '/'), DiagnosticExportFailure.InvalidDestination),
            (Path.Combine(_root, "CON.json"), DiagnosticExportFailure.InvalidDestination),
            (Path.Combine(_root, "CONIN$.json"), DiagnosticExportFailure.InvalidDestination),
            (Path.Combine(_root, "COM¹.json"), DiagnosticExportFailure.InvalidDestination),
            (Path.Combine(_root, "trailing.json "), DiagnosticExportFailure.InvalidDestination),
            (Path.Combine(_root, "wrong.txt"), DiagnosticExportFailure.InvalidDestination),
        };

        foreach (var (path, failure) in cases)
        {
            var result = await NativeDiagnosticExport.ExportAsync(Snapshot(), path);
            Assert.Equal(new(DiagnosticExportOutcome.Refused, failure, DiagnosticExportCleanup.NotRequired), result);
        }
        Assert.Empty(Directory.EnumerateFiles(_root));
    }

    [Fact]
    public async Task ReparseParentIsRefusedBeforeOutputCreation()
    {
        RequireWindows();
        var physical = Path.Combine(_root, "physical");
        var alias = Path.Combine(_root, "alias");
        Directory.CreateDirectory(physical);
        try { Directory.CreateSymbolicLink(alias, physical); }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            throw Xunit.Sdk.SkipException.ForSkip($"Symbolic links unavailable: {error.GetType().Name}");
        }

        var result = await NativeDiagnosticExport.ExportAsync(Snapshot(), Path.Combine(alias, "diagnostic.json"));

        Assert.Equal(new(DiagnosticExportOutcome.Refused, DiagnosticExportFailure.UnsafeDestination, DiagnosticExportCleanup.NotRequired), result);
        Assert.Empty(Directory.EnumerateFiles(physical));
    }

    [Fact]
    public async Task IdentityFailureAndHandlePathMismatchStopBeforePayloadWithoutPathCleanup()
    {
        RequireWindows();
        Directory.CreateDirectory(_root);
        var readFailure = Path.Combine(_root, "identity-read.json");
        var readHooks = new DiagnosticExportTestHooks(FileHooks: new NativeExportTestHooks(
            IdentityReader: _ => throw new IOException("private identity failure")));

        var failedRead = await NativeDiagnosticExport.ExportForTestingAsync(Snapshot(), readFailure, readHooks);

        Assert.Equal(new(DiagnosticExportOutcome.Failed, DiagnosticExportFailure.IdentityFailed, DiagnosticExportCleanup.Unconfirmed), failedRead);
        Assert.True(File.Exists(readFailure));
        Assert.Equal(0, new FileInfo(readFailure).Length);

        var mismatch = Path.Combine(_root, "identity-mismatch.json");
        var mismatchHooks = new DiagnosticExportTestHooks(FileHooks: new NativeExportTestHooks(
            IdentityReader: stream => new CaptureArtifact(Path.Combine(_root, "other.json"), 1, 2)));

        var failedMismatch = await NativeDiagnosticExport.ExportForTestingAsync(Snapshot(), mismatch, mismatchHooks);

        Assert.Equal(new(DiagnosticExportOutcome.Failed, DiagnosticExportFailure.IdentityFailed, DiagnosticExportCleanup.Unconfirmed), failedMismatch);
        Assert.True(File.Exists(mismatch));
        Assert.Equal(0, new FileInfo(mismatch).Length);
    }

    [Fact]
    public async Task CancellationBeforeCreationSettlesWithoutAnArtifact()
    {
        RequireWindows();
        Directory.CreateDirectory(_root);
        var gate = new AsyncGate();
        using var cancellation = new CancellationTokenSource();
        var output = Path.Combine(_root, "before-create.json");
        var task = NativeDiagnosticExport.ExportForTestingAsync(Snapshot(), output,
            new(BeforeCreateAsync: gate.WaitAsync), cancellation.Token);
        await gate.Entered.Task;

        cancellation.Cancel();
        gate.Release.TrySetResult();
        var result = await task;

        Assert.Equal(new(DiagnosticExportOutcome.Cancelled, DiagnosticExportFailure.None, DiagnosticExportCleanup.NotRequired), result);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task CancellationAfterIdentityDeletesTheValidatedArtifact()
    {
        RequireWindows();
        Directory.CreateDirectory(_root);
        var gate = new AsyncGate();
        using var cancellation = new CancellationTokenSource();
        var output = Path.Combine(_root, "after-identity.json");
        var task = NativeDiagnosticExport.ExportForTestingAsync(Snapshot(), output,
            new(AfterIdentityAsync: gate.WaitAsync), cancellation.Token);
        await gate.Entered.Task;

        cancellation.Cancel();
        gate.Release.TrySetResult();
        var result = await task;

        Assert.Equal(new(DiagnosticExportOutcome.Cancelled, DiagnosticExportFailure.None, DiagnosticExportCleanup.Deleted), result);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task CancellationAfterActualPayloadWriteBeforeFlushDeletesTheValidatedArtifact()
    {
        RequireWindows();
        Directory.CreateDirectory(_root);
        var gate = new AsyncGate();
        using var cancellation = new CancellationTokenSource();
        var output = Path.Combine(_root, "after-write.json");
        var task = NativeDiagnosticExport.ExportForTestingAsync(Snapshot(), output,
            new(AfterPayloadWriteAsync: gate.WaitAsync), cancellation.Token);
        await gate.Entered.Task;

        cancellation.Cancel();
        gate.Release.TrySetResult();
        var result = await task;

        Assert.Equal(new(DiagnosticExportOutcome.Cancelled, DiagnosticExportFailure.None, DiagnosticExportCleanup.Deleted), result);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task CancellationAfterCloseBeforeSuccessDeletesTheValidatedArtifact()
    {
        RequireWindows();
        Directory.CreateDirectory(_root);
        var gate = new AsyncGate();
        using var cancellation = new CancellationTokenSource();
        var output = Path.Combine(_root, "after-close.json");
        var task = NativeDiagnosticExport.ExportForTestingAsync(Snapshot(), output,
            new(AfterCloseAsync: gate.WaitAsync), cancellation.Token);
        await gate.Entered.Task;

        cancellation.Cancel();
        gate.Release.TrySetResult();
        var result = await task;

        Assert.Equal(new(DiagnosticExportOutcome.Cancelled, DiagnosticExportFailure.None, DiagnosticExportCleanup.Deleted), result);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task WriteFlushAndCloseFailuresUseBoundedCodesAndDeleteOwnedArtifacts()
    {
        RequireWindows();
        Directory.CreateDirectory(_root);
        var write = await FailureAt("write.json", new(BeforeWriteAsync: Failing));
        var flush = await FailureAt("flush.json", new(BeforeFlushAsync: Failing));
        var close = await FailureAt("close.json", new(FileHooks: new NativeExportTestHooks(
            AfterOutputClosedAsync: Failing)));

        Assert.Equal(new(DiagnosticExportOutcome.Failed, DiagnosticExportFailure.WriteFailed, DiagnosticExportCleanup.Deleted), write);
        Assert.Equal(new(DiagnosticExportOutcome.Failed, DiagnosticExportFailure.WriteFailed, DiagnosticExportCleanup.Deleted), flush);
        Assert.Equal(new(DiagnosticExportOutcome.Failed, DiagnosticExportFailure.CloseFailed, DiagnosticExportCleanup.Deleted), close);
        Assert.Empty(Directory.EnumerateFiles(_root));
    }

    [Fact]
    public async Task EarlierWriteFailureSurvivesCloseFailure()
    {
        RequireWindows();
        Directory.CreateDirectory(_root);
        var output = Path.Combine(_root, "two-failures.json");
        var hooks = new DiagnosticExportTestHooks(
            FileHooks: new NativeExportTestHooks(AfterOutputClosedAsync: Failing),
            BeforeWriteAsync: Failing);

        var result = await NativeDiagnosticExport.ExportForTestingAsync(Snapshot(), output, hooks);

        Assert.Equal(new(DiagnosticExportOutcome.Failed, DiagnosticExportFailure.WriteFailed, DiagnosticExportCleanup.Deleted), result);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task CancellationWithCloseFailureReportsCloseFailureAfterCleanup()
    {
        RequireWindows();
        Directory.CreateDirectory(_root);
        var gate = new AsyncGate();
        using var cancellation = new CancellationTokenSource();
        var output = Path.Combine(_root, "cancel-close-failure.json");
        var hooks = new DiagnosticExportTestHooks(
            FileHooks: new NativeExportTestHooks(AfterOutputClosedAsync: Failing),
            AfterPayloadWriteAsync: gate.WaitAsync);
        var task = NativeDiagnosticExport.ExportForTestingAsync(Snapshot(), output, hooks, cancellation.Token);
        await gate.Entered.Task;

        cancellation.Cancel();
        gate.Release.TrySetResult();
        var result = await task;

        Assert.Equal(new(DiagnosticExportOutcome.Failed, DiagnosticExportFailure.CloseFailed, DiagnosticExportCleanup.Deleted), result);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task ReplacementBeforeCleanupIsPreservedAndReportedUnconfirmed()
    {
        RequireWindows();
        Directory.CreateDirectory(_root);
        var output = Path.Combine(_root, "replacement.json");
        var substitute = Encoding.UTF8.GetBytes("substitute must remain byte-for-byte intact");
        var hooks = new DiagnosticExportTestHooks(
            FileHooks: new NativeExportTestHooks(BeforeCleanupAsync: artifact =>
            {
                File.Delete(artifact.Path);
                File.WriteAllBytes(artifact.Path, substitute);
                return ValueTask.CompletedTask;
            }),
            BeforeWriteAsync: Failing);

        var result = await NativeDiagnosticExport.ExportForTestingAsync(Snapshot(), output, hooks);

        Assert.Equal(new(DiagnosticExportOutcome.Failed, DiagnosticExportFailure.WriteFailed, DiagnosticExportCleanup.Unconfirmed), result);
        Assert.Equal(substitute, await File.ReadAllBytesAsync(output));
    }

    [Fact]
    public async Task PublicTaskWaitsForCloseAndCleanupBarriers()
    {
        RequireWindows();
        Directory.CreateDirectory(_root);
        var closeGate = new AsyncGate();
        var closeOutput = Path.Combine(_root, "close-barrier.json");
        var closing = NativeDiagnosticExport.ExportForTestingAsync(Snapshot(), closeOutput,
            new(FileHooks: new NativeExportTestHooks(AfterOutputClosedAsync: closeGate.WaitAsync)));
        await closeGate.Entered.Task;
        Assert.False(closing.IsCompleted);
        closeGate.Release.TrySetResult();
        Assert.Equal(DiagnosticExportOutcome.Succeeded, (await closing).Outcome);

        var cleanupGate = new AsyncGate();
        var cleanupOutput = Path.Combine(_root, "cleanup-barrier.json");
        var cleaning = NativeDiagnosticExport.ExportForTestingAsync(Snapshot(), cleanupOutput,
            new(FileHooks: new NativeExportTestHooks(BeforeCleanupAsync: _ => cleanupGate.WaitAsync()), BeforeWriteAsync: Failing));
        await cleanupGate.Entered.Task;
        Assert.False(cleaning.IsCompleted);
        cleanupGate.Release.TrySetResult();
        var cleanupResult = await cleaning;
        Assert.Equal(new(DiagnosticExportOutcome.Failed, DiagnosticExportFailure.WriteFailed, DiagnosticExportCleanup.Deleted), cleanupResult);
        Assert.False(File.Exists(cleanupOutput));
    }

    [Fact]
    public async Task CancellationAfterSuccessfulCompletionCannotDeleteOutputRetroactively()
    {
        RequireWindows();
        Directory.CreateDirectory(_root);
        using var cancellation = new CancellationTokenSource();
        var output = Path.Combine(_root, "late-cancel.json");

        var result = await NativeDiagnosticExport.ExportAsync(Snapshot(), output, cancellation.Token);
        var bytes = await File.ReadAllBytesAsync(output);
        cancellation.Cancel();

        Assert.Equal(DiagnosticExportOutcome.Succeeded, result.Outcome);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(output));
    }

    [Fact]
    public async Task NullSnapshotIsAProgrammerArgumentError()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => NativeDiagnosticExport.ExportAsync(null!, @"C:\ignored.json"));
    }

    private async Task<DiagnosticExportResult> FailureAt(string fileName, DiagnosticExportTestHooks hooks)
    {
        var output = Path.Combine(_root, fileName);
        return await NativeDiagnosticExport.ExportForTestingAsync(Snapshot(), output, hooks);
    }

    private static PrivacyStatusSnapshot Snapshot(PrivacyRecentLocalUsage usage = PrivacyRecentLocalUsage.NoRecordingObserved) => new(
        PrivacyConfigurationState.Unconfigured,
        PrivacyProviderIntent.Unspecified,
        PrivacyRuntimeIntent.Unspecified,
        PrivacyModelIntent.Unspecified,
        PrivacyRequestedDevice.Unspecified,
        PrivacyBundleObservation.NotInspected,
        PrivacyRecorderLifecycle.Idle,
        PrivacyRecorderCaptureSignal.Unavailable,
        usage);

    private static ValueTask Failing() => ValueTask.FromException(new IOException("private synthetic failure"));

    private static void RequireWindows()
    {
        if (!OperatingSystem.IsWindows())
            throw Xunit.Sdk.SkipException.ForSkip("Native diagnostic ownership tests require Windows handle identity APIs.");
    }

    private sealed class AsyncGate
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal ValueTask WaitAsync()
        {
            Entered.TrySetResult();
            return new(Release.Task);
        }
    }
}
