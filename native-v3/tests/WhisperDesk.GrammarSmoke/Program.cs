using System.Text.Json;
using WhisperDesk.Core;

return await GrammarSmoke.RunAsync(args);

internal static class GrammarSmoke
{
    private const int BudgetMilliseconds = 750;

    public static async Task<int> RunAsync(string[] args)
    {
        var receipt = new Receipt();
        HarperRuntimeOwner? owner = null;
        string? privateRoot = null;
        try
        {
            if (args.Length != 4 || args[0] != "--executable" || args[2] != "--private-root" ||
                !Path.IsPathFullyQualified(args[1]) || !Path.IsPathFullyQualified(args[3]))
                throw new ArgumentException();
            var executable = Path.GetFullPath(args[1]);
            privateRoot = Path.GetFullPath(args[3]);
            if (Directory.Exists(privateRoot) || File.Exists(privateRoot))
                throw new ArgumentException();
            receipt.ArgumentsValid = true;

            var manifest = new HarperArtifactManifest(executable, HarperArtifactManifest.PinnedVersion,
                HarperArtifactManifest.PinnedExecutableSize, HarperArtifactManifest.PinnedExecutableSha256);
            receipt.ArtifactVerified = manifest.Verify().IsValid;
            if (!receipt.ArtifactVerified)
                receipt.Failure = "artifact-verification-failed";
            else
            {
                // The production descriptor verifies the exact pinned bytes again before launch.
                var descriptor = manifest.ToProcessDescriptor();
                var dictionary = GrammarDictionary.Build(["Flumox"], [], Guid.NewGuid().ToString("N"));
                var time = TimeProvider.System;
                owner = new HarperRuntimeOwner(time);
                using var startupCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var started = time.GetTimestamp();
                var status = await owner.PrepareAsync(new(descriptor, privateRoot, dictionary), startupCancellation.Token);
                receipt.PreparationMilliseconds = time.GetElapsedTime(started).TotalMilliseconds;
                receipt.PreparationAvailability = status.Availability.ToString();
                receipt.PreparationReason = status.Reason.ToString();
                if (status.Availability != GrammarRuntimeAvailability.Ready)
                    receipt.Failure = "runtime-not-ready";
                else
                {
                    var polisher = new LocalGrammarPolisher(owner, time);
                    foreach (var test in Cases)
                    {
                        var snapshotId = Guid.NewGuid();
                        var snapshot = new GrammarSnapshot(snapshotId, "grammar-smoke", dictionary.Revision,
                            true, test.Level, dictionary.Words, "en", true);
                        var policy = new InsertionPolicySelection(snapshotId, InsertionPolicySnapshot.CurrentRulesRevision,
                            0, test.Excluded ? InsertionCleanupCategory.Terminal : InsertionCleanupCategory.Document,
                            CleanupMode.Dictation, test.Excluded ? ExactTextReason.Terminal : ExactTextReason.None);
                        var requestStart = time.GetTimestamp();
                        var deadline = requestStart + (long)(time.TimestampFrequency * (BudgetMilliseconds / 1000d));
                        var request = new GrammarRequest(Guid.NewGuid(), 1, Guid.NewGuid(), snapshotId,
                            test.Input, snapshot, policy, deadline);
                        var result = await polisher.PolishAsync(request, CancellationToken.None);
                        request.ValidateResult(result);

                        var exactMatch = string.Equals(test.Expected, result.CandidateText, StringComparison.Ordinal);
                        var completedWithinBudget = result.CompletedTimestamp < deadline;
                        var passed = exactMatch && result.Outcome == test.Outcome &&
                            result.Reason == (test.Excluded ? GrammarReason.Excluded : GrammarReason.None) &&
                            completedWithinBudget;
                        receipt.Cases.Add(new(test.Id, test.Level.ToString(), result.Outcome.ToString(),
                            result.Reason.ToString(), exactMatch, completedWithinBudget,
                            time.GetElapsedTime(requestStart).TotalMilliseconds, passed));
                        // A retired runtime cannot provide useful later observations. Keep the failure explicit.
                        if (owner.GetStatus().Availability != GrammarRuntimeAvailability.Ready)
                        {
                            receipt.Failure = "runtime-became-unavailable";
                            break;
                        }
                    }
                }
            }
        }
        catch (Exception error)
        {
            receipt.Failure = error is ArgumentException && !receipt.ArgumentsValid
                ? "invalid-arguments-use-absolute-executable-and-fresh-private-root"
                : "harness-exception";
            receipt.ExceptionType = error.GetType().Name;
        }
        finally
        {
            if (owner is not null)
            {
                try
                {
                    await owner.DisposeAsync();
                    var cleanup = owner.GetCleanupReport();
                    receipt.CleanupState = cleanup.State.ToString();
                    receipt.RetainedEpochCount = cleanup.RetainedEpochCount;
                    receipt.RemainingEpochDirectoryCount = Directory.Exists(privateRoot)
                        ? Directory.EnumerateDirectories(privateRoot!, "epoch-*", SearchOption.TopDirectoryOnly).Count()
                        : 0;
                    receipt.CleanupComplete = cleanup.State == GrammarRuntimeCleanupState.Complete &&
                        cleanup.RetainedEpochCount == 0 && receipt.RemainingEpochDirectoryCount == 0;
                }
                catch (Exception error)
                {
                    receipt.CleanupState = "InspectionOrDisposalFailed";
                    receipt.ExceptionType ??= error.GetType().Name;
                }
            }
        }

        receipt.Passed = receipt.ArtifactVerified && receipt.Failure is null && receipt.CleanupComplete &&
            receipt.Cases.Count == Cases.Length && receipt.Cases.All(test => test.Passed);
        Console.WriteLine(JsonSerializer.Serialize(receipt, new JsonSerializerOptions { WriteIndented = true }));
        return receipt.Passed ? 0 : receipt.ArgumentsValid ? 1 : 2;
    }

