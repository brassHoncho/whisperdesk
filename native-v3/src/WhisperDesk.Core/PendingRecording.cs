using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace WhisperDesk.Core;

public enum RecoveryState { Pending, DiscardRequested, SavedCleanupPending }

public enum RecoveryResultCode
{
    Success,
    Busy,
    UnavailableMetadata,
    UnavailableArtifact,
    ConfigurationMismatch,
    Conflict,
    PersistenceUncertain,
    CleanupPending,
    Cancelled,
}

public enum RecoveryRegistrationKnowledge { NotAttempted, AbsentVerified, Present, OutcomeUnknown }

public sealed record RecoveryProviderIdentity
{
    private RecoveryProviderIdentity(string kind, string providerId, string modelSha256, long expectedModelBytes, int requestedDevice, string runtimeSelection)
    {
        Kind = kind;
        ProviderId = providerId;
        ModelSha256 = modelSha256;
        ExpectedModelBytes = expectedModelBytes;
        RequestedDevice = requestedDevice;
        RuntimeSelection = runtimeSelection;
    }

    public string Kind { get; }
    public string ProviderId { get; }
    public string ModelSha256 { get; }
    public long ExpectedModelBytes { get; }
    public int RequestedDevice { get; }
    public string RuntimeSelection { get; }

    public static RecoveryProviderIdentity Create(string kind, string providerId, string modelSha256, long expectedModelBytes, int requestedDevice, string runtimeSelection = "")
    {
        if (kind is not ("WhisperCpp" or "Nemo" or "NemoNative"))
            throw new ArgumentException("A supported local provider kind is required.", nameof(kind));
        RecoveryValidation.DemandText(providerId, nameof(providerId), 128, 512, allowEmpty: false);
        RecoveryValidation.DemandLowerHex(modelSha256, nameof(modelSha256), 64);
        if (kind == "NemoNative" ? expectedModelBytes <= 0 : expectedModelBytes < 0)
            throw new ArgumentException("The expected model byte count is invalid for this provider.", nameof(expectedModelBytes));
        if (requestedDevice is < -1 or > 32) throw new ArgumentOutOfRangeException(nameof(requestedDevice));
        if (runtimeSelection is not ("" or RuntimeSetupPolicy.BuiltinSelection))
            throw new ArgumentException("The runtime selection is unsupported.", nameof(runtimeSelection));
        return new(kind, providerId, modelSha256, expectedModelBytes, requestedDevice, runtimeSelection);
    }
}

public sealed record RecoverySelection(Guid RecordingId, Guid Revision, RecoveryState State);
public sealed record RecoverySummary(DateTimeOffset? CreatedUtc, string ProviderId, string Profile, RecoveryState? State, bool IsAvailable, RecoverySelection? Selection)
{
    /// <summary>Display hint from validated metadata; retry reopens and checks the descriptor.</summary>
    public bool CanRetryOnCpu { get; init; }
}
public sealed record RecoveryPage(IReadOnlyList<RecoverySummary> Items, bool HasMore, string? NextCursor);
public sealed record RecoveryResult(RecoveryResultCode Code, string Message, RecoveryState? State = null, Guid? Revision = null, bool HistoryCommitted = false, bool CleanupCompleted = false);
public sealed record RecoveryOpenResult(RecoveryResultCode Code, string Message, RecoverySession? Session);
public sealed record RecoveryReadResult(RecoveryResultCode Code, string Message, CaptureResult? Capture);

internal sealed record RecoveryRegistrationDraft(
    Guid RecordingId,
    DateTimeOffset CreatedUtc,
    RecorderRequest Request,
    CaptureResult Capture);

