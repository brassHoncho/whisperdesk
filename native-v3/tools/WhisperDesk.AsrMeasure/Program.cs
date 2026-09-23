namespace WhisperDesk.AsrMeasure;

internal static class Program
{
    private static Task<int> Main(string[] args) => ExecuteAsync(args, Console.Out, new MeasureProviderFactory(), StopwatchMeasureClock.Instance, CancellationToken.None);

    internal static async Task<int> ExecuteAsync(string[] args, TextWriter output, IMeasureProviderFactory factory, IMeasureClock clock, CancellationToken cancellationToken)
    {
        try
        {
            if (args.SequenceEqual(new[] { "help" }, StringComparer.Ordinal))
            {
                await output.WriteLineAsync("WhisperDesk ASR measurement runner. Commands: help; validate-plan --plan ABSOLUTE_FILE; run --plan ABSOLUTE_FILE --execute-local; finalize --run-directory ABSOLUTE_EXISTING_PRIVATE_DIR."); return 0;
            }
            if (args.Length == 3 && args[0] == "validate-plan" && args[1] == "--plan")
            {
                _ = RunPlanLoader.ValidateMetadata(args[2]); await output.WriteLineAsync("status=valid code=payload_verification_pending"); return 0;
            }
            if (args.Length == 4 && args[0] == "run" && args[1] == "--plan" && args[3] == "--execute-local")
            {
                if (!OperatingSystem.IsWindows()) throw new PlanValidationException("windows_required");
                var envelope = RunPlanLoader.ParsePlanOnly(args[2]); var writer = PrivateRunWriter.Create(envelope.Plan);
                try
                {
                    var validated = RunPlanLoader.ValidateMetadata(envelope); var result = await new MeasurementRunner(factory, clock).RunAsync(validated, writer, cancellationToken).ConfigureAwait(false);
                    await output.WriteLineAsync(result == 0 ? "status=complete success=1" : "status=incomplete failure=1"); return result;
                }
                catch { await writer.DisposeAsync(); throw; }
            }
            if (args.Length == 3 && args[0] == "finalize" && args[1] == "--run-directory")
            {
                if (!OperatingSystem.IsWindows()) throw new PlanValidationException("windows_required");
                await PrivateRunWriter.FinalizeRecoveredAsync(args[2], cancellationToken).ConfigureAwait(false); await output.WriteLineAsync("status=complete origin=recovered"); return 0;
            }
            throw new PlanValidationException("arguments_invalid");
        }
        catch (PlanValidationException ex) { await output.WriteLineAsync("status=error code=" + ex.ReasonCode); return 2; }
        catch (OperationCanceledException) { await output.WriteLineAsync("status=error code=cancelled"); return 1; }
        catch { await output.WriteLineAsync("status=error code=internal_failure"); return 1; }
    }
}
