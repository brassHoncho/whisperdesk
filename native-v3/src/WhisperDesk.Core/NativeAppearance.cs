namespace WhisperDesk.Core;

public enum AppearanceTheme { System, Light, Dark }

public sealed record NativeAppearance(AppearanceTheme Theme, bool Recognized)
{
    public const string SettingKey = "appearance.theme";
    public static NativeAppearance Read(string? value) => value switch
    {
        null or "system" => new(AppearanceTheme.System, true),
        "light" => new(AppearanceTheme.Light, true),
        "dark" => new(AppearanceTheme.Dark, true),
        _ => new(AppearanceTheme.System, false)
    };

    public static string Serialize(AppearanceTheme theme) => theme switch
    {
        AppearanceTheme.System => "system",
        AppearanceTheme.Light => "light",
        AppearanceTheme.Dark => "dark",
        _ => throw new ArgumentOutOfRangeException(nameof(theme))
    };
}
