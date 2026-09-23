using System.Text.Json;
using WhisperDesk.Core;
using WhisperDesk_App;

const string source = "The meeting are at noon.";
const string instruction = "Correct the grammar.";
const string golden = "The meeting is at noon.";

var receipt = new Dictionary<string, object?>
{
    ["schema"] = "whisperdesk-voice-edit-smoke-v1",
    ["result"] = "PASS",
    ["compositionCreated"] = false,
    ["firstGenerationOutcome"] = null,
    ["firstSnapshotReady"] = false,
    ["goldenMatch"] = false,
    ["invalidationClearedSnapshotText"] = false,
    ["secondGenerationOutcome"] = null,
    ["secondGenerationNoCandidate"] = false,
    ["closeState"] = null,
    ["closedGenerationRejected"] = false,
    ["compositionDisposed"] = false,
    ["textOrPathEmitted"] = false
};

try
{
    await using var composition = LocalEditDevelopmentPreview.Create(LocalEditPreviewBuild.CreateDescriptor());
    receipt["compositionCreated"] = true;
    var session = new VoiceEditPreviewSession(composition.Provider, composition.Model);

    var firstOutcome = await session.GenerateAsync(source, instruction)
        .WaitAsync(TimeSpan.FromSeconds(130));
    var firstSnapshot = session.Snapshot;
    receipt["firstGenerationOutcome"] = firstOutcome.ToString();
    receipt["firstSnapshotReady"] = firstOutcome == VoiceEditPreviewGenerateOutcome.PreviewReady &&
        firstSnapshot.State == VoiceEditPreviewState.PreviewReady;
    receipt["goldenMatch"] = firstSnapshot.Candidate is not null &&
        string.Equals(firstSnapshot.Candidate, golden, StringComparison.Ordinal);
    if (!(bool)receipt["firstSnapshotReady"]! || !(bool)receipt["goldenMatch"]!)
        throw new InvalidOperationException("First generation did not produce the expected preview.");

    session.Invalidate();
    var invalidated = session.Snapshot;
    receipt["invalidationClearedSnapshotText"] = invalidated.Source is null &&
        invalidated.Instruction is null && invalidated.Candidate is null;
    if (!(bool)receipt["invalidationClearedSnapshotText"]!)
        throw new InvalidOperationException("Invalidation retained preview text.");

    var secondTask = session.GenerateAsync(source, instruction);
    session.Cancel();
    var secondOutcome = await secondTask.WaitAsync(TimeSpan.FromSeconds(130));
    var secondSnapshot = session.Snapshot;
    receipt["secondGenerationOutcome"] = secondOutcome.ToString();
    receipt["secondGenerationNoCandidate"] = secondOutcome == VoiceEditPreviewGenerateOutcome.Cancelled &&
        secondSnapshot.Candidate is null;
    if (!(bool)receipt["secondGenerationNoCandidate"]!)
        throw new InvalidOperationException("Cancelled generation produced a candidate.");

    await session.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
    receipt["closeState"] = session.Snapshot.State.ToString();
    var afterClose = await session.GenerateAsync(source, instruction).WaitAsync(TimeSpan.FromSeconds(5));
    receipt["closedGenerationRejected"] = session.Snapshot.State == VoiceEditPreviewState.Closed &&
        afterClose == VoiceEditPreviewGenerateOutcome.RejectedClosed;
    if (!(bool)receipt["closedGenerationRejected"]!)
        throw new InvalidOperationException("Closed session admitted generation.");

    await composition.DisposeAsync();
    receipt["compositionDisposed"] = true;
    Console.WriteLine(JsonSerializer.Serialize(receipt));
    return 0;
}
catch (Exception exception)
{
    receipt["result"] = "FAIL";
    receipt["exceptionType"] = exception.GetType().Name;
    Console.WriteLine(JsonSerializer.Serialize(receipt));
    return 1;
}
