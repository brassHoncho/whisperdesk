using System.Collections.Concurrent;
using System.Text;
using NSec.Cryptography;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

[Collection("NativeLicenseStoreSerial")]
public sealed class NativeLicenseOperationsTests
{
    private static readonly DateOnly Today = new(2026, 9, 10);
    private static readonly string Fingerprint = new('a', 64);

    [Fact]
    public async Task ConstructorIsInertAndDeniedReadDoesNotTouchTheStoreOrGate()
    {
        var persistence = new TestPersistence();
        var acquisition = new TestAcquisition(Ready());
        var protector = new TestProtector();
        using var signer = new SyntheticSigner();
        using var gate = new SemaphoreSlim(1, 1);
        var lifetime = new TerminalOperations();
        var admissionCalls = 0;

        var operations = new NativeLicenseOperations(
            CreateStore(persistence, signer.Verifier, protector, acquisition),
            lifetime,
            gate,
            () => { admissionCalls++; return false; });

        Assert.Equal(0, admissionCalls);
        Assert.False(operations.IsBusy);
        Assert.False(operations.IsCancellationRequested);
        Assert.False(operations.CanStart);
        var outcome = await operations.ReadAsync(Today);

        Assert.Equal(NativeLicenseOperationKind.NotAdmitted, outcome.Kind);
        Assert.Equal(2, admissionCalls);
        Assert.Equal(0, persistence.ReadCount);
        Assert.Equal(0, acquisition.Calls);
        Assert.Equal(0, protector.UnprotectCalls);
        Assert.True(gate.Wait(0));
        gate.Release();
    }

