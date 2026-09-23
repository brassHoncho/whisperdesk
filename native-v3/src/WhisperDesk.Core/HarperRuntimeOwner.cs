using System.Diagnostics;

namespace WhisperDesk.Core;

public enum GrammarRuntimeAvailability { Unverified = 0, Missing = 1, NotReady = 2, Ready = 3, Unavailable = 4 }

public enum GrammarRuntimeCleanupState { NotRequested = 0, InProgress = 1, Complete = 2, Incomplete = 3 }

public sealed record GrammarRuntimeCleanupReport
{
    public GrammarRuntimeCleanupReport(GrammarRuntimeCleanupState state, int retainedEpochCount)
    {
        if (!Enum.IsDefined(state) || retainedEpochCount is < 0 or > 2 ||
            (state == GrammarRuntimeCleanupState.Complete && retainedEpochCount != 0) ||
            (state == GrammarRuntimeCleanupState.Incomplete && retainedEpochCount == 0))
            throw new GrammarValidationException("Runtime cleanup report is invalid.");
        State = state;
        RetainedEpochCount = retainedEpochCount;
    }

    public GrammarRuntimeCleanupState State { get; }
    public int RetainedEpochCount { get; }
}

public sealed class GrammarRuntimeStatus
{
    public GrammarRuntimeStatus(GrammarRuntimeAvailability availability, GrammarReason reason)
    {
        if (!Enum.IsDefined(availability) || !Enum.IsDefined(reason)) throw new GrammarValidationException("Runtime status is invalid.");
        Availability = availability; Reason = reason;
    }
    public GrammarRuntimeAvailability Availability { get; }
    public GrammarReason Reason { get; }
    public override string ToString() => $"GrammarRuntimeStatus(availability={Availability}, reason={Reason})";
}

public sealed class GrammarRuntimeConfiguration
{
    public GrammarRuntimeConfiguration(HarperProcessDescriptor process, string privateRoot,
        GrammarDictionarySnapshot dictionary)
    {
        Process = process ?? throw new ArgumentNullException(nameof(process));
        if (!Path.IsPathFullyQualified(privateRoot)) throw new GrammarValidationException("Private root must be absolute.");
        PrivateRoot = Path.GetFullPath(privateRoot);
        Dictionary = dictionary ?? throw new ArgumentNullException(nameof(dictionary));
    }
    public HarperProcessDescriptor Process { get; }
    public string PrivateRoot { get; }
    public GrammarDictionarySnapshot Dictionary { get; }
    public override string ToString() => $"GrammarRuntimeConfiguration(process={Process}, private-root-redacted, dictionary={Dictionary})";
}

public interface IHarperRuntimeOwner : IAsyncDisposable
{
    Task<GrammarRuntimeStatus> PrepareAsync(GrammarRuntimeConfiguration configuration, CancellationToken cancellationToken);
    GrammarRuntimeStatus GetStatus();
    GrammarRuntimeCleanupReport GetCleanupReport();
}

internal sealed class HarperRuntimeTestHooks
{
    internal Func<string, CancellationToken, Task>? BeforeProcessStartAsync { get; init; }
    internal Func<Process, bool>? TryKill { get; init; }
    internal Task? AdditionalRetirementSettlement { get; init; }
    internal Action? AdditionalRetirementEntered { get; init; }
    internal HarperLspClientTestHooks? ClientHooks { get; init; }
    internal Action? BeforeStartupSettlementWait { get; init; }
    internal Action? BeforeClientSettlementWait { get; init; }
    internal Func<HarperRuntimeOwner.Epoch, Task>? BeforePrepareErrorRetirementAsync { get; init; }
}

public sealed class HarperRuntimeOwner : IHarperRuntimeOwner
{
    private static readonly TimeSpan WarmupBudget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetirementBudget = TimeSpan.FromSeconds(1);
    private readonly object _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly HarperRuntimeTestHooks? _testHooks;
    private readonly List<Epoch> _epochs = [];
    private GrammarRuntimeStatus _status = new(GrammarRuntimeAvailability.Unverified, GrammarReason.RuntimeUnavailable);
    private long _nextEpochSequence;
    private bool _disposed;
    private Task? _shutdownWork;

