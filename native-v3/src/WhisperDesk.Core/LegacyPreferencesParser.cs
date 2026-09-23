using System.Globalization;
using System.Text;
using System.Text.Json;

namespace WhisperDesk.Core;

/// <summary>Strict, bounded parser for the legacy settings row.</summary>
public static class LegacyPreferencesParser
{
    public const int MaximumAppConfigBytes = 2 * 1024 * 1024;
    public const int MaximumLicenseBytes = 64 * 1024;
    public const int MaximumDepth = 16;
    public const int MaximumTokens = 65_536;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>Returns a safe result for callers that intentionally did not inspect app_config.</summary>
    internal static LegacyPreferencesParseResult UninspectedAppConfig() =>
        new(new Dictionary<LegacyPreferenceId, string>(), [], [], 0, UninspectedSummaries());

    /// <summary>Parses only the allowlisted app_config members. Unknown subtrees are discarded.</summary>
    public static LegacyPreferencesParseResult ParseAppConfig(string? raw) => ParseAppConfig(raw, null);

    /// <summary>Parses allowlisted fields and structurally inspects only requested incompatible categories.</summary>
    public static LegacyPreferencesParseResult ParseAppConfig(
        string? raw, IReadOnlySet<LegacyUnsupportedCategory>? inspectedCategories)
    {
        if (raw is null)
            return MissingResult(LegacyPreferenceId.Container, "The legacy app_config setting is missing.", inspectedCategories);
        if (!TryGetUtf8Bytes(raw, MaximumAppConfigBytes, out var bytes, out var error))
            return InvalidContainer(error!, inspectedCategories);

        try
        {
            return ParseStreaming(bytes, inspectedCategories);
        }
        catch (JsonException)
        {
            return InvalidContainer("Legacy app_config JSON is malformed or exceeds the nesting limit.", inspectedCategories);
        }
        catch (DecoderFallbackException)
        {
            return InvalidContainer("Legacy app_config contains invalid UTF-8.", inspectedCategories);
        }
    }