public sealed class PendingRecording
{
    internal PendingRecording(
        Guid recordingId, int descriptorVersion, DateTimeOffset createdUtc, RecoveryState state, Guid revision, string wavLeaf,
        ulong sessionsVolume, ulong sessionsFile, ulong databaseVolume, ulong databaseFile, ulong wavVolume, ulong wavFile,
        long acceptedSamples, long committedSamples, long wavBytes, string wavSha256, RecoveryProviderIdentity provider,
        string profile, IReadOnlyList<VocabularyEntry> vocabulary, string? canonicalVocabularyJson = null)
    {
        if (recordingId == Guid.Empty || revision == Guid.Empty || descriptorVersion != 1)
            throw new ArgumentException("A canonical nonempty recovery identity is required.");
        if (state is not (RecoveryState.Pending or RecoveryState.DiscardRequested or RecoveryState.SavedCleanupPending))
            throw new ArgumentException("A supported recovery state is required.", nameof(state));
        if (createdUtc.Offset != TimeSpan.Zero || createdUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture).Length != 28)
            throw new ArgumentException("A canonical UTC creation time is required.", nameof(createdUtc));
        RecoveryValidation.DemandLeaf(wavLeaf, recordingId);
        if (acceptedSamples is <= 0 or > CapturePcm16.MaxCaptureSamples || committedSamples != acceptedSamples)
            throw new ArgumentException("The recovery sample counts are incomplete or outside the production bound.");
        if (wavBytes != checked(44 + checked(acceptedSamples * CapturePcm16.BytesPerSample)))
            throw new ArgumentException("The recovery WAV byte count does not match its complete samples.", nameof(wavBytes));
        RecoveryValidation.DemandLowerHex(wavSha256, nameof(wavSha256), 64);
        RecoveryValidation.DemandText(profile, nameof(profile), 256, 1024, allowEmpty: true);
        ArgumentNullException.ThrowIfNull(vocabulary);
        var encoded = canonicalVocabularyJson ?? RecoveryVocabularyCodec.Encode(profile, vocabulary);
        var decoded = RecoveryVocabularyCodec.Decode(profile, encoded);
        if (decoded.Count != vocabulary.Count || !decoded.SequenceEqual(vocabulary))
            throw new ArgumentException("The recovery vocabulary does not match its canonical encoding.", nameof(vocabulary));

        RecordingId = recordingId;
        DescriptorVersion = descriptorVersion;
        CreatedUtc = createdUtc;
        State = state;
        Revision = revision;
        WavLeaf = wavLeaf;
        SessionsVolume = sessionsVolume;
        SessionsFile = sessionsFile;
        DatabaseVolume = databaseVolume;
        DatabaseFile = databaseFile;
        WavVolume = wavVolume;
        WavFile = wavFile;
        AcceptedSamples = acceptedSamples;
        CommittedSamples = committedSamples;
        WavBytes = wavBytes;
        WavSha256 = wavSha256;
        Provider = provider;
        Profile = profile;
        Vocabulary = Array.AsReadOnly(decoded.ToArray());
        VocabularyJson = encoded;
    }

    public Guid RecordingId { get; }
    public int DescriptorVersion { get; }
    public DateTimeOffset CreatedUtc { get; }
    public RecoveryState State { get; }
    public Guid Revision { get; }
    public string WavLeaf { get; }
    public ulong SessionsVolume { get; }
    public ulong SessionsFile { get; }
    public ulong DatabaseVolume { get; }
    public ulong DatabaseFile { get; }
    public ulong WavVolume { get; }
    public ulong WavFile { get; }
    public long AcceptedSamples { get; }
    public long CommittedSamples { get; }
    public long WavBytes { get; }
    public string WavSha256 { get; }
    public RecoveryProviderIdentity Provider { get; }
    public string Profile { get; }
    public IReadOnlyList<VocabularyEntry> Vocabulary { get; }
    internal string VocabularyJson { get; }
    public RecoverySelection Selection => new(RecordingId, Revision, State);

    internal PendingRecording WithState(RecoveryState state, Guid revision) => new(
        RecordingId, DescriptorVersion, CreatedUtc, state, revision, WavLeaf, SessionsVolume, SessionsFile,
        DatabaseVolume, DatabaseFile, WavVolume, WavFile, AcceptedSamples, CommittedSamples, WavBytes,
        WavSha256, Provider, Profile, Vocabulary, VocabularyJson);
}