    internal int? LastRetiredProcessId { get; private set; }
    internal bool LastRetirementExitObserved { get; private set; }
    internal string? LastPrivateDirectory { get; private set; }
    internal bool LastPrivateDirectoryDeleted { get; private set; }
    internal bool LastShutdownMarkerObserved { get; private set; }

    public HarperRuntimeOwner(TimeProvider timeProvider) : this(timeProvider, null) { }
    internal HarperRuntimeOwner(TimeProvider timeProvider, HarperRuntimeTestHooks? testHooks)
    { _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider)); _testHooks = testHooks; }

    public GrammarRuntimeStatus GetStatus() { lock (_gate) return _status; }

    public GrammarRuntimeCleanupReport GetCleanupReport()
    {
        lock (_gate)
        {
            var retained = _epochs.Count;
            var state = !_disposed
                ? GrammarRuntimeCleanupState.NotRequested
                : retained == 0
                    ? GrammarRuntimeCleanupState.Complete
                    : _shutdownWork is { IsCompleted: false }
                        ? GrammarRuntimeCleanupState.InProgress
                        : GrammarRuntimeCleanupState.Incomplete;
            return new GrammarRuntimeCleanupReport(state, retained);
        }
    }

    public async Task<GrammarRuntimeStatus> PrepareAsync(GrammarRuntimeConfiguration configuration,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        Epoch epoch;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var matching = _epochs.LastOrDefault(value => value.DictionaryRevision == configuration.Dictionary.Revision && !value.Retiring);
            if (matching is { Ready: true }) return SetStatusLocked(GrammarRuntimeAvailability.Ready, GrammarReason.None);
            if (matching is not null) return new GrammarRuntimeStatus(GrammarRuntimeAvailability.NotReady, GrammarReason.RuntimeBusy);
            if (_epochs.Count >= 2) return SetStatusLocked(GrammarRuntimeAvailability.Unavailable, GrammarReason.RuntimeBusy);
            epoch = new Epoch(configuration.Dictionary.Revision, checked(++_nextEpochSequence));
            epoch.ActiveExchange = true;
            _epochs.Add(epoch);
            _status = new GrammarRuntimeStatus(GrammarRuntimeAvailability.NotReady, GrammarReason.RuntimeUnavailable);
            epoch.StartupWork = RunStartupAsync(epoch, configuration, cancellationToken);
        }

        try
        {
            await epoch.StartupWork.ConfigureAwait(false);
            Epoch[] superseded;
            GrammarRuntimeStatus status;
            lock (_gate)
            {
                if (_disposed || epoch.Retiring || epoch.Superseded) throw new OperationCanceledException();
                epoch.Ready = true;
                epoch.ActiveExchange = false;
                var older = _epochs.Where(value => value.Sequence < epoch.Sequence && !value.Retiring).ToArray();
                foreach (var other in older) other.Superseded = true;
                superseded = older.Where(value => value.Leases == 0).ToArray();
                status = SetStatusLocked(GrammarRuntimeAvailability.Ready, GrammarReason.None);
            }
            foreach (var other in superseded) await RetireAsync(other).ConfigureAwait(false);
            return status;
        }
        catch
        {
            if (_testHooks?.BeforePrepareErrorRetirementAsync is not null)
                await _testHooks.BeforePrepareErrorRetirementAsync(epoch).ConfigureAwait(false);
            await RetireAsync(epoch).ConfigureAwait(false);
            lock (_gate)
            {
                _status = _epochs.Any(value => value.Ready && !value.Retiring)
                    ? new GrammarRuntimeStatus(GrammarRuntimeAvailability.Ready, GrammarReason.None)
                    : new GrammarRuntimeStatus(GrammarRuntimeAvailability.Unavailable,
                        cancellationToken.IsCancellationRequested ? GrammarReason.BudgetExpired : GrammarReason.RuntimeUnavailable);
            }
            return new GrammarRuntimeStatus(GrammarRuntimeAvailability.Unavailable,
                cancellationToken.IsCancellationRequested ? GrammarReason.BudgetExpired : GrammarReason.RuntimeUnavailable);
        }
    }

    private async Task RunStartupAsync(Epoch epoch, GrammarRuntimeConfiguration configuration,
        CancellationToken callerCancellation)
    {
        await Task.Yield();
        using var timeout = new CancellationTokenSource(WarmupBudget, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            callerCancellation, timeout.Token, epoch.StartupCancellation.Token);
        await StartEpochAsync(epoch, configuration, linked.Token).ConfigureAwait(false);
    }

    internal RuntimeLease? TryAcquire(string dictionaryRevision)
    {
        lock (_gate)
        {
            if (_disposed) return null;
            var epoch = _epochs.LastOrDefault(value => value.DictionaryRevision == dictionaryRevision && value.Ready && !value.Retiring);
            if (epoch is null || !epoch.UseGate.Wait(0)) return null;
            epoch.Leases++;
            epoch.ActiveExchange = true;
            epoch.ExchangeStderrStart = epoch.StderrBytes;
            return new RuntimeLease(this, epoch);
        }
    }

    internal GrammarReason MissingLeaseReason(string dictionaryRevision)
    {
        lock (_gate)
        {
            var matching = _epochs.Any(value => value.DictionaryRevision == dictionaryRevision && value.Ready && !value.Retiring);
            return matching ? GrammarReason.RuntimeBusy : GrammarReason.DictionaryNotReady;
        }
    }

    internal Task WaitForBackgroundRetirementsAsync()
    { lock (_gate) return Task.WhenAll(_epochs.Select(value => value.RetirementWork).OfType<Task>()); }

    internal Task WaitForAllRetirementSettlementAsync()
    { lock (_gate) return Task.WhenAll(_epochs.Select(value => value.RetirementSettledSignal.Task)); }

    internal async Task MarkUnusableAsync(RuntimeLease lease, GrammarReason reason)
    {
        await RetireAsync(lease.Epoch).ConfigureAwait(false);
        lock (_gate) _status = new GrammarRuntimeStatus(GrammarRuntimeAvailability.Unavailable, reason);
    }

    private async Task StartEpochAsync(Epoch epoch, GrammarRuntimeConfiguration configuration,
        CancellationToken cancellationToken)
    {
        var root = PreparePrivateRoot(configuration.PrivateRoot);
        var directory = Path.Combine(root, "epoch-" + Guid.NewGuid().ToString("N"));
        lock (_gate) { epoch.PrivateRoot = root; epoch.PrivateDirectory = directory; }
        Directory.CreateDirectory(directory);
        ValidateOwnedEpochTarget(root, directory, requireExists: true);

        var userDictionary = Path.Combine(directory, "user-dictionary.txt");
        var workspaceDictionary = Path.Combine(directory, "workspace-dictionary.txt");
        var fileDictionary = Path.Combine(directory, "file-dictionaries");
        var ignoredLints = Path.Combine(directory, "ignored-lints");
        Directory.CreateDirectory(fileDictionary);
        Directory.CreateDirectory(ignoredLints);
        await File.WriteAllBytesAsync(userDictionary, configuration.Dictionary.Utf8Bytes.ToArray(), cancellationToken).ConfigureAwait(false);
        await File.WriteAllBytesAsync(workspaceDictionary, [], cancellationToken).ConfigureAwait(false);
        if (_testHooks?.BeforeProcessStartAsync is not null)
            await _testHooks.BeforeProcessStartAsync(directory, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var info = new ProcessStartInfo
        {
            FileName = configuration.Process.Executable,
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in configuration.Process.Arguments) info.ArgumentList.Add(argument);
        info.Environment.Clear();
        info.Environment["WHISPERDESK_GRAMMAR_PRIVATE_ROOT"] = directory;
        if (configuration.Process.IsSyntheticFixture)
            info.Environment["DOTNET_ROOT"] = Path.GetDirectoryName(configuration.Process.Executable)!;

        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        EventHandler exited = (_, _) => OnProcessExited(epoch);
        process.Exited += exited;
        epoch.ProcessExitedHandler = exited;
        if (!process.Start()) throw new InvalidOperationException("Grammar process did not start.");
        lock (_gate) epoch.Process = process;
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate) if (epoch.Retiring || _disposed) throw new OperationCanceledException();

        epoch.StderrWork = DrainStderrAsync(epoch, process.StandardError.BaseStream);
        epoch.Client = new HarperLspClient(process.StandardInput.BaseStream, process.StandardOutput.BaseStream,
            new HarperPrivateConfiguration(userDictionary, workspaceDictionary, fileDictionary, ignoredLints),
            reason => OnClientFailure(epoch, reason), _testHooks?.ClientHooks);
        await epoch.Client.InitializeAsync(cancellationToken).ConfigureAwait(false);
    }

    private void OnClientFailure(Epoch epoch, GrammarReason reason)
    {
        lock (_gate)
        {
            if (epoch.Retiring) return;
            _status = new GrammarRuntimeStatus(GrammarRuntimeAvailability.Unavailable, reason);
        }
        _ = RetireAsync(epoch);
    }

    private void OnProcessExited(Epoch epoch)
    {
        var observe = false;
        lock (_gate)
        {
            if (epoch.Retiring)
            {
                if (epoch.RetirementWork is null) observe = true;
                else epoch.ExitObservedDuringRetirement = true;
            }
        }
        if (observe) _ = RetireAsync(epoch);
    }

    private async Task DrainStderrAsync(Epoch epoch, Stream stream)
    {
        var buffer = new byte[4096];
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer).ConfigureAwait(false);
                if (read == 0) return;
                var overLimit = false;
                lock (_gate)
                {
                    epoch.StderrBytes = checked(epoch.StderrBytes + read);
                    if (ExceedsStderrLimits(epoch.StderrBytes, epoch.ExchangeStderrStart, epoch.ActiveExchange))
                    { _status = new GrammarRuntimeStatus(GrammarRuntimeAvailability.Unavailable, GrammarReason.ResourceLimit); overLimit = true; }
                }
                if (overLimit) { _ = RetireAsync(epoch); return; }
            }
        }
        catch { }
    }

    private void Release(Epoch epoch)
    {
        var retire = false;
        lock (_gate)
        {
            if (epoch.Leases > 0) epoch.Leases--;
            epoch.ActiveExchange = false;
            epoch.UseGate.Release();
            retire = epoch.Superseded && epoch.Leases == 0 && !epoch.Retiring;
        }
        if (retire) _ = RetireAsync(epoch);
    }

    private async Task RetireAsync(Epoch epoch)
    {
        TaskCompletionSource<bool>? completion = null;
        Task<bool> retirement;
        lock (_gate)
        {
            if (epoch.RetirementSettled) return;
            if (epoch.RetirementWork is not null)
            {
                retirement = epoch.RetirementWork;
            }
            else
            {
                epoch.Retiring = true;
                epoch.StartupCancellation.Cancel();
                completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                retirement = epoch.RetirementWork = completion.Task;
            }
        }
        if (completion is null) { await retirement.ConfigureAwait(false); return; }

        bool settled;
        try { settled = await RetireCoreAsync(epoch).ConfigureAwait(false); completion.TrySetResult(settled); }
        catch (Exception error) { completion.TrySetException(error); throw; }
        finally
        {
            var observeExit = false;
            lock (_gate)
            {
                if (!epoch.RetirementSettled && ReferenceEquals(epoch.RetirementWork, retirement)) epoch.RetirementWork = null;
                observeExit = !epoch.RetirementSettled && epoch.ExitObservedDuringRetirement;
                epoch.ExitObservedDuringRetirement = false;
            }
            if (observeExit) _ = RetireAsync(epoch);
        }
    }

    private async Task<bool> RetireCoreAsync(Epoch epoch)
    {
        var deadline = AddDuration(_timeProvider.GetTimestamp(), RetirementBudget);
        if (epoch.StartupWork is not null)
        {
            _testHooks?.BeforeStartupSettlementWait?.Invoke();
            if (!await WaitWithinAsync(epoch.StartupWork, deadline).ConfigureAwait(false)) return false;
        }

        Process? process;
        lock (_gate) process = epoch.Process;
        if (process is not null)
        {
            LastRetiredProcessId = process.Id;
            LastRetirementExitObserved = process.HasExited;
            LastPrivateDirectory = epoch.PrivateDirectory;
            if (!process.HasExited && (!TryKillProcess(process) || !await WaitWithinAsync(process.WaitForExitAsync(), deadline).ConfigureAwait(false)))
                return false;
            LastRetirementExitObserved = process.HasExited;
        }
        if (epoch.StderrWork is not null && !await WaitWithinAsync(epoch.StderrWork, deadline).ConfigureAwait(false)) return false;
        if (epoch.Client is not null)
        {
            _testHooks?.BeforeClientSettlementWait?.Invoke();
            if (!await WaitWithinAsync(epoch.Client.BeginSettlement(), deadline).ConfigureAwait(false)) return false;
        }
        if (_testHooks?.AdditionalRetirementSettlement is not null)
        {
            _testHooks.AdditionalRetirementEntered?.Invoke();
            if (!await WaitWithinAsync(_testHooks.AdditionalRetirementSettlement, deadline).ConfigureAwait(false)) return false;
        }

        epoch.Client?.Dispose();
        LastShutdownMarkerObserved = epoch.PrivateDirectory is not null &&
            File.Exists(Path.Combine(epoch.PrivateDirectory, "shutdown-observed"));
        if (!TryDeleteOwnedDirectory(epoch)) return false;
        if (process is not null && epoch.ProcessExitedHandler is not null) process.Exited -= epoch.ProcessExitedHandler;
        process?.Dispose();
        lock (_gate)
        {
            epoch.RetirementSettled = true;
            _epochs.Remove(epoch);
            epoch.StartupCancellation.Dispose();
        }
        epoch.RetirementSettledSignal.TrySetResult();
        return true;
    }

    internal static bool ExceedsStderrLimits(long processBytes, long exchangeStartBytes, bool exchangeActive)
    {
        if (processBytes < 0 || exchangeStartBytes < 0 || exchangeStartBytes > processBytes)
            throw new ArgumentOutOfRangeException(nameof(processBytes));
        return processBytes > HarperLspClient.MaximumProcessStderrBytes ||
            (exchangeActive && processBytes - exchangeStartBytes > HarperLspClient.MaximumExchangeStderrBytes);
    }

    private async Task<bool> WaitWithinAsync(Task task, long deadline)
    {
        var now = _timeProvider.GetTimestamp();
        if (now >= deadline) return task.IsCompleted;
        using var timeout = new CancellationTokenSource(_timeProvider.GetElapsedTime(now, deadline), _timeProvider);
        try { await task.WaitAsync(timeout.Token).ConfigureAwait(false); return true; }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { return false; }
        catch { return true; }
    }

    private bool TryKillProcess(Process process)
    {
        try
        {
            if (process.HasExited) return true;
            if (_testHooks?.TryKill is not null) return _testHooks.TryKill(process);
            process.Kill(entireProcessTree: true);
            return true;
        }
        catch { return false; }
    }

    private static string PreparePrivateRoot(string privateRoot)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(privateRoot));
        Directory.CreateDirectory(root);
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new GrammarValidationException("Private root cannot be a reparse point.");
        return root;
    }

    private bool TryDeleteOwnedDirectory(Epoch epoch)
    {
        var root = epoch.PrivateRoot;
        var directory = epoch.PrivateDirectory;
        if (root is null || directory is null) return true;
        LastPrivateDirectory = directory;
        LastPrivateDirectoryDeleted = false;
        try
        {
            ValidateOwnedEpochTarget(root, directory, requireExists: false);
            if (!Directory.Exists(directory)) { LastPrivateDirectoryDeleted = true; return true; }
            if (!TreeContainsNoReparsePoints(new DirectoryInfo(directory))) return false;
            Directory.Delete(directory, recursive: true);
            LastPrivateDirectoryDeleted = !Directory.Exists(directory);
            return LastPrivateDirectoryDeleted;
        }
        catch { return false; }
    }

    private static void ValidateOwnedEpochTarget(string root, string directory, bool requireExists)
    {
        var canonicalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var canonicalDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!Directory.Exists(canonicalRoot) ||
            (File.GetAttributes(canonicalRoot) & FileAttributes.ReparsePoint) != 0)
            throw new GrammarValidationException("Private root identity changed.");
        if (!string.Equals(Directory.GetParent(canonicalDirectory)?.FullName, canonicalRoot, StringComparison.OrdinalIgnoreCase))
            throw new GrammarValidationException("Epoch directory escaped the private root.");
        var leaf = Path.GetFileName(canonicalDirectory);
        if (!leaf.StartsWith("epoch-", StringComparison.Ordinal) || !Guid.TryParseExact(leaf["epoch-".Length..], "N", out _))
            throw new GrammarValidationException("Epoch directory identity is invalid.");
        if (requireExists && !Directory.Exists(canonicalDirectory)) throw new GrammarValidationException("Epoch directory was not created.");
        if (Directory.Exists(canonicalDirectory) && (File.GetAttributes(canonicalDirectory) & FileAttributes.ReparsePoint) != 0)
            throw new GrammarValidationException("Epoch directory cannot be a reparse point.");
    }

    private static bool TreeContainsNoReparsePoints(DirectoryInfo directory)
    {
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            if (entry is DirectoryInfo child && !TreeContainsNoReparsePoints(child)) return false;
        }
        return true;
    }

    private long AddDuration(long timestamp, TimeSpan duration)
    {
        var delta = checked((long)Math.Ceiling(duration.TotalSeconds * _timeProvider.TimestampFrequency));
        return checked(timestamp + delta);
    }

    public ValueTask DisposeAsync()
    {
        Task shutdown;
        Epoch[]? epochs = null;
        TaskCompletionSource? completion = null;
        lock (_gate)
        {
            if (_shutdownWork is not null) return new ValueTask(_shutdownWork);
            _disposed = true;
            epochs = _epochs.ToArray();
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            shutdown = _shutdownWork = completion.Task;
        }
        _ = CompleteShutdownAsync(epochs, completion);
        return new ValueTask(shutdown);
    }

    private async Task CompleteShutdownAsync(Epoch[] epochs, TaskCompletionSource completion)
    {
        try
        {
            foreach (var epoch in epochs) await RetireAsync(epoch).ConfigureAwait(false);
            lock (_gate) _status = new GrammarRuntimeStatus(GrammarRuntimeAvailability.Unavailable, GrammarReason.RuntimeUnavailable);
            completion.TrySetResult();
        }
        catch (Exception error)
        {
            completion.TrySetException(error);
        }
    }

    private GrammarRuntimeStatus SetStatusLocked(GrammarRuntimeAvailability availability, GrammarReason reason) => _status = new GrammarRuntimeStatus(availability, reason);

    internal sealed class RuntimeLease : IDisposable
    {
        private HarperRuntimeOwner? _owner;
        internal RuntimeLease(HarperRuntimeOwner owner, Epoch epoch) { _owner = owner; Epoch = epoch; }
        internal Epoch Epoch { get; }
        internal HarperLspClient Client => Epoch.Client!;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(Epoch);
    }

    internal sealed class Epoch
    {
        internal Epoch(string dictionaryRevision, long sequence) { DictionaryRevision = dictionaryRevision; Sequence = sequence; }
        internal string DictionaryRevision { get; }
        internal long Sequence { get; }
        internal SemaphoreSlim UseGate { get; } = new(1, 1);
        internal CancellationTokenSource StartupCancellation { get; } = new();
        internal Task? StartupWork { get; set; }
        internal Process? Process { get; set; }
        internal EventHandler? ProcessExitedHandler { get; set; }
        internal HarperLspClient? Client { get; set; }
        internal string? PrivateRoot { get; set; }
        internal string? PrivateDirectory { get; set; }
        internal Task? StderrWork { get; set; }
        internal long StderrBytes { get; set; }
        internal long ExchangeStderrStart { get; set; }
        internal int Leases { get; set; }
        internal bool Ready { get; set; }
        internal bool Retiring { get; set; }
        internal bool RetirementSettled { get; set; }
        internal bool ExitObservedDuringRetirement { get; set; }
        internal bool Superseded { get; set; }
        internal bool ActiveExchange { get; set; }
        internal Task<bool>? RetirementWork { get; set; }
        internal TaskCompletionSource RetirementSettledSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
