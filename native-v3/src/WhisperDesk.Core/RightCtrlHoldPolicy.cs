namespace WhisperDesk.Core;

public enum RightCtrlHoldState { Unarmed, Ready, Held, BlockedUntilUp, Unavailable }
public enum RightCtrlKeyDirection { Down, Up }
public enum RightCtrlKeyIdentity { Selected, Other, Ambiguous }
public enum RightCtrlEvidenceKind { SelectedDown, SelectedUp, Uncertain, SourceLost, Saturated }
public enum RightCtrlHoldEffectKind { None, Press, End, SourceUnavailable }
public enum RightCtrlHoldEndKind { Released, Cancelled }

public enum RightCtrlCancelReason
{
    None,
    Combination,
    EvidenceLost,
    Deadline,
    Disabled,
    Lifecycle,
    Manual
}

public readonly record struct RightCtrlKeyTransition(
    long SourceEpoch,
    int Slot,
    RightCtrlKeyDirection Direction,
    RightCtrlKeyIdentity Identity,
    bool IsInjected = false);

public readonly record struct RightCtrlEvidence(long SourceEpoch, RightCtrlEvidenceKind Kind);

public readonly record struct RightCtrlHoldEnd(RightCtrlHoldEndKind Kind, RightCtrlCancelReason Reason);

public readonly record struct RightCtrlHoldEffect(RightCtrlHoldEffectKind Kind, RightCtrlHoldReceipt? Receipt = null)
{
    internal static RightCtrlHoldEffect NoEffect => new(RightCtrlHoldEffectKind.None);
    internal static RightCtrlHoldEffect Pressed(RightCtrlHoldReceipt receipt) => new(RightCtrlHoldEffectKind.Press, receipt);
    internal static RightCtrlHoldEffect Ended(RightCtrlHoldReceipt receipt) => new(RightCtrlHoldEffectKind.End, receipt);
    internal static RightCtrlHoldEffect Unavailable => new(RightCtrlHoldEffectKind.SourceUnavailable);
}

public sealed class KeyOccupancy
{
    public const int SlotCount = 256;
    private const int WordCount = SlotCount / 64;
    private readonly ulong[] _words = new ulong[WordCount];

    public KeyOccupancy(params int[] downSlots)
    {
        ArgumentNullException.ThrowIfNull(downSlots);
        IsValid = true;
        foreach (var slot in downSlots)
        {
            if (!IsValidSlot(slot))
            {
                IsValid = false;
                continue;
            }
            _words[slot >> 6] |= 1UL << (slot & 63);
        }
    }

    public bool IsValid { get; }

    public bool IsDown(int slot) => IsValidSlot(slot) && (_words[slot >> 6] & (1UL << (slot & 63))) != 0;

    internal ulong[] CopyWords() => (ulong[])_words.Clone();
    internal static bool IsValidSlot(int slot) => (uint)slot < SlotCount;
}

public sealed class RightCtrlHoldReceipt
{
    private const int ConsumedMask = 1 << 30;
    private const int ReleasedCode = 1;
    private const int CancelledBase = 16;
    private int _terminal;

    public RightCtrlHoldReceipt(long epoch, long sequence, long admissionGeneration, long startTimestampMilliseconds)
    {
        Epoch = epoch;
        Sequence = sequence;
        AdmissionGeneration = admissionGeneration;
        StartTimestampMilliseconds = startTimestampMilliseconds;
    }

    public long Epoch { get; }
    public long Sequence { get; }
    public long AdmissionGeneration { get; }
    public long StartTimestampMilliseconds { get; }
    public bool IsActive => Volatile.Read(ref _terminal) == 0;
    public bool IsEndConsumed => (Volatile.Read(ref _terminal) & ConsumedMask) != 0;

    public bool TryRelease() => Interlocked.CompareExchange(ref _terminal, ReleasedCode, 0) == 0;

    public bool Cancel(RightCtrlCancelReason reason)
    {
        if (reason is RightCtrlCancelReason.None || !Enum.IsDefined(reason))
            throw new ArgumentOutOfRangeException(nameof(reason));

        var cancelled = CancelledBase + (int)reason;
        while (true)
        {
            var observed = Volatile.Read(ref _terminal);
            if ((observed & ConsumedMask) != 0 || observed >= CancelledBase) return false;
            if (Interlocked.CompareExchange(ref _terminal, cancelled, observed) == observed) return true;
        }
    }