internal static class RecoveryVocabularyCodec
{
    internal const int MaxJsonBytes = 2 * 1024 * 1024;
    internal const int MaxEntries = 4096;

    internal static string Encode(string profile, IReadOnlyList<VocabularyEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count > MaxEntries) throw new ArgumentException("The recovery vocabulary has too many entries.", nameof(entries));
        long exactBytes = 2;
        foreach (var entry in entries)
        {
            if (!string.Equals(entry.Profile, profile, StringComparison.Ordinal))
                throw new ArgumentException("Every recovery vocabulary entry must belong to the selected profile.", nameof(entries));
            RecoveryValidation.DemandText(entry.Profile, nameof(entries), 256, 1024, allowEmpty: true);
            RecoveryValidation.DemandText(entry.Spoken, nameof(entries), 4096, 16384, allowEmpty: true);
            RecoveryValidation.DemandText(entry.Replacement, nameof(entries), 4096, 16384, allowEmpty: true);
            exactBytes = checked(exactBytes + (exactBytes == 2 ? 0 : 1) + 49 + DecimalBytes(entry.Id) +
                EscapedBytes(entry.Profile) + EscapedBytes(entry.Spoken) + EscapedBytes(entry.Replacement));
            if (exactBytes > MaxJsonBytes)
                throw new ArgumentException("The recovery vocabulary exceeds its storage bound.", nameof(entries));
        }
        var bytes = new byte[checked((int)exactBytes)];
        using var buffer = new MemoryStream(bytes, 0, bytes.Length, writable: true, publiclyVisible: true);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var entry in entries)
            {
                writer.WriteStartObject();
                writer.WriteNumber("id", entry.Id);
                writer.WriteString("profile", entry.Profile);
                writer.WriteString("spoken", entry.Spoken);
                writer.WriteString("replacement", entry.Replacement);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        if (buffer.Position != exactBytes) throw new InvalidOperationException("The recovery vocabulary size preflight did not match its canonical encoding.");
        return Encoding.UTF8.GetString(bytes);
    }

    internal static IReadOnlyList<VocabularyEntry> Decode(string selectedProfile, string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var strictUtf8 = new UTF8Encoding(false, true);
        int byteCount;
        try { byteCount = strictUtf8.GetByteCount(json); }
        catch (EncoderFallbackException) { throw Invalid(); }
        if (byteCount is 0 or > MaxJsonBytes) throw Invalid();
        var utf8 = new byte[byteCount];
        try { strictUtf8.GetBytes(json.AsSpan(), utf8); }
        catch (EncoderFallbackException) { throw Invalid(); }
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { MaxDepth = 8 });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) throw Invalid();
        var result = new List<VocabularyEntry>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (result.Count == MaxEntries || reader.TokenType != JsonTokenType.StartObject) throw Invalid();
            long? id = null;
            string? profile = null;
            string? spoken = null;
            string? replacement = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName) throw Invalid();
                var property = reader.GetString() ?? throw Invalid();
                if (!seen.Add(property) || !reader.Read()) throw Invalid();
                switch (property)
                {
                    case "id" when reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var parsed): id = parsed; break;
                    case "profile" when reader.TokenType == JsonTokenType.String: profile = reader.GetString(); break;
                    case "spoken" when reader.TokenType == JsonTokenType.String: spoken = reader.GetString(); break;
                    case "replacement" when reader.TokenType == JsonTokenType.String: replacement = reader.GetString(); break;
                    default: throw Invalid();
                }
            }
            if (reader.TokenType != JsonTokenType.EndObject || id is null || profile is null || spoken is null || replacement is null || seen.Count != 4 ||
                !string.Equals(profile, selectedProfile, StringComparison.Ordinal)) throw Invalid();
            RecoveryValidation.DemandText(profile, nameof(json), 256, 1024, allowEmpty: true);
            RecoveryValidation.DemandText(spoken, nameof(json), 4096, 16384, allowEmpty: true);
            RecoveryValidation.DemandText(replacement, nameof(json), 4096, 16384, allowEmpty: true);
            result.Add(new VocabularyEntry(id.Value, profile, spoken, replacement));
        }
        if (reader.TokenType != JsonTokenType.EndArray || reader.Read()) throw Invalid();
        return Array.AsReadOnly(result.ToArray());

        static ArgumentException Invalid() => new("The recovery vocabulary JSON is not canonical descriptor version 1 data.", nameof(json));
    }

    private static int DecimalBytes(long value)
    {
        Span<byte> buffer = stackalloc byte[32];
        return System.Buffers.Text.Utf8Formatter.TryFormat(value, buffer, out var written)
            ? written
            : throw new InvalidOperationException("The recovery vocabulary identity could not be formatted.");
    }

    private static int EscapedBytes(string value)
    {
        var remaining = value.AsSpan();
        var total = 0;
        Span<char> buffer = stackalloc char[1024];
        while (!remaining.IsEmpty)
        {
            var status = JavaScriptEncoder.Default.Encode(remaining, buffer, out var charsConsumed, out var charsWritten, isFinalBlock: true);
            if (status is System.Buffers.OperationStatus.InvalidData || charsConsumed == 0)
                throw new ArgumentException("The recovery vocabulary contains invalid Unicode.", nameof(value));
            total = checked(total + Encoding.UTF8.GetByteCount(buffer[..charsWritten]));
            remaining = remaining[charsConsumed..];
        }
        return total;
    }
}