    private static readonly Case[] Cases =
    [
        new("repeated-word", "The the cat is sleeping.", "The cat is sleeping.", GrammarLevel.Medium, GrammarOutcome.Applied),
        new("unchanged", "The cat is sleeping.", "The cat is sleeping.", GrammarLevel.Medium, GrammarOutcome.Unchanged),
        new("spelling-medium", "We went to the store yesteday.", "We went to the store yesteday.", GrammarLevel.Medium, GrammarOutcome.Unchanged),
        new("spelling-high", "We went to the store yesteday.", "We went to the store yesterday.", GrammarLevel.High, GrammarOutcome.Applied),
        new("supplementary-unicode", "\U0001F600 The the cat is sleeping.", "\U0001F600 The cat is sleeping.", GrammarLevel.Medium, GrammarOutcome.Applied),
        new("custom-dictionary", "Flumox is sleeping.", "Flumox is sleeping.", GrammarLevel.High, GrammarOutcome.Unchanged),
        new("excluded-terminal", "The the cat is sleeping.", "The the cat is sleeping.", GrammarLevel.High, GrammarOutcome.Bypassed, true)
    ];

    private sealed record Case(string Id, string Input, string Expected, GrammarLevel Level, GrammarOutcome Outcome, bool Excluded = false);
    private sealed record CaseReceipt(string Id, string Level, string Outcome, string Reason,
        bool ExactExpectedMatch, bool CompletedWithinBudget, double WallMilliseconds, bool Passed);

    private sealed class Receipt
    {
        public string Schema => "whisperdesk-grammar-smoke-v1";
        public string ArtifactVersion => HarperArtifactManifest.PinnedVersion;
        public int PerRequestBudgetMilliseconds => BudgetMilliseconds;
        public bool SyntheticTextOnly => true;
        public bool ArgumentsValid { get; set; }
        public bool ArtifactVerified { get; set; }
        public string? PreparationAvailability { get; set; }
        public string? PreparationReason { get; set; }
        public double? PreparationMilliseconds { get; set; }
        public List<CaseReceipt> Cases { get; } = [];
        public string? Failure { get; set; }
        public string? ExceptionType { get; set; }
        public string? CleanupState { get; set; }
        public int? RetainedEpochCount { get; set; }
        public int? RemainingEpochDirectoryCount { get; set; }
        public bool CleanupComplete { get; set; }
        public bool Passed { get; set; }
    }
}
