using System.Collections.ObjectModel;
using WhisperDesk.Core;

namespace WhisperDesk_App;

public enum GrammarAppSaveState { Saved, Failed, Cancelled }
public enum GrammarAppDisplay { Off, Excluded, Ready, Applied, Unchanged, SkippedTimeLimit, Unavailable }
public enum GrammarReconciliationState { Reconciled, AlreadyBound, Inactive, Failed, Closed }
public enum CleanupAppSaveState { Saved, Failed, Cancelled }
public enum CleanupPublishState { PublishedValid, PublishedInvalid, Cancelled, Closed }
public enum DictationDeliveryState { Pending, Confirmed, ManualCopy, Refused, Unconfirmed, Cancelled }
public sealed record DictationDeliverySnapshot(Guid RecordingId, Guid AttemptId, Guid OperationId,
    long Revision, DictationDeliveryState State);

public sealed record GrammarReconciliationResult(GrammarReconciliationState State, string? Detail = null)
{
    public bool IsReconciled => State is GrammarReconciliationState.Reconciled or
        GrammarReconciliationState.AlreadyBound or GrammarReconciliationState.Inactive;
}

public sealed record GrammarAppStatus(GrammarAppDisplay Display, string Detail, bool InsertionConfirmed = false)
{
    public string Label => Display switch
    {
        GrammarAppDisplay.Off => "Off",
        GrammarAppDisplay.Excluded => "Excluded",
        GrammarAppDisplay.Ready => "Ready",
        GrammarAppDisplay.Applied => "Applied",
        GrammarAppDisplay.Unchanged => "Unchanged",
        GrammarAppDisplay.SkippedTimeLimit => "Skipped (time limit)",
        _ => "Unavailable"
    };
}

public sealed record GrammarShutdownAttention(string Title, string Message);

public sealed record GrammarAppSaveResult(GrammarAppSaveState State, GrammarSettings Effective,
    GrammarSettings Draft, string? Error = null);

public sealed record CleanupAppSaveResult(CleanupAppSaveState State,
    CleanupSettingsLoadResult Effective, CleanupSettingsLoadResult Draft, string? Error = null);

public sealed record CleanupPublishResult(CleanupPublishState State,
    CleanupSettingsLoadResult Effective, string? Error = null);

public sealed class GrammarCaptureAdmission
{
    internal GrammarCaptureAdmission(RecorderVadStartSource source, InsertionTicket ticket,
        InsertionPolicySnapshot policy, GrammarSnapshot grammar)
    { Source = source; Ticket = ticket; Policy = policy; Grammar = grammar; }
    public RecorderVadStartSource Source { get; }
    internal InsertionTicket Ticket { get; }
    public InsertionPolicySnapshot Policy { get; }
    public GrammarSnapshot Grammar { get; }
}

public sealed class GrammarInsertionAdapterEpoch
{
    public GrammarInsertionAdapterEpoch(IInsertionAdapter adapter, IAsyncDisposable lifetime)
    { Adapter = adapter ?? throw new ArgumentNullException(nameof(adapter)); Lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime)); }
    public IInsertionAdapter Adapter { get; }
    internal IAsyncDisposable Lifetime { get; }
}

public interface IGrammarRuntimeComposition : IAsyncDisposable
{
    bool VerifyArtifact();
    Task<GrammarRuntimeStatus> PrepareAsync(GrammarDictionarySnapshot dictionary, CancellationToken cancellationToken);
    GrammarRuntimeStatus GetStatus();
    GrammarRuntimeCleanupReport GetCleanupReport();
}

/// <summary>UI-independent owner for one App grammar/runtime/insertion lifetime.</summary>
public sealed class GrammarInsertionAppFlow
{
    private static readonly bool ProductionHarperActivationEnabled = false;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _publicationGate = new(1, 1);
    private readonly TimeProvider _timeProvider;
    private readonly IGrammarRuntimeComposition _runtime;
    private readonly ILocalGrammarPolisher _polisher;
    private readonly Func<ushort, CancellationToken, Task<GrammarInsertionAdapterEpoch?>> _startAdapter;
    private readonly bool _grammarActivationEnabled;
    private readonly bool _requireSavedOutputMode;
    private DictationOutputSettingsLoad _outputState = DictationOutputSettings.FromSettings(new Dictionary<string, string?>());
    private Task _outputWork = Task.CompletedTask;
    private int _outputPublications;
    private long _outputPublicationRevision;
    private Exception? _adapterRetirementFailure;
    private GrammarInsertionAdapterEpoch? _failedRetirementEpoch;
    private GrammarSettings _settings = new(true, GrammarLevel.Medium, []);
    private CleanupSettingsLoadResult _cleanupState = CleanupSettingsCodec.Load(
        new Dictionary<string, string?>());
    private bool _settingsValid = true;
    private IReadOnlyDictionary<string, string?> _storedValues =
        new ReadOnlyDictionary<string, string?>(new Dictionary<string, string?>());
    private IReadOnlyList<VocabularyEntry> _vocabulary = Array.Empty<VocabularyEntry>();
    private string _configurationRevision = NewRevision();
    private GrammarDictionarySnapshot _dictionary = GrammarDictionary.Build([], [], NewRevision());
    private GrammarRuntimeStatus _runtimeStatus = new(GrammarRuntimeAvailability.Unverified, GrammarReason.RuntimeUnavailable);
    private string? _readyDictionaryRevision;
    private GrammarInsertionAdapterEpoch? _adapterEpoch;
    private InsertionCoordinator? _coordinator;
    private GrammarCaptureAdmission? _active;
    private Guid? _boundRecording;
    private Guid? _boundAttempt;
    private DictationDeliverySnapshot? _delivery;
    private long _deliveryRevision;
    private InsertionDiagnosticSnapshot? _lastInsertionDiagnostic;

    public DictationDeliverySnapshot? Delivery { get { lock (_gate) return _delivery; } }
    public InsertionDiagnosticSnapshot? LastInsertionDiagnostic
    {
        get { lock (_gate) return _lastInsertionDiagnostic; }
    }

    public bool IsManualCopyRecording(RecorderVadStartSource source)
    {
        lock (_gate) return (_outputState.Recognized && _outputState.Settings.Mode == DictationOutputMode.SaveForCopy) ||
            (_requireSavedOutputMode && source == RecorderVadStartSource.Button);
    }

    public void TrackRecordingWithoutInsertion(RecorderSnapshot snapshot, bool manualCopy)
    {
        lock (_gate)
        {
            if (_closed || snapshot.RecordingId is not Guid recording || snapshot.AttemptId is not Guid attempt) return;
            _lastInsertionDiagnostic = null;
            _delivery = new(recording, attempt, Guid.NewGuid(), ++_deliveryRevision,
                manualCopy ? DictationDeliveryState.ManualCopy : DictationDeliveryState.Refused);
        }
    }
    private Task<GrammarAppStatus> _observation = Task.FromResult(new GrammarAppStatus(GrammarAppDisplay.Unavailable, "Automatic insertion is not initialized."));
    private Task _offerSettlement = Task.CompletedTask;
    private Task _adapterWork = Task.CompletedTask;
    private Task _runtimeWork = Task.CompletedTask;
    private Task<GrammarRuntimeCleanupReport>? _shutdown;
    private ushort? _invocationKey;
    private long _operationGeneration;
    private bool _initialized;
    // `_initialized` records that this flow entered its activation lifetime;
    // this separate fact distinguishes a failed replacement of an active
    // consumer from a genuinely never-activated flow.
    private bool _hasActivatedConsumer;
    private bool _closed;
    private readonly Func<bool>? _engineeringTargetAvailable;
    private string? _originalFinal;
    private GrammarAppStatus _status = new(GrammarAppDisplay.Unavailable, "Automatic insertion is not initialized.");
    private GrammarRuntimeCleanupReport _cleanupReport =
        new(GrammarRuntimeCleanupState.NotRequested, 0);