    public bool TryPeekEnd(out RightCtrlHoldEnd end)
    {
        var terminal = Volatile.Read(ref _terminal) & ~ConsumedMask;
        return TryDecode(terminal, out end);
    }

    public bool TryConsumeEnd(out RightCtrlHoldEnd end)
    {
        while (true)
        {
            var observed = Volatile.Read(ref _terminal);
            if (observed == 0 || (observed & ConsumedMask) != 0 || !TryDecode(observed, out end))
            {
                end = default;
                return false;
            }
            if (Interlocked.CompareExchange(ref _terminal, observed | ConsumedMask, observed) == observed) return true;
        }
    }

    private static bool TryDecode(int terminal, out RightCtrlHoldEnd end)
    {
        terminal &= ~ConsumedMask;
        if (terminal == ReleasedCode)
        {
            end = new(RightCtrlHoldEndKind.Released, RightCtrlCancelReason.None);
            return true;
        }
        if (terminal > CancelledBase)
        {
            var reason = (RightCtrlCancelReason)(terminal - CancelledBase);
            if (reason is not RightCtrlCancelReason.None && Enum.IsDefined(reason))
            {
                end = new(RightCtrlHoldEndKind.Cancelled, reason);
                return true;
            }
        }
        end = default;
        return false;
    }
}

public sealed class RightCtrlHoldPolicy
{
    private const int WordCount = KeyOccupancy.SlotCount / 64;
    private readonly long _maximumGestureMilliseconds;
    private readonly ulong[] _occupancy = new ulong[WordCount];
    private long _epoch;
    private long _sequence;
    private long _lastTimestampMilliseconds;
    private bool _hasTimestamp;
    private bool _witnessedSelectedUp;
    private int _selectedSlot = -1;
    private int _occupiedCount;

    public RightCtrlHoldPolicy(TimeSpan maximumGestureDuration)
    {
        if (maximumGestureDuration.Ticks < TimeSpan.TicksPerMillisecond ||
            maximumGestureDuration.Ticks % TimeSpan.TicksPerMillisecond != 0)
            throw new ArgumentOutOfRangeException(nameof(maximumGestureDuration), "The duration must be a positive whole number of milliseconds.");
        _maximumGestureMilliseconds = maximumGestureDuration.Ticks / TimeSpan.TicksPerMillisecond;
    }

    public static TimeSpan RecommendedMaximumGestureDuration =>
        TimeSpan.FromSeconds((double)CapturePcm16.MaxCaptureSamples / CapturePcm16.SampleRate);

    public RightCtrlHoldState State { get; private set; } = RightCtrlHoldState.Unavailable;
    public long Epoch => _epoch;
    public RightCtrlHoldReceipt? LatestReceipt { get; private set; }

    public RightCtrlHoldEffect Reset(long epoch, KeyOccupancy seed)
    {
        ArgumentNullException.ThrowIfNull(seed);
        var prior = CancelLatest(RightCtrlCancelReason.Lifecycle);
        _epoch = epoch;
        _selectedSlot = -1;
        _witnessedSelectedUp = false;
        _hasTimestamp = false;
        _occupiedCount = 0;
        Array.Clear(_occupancy);
        if (!seed.IsValid)
        {
            State = RightCtrlHoldState.Unavailable;
            return prior.Kind == RightCtrlHoldEffectKind.End ? prior : RightCtrlHoldEffect.Unavailable;
        }

        var words = seed.CopyWords();
        Array.Copy(words, _occupancy, WordCount);
        foreach (var word in words) _occupiedCount += System.Numerics.BitOperations.PopCount(word);
        State = RightCtrlHoldState.Unarmed;
        return prior;
    }

