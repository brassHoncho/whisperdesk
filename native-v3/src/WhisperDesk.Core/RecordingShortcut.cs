namespace WhisperDesk.Core;

[Flags]
public enum RecordingShortcutModifiers
{
    None = 0,
    Alt = 0x0001,
    Control = 0x0002,
    Shift = 0x0004
}

public enum RecordingShortcutMode
{
    Toggle,
    Hold
}

public sealed record RecordingShortcutChord
{
    private static readonly IReadOnlyDictionary<string, (int VirtualKey, string Display)> NamedKeys =
        new Dictionary<string, (int, string)>(StringComparer.OrdinalIgnoreCase)
        {
            ["Space"] = (0x20, "Space"), ["Left"] = (0x25, "Left"), ["Up"] = (0x26, "Up"),
            ["Right"] = (0x27, "Right"), ["Down"] = (0x28, "Down"), ["Home"] = (0x24, "Home"),
            ["End"] = (0x23, "End"), ["PageUp"] = (0x21, "PageUp"), ["PageDown"] = (0x22, "PageDown"),
            ["Insert"] = (0x2D, "Insert"), ["Delete"] = (0x2E, "Delete")
        };

    public RecordingShortcutModifiers Modifiers { get; }
    public int VirtualKey { get; }
    public string Display { get; }

    private RecordingShortcutChord(RecordingShortcutModifiers modifiers, int virtualKey, string keyDisplay)
    {
        Modifiers = modifiers;
        VirtualKey = virtualKey;
        Display = string.Concat(
            modifiers.HasFlag(RecordingShortcutModifiers.Control) ? "Ctrl+" : "",
            modifiers.HasFlag(RecordingShortcutModifiers.Alt) ? "Alt+" : "",
            modifiers.HasFlag(RecordingShortcutModifiers.Shift) ? "Shift+" : "",
            keyDisplay);
    }

    public static RecordingShortcutChord Parse(string text)
    {
        if (!TryParse(text, out var chord, out var error)) throw new FormatException(error);
        return chord!;
    }

    public static bool TryParse(string? text, out RecordingShortcutChord? chord, out string? error)
    {
        chord = null;
        error = null;
        if (string.IsNullOrWhiteSpace(text)) return Fail("Enter F9 or a shortcut such as Ctrl+Alt+Space.", out error);
        var tokens = text.Split('+').Select(static token => token.Trim()).ToArray();
        if (tokens.Any(static token => token.Length == 0))
            return Fail("Enter F9 or modifiers joined to one key, for example Ctrl+Right.", out error);
        if (tokens.Any(static token => token.Any(static character => character > 0x7f)))
            return Fail("Recording shortcut names use ASCII letters and digits only.", out error);

        // Bare function keys are useful when no modifier chord is available.
        // Keep bare character/navigation keys out of the global registration
        // path, and retain F12's Windows debugger reservation.
        if (tokens.Length == 1)
        {
            if (!TryParseKey(tokens[0], out var bareKey, out var bareDisplay) || bareKey is < 0x70 or > 0x87)
                return Fail("A shortcut without Ctrl or Alt must be a function key (except F12).", out error);
            chord = new(RecordingShortcutModifiers.None, bareKey, bareDisplay);
            return true;
        }

        var modifiers = RecordingShortcutModifiers.None;
        for (var index = 0; index < tokens.Length - 1; index++)
        {
            var modifier = tokens[index].ToUpperInvariant() switch
            {
                "CTRL" => RecordingShortcutModifiers.Control,
                "ALT" => RecordingShortcutModifiers.Alt,
                "SHIFT" => RecordingShortcutModifiers.Shift,
                _ => RecordingShortcutModifiers.None
            };
            if (modifier == RecordingShortcutModifiers.None)
                return Fail("Shortcut modifiers may only be Ctrl, Alt, or Shift.", out error);
            if ((modifiers & modifier) != 0)
                return Fail("Each shortcut modifier may appear only once.", out error);
            modifiers |= modifier;
        }

        if ((modifiers & (RecordingShortcutModifiers.Control | RecordingShortcutModifiers.Alt)) == 0)
            return Fail("A recording shortcut must include Ctrl or Alt.", out error);
        if (!TryParseKey(tokens[^1], out var virtualKey, out var keyDisplay))
            return Fail("Choose one supported letter, number, named key, or function key (except F12).", out error);
        if (virtualKey == 0x2E && modifiers.HasFlag(RecordingShortcutModifiers.Control) && modifiers.HasFlag(RecordingShortcutModifiers.Alt))
            return Fail("Ctrl+Alt+Delete is reserved by Windows and cannot be used.", out error);

        chord = new(modifiers, virtualKey, keyDisplay);
        return true;
    }

