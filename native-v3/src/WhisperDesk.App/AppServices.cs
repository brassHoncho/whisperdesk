using System.Text.Json;
using System.Text.RegularExpressions;
using WhisperDesk.Core;

namespace WhisperDesk_App;

internal sealed record ProviderConfigurationSnapshot(string Runtime, string Model, string Hash, string ProviderKind);

internal static class AppConfiguration
{
    public const string VerifiedNemoHash = "d9a01898d2a611c8764e23a1c2f45e70bbd5a425dc4de93692ac951dd603812d";
    public static async Task<(LocalCliProvider? Provider, string? Error)> CreateProviderAsync(NativeStore store)
    {
        var values = await store.GetSettingsAsync(["runtime", "model", "hash", "provider"]);
        return CreateProvider(new(values["runtime"] ?? "", values["model"] ?? "", values["hash"] ?? "", values["provider"] ?? "Nemo"));
    }

    public static (LocalCliProvider? Provider, string? Error) CreateProvider(ProviderConfigurationSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot.Runtime) || !File.Exists(snapshot.Runtime)) return (null, "Choose an existing local runtime executable in Settings.");
        if (string.IsNullOrWhiteSpace(snapshot.Model) || !File.Exists(snapshot.Model)) return (null, "Choose an existing local model file in Settings.");
        if (string.IsNullOrWhiteSpace(snapshot.Hash) || !Regex.IsMatch(snapshot.Hash, "^[0-9a-fA-F]{64}$")) return (null, "Enter the model's verified 64-character SHA-256 in Settings.");
        var kind = snapshot.ProviderKind == "WhisperCpp" ? LocalCliKind.WhisperCpp : LocalCliKind.Nemo;
        return (new LocalCliProvider(kind, new(snapshot.Runtime, snapshot.Model, snapshot.Hash, Math.Max(1, Environment.ProcessorCount / 2))), null);
    }

    public static async Task<string> ApplyVocabularyAsync(NativeStore store, string text)
    {
        var entries = await store.ListVocabularyAsync("general");
        foreach (var entry in entries.OrderByDescending(x => x.Spoken.Length))
            text = Regex.Replace(text, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(entry.Spoken)}(?![\p{{L}}\p{{N}}])", _ => entry.Replacement, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return text;
    }
}

internal static class SmokeRunner
{
    public static async Task<int> WriteArgumentFailureAsync(SmokeParseResult parsed)
    {
        if (parsed.SafeResultPath is not null && !File.Exists(parsed.SafeResultPath))
            try { Directory.CreateDirectory(Path.GetDirectoryName(parsed.SafeResultPath)!); await WriteNewAsync(parsed.SafeResultPath, new { success = false, error = parsed.Error }); } catch { }
        return 1;
    }

    public static async Task<int> RunAsync(SmokeOptions options)
    {
        try
        {
            var paths = new AppPaths(options.DataRoot); var store = new NativeStore(paths); await store.InitializeAsync();
            await DiscoverDevelopmentDefaultsAsync(store);
            var (provider, error) = await AppConfiguration.CreateProviderAsync(store); if (provider is null) throw new InvalidOperationException(error);
            var sessions = new SessionCoordinator(); sessions.StartRecording();
            var result = await sessions.StopAndTranscribeAsync(options.Wav, provider) ?? throw new InvalidOperationException("Transcription was cancelled.");
            var text = await AppConfiguration.ApplyVocabularyAsync(store, result.Text);
            await store.AddTranscriptAsync(new(result.SessionId.ToString("D"), text, DateTimeOffset.UtcNow, result.ProviderId));
            var loaded = (await store.ListTranscriptsAsync(limit: 1)).Single(x => x.Id == result.SessionId.ToString("D"));
            Directory.CreateDirectory(Path.GetDirectoryName(options.Result)!);
            await WriteNewAsync(options.Result, new { success = true, text = loaded.Text });
            return 0;
        }
        catch (Exception ex)
        {
            try { Directory.CreateDirectory(Path.GetDirectoryName(options.Result)!); if (!File.Exists(options.Result)) await WriteNewAsync(options.Result, new { success = false, error = ex.Message }); } catch { }
            return 1;
        }
    }
    private static async Task DiscoverDevelopmentDefaultsAsync(NativeStore store)
    {
        var existing = await store.GetSettingsAsync(RecorderConfiguration.Keys);
        if (!RuntimeSetupPolicy.IsUnconfigured(existing)) return;
        var cursor = new DirectoryInfo(AppContext.BaseDirectory);
        while (cursor is not null)
        {
            var protocol = Path.Combine(cursor.FullName, "native-v3", "docs", "ENGINE_PROTOCOL.md");
            var runtime = Path.Combine(cursor.FullName, ".tools", "nemo-cpu", "bin", "nemo-speech.exe");
            var model = Path.Combine(cursor.FullName, ".tools", "models", "nemotron-speech-streaming-en-0.6b.q8_0.gguf");
            if (File.Exists(protocol) && File.Exists(runtime) && File.Exists(model))
            {
                await store.SetSettingsAsync(new Dictionary<string, string>
                {
                    ["runtime"] = runtime, ["model"] = model,
                    ["hash"] = AppConfiguration.VerifiedNemoHash, ["provider"] = "Nemo"
                });
                return;
            }
            cursor = cursor.Parent;
        }
    }
    private static async Task WriteNewAsync(string path, object payload)
    {
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(stream, payload);
    }
}