    public RightCtrlHoldEffect Observe(RightCtrlKeyTransition input, long nowMilliseconds,
        long admissionGeneration, bool canStart)
    {
        if (input.SourceEpoch != _epoch) return RightCtrlHoldEffect.NoEffect;
        if (State == RightCtrlHoldState.Unavailable) return RightCtrlHoldEffect.NoEffect;
        if (!KeyOccupancy.IsValidSlot(input.Slot) || !Enum.IsDefined(input.Direction) ||
            !Enum.IsDefined(input.Identity) || input.Identity == RightCtrlKeyIdentity.Ambiguous)
            return LoseEvidence(RightCtrlCancelReason.EvidenceLost);
        if (input.Identity == RightCtrlKeyIdentity.Selected && input.IsInjected)
            return LoseEvidence(RightCtrlCancelReason.EvidenceLost);
        if ((_selectedSlot >= 0 && input.Identity == RightCtrlKeyIdentity.Selected && input.Slot != _selectedSlot) ||
            (_selectedSlot == input.Slot && input.Identity == RightCtrlKeyIdentity.Other))
            return LoseEvidence(RightCtrlCancelReason.EvidenceLost);
        if (!AdvanceClock(nowMilliseconds, out var clockEffect)) return clockEffect;
        var terminalEffect = RightCtrlHoldEffect.NoEffect;
        if (TryDeadline(nowMilliseconds, out var deadlineEffect)) terminalEffect = deadlineEffect;
        else if (State == RightCtrlHoldState.Held && LatestReceipt is { IsActive: false } latest)
        {
            State = RightCtrlHoldState.BlockedUntilUp;
            terminalEffect = RightCtrlHoldEffect.Ended(latest);
        }

        var observationEffect = input.Identity == RightCtrlKeyIdentity.Selected
            ? ObserveSelected(input, nowMilliseconds, admissionGeneration, canStart)
            : ObserveOther(input);
        return terminalEffect.Kind == RightCtrlHoldEffectKind.None ? observationEffect : terminalEffect;
    }

    public RightCtrlHoldEffect CheckEvidence(RightCtrlEvidence evidence, long nowMilliseconds)
    {
        if (evidence.SourceEpoch != _epoch) return RightCtrlHoldEffect.NoEffect;
        if (State == RightCtrlHoldState.Unavailable) return RightCtrlHoldEffect.NoEffect;
        if (!Enum.IsDefined(evidence.Kind)) return LoseEvidence(RightCtrlCancelReason.EvidenceLost);
        if (!AdvanceClock(nowMilliseconds, out var clockEffect)) return clockEffect;
        if (TryDeadline(nowMilliseconds, out var deadlineEffect)) return deadlineEffect;

        if (evidence.Kind == RightCtrlEvidenceKind.SelectedDown)
        {
            if (State == RightCtrlHoldState.Held && LatestReceipt is { IsActive: false } receipt)
            {
                State = RightCtrlHoldState.BlockedUntilUp;
                return RightCtrlHoldEffect.Ended(receipt);
            }
            return RightCtrlHoldEffect.NoEffect;
        }

        if (evidence.Kind == RightCtrlEvidenceKind.SelectedUp && State == RightCtrlHoldState.Held)
        {
            var end = CancelLatest(RightCtrlCancelReason.EvidenceLost);
            State = RightCtrlHoldState.BlockedUntilUp;
            _witnessedSelectedUp = false;
            return end;
        }
        return LoseEvidence(RightCtrlCancelReason.EvidenceLost);
    }

    public RightCtrlHoldEffect Cancel(RightCtrlCancelReason reason)
    {
        if (reason is RightCtrlCancelReason.None || !Enum.IsDefined(reason))
            throw new ArgumentOutOfRangeException(nameof(reason));
        var end = CancelLatest(reason);
        _witnessedSelectedUp = false;
        State = reason is RightCtrlCancelReason.Disabled or RightCtrlCancelReason.Lifecycle
            ? RightCtrlHoldState.Unavailable
            : IsSelectedDown() ? RightCtrlHoldState.BlockedUntilUp : RightCtrlHoldState.Unarmed;
        return end;
    }

    private RightCtrlHoldEffect ObserveSelected(RightCtrlKeyTransition input, long nowMilliseconds,
        long admissionGeneration, bool canStart)
    {
        if (_selectedSlot < 0) _selectedSlot = input.Slot;
        var isDown = IsOccupied(input.Slot);
        if (input.Direction == RightCtrlKeyDirection.Down)
        {
            if (isDown) return RightCtrlHoldEffect.NoEffect;
            SetOccupied(input.Slot, true);
            if (State != RightCtrlHoldState.Ready)
            {
                State = RightCtrlHoldState.BlockedUntilUp;
                return RightCtrlHoldEffect.NoEffect;
            }
            if (_occupiedCount != 1 || !canStart || LatestReceipt is { IsEndConsumed: false })
            {
                State = RightCtrlHoldState.BlockedUntilUp;
                return RightCtrlHoldEffect.NoEffect;
            }
            if (_sequence == long.MaxValue) return LoseEvidence(RightCtrlCancelReason.Lifecycle);
            var receipt = new RightCtrlHoldReceipt(_epoch, ++_sequence, admissionGeneration, nowMilliseconds);
            LatestReceipt = receipt;
            State = RightCtrlHoldState.Held;
            return RightCtrlHoldEffect.Pressed(receipt);
        }

        if (isDown) SetOccupied(input.Slot, false);
        else if (State == RightCtrlHoldState.Held) return LoseEvidence(RightCtrlCancelReason.EvidenceLost);
        _witnessedSelectedUp = true;
        if (State == RightCtrlHoldState.Held && LatestReceipt is { } held)
        {
            held.TryRelease();
            State = _occupiedCount == 0 ? RightCtrlHoldState.Ready : RightCtrlHoldState.Unarmed;
            return RightCtrlHoldEffect.Ended(held);
        }

        if (State is RightCtrlHoldState.Unarmed or RightCtrlHoldState.BlockedUntilUp)
            State = _occupiedCount == 0 ? RightCtrlHoldState.Ready : RightCtrlHoldState.Unarmed;
        return RightCtrlHoldEffect.NoEffect;
    }

