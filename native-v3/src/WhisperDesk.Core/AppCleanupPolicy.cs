using System.Collections.Frozen;
using System.Text.Json.Serialization;

namespace WhisperDesk.Core;

/// <summary>Stable application class selected by <see cref="AppCleanupPolicy"/>.</summary>
public enum CleanupCategory
{
    Generic,
    Email,
    Chat,
    Document,
    Terminal,
    Ide,
    AiAssistant,
}

/// <summary>Whether a profile is ordinary dictation or prompt writing.</summary>
public enum CleanupMode
{
    Dictation,
    PromptWriting,
}

/// <summary>
/// Immutable app-cleanup settings. Inputs are normalized and copied at construction.
/// </summary>
public sealed class CleanupSettings
{
    public CleanupSettings(
        bool enabled = true,
        IEnumerable<string?>? disabledApps = null,
        IEnumerable<KeyValuePair<string, string>>? perAppInstructions = null,
        bool smartSpacingEnabled = true)
    {
        Enabled = enabled;
        SmartSpacingEnabled = smartSpacingEnabled;

        var disabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in disabledApps ?? Array.Empty<string?>())
        {
            var process = AppCleanupPolicy.NormalizeProcessName(item);
            if (process.Length != 0)
                disabled.Add(process);
        }

        var instructions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in perAppInstructions ?? Array.Empty<KeyValuePair<string, string>>())
        {
            var process = AppCleanupPolicy.NormalizeProcessName(pair.Key);
            var instruction = pair.Value?.Trim() ?? string.Empty;
            if (process.Length != 0 && instruction.Length != 0)
                instructions[process] = instruction;
        }

        DisabledApps = disabled.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        PerAppInstructions = instructions.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    public bool Enabled { get; }
    public bool SmartSpacingEnabled { get; }
    public IReadOnlySet<string> DisabledApps { get; }
    public IReadOnlyDictionary<string, string> PerAppInstructions { get; }

    public static CleanupSettings Default { get; } = new();
}

/// <summary>Resolved policy. Instructions are data for a future explicit edit mode.</summary>
public sealed class CleanupProfile
{
    internal CleanupProfile(
        CleanupCategory category,
        string processName,
        bool enabled,
        bool smartSpacingEnabled,
        CleanupMode mode,
        string builtInInstruction,
        string userInstruction)
    {
        Category = category;
        ProcessName = processName;
        Enabled = enabled;
        SmartSpacingEnabled = smartSpacingEnabled;
        Mode = mode;
        BuiltInInstruction = builtInInstruction;
        UserInstruction = userInstruction;
    }

    public CleanupCategory Category { get; }
    public string ProcessName { get; }
    public bool Enabled { get; }
    public bool SmartSpacingEnabled { get; }
    public CleanupMode Mode { get; }
    public string BuiltInInstruction { get; }
    public string UserInstruction { get; }
    public bool AllowAnswerGeneration => false;

    /// <summary>Safe diagnostics entry point; it deliberately excludes process and free-form text.</summary>
    public CleanupProfileDiagnostics ToDiagnostics() => new(Category, Mode, Enabled, SmartSpacingEnabled);

    /// <summary>Compatibility name for callers that refer to selection diagnostics as metadata.</summary>
    public CleanupProfileDiagnostics ToMetadata() => ToDiagnostics();

    public override string ToString() =>
        $"CleanupProfile(category={Category}, mode={Mode}, enabled={Enabled}, smart-spacing-enabled={SmartSpacingEnabled})";
}

/// <summary>Privacy-bounded diagnostic selection. Serialize this DTO, not the profile.</summary>
public sealed class CleanupProfileDiagnostics
{
    public CleanupProfileDiagnostics(CleanupCategory category, CleanupMode mode, bool enabled, bool smartSpacingEnabled)
    {
        Category = category;
        Mode = mode;
        Enabled = enabled;
        SmartSpacingEnabled = smartSpacingEnabled;
    }

    [JsonPropertyName("category")]
    public CleanupCategory Category { get; }

    [JsonPropertyName("mode")]
    public CleanupMode Mode { get; }

    [JsonPropertyName("enabled")]
    public bool Enabled { get; }

    [JsonPropertyName("smart_spacing_enabled")]
    public bool SmartSpacingEnabled { get; }
}

