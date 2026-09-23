using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace WhisperDesk.Core;

public sealed class LegacyPreferencesImportPlan : IAsyncDisposable, IDisposable
{
    private PreparedImportFileLease? _snapshotLease;
    private int _disposed;
    private int _commitStarted;
    internal LegacyPreferencesImportPlan(string sourceId, string snapshotPath,
        LegacyPreferencesParseResult parsed,
        IReadOnlyDictionary<LegacyPreferenceId, string?> destination,
        IReadOnlyDictionary<string, string?> rawDestination,
        IReadOnlyDictionary<LegacyPreferenceId, string> values,
        IReadOnlyCollection<LegacyPreferenceIssue> issues,
        PreparedImportFileLease snapshotLease,
        Guid ownerNonce,
        PhysicalFile snapshotIdentity,
        PhysicalFile sourceIdentity,
        PhysicalFile destinationIdentity,
        string? destinationVocabularyFingerprint,
        DataTransferCategories categories,
        NativeLicenseImportPreparation? licensePreparation,
        DateOnly localDate,
        string? licenseDestination,
        IReadOnlySet<LegacyPreferenceId> selected,
        int maxFieldBytes,
        long maxSourceBytes,
        string dictionaryRevision,
        Guid operationNonce,
        bool requireHistoryPrivacyAcknowledgement,
        bool sourceRequiresHistoryPrivacyAcknowledgement,
        int selectedVocabularyRows)
    {
        SourceId = sourceId; SnapshotPath = snapshotPath; Parsed = parsed;
        Destination = destination.ToFrozenDictionary();
        RawDestination = rawDestination.ToFrozenDictionary(StringComparer.Ordinal);
        Values = values.ToFrozenDictionary();
        Issues = issues.ToImmutableArray(); OwnerNonce = ownerNonce;
        SnapshotIdentity = snapshotIdentity; DestinationIdentity = destinationIdentity;
        DestinationVocabularyFingerprint = destinationVocabularyFingerprint;
        SourceIdentity = sourceIdentity; Selected = selected.ToFrozenSet();
        MaxFieldBytes = maxFieldBytes; MaxSourceBytes = maxSourceBytes;
        DictionaryRevision = dictionaryRevision; OperationNonce = operationNonce;
        // History-bearing imports always require explicit acknowledgement. The
        // legacy option is retained for source compatibility but cannot disable
        // this safety policy.
        RequireHistoryPrivacyAcknowledgement = true;
        SourceRequiresHistoryPrivacyAcknowledgement = sourceRequiresHistoryPrivacyAcknowledgement;
        Categories = categories; LicensePreparation = licensePreparation; _snapshotLease = snapshotLease;
        LocalDate = localDate; LicenseDestination = licenseDestination;
        SelectedVocabularyRows = selectedVocabularyRows;
    }
    internal string SourceId { get; }
    internal string SnapshotPath { get; }
    internal IReadOnlyDictionary<LegacyPreferenceId, string?> Destination { get; }
    internal IReadOnlyDictionary<string, string?> RawDestination { get; }
    internal IReadOnlyDictionary<LegacyPreferenceId, string> Values { get; }
    internal Guid OwnerNonce { get; }
    internal PhysicalFile SnapshotIdentity { get; }
    internal PhysicalFile SourceIdentity { get; }
    internal PhysicalFile DestinationIdentity { get; }
    internal string? DestinationVocabularyFingerprint { get; }
    internal IReadOnlySet<LegacyPreferenceId> Selected { get; }
    internal int MaxFieldBytes { get; }
    internal long MaxSourceBytes { get; }
    internal string DictionaryRevision { get; }
    internal Guid OperationNonce { get; }
    internal string OperationMarkerKey => $"legacy-import-operation:{OperationNonce:N}";
    internal bool RequireHistoryPrivacyAcknowledgement { get; }
    internal bool SourceRequiresHistoryPrivacyAcknowledgement { get; }
    internal DataTransferCategories Categories { get; }
    internal NativeLicenseImportPreparation? LicensePreparation { get; }
    internal DateOnly LocalDate { get; }
    internal string? LicenseDestination { get; }
    public int SelectedVocabularyRows { get; }
    public LegacyPreferencesParseResult Parsed { get; }
    public IReadOnlyCollection<LegacyPreferenceIssue> Issues { get; }
    /// <summary>Finite non-secret cleanup diagnostic; null means owned snapshot cleanup succeeded.</summary>
    public string? SnapshotCleanupFailure { get; private set; }
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    internal void EnsureLive()
    {
        if (IsDisposed || _snapshotLease is null) throw new ObjectDisposedException(nameof(LegacyPreferencesImportPlan));
        _snapshotLease.EnsureReadProtectedCurrent(SnapshotIdentity);
    }
    internal bool TryBeginCommit() => Interlocked.CompareExchange(ref _commitStarted, 1, 0) == 0;
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            // Keep the read/share-denying handle open through the identity check
            // and deletion attempt. If the filesystem cannot prove deletion is
            // safe, retain the snapshot rather than acting on a replacement.
            if (_snapshotLease is not null && !_snapshotLease.TryDeleteOwned(out var failure))
                SnapshotCleanupFailure = failure;
        }
        catch { SnapshotCleanupFailure = "SnapshotCleanupUnavailable"; }
        finally
        {
            try { _snapshotLease?.Dispose(); }
            catch { SnapshotCleanupFailure ??= "SnapshotCleanupUnavailable"; }
            _snapshotLease = null;
        }
    }
    public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
}