    public GrammarInsertionAppFlow(TimeProvider timeProvider, IGrammarRuntimeComposition runtime,
        ILocalGrammarPolisher polisher,
        Func<ushort, CancellationToken, Task<GrammarInsertionAdapterEpoch?>> startAdapter,
        bool grammarActivationEnabled, bool requireSavedOutputMode, Func<bool>? engineeringTargetAvailable = null)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _polisher = polisher ?? throw new ArgumentNullException(nameof(polisher));
        _startAdapter = startAdapter ?? throw new ArgumentNullException(nameof(startAdapter));
        _grammarActivationEnabled = grammarActivationEnabled;
        _requireSavedOutputMode = requireSavedOutputMode;
        _engineeringTargetAvailable = engineeringTargetAvailable;
    }

    public static GrammarInsertionAppFlow CreateProduction(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var time = TimeProvider.System;
        var owner = new HarperRuntimeOwner(time);
        var runtime = new ProductionGrammarRuntime(owner,
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Runtime", "grammar", "harper-ls.exe")),
            Path.GetFullPath(Path.Combine(paths.Data, "GrammarRuntime")));
        var helper = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Runtime", "insertion", "insertion-host.exe"));
        return new GrammarInsertionAppFlow(time, runtime, new LocalGrammarPolisher(owner, time), async (key, token) =>
        {
            var artifact = await InsertionRuntimeArtifact.OpenAsync(helper, token).ConfigureAwait(false);
            try
            {
                var adapter = await WindowsInsertionAdapter.StartAsync(new WindowsInsertionSettings(artifact.HelperPath, [key],
                    dispatchMode: InsertionDispatchMode.AutomaticEditableField), token).ConfigureAwait(false);
                return new GrammarInsertionAdapterEpoch(adapter, new ProductionInsertionLifetime(adapter, artifact));
            }
            catch (InsertionCleanupException error)
            {
                // Keep both authorities attached to this flow even when StartAsync
                // never returned a usable adapter. No replacement may start.
                throw new ProductionInsertionCleanupException(new GrammarInsertionAdapterEpoch(error.Adapter,
                    new ProductionInsertionLifetime(error.Adapter, artifact)), error);
            }
            catch { artifact.Dispose(); throw; }
        }, ProductionHarperActivationEnabled, requireSavedOutputMode: true);
    }

    public static GrammarInsertionAppFlow CreateEngineeringPreview(AppPaths paths,
        Func<ushort, WindowsInsertionSettings?> settings, Func<bool> targetAvailable,
        bool grammarActivationEnabled = false)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(targetAvailable);
        var time = TimeProvider.System;
        var owner = new HarperRuntimeOwner(time);
        var runtime = new ProductionGrammarRuntime(owner, Path.Combine(AppContext.BaseDirectory, "Runtime", "grammar", "harper-ls.exe"),
            Path.Combine(paths.Data, "GrammarRuntime"));
        return new(time, runtime, new LocalGrammarPolisher(owner, time), async (key, token) =>
        {
            var selected = settings(key);
            if (selected is null || !targetAvailable()) return null;
            var adapter = await WindowsInsertionAdapter.StartAsync(selected, token).ConfigureAwait(false);
            return new GrammarInsertionAdapterEpoch(adapter, adapter);
        }, grammarActivationEnabled, requireSavedOutputMode: false, targetAvailable);
    }

    public DictationOutputSettingsLoad OutputState { get { lock (_gate) return _outputState; } }
    public bool OutputInsertionReady
    {
        get { lock (_gate) return !_closed && _initialized && _outputPublications == 0 &&
            _adapterRetirementFailure is null && _failedRetirementEpoch is null && OutputInsertionAllowedLocked() && _coordinator is not null; }
    }
    public bool AutomaticOutputReadyForShortcut
    {
        get
        {
            lock (_gate)
            {
                if (!_requireSavedOutputMode ||
                    (_outputState.Recognized && _outputState.Settings.Mode == DictationOutputMode.SaveForCopy)) return true;
                return !_closed && _initialized && _outputPublications == 0 &&
                    _adapterRetirementFailure is null && _failedRetirementEpoch is null &&
                    OutputInsertionAllowedLocked() && _coordinator is not null;
            }
        }
    }
    private bool OutputInsertionAllowedLocked() => !_requireSavedOutputMode ||
        (_outputState.Recognized &&
         _outputState.Settings.Mode == DictationOutputMode.InsertIntoSupportedField);

    public DictationOutputSettingsLoad LoadOutputSettings(IReadOnlyDictionary<string, string?> values)
    {
        var loaded = DictationOutputSettings.FromSettings(values);
        lock (_gate)
        {
            ThrowIfClosed();
            if (_initialized) throw new InvalidOperationException("Output settings must be loaded before initialization.");
            _outputState = loaded;
            _status = StatusBeforeOperationLocked();
        }
        return loaded;
    }

    /// <summary>Publishes an already committed preference. Failure never rolls back the saved choice.</summary>
    public Task<GrammarReconciliationResult> PublishCommittedOutputSettingsAsync(
        IReadOnlyDictionary<string, string?> values, int invocationVirtualKey, CancellationToken cancellationToken = default)
    {
        var loaded = DictationOutputSettings.FromSettings(values);
        var key = ValidateKey(invocationVirtualKey);
        lock (_gate)
        {
            if (_closed) return Task.FromResult(new GrammarReconciliationResult(GrammarReconciliationState.Closed, "Grammar insertion is closed."));
            _outputPublications++;
            _outputState = loaded;
            var revision = ++_outputPublicationRevision;
            if (_requireSavedOutputMode) CancelActiveLocked("The saved dictation output choice changed.");
            var work = PublishOutputCoreAsync(revision, key, cancellationToken);
            _outputWork = Task.WhenAll(_outputWork, work);
            return work;
        }
    }

    private async Task<GrammarReconciliationResult> PublishOutputCoreAsync(
        long revision, ushort key, CancellationToken cancellationToken)
    {
        // Persistence has already succeeded. Cancellation cannot discard publication
        // of Copy or skip retirement of a helper that was previously enabled.
        await _publicationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            GrammarInsertionAdapterEpoch? retired;
            Task settlement;
            lock (_gate)
            {
                if (_closed) return new(GrammarReconciliationState.Closed, "Grammar insertion is closed.");
                if (revision != _outputPublicationRevision) return new(GrammarReconciliationState.Inactive, "A newer saved output choice superseded this publication.");
                if (!_requireSavedOutputMode) return new(GrammarReconciliationState.Inactive, "Engineering insertion uses its explicit preview admission.");
                if (!_initialized) { _status = StatusBeforeOperationLocked(); return new(GrammarReconciliationState.Inactive); }
                if (OutputInsertionAllowedLocked() && _coordinator is not null && _invocationKey == key)
                    return new(GrammarReconciliationState.AlreadyBound);
                var coordinator = _coordinator;
                retired = _adapterEpoch;
                settlement = _offerSettlement;
                CancelActiveLocked("The saved dictation output choice changed.", coordinator);
                coordinator?.Close();
                _coordinator = null; _adapterEpoch = null; _invocationKey = null;
                _status = StatusBeforeOperationLocked();
            }
            await ObserveAsync(settlement).ConfigureAwait(false);
            if (retired is not null)
            {
                try { await RetireAdapterEpochAsync(retired).ConfigureAwait(false); }
                catch (Exception error)
                {
                    lock (_gate) { _adapterRetirementFailure = error; _status = Unavailable("The saved output choice is retained, but insertion helper cleanup could not be confirmed. Restart WhisperDesk after reviewing the cleanup error."); }
                    return new(GrammarReconciliationState.Failed, "Insertion helper cleanup could not be confirmed.");
                }
            }
            lock (_gate)
            {
                if (_closed) return new(GrammarReconciliationState.Closed, "Grammar insertion is closed.");
                if (_adapterRetirementFailure is not null) return new(GrammarReconciliationState.Failed, "Prior insertion helper cleanup could not be confirmed.");
                if (!OutputInsertionAllowedLocked()) return new(GrammarReconciliationState.Inactive);
            }
            if (!await StartAdapterAsync(key, cancellationToken).ConfigureAwait(false))
                return new(GrammarReconciliationState.Failed, "The saved insertion choice is retained, but the verified insertion helper is unavailable.");
            await PreparePublishedDictionaryAsync(Dictionary, cancellationToken).ConfigureAwait(false);
            return new(GrammarReconciliationState.Reconciled);
        }
        finally { lock (_gate) _outputPublications--; _publicationGate.Release(); }
    }

    public bool EngineeringGrammarOffReady
    {
        get { lock (_gate) return EngineeringGrammarOffReadyLocked(); }
    }

    private bool EngineeringGrammarOffReadyLocked() => _settingsValid && !_settings.Enabled &&
        _storedValues.GetValueOrDefault(GrammarSettingsCodec.EnabledKey) == "false";

    public bool EngineeringGrammarActivationEnabled => _grammarActivationEnabled;

    /// <summary>Admission for a new controlled target/capture; an existing capture keeps its own snapshot.</summary>
    public bool EngineeringTargetStartReady
    {
        get { lock (_gate) return !_closed && EngineeringTargetStartReadyLocked(); }
    }

    private bool EngineeringConfigurationReadyLocked() => EngineeringGrammarOffReadyLocked() ||
        (_grammarActivationEnabled && _settingsValid && _settings.Enabled &&
         _storedValues.GetValueOrDefault(GrammarSettingsCodec.EnabledKey) == "true");

    private bool EngineeringTargetStartReadyLocked()
    {
        if (EngineeringGrammarOffReadyLocked()) return true;
        if (!EngineeringConfigurationReadyLocked() ||
            _runtimeStatus.Availability != GrammarRuntimeAvailability.Ready ||
            !string.Equals(_readyDictionaryRevision, _dictionary.Revision, StringComparison.Ordinal)) return false;
        // The owner can retire after preparation (for example after a timeout). Do not use stale readiness.
        try { return _runtime.GetStatus().Availability == GrammarRuntimeAvailability.Ready; }
        catch { return false; }
    }

    private string EngineeringAdmissionDetailLocked() => _grammarActivationEnabled
        ? "Controlled insertion requires a live target, the recording shortcut, and saved grammar Off or saved On with the current local grammar runtime ready."
        : "Controlled insertion requires a live target, saved grammar Off, and the recording shortcut.";

    public async Task<bool> ActivateEngineeringTargetAsync(int invocationVirtualKey, CancellationToken token = default)
    {
        await _publicationGate.WaitAsync(token).ConfigureAwait(false);
        try { return await ActivateEngineeringTargetCoreAsync(invocationVirtualKey, token).ConfigureAwait(false); }
        finally { _publicationGate.Release(); }
    }

    private async Task<bool> ActivateEngineeringTargetCoreAsync(int invocationVirtualKey, CancellationToken token)
    {
        var key = ValidateKey(invocationVirtualKey);
        GrammarInsertionAdapterEpoch? retired;
        Task settlement;
        lock (_gate)
        {
            if (_engineeringTargetAvailable is null || _closed || !_initialized || _active is not null ||
                !EngineeringTargetStartReadyLocked() || !_engineeringTargetAvailable()) return false;
            retired = _adapterEpoch;
            settlement = _offerSettlement;
            _coordinator?.Close();
            _coordinator = null; _adapterEpoch = null; _invocationKey = null;
        }
        await ObserveAsync(settlement).ConfigureAwait(false);
        if (retired is not null) await RetireAdapterEpochAsync(retired).ConfigureAwait(false);
        return await StartAdapterAsync(key, token).ConfigureAwait(false);
    }

    public GrammarSettings Settings { get { lock (_gate) return Freeze(_settings); } }
    public CleanupSettingsLoadResult CleanupState { get { lock (_gate) return _cleanupState; } }
    public bool SettingsValid { get { lock (_gate) return _settingsValid; } }
    public IReadOnlyDictionary<string, string?> StoredValues { get { lock (_gate) return CopyStored(_storedValues); } }
    public GrammarDictionarySnapshot Dictionary { get { lock (_gate) return _dictionary; } }
    public GrammarAppStatus Status { get { lock (_gate) return _status; } }
    public bool HasActiveCapture { get { lock (_gate) return _active is not null; } }
    public string? OriginalFinal { get { lock (_gate) return _originalFinal; } }
    public Task<GrammarAppStatus> ActiveObservation { get { lock (_gate) return _observation; } }
    public GrammarRuntimeCleanupReport CleanupReport { get { lock (_gate) return _cleanupReport; } }

    /// <summary>
    /// Waits for an in-flight settings or vocabulary publication without
    /// holding the gate that its callbacks use. Data-transfer admission uses
    /// this as a settlement barrier before reading or replacing preferences.
    /// </summary>
    public async Task DrainPendingPublicationAsync(CancellationToken cancellationToken = default)
    {
        await _publicationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        _publicationGate.Release();
    }

    public GrammarSettingsLoadResult LoadSettings(IReadOnlyDictionary<string, string?> values,
        IReadOnlyList<VocabularyEntry> vocabulary)
    {
        ArgumentNullException.ThrowIfNull(values); ArgumentNullException.ThrowIfNull(vocabulary);
        var loaded = GrammarSettingsCodec.Load(values);
        lock (_gate)
        {
            ThrowIfClosed();
            _settings = Freeze(loaded.Settings);
            _settingsValid = loaded.IsValid;
            _storedValues = CopyStored(loaded.StoredValues);
            _vocabulary = FreezeVocabulary(vocabulary);
            _configurationRevision = NewRevision();
            try
            {
                _dictionary = BuildDictionary(_settings, _vocabulary);
                _status = StatusBeforeOperationLocked();
            }
            catch (GrammarValidationException)
            {
                _settingsValid = false;
                _status = Unavailable("Saved grammar settings or vocabulary cannot form a valid dictionary. Review the preserved values.");
            }
            if (_engineeringTargetAvailable is not null && !EngineeringConfigurationReadyLocked())
                CancelActiveLocked(EngineeringAdmissionDetailLocked());
        }
        return loaded;
    }

    public CleanupSettingsLoadResult LoadCleanupSettings(IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var loaded = CleanupSettingsCodec.Load(values);
        lock (_gate)
        {
            ThrowIfClosed();
            if (_initialized) throw new InvalidOperationException("Cleanup settings must be loaded before initialization.");
            _cleanupState = loaded;
        }
        return loaded;
    }

    public async Task<CleanupAppSaveResult> SaveCleanupSettingsAsync(
        IReadOnlyDictionary<string, string?> draft,
        Func<IReadOnlyDictionary<string, string>, CancellationToken, Task> persist,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(persist);
        var draftResult = CleanupSettingsCodec.Load(new Dictionary<string, string?>(draft, StringComparer.Ordinal));
        CleanupSettingsLoadResult effective;
        lock (_gate) effective = _cleanupState;
        if (!draftResult.IsValid)
            return new(CleanupAppSaveState.Failed, effective, draftResult, "Cleanup settings are invalid.");

        try { await _publicationGate.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new(CleanupAppSaveState.Cancelled, CleanupState, draftResult); }
        try
        {
            lock (_gate)
            {
                if (_closed) return new(CleanupAppSaveState.Cancelled, _cleanupState, draftResult);
                if (cancellationToken.IsCancellationRequested)
                    return new(CleanupAppSaveState.Cancelled, _cleanupState, draftResult);
            }
            var canonical = new Dictionary<string, string>(draftResult.CanonicalValues, StringComparer.Ordinal);
            await persist(new ReadOnlyDictionary<string, string>(canonical), cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                if (_closed) return new(CleanupAppSaveState.Cancelled, _cleanupState, draftResult);
                _cleanupState = CleanupSettingsCodec.Load(canonical.ToDictionary(
                    static item => item.Key, static item => (string?)item.Value, StringComparer.Ordinal));
                effective = _cleanupState;
            }
            return new(CleanupAppSaveState.Saved, effective, draftResult);
        }
        catch (OperationCanceledException) { return new(CleanupAppSaveState.Cancelled, CleanupState, draftResult); }
        catch { return new(CleanupAppSaveState.Failed, CleanupState, draftResult, "Cleanup settings could not be saved."); }
        finally { _publicationGate.Release(); }
    }

    public async Task<CleanupPublishResult> PublishCommittedCleanupSettingsAsync(
        IReadOnlyDictionary<string, string?> values, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        var loaded = CleanupSettingsCodec.Load(new Dictionary<string, string?>(values, StringComparer.Ordinal));
        try { await _publicationGate.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new(CleanupPublishState.Cancelled, CleanupState); }
        try
        {
            lock (_gate)
            {
                if (_closed) return new(CleanupPublishState.Closed, _cleanupState);
                if (cancellationToken.IsCancellationRequested)
                    return new(CleanupPublishState.Cancelled, _cleanupState);
                _cleanupState = loaded;
                return new(loaded.IsValid ? CleanupPublishState.PublishedValid : CleanupPublishState.PublishedInvalid, loaded);
            }
        }
        finally { _publicationGate.Release(); }
    }

    public async Task<GrammarAppSaveResult> SaveSettingsAsync(GrammarSettings draft,
        Func<IReadOnlyDictionary<string, string>, CancellationToken, Task> persist,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft); ArgumentNullException.ThrowIfNull(persist);
        var frozen = Freeze(draft);
        IReadOnlyDictionary<string, string> serialized;
        GrammarDictionarySnapshot dictionary;
        try
        {
            serialized = GrammarSettingsCodec.Serialize(frozen);
            await _publicationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return new(GrammarAppSaveState.Cancelled, Settings, frozen); }
        catch (GrammarValidationException error) { return new(GrammarAppSaveState.Failed, Settings, frozen, error.Message); }
        try
        {
            lock (_gate)
            {
                if (_closed) return new(GrammarAppSaveState.Cancelled, Freeze(_settings), frozen);
                dictionary = BuildDictionary(frozen, _vocabulary);
            }
            await persist(serialized, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                if (_closed) return new(GrammarAppSaveState.Cancelled, Freeze(_settings), frozen);
                _settings = frozen;
                _settingsValid = true;
                _storedValues = serialized.ToDictionary(static item => item.Key, static item => (string?)item.Value, StringComparer.Ordinal);
                if (_engineeringTargetAvailable is not null && !EngineeringConfigurationReadyLocked())
                    CancelActiveLocked(EngineeringAdmissionDetailLocked());
                _configurationRevision = NewRevision();
                _dictionary = dictionary;
                _status = StatusBeforeOperationLocked();
            }
            await PreparePublishedDictionaryAsync(dictionary, cancellationToken).ConfigureAwait(false);
            return new(GrammarAppSaveState.Saved, Settings, frozen);
        }
        catch (OperationCanceledException) { return new(GrammarAppSaveState.Cancelled, Settings, frozen); }
        catch (GrammarValidationException error) { return new(GrammarAppSaveState.Failed, Settings, frozen, error.Message); }
        catch { return new(GrammarAppSaveState.Failed, Settings, frozen, "Grammar settings could not be saved."); }
        finally { _publicationGate.Release(); }
    }

    public async Task PublishVocabularyAsync(IReadOnlyList<VocabularyEntry> vocabulary,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(vocabulary);
        await _publicationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            GrammarDictionarySnapshot dictionary;
            try
            {
                lock (_gate)
                {
                    if (_closed) return;
                    var frozen = FreezeVocabulary(vocabulary);
                    dictionary = BuildDictionary(_settings, frozen);
                    _vocabulary = frozen;
                    _dictionary = dictionary;
                    _status = StatusBeforeOperationLocked();
                }
            }
            catch (GrammarValidationException)
            {
                lock (_gate)
                {
                    if (!_closed)
                        _status = Unavailable("The committed vocabulary cannot be used for grammar; the prior dictionary remains active.");
                }
                return;
            }
            await PreparePublishedDictionaryAsync(dictionary, cancellationToken).ConfigureAwait(false);
        }
        finally { _publicationGate.Release(); }
    }

    /// <summary>
    /// Publishes a committed dictionary while retaining a finite outcome for
    /// the import reconciler. Inactive grammar is a safe no-op; an active
    /// runtime must prove preparation before its dictionary is replaced.
    /// </summary>
    public async Task<GrammarReconciliationResult> PublishVocabularyForReconciliationAsync(
        IReadOnlyList<VocabularyEntry> vocabulary, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(vocabulary);
        try { await _publicationGate.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new(GrammarReconciliationState.Failed, "Dictionary preparation was cancelled."); }
        try
        {
            GrammarDictionarySnapshot dictionary;
            IReadOnlyList<VocabularyEntry> frozenVocabulary;
            IReadOnlyList<VocabularyEntry>? previousVocabulary = null;
            GrammarDictionarySnapshot? previousDictionary = null;
            string? previousReadyDictionaryRevision = null;
            GrammarRuntimeStatus? previousRuntimeStatus = null;
            try
            {
                lock (_gate)
                {
                    if (_closed) return new(GrammarReconciliationState.Closed, "Grammar insertion is closed.");
                    if (!_initialized || !OutputInsertionAllowedLocked() || _coordinator is null || !_grammarActivationEnabled)
                        return new(GrammarReconciliationState.Inactive, "Grammar insertion is inactive.");
                    frozenVocabulary = FreezeVocabulary(vocabulary);
                    dictionary = BuildDictionary(_settings, frozenVocabulary);
                    // Publish the candidate while preparation runs so the
                    // existing runtime completion guard can identify it. The
                    // prior dictionary is restored below if preparation fails.
                    previousVocabulary = _vocabulary;
                    previousDictionary = _dictionary;
                    previousReadyDictionaryRevision = _readyDictionaryRevision;
                    previousRuntimeStatus = _runtimeStatus;
                    _vocabulary = frozenVocabulary;
                    _dictionary = dictionary;
                }
            }
            catch (GrammarValidationException error)
            {
                lock (_gate)
                {
                    if (!_closed)
                        _status = Unavailable("The committed vocabulary cannot be used for grammar; the prior dictionary remains active.");
                }
                return new(GrammarReconciliationState.Failed, error.Message);
            }
            void RestorePriorDictionary()
            {
                if (previousVocabulary is null || previousDictionary is null) return;
                lock (_gate)
                {
                    if (_closed) return;
                    _vocabulary = previousVocabulary;
                    _dictionary = previousDictionary;
                    _readyDictionaryRevision = previousReadyDictionaryRevision;
                    _runtimeStatus = previousRuntimeStatus!;
                    _status = StatusBeforeOperationLocked();
                }
            }
            try
            {
                await PreparePublishedDictionaryAsync(dictionary, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                RestorePriorDictionary();
                return new(GrammarReconciliationState.Failed, "Dictionary preparation was cancelled.");
            }
            catch
            {
                RestorePriorDictionary();
                return new(GrammarReconciliationState.Failed, "The active grammar dictionary could not be prepared.");
            }
            lock (_gate)
            {
                if (_closed) return new(GrammarReconciliationState.Closed, "Grammar insertion is closed.");
                if (_readyDictionaryRevision is null || !string.Equals(_readyDictionaryRevision, dictionary.Revision, StringComparison.Ordinal))
                {
                    if (previousVocabulary is not null && previousDictionary is not null)
                    {
                        _vocabulary = previousVocabulary;
                        _dictionary = previousDictionary;
                    }
                    _status = Unavailable("The active grammar dictionary could not be prepared; the prior dictionary remains active.");
                    return new(GrammarReconciliationState.Failed, "The active grammar dictionary could not be prepared.");
                }
                _vocabulary = FreezeVocabulary(vocabulary);
                _dictionary = dictionary;
                _status = StatusBeforeOperationLocked();
            }
            return new(GrammarReconciliationState.Reconciled);
        }
        catch { return new(GrammarReconciliationState.Failed, "The active grammar dictionary could not be prepared."); }
        finally { _publicationGate.Release(); }
    }

    public async Task InitializeAsync(int invocationVirtualKey, CancellationToken cancellationToken = default)
    {
        var key = ValidateKey(invocationVirtualKey);
        await _publicationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                ThrowIfClosed();
                if (_initialized) throw new InvalidOperationException("Grammar insertion is already initialized.");
                _initialized = true;
                if (!OutputInsertionAllowedLocked()) { _status = StatusBeforeOperationLocked(); return; }
            }
            await StartAdapterAsync(key, cancellationToken).ConfigureAwait(false);
            await PreparePublishedDictionaryAsync(Dictionary, cancellationToken).ConfigureAwait(false);
        }
        finally { _publicationGate.Release(); }
    }

    public GrammarCaptureAdmission? BeginCapture(RecorderVadStartSource source, string language)
    {
        if (!Enum.IsDefined(source)) throw new ArgumentOutOfRangeException(nameof(source));
        GrammarCaptureAdmission? admission;
        lock (_gate)
        {
            if (!_closed && (!OutputInsertionAllowedLocked() || _outputPublications != 0 ||
                (_requireSavedOutputMode && source == RecorderVadStartSource.Button)))
            {
                _status = new(GrammarAppDisplay.Off, "This recording is saved for Copy. Use the recording shortcut with automatic insertion enabled to dictate into a text field.");
                return null;
            }
            if (_engineeringTargetAvailable is not null &&
                (!EngineeringTargetStartReadyLocked() || !_engineeringTargetAvailable() || source == RecorderVadStartSource.Button))
            {
                CancelActiveLocked(EngineeringAdmissionDetailLocked());
                _status = Unavailable(EngineeringAdmissionDetailLocked() + " Recording and Copy remain available.");
                return null;
            }
            if (_closed || _coordinator is null) { _status = Unavailable("Automatic insertion helper is unavailable."); return null; }
            if (_active is not null) CancelActiveLocked("A newer recording replaced the pending insertion.");
            var cleanup = _cleanupState.Settings;
            var policy = InsertionPolicySnapshot.CreateForOperation(new CleanupSettings(
                cleanup.Enabled, cleanup.DisabledApps,
                cleanup.PerAppInstructions, cleanup.SmartSpacingEnabled));
            var grammar = new GrammarSnapshot(policy.SnapshotId, _configurationRevision, _dictionary.Revision,
                _settings.Enabled, _settings.Level, _dictionary.Words, language, _settingsValid);
            var ticket = _coordinator.BeginCapture(policy, grammar);
            admission = _active = new GrammarCaptureAdmission(source, ticket, policy, grammar);
            _lastInsertionDiagnostic = null;
            _boundRecording = null;
            _boundAttempt = null;
            _originalFinal = null;
            _operationGeneration++;
            _observation = Task.FromResult(_status);
        }
        return admission;
    }

    public bool BindRecording(GrammarCaptureAdmission admission, Guid recordingId, Guid? attemptId = null)
    {
        ArgumentNullException.ThrowIfNull(admission);
        lock (_gate)
        {
            if (_closed || !ReferenceEquals(_active, admission) || _coordinator is null || recordingId == Guid.Empty ||
                !_coordinator.BindRecording(admission.Ticket, recordingId))
            {
                if (ReferenceEquals(_active, admission)) CancelActiveLocked("The recorder identity could not be bound.");
                _status = Unavailable("Automatic insertion could not bind this recording.");
                return false;
            }
            _boundRecording = recordingId;
            _boundAttempt = attemptId;
            if (attemptId is Guid attempt)
            {
                _lastInsertionDiagnostic = null;
                _delivery = new(recordingId, attempt, admission.Ticket.OperationId, ++_deliveryRevision, DictationDeliveryState.Pending);
            }
            return true;
        }
    }

    public void CancelUnboundCapture(GrammarCaptureAdmission admission)
    {
        ArgumentNullException.ThrowIfNull(admission);
        lock (_gate) if (ReferenceEquals(_active, admission) && _boundRecording is null)
            CancelActiveLocked("Recording did not start.");
    }

    public void CancelActiveCapture(string detail)
    {
        lock (_gate) CancelActiveLocked(detail);
    }

    public Task<GrammarAppStatus> ObserveRecorderSnapshot(RecorderSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_gate)
        {
            if (_closed || _active is null || _coordinator is null || _boundRecording is not Guid recording ||
                snapshot.RecordingId != recording) return _observation;
            if (_boundAttempt is Guid boundAttempt && snapshot.AttemptId != boundAttempt)
            {
                CancelActiveLocked("A different recording attempt cannot reuse the original insertion.");
                return _observation;
            }
            if (_boundAttempt is null && snapshot.AttemptId is Guid firstAttempt)
            {
                _boundAttempt = firstAttempt;
                _lastInsertionDiagnostic = null;
                _delivery = new(recording, firstAttempt, _active.Ticket.OperationId, ++_deliveryRevision, DictationDeliveryState.Pending);
            }
            // Runtime readiness belongs to admission, not final delivery: a captured operation must
            // reach the existing fail-open polisher when Harper becomes unavailable afterward.
            if (_engineeringTargetAvailable is not null && (!EngineeringConfigurationReadyLocked() || !_engineeringTargetAvailable()))
            {
                CancelActiveLocked("The controlled insertion target is no longer available.");
                return _observation;
            }
            if (snapshot.FinalText is not null)
            {
                if (_originalFinal is not null) return _observation;
                _originalFinal = snapshot.FinalText;
                var generation = _operationGeneration;
                _observation = ObserveOfferAsync(_coordinator, _active, recording, snapshot.FinalText, generation);
                _offerSettlement = Task.WhenAll(_offerSettlement, _observation);
                return _observation;
            }
            if (snapshot.CompletionReason == RecorderCompletionReason.NoSpeech)
                CancelActiveLocked("No speech was detected.");
            else if (snapshot.State is SessionState.Starting or SessionState.Recording or
                     SessionState.Transcribing or SessionState.Cancelling) return _observation;
            else if (snapshot.CanRetry) return _observation;
            else
                CancelActiveLocked("Recording ended without a transcript.");
            return _observation;
        }
    }

    public async Task<bool> ReplaceInvocationKeyAsync(int invocationVirtualKey, CancellationToken cancellationToken = default)
    {
        var result = await ReplaceInvocationKeyForReconciliationAsync(invocationVirtualKey, cancellationToken).ConfigureAwait(false);
        // Preserve the historical bool contract for existing callers: false
        // means no replacement was performed or the adapter failed.
        return result.State == GrammarReconciliationState.Reconciled;
    }

    /// <summary>Rebinds an already-active adapter and distinguishes no-op from failure.</summary>
    public async Task<GrammarReconciliationResult> ReplaceInvocationKeyForReconciliationAsync(
        int invocationVirtualKey, CancellationToken cancellationToken = default)
    {
        await _publicationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await ReplaceInvocationKeyCoreAsync(invocationVirtualKey, cancellationToken).ConfigureAwait(false); }
        finally { _publicationGate.Release(); }
    }

    private async Task<GrammarReconciliationResult> ReplaceInvocationKeyCoreAsync(
        int invocationVirtualKey, CancellationToken cancellationToken)
    {
        var key = ValidateKey(invocationVirtualKey);
        GrammarInsertionAdapterEpoch? retired;
        InsertionCoordinator? coordinator;
        Task offerSettlement;
        var retryDegraded = false;
        lock (_gate)
        {
            if (_closed) return new(GrammarReconciliationState.Closed, "Grammar insertion is closed.");
            if (!_initialized || !OutputInsertionAllowedLocked())
                return new(GrammarReconciliationState.Inactive, "Grammar insertion is inactive.");
            if (_adapterRetirementFailure is not null)
                return new(GrammarReconciliationState.Failed, "Prior insertion helper cleanup could not be confirmed.");
            if (_coordinator is null)
            {
                // An active consumer whose replacement failed is degraded, not
                // inactive. Retry the same initialized lifetime, but never
                // start a provider for a flow that has never activated one.
                if (!_hasActivatedConsumer)
                    return new(GrammarReconciliationState.Failed,
                        "Automatic insertion was initialized but no adapter was activated.");
                retired = null; coordinator = null; offerSettlement = _offerSettlement;
                retryDegraded = true;
            }
            else
            {
                if (_invocationKey == key) return new(GrammarReconciliationState.AlreadyBound);
                coordinator = _coordinator; retired = _adapterEpoch; offerSettlement = _offerSettlement;
                _coordinator = null; _adapterEpoch = null; _invocationKey = null;
                CancelActiveLocked("The insertion helper is being replaced.", coordinator);
                coordinator.Close();
            }
        }
        if (retryDegraded)
            return await StartAdapterAsync(key, cancellationToken).ConfigureAwait(false)
                ? new(GrammarReconciliationState.Reconciled)
                : new(GrammarReconciliationState.Failed, "The active recording shortcut could not be rebound.");
        await ObserveAsync(offerSettlement).ConfigureAwait(false);
        if (retired is not null) await RetireAdapterEpochAsync(retired).ConfigureAwait(false);
        return await StartAdapterAsync(key, cancellationToken).ConfigureAwait(false)
            ? new(GrammarReconciliationState.Reconciled)
            : new(GrammarReconciliationState.Failed, "The active recording shortcut could not be rebound.");
    }

    public Task<GrammarRuntimeCleanupReport> BeginShutdown()
    {
        lock (_gate)
        {
            if (_shutdown is not null) return _shutdown;
            _closed = true;
            var coordinator = _coordinator;
            var epoch = _adapterEpoch;
            var offerSettlement = _offerSettlement;
            var adapterWork = _adapterWork;
            var runtimeWork = _runtimeWork;
            CancelActiveLocked("WhisperDesk is closing.", coordinator);
            coordinator?.Close();
            _coordinator = null; _adapterEpoch = null; _invocationKey = null;
            _lastInsertionDiagnostic = null;
            _status = Unavailable("WhisperDesk is closing.");
            return _shutdown = ShutdownCoreAsync(offerSettlement, adapterWork, runtimeWork, epoch, _outputWork);
        }
    }

    public static IReadOnlyList<string> CopyRows(IEnumerable<string> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return Array.AsReadOnly(rows.Select(static row => row ?? throw new GrammarValidationException("Custom words cannot contain null.")).ToArray());
    }

    public static GrammarShutdownAttention? ProjectShutdownAttention(
        GrammarRuntimeCleanupReport cleanup, string? audioPreservation)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        var cleanupMessage = cleanup.State switch
        {
            GrammarRuntimeCleanupState.Complete => null,
            GrammarRuntimeCleanupState.Incomplete =>
                "Some private local grammar runtime resources are still retained. WhisperDesk did not report them as cleaned up.",
            _ => "WhisperDesk could not confirm that private local grammar runtime cleanup completed."
        };
        if (audioPreservation is null && cleanupMessage is null) return null;
        if (audioPreservation is not null)
            return new GrammarShutdownAttention("Local audio preserved", cleanupMessage is null
                ? audioPreservation
                : audioPreservation + Environment.NewLine + Environment.NewLine + cleanupMessage);
        return new GrammarShutdownAttention("Local grammar cleanup needs attention", cleanupMessage!);
    }

    public static GrammarAppStatus MapStatus(GrammarOutcome grammarOutcome, GrammarReason grammarReason,
        InsertionOutcome? insertionOutcome, InsertionResultReason? insertionReason)
    {
        var confirmed = insertionOutcome == InsertionOutcome.ConfirmedByAdapterObservation;
        if (grammarOutcome == GrammarOutcome.Bypassed && grammarReason == GrammarReason.SettingsInvalid)
            return new(GrammarAppDisplay.Unavailable, confirmed
                ? "Saved grammar settings are invalid; the original insertion was confirmed."
                : "Saved grammar settings are invalid; insertion was not confirmed.", confirmed);
        if (grammarOutcome == GrammarOutcome.Bypassed && grammarReason == GrammarReason.Disabled)
            return new(GrammarAppDisplay.Off, confirmed
                ? "Grammar was disabled; the original insertion was confirmed."
                : "Grammar is disabled for automatic insertion.", confirmed);
        if (grammarOutcome == GrammarOutcome.Bypassed)
            return new(GrammarAppDisplay.Excluded, confirmed
                ? "This transcript was excluded from grammar polishing; the original insertion was confirmed."
                : "This transcript was excluded from grammar polishing; insertion was not confirmed.", confirmed);
        if (grammarOutcome == GrammarOutcome.Applied)
            return new(GrammarAppDisplay.Applied, confirmed
                ? "Grammar was applied and insertion was confirmed."
                : "Grammar produced a polished candidate; insertion was not confirmed.", confirmed);
        if (grammarOutcome == GrammarOutcome.Unchanged)
            return new(GrammarAppDisplay.Unchanged, confirmed
                ? "The original text was unchanged and insertion was confirmed."
                : "The original text was unchanged; insertion was not confirmed.", confirmed);
        if (grammarOutcome == GrammarOutcome.FailedOpen && grammarReason == GrammarReason.BudgetExpired)
            return new(GrammarAppDisplay.SkippedTimeLimit, confirmed
                ? "Grammar exceeded its time limit; the original insertion was confirmed."
                : "Grammar exceeded its time limit; the original was preserved and insertion was not confirmed.", confirmed);
        return new GrammarAppStatus(GrammarAppDisplay.Unavailable, confirmed
            ? "Grammar was unavailable; the original insertion was confirmed."
            : insertionReason is null
                ? "Grammar or automatic insertion was unavailable; the original was preserved."
                : $"Automatic insertion was unavailable ({insertionReason}); the original was preserved.", confirmed);
    }

    private Task<bool> StartAdapterAsync(ushort key, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_closed || !OutputInsertionAllowedLocked() || _adapterRetirementFailure is not null) return Task.FromResult(false);
            var work = StartAdapterCoreAsync(key, cancellationToken);
            _adapterWork = work;
            return work;
        }
    }

    private async Task<bool> StartAdapterCoreAsync(ushort key, CancellationToken cancellationToken)
    {
        GrammarInsertionAdapterEpoch? epoch = null;
        try { epoch = await _startAdapter(key, cancellationToken).ConfigureAwait(false); }
        catch (ProductionInsertionCleanupException error)
        {
            lock (_gate)
            {
                _adapterRetirementFailure = error; _failedRetirementEpoch = error.Epoch;
                _status = Unavailable("Insertion startup cleanup could not be confirmed. The saved output choice is retained; another helper will not start.");
            }
        }
        catch (InsertionCleanupException error)
        {
            lock (_gate)
            {
                _adapterRetirementFailure = error;
                _failedRetirementEpoch = new GrammarInsertionAdapterEpoch(error.Adapter, error.Adapter);
                _status = Unavailable("Insertion startup cleanup could not be confirmed. Another helper will not start.");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch { }
        var disposeLateEpoch = false;
        lock (_gate)
        {
            if (_closed || !OutputInsertionAllowedLocked() || _adapterRetirementFailure is not null)
            {
                disposeLateEpoch = epoch is not null;
            }
            else if (epoch is null)
            {
                _status = Unavailable("Automatic insertion helper is unavailable.");
                return false;
            }
            else
            {
                _adapterEpoch = epoch;
                _coordinator = new InsertionCoordinator(epoch.Adapter, _timeProvider, _polisher);
                _invocationKey = key;
                _hasActivatedConsumer = true;
                _status = StatusBeforeOperationLocked();
                return true;
            }
        }
        if (disposeLateEpoch)
        {
            await RetireAdapterEpochAsync(epoch!).ConfigureAwait(false);
        }
        return false;
    }

    private Task PreparePublishedDictionaryAsync(GrammarDictionarySnapshot dictionary, CancellationToken cancellationToken)
    {
        Task work;
        lock (_gate)
        {
            if (_closed || !OutputInsertionAllowedLocked() || !_grammarActivationEnabled ||
                (_engineeringTargetAvailable is not null &&
                 (!_settingsValid || !_settings.Enabled ||
                  _storedValues.GetValueOrDefault(GrammarSettingsCodec.EnabledKey) != "true")))
            {
                _readyDictionaryRevision = null;
                _runtimeStatus = new GrammarRuntimeStatus(GrammarRuntimeAvailability.Unavailable, GrammarReason.RuntimeUnavailable);
                _status = StatusBeforeOperationLocked();
                return Task.CompletedTask;
            }
            _readyDictionaryRevision = null;
            _runtimeStatus = new GrammarRuntimeStatus(GrammarRuntimeAvailability.NotReady, GrammarReason.DictionaryNotReady);
            _status = StatusBeforeOperationLocked();
            work = PrepareCoreAsync(dictionary, cancellationToken);
            _runtimeWork = Task.WhenAll(_runtimeWork, work);
        }
        return work;
    }

    private async Task PrepareCoreAsync(GrammarDictionarySnapshot dictionary, CancellationToken cancellationToken)
    {
        GrammarRuntimeStatus status;
        try
        {
            status = _runtime.VerifyArtifact()
                ? await _runtime.PrepareAsync(dictionary, cancellationToken).ConfigureAwait(false)
                : new GrammarRuntimeStatus(GrammarRuntimeAvailability.Missing, GrammarReason.RuntimeUnavailable);
        }
        catch (OperationCanceledException) { status = new(GrammarRuntimeAvailability.Unavailable, GrammarReason.BudgetExpired); }
        catch { status = new(GrammarRuntimeAvailability.Unavailable, GrammarReason.RuntimeUnavailable); }
        lock (_gate)
        {
            if (_closed || !ReferenceEquals(_dictionary, dictionary)) return;
            _runtimeStatus = status;
            _readyDictionaryRevision = status.Availability == GrammarRuntimeAvailability.Ready ? dictionary.Revision : null;
            _status = StatusBeforeOperationLocked();
        }
    }

    private async Task<GrammarAppStatus> ObserveOfferAsync(InsertionCoordinator coordinator,
        GrammarCaptureAdmission admission, Guid recordingId, string original, long generation)
    {
        GrammarAppStatus status;
        var deliveryState = DictationDeliveryState.Unconfirmed;
        InsertionDiagnosticSnapshot diagnostic;
        try
        {
            var offered = await coordinator.OfferFinalAsync(admission.Ticket, recordingId, original).ConfigureAwait(false);
            diagnostic = offered switch
            {
                InsertionOfferAdmitted admitted => new(admitted.Result.Outcome, admitted.Result.Reason,
                    admitted.Result.AdapterReason, null, admitted.Result.Attempted, false),
                InsertionOfferRejected rejected => new(null, null, null, rejected.Reason, false, false),
                _ => new(null, null, null, null, false, true)
            };
            deliveryState = offered is InsertionOfferAdmitted delivered ? delivered.Result.Outcome switch
            {
                InsertionOutcome.ConfirmedByAdapterObservation => DictationDeliveryState.Confirmed,
                InsertionOutcome.RefusedBeforeDelivery => DictationDeliveryState.Refused,
                _ => DictationDeliveryState.Unconfirmed
            } : DictationDeliveryState.Refused;
            status = offered is InsertionOfferAdmitted accepted
                ? StatusFor(accepted.Result)
                : Unavailable("Automatic insertion refused the final transcript; the original was preserved.");
        }
        catch
        {
            diagnostic = new(null, null, null, null, false, true);
            status = Unavailable("Automatic insertion failed; the original was preserved.");
        }
        lock (_gate)
        {
            if (!_closed && generation == _operationGeneration && ReferenceEquals(_active, admission))
            {
                _status = status;
                _lastInsertionDiagnostic = diagnostic;
                if (_delivery is { } delivery && delivery.RecordingId == recordingId &&
                    delivery.OperationId == admission.Ticket.OperationId && delivery.AttemptId == _boundAttempt)
                    _delivery = delivery with { Revision = ++_deliveryRevision, State = deliveryState };
                _active = null;
                _boundRecording = null;
                _boundAttempt = null;
            }
            return status;
        }
    }

    private GrammarAppStatus StatusFor(InsertionResult result)
    {
        if (result.GrammarOutcome is GrammarOutcome outcome && result.GrammarReason is GrammarReason reason)
            return MapStatus(outcome, reason, result.Outcome, result.Reason);
        return result.Outcome == InsertionOutcome.ConfirmedByAdapterObservation
            ? new(GrammarAppDisplay.Unchanged, "The original text was inserted and confirmed.", true)
            : Unavailable("Automatic insertion was not confirmed; the original remains available here.");
    }

    private GrammarAppStatus StatusBeforeOperationLocked()
    {
        if (_adapterRetirementFailure is not null) return Unavailable("Insertion helper cleanup could not be confirmed. The saved output choice is retained.");
        if (!OutputInsertionAllowedLocked()) return new(GrammarAppDisplay.Off, _outputState.Recognized
            ? "Recordings are saved for Copy. Automatic insertion is off."
            : "The saved output choice is unrecognized and has been preserved. Recordings are saved for Copy.");
        if (!_settingsValid) return Unavailable("Saved grammar settings are invalid. Review and save them again.");
        if (!_settings.Enabled) return new(GrammarAppDisplay.Off, "Grammar is disabled for automatic insertion.");
        if (_adapterEpoch is null) return Unavailable("Automatic insertion helper is unavailable.");
        return _grammarActivationEnabled && _runtimeStatus.Availability == GrammarRuntimeAvailability.Ready &&
               string.Equals(_readyDictionaryRevision, _dictionary.Revision, StringComparison.Ordinal)
            ? new(GrammarAppDisplay.Ready, "Local grammar is ready for automatic insertion.")
            : Unavailable("Local grammar runtime is not activated; automatic insertion preserves the original.");
    }

    private void CancelActiveLocked(string detail, InsertionCoordinator? coordinator = null)
    {
        if (_active is { } pending && _delivery is { State: DictationDeliveryState.Pending } delivery &&
            delivery.OperationId == pending.Ticket.OperationId)
            _delivery = delivery with { Revision = ++_deliveryRevision,
                State = _originalFinal is null ? DictationDeliveryState.Cancelled : DictationDeliveryState.Unconfirmed };
        if (_active is { } active) (coordinator ?? _coordinator)?.Cancel(active.Ticket);
        _active = null; _boundRecording = null; _boundAttempt = null; _operationGeneration++;
        _status = Unavailable(detail);
    }

    private async Task<GrammarRuntimeCleanupReport> ShutdownCoreAsync(
        Task offerSettlement, Task adapterWork, Task runtimeWork, GrammarInsertionAdapterEpoch? epoch, Task outputWork)
    {
        await ObserveAsync(outputWork).ConfigureAwait(false);
        await ObserveAsync(offerSettlement).ConfigureAwait(false);
        await ObserveAsync(adapterWork).ConfigureAwait(false);
        if (epoch is not null)
        {
            try { await RetireAdapterEpochAsync(epoch).ConfigureAwait(false); }
            catch { /* Retain the failed epoch and still settle the grammar runtime below. */ }
        }
        await ObserveAsync(runtimeWork).ConfigureAwait(false);
        await _runtime.DisposeAsync().ConfigureAwait(false);
        var cleanup = _runtime.GetCleanupReport();
        lock (_gate) _cleanupReport = cleanup;
        if (_adapterRetirementFailure is not null)
            throw new InvalidOperationException("Insertion helper cleanup could not be confirmed.", _adapterRetirementFailure);
        return cleanup;
    }

    private static async Task ObserveAsync(Task task) { try { await task.ConfigureAwait(false); } catch { } }

    private async Task RetireAdapterEpochAsync(GrammarInsertionAdapterEpoch epoch)
    {
        try { await epoch.Lifetime.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error)
        {
            lock (_gate) { _adapterRetirementFailure = error; _failedRetirementEpoch = epoch; }
            throw;
        }
    }

    private GrammarDictionarySnapshot BuildDictionary(GrammarSettings settings, IReadOnlyList<VocabularyEntry> vocabulary)
    {
        var profiles = new List<GrammarProfileProjection>();
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        var grouped = new List<List<KeyValuePair<string, string>>>();
        foreach (var row in vocabulary)
        {
            if (!positions.TryGetValue(row.Profile, out var index))
            {
                index = grouped.Count; positions.Add(row.Profile, index); grouped.Add([]);
            }
            grouped[index].Add(new KeyValuePair<string, string>(row.Spoken, row.Replacement));
        }
        profiles.AddRange(grouped.Select(static rows => new GrammarProfileProjection(rows)));
        return GrammarDictionary.Build(settings.CustomWords, profiles, NewRevision());
    }

    private static GrammarSettings Freeze(GrammarSettings settings) =>
        new(settings.Enabled, settings.Level, CopyRows(settings.CustomWords));
    private static IReadOnlyList<VocabularyEntry> FreezeVocabulary(IEnumerable<VocabularyEntry> values) =>
        Array.AsReadOnly(values.OrderBy(static value => value.Id).ToArray());
    private static IReadOnlyDictionary<string, string?> CopyStored(IReadOnlyDictionary<string, string?> values) =>
        new ReadOnlyDictionary<string, string?>(new Dictionary<string, string?>(values, StringComparer.Ordinal));
    private static ushort ValidateKey(int key) => key is > 0 and <= 255 ? checked((ushort)key) : throw new ArgumentOutOfRangeException(nameof(key));
    private static string NewRevision() => Guid.NewGuid().ToString("N");
    private static GrammarAppStatus Unavailable(string detail) => new(GrammarAppDisplay.Unavailable, detail);
    private void ThrowIfClosed() { if (_closed) throw new ObjectDisposedException(nameof(GrammarInsertionAppFlow)); }

    private sealed class ProductionInsertionCleanupException(GrammarInsertionAdapterEpoch epoch, Exception inner)
        : Exception("Insertion startup cleanup could not be confirmed.", inner)
    {
        public GrammarInsertionAdapterEpoch Epoch { get; } = epoch;
    }

    private sealed class ProductionInsertionLifetime(WindowsInsertionAdapter adapter, IDisposable artifact) : IAsyncDisposable
    {
        private Task? _dispose;
        public ValueTask DisposeAsync()
        {
            lock (this) return new ValueTask(_dispose ??= DisposeCoreAsync());
        }
        private async Task DisposeCoreAsync()
        {
            // A failed adapter cleanup must retain its executable identity lease.
            await adapter.DisposeAsync().ConfigureAwait(false);
            artifact.Dispose();
        }
    }

    private sealed class ProductionGrammarRuntime(HarperRuntimeOwner owner, string executablePath, string privateRoot)
        : IGrammarRuntimeComposition
    {
        private HarperArtifactManifest? _verified;
        public bool VerifyArtifact()
        {
            var manifest = new HarperArtifactManifest(executablePath, HarperArtifactManifest.PinnedVersion,
                HarperArtifactManifest.PinnedExecutableSize, HarperArtifactManifest.PinnedExecutableSha256);
            if (!manifest.Verify().IsValid) { _verified = null; return false; }
            _verified = manifest;
            return true;
        }
        public Task<GrammarRuntimeStatus> PrepareAsync(GrammarDictionarySnapshot dictionary, CancellationToken cancellationToken)
        {
            var manifest = _verified ?? throw new GrammarValidationException("Pinned Harper artifact verification is required.");
            return owner.PrepareAsync(new GrammarRuntimeConfiguration(manifest.ToProcessDescriptor(), privateRoot, dictionary), cancellationToken);
        }
        public GrammarRuntimeStatus GetStatus() => owner.GetStatus();
        public GrammarRuntimeCleanupReport GetCleanupReport() => owner.GetCleanupReport();
        public ValueTask DisposeAsync() => owner.DisposeAsync();
    }
}