internal static class RecoveryValidation
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static void DemandText(string value, string parameter, int maxUtf16, int maxUtf8, bool allowEmpty)
    {
        ArgumentNullException.ThrowIfNull(value, parameter);
        if ((!allowEmpty && value.Length == 0) || value.Length > maxUtf16)
            throw new ArgumentException("The recovery text is outside its bounded contract.", parameter);
        int bytes;
        try { bytes = StrictUtf8.GetByteCount(value); }
        catch (EncoderFallbackException error) { throw new ArgumentException("The recovery text contains invalid Unicode.", parameter, error); }
        if (bytes > maxUtf8) throw new ArgumentException("The recovery text is outside its bounded contract.", parameter);
    }

    internal static void DemandLowerHex(string value, string parameter, int length)
    {
        ArgumentNullException.ThrowIfNull(value, parameter);
        if (value.Length != length || value.Any(static c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw new ArgumentException("A canonical lowercase hexadecimal value is required.", parameter);
    }

    internal static void DemandLeaf(string leaf, Guid recordingId)
    {
        ArgumentNullException.ThrowIfNull(leaf);
        var prefix = $"capture-{recordingId:N}-";
        if (leaf.Length != 77 || !leaf.StartsWith(prefix, StringComparison.Ordinal) || !leaf.EndsWith(".wav", StringComparison.Ordinal) ||
            leaf.AsSpan(prefix.Length, 32).IndexOfAnyExcept("0123456789abcdef") >= 0 ||
            !Guid.TryParseExact(leaf.Substring(prefix.Length, 32), "N", out var random) || random == Guid.Empty ||
            Path.IsPathRooted(leaf) || leaf.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, ':']) >= 0 ||
            !string.Equals(Path.GetFileName(leaf), leaf, StringComparison.Ordinal))
            throw new ArgumentException("The recovery WAV leaf is not canonical.", nameof(leaf));
    }

    internal static string Hex(ulong value) => value.ToString("x16", CultureInfo.InvariantCulture);
    internal static bool TryHex(string value, out ulong parsed)
    {
        parsed = 0;
        return value.Length == 16 && value.All(static c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f')) &&
            ulong.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out parsed);
    }
}