public sealed partial class NativeDataTransfer
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private const long LegacyPreferencesAggregateBytes = 256L * 1024 * 1024;
    private readonly Guid _legacyImportOwnerNonce = Guid.NewGuid();
    public async Task<LegacyPreferencesImportPlan> PrepareLegacyImportAsync(
        string sourceDatabase, LegacyPreferencesImportOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new LegacyPreferencesImportOptions();
        ValidateLegacyPreferencesOptions(options);
        if (options.Selected is null) throw new ArgumentException("Selected preference IDs are required.", nameof(options));
            var selected = new HashSet<LegacyPreferenceId>(options.Selected);
        if (selected.Contains(LegacyPreferenceId.Container)) throw new ArgumentException("Container is not a selectable preference.", nameof(options));
        var source = ValidateSourcePath(sourceDatabase);
        ValidateSourceSize(source, options.MaxSourceBytes);
        var sourceIdentity = PhysicalFileIdentity.ResolveExistingFile(source);
        if ((options.Categories & ~DataTransferCategories.AllUserContent) != 0)
            throw new ArgumentOutOfRangeException(nameof(options.Categories), "Only content categories may accompany a preferences import.");
        await new NativeStore(_paths).InitializeAsync(cancellationToken).ConfigureAwait(false);

        var backupDirectory = Path.Combine(_paths.Root, "Backups");
        Directory.CreateDirectory(backupDirectory);
        var snapshotPath = Path.Combine(backupDirectory, $"legacy-preferences-{Guid.NewGuid():N}.db");
        PreparedImportFileLease? snapshotLease = null;
        var preparationFailureReason = LegacyPreferencesPreparationFailureReason.SnapshotCreation;
        try
        {
            // Acquire the CREATE_NEW, no-delete object guard before SQLite backup
            // opens the snapshot name; there is no post-create ownership gap.
            snapshotLease = PreparedImportFileLease.CreateForBackup(snapshotPath, deleteOnDispose: true,
                beforeReferenceAcquisition: _legacyImportTestHooks?.BeforeSnapshotReferenceAcquisition);
            preparationFailureReason = LegacyPreferencesPreparationFailureReason.SnapshotBackup;
            if (_legacyImportTestHooks?.AfterSnapshotCreatedAsync is { } afterSnapshotCreated)
                await afterSnapshotCreated().ConfigureAwait(false);
            await BackupSqliteAsync(source, snapshotPath, options.MaxSourceBytes, "legacy-preferences-snapshot", null, cancellationToken, snapshotLease).ConfigureAwait(false);
            preparationFailureReason = LegacyPreferencesPreparationFailureReason.SnapshotProtection;
            if (_legacyImportTestHooks?.BeforeSnapshotProtectionAsync is { } beforeSnapshotProtection)
                await beforeSnapshotProtection().ConfigureAwait(false);
            // The backup writer is now closed. Establish the generic-read,
            // FILE_SHARE_READ lifetime before any preview parse/projection.
            snapshotLease.EstablishReadProtection();
            preparationFailureReason = LegacyPreferencesPreparationFailureReason.SnapshotInspection;
            var sourceId = ComputeSourceId(source);
            LegacyPreferencesParseResult parsed;
            string? rawLicense = null;
            var selectedVocabularyRows = 0;
            if (_legacyImportTestHooks?.BeforeSnapshotSqliteOpenAsync is { } beforeSnapshotOpen)
                await beforeSnapshotOpen().ConfigureAwait(false);
            await using (var connection = await OpenReadOnlyAsync(snapshotPath, cancellationToken).ConfigureAwait(false))
            {
                await ValidateLegacyAsync(connection, cancellationToken).ConfigureAwait(false);
                var aggregateBytes = _legacyImportTestHooks?.AggregateBytesOverride ?? Math.Min(options.MaxSourceBytes, LegacyPreferencesAggregateBytes);
                var contentOptions = new LegacyImportOptions
                {
                    Categories = options.Categories,
                    MaxRowsPerCategory = 100_000,
                    MaxSourceBytes = options.MaxSourceBytes,
                    MaxFieldBytes = options.MaxFieldBytes,
                    MaxPayloadBytes = aggregateBytes
                };
                await ValidateBoundsAsync(connection, contentOptions, cancellationToken).ConfigureAwait(false);
                var inputBudget = new InputBudget(options.MaxFieldBytes, aggregateBytes);
                await ValidateSelectedFieldLengthsAsync(connection, options.Categories, inputBudget, cancellationToken).ConfigureAwait(false);
                var readAppConfig = selected.Any(IsAppConfigPreference);
                var selectedSettingKeys = new List<(string Key, int MaxBytes)>();
                if (readAppConfig) selectedSettingKeys.Add(("app_config", Math.Min(MaximumAppConfigBytes, options.MaxFieldBytes)));
                if (selected.Contains(LegacyPreferenceId.SavedLicense)) selectedSettingKeys.Add(("_license_key", Math.Min(LegacyPreferencesParser.MaximumLicenseBytes, options.MaxFieldBytes)));
                await ValidateSelectedSettingShapesAsync(connection, selectedSettingKeys, inputBudget, cancellationToken).ConfigureAwait(false);
                var rawAppConfig = readAppConfig ? await ReadBoundedSettingAsync(connection, "app_config", Math.Min(MaximumAppConfigBytes, options.MaxFieldBytes), inputBudget, cancellationToken, reserveLength: false).ConfigureAwait(false) : null;
                parsed = readAppConfig ? LegacyPreferencesParser.ParseAppConfig(rawAppConfig) : LegacyPreferencesParser.UninspectedAppConfig();
                if (selected.Contains(LegacyPreferenceId.SavedLicense))
                    rawLicense = await ReadBoundedSettingAsync(connection, "_license_key", Math.Min(LegacyPreferencesParser.MaximumLicenseBytes, options.MaxFieldBytes), inputBudget, cancellationToken, reserveLength: false).ConfigureAwait(false);
                if (options.Categories.HasFlag(DataTransferCategories.Vocabulary))
                    selectedVocabularyRows = await ScalarIntAsync(connection, "SELECT count(*) FROM vocabulary", cancellationToken).ConfigureAwait(false);
            }

            var values = new Dictionary<LegacyPreferenceId, string>();
            // Keep the parser's complete diagnostic surface public, but only carry
            // selected item diagnostics into this commit plan. Unselected absent
            // fields must not make an otherwise valid selection look unsuccessful.
            var issues = new List<LegacyPreferenceIssue>(parsed.Issues.Where(issue =>
                issue.Id == LegacyPreferenceId.Container || selected.Contains(issue.Id)));
            NativeLicenseImportPreparation? licensePreparation = null;
            foreach (var id in selected)
            {
                if (id == LegacyPreferenceId.SavedLicense)
                {
                    var license = LegacyPreferencesParser.ParseLicense(rawLicense);
                    if (license.Issue is not null) issues.Add(license.Issue);
                    else if (options.LicenseStore is null)
                        issues.Add(new(id, LegacyPreferenceStatus.Unavailable, "The native license service is unavailable for this import."));
                    else
                    {
                        var preparedLicense = await options.LicenseStore.PrepareImportAsync(
                            license.Code, options.LocalDate ?? DateOnly.FromDateTime(DateTime.Now), cancellationToken).ConfigureAwait(false);
                        if (preparedLicense.Status == NativeLicenseStoreStatus.Verified && preparedLicense.Preparation is not null)
                            licensePreparation = preparedLicense.Preparation;
                        else
                            issues.Add(new(id, LegacyPreferenceStatus.Unavailable, "The saved legacy license is not valid for this device and date."));
                    }
                    continue;
                }
                if (parsed.Values.TryGetValue(id, out var value)) values[id] = value;
                else if (!issues.Any(issue => issue.Id == id)) issues.Add(new(id, LegacyPreferenceStatus.Missing, "The legacy preference is absent."));
            }
            if (values.TryGetValue(LegacyPreferenceId.GrammarCustomWords, out var customWords))
            {
                try
                {
                    using var wordsDocument = JsonDocument.Parse(customWords);
                    var words = wordsDocument.RootElement.EnumerateArray().Select(static item => item.GetString()!).ToArray();
                    _ = GrammarDictionary.Build(words, Array.Empty<GrammarProfileProjection>(), options.DictionaryRevision);
                }
                catch (Exception exception) when (exception is JsonException or GrammarValidationException)
                {
                    values.Remove(LegacyPreferenceId.GrammarCustomWords);
                    issues.Add(new(LegacyPreferenceId.GrammarCustomWords, LegacyPreferenceStatus.Invalid, "The resulting native grammar dictionary exceeds its safe bounds."));
                }
            }

            var capturedIds = selected.Where(IsAppConfigPreference).ToHashSet();
            if (options.Categories.HasFlag(DataTransferCategories.Vocabulary))
                capturedIds.Add(LegacyPreferenceId.ActiveVocabularyProfile);
            var targetKeys = capturedIds.SelectMany(TargetKeys).Distinct(StringComparer.Ordinal).ToArray();
            if (capturedIds.Any(IsCleanupPreference))
                targetKeys = targetKeys.Concat(CleanupSettingsCodec.Keys).Distinct(StringComparer.Ordinal).ToArray();
            if (selected.Contains(LegacyPreferenceId.SavedLicense))
                targetKeys = targetKeys.Append(NativeLicenseStore.SettingKey).ToArray();
            var native = new NativeStore(_paths);
            var rawDestination = await native.GetSettingsAsync(targetKeys, cancellationToken).ConfigureAwait(false);
            var destination = new Dictionary<LegacyPreferenceId, string?>();
            foreach (var id in capturedIds) destination[id] = CanonicalDestination(id, rawDestination);
            var licenseDestination = selected.Contains(LegacyPreferenceId.SavedLicense)
                ? rawDestination.GetValueOrDefault(NativeLicenseStore.SettingKey) : null;
            string? destinationVocabularyFingerprint = null;
            if (options.Categories.HasFlag(DataTransferCategories.Vocabulary))
            {
                await using var vocabularyConnection = await OpenNativeReadOnlyAsync(cancellationToken).ConfigureAwait(false);
                destinationVocabularyFingerprint = await ComputeVocabularyFingerprintAsync(vocabularyConnection, null, cancellationToken).ConfigureAwait(false);
            }
            var snapshotIdentity = snapshotLease.Identity;
            var destinationIdentity = PhysicalFileIdentity.ResolveExistingFile(_paths.Database);
            if (sourceIdentity.NumberOfLinks != 1 || snapshotIdentity.NumberOfLinks != 1 || destinationIdentity.NumberOfLinks != 1)
                throw new InvalidOperationException("Legacy import requires single-link source, snapshot, and destination files.");
            return new LegacyPreferencesImportPlan(sourceId, snapshotPath, parsed, destination, rawDestination,
                new Dictionary<LegacyPreferenceId, string>(values), issues, snapshotLease, _legacyImportOwnerNonce,
                snapshotIdentity, sourceIdentity, destinationIdentity, destinationVocabularyFingerprint, options.Categories, licensePreparation,
                options.LocalDate ?? DateOnly.FromDateTime(DateTime.Now),
                licenseDestination,
                new HashSet<LegacyPreferenceId>(selected), options.MaxFieldBytes, options.MaxSourceBytes,
                options.DictionaryRevision, Guid.NewGuid(), options.RequireHistoryPrivacyAcknowledgement,
                parsed.RequiresHistoryPrivacyAcknowledgement, selectedVocabularyRows);
        }
        catch (Exception exception)
        {
            if (snapshotLease is null) throw;
            var removed = false;
            string? cleanupFailure = null;
            try { removed = snapshotLease.TryDeleteOwned(out cleanupFailure); }
            catch { cleanupFailure = "SnapshotCleanupUnavailable"; }
            try { snapshotLease.Dispose(); } catch { }
            snapshotLease = null;
            if (!removed)
                throw new LegacyPreferencesPreparationException(preparationFailureReason,
                    PreparedImportFileLease.CleanupStatusFor(cleanupFailure ?? "SnapshotCleanupUnavailable"),
                    exception is OperationCanceledException);
            throw;
        }
    }

    public async Task<LegacyPreferenceImportResult> CommitPreparedLegacyImportAsync(
        LegacyPreferencesImportPlan plan, LegacyPreferencesImportDecisions decisions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan); ArgumentNullException.ThrowIfNull(decisions);
        plan.EnsureLive();
        if (plan.OwnerNonce != _legacyImportOwnerNonce)
            return NotCommitted(new LegacyPreferenceIssue(LegacyPreferenceId.Container, LegacyPreferenceStatus.Invalid, "The prepared import belongs to another transfer owner."));
        if (!PhysicalFileIdentity.RefersToSameFile(plan.DestinationIdentity, _paths.Database))
            return NotCommitted(new LegacyPreferenceIssue(LegacyPreferenceId.Container, LegacyPreferenceStatus.PendingEditConflict, "The native destination identity changed after preview."));
        var issues = new List<LegacyPreferenceIssue>(plan.Issues);
        var unpreparedDecisions = decisions.Decisions.Keys.Where(id => !plan.Selected.Contains(id)).ToArray();
        if (unpreparedDecisions.Length != 0)
            return NotCommitted(new LegacyPreferenceIssue(LegacyPreferenceId.Container, LegacyPreferenceStatus.Invalid, "A commit decision was not part of the prepared selection."));
        var selected = decisions.Decisions.Values
            .Where(static decision => decision.Import && decision.Id != LegacyPreferenceId.SavedLicense)
            .Select(static decision => decision.Id)
            .Distinct()
            .ToArray();
        var importable = new Dictionary<LegacyPreferenceId, string>();
        foreach (var id in selected)
        {
            string value;
            if (plan.Values.TryGetValue(id, out var preparedValue)) value = preparedValue;
            else if (id == LegacyPreferenceId.RecordingShortcut && decisions.SelectedShortcutSource is not null)
            {
                var candidate = plan.Parsed.ShortcutCandidates.FirstOrDefault(item =>
                    item.Status == LegacyPreferenceStatus.Ready && string.Equals(item.SourceText, decisions.SelectedShortcutSource, StringComparison.Ordinal));
                if (candidate is null || candidate.Chord is null) continue;
                value = candidate.Chord.Display;
            }
            else continue;
            if (id == LegacyPreferenceId.GrammarEnabled && value == "true" && plan.Destination.GetValueOrDefault(id) != "true")
            { issues.Add(new(id, LegacyPreferenceStatus.RequiresNativeEnable, "Native grammar is disabled; enable it from native controls.")); continue; }
            var proposedSettings = WriteSettings(id, value, decisions.Decisions.GetValueOrDefault(id), plan.Destination.GetValueOrDefault(id)).ToArray();
            var proposed = id == LegacyPreferenceId.RecordingShortcut
                ? CanonicalShortcutDestination(proposedSettings.ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.Ordinal))
                : value;
            if (plan.Destination.TryGetValue(id, out var current) && current is not null && !string.Equals(current, proposed, StringComparison.Ordinal) && !decisions.ConfirmsConflict(id))
            { issues.Add(new(id, LegacyPreferenceStatus.DestinationConflict, "The native preference differs and was not confirmed for replacement.")); continue; }
            importable[id] = value;
        }
        var selectedLicense = decisions.ShouldImport(LegacyPreferenceId.SavedLicense);
        var explicitShortcut = decisions.SelectedShortcutSource is not null &&
            decisions.ShouldImport(LegacyPreferenceId.RecordingShortcut) &&
            plan.Parsed.ShortcutCandidates.Any(candidate => candidate.Status == LegacyPreferenceStatus.Ready &&
                string.Equals(candidate.SourceText, decisions.SelectedShortcutSource, StringComparison.Ordinal));
        if (explicitShortcut)
            issues.RemoveAll(issue => issue.Id == LegacyPreferenceId.RecordingShortcut && issue.ItemCount is > 1);
        if (decisions.ShouldImport(LegacyPreferenceId.RecordingShortcut) && !explicitShortcut &&
            !plan.Values.ContainsKey(LegacyPreferenceId.RecordingShortcut))
            issues.Add(new(LegacyPreferenceId.RecordingShortcut, LegacyPreferenceStatus.Invalid, "An explicit valid shortcut choice is required."));
        if (selectedLicense && plan.LicensePreparation is null)
            issues.Add(new(LegacyPreferenceId.SavedLicense, LegacyPreferenceStatus.Unavailable, "The saved legacy license is not prepared for this device and date."));
        if (plan.Destination.GetValueOrDefault(LegacyPreferenceId.GrammarEnabled) == "true")
            issues.RemoveAll(issue => issue.Id == LegacyPreferenceId.GrammarEnabled && issue.Status == LegacyPreferenceStatus.RequiresNativeEnable);
        var requestedContent = decisions.FinalContentCategories;
        if (requestedContent is { } explicitContent &&
            ((explicitContent & ~DataTransferCategories.AllUserContent) != 0 ||
             (explicitContent & ~(plan.Categories & DataTransferCategories.AllUserContent)) != 0))
        {
            return new([], [new(LegacyPreferenceId.Container, LegacyPreferenceStatus.Invalid,
                "The final content selection is not a subset of the prepared categories.")], false,
                LegacyPreferencesCommitStatus.NotCommitted);
        }
        var selectedContent = requestedContent ?? (plan.Categories & DataTransferCategories.AllUserContent);
        if (selectedContent.HasFlag(DataTransferCategories.History) &&
            plan.RequireHistoryPrivacyAcknowledgement && !decisions.HistoryPrivacyAcknowledged)
            issues.Add(new(LegacyPreferenceId.Container, LegacyPreferenceStatus.NotSelected, "History import requires an explicit privacy acknowledgement."));
        var blocking = issues.Any(issue =>
            ((issue.Id == LegacyPreferenceId.Container) || selected.Contains(issue.Id) || (selectedLicense && issue.Id == LegacyPreferenceId.SavedLicense)) &&
            !(explicitShortcut && issue.Id == LegacyPreferenceId.RecordingShortcut && issue.ItemCount is > 1));
        if (blocking || (importable.Count == 0 && !selectedLicense && selectedContent == DataTransferCategories.None))
            return new(Array.Empty<LegacyPreferenceId>(), issues, false, LegacyPreferencesCommitStatus.NotCommitted);
        // Only consume the one-shot capability once all caller decisions and
        // acknowledgement gates have passed; a review rejection may be retried
        // with an explicit corrected decision, while transaction attempts remain
        // permanently non-replayable.
        if (!plan.TryBeginCommit())
            return NotCommitted(new LegacyPreferenceIssue(LegacyPreferenceId.Container, LegacyPreferenceStatus.AlreadyImported, "The prepared import has already been committed or attempted."));

        // The license callback owns the complete transaction lifecycle. This
        // keeps the accepted NativeLicenseStore gate held through every read,
        // write, map, marker, commit, rollback, and bounded readback.
        if (selectedLicense)
        {
            Task<LegacyPreferenceImportResult>? transactionTask = null;
            var licenseResult = await plan.LicensePreparation!.Owner.CommitPreparedImportAsync(
                plan.LicensePreparation,
                DateOnly.FromDateTime(DateTime.Now),
                (envelope, ct) => transactionTask = ExecuteLegacyTransactionAsync(plan, decisions, selected, importable, selectedContent, issues, envelope, ct),
                cancellationToken).ConfigureAwait(false);
            if (transactionTask is not null) return await transactionTask.ConfigureAwait(false);
            return NotCommitted(new LegacyPreferenceIssue(LegacyPreferenceId.SavedLicense,
                licenseResult.Status == NativeLicenseStoreStatus.Stored ? LegacyPreferenceStatus.Unavailable : LegacyPreferenceStatus.Unavailable,
                "The prepared license was rejected before the mixed transaction could run."));
        }
        return await ExecuteLegacyTransactionAsync(plan, decisions, selected, importable, selectedContent, issues, null, cancellationToken).ConfigureAwait(false);


    }

    /// <summary>
    /// Resolves one completed commit attempt by reading only its durable
    /// marker. The receipt is owner-bound and cannot replay or begin a commit.
    /// </summary>
    public async Task<LegacyImportOutcomeResolution> ResolveLegacyImportOutcomeAsync(
        LegacyImportOutcomeReceipt? receipt, CancellationToken cancellationToken = default)
    {
        if (receipt is null || !receipt.BelongsTo(_legacyImportOwnerNonce))
            return new(LegacyImportOutcomeResolutionStatus.OutcomeUncertain, [], DataTransferCategories.None);
        try
        {
            if (!PhysicalFileIdentity.RefersToSameFile(receipt.DestinationIdentity, _paths.Database))
                return new(LegacyImportOutcomeResolutionStatus.OutcomeUncertain,
                    receipt.AffectedPreferences.ToArray(), receipt.ContentCategories);
            var marker = await ReadOperationMarkerAsync(receipt.OperationMarkerKey, receipt.DestinationIdentity).ConfigureAwait(false);
            if (marker == LegacyOperationMarkerObservation.Found)
                return new(LegacyImportOutcomeResolutionStatus.Committed,
                    receipt.AffectedPreferences.ToArray(), receipt.ContentCategories);
            if (marker == LegacyOperationMarkerObservation.Absent && receipt.RollbackSettled)
                return new(LegacyImportOutcomeResolutionStatus.NotCommitted,
                    receipt.AffectedPreferences.ToArray(), receipt.ContentCategories);
        }
        catch { }
        return new(LegacyImportOutcomeResolutionStatus.OutcomeUncertain,
            receipt.AffectedPreferences.ToArray(), receipt.ContentCategories);
    }

    private async Task<LegacyPreferenceImportResult> ExecuteLegacyTransactionAsync(
        LegacyPreferencesImportPlan plan,
        LegacyPreferencesImportDecisions decisions,
        IReadOnlyCollection<LegacyPreferenceId> selected,
        IReadOnlyDictionary<LegacyPreferenceId, string> importable,
        DataTransferCategories selectedContent,
        List<LegacyPreferenceIssue> issues,
        string? protectedEnvelope,
        CancellationToken cancellationToken)
    {
        await new NativeStore(_paths).InitializeAsync(cancellationToken).ConfigureAwait(false);
        var backupDirectory = Path.Combine(_paths.Root, "Backups");
        Directory.CreateDirectory(backupDirectory);
        var nativeBackup = NewBackupPath(backupDirectory, "native-preferences");
        await BackupSqliteAsync(_paths.Database, nativeBackup, DefaultMaxSourceBytes, "native-preferences-backup", null, cancellationToken).ConfigureAwait(false);
        var contentReport = new LegacyImportReport();
        var transactionCommitted = false;
        var commitAttempted = false;
        var rollbackSettled = false;
        var imported = new List<LegacyPreferenceId>();
        PreparedImportFileLease? destinationLease = null;
        SqliteConnection? destination = null;
        SqliteTransaction? transaction = null;
        SqliteConnection? snapshot = null;
        try
        {
            if (_legacyImportTestHooks?.BeforeDestinationOpenAsync is { } beforeOpen)
                await beforeOpen().ConfigureAwait(false);
            destinationLease = PreparedImportFileLease.Open(_paths.Database, deleteOnDispose: false, denyParentDelete: true);
            if (!destinationLease.IsCurrent() || !PhysicalFileIdentity.HasSameIdentity(plan.DestinationIdentity, destinationLease.Stream.SafeFileHandle))
            {
                issues.Add(new(LegacyPreferenceId.Container, LegacyPreferenceStatus.PendingEditConflict, "The native destination identity changed after preview."));
                return new(Array.Empty<LegacyPreferenceId>(), issues, false, LegacyPreferencesCommitStatus.NotCommitted) { NativeBackupFileName = Path.GetFileName(nativeBackup) };
            }
            if (_legacyImportTestHooks?.BeforeDestinationSqliteOpenAsync is { } beforeDestinationSqliteOpen)
                await beforeDestinationSqliteOpen().ConfigureAwait(false);
            destination = await OpenNativeAsync(cancellationToken).ConfigureAwait(false);
            if (_legacyImportTestHooks?.BeforeTransactionBeginAsync is { } beforeTransactionBegin)
                await beforeTransactionBegin().ConfigureAwait(false);
            transaction = (SqliteTransaction)await destination.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (_legacyImportTestHooks?.BeforeCommitSnapshotSqliteOpenAsync is { } beforeCommitSnapshotOpen)
                await beforeCommitSnapshotOpen().ConfigureAwait(false);
            snapshot = await OpenReadOnlyAsync(plan.SnapshotPath, cancellationToken).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            if (plan.DestinationVocabularyFingerprint is not null)
            {
                var currentVocabularyFingerprint = await ComputeVocabularyFingerprintAsync(destination, transaction, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(currentVocabularyFingerprint, plan.DestinationVocabularyFingerprint, StringComparison.Ordinal))
                {
                    await RollbackLegacyTransactionAsync(transaction).ConfigureAwait(false); rollbackSettled = true;
                    issues.Add(new(LegacyPreferenceId.ActiveVocabularyProfile, LegacyPreferenceStatus.PendingEditConflict, "The native vocabulary changed after preview; review again."));
                    return new(Array.Empty<LegacyPreferenceId>(), issues, false, LegacyPreferencesCommitStatus.NotCommitted) { NativeBackupFileName = Path.GetFileName(nativeBackup) };
                }
            }
            var coupledIds = importable.Keys.ToHashSet();
            if (selectedContent.HasFlag(DataTransferCategories.Vocabulary)) coupledIds.Add(LegacyPreferenceId.ActiveVocabularyProfile);
            foreach (var id in coupledIds)
            {
                var current = await ReadDestinationValueAsync(destination, transaction, id, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(current, plan.Destination.GetValueOrDefault(id), StringComparison.Ordinal))
                {
                    await RollbackLegacyTransactionAsync(transaction).ConfigureAwait(false); rollbackSettled = true;
                    issues.Add(new(id, LegacyPreferenceStatus.PendingEditConflict, "The native preference changed after preview; review again."));
                    return new(Array.Empty<LegacyPreferenceId>(), issues, false, LegacyPreferencesCommitStatus.NotCommitted) { NativeBackupFileName = Path.GetFileName(nativeBackup) };
                }
            }
            if (importable.Keys.Any(id => id is LegacyPreferenceId.VadEnabled or LegacyPreferenceId.VadTrailingSilence))
            {
                foreach (var key in RecorderVadSettings.Keys)
                {
                    var current = await ReadSettingInTransactionAsync(destination, transaction, key, cancellationToken).ConfigureAwait(false);
                    if (!string.Equals(current, plan.RawDestination.GetValueOrDefault(key), StringComparison.Ordinal))
                    {
                        await RollbackLegacyTransactionAsync(transaction).ConfigureAwait(false); rollbackSettled = true;
                        issues.Add(new(LegacyPreferenceId.VadEnabled, LegacyPreferenceStatus.PendingEditConflict, "The native VAD bundle changed after preview; review again."));
                        return new(Array.Empty<LegacyPreferenceId>(), issues, false, LegacyPreferencesCommitStatus.NotCommitted) { NativeBackupFileName = Path.GetFileName(nativeBackup) };
                    }
                }
            }
            if (importable.Keys.Any(IsCleanupPreference))
            {
                foreach (var key in CleanupSettingsCodec.Keys)
                {
                    var current = await ReadSettingInTransactionAsync(destination, transaction, key, cancellationToken).ConfigureAwait(false);
                    if (!string.Equals(current, plan.RawDestination.GetValueOrDefault(key), StringComparison.Ordinal))
                    {
                        await RollbackLegacyTransactionAsync(transaction).ConfigureAwait(false); rollbackSettled = true;
                        issues.Add(new(importable.Keys.First(IsCleanupPreference), LegacyPreferenceStatus.PendingEditConflict,
                            "The native cleanup bundle changed after preview; review again."));
                        return new(Array.Empty<LegacyPreferenceId>(), issues, false, LegacyPreferencesCommitStatus.NotCommitted) { NativeBackupFileName = Path.GetFileName(nativeBackup) };
                    }
                }
            }
            if (protectedEnvelope is not null)
            {
                var currentLicense = await ReadSettingInTransactionAsync(destination, transaction, NativeLicenseStore.SettingKey, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(currentLicense, plan.LicenseDestination, StringComparison.Ordinal))
                {
                    await RollbackLegacyTransactionAsync(transaction).ConfigureAwait(false); rollbackSettled = true;
                    issues.Add(new(LegacyPreferenceId.SavedLicense, LegacyPreferenceStatus.DestinationConflict, "The native license changed after preview; review again."));
                    return new(Array.Empty<LegacyPreferenceId>(), issues, false, LegacyPreferencesCommitStatus.NotCommitted) { NativeBackupFileName = Path.GetFileName(nativeBackup) };
                }
            }
            foreach (var id in importable.Keys)
                if (await MappingExistsAsync(destination, transaction, plan.SourceId, "settings", LegacyId(id), cancellationToken).ConfigureAwait(false))
                {
                    await RollbackLegacyTransactionAsync(transaction).ConfigureAwait(false); rollbackSettled = true;
                    issues.Add(new(id, LegacyPreferenceStatus.AlreadyImported, "This legacy preference was already imported."));
                    return new(Array.Empty<LegacyPreferenceId>(), issues, false, LegacyPreferencesCommitStatus.NotCommitted) { NativeBackupFileName = Path.GetFileName(nativeBackup) };
                }
            if (protectedEnvelope is not null && await MappingExistsAsync(destination, transaction, plan.SourceId, "settings", "_license_key", cancellationToken).ConfigureAwait(false))
            {
                await RollbackLegacyTransactionAsync(transaction).ConfigureAwait(false); rollbackSettled = true;
                issues.Add(new(LegacyPreferenceId.SavedLicense, LegacyPreferenceStatus.AlreadyImported, "This saved legacy license was already imported."));
                return new(Array.Empty<LegacyPreferenceId>(), issues, false, LegacyPreferencesCommitStatus.NotCommitted) { NativeBackupFileName = Path.GetFileName(nativeBackup) };
            }
            await UpsertSourceAsync(destination, transaction, plan.SourceId, now, cancellationToken).ConfigureAwait(false);
            var contentOptions = new LegacyImportOptions { Categories = selectedContent, MaxPayloadBytes = 256 * 1024 * 1024 };
            var processed = 0;
            if (selectedContent.HasFlag(DataTransferCategories.History)) processed = await ImportHistoryAsync(snapshot, destination, transaction, plan.SourceId, now, contentOptions, contentReport, processed, cancellationToken).ConfigureAwait(false);
            if (selectedContent.HasFlag(DataTransferCategories.Vocabulary)) processed = await ImportVocabularyAsync(snapshot, destination, transaction, plan.SourceId, now, contentOptions, contentReport, processed, cancellationToken).ConfigureAwait(false);
            if (selectedContent.HasFlag(DataTransferCategories.Snippets)) await ImportSnippetsAsync(snapshot, destination, transaction, plan.SourceId, now, contentOptions, contentReport, processed, cancellationToken).ConfigureAwait(false);
            foreach (var pair in importable)
            {
                foreach (var setting in WriteSettings(pair.Key, pair.Value, decisions.Decisions.GetValueOrDefault(pair.Key), plan.Destination.GetValueOrDefault(pair.Key)))
                    await ExecuteAsync(destination, transaction, "INSERT INTO settings(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value", cancellationToken, ("$key", setting.Key), ("$value", setting.Value)).ConfigureAwait(false);
                await InsertMappingAsync(destination, transaction, plan.SourceId, "settings", LegacyId(pair.Key), NativeId(pair.Key), now, cancellationToken).ConfigureAwait(false);
                imported.Add(pair.Key);
            }
            if (protectedEnvelope is not null)
            {
                await ExecuteAsync(destination, transaction, "INSERT INTO settings(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value", cancellationToken, ("$key", NativeLicenseStore.SettingKey), ("$value", protectedEnvelope)).ConfigureAwait(false);
                await InsertMappingAsync(destination, transaction, plan.SourceId, "settings", "_license_key", NativeLicenseStore.SettingKey, now, cancellationToken).ConfigureAwait(false);
                imported.Add(LegacyPreferenceId.SavedLicense);
            }
            if (importable.Keys.Any(id => id is LegacyPreferenceId.GrammarLevel or LegacyPreferenceId.GrammarCustomWords or LegacyPreferenceId.GrammarEnabled) || selectedContent.HasFlag(DataTransferCategories.Vocabulary))
                await ValidateFinalGrammarAsync(destination, transaction, plan.DictionaryRevision, cancellationToken).ConfigureAwait(false);
            if (importable.Keys.Any(id => id is LegacyPreferenceId.VadEnabled or LegacyPreferenceId.VadTrailingSilence))
                await ValidateFinalVadAsync(destination, transaction, importable, cancellationToken).ConfigureAwait(false);
            if (importable.Keys.Any(IsCleanupPreference))
                await ValidateFinalCleanupAsync(destination, transaction, cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(destination, transaction, "INSERT INTO metadata(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value", cancellationToken, ("$key", plan.OperationMarkerKey), ("$value", "prepared-commit-complete")).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (_legacyImportTestHooks?.BeforePrecommitAsync is { } beforePrecommit)
                await beforePrecommit().ConfigureAwait(false);
            commitAttempted = true;
            await CommitLegacyTransactionAsync(transaction).ConfigureAwait(false);
            transactionCommitted = true;
            var outcome = cancellationToken.IsCancellationRequested ? LegacyPreferencesCommitStatus.CommittedRefreshUnavailable : LegacyPreferencesCommitStatus.Committed;
            return new(imported, issues, true, outcome)
            {
                ImportedHistory = contentReport.ImportedHistory,
                ImportedVocabulary = contentReport.ImportedVocabulary,
                ImportedSnippets = contentReport.ImportedSnippets,
                NativeBackupFileName = Path.GetFileName(nativeBackup),
                OutcomeReceipt = LegacyImportOutcomeReceipt.Create(
                    _legacyImportOwnerNonce, plan.DestinationIdentity, plan.OperationMarkerKey,
                    imported.ToHashSet(), selectedContent, rollbackSettled: false)
            };
        }
        catch (OperationCanceledException) when (!transactionCommitted)
        {
            if (transaction is not null)
            {
                try { await RollbackLegacyTransactionAsync(transaction).ConfigureAwait(false); rollbackSettled = true; }
                catch { rollbackSettled = _legacyImportTestHooks?.CommitFailureSettlesRollback == true; }
            }
            else rollbackSettled = true;
            issues.Add(new(LegacyPreferenceId.Container, LegacyPreferenceStatus.Unavailable, "The import was cancelled after the native backup was created; no commit was established."));
            return new(Array.Empty<LegacyPreferenceId>(), issues, false, rollbackSettled ? LegacyPreferencesCommitStatus.NotCommitted : LegacyPreferencesCommitStatus.OutcomeUncertain) { NativeBackupFileName = Path.GetFileName(nativeBackup) };
        }
        catch
        {
            if (!commitAttempted)
            {
                if (!transactionCommitted && transaction is not null) try { await RollbackLegacyTransactionAsync(transaction).ConfigureAwait(false); rollbackSettled = true; }
                catch { rollbackSettled = _legacyImportTestHooks?.CommitFailureSettlesRollback == true; }
                else if (transaction is null) rollbackSettled = true;
                issues.Add(new(LegacyPreferenceId.Container, LegacyPreferenceStatus.Unavailable, "The import stopped after the native backup was created; no commit was established."));
                return new(Array.Empty<LegacyPreferenceId>(), issues, false, rollbackSettled ? LegacyPreferencesCommitStatus.NotCommitted : LegacyPreferencesCommitStatus.OutcomeUncertain) { NativeBackupFileName = Path.GetFileName(nativeBackup) };
            }
            if (!transactionCommitted && transaction is not null) try { await RollbackLegacyTransactionAsync(transaction).ConfigureAwait(false); rollbackSettled = true; }
            catch { rollbackSettled = _legacyImportTestHooks?.CommitFailureSettlesRollback == true; }
            var marker = await ReadOperationMarkerAsync(plan.OperationMarkerKey).ConfigureAwait(false);
            var committed = marker == LegacyOperationMarkerObservation.Found;
            var outcome = committed
                ? LegacyPreferencesCommitStatus.Committed
                : marker == LegacyOperationMarkerObservation.Absent && rollbackSettled
                    ? LegacyPreferencesCommitStatus.NotCommitted
                    : LegacyPreferencesCommitStatus.OutcomeUncertain;
            var affected = imported.Count == 0
                ? importable.Keys.ToHashSet()
                : imported.ToHashSet();
            // The license is affected only when the final confirmed selection
            // supplied its prepared envelope to this transaction. Preparation
            // inventory alone is not a user decision and must not appear in a
            // recovery receipt.
            if (protectedEnvelope is not null)
                affected.Add(LegacyPreferenceId.SavedLicense);
            return new(committed ? imported : Array.Empty<LegacyPreferenceId>(), issues, committed, outcome)
            {
                ImportedHistory = committed ? contentReport.ImportedHistory : 0,
                ImportedVocabulary = committed ? contentReport.ImportedVocabulary : 0,
                ImportedSnippets = committed ? contentReport.ImportedSnippets : 0,
                NativeBackupFileName = Path.GetFileName(nativeBackup),
                OutcomeReceipt = LegacyImportOutcomeReceipt.Create(
                    _legacyImportOwnerNonce, plan.DestinationIdentity, plan.OperationMarkerKey,
                    affected, selectedContent, rollbackSettled)
            };
        }
        finally
        {
            try { if (snapshot is not null) await snapshot.DisposeAsync().ConfigureAwait(false); } catch { }
            try { if (transaction is not null) await transaction.DisposeAsync().ConfigureAwait(false); } catch { }
            try { if (destination is not null) await destination.DisposeAsync().ConfigureAwait(false); } catch { }
            try { destinationLease?.Dispose(); } catch { }
        }
    }

    private Task CommitLegacyTransactionAsync(SqliteTransaction transaction) =>
        _legacyImportTestHooks?.CommitAsync is { } commit
            ? commit(transaction, CancellationToken.None)
            : transaction.CommitAsync(CancellationToken.None);

    private Task RollbackLegacyTransactionAsync(SqliteTransaction transaction) =>
        _legacyImportTestHooks?.RollbackAsync is { } rollback
            ? rollback(transaction, CancellationToken.None)
            : transaction.RollbackAsync(CancellationToken.None);

    private static async Task ValidateFinalGrammarAsync(
        SqliteConnection destination, SqliteTransaction transaction, string revision, CancellationToken ct)
    {
        var settings = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var key in new[] { GrammarSettingsCodec.EnabledKey, GrammarSettingsCodec.LevelKey, GrammarSettingsCodec.CustomWordsKey })
        {
            var current = await ReadSettingInTransactionAsync(destination, transaction, key, ct).ConfigureAwait(false);
            if (current is not null) settings[key] = current;
        }
        var loaded = GrammarSettingsCodec.Load(settings);
        if (!loaded.IsValid) throw new InvalidDataException("The resulting native grammar settings are invalid.");
        var profiles = new Dictionary<string, List<KeyValuePair<string, string>>>(StringComparer.Ordinal);
        await using (var command = destination.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT profile,spoken,replacement FROM vocabulary ORDER BY id";
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (reader.IsDBNull(0) || reader.IsDBNull(1) || reader.IsDBNull(2)) continue;
                var profile = reader.GetString(0); var spoken = reader.GetString(1); var replacement = reader.GetString(2);
                if (string.IsNullOrWhiteSpace(profile) || string.IsNullOrWhiteSpace(spoken) || string.IsNullOrWhiteSpace(replacement)) continue;
                if (!profiles.TryGetValue(profile, out var rows)) profiles[profile] = rows = [];
                rows.Add(KeyValuePair.Create(spoken, replacement));
            }
        }
        var projections = profiles.Values.Select(static rows => new GrammarProfileProjection(rows));
        using var document = JsonDocument.Parse(settings.GetValueOrDefault(GrammarSettingsCodec.CustomWordsKey) ?? "[]");
        var custom = document.RootElement.EnumerateArray().Select(static item => item.GetString()!).ToArray();
        _ = GrammarDictionary.Build(custom, projections, revision);
    }

    private static async Task<string> ComputeVocabularyFingerprintAsync(SqliteConnection connection, SqliteTransaction? transaction, CancellationToken ct)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT profile,spoken,replacement FROM vocabulary ORDER BY id";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            for (var i = 0; i < 3; i++)
            {
                var value = reader.IsDBNull(i) ? "<null>" : reader.GetString(i);
                var bytes = StrictUtf8.GetBytes(value);
                hash.AppendData(BitConverter.GetBytes(bytes.Length)); hash.AppendData(bytes);
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static async Task ValidateFinalVadAsync(
        SqliteConnection destination, SqliteTransaction transaction,
        IReadOnlyDictionary<LegacyPreferenceId, string> importable, CancellationToken ct)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var key in RecorderVadSettings.Keys)
            values[key] = await ReadSettingInTransactionAsync(destination, transaction, key, ct).ConfigureAwait(false);
        if (importable.TryGetValue(LegacyPreferenceId.VadEnabled, out var enabled)) values[RecorderVadSettings.EnabledKey] = enabled;
        if (importable.TryGetValue(LegacyPreferenceId.VadTrailingSilence, out var silence)) values[RecorderVadSettings.TrailingSilenceMsKey] = silence;
        if (!RecorderVadSettings.FromSettings(values).IsValid)
            throw new InvalidDataException("The resulting native VAD settings are invalid.");
    }

    private static async Task ValidateFinalCleanupAsync(
        SqliteConnection destination, SqliteTransaction transaction, CancellationToken ct)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var key in CleanupSettingsCodec.Keys)
        {
            var value = await ReadSettingInTransactionAsync(destination, transaction, key, ct).ConfigureAwait(false);
            if (value is not null) values[key] = value;
        }
        if (!CleanupSettingsCodec.Load(values).IsValid)
            throw new InvalidDataException("The resulting native cleanup settings are invalid.");
    }

    private static bool IsCleanupPreference(LegacyPreferenceId id) => id is
        LegacyPreferenceId.CleanupEnabled or LegacyPreferenceId.CleanupSmartSpacing or
        LegacyPreferenceId.CleanupDisabledApps or LegacyPreferenceId.CleanupPerAppInstructions;

    private static bool IsAppConfigPreference(LegacyPreferenceId id) => IsCleanupPreference(id) || id is
        LegacyPreferenceId.RecordingShortcut or LegacyPreferenceId.ActiveVocabularyProfile or
        LegacyPreferenceId.GrammarLevel or LegacyPreferenceId.GrammarCustomWords or
        LegacyPreferenceId.GrammarEnabled or LegacyPreferenceId.VadEnabled or
        LegacyPreferenceId.VadTrailingSilence;
    private static IEnumerable<string> TargetKeys(LegacyPreferenceId id) => id switch
    {
        LegacyPreferenceId.RecordingShortcut => RecordingShortcutSettings.Keys,
        LegacyPreferenceId.ActiveVocabularyProfile => [VocabularyEditorState.ActiveProfileSettingKey],
        LegacyPreferenceId.GrammarLevel => [GrammarSettingsCodec.LevelKey],
        LegacyPreferenceId.GrammarCustomWords => [GrammarSettingsCodec.CustomWordsKey],
        LegacyPreferenceId.GrammarEnabled => [GrammarSettingsCodec.EnabledKey],
        LegacyPreferenceId.VadEnabled or LegacyPreferenceId.VadTrailingSilence => RecorderVadSettings.Keys,
        LegacyPreferenceId.CleanupEnabled => [CleanupSettingsCodec.EnabledKey],
        LegacyPreferenceId.CleanupSmartSpacing => [CleanupSettingsCodec.SmartSpacingKey],
        LegacyPreferenceId.CleanupDisabledApps => [CleanupSettingsCodec.DisabledAppsKey],
        LegacyPreferenceId.CleanupPerAppInstructions => [CleanupSettingsCodec.PerAppInstructionsKey],
        _ => []
    };
    private static string? CanonicalDestination(LegacyPreferenceId id, IReadOnlyDictionary<string, string?> raw) =>
        id == LegacyPreferenceId.RecordingShortcut
            ? CanonicalShortcutDestination(raw)
            : raw.GetValueOrDefault(TargetKeys(id).FirstOrDefault() ?? "");
    private static string? CanonicalShortcutDestination(IReadOnlyDictionary<string, string?> raw)
    {
        var enabled = raw.GetValueOrDefault(RecordingShortcutSettings.EnabledKey);
        var chord = raw.GetValueOrDefault(RecordingShortcutSettings.ChordKey);
        var mode = raw.GetValueOrDefault(RecordingShortcutSettings.ModeKey);
        return enabled is null && chord is null && mode is null ? null : string.Join("\u001f", enabled ?? "<missing>", chord ?? "<missing>", mode ?? "<missing>");
    }
    private static IEnumerable<KeyValuePair<string, string>> WriteSettings(LegacyPreferenceId id, string value,
        LegacyPreferenceDecision? decision = null, string? destination = null) => id switch
    {
        LegacyPreferenceId.RecordingShortcut => new Dictionary<string, string>
        {
            [RecordingShortcutSettings.EnabledKey] = decision?.EnableGlobalShortcut == true || !IsNativeShortcutDisabled(destination) ? "true" : "false",
            [RecordingShortcutSettings.ChordKey] = value,
            [RecordingShortcutSettings.ModeKey] = decision?.PreserveNativeHoldMode == true && IsNativeShortcutHold(destination) ? "hold" : "toggle"
        },
        LegacyPreferenceId.ActiveVocabularyProfile => new Dictionary<string, string> { [VocabularyEditorState.ActiveProfileSettingKey] = value },
        LegacyPreferenceId.GrammarLevel => new Dictionary<string, string> { [GrammarSettingsCodec.LevelKey] = value },
        LegacyPreferenceId.GrammarCustomWords => new Dictionary<string, string> { [GrammarSettingsCodec.CustomWordsKey] = value },
        LegacyPreferenceId.GrammarEnabled => new Dictionary<string, string> { [GrammarSettingsCodec.EnabledKey] = value },
        LegacyPreferenceId.VadEnabled => new Dictionary<string, string> { [RecorderVadSettings.EnabledKey] = value },
        LegacyPreferenceId.VadTrailingSilence => new Dictionary<string, string> { [RecorderVadSettings.TrailingSilenceMsKey] = value },
        LegacyPreferenceId.CleanupEnabled => new Dictionary<string, string> { [CleanupSettingsCodec.EnabledKey] = value },
        LegacyPreferenceId.CleanupSmartSpacing => new Dictionary<string, string> { [CleanupSettingsCodec.SmartSpacingKey] = value },
        LegacyPreferenceId.CleanupDisabledApps => new Dictionary<string, string> { [CleanupSettingsCodec.DisabledAppsKey] = value },
        LegacyPreferenceId.CleanupPerAppInstructions => new Dictionary<string, string> { [CleanupSettingsCodec.PerAppInstructionsKey] = value },
        _ => []
    };
    private static bool IsNativeShortcutDisabled(string? destination) => destination?.StartsWith("false\u001f", StringComparison.Ordinal) == true;
    private static bool IsNativeShortcutHold(string? destination) => destination?.EndsWith("\u001fhold", StringComparison.Ordinal) == true;
    private static string LegacyId(LegacyPreferenceId id) => id switch
    {
        LegacyPreferenceId.RecordingShortcut => "app_config:hotkeys.record",
        LegacyPreferenceId.ActiveVocabularyProfile => "app_config:vocabulary.active_profile",
        LegacyPreferenceId.GrammarLevel => "app_config:grammar.level",
        LegacyPreferenceId.GrammarCustomWords => "app_config:grammar.custom_words",
        LegacyPreferenceId.GrammarEnabled => "app_config:grammar.enabled",
        LegacyPreferenceId.VadEnabled => "app_config:vad.enabled",
        LegacyPreferenceId.VadTrailingSilence => "app_config:vad.silence_threshold_ms",
        LegacyPreferenceId.SavedLicense => "_license_key",
        LegacyPreferenceId.CleanupEnabled => "app_config:app_cleanup.enabled",
        LegacyPreferenceId.CleanupSmartSpacing => "app_config:dictation.smart_spacing_enabled",
        LegacyPreferenceId.CleanupDisabledApps => "app_config:app_cleanup.disabled_apps",
        LegacyPreferenceId.CleanupPerAppInstructions => "app_config:app_cleanup.per_app_instructions",
        _ => throw new ArgumentOutOfRangeException(nameof(id))
    };
    private static string NativeId(LegacyPreferenceId id) => id == LegacyPreferenceId.RecordingShortcut ? "recording-shortcut" : TargetKeys(id).FirstOrDefault() ?? id.ToString();
    private static async Task ValidateSelectedSettingShapesAsync(SqliteConnection connection, IEnumerable<(string Key, int MaxBytes)> selections, InputBudget budget, CancellationToken ct)
    {
        foreach (var selection in selections)
        {
            await using var shape = connection.CreateCommand();
            shape.CommandText = "SELECT count(*), count(DISTINCT key), min(typeof(value)), max(typeof(value)), max(octet_length(value)) FROM settings WHERE key=$key";
            shape.Parameters.AddWithValue("$key", selection.Key);
            await using var reader = await shape.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false)) throw new InvalidDataException("A selected legacy setting shape could not be inspected.");
            var count = reader.GetInt64(0);
            if (count == 0) continue;
            var unique = reader.GetInt64(1);
            var type = reader.IsDBNull(2) ? null : reader.GetString(2);
            var length = reader.IsDBNull(4) ? -1 : reader.GetInt64(4);
            if (count != 1 || unique != 1 || !string.Equals(type, "text", StringComparison.Ordinal) || length < 0 || length > selection.MaxBytes)
                throw new InvalidDataException("A selected legacy setting is not one bounded text value.");
            budget.ReserveLength(length);
        }
    }

    private static async Task<string?> ReadBoundedSettingAsync(SqliteConnection connection, string key, int maxBytes, InputBudget budget, CancellationToken ct, bool reserveLength = true)
    {
        await using (var shape = connection.CreateCommand())
        {
            shape.CommandText = "SELECT count(*), count(DISTINCT key), min(typeof(value)), max(typeof(value)), max(octet_length(value)) FROM settings WHERE key=$key";
            shape.Parameters.AddWithValue("$key", key);
            await using var reader = await shape.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return null;
            var count = reader.GetInt64(0);
            if (count == 0) return null;
            var unique = reader.GetInt64(1);
            var type = reader.IsDBNull(2) ? null : reader.GetString(2);
            var length = reader.IsDBNull(4) ? -1 : reader.GetInt64(4);
            if (count != 1 || unique != 1 || !string.Equals(type, "text", StringComparison.Ordinal) || length < 0 || length > maxBytes)
                throw new InvalidDataException("A selected legacy setting is not one bounded text value.");
        }

        await using var valueCommand = connection.CreateCommand();
        valueCommand.CommandText = "SELECT value FROM settings WHERE key=$key";
        valueCommand.Parameters.AddWithValue("$key", key);
        var value = await valueCommand.ExecuteScalarAsync(ct).ConfigureAwait(false);
        var text = value as string ?? throw new InvalidDataException("A selected legacy setting is not text.");
        if (reserveLength) budget.ReserveLength(StrictUtf8.GetByteCount(text));
        return text;
    }

    private static LegacyPreferenceImportResult NotCommitted(params LegacyPreferenceIssue[] issues) =>
        new(Array.Empty<LegacyPreferenceId>(), issues, false, LegacyPreferencesCommitStatus.NotCommitted);
    private enum LegacyOperationMarkerObservation { Found, Absent, Unavailable }

    private async Task<LegacyOperationMarkerObservation> ReadOperationMarkerAsync(
        string key, PhysicalFile? expectedDestination = null)
    {
        try
        {
            if (_legacyImportTestHooks?.ReadbackFaultAsync is { } fault) await fault().ConfigureAwait(false);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            using var destinationLease = expectedDestination is null
                ? null
                : PreparedImportFileLease.Open(_paths.Database, deleteOnDispose: false, denyParentDelete: true);
            if (destinationLease is not null && expectedDestination is { } expectedIdentity &&
                (!destinationLease.IsCurrent() || !PhysicalFileIdentity.HasSameIdentity(
                    expectedIdentity, destinationLease.Stream.SafeFileHandle)))
                return LegacyOperationMarkerObservation.Unavailable;
            await using var connection = await OpenReadOnlyAsync(_paths.Database, timeout.Token).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT value FROM metadata WHERE key=$key";
            command.Parameters.AddWithValue("$key", key);
            return string.Equals(await command.ExecuteScalarAsync(timeout.Token).ConfigureAwait(false) as string, "prepared-commit-complete", StringComparison.Ordinal)
                ? LegacyOperationMarkerObservation.Found : LegacyOperationMarkerObservation.Absent;
        }
        catch { return LegacyOperationMarkerObservation.Unavailable; }
    }
    private static async Task<string?> ReadDestinationValueAsync(SqliteConnection connection, SqliteTransaction transaction, LegacyPreferenceId id, CancellationToken ct)
    {
        if (id == LegacyPreferenceId.RecordingShortcut)
        {
            var enabled = await ReadSettingInTransactionAsync(connection, transaction, RecordingShortcutSettings.EnabledKey, ct).ConfigureAwait(false) ?? "<missing>";
            var chord = await ReadSettingInTransactionAsync(connection, transaction, RecordingShortcutSettings.ChordKey, ct).ConfigureAwait(false) ?? "<missing>";
            var mode = await ReadSettingInTransactionAsync(connection, transaction, RecordingShortcutSettings.ModeKey, ct).ConfigureAwait(false) ?? "<missing>";
            return enabled == "<missing>" && chord == "<missing>" && mode == "<missing>" ? null : string.Join("\u001f", enabled, chord, mode);
        }
        var key = TargetKeys(id).FirstOrDefault();
        if (key is null) return null;
        return await ReadSettingInTransactionAsync(connection, transaction, key, ct).ConfigureAwait(false);
    }
    private static async Task<string?> ReadSettingInTransactionAsync(SqliteConnection connection, SqliteTransaction transaction, string key, CancellationToken ct)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = "SELECT value FROM settings WHERE key=$key"; command.Parameters.AddWithValue("$key", key);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }
    private static void ValidateLegacyPreferencesOptions(LegacyPreferencesImportOptions options)
    {
        if (options.MaxFieldBytes is < 1 or > 8 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(options.MaxFieldBytes));
        if (options.MaxSourceBytes is < 1) throw new ArgumentOutOfRangeException(nameof(options.MaxSourceBytes));
        if (string.IsNullOrWhiteSpace(options.DictionaryRevision)) throw new ArgumentException("A dictionary revision is required.", nameof(options));
    }
    private const int MaximumAppConfigBytes = LegacyPreferencesParser.MaximumAppConfigBytes;
}
