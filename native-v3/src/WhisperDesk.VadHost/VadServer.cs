using WhisperDesk.Vad;
using WhisperDesk.Vad.Protocol;

namespace WhisperDesk.VadHost;

internal static class VadServer
{
    // This actor alone owns reset/inference/disposal. A parent-owned process stop,
    // not concurrent Dispose, is the escape from a hung native call.
    internal static async Task<int> RunAsync(Stream stream, Func<bool> authenticate, Func<IVadProbabilitySession> open)
    {
        IVadProbabilitySession? session = null;
        VadMessage? request = null;
        var error = VadErrorCode.ProtocolError;
        var exit = 1;
        try
        {
            if (!authenticate()) return 1;
            ulong expected = 1, sequence = 0, count = 0;
            var state = State.AwaitHello;
            var sessionId = Guid.Empty;
            var partial = false;
            while (true)
            {
                request = null; // Decode failures never reuse an earlier request's correlation.
                error = VadErrorCode.ProtocolError;
                request = await VadWireStream.ReadAsync(stream).ConfigureAwait(false);
                if (request is null) break; // EOF is never a successful Bye.
                if (request.RequestId != expected || expected == ulong.MaxValue) throw new VadProtocolException();
                expected++;
                VadMessage response;
                if (state == State.AwaitHello && request is VadIdentityMessage { Kind: VadMessageKind.Hello } identity)
                {
                    error = VadErrorCode.RuntimeUnavailable;
                    session = open();
                    response = new VadIdentityMessage(VadMessageKind.Ready, request.RequestId, Guid.Empty,
                        identity.ModelBytes, identity.HashSpan, identity.SampleRate, identity.WindowSamples);
                    state = State.AwaitStart;
                }
                else if (state is State.AwaitStart or State.Terminal && request.Kind == VadMessageKind.Shutdown)
                {
                    var bye = new VadSignalMessage(VadMessageKind.Bye, request.RequestId, Guid.Empty);
                    request = null;
                    await VadWireStream.WriteAsync(stream, bye).ConfigureAwait(false);
                    exit = 0; break;
                }
                else if (state == State.AwaitStart && request.Kind == VadMessageKind.Start)
                {
                    error = VadErrorCode.InferenceFailed;
                    session!.Reset();
                    sessionId = request.SessionId; state = State.Active;
                    response = new VadSignalMessage(VadMessageKind.Started, request.RequestId, sessionId);
                }
                else if (state == State.Active && request.SessionId == sessionId)
                {
                    switch (request)
                    {
                        case VadInferMessage infer when !partial && infer.FrameSequence == sequence:
                            error = VadErrorCode.InferenceFailed;
                            var probability = session!.Predict(infer.SamplesSpan);
                            if (!float.IsFinite(probability) || probability is < 0 or > 1) throw new InvalidDataException();
                            sequence++; count = checked(count + infer.RealSamples); partial = infer.RealSamples < 512;
                            response = new VadResultMessage(request.RequestId, sessionId, infer.FrameSequence,
                                infer.SampleOffset, infer.RealSamples, probability);
                            break;
                        case VadEndMessage { Kind: VadMessageKind.End } end when end.RealSampleCount == count:
                            response = new VadEndMessage(VadMessageKind.Ended, request.RequestId, sessionId, count);
                            state = State.Terminal; break;
                        case VadSignalMessage { Kind: VadMessageKind.Cancel }:
                            response = new VadSignalMessage(VadMessageKind.Cancelled, request.RequestId, sessionId);
                            state = State.Terminal; break;
                        default: throw new VadProtocolException();
                    }
                }
                else throw new VadProtocolException();
                request = null; // A failed write may have emitted a partial frame: close, never append another.
                await VadWireStream.WriteAsync(stream, response).ConfigureAwait(false);
            }
        }
        catch (Exception failure)
        {
            if (failure is VadInitializationException initialization) error = initialization.Code;
            if (request is not null)
            {
                try { await VadWireStream.WriteAsync(stream, new VadErrorMessage(request.RequestId, request.SessionId, error)).ConfigureAwait(false); }
                catch { } // Never serialize exception text or reuse a broken transport.
            }
        }
        finally
        {
            try { session?.Dispose(); }
            catch { exit = 1; }
        }
        return exit;
    }

    private enum State { AwaitHello, AwaitStart, Active, Terminal }
}
