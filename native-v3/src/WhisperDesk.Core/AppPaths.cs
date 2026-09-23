namespace WhisperDesk.Core;

public sealed class AppPaths
{
    public AppPaths(string? rootOverride = null)
    {
        Root = Path.GetFullPath(rootOverride ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WhisperDesk"));
    }

    public string Root { get; }
    public string Data => Path.Combine(Root, "Data");
    public string Models => Path.Combine(Root, "Models");
    public string Diagnostics => Path.Combine(Root, "Diagnostics");
    public string Sessions => Path.Combine(Root, "Sessions");
    public string Database => Path.Combine(Data, "native-v3.db");

    public void EnsureCreated()
    {
        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Models);
        Directory.CreateDirectory(Diagnostics);
        Directory.CreateDirectory(Sessions);
    }
}