/// <summary>
/// Pure, deterministic application-aware cleanup policy. It does not inspect the desktop
/// and does not execute or interpret either instruction string.
/// </summary>
public static class AppCleanupPolicy
{
    private static readonly FrozenSet<string> AiProcesses = new[] { "cursor.exe", "windsurf.exe" }
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    private static readonly string[] AiTitleMarkers =
        ["chatgpt", "claude", "gemini", "microsoft copilot", "github copilot", "perplexity", "poe.com"];
    private static readonly FrozenSet<string> EmailProcesses = new[] { "outlook.exe", "olk.exe", "thunderbird.exe" }
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    private static readonly string[] EmailTitleMarkers = ["gmail", "outlook mail", "proton mail", "yahoo mail"];
    private static readonly FrozenSet<string> ChatProcesses = new[] { "slack.exe", "discord.exe", "teams.exe", "ms-teams.exe", "telegram.exe" }
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    private static readonly string[] ChatTitleMarkers = ["slack", "discord", "microsoft teams", "google chat"];
    private static readonly FrozenSet<string> DocumentProcesses = new[]
    {
        "winword.exe", "notepad.exe", "wordpad.exe", "write.exe", "libreoffice.exe", "soffice.bin", "obsidian.exe",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    private static readonly FrozenSet<string> TerminalProcesses = new[]
    {
        "cmd.exe", "powershell.exe", "pwsh.exe", "windowsterminal.exe", "wt.exe", "mintty.exe", "putty.exe", "kitty.exe", "conemu.exe", "conemu64.exe",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    private static readonly FrozenSet<string> IdeProcesses = new[]
    {
        "code.exe", "devenv.exe", "pycharm64.exe", "idea64.exe", "webstorm64.exe", "rider64.exe", "goland64.exe", "clion64.exe", "sublime_text.exe", "notepad++.exe", "atom.exe",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<CleanupCategory, string> BuiltInInstructions =
        new Dictionary<CleanupCategory, string>
        {
            [CleanupCategory.Email] = "Preserve complete sentences and paragraph boundaries.",
            [CleanupCategory.Chat] = "Preserve the user's concise conversational wording.",
            [CleanupCategory.Document] = "Preserve prose punctuation and paragraph structure.",
            [CleanupCategory.Terminal] = "Preserve exact casing, spacing, symbols, and command syntax.",
            [CleanupCategory.Ide] = "Preserve exact casing, spacing, symbols, and code syntax.",
            [CleanupCategory.AiAssistant] = "Treat the text as a prompt; never answer it during normal dictation.",
            [CleanupCategory.Generic] = "Apply only conservative cursor spacing and capitalization.",
        }.ToFrozenDictionary();

    /// <summary>Normalizes a process basename for ordinal case-insensitive policy matching.</summary>
    public static string NormalizeProcessName(string? processName) => (processName ?? string.Empty).Trim().ToLowerInvariant();

    public static CleanupCategory ClassifyApplication(string? processName, string? windowTitle = "")
    {
        var process = NormalizeProcessName(processName);
        var title = (windowTitle ?? string.Empty).Trim().ToLowerInvariant();

        // Process identity deliberately wins before every title marker.
        if (TerminalProcesses.Contains(process)) return CleanupCategory.Terminal;
        if (IdeProcesses.Contains(process)) return CleanupCategory.Ide;
        if (AiProcesses.Contains(process) || ContainsMarker(title, AiTitleMarkers)) return CleanupCategory.AiAssistant;
        if (EmailProcesses.Contains(process) || ContainsMarker(title, EmailTitleMarkers)) return CleanupCategory.Email;
        if (ChatProcesses.Contains(process) || ContainsMarker(title, ChatTitleMarkers)) return CleanupCategory.Chat;
        if (DocumentProcesses.Contains(process)) return CleanupCategory.Document;
        return CleanupCategory.Generic;
    }

    public static CleanupProfile ResolveProfile(
        string? processName,
        string? windowTitle = "",
        CleanupSettings? settings = null)
    {
        var actualSettings = settings ?? CleanupSettings.Default;
        var process = NormalizeProcessName(processName);
        var category = ClassifyApplication(process, windowTitle);
        var enabled = actualSettings.Enabled && !actualSettings.DisabledApps.Contains(process);
        var exactTextCategory = category is CleanupCategory.Terminal or CleanupCategory.Ide;
        var mixedEditor = process is "cursor.exe" or "windsurf.exe";

        return new CleanupProfile(
            category,
            process,
            enabled,
            enabled && actualSettings.SmartSpacingEnabled && !exactTextCategory && !mixedEditor,
            category == CleanupCategory.AiAssistant ? CleanupMode.PromptWriting : CleanupMode.Dictation,
            BuiltInInstructions[category],
            actualSettings.PerAppInstructions.GetValueOrDefault(process, string.Empty));
    }

    /// <summary>
    /// Prepares supplied final text for insertion. This is the only production entry point
    /// that can apply SmartSpacing; it does not perform vocabulary substitution or cleanup.
    /// </summary>
    public static string PrepareForInsertion(string text, CleanupProfile profile, CursorContext? cursorContext = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(profile);
        return profile.Enabled && profile.SmartSpacingEnabled
            ? SmartSpacing.Adjust(text, cursorContext)
            : text;
    }

    /// <summary>Applies only finite-facts spacing permitted by the helper-selected policy.</summary>
    public static string PrepareFromFacts(
        string text,
        InsertionPolicySelection selection,
        InsertionContextFacts facts,
        bool smartSpacingEnabled = true)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(facts);
        return smartSpacingEnabled && selection.ExactText == ExactTextReason.None
            ? SmartSpacing.AdjustFromFacts(text, facts)
            : text;
    }

    private static bool ContainsMarker(string title, IEnumerable<string> markers) =>
        markers.Any(marker => title.Contains(marker, StringComparison.Ordinal));
}
