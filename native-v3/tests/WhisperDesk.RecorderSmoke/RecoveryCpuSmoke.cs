using System.Text.Json;
using System.Text.RegularExpressions;
using WhisperDesk.Core;

internal static class RecoveryCpuSmoke
{
    // The registration simulates a retained GPU request, not a physical GPU fault.
    // Only the subsequent CPU request runs the real native speech engine.
    internal static async Task<int> RunAsync(string[] args, bool seedOnly = false)
    {
        if (!Path.IsPathFullyQualified(args[4]) || Directory.Exists(args[4]) || File.Exists(args[4])) return 2;
        var paths = new AppPaths(args[4]);
        try
        {
            var descriptor = ModelCatalog.NemotronEnglish06BQ8Preview;
            var gpuConfiguration = new RecorderConfiguration("NemoNative", "", args[2], descriptor.Sha256,
                args[0], args[1], descriptor.ExpectedSize, 0);
            if (gpuConfiguration.Validate() is not null) throw new InvalidOperationException("Fixture configuration invalid.");
            var store = new NativeStore(paths);
            await store.InitializeAsync();
            await store.SetSettingsAsync(gpuConfiguration.Settings());
            var service = new RecoveryService(store, paths);
            var id = Guid.NewGuid();
            var created = DateTimeOffset.UtcNow;
            CaptureResult capture;
            await using (var spool = await CaptureSpool.CreateAsync(id, paths.Sessions))
            {
                await new SyntheticSource().FeedAsync(args[3], bytes => spool.Append(id, bytes));
                capture = await spool.StopAsync();
            }
            var cpuConfiguration = gpuConfiguration with { RequestedDevice = -1 };
            await using var providers = new RecorderProviderCache();
            var provider = await providers.GetAsync(cpuConfiguration, true);
            RecoveryProviderIdentity original;
            await using (var registration = service.CreateLiveOwner(id, created,
                new RecorderRequest(gpuConfiguration, "", "general", [], provider), capture))
            {
                if ((await registration.RegisterCompleteAsync()).Code != RecoveryResultCode.Success)
                    throw new InvalidOperationException("Synthetic recovery registration failed.");
                original = registration.Descriptor!.Provider;
                if (original.RequestedDevice != 0) throw new InvalidOperationException("Registration lost original device.");
            }
            // Reopen persisted metadata as startup recovery does; no in-memory selected owner is reused.
            var reopenedStore = new NativeStore(paths);
            var reopenedService = new RecoveryService(reopenedStore, paths);
            var listed = (await reopenedService.ListAsync()).Items.Single();
            if (!listed.CanRetryOnCpu) throw new InvalidOperationException("CPU retry was not offered.");
            if (seedOnly)
            {
                Console.WriteLine("SEEDED one retained synthetic GPU-request recording for explicit desktop recovery testing. No transcription or microphone started.");
                return 0;
            }
            var microphoneFactoryCalls = 0;
            await using var recorder = new LiveRecorderCoordinator(paths.Sessions,
                () => { microphoneFactoryCalls++; throw new InvalidOperationException("Recovery cannot open a microphone."); },
                (row, token) => reopenedStore.AddTranscriptAsync(row, token), reopenedService);
            await recorder.RecoverAsync(listed.Selection!, (expected, _) =>
            {
                if (expected != original || !RecoveryRetryPolicy.TryPinConfiguration(expected, gpuConfiguration,
                    RecoveryRetryChoice.Cpu, out var pinned) || pinned!.RequestedDevice != -1)
                    throw new InvalidOperationException("Recovery changed identity or failed to pin CPU.");
                return Task.FromResult(new ResolvedRecoveryProvider(pinned!, provider));
            }, RecoveryRetryChoice.Cpu).WaitAsync(TimeSpan.FromMinutes(5));
            var row = (await reopenedStore.ListTranscriptsAsync()).Single();
            var normalized = Regex.Replace(row.Text.ToLowerInvariant(), "[^a-z0-9 ]", "").Trim();
            if (normalized != "this is a local dictation test my voice stays on this computer" ||
                row.Id != id.ToString("D") || row.CreatedUtc != created || recorder.Snapshot.State != SessionState.Completed ||
                !recorder.Snapshot.HistorySaved || recorder.Snapshot.Capture is not null || microphoneFactoryCalls != 0 ||
                (await reopenedService.ListAsync()).Items.Count != 0 || File.Exists(capture.Artifact.Path) ||
                await reopenedStore.GetSettingAsync("requested_device") != "0" || gpuConfiguration.RequestedDevice != 0)
                throw new InvalidOperationException("CPU recovery result, identity, cleanup or settings mismatch.");
            if (((NativeStreamingProvider)provider).Metadata is not { RequestedDevice: -1, ActualBackend: null })
                throw new InvalidOperationException("CPU request metadata mismatch.");
            await File.WriteAllTextAsync(Path.Combine(args[4], "recovery-cpu-result.json"), JsonSerializer.Serialize(new
            {
                success = true, syntheticGpuRegistration = true, realNativeCpuRequest = true,
                originalRequestedDevice = 0, retryRequestedDevice = -1, actualBackend = (string?)null,
                historyRows = 1, originalRecordingIdentityPreserved = true, settingsUnchanged = true,
                retainedAudioCleaned = true, microphoneFactoryCalls
            }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine("PASS retained synthetic GPU request -> real native CPU recovery; original identity/settings preserved, one History row, verified cleanup, no microphone. Actual backend telemetry unavailable.");
            return 0;
        }
        catch
        {
            Console.WriteLine("FAIL CPU recovery smoke; no private paths, PCM or transcript logged. Fixture retained for inspection.");
            return 1;
        }
    }
}