    private RightCtrlHoldEffect ObserveOther(RightCtrlKeyTransition input)
    {
        var isDown = IsOccupied(input.Slot);
        if (input.Direction == RightCtrlKeyDirection.Down)
        {
            if (isDown) return RightCtrlHoldEffect.NoEffect;
            SetOccupied(input.Slot, true);
            if (State == RightCtrlHoldState.Held)
            {
                var end = CancelLatest(RightCtrlCancelReason.Combination);
                State = RightCtrlHoldState.BlockedUntilUp;
                _witnessedSelectedUp = false;
                return end;
            }
            return RightCtrlHoldEffect.NoEffect;
        }

        if (!isDown) return LoseEvidence(RightCtrlCancelReason.EvidenceLost);
        SetOccupied(input.Slot, false);
        if (State == RightCtrlHoldState.Unarmed && _witnessedSelectedUp && _occupiedCount == 0)
            State = RightCtrlHoldState.Ready;
        return RightCtrlHoldEffect.NoEffect;
    }

    private bool AdvanceClock(long nowMilliseconds, out RightCtrlHoldEffect effect)
    {
        if (_hasTimestamp && nowMilliseconds < _lastTimestampMilliseconds)
        {
            effect = LoseEvidence(RightCtrlCancelReason.EvidenceLost);
            return false;
        }
        _lastTimestampMilliseconds = nowMilliseconds;
        _hasTimestamp = true;
        effect = RightCtrlHoldEffect.NoEffect;
        return true;
    }

    private bool TryDeadline(long nowMilliseconds, out RightCtrlHoldEffect effect)
    {
        if (State == RightCtrlHoldState.Held && LatestReceipt is { IsActive: true } receipt &&
            (nowMilliseconds < receipt.StartTimestampMilliseconds ||
             unchecked((ulong)nowMilliseconds - (ulong)receipt.StartTimestampMilliseconds) >=
             (ulong)_maximumGestureMilliseconds))
        {
            effect = CancelLatest(RightCtrlCancelReason.Deadline);
            State = RightCtrlHoldState.BlockedUntilUp;
            _witnessedSelectedUp = false;
            return true;
        }
        effect = RightCtrlHoldEffect.NoEffect;
        return false;
    }

    private RightCtrlHoldEffect LoseEvidence(RightCtrlCancelReason reason)
    {
        var end = CancelLatest(reason);
        State = RightCtrlHoldState.Unavailable;
        _witnessedSelectedUp = false;
        return end.Kind == RightCtrlHoldEffectKind.End ? end : RightCtrlHoldEffect.Unavailable;
    }

    private RightCtrlHoldEffect CancelLatest(RightCtrlCancelReason reason)
    {
        if (LatestReceipt is not { } receipt) return RightCtrlHoldEffect.NoEffect;
        return receipt.Cancel(reason) ? RightCtrlHoldEffect.Ended(receipt) : RightCtrlHoldEffect.NoEffect;
    }

    private bool IsSelectedDown() => _selectedSlot >= 0 && IsOccupied(_selectedSlot);

    private bool IsOccupied(int slot) => (_occupancy[slot >> 6] & (1UL << (slot & 63))) != 0;

    private void SetOccupied(int slot, bool down)
    {
        var mask = 1UL << (slot & 63);
        ref var word = ref _occupancy[slot >> 6];
        if (down)
        {
            if ((word & mask) != 0) return;
            word |= mask;
            _occupiedCount++;
        }
        else
        {
            if ((word & mask) == 0) return;
            word &= ~mask;
            _occupiedCount--;
        }
    }
}