    [Fact]
    public async Task FirstCallOwnsTheControllerBeforeItsConfirmationAwaitAndDuplicateIsRejected()
    {
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var persistence = new TestPersistence();
        using var gate = new SemaphoreSlim(1, 1);
        var operations = CreateOperations(persistence, gate: gate);

        var first = operations.RemoveAsync(() => confirmation.Task);
        try
        {
            Assert.True(operations.IsBusy);
            Assert.False(operations.CanStart);
            var duplicate = await operations.ReadAsync(Today);
            Assert.Equal(NativeLicenseOperationKind.NotAdmitted, duplicate.Kind);
            Assert.True(operations.IsBusy);
            Assert.Equal(0, persistence.ReadCount);
            Assert.Equal(0, persistence.DeleteCount);

            confirmation.SetResult(false);
            Assert.Equal(NativeLicenseOperationKind.Cancelled, (await first).Kind);
            Assert.False(operations.IsBusy);
        }
        finally
        {
            confirmation.TrySetResult(false);
            await first.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void NullCollaboratorsAndConfirmationDelegateAreProgrammerErrors()
    {
        var persistence = new TestPersistence();
        using var signer = new SyntheticSigner();
        var service = CreateStore(persistence, signer.Verifier, new TestProtector(), new TestAcquisition(Ready()));
        var lifetime = new TerminalOperations();
        using var gate = new SemaphoreSlim(1, 1);

        Assert.Throws<ArgumentNullException>(() => new NativeLicenseOperations(null!, lifetime, gate, () => true));
        Assert.Throws<ArgumentNullException>(() => new NativeLicenseOperations(service, null!, gate, () => true));
        Assert.Throws<ArgumentNullException>(() => new NativeLicenseOperations(service, lifetime, null!, () => true));
        Assert.Throws<ArgumentNullException>(() => new NativeLicenseOperations(service, lifetime, gate, null!));
        var operations = new NativeLicenseOperations(service, lifetime, gate, () => true);
        Assert.Throws<ArgumentNullException>(() => { _ = operations.RemoveAsync(null!); });
        Assert.False(operations.IsBusy);
    }

    [Fact]
    public void OutcomeContractRejectsUndefinedKindsAndImpossibleShapesAndRedactsItsText()
    {
        var missing = new NativeLicenseStoreResult(NativeLicenseStoreStatus.Missing, null);

        Assert.Equal(typeof(byte), Enum.GetUnderlyingType(typeof(NativeLicenseOperationKind)));
        Assert.Equal(
            new[] { "Invalid", "Completed", "NotAdmitted", "Cancelled", "Failed", "Suppressed" },
            Enum.GetNames<NativeLicenseOperationKind>());
        Assert.ThrowsAny<ArgumentException>(() => new NativeLicenseOperationOutcome(NativeLicenseOperationKind.Invalid, null, null));
        Assert.ThrowsAny<ArgumentException>(() => new NativeLicenseOperationOutcome((NativeLicenseOperationKind)byte.MaxValue, null, null));
        Assert.ThrowsAny<ArgumentException>(() => new NativeLicenseOperationOutcome(NativeLicenseOperationKind.Completed, null, Today));
        Assert.ThrowsAny<ArgumentException>(() => new NativeLicenseOperationOutcome(NativeLicenseOperationKind.Cancelled, missing, null));
        Assert.ThrowsAny<ArgumentException>(() => new NativeLicenseOperationOutcome(NativeLicenseOperationKind.Cancelled, null, Today));

        var completed = new NativeLicenseOperationOutcome(NativeLicenseOperationKind.Completed, missing, Today);
        var text = completed.ToString();
        Assert.Contains("Completed", text, StringComparison.Ordinal);
        Assert.Contains("Missing", text, StringComparison.Ordinal);
        Assert.Contains("2026-09-10", text, StringComparison.Ordinal);
        Assert.DoesNotContain("license-code", text, StringComparison.OrdinalIgnoreCase);
        Assert.Null(new NativeLicenseOperationOutcome(NativeLicenseOperationKind.Failed, null, null).LocalDate);
    }

    [Fact]
    public async Task DismissedRemovalDoesNotAcquireTheDataGateOrCallTheStore()
    {
        var persistence = new TestPersistence();
        using var gate = new SemaphoreSlim(1, 1);
        var operations = CreateOperations(persistence, gate: gate);

        var outcome = await operations.RemoveAsync(() => Task.FromResult(false));

        Assert.Equal(NativeLicenseOperationKind.Cancelled, outcome.Kind);
        Assert.Equal(0, persistence.DeleteCount);
        Assert.True(gate.Wait(0));
        gate.Release();
    }

    [Fact]
    public async Task AdmissionChangingWhileWaitingForDataGateRejectsBeforeStoreInvocation()
    {
        var admitted = true;
        var persistence = new TestPersistence();
        using var gate = new SemaphoreSlim(1, 1);
        await gate.WaitAsync();
        var externalGateHeld = true;
        var operations = CreateOperations(persistence, gate: gate, externalAdmission: () => admitted);

        var pending = operations.ReadAsync(Today);
        try
        {
            Assert.True(operations.IsBusy);
            admitted = false;
            externalGateHeld = false;
            gate.Release();
            var outcome = await pending.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(NativeLicenseOperationKind.NotAdmitted, outcome.Kind);
            Assert.Equal(0, persistence.ReadCount);
            Assert.False(operations.IsBusy);
            Assert.True(gate.Wait(0));
            gate.Release();
        }
        finally
        {
            if (externalGateHeld) gate.Release();
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task CancelWhileWaitingForDataGateReturnsCancelledWithoutStoreInvocation()
    {
        var persistence = new TestPersistence();
        using var gate = new SemaphoreSlim(1, 1);
        await gate.WaitAsync();
        var externalGateHeld = true;
        var operations = CreateOperations(persistence, gate: gate);

        var pending = operations.StoreAsync("never-handed-off", Today);
        try
        {
            operations.Cancel();
            operations.Cancel();
            Assert.True(operations.IsBusy);
            Assert.True(operations.IsCancellationRequested);
            externalGateHeld = false;
            gate.Release();

            Assert.Equal(NativeLicenseOperationKind.Cancelled, (await pending.WaitAsync(TimeSpan.FromSeconds(5))).Kind);
            Assert.Equal(0, persistence.WriteCount);
            Assert.False(operations.IsBusy);
            Assert.False(operations.IsCancellationRequested);
        }
        finally
        {
            if (externalGateHeld) gate.Release();
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task LateCancelOfHandedOffStoreKeepsOwnerAndGateUntilActualSuccess()
    {
        using var signer = new SyntheticSigner();
        var persistence = new TestPersistence
        {
            WriteRelease = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        using var gate = new SemaphoreSlim(1, 1);
        var lifetime = new TerminalOperations();
        var operations = CreateOperations(persistence, signer, gate, lifetime);
        var code = " \t" + signer.Sign(ValidJson()) + "\r\n";

        var pending = operations.StoreAsync(code, Today);
        try
        {
            await persistence.WriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            operations.Cancel();
            Assert.True(operations.IsBusy);
            Assert.True(operations.IsCancellationRequested);
            Assert.False(gate.Wait(0));

            persistence.WriteRelease.SetResult();
            var outcome = await pending.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(NativeLicenseOperationKind.Completed, outcome.Kind);
            Assert.Equal(NativeLicenseStoreStatus.Stored, outcome.Result!.Status);
            Assert.Equal(Today, outcome.LocalDate);
            Assert.Equal(code, persistence.Protector!.LastProtectedText);
            Assert.False(operations.IsBusy);
            Assert.True(gate.Wait(0));
            gate.Release();
            await lifetime.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            persistence.WriteRelease.TrySetResult();
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task LateCancelOfHandedOffDeletePreservesWriteUncertainAndDoesNotClaimRollback()
    {
        var persistence = new TestPersistence
        {
            DeleteRelease = new(TaskCreationOptions.RunContinuationsAsynchronously),
            DeleteException = new IOException("synthetic-delete")
        };
        using var gate = new SemaphoreSlim(1, 1);
        var operations = CreateOperations(persistence, gate: gate);

        var pending = operations.RemoveAsync(() => Task.FromResult(true));
        try
        {
            await persistence.DeleteEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            operations.Cancel();
            Assert.True(operations.IsBusy);
            Assert.False(gate.Wait(0));

            persistence.DeleteRelease.SetResult();
            var outcome = await pending.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(NativeLicenseOperationKind.Completed, outcome.Kind);
            Assert.Equal(NativeLicenseStoreStatus.WriteUncertain, outcome.Result!.Status);
            Assert.Null(outcome.LocalDate);
            Assert.True(gate.Wait(0));
            gate.Release();
        }
        finally
        {
            persistence.DeleteRelease.TrySetResult();
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task ShutdownDuringHandedOffStoreKeepsLifetimeDrainPendingUntilMutationSettles()
    {
        using var signer = new SyntheticSigner();
        var persistence = new TestPersistence
        {
            WriteRelease = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        using var gate = new SemaphoreSlim(1, 1);
        var lifetime = new TerminalOperations();
        var operations = CreateOperations(persistence, signer, gate, lifetime);
        var pending = operations.StoreAsync(signer.Sign(ValidJson()), Today);
        Task? drain = null;

        try
        {
            await persistence.WriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            drain = lifetime.CloseAsync();
            operations.Cancel();

            Assert.True(operations.IsBusy);
            Assert.True(operations.IsCancellationRequested);
            Assert.False(gate.Wait(0));
            Assert.False(drain.IsCompleted);
            Assert.False(pending.IsCompleted);
            Assert.Equal(1, persistence.WriteCount);

            persistence.WriteRelease.SetResult();
            var outcome = await pending.WaitAsync(TimeSpan.FromSeconds(5));
            await drain.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(NativeLicenseOperationKind.Suppressed, outcome.Kind);
            Assert.NotNull(persistence.Value);
            Assert.False(operations.IsBusy);
            Assert.True(gate.Wait(0));
            gate.Release();
        }
        finally
        {
            persistence.WriteRelease.TrySetResult();
            operations.Cancel();
            drain ??= lifetime.CloseAsync();
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
            await drain.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task ShutdownDuringHandedOffRemoveKeepsLifetimeDrainPendingUntilMutationSettles()
    {
        var persistence = new TestPersistence
        {
            Value = "existing-native-envelope",
            DeleteRelease = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        using var gate = new SemaphoreSlim(1, 1);
        var lifetime = new TerminalOperations();
        var operations = CreateOperations(persistence, gate: gate, lifetime: lifetime);
        var pending = operations.RemoveAsync(() => Task.FromResult(true));
        Task? drain = null;

        try
        {
            await persistence.DeleteEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            drain = lifetime.CloseAsync();
            operations.Cancel();

            Assert.True(operations.IsBusy);
            Assert.True(operations.IsCancellationRequested);
            Assert.False(gate.Wait(0));
            Assert.False(drain.IsCompleted);
            Assert.False(pending.IsCompleted);
            Assert.Equal(1, persistence.DeleteCount);

            persistence.DeleteRelease.SetResult();
            var outcome = await pending.WaitAsync(TimeSpan.FromSeconds(5));
            await drain.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(NativeLicenseOperationKind.Suppressed, outcome.Kind);
            Assert.Null(persistence.Value);
            Assert.False(operations.IsBusy);
            Assert.True(gate.Wait(0));
            gate.Release();
        }
        finally
        {
            persistence.DeleteRelease.TrySetResult();
            operations.Cancel();
            drain ??= lifetime.CloseAsync();
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
            await drain.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task ShutdownSuppressesAWorkerResultRejectsNewWorkAndDrainsOnlyAfterWorkerCompletion()
    {
        var persistence = new TestPersistence
        {
            ReadRelease = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        using var gate = new SemaphoreSlim(1, 1);
        var lifetime = new TerminalOperations();
        var operations = CreateOperations(persistence, gate: gate, lifetime: lifetime);

        var pending = operations.ReadAsync(Today);
        Task? drain = null;
        try
        {
            await persistence.ReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            drain = lifetime.CloseAsync();
            operations.Cancel();
            Assert.False(drain.IsCompleted);
            Assert.Equal(NativeLicenseOperationKind.NotAdmitted, (await operations.ReadAsync(Today)).Kind);
            Assert.True(operations.IsBusy);

            persistence.ReadRelease.SetResult();
            Assert.Equal(NativeLicenseOperationKind.Suppressed, (await pending.WaitAsync(TimeSpan.FromSeconds(5))).Kind);
            await drain.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(operations.IsBusy);
        }
        finally
        {
            persistence.ReadRelease.TrySetResult();
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
            if (drain is not null) await drain.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task UnexpectedRoutineFailuresReleaseOwnershipForRetryAndFatalFailuresPropagate()
    {
        var acquisition = new TestAcquisition(Ready()) { Exception = new OperationCanceledException("unexpected") };
        var persistence = new TestPersistence();
        using var signer = new SyntheticSigner();
        using var gate = new SemaphoreSlim(1, 1);
        var operations = CreateOperations(persistence, signer, gate, acquisition: acquisition);

        var failed = await operations.StoreAsync(signer.Sign(ValidJson()), Today);
        Assert.Equal(NativeLicenseOperationKind.Failed, failed.Kind);
        Assert.False(operations.IsBusy);

        acquisition.Exception = null;
        var retry = await operations.StoreAsync(signer.Sign(ValidJson()), Today);
        Assert.Equal(NativeLicenseStoreStatus.Stored, retry.Result!.Status);

        acquisition.Exception = new OutOfMemoryException("synthetic-fatal");
        await Assert.ThrowsAsync<OutOfMemoryException>(() => operations.StoreAsync(signer.Sign(ValidJson()), Today));
        Assert.False(operations.IsBusy);
        Assert.True(gate.Wait(0));
        gate.Release();
    }

    [Fact]
    public async Task OwnerCancellationSourceRemainsUsableUntilBlockedWorkerActuallyReturns()
    {
        var persistence = new TestPersistence
        {
            ReadRelease = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ProbeCapturedToken = true
        };
        var operations = CreateOperations(persistence);

        var pending = operations.ReadAsync(Today);
        try
        {
            await persistence.ReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            operations.Cancel();

            Assert.NotNull(persistence.CapturedToken);
            using var waitHandle = persistence.CapturedToken!.Value.WaitHandle;
            Assert.True(waitHandle.WaitOne(0));
            Assert.True(operations.IsBusy);

            persistence.ReadRelease.SetResult();
            Assert.Equal(NativeLicenseOperationKind.Cancelled, (await pending.WaitAsync(TimeSpan.FromSeconds(5))).Kind);
        }
        finally
        {
            persistence.ReadRelease.TrySetResult();
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task AdmissionGettersAndCompletionStayOnDedicatedCallerContextWhileRealStoreWorkRunsInBackground()
    {
        using var caller = new PumpSynchronizationContext();
        using var signer = new SyntheticSigner();
        var persistence = new TestPersistence();
        var acquisition = new TestAcquisition(Ready());
        var protector = new TestProtector();
        var callbackThreads = new List<int>();

        var result = await caller.RunAsync(async () =>
        {
            var operations = new NativeLicenseOperations(
                CreateStore(persistence, signer.Verifier, protector, acquisition),
                new TerminalOperations(),
                new SemaphoreSlim(1, 1),
                () => { callbackThreads.Add(Environment.CurrentManagedThreadId); return true; });
            _ = operations.CanStart;
            var outcome = await operations.StoreAsync(signer.Sign(ValidJson()), Today);
            _ = operations.IsBusy;
            return (outcome, CompletionThread: Environment.CurrentManagedThreadId);
        }).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(NativeLicenseStoreStatus.Stored, result.outcome.Result!.Status);
        Assert.Equal(caller.ThreadId, result.CompletionThread);
        Assert.All(callbackThreads, thread => Assert.Equal(caller.ThreadId, thread));
        Assert.NotEqual(caller.ThreadId, acquisition.LastThreadId);
        Assert.NotEqual(caller.ThreadId, protector.LastProtectThreadId);
    }

    private static NativeLicenseOperations CreateOperations(
        TestPersistence persistence,
        SemaphoreSlim? gate = null,
        Func<bool>? externalAdmission = null,
        TerminalOperations? lifetime = null) =>
        CreateOperations(persistence, null, gate, lifetime, externalAdmission: externalAdmission);

    private static NativeLicenseOperations CreateOperations(
        TestPersistence persistence,
        SyntheticSigner? signer,
        SemaphoreSlim? gate,
        TerminalOperations? lifetime = null,
        TestAcquisition? acquisition = null,
        Func<bool>? externalAdmission = null)
    {
        var verifier = signer?.Verifier ?? new OfflineLicenseVerifier(new AlwaysInvalidVerifier());
        var protector = new TestProtector();
        persistence.Protector = protector;
        return new NativeLicenseOperations(
            CreateStore(persistence, verifier, protector, acquisition ?? new TestAcquisition(Ready())),
            lifetime ?? new TerminalOperations(),
            gate ?? new SemaphoreSlim(1, 1),
            externalAdmission ?? (() => true));
    }

    private static NativeLicenseStore CreateStore(
        TestPersistence persistence,
        OfflineLicenseVerifier verifier,
        TestProtector protector,
        TestAcquisition acquisition) => new(persistence, verifier, protector, acquisition);

    private static FingerprintAcquisitionResult Ready() =>
        new(FingerprintAcquisitionStatus.Ready, Fingerprint, FingerprintBasis.Registry, []);

    private static string ValidJson() =>
        $"{{\"v\":2,\"email\":\"synthetic@example.test\",\"issued\":\"2026-09-10\",\"type\":\"subscription\",\"expires\":\"2026-09-10\",\"max_devices\":1,\"device\":\"{Fingerprint}\"}}";

    private sealed class TestPersistence : INativeLicensePersistence
    {
        public string? Value { get; set; }
        public int ReadCount { get; private set; }
        public int WriteCount { get; private set; }
        public int DeleteCount { get; private set; }
        public Exception? DeleteException { get; set; }
        public TaskCompletionSource? ReadRelease { get; set; }
        public TaskCompletionSource? WriteRelease { get; set; }
        public TaskCompletionSource? DeleteRelease { get; set; }
        public TaskCompletionSource ReadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource WriteEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DeleteEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ProbeCapturedToken { get; set; }
        public CancellationToken? CapturedToken { get; private set; }
        public TestProtector? Protector { get; set; }

        public async Task<string?> ReadAsync(string key, CancellationToken cancellationToken)
        {
            ReadCount++;
            if (ProbeCapturedToken) CapturedToken = cancellationToken;
            ReadEntered.TrySetResult();
            if (ReadRelease is not null) await ReadRelease.Task;
            return Value;
        }

        public async Task WriteAsync(string key, string value)
        {
            WriteCount++;
            WriteEntered.TrySetResult();
            if (WriteRelease is not null) await WriteRelease.Task;
            Value = value;
        }

        public async Task DeleteAsync(string key)
        {
            DeleteCount++;
            DeleteEntered.TrySetResult();
            if (DeleteRelease is not null) await DeleteRelease.Task;
            if (DeleteException is not null) throw DeleteException;
            Value = null;
        }
    }

    private sealed class TestProtector : INativeLicenseDataProtector
    {
        public int UnprotectCalls { get; private set; }
        public int LastProtectThreadId { get; private set; }
        public string? LastProtectedText { get; private set; }

        public bool TryProtect(ReadOnlyMemory<byte> plaintext, out byte[] ciphertext)
        {
            LastProtectThreadId = Environment.CurrentManagedThreadId;
            LastProtectedText = Encoding.UTF8.GetString(plaintext.Span);
            ciphertext = plaintext.ToArray();
            for (var index = 0; index < ciphertext.Length; index++) ciphertext[index] ^= 0xa5;
            return true;
        }

        public bool TryUnprotect(ReadOnlyMemory<byte> ciphertext, out byte[] plaintext)
        {
            UnprotectCalls++;
            plaintext = ciphertext.ToArray();
            for (var index = 0; index < plaintext.Length; index++) plaintext[index] ^= 0xa5;
            return true;
        }
    }

    private sealed class TestAcquisition(FingerprintAcquisitionResult result) : INativeLicenseFingerprintAcquisition
    {
        public int Calls { get; private set; }
        public int LastThreadId { get; private set; }
        public Exception? Exception { get; set; }
        public FingerprintAcquisitionResult GetSnapshot()
        {
            Calls++;
            LastThreadId = Environment.CurrentManagedThreadId;
            if (Exception is not null) throw Exception;
            return result;
        }
    }

    private sealed class AlwaysInvalidVerifier : IOfflineEd25519Verifier
    {
        public bool Verify(ReadOnlySpan<byte> signedBytes, ReadOnlySpan<byte> signature) => false;
    }

    private sealed class SyntheticSigner : IDisposable
    {
        private readonly SignatureAlgorithm _algorithm = SignatureAlgorithm.Ed25519;
        private readonly Key _key = Key.Create(SignatureAlgorithm.Ed25519);
        public OfflineLicenseVerifier Verifier => new(Encoding.ASCII.GetString(_key.PublicKey.Export(KeyBlobFormat.PkixPublicKeyText)));
        public string Sign(string json)
        {
            var payload = Encoding.UTF8.GetBytes(json);
            var signature = Encoding.ASCII.GetBytes(Convert.ToBase64String(_algorithm.Sign(_key, payload)));
            var envelope = new byte[payload.Length + 1 + signature.Length];
            payload.CopyTo(envelope, 0);
            envelope[payload.Length] = (byte)'.';
            signature.CopyTo(envelope, payload.Length + 1);
            return Convert.ToBase64String(envelope).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
        public void Dispose() => _key.Dispose();
    }

    private sealed class PumpSynchronizationContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];
        private readonly Thread _thread;
        private readonly TaskCompletionSource<int> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public PumpSynchronizationContext()
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "Task13dLicenseCaller" };
            _thread.Start();
            ThreadId = _started.Task.GetAwaiter().GetResult();
        }

        public int ThreadId { get; }

        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

        public Task<T> RunAsync<T>(Func<Task<T>> action)
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(async _ =>
            {
                try { completion.SetResult(await action()); }
                catch (Exception exception) { completion.SetException(exception); }
            }, null);
            return completion.Task;
        }

        private void Run()
        {
            SynchronizationContext.SetSynchronizationContext(this);
            _started.SetResult(Environment.CurrentManagedThreadId);
            foreach (var work in _queue.GetConsumingEnumerable()) work.Callback(work.State);
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            Assert.True(_thread.Join(TimeSpan.FromSeconds(5)));
            _queue.Dispose();
        }
    }
}