    private static LegacyPreferencesParseResult ParseStreaming(byte[] bytes, IReadOnlySet<LegacyUnsupportedCategory>? inspectedCategories)
    {
        var state = new StreamingParseState(inspectedCategories);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = MaximumDepth
        });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            return InvalidContainer("Legacy app_config must be one JSON object with unique property names.", inspectedCategories);
        state.CountToken();
        state.ParseObject(ref reader, string.Empty, 1);
        if (reader.Read())
            return InvalidContainer("Legacy app_config must contain one JSON value.", inspectedCategories);
        // The streaming pass above enforces duplicate-name, token and depth bounds.
        // Inspect cleanup structurally: executable dictionary keys contain dots,
        // so flattened paths cannot distinguish direct properties from subtrees.
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = MaximumDepth });
        return state.Finish(document.RootElement);
    }

    private sealed class StreamingParseState
    {
        private readonly IReadOnlySet<LegacyUnsupportedCategory> _inspectedCategories;
        private readonly Dictionary<LegacyPreferenceId, string> _values = new();
        private readonly List<LegacyShortcutCandidate> _shortcuts = [];
        private readonly List<LegacyPreferenceIssue> _issues = [];
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private readonly List<string> _customWords = [];
        private readonly HashSet<int> _invalidCustomWords = [];
        private int _tokens;
        private int _schemaVersion;
        private readonly HashSet<string> _containers = new(StringComparer.Ordinal);
        private readonly HashSet<string> _objects = new(StringComparer.Ordinal);
        private readonly HashSet<string> _arrays = new(StringComparer.Ordinal);
        private bool _requiresHistoryPrivacyAcknowledgement;

        internal StreamingParseState(IReadOnlySet<LegacyUnsupportedCategory>? inspectedCategories)
        {
            _inspectedCategories = inspectedCategories is null
                ? Enum.GetValues<LegacyUnsupportedCategory>().ToHashSet()
                : new HashSet<LegacyUnsupportedCategory>(inspectedCategories);
        }

        internal void CountToken()
        {
            if (++_tokens > MaximumTokens) throw new JsonException("Token limit exceeded.");
        }

        internal void ParseObject(ref Utf8JsonReader reader, string path, int depth)
        {
            if (depth > MaximumDepth) throw new JsonException("Depth limit exceeded.");
            if (path.Length != 0) { _containers.Add(path); _objects.Add(path); }
            var names = new HashSet<string>(StringComparer.Ordinal);
            while (reader.Read())
            {
                CountToken();
                if (reader.TokenType == JsonTokenType.EndObject) return;
                if (reader.TokenType != JsonTokenType.PropertyName) throw new JsonException("Object property expected.");
                var name = reader.GetString() ?? throw new JsonException("Property name is null.");
                if (!names.Add(name)) throw new JsonException("Duplicate property name.");
                if (!reader.Read()) throw new JsonException("Object value is missing.");
                CountToken();
                ParseValue(ref reader, Join(path, name), depth + 1);
            }
            throw new JsonException("Object is incomplete.");
        }

        internal void ParseArray(ref Utf8JsonReader reader, string path, int depth)
        {
            if (depth > MaximumDepth) throw new JsonException("Depth limit exceeded.");
            _containers.Add(path); _arrays.Add(path);
            var index = 0;
            while (reader.Read())
            {
                CountToken();
                if (reader.TokenType == JsonTokenType.EndArray) return;
                ParseValue(ref reader, $"{path}[{index}]", depth + 1);
                index++;
            }
            throw new JsonException("Array is incomplete.");
        }

        private void ParseValue(ref Utf8JsonReader reader, string path, int depth)
        {
            if (path == "schemaVersion" && reader.TokenType != JsonTokenType.Number)
                throw new JsonException("Unsupported schema version.");
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    _seen.Add(path); _seen.Add(path + ":object");
                    MarkCustomWordContainerItemInvalid(path);
                    ParseObject(ref reader, path, depth); break;
                case JsonTokenType.StartArray:
                    _seen.Add(path); _seen.Add(path + ":array");
                    MarkCustomWordContainerItemInvalid(path);
                    ParseArray(ref reader, path, depth); break;
                case JsonTokenType.String:
                    // Do not decode skipped subtree strings. Utf8JsonReader still
                    // validates their UTF-8 while advancing, but only the
                    // allowlisted fields cross into managed string memory.
                    RecordScalar(path, reader.TokenType, ShouldDecodeString(path) ? reader.GetString() : null);
                    break;
                case JsonTokenType.Number:
                    RecordScalar(path, reader.TokenType, Encoding.UTF8.GetString(reader.ValueSpan));
                    break;
                case JsonTokenType.True:
                case JsonTokenType.False:
                    RecordScalar(path, reader.TokenType, reader.TokenType == JsonTokenType.True ? "true" : "false");
                    break;
                case JsonTokenType.Null:
                    RecordScalar(path, reader.TokenType, null);
                    break;
                default: throw new JsonException("Unexpected JSON token.");
            }
        }

        private void RecordScalar(string path, JsonTokenType kind, string? value)
        {
            _seen.Add(path);
            if (path == "schemaVersion")
            {
                if (kind != JsonTokenType.Number || value is null || !TryInteger(value, out var version) || version is < 0 or > 1)
                    throw new JsonException("Unsupported schema version.");
                _schemaVersion = (int)version;
                return;
            }
            if (kind == JsonTokenType.True || kind == JsonTokenType.False)
            {
                if ((path is "dictation.privacy_mode" or "storage.save_transcripts" or "clipboard.persist_history") &&
                    ((path == "dictation.privacy_mode" && value == "true") ||
                     (path is "storage.save_transcripts" or "clipboard.persist_history") && value == "false"))
                    _requiresHistoryPrivacyAcknowledgement = true;
            }
            if (path == "hotkeys.record") { _scalarValues[path] = value; if (kind == JsonTokenType.String) _seen.Add(path + ":string"); return; }
            if (path == "vocabulary.active_profile") { _scalarValues[path] = value; if (kind == JsonTokenType.String) _seen.Add(path + ":string"); return; }
            if (path == "grammar.level" || path == "grammar.enabled" || path == "vad.enabled" || path == "vad.silence_threshold_ms")
            { _scalarValues[path] = value; _seen.Add(path + ":" + (kind switch { JsonTokenType.String => "string", JsonTokenType.Number => "number", JsonTokenType.True or JsonTokenType.False => "bool", _ => "other" })); return; }
            if (path.StartsWith("grammar.custom_words[", StringComparison.Ordinal))
            {
                _seen.Add("grammar.custom_words");
                var start = path.IndexOf('[') + 1; var end = path.IndexOf(']', start);
                if (!int.TryParse(path[start..end], NumberStyles.None, CultureInfo.InvariantCulture, out var index)) throw new JsonException("Invalid array index.");
                while (_customWords.Count <= index) _customWords.Add(string.Empty);
                if (kind != JsonTokenType.String || value is null) _invalidCustomWords.Add(index); else _customWords[index] = value;
                return;
            }
            if (path == "grammar.custom_words") _seen.Add(path);
        }

        private static bool ShouldDecodeString(string path) =>
            path is "hotkeys.record" or "vocabulary.active_profile" or "grammar.level" or
            "grammar.enabled" or "vad.enabled" or "vad.silence_threshold_ms" ||
            path.StartsWith("grammar.custom_words[", StringComparison.Ordinal);

        private static bool TryInteger(string raw, out long value)
        {
            value = 0;
            return raw.IndexOfAny('.', 'e', 'E') < 0 && long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
        }

        private void MarkCustomWordContainerItemInvalid(string path)
        {
            if (!path.StartsWith("grammar.custom_words[", StringComparison.Ordinal)) return;
            var start = path.IndexOf('[') + 1;
            var end = path.IndexOf(']', start);
            if (end > start && int.TryParse(path[start..end], NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                _invalidCustomWords.Add(index);
        }

        internal LegacyPreferencesParseResult Finish(JsonElement root)
        {
            var candidates = new List<LegacyShortcutCandidate>();
            var issues = new List<LegacyPreferenceIssue>(_issues);
            FinishShortcut(candidates, issues);
            FinishProfile(issues);
            FinishGrammar(issues);
            FinishVad(issues);
            FinishCleanup(root, issues);
            return new(_values, candidates, issues, _schemaVersion,
                BuildUnsupportedSummaries(_seen, _inspectedCategories), _requiresHistoryPrivacyAcknowledgement);
        }

        private void FinishCleanup(JsonElement root, ICollection<LegacyPreferenceIssue> issues)
        {
            var privacyEnabled = root.TryGetProperty("dictation", out var dictation) &&
                dictation.ValueKind == JsonValueKind.Object &&
                dictation.TryGetProperty("privacy_mode", out var privacy) && privacy.ValueKind == JsonValueKind.True;
            Read("app_cleanup", "enabled", LegacyPreferenceId.CleanupEnabled, CleanupSettingsCodec.EnabledKey, true);
            Read("dictation", "smart_spacing_enabled", LegacyPreferenceId.CleanupSmartSpacing, CleanupSettingsCodec.SmartSpacingKey, true);
            Read("app_cleanup", "disabled_apps", LegacyPreferenceId.CleanupDisabledApps, CleanupSettingsCodec.DisabledAppsKey, false);
            Read("app_cleanup", "per_app_instructions", LegacyPreferenceId.CleanupPerAppInstructions, CleanupSettingsCodec.PerAppInstructionsKey, false);

            void Read(string sectionName, string propertyName, LegacyPreferenceId id, string nativeKey, bool boolean)
            {
                if (!root.TryGetProperty(sectionName, out var section))
                {
                    AddMissing(issues, id, "The legacy cleanup preference is missing.");
                    return;
                }
                if (section.ValueKind != JsonValueKind.Object)
                {
                    AddIssue(issues, id, LegacyPreferenceStatus.Invalid, "The legacy cleanup preference section must be an object.");
                    return;
                }
                if (!section.TryGetProperty(propertyName, out var value))
                {
                    AddMissing(issues, id, "The legacy cleanup preference is missing.");
                    return;
                }
                if (boolean && value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    AddIssue(issues, id, LegacyPreferenceStatus.Invalid, "The legacy cleanup flag must be boolean.");
                    return;
                }
                if (boolean && privacyEnabled && value.ValueKind == JsonValueKind.True)
                {
                    AddIssue(issues, id, LegacyPreferenceStatus.Unavailable,
                        "Legacy privacy mode suppressed this preference. Choose any new enablement in native cleanup controls.");
                    return;
                }
                var loaded = CleanupSettingsCodec.Load(new Dictionary<string, string?>
                {
                    [nativeKey] = value.GetRawText()
                });
                if (!loaded.IsValid)
                {
                    AddIssue(issues, id, LegacyPreferenceStatus.Invalid,
                        "The legacy cleanup preference has an unsupported shape, selector, or size.");
                    return;
                }
                // Keep only this explicitly present field, never codec defaults.
                _values[id] = loaded.CanonicalValues[nativeKey];
            }
        }

        private void FinishShortcut(ICollection<LegacyShortcutCandidate> candidates, ICollection<LegacyPreferenceIssue> issues)
        {
            const string path = "hotkeys.record";
            if (_seen.Contains("hotkeys") && !_objects.Contains("hotkeys")) { AddIssue(issues, LegacyPreferenceId.RecordingShortcut, LegacyPreferenceStatus.Invalid, "The legacy hotkeys section must be an object."); return; }
            if (!_objects.Contains("hotkeys") || !_seen.Contains(path)) { AddMissing(issues, LegacyPreferenceId.RecordingShortcut, "The legacy recording shortcut is missing."); return; }
            if (!_seen.Contains(path + ":string")) { AddIssue(issues, LegacyPreferenceId.RecordingShortcut, LegacyPreferenceStatus.Invalid, "The legacy recording shortcut is not a string."); return; }
            // The scalar text is recovered from a bounded second pass only for this allowlisted value.
            // It is kept in _scalarValues so unknown strings never enter the result.
            var text = _scalarValues[path];
            if (text is null || StrictUtf8.GetByteCount(text) > 1_024 || text.Length == 0) { AddIssue(issues, LegacyPreferenceId.RecordingShortcut, LegacyPreferenceStatus.Invalid, "The legacy recording shortcut is outside the supported bounds."); return; }
            var parts = text.Split(',', StringSplitOptions.None);
            if (parts.Length > 16) { AddIssue(issues, LegacyPreferenceId.RecordingShortcut, LegacyPreferenceStatus.Invalid, "The legacy recording shortcut has too many alternatives."); return; }
            foreach (var part in parts)
            {
                if (string.IsNullOrWhiteSpace(part)) { candidates.Add(new(part, null, LegacyPreferenceStatus.Invalid, "Blank shortcut alternatives are not allowed.")); continue; }
                if (RecordingShortcutChord.TryParse(part, out var chord, out var parseError)) candidates.Add(new(part, chord, LegacyPreferenceStatus.Ready, null));
                else candidates.Add(new(part, null, LegacyPreferenceStatus.Unavailable, parseError ?? "The shortcut is not supported by Windows."));
            }
            var valid = candidates.Where(static candidate => candidate.Status == LegacyPreferenceStatus.Ready).ToArray();
            if (valid.Length == 1) _values[LegacyPreferenceId.RecordingShortcut] = valid[0].Chord!.Display;
            else if (valid.Length > 1) AddIssue(issues, LegacyPreferenceId.RecordingShortcut, LegacyPreferenceStatus.Invalid, "Several legacy recording shortcuts are valid; choose one explicitly.", valid.Length);
            else AddIssue(issues, LegacyPreferenceId.RecordingShortcut, LegacyPreferenceStatus.Invalid, "No legacy recording shortcut is supported by native WhisperDesk.");
        }

        private readonly Dictionary<string, string?> _scalarValues = new(StringComparer.Ordinal);

        private void FinishProfile(ICollection<LegacyPreferenceIssue> issues)
        {
            const string path = "vocabulary.active_profile";
            if (_seen.Contains("vocabulary") && !_objects.Contains("vocabulary")) { AddIssue(issues, LegacyPreferenceId.ActiveVocabularyProfile, LegacyPreferenceStatus.Invalid, "The legacy vocabulary section must be an object."); return; }
            if (!_objects.Contains("vocabulary") || !_seen.Contains(path)) { AddMissing(issues, LegacyPreferenceId.ActiveVocabularyProfile, "The legacy active vocabulary profile is missing."); return; }
            if (!_seen.Contains(path + ":string") || VocabularyEditorState.ValidateBoundedProfile(_scalarValues[path] ?? "") is not null) { AddIssue(issues, LegacyPreferenceId.ActiveVocabularyProfile, LegacyPreferenceStatus.Invalid, "The legacy vocabulary profile is invalid."); return; }
            _values[LegacyPreferenceId.ActiveVocabularyProfile] = _scalarValues[path]!;
        }

        private void FinishGrammar(ICollection<LegacyPreferenceIssue> issues)
        {
            if (_seen.Contains("grammar") && !_objects.Contains("grammar"))
            { AddIssue(issues, LegacyPreferenceId.GrammarLevel, LegacyPreferenceStatus.Invalid, "The legacy grammar section must be an object."); AddIssue(issues, LegacyPreferenceId.GrammarCustomWords, LegacyPreferenceStatus.Invalid, "The legacy grammar section must be an object."); AddIssue(issues, LegacyPreferenceId.GrammarEnabled, LegacyPreferenceStatus.Invalid, "The legacy grammar section must be an object."); return; }
            if (!_objects.Contains("grammar")) { AddMissing(issues, LegacyPreferenceId.GrammarLevel, "The legacy grammar section is missing."); AddMissing(issues, LegacyPreferenceId.GrammarCustomWords, "The legacy grammar section is missing."); AddMissing(issues, LegacyPreferenceId.GrammarEnabled, "The legacy grammar section is missing."); return; }
            const string level = "grammar.level", words = "grammar.custom_words", enabled = "grammar.enabled";
            if (!_seen.Contains(level)) AddMissing(issues, LegacyPreferenceId.GrammarLevel, "The legacy grammar level is missing.");
            else if (!_seen.Contains(level + ":string" ) || _scalarValues[level] is not ("medium" or "high")) AddIssue(issues, LegacyPreferenceId.GrammarLevel, LegacyPreferenceStatus.Invalid, "Grammar level must be exactly medium or high.");
            else _values[LegacyPreferenceId.GrammarLevel] = _scalarValues[level]!;
            if (!_seen.Contains(words)) AddMissing(issues, LegacyPreferenceId.GrammarCustomWords, "The legacy grammar custom-word list is missing or not an array.");
            else if (!_arrays.Contains(words) || _invalidCustomWords.Count != 0) AddIssue(issues, LegacyPreferenceId.GrammarCustomWords, LegacyPreferenceStatus.Invalid, "Grammar custom words must be an array of strings.", _invalidCustomWords.Count);
            else { var serialized = JsonSerializer.Serialize(_customWords); if (StrictUtf8.GetByteCount(serialized) > GrammarSettingsCodec.MaximumSerializedCustomWordsBytes) AddIssue(issues, LegacyPreferenceId.GrammarCustomWords, LegacyPreferenceStatus.Invalid, "Grammar custom words exceed the supported size.", _customWords.Count); else _values[LegacyPreferenceId.GrammarCustomWords] = serialized; }
            if (!_seen.Contains(enabled)) AddMissing(issues, LegacyPreferenceId.GrammarEnabled, "The legacy grammar enabled flag is missing or not a boolean.");
            else if (!_seen.Contains(enabled + ":bool")) AddIssue(issues, LegacyPreferenceId.GrammarEnabled, LegacyPreferenceStatus.Invalid, "The legacy grammar enabled flag must be boolean.");
            else { _values[LegacyPreferenceId.GrammarEnabled] = _scalarValues[enabled]!; if (_scalarValues[enabled] == "true") AddIssue(issues, LegacyPreferenceId.GrammarEnabled, LegacyPreferenceStatus.RequiresNativeEnable, "Native grammar remains disabled; enable it from native grammar controls."); }
        }

        private void FinishVad(ICollection<LegacyPreferenceIssue> issues)
        {
            if (_seen.Contains("vad") && !_objects.Contains("vad")) { AddIssue(issues, LegacyPreferenceId.VadEnabled, LegacyPreferenceStatus.Invalid, "The legacy VAD section must be an object."); AddIssue(issues, LegacyPreferenceId.VadTrailingSilence, LegacyPreferenceStatus.Invalid, "The legacy VAD section must be an object."); return; }
            if (!_objects.Contains("vad")) { AddMissing(issues, LegacyPreferenceId.VadEnabled, "The legacy VAD section is missing."); AddMissing(issues, LegacyPreferenceId.VadTrailingSilence, "The legacy VAD section is missing."); return; }
            const string enabled = "vad.enabled", silence = "vad.silence_threshold_ms";
            if (!_seen.Contains(enabled)) AddMissing(issues, LegacyPreferenceId.VadEnabled, "The legacy VAD enabled flag is missing or not a boolean.");
            else if (!_seen.Contains(enabled + ":bool")) AddIssue(issues, LegacyPreferenceId.VadEnabled, LegacyPreferenceStatus.Invalid, "The legacy VAD enabled flag must be boolean."); else _values[LegacyPreferenceId.VadEnabled] = _scalarValues[enabled]!;
            if (!_seen.Contains(silence) || !_seen.Contains(silence + ":number") || !TryInteger(_scalarValues[silence] ?? "", out var milliseconds) || milliseconds is < 200 or > 10_000) AddIssue(issues, LegacyPreferenceId.VadTrailingSilence, LegacyPreferenceStatus.Invalid, "VAD silence threshold must be an integer from 200 through 10000 milliseconds.");
            else _values[LegacyPreferenceId.VadTrailingSilence] = milliseconds.ToString(CultureInfo.InvariantCulture);
        }

        private static string Join(string path, string name) => path.Length == 0 ? name : path + "." + name;
    }

    /// <summary>Parses the separately stored JSON string used by the legacy license row.</summary>
    internal static (string? Code, LegacyPreferenceIssue? Issue) ParseLicense(string? raw)
    {
        if (raw is null) return (null, new(LegacyPreferenceId.SavedLicense, LegacyPreferenceStatus.Missing, "The saved legacy license is missing."));
        if (!TryGetUtf8Bytes(raw, MaximumLicenseBytes, out var bytes, out var error))
            return (null, new(LegacyPreferenceId.SavedLicense, LegacyPreferenceStatus.Invalid, error!));
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 2
            });
            if (document.RootElement.ValueKind != JsonValueKind.String)
                return (null, new(LegacyPreferenceId.SavedLicense, LegacyPreferenceStatus.Invalid, "The saved legacy license is not a JSON string."));
            var code = document.RootElement.GetString();
            if (code is null || code.Length is 0 or > NativeLicenseStore.MaxCodeUtf16CodeUnits || code.IndexOf('\0') >= 0)
                return (null, new(LegacyPreferenceId.SavedLicense, LegacyPreferenceStatus.Invalid, "The saved legacy license code is outside the supported bounds."));
            GrammarSettingsCodec.ValidateUtf16(code);
            return (code, null);
        }
        catch (Exception exception) when (exception is JsonException or DecoderFallbackException or GrammarValidationException)
        {
            return (null, new(LegacyPreferenceId.SavedLicense, LegacyPreferenceStatus.Invalid, "The saved legacy license is malformed."));
        }
    }

    private static bool TryGetUtf8Bytes(string value, int maximum, out byte[] bytes, out string? error)
    {
        bytes = []; error = null;
        try { bytes = StrictUtf8.GetBytes(value); }
        catch (EncoderFallbackException) { error = "The legacy value contains invalid UTF-16."; return false; }
        if (bytes.Length > maximum) { error = "The legacy value exceeds its bounded size."; return false; }
        return true;
    }
    private static readonly (LegacyUnsupportedCategory Category, LegacyUnsupportedReason Reason, string[] Paths)[] UnsupportedPaths =
    [
        (LegacyUnsupportedCategory.HistoryArchiving, LegacyUnsupportedReason.HistoryPrivacy,
            ["dictation.privacy_mode", "storage.save_transcripts", "clipboard.persist_history", "clipboard.max_history", "storage.auto_archive_days"]),
        (LegacyUnsupportedCategory.ModelProvider, LegacyUnsupportedReason.ProviderModelLanguage,
            ["transcription.language", "transcription.model_size", "transcription.device", "transcription.fallback_device", "models.active_model_id", "models.performance_mode", "models.models_dir", "models.manifest_url", "models.auto_check_updates"]),
        (LegacyUnsupportedCategory.Microphone, LegacyUnsupportedReason.AudioDevice,
            ["audio.input_device", "audio.microphone_sensitivity"]),
        (LegacyUnsupportedCategory.ContentLocations, LegacyUnsupportedReason.ContentRootOrVault,
            ["storage.content_root", "obsidian.vault_path", "emoji_images.image_folder", "models.models_dir", "record.file_path"]),
        (LegacyUnsupportedCategory.StartupAndIntegrations, LegacyUnsupportedReason.StartupOrIntegration,
            ["start_minimized", "start_on_boot", "show_in_taskbar", "obsidian", "local_api", "cloud_ai", "macros", "action_mode", "sms", "navigation", "productivity", "selection_box", "clipboard.monitoring", "voice_intelligence"]),
        (LegacyUnsupportedCategory.InputAndProcessing, LegacyUnsupportedReason.OtherInputProcessing,
            ["hotkeys.clipboard", "always_listening", "dictation.auto_paste", "dictation.output_mode", "dictation.minimum_duration", "dictation.beep", "vad.aggressiveness", "vad.force_stop", "suppression.rules", "vocabulary.learning", "wake.enabled", "insertion.enabled"]),
        (LegacyUnsupportedCategory.LicenseSidecar, LegacyUnsupportedReason.LicenseSidecar, [])
    ];

    private static IReadOnlyCollection<LegacyUnsupportedPreferenceSummary> BuildUnsupportedSummaries(
        IReadOnlySet<string> seen, IReadOnlySet<LegacyUnsupportedCategory> inspected)
    {
        return UnsupportedPaths
            .GroupBy(static item => (item.Category, item.Reason))
            .Select(group =>
            {
                var isInspected = inspected.Contains(group.Key.Category);
                if (group.Key.Category == LegacyUnsupportedCategory.LicenseSidecar)
                    return new LegacyUnsupportedPreferenceSummary(group.Key.Category, group.Key.Reason,
                        LegacyUnsupportedInspectionStatus.NotInspected, 0);
                var count = isInspected
                    ? Math.Min(64, group.SelectMany(static item => item.Paths).Count(seen.Contains))
                    : 0;
                return new LegacyUnsupportedPreferenceSummary(
                    group.Key.Category, group.Key.Reason,
                    isInspected
                        ? count == 0 ? LegacyUnsupportedInspectionStatus.Absent : LegacyUnsupportedInspectionStatus.Present
                        : LegacyUnsupportedInspectionStatus.NotInspected,
                    count);
            }).ToArray();
    }

    private static IReadOnlyCollection<LegacyUnsupportedPreferenceSummary> UninspectedSummaries() =>
        BuildUnsupportedSummaries(new HashSet<string>(StringComparer.Ordinal), new HashSet<LegacyUnsupportedCategory>());

    private static LegacyPreferencesParseResult InvalidContainer(string error, IReadOnlySet<LegacyUnsupportedCategory>? inspected = null) =>
        new(new Dictionary<LegacyPreferenceId, string>(), [], [new(LegacyPreferenceId.Container, LegacyPreferenceStatus.Invalid, error)], 0,
            inspected is null ? UninspectedSummaries() : BuildUnsupportedSummaries(new HashSet<string>(StringComparer.Ordinal), inspected));
    private static LegacyPreferencesParseResult MissingResult(LegacyPreferenceId id, string error, IReadOnlySet<LegacyUnsupportedCategory>? inspected = null) =>
        new(new Dictionary<LegacyPreferenceId, string>(), [], [new(id, LegacyPreferenceStatus.Missing, error)], 0,
            inspected is null ? UninspectedSummaries() : BuildUnsupportedSummaries(new HashSet<string>(StringComparer.Ordinal), inspected));
    private static void AddMissing(ICollection<LegacyPreferenceIssue> issues, LegacyPreferenceId id, string reason) => AddIssue(issues, id, LegacyPreferenceStatus.Missing, reason);
    private static void AddIssue(ICollection<LegacyPreferenceIssue> issues, LegacyPreferenceId id, LegacyPreferenceStatus status, string reason, int? count = null) => issues.Add(new(id, status, reason, count));
}