    public static bool TryFromKey(RecordingShortcutModifiers modifiers, int virtualKey,
        out RecordingShortcutChord? chord, out string? error)
    {
        chord = null;
        error = null;
        const RecordingShortcutModifiers supported = RecordingShortcutModifiers.Alt |
            RecordingShortcutModifiers.Control | RecordingShortcutModifiers.Shift;
        if ((modifiers & ~supported) != 0)
            return Fail("Shortcut modifiers may only be Ctrl, Alt, or Shift.", out error);
        if (!TryGetKeyDisplay(virtualKey, out var keyDisplay))
            return Fail("Choose one supported letter, number, named key, or function key (except F12).", out error);

        var tokens = new List<string>(4);
        if (modifiers.HasFlag(RecordingShortcutModifiers.Control)) tokens.Add("Ctrl");
        if (modifiers.HasFlag(RecordingShortcutModifiers.Alt)) tokens.Add("Alt");
        if (modifiers.HasFlag(RecordingShortcutModifiers.Shift)) tokens.Add("Shift");
        tokens.Add(keyDisplay);
        return TryParse(string.Join('+', tokens), out chord, out error);
    }

    private static bool TryParseKey(string token, out int virtualKey, out string display)
    {
        virtualKey = 0;
        display = "";
        if (token.Length == 1)
        {
            var key = char.ToUpperInvariant(token[0]);
            if (key is >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                virtualKey = key;
                display = key.ToString();
                return true;
            }
            return false;
        }
        if (NamedKeys.TryGetValue(token, out var named))
        {
            virtualKey = named.VirtualKey;
            display = named.Display;
            return true;
        }
        if (token.Length is >= 2 and <= 3 && (token[0] is 'F' or 'f') &&
            int.TryParse(token.AsSpan(1), out var function) && function is >= 1 and <= 24 && function != 12 &&
            string.Equals(token, $"F{function}", StringComparison.OrdinalIgnoreCase))
        {
            virtualKey = 0x70 + function - 1;
            display = $"F{function}";
            return true;
        }
        return false;
    }

    private static bool TryGetKeyDisplay(int virtualKey, out string display)
    {
        display = "";
        if (virtualKey is >= 'A' and <= 'Z')
        {
            display = char.ToUpperInvariant((char)virtualKey).ToString();
            return true;
        }
        if (virtualKey is >= '0' and <= '9')
        {
            display = ((char)virtualKey).ToString();
            return true;
        }
        foreach (var key in NamedKeys.Values)
        {
            if (key.VirtualKey == virtualKey)
            {
                display = key.Display;
                return true;
            }
        }
        if (virtualKey is >= 0x70 and <= 0x87)
        {
            var function = virtualKey - 0x70 + 1;
            if (function != 12)
            {
                display = $"F{function}";
                return true;
            }
        }
        return false;
    }

    private static bool Fail(string message, out string? error)
    {
        error = message;
        return false;
    }
}

public sealed record RecordingShortcutSettings(bool Enabled, RecordingShortcutChord Chord, RecordingShortcutMode Mode)
{
    public const string EnabledKey = "hotkey_enabled";
    public const string ChordKey = "hotkey_chord";
    public const string ModeKey = "hotkey_mode";
    public static readonly IReadOnlyCollection<string> Keys = Array.AsReadOnly([EnabledKey, ChordKey, ModeKey]);
    public static RecordingShortcutSettings Default { get; } = new(true, RecordingShortcutChord.Parse("Ctrl+Alt+Space"), RecordingShortcutMode.Toggle);

    public static RecordingShortcutSettingsLoad FromSettings(IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var enabledText = values.TryGetValue(EnabledKey, out var savedEnabled) ? savedEnabled : null;
        var chordText = values.TryGetValue(ChordKey, out var savedChord) ? savedChord : null;
        var modeText = values.TryGetValue(ModeKey, out var savedMode) ? savedMode : null;
        var enabled = enabledText is null ? true : enabledText switch { "true" => true, "false" => false, _ => false };
        var enabledValid = enabledText is null or "true" or "false";
        string? chordError = null;
        var chordValid = RecordingShortcutChord.TryParse(chordText ?? Default.Chord.Display, out var chord, out chordError);
        chord ??= Default.Chord;
        var modeValid = modeText is null or "toggle" or "hold";
        var mode = modeText == "hold" ? RecordingShortcutMode.Hold : RecordingShortcutMode.Toggle;

        if (enabledValid && chordValid && modeValid) return new(new(enabled, chord, mode), true, null);
        var detail = !enabledValid ? "enabled must be true or false"
            : !chordValid ? chordError ?? "the chord is invalid"
            : "mode must be toggle or hold";
        return new(new(false, chord, mode), false, $"The saved recording shortcut is invalid ({detail}). Correct it and choose Save shortcut.");
    }

    public IReadOnlyDictionary<string, string> ToSettings() => new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [EnabledKey] = Enabled ? "true" : "false",
        [ChordKey] = Chord.Display,
        [ModeKey] = Mode == RecordingShortcutMode.Toggle ? "toggle" : "hold"
    };
}

public sealed record RecordingShortcutSettingsLoad(RecordingShortcutSettings Settings, bool IsValid, string? Error);
