using System.Text.Json;
using WhisperDesk.Core;
using WhisperDesk_App;

return await GrammarAppSmoke.RunAsync(args);

internal static class GrammarAppSmoke
{
    public static async Task<int> RunAsync(string[] args)
    {
        var receipt = new Receipt();
        GrammarInsertionAppFlow? flow = null;
        string? runtimeRoot = null;
        try
        {
            if (args.Length is not (2 or 3) || args[0] != "--private-root" ||
                !Path.IsPathFullyQualified(args[1]) ||
                (args.Length == 3 && args[2] != "--expect-unavailable")) throw new ArgumentException();
            var root = Path.GetFullPath(args[1]);
            if (Directory.Exists(root) || File.Exists(root)) throw new ArgumentException();
            receipt.ArgumentsValid = true;
            receipt.ExpectUnavailable = args.Length == 3;
            var paths = new AppPaths(root);
            runtimeRoot = Path.Combine(paths.Data, "GrammarRuntime");
            var executable = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Runtime", "grammar", "harper-ls.exe"));
            var manifest = new HarperArtifactManifest(executable, HarperArtifactManifest.PinnedVersion,
                HarperArtifactManifest.PinnedExecutableSize, HarperArtifactManifest.PinnedExecutableSha256);
            receipt.ArtifactVerified = manifest.Verify().IsValid;

            if (receipt.ArtifactVerified == receipt.ExpectUnavailable)
                receipt.Failure = "artifact-did-not-match-expected-availability";
            else
            {
                // No settings descriptor is ever returned, so this factory cannot launch an insertion helper.
                flow = GrammarInsertionAppFlow.CreateEngineeringPreview(paths, _ => null, () => true,
                    grammarActivationEnabled: true);
                flow.LoadSettings(new Dictionary<string, string?>(), []);
                using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await flow.InitializeAsync(0x20, cancellation.Token);
                receipt.FreshDefaultRejected = !flow.EngineeringTargetStartReady;
                receipt.FreshDefaultEpochCount = CountEpochs(runtimeRoot);

                var off = await flow.SaveSettingsAsync(new(false, GrammarLevel.Medium, []),
                    (_, _) => Task.CompletedTask, cancellation.Token);
                receipt.OffSaved = off.State == GrammarAppSaveState.Saved;
                receipt.OffReady = flow.EngineeringGrammarOffReady && flow.EngineeringTargetStartReady;
                receipt.OffEpochCount = CountEpochs(runtimeRoot);

                var started = TimeProvider.System.GetTimestamp();
                var on = await flow.SaveSettingsAsync(new(true, GrammarLevel.Medium, []),
                    (_, _) => Task.CompletedTask, cancellation.Token);
                receipt.OnPreparationMilliseconds = TimeProvider.System.GetElapsedTime(started).TotalMilliseconds;
                receipt.OnSaved = on.State == GrammarAppSaveState.Saved;
                receipt.OnReadyWithoutAdapter = flow.EngineeringTargetStartReady;
                receipt.OnEpochCount = CountEpochs(runtimeRoot);
                receipt.NoAdapterCaptureRefused = flow.BeginCapture(RecorderVadStartSource.Toggle, "en") is null;
                receipt.InsertionDisplay = flow.Status.Display.ToString();
            }
        }
        catch (Exception error)
        {
            receipt.Failure = receipt.ArgumentsValid ? "harness-exception" : "invalid-arguments";
            receipt.ExceptionType = error.GetType().Name;
        }
        finally
        {
            if (flow is not null)
            {
                try
                {
                    var cleanup = await flow.BeginShutdown();
                    receipt.CleanupState = cleanup.State.ToString();
                    receipt.RetainedEpochCount = cleanup.RetainedEpochCount;
                    receipt.RemainingEpochCount = CountEpochs(runtimeRoot!);
                    receipt.CleanupComplete = cleanup.State == GrammarRuntimeCleanupState.Complete &&
                        cleanup.RetainedEpochCount == 0 && receipt.RemainingEpochCount == 0;
                }
                catch (Exception error)
                {
                    receipt.CleanupState = "InspectionOrDisposalFailed";
                    receipt.ExceptionType ??= error.GetType().Name;
                }
            }
        }
        receipt.Passed = receipt.Failure is null && receipt.FreshDefaultRejected &&
            receipt.FreshDefaultEpochCount == 0 && receipt.OffSaved && receipt.OffReady && receipt.OffEpochCount == 0 &&
            receipt.OnSaved && receipt.OnReadyWithoutAdapter == !receipt.ExpectUnavailable &&
            (receipt.ExpectUnavailable ? receipt.OnEpochCount == 0 : receipt.OnEpochCount == 1) &&
            receipt.NoAdapterCaptureRefused && receipt.CleanupComplete;
        Console.WriteLine(JsonSerializer.Serialize(receipt, new JsonSerializerOptions { WriteIndented = true }));
        return receipt.Passed ? 0 : receipt.ArgumentsValid ? 1 : 2;
    }

    private static int CountEpochs(string root) => Directory.Exists(root)
        ? Directory.EnumerateDirectories(root, "epoch-*", SearchOption.TopDirectoryOnly).Count() : 0;

    private sealed class Receipt
    {
        public string Schema => "whisperdesk-grammar-app-smoke-v1";
        public string ArtifactVersion => HarperArtifactManifest.PinnedVersion;
        public bool DesktopOrInsertionExercised => false;
        public bool SettingsPersistenceExercised => false;
        public bool ArgumentsValid { get; set; }
        public bool ExpectUnavailable { get; set; }
        public bool ArtifactVerified { get; set; }
        public bool FreshDefaultRejected { get; set; }
        public int? FreshDefaultEpochCount { get; set; }
        public bool OffSaved { get; set; }
        public bool OffReady { get; set; }
        public int? OffEpochCount { get; set; }
        public bool OnSaved { get; set; }
        public bool OnReadyWithoutAdapter { get; set; }
        public int? OnEpochCount { get; set; }
        public double? OnPreparationMilliseconds { get; set; }
        public bool NoAdapterCaptureRefused { get; set; }
        public string? InsertionDisplay { get; set; }
        public string? CleanupState { get; set; }
        public int? RetainedEpochCount { get; set; }
        public int? RemainingEpochCount { get; set; }
        public bool CleanupComplete { get; set; }
        public string? Failure { get; set; }
        public string? ExceptionType { get; set; }
        public bool Passed { get; set; }
    }
}
