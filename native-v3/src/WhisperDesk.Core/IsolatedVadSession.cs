using WhisperDesk.Vad.Protocol;

namespace WhisperDesk.Core;

internal readonly record struct VadSessionPosition(ulong NextRequest, ulong Sequence, ulong RealCount)
{
    internal VadSessionPosition Advance(ushort realSamples)
    {
        if (realSamples is < 1 or > 512 || NextRequest < 3 || NextRequest > ulong.MaxValue - 2 ||
            Sequence > ((ulong)long.MaxValue - 512) / 512 || RealCount != checked(Sequence * 512)) throw new OverflowException();
        return new(checked(NextRequest + 1), checked(Sequence + 1), checked(RealCount + realSamples));
    }
}

internal sealed class IsolatedVadSession(WindowsVadAttemptOwner owner, Guid identity)
{
    private int _exchange;
    private bool _partial, _ended;
    private VadSessionPosition _position = new(3, 0, 0);

    internal Task<VadPrediction> PredictAsync(ReadOnlyMemory<float> samples, ushort realSamples, CancellationToken token = default)
    {
        if (owner.IsAborted || _ended) return Task.FromResult(new VadPrediction(VadClientStatus.Closing));
        if (token.IsCancellationRequested) { RequestAbort(); return Task.FromResult(new VadPrediction(VadClientStatus.Cancelled)); }
        if (Interlocked.CompareExchange(ref _exchange, 1, 0) != 0) return Task.FromResult(new VadPrediction(VadClientStatus.Busy));
        try
        {
            if (owner.IsAborted || _ended) { Interlocked.Exchange(ref _exchange, 0); return Task.FromResult(new VadPrediction(VadClientStatus.Closing)); }
            if (_partial || samples.Length != 512 || realSamples is < 1 or > 512) return Invalid();
            var copy = samples.ToArray();
            for (var i = 0; i < copy.Length; i++) if (!float.IsFinite(copy[i]) || (i >= realSamples && copy[i] != 0)) return Invalid();
            var next = _position.Advance(realSamples);
            var request = new VadInferMessage(_position.NextRequest, identity, _position.Sequence, _position.RealCount, realSamples, copy);
            _position = next;
            _partial = realSamples < 512;
            return PredictCoreAsync(request, token);
        }
        catch { Interlocked.Exchange(ref _exchange, 0); RequestAbort(); return Task.FromResult(new VadPrediction(VadClientStatus.ProtocolError)); }
    }
    private Task<VadPrediction> Invalid() { Interlocked.Exchange(ref _exchange, 0); return Task.FromResult(new VadPrediction(VadClientStatus.InvalidInput)); }
    private async Task<VadPrediction> PredictCoreAsync(VadInferMessage request, CancellationToken token)
    {
        try
        {
            var task = owner.BeginExchange(async () =>
            {
                var reply = await owner.ExchangeAsync(request, VadMessageKind.Result).ConfigureAwait(false);
                if (reply is not VadResultMessage result || result.FrameSequence != request.FrameSequence ||
                    result.SampleOffset != request.SampleOffset || result.RealSamples != request.RealSamples ||
                    !float.IsFinite(result.Probability) || result.Probability is < 0 or > 1) throw new VadProtocolException();
                return result.Probability;
            });
            return new(VadClientStatus.Succeeded, await owner.ObserveAsync(task, TimeSpan.FromMilliseconds(500), token).ConfigureAwait(false));
        }
        catch (VadCallFailure failure) { return new(failure.Status); }
        finally { Interlocked.Exchange(ref _exchange, 0); }
    }
    internal Task<VadClientStatus> EndAsync(CancellationToken token = default)
    {
        if (owner.IsAborted || _ended) return Task.FromResult(VadClientStatus.Closing);
        if (token.IsCancellationRequested) { RequestAbort(); return Task.FromResult(VadClientStatus.Cancelled); }
        if (Interlocked.CompareExchange(ref _exchange, 1, 0) != 0) return Task.FromResult(VadClientStatus.Busy);
        if (owner.IsAborted || _ended) { Interlocked.Exchange(ref _exchange, 0); return Task.FromResult(VadClientStatus.Closing); }
        _ended = true;
        return EndCoreAsync(token);
    }
    private async Task<VadClientStatus> EndCoreAsync(CancellationToken token)
    {
        try
        {
            var end = new VadEndMessage(VadMessageKind.End, _position.NextRequest, identity, _position.RealCount);
            var shutdown = new VadSignalMessage(VadMessageKind.Shutdown, checked(_position.NextRequest + 1), Guid.Empty);
            var task = owner.BeginExchange(async () =>
            {
                var ended = await owner.ExchangeAsync(end, VadMessageKind.Ended).ConfigureAwait(false);
                if (ended is not VadEndMessage count || count.RealSampleCount != _position.RealCount) throw new VadProtocolException();
                await owner.ExchangeAsync(shutdown, VadMessageKind.Bye).ConfigureAwait(false);
                return VadClientStatus.Succeeded;
            }, terminal: true);
            return await owner.ObserveAsync(task, TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
        }
        catch (VadCallFailure failure) { return failure.Status; }
        catch { return VadClientStatus.ProtocolError; }
        finally { RequestAbort(); Interlocked.Exchange(ref _exchange, 0); }
    }
    internal void RequestAbort() => owner.RequestAbort();
}
