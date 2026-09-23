using System.Buffers.Binary;
using System.Text;

namespace WhisperDesk.Core;

internal sealed class InsertionProtocolException : Exception
{
    internal InsertionProtocolException() : base("The local insertion protocol failed validation.") { }
}

[Flags]
internal enum InsertionCapabilities : uint
{
    ClassicEditUsCandidateV1 = 0x00000001,
    UnicodeSingleBatchV1 = 0x00000002,
    ExactSpanObservationV1 = 0x00000004,
    FiniteContextRulesV1 = 0x00000008,
    TargetAddressedEditV1 = 0x00000010,
    ExpectedTargetCaptureV1 = 0x00000020,
    AutomaticEditableFieldV1 = 0x00000040,
    MandatoryMask = ClassicEditUsCandidateV1 | UnicodeSingleBatchV1 | FiniteContextRulesV1,
    CandidateMask = MandatoryMask,
    ImplementedCandidateMask = MandatoryMask | ExactSpanObservationV1,
    TargetAddressedMask = ClassicEditUsCandidateV1 | ExactSpanObservationV1 | FiniteContextRulesV1 | TargetAddressedEditV1,
    ExpectedTargetMask = TargetAddressedMask | ExpectedTargetCaptureV1,
    AutomaticEditableMask = 0x0000007f
}

internal enum InsertionMessageKind : ushort
{
    Hello = 0x0001, HelloAck = 0x8001,
    Capture = 0x0002, CaptureReply = 0x8002,
    Prepare = 0x0003, PrepareReply = 0x8003,
    Dispatch = 0x0004, DispatchReply = 0x8004,
    Observe = 0x0005, ObserveReply = 0x8005,
    Cancel = 0x0006, CancelAck = 0x8006,
    Shutdown = 0x0007, Bye = 0x8007,
    Context = 0x0008, ContextReply = 0x8008
}

internal sealed record InsertionFrame(
    InsertionMessageKind Kind, Guid OperationId, long Generation, Guid RequestId,
    Guid HelperEpoch, uint RemainingBudgetMilliseconds, byte[] Body);

/// <summary>Strict bounded private insertion protocol. One caller owns each direction.</summary>
internal interface IInsertionTransport
{
    Task<InsertionFrame> ReadAsync(CancellationToken cancellationToken);
    Task WriteAsync(InsertionFrame frame, CancellationToken cancellationToken);
}

internal sealed class InsertionWire(Stream stream) : IInsertionTransport
{
    private static readonly UnicodeEncoding StrictUtf16LittleEndian = new(false, false, true);
    internal const int MaximumFrameBytes = 32768;
    internal const int HeaderBytes = 68;
    internal const uint MaximumUtf16Units = 4096;
    internal const uint MaximumEvents = 8192;
    internal const uint TargetLeaseMilliseconds = 1_800_000;
    Task<InsertionFrame> IInsertionTransport.ReadAsync(CancellationToken cancellationToken) => ReadAsync(cancellationToken);
    Task IInsertionTransport.WriteAsync(InsertionFrame frame, CancellationToken cancellationToken) => WriteAsync(frame, cancellationToken);

    internal async Task<InsertionFrame> ReadAsync(CancellationToken cancellationToken)
    {
        var prefix = new byte[4];
        await ReadExactlyAsync(stream, prefix, cancellationToken).ConfigureAwait(false);
        var following = ValidateFollowingLength(prefix);
        var bytes = new byte[following + 4];
        prefix.CopyTo(bytes, 0);
        await ReadExactlyAsync(stream, bytes.AsMemory(4), cancellationToken).ConfigureAwait(false);
        return Parse(bytes);
    }

    internal async Task WriteAsync(InsertionFrame frame, CancellationToken cancellationToken)
    {
        var bytes = Encode(frame);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static int ValidateFollowingLength(ReadOnlySpan<byte> prefix)
    {
        if (prefix.Length != 4) throw Invalid();
        var length = BinaryPrimitives.ReadUInt32LittleEndian(prefix);
        if (length is < HeaderBytes or > MaximumFrameBytes - 4) throw Invalid();
        return checked((int)length);
    }

    internal static byte[] Encode(InsertionFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        Validate(frame);
        var total = checked(4 + HeaderBytes + frame.Body.Length);
        if (total > MaximumFrameBytes) throw Invalid();
        var result = new byte[total];
        BinaryPrimitives.WriteUInt32LittleEndian(result, checked((uint)(total - 4)));
        result[4] = (byte)'W'; result[5] = (byte)'D'; result[6] = (byte)'I'; result[7] = (byte)'1';
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(8), InsertionCall.CurrentProtocolVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(10), (ushort)frame.Kind);
        WriteGuid(frame.OperationId, result.AsSpan(12, 16));
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(28), frame.Generation);
        WriteGuid(frame.RequestId, result.AsSpan(36, 16));
        WriteGuid(frame.HelperEpoch, result.AsSpan(52, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(68), frame.RemainingBudgetMilliseconds);
        frame.Body.CopyTo(result, 72);
        return result;
    }

    internal static InsertionFrame Parse(ReadOnlySpan<byte> bytes)
    {
        try
        {
            if (bytes.Length < 4 || ValidateFollowingLength(bytes[..4]) != bytes.Length - 4) throw Invalid();
            if (!bytes.Slice(4, 4).SequenceEqual("WDI1"u8)) throw Invalid();
            if (BinaryPrimitives.ReadUInt16LittleEndian(bytes[8..]) != InsertionCall.CurrentProtocolVersion) throw Invalid();
            var rawKind = BinaryPrimitives.ReadUInt16LittleEndian(bytes[10..]);
            if (!Enum.IsDefined(typeof(InsertionMessageKind), rawKind)) throw Invalid();
            var frame = new InsertionFrame(
                (InsertionMessageKind)rawKind,
                ReadGuid(bytes.Slice(12, 16)),
                BinaryPrimitives.ReadInt64LittleEndian(bytes[28..]),
                ReadGuid(bytes.Slice(36, 16)),
                ReadGuid(bytes.Slice(52, 16)),
                BinaryPrimitives.ReadUInt32LittleEndian(bytes[68..]),
                bytes[72..].ToArray());
            Validate(frame);
            return frame;
        }
        catch (InsertionProtocolException) { throw; }
        catch (Exception error) when (error is ArgumentException or OverflowException) { throw Invalid(); }
    }

    internal static CaptureReply DecodeCaptureReply(InsertionFrame frame)
    {
        RequireKind(frame, InsertionMessageKind.CaptureReply);
        var identity = ReplyIdentity(frame);
        return frame.Body[0] switch
        {
            0 => new Captured(identity, new TargetToken(frame.HelperEpoch, ReadGuid(frame.Body.AsSpan(1, 16)))),
            1 => new CaptureRefused(identity, DecodeReason(frame.Body.AsSpan(1, 2))),
            _ => throw Invalid()
        };
    }

    internal static PrepareReply DecodePrepareReply(InsertionFrame frame)
    {
        RequireKind(frame, InsertionMessageKind.PrepareReply);
        var identity = ReplyIdentity(frame);
        return frame.Body[0] switch
        {
            0 => new Ready(identity, new PreparedTargetToken(frame.HelperEpoch, ReadGuid(frame.Body.AsSpan(1, 16)))),
            1 => new PrepareRefused(identity, DecodeReason(frame.Body.AsSpan(1, 2))),
            _ => throw Invalid()
        };
    }

    internal static ContextReply DecodeContextReply(InsertionFrame frame)
    {
        RequireKind(frame, InsertionMessageKind.ContextReply);
        var identity = ReplyIdentity(frame);
        if (frame.Body.Length == 3 && frame.Body[0] == 1)
            return new ContextRefused(identity, DecodeReason(frame.Body.AsSpan(1, 2)));
        if (frame.Body.Length != 43 || frame.Body[0] != 0) throw Invalid();
        try
        {
            var evidence = new PreparationEvidenceToken(frame.HelperEpoch, ReadGuid(frame.Body.AsSpan(1, 16)));
            var policy = new InsertionPolicySelection(
                ReadGuid(frame.Body.AsSpan(17, 16)),
                BinaryPrimitives.ReadUInt16LittleEndian(frame.Body.AsSpan(33, 2)),
                BinaryPrimitives.ReadUInt16LittleEndian(frame.Body.AsSpan(41, 2)),
                (InsertionCleanupCategory)frame.Body[35],
                (CleanupMode)frame.Body[36],
                (ExactTextReason)frame.Body[37]);
            var facts = new InsertionContextFacts(
                (ContextSentenceBoundary)frame.Body[38],
                (ContextSeparatorBoundary)frame.Body[39],
                (ContextSeparatorBoundary)frame.Body[40]);
            return new ContextReady(identity, evidence, facts, policy);
        }
        catch (Exception error) when (error is ArgumentException or OverflowException)
        {
            throw Invalid();
        }
    }

    internal static DispatchReply DecodeDispatchReply(InsertionFrame frame) =>
        DecodeDispatchReply(frame, InsertionCapabilities.ImplementedCandidateMask);

    internal static DispatchReply DecodeDispatchReply(InsertionFrame frame, InsertionCapabilities capabilities)
    {
        RequireKind(frame, InsertionMessageKind.DispatchReply);
        if (capabilities is not InsertionCapabilities.CandidateMask and not InsertionCapabilities.ImplementedCandidateMask and not InsertionCapabilities.TargetAddressedMask and not InsertionCapabilities.ExpectedTargetMask and not InsertionCapabilities.AutomaticEditableMask)
            throw Invalid();
        var identity = ReplyIdentity(frame);
        return frame.Body[0] switch
        {
            0 => new NoInputSubmitted(identity, DecodeReason(frame.Body.AsSpan(1, 2))),
            1 when !capabilities.HasFlag(InsertionCapabilities.TargetAddressedEditV1) || capabilities == InsertionCapabilities.AutomaticEditableMask => new SubmissionCount(identity, checked((int)BinaryPrimitives.ReadUInt32LittleEndian(frame.Body.AsSpan(1, 4)))),
            2 when capabilities.HasFlag(InsertionCapabilities.TargetAddressedEditV1) => new TargetedMutationAttempted(identity),
            _ => throw Invalid()
        };
    }

    internal static ObservationReply DecodeObservationReply(InsertionFrame frame, InsertionCapabilities capabilities)
    {
        RequireKind(frame, InsertionMessageKind.ObserveReply);
        var identity = ReplyIdentity(frame);
        return frame.Body[0] switch
        {
            0 when capabilities.HasFlag(InsertionCapabilities.ExactSpanObservationV1) => new ExactInsertedSpanObserved(identity),
            0 => throw Invalid(),
            1 => new ObservationUnconfirmed(identity, DecodeReason(frame.Body.AsSpan(1, 2))),
            _ => throw Invalid()
        };
    }

    internal static InsertionCapabilities DecodeHelloAckCapabilities(InsertionFrame frame,
        InsertionDispatchMode mode = InsertionDispatchMode.UnicodeKeyboardBatch, bool requireExpectedTarget = false)
    {
        RequireKind(frame, InsertionMessageKind.HelloAck);
        var capabilities = (InsertionCapabilities)BinaryPrimitives.ReadUInt32LittleEndian(frame.Body);
        var matches = mode switch
        {
            InsertionDispatchMode.UnicodeKeyboardBatch => !requireExpectedTarget && capabilities is InsertionCapabilities.CandidateMask or InsertionCapabilities.ImplementedCandidateMask,
            InsertionDispatchMode.TargetAddressedEdit => capabilities == (requireExpectedTarget ? InsertionCapabilities.ExpectedTargetMask : InsertionCapabilities.TargetAddressedMask),
            InsertionDispatchMode.AutomaticEditableField => capabilities == InsertionCapabilities.AutomaticEditableMask,
            _ => false
        };
        if (!matches) throw Invalid();
        return capabilities;
    }

    internal static byte[] EncodeHelloBody(IReadOnlyList<ushort> keys,
        InsertionDispatchMode mode = InsertionDispatchMode.UnicodeKeyboardBatch, bool requireExpectedTarget = false)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Count > 8 || keys.Any(key => key is 0 or > 255) || keys.Distinct().Count() != keys.Count) throw Invalid();
        var body = new byte[9 + keys.Count * 2];
        var capabilities = mode switch
        {
            InsertionDispatchMode.UnicodeKeyboardBatch when !requireExpectedTarget => InsertionCapabilities.ImplementedCandidateMask,
            InsertionDispatchMode.TargetAddressedEdit => requireExpectedTarget ? InsertionCapabilities.ExpectedTargetMask : InsertionCapabilities.TargetAddressedMask,
            InsertionDispatchMode.AutomaticEditableField => InsertionCapabilities.AutomaticEditableMask,
            _ => throw Invalid()
        };
        BinaryPrimitives.WriteUInt32LittleEndian(body, (uint)capabilities);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(6), InsertionPolicySnapshot.CurrentRulesRevision);
        body[8] = checked((byte)keys.Count);
        for (var index = 0; index < keys.Count; index++) BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(9 + index * 2), keys[index]);
        return body;
    }

    internal static byte[] EncodeCaptureBody(ExpectedInsertionTarget? target)
    {
        if (target is null) return [];
        var body = new byte[33];
        body[0] = 1;
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(1), target.TopWindow);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(9), target.FocusedWindow);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(17), target.ProcessId);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(21), target.ProcessCreationTime);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(29), target.GuiThreadId);
        return body;
    }

    private static void ValidateCaptureBody(byte[] body)
    {
        if (body.Length == 0) return;
        RequireLength(body, 33);
        if (body[0] != 1 || BinaryPrimitives.ReadUInt64LittleEndian(body.AsSpan(1)) == 0 ||
            BinaryPrimitives.ReadUInt64LittleEndian(body.AsSpan(9)) == 0 || BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(17)) == 0 ||
            BinaryPrimitives.ReadUInt64LittleEndian(body.AsSpan(21)) == 0 || BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(29)) == 0)
            throw Invalid();
    }

    internal static byte[] EncodeContextBody(Guid target, InsertionPolicySnapshot snapshot)
    {
        if (target == Guid.Empty) throw Invalid();
        ArgumentNullException.ThrowIfNull(snapshot);
        var size = 37 + snapshot.Entries.Sum(entry => 5 + checked(entry.ProcessBasename.Length * 2));
        var body = new byte[size];
        WriteGuid(target, body);
        WriteGuid(snapshot.SnapshotId, body.AsSpan(16));
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(32), snapshot.RulesRevision);
        body[34] = snapshot.Enabled ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(35), checked((ushort)snapshot.Entries.Count));
        var offset = 37;
        foreach (var entry in snapshot.Entries)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(offset), entry.Slot);
            body[offset + 2] = (byte)entry.Flags;
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(offset + 3), checked((ushort)entry.ProcessBasename.Length));
            Encoding.Unicode.GetBytes(entry.ProcessBasename, body.AsSpan(offset + 5));
            offset += 5 + entry.ProcessBasename.Length * 2;
        }
        return body;
    }

    internal static byte[] EncodeTokenBody(Guid token) { if (token == Guid.Empty) throw Invalid(); var body = new byte[16]; WriteGuid(token, body); return body; }

    internal static byte[] EncodeTextBody(Guid token, string text)
    {
        if (token == Guid.Empty) throw Invalid();
        ValidateText(text);
        var body = new byte[20 + text.Length * 2];
        WriteGuid(token, body);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(16), checked((uint)text.Length));
        Encoding.Unicode.GetBytes(text, body.AsSpan(20));
        return body;
    }

    private static void Validate(InsertionFrame frame)
    {
        if (frame.Body is null || frame.RequestId == Guid.Empty || frame.Generation < 0) throw Invalid();
        switch (frame.Kind)
        {
            case InsertionMessageKind.Hello:
                RequireControl(frame, epochEmpty: true, requestBudget: true, 5000); ValidateHello(frame.Body); break;
            case InsertionMessageKind.HelloAck:
                RequireControlReply(frame, epochEmpty: false); ValidateHelloAck(frame.Body); break;
            case InsertionMessageKind.Shutdown:
                RequireControl(frame, epochEmpty: false, requestBudget: true, 250); RequireLength(frame.Body, 0); break;
            case InsertionMessageKind.Bye:
                RequireControlReply(frame, epochEmpty: false); RequireLength(frame.Body, 0); break;
            case InsertionMessageKind.Cancel:
                RequireOrdinaryIdentity(frame, reply: false, maximumBudget: 250); RequireNonemptyGuidBody(frame.Body); break;
            case InsertionMessageKind.CancelAck:
                RequireOrdinaryIdentity(frame, reply: true, maximumBudget: 0); RequireLength(frame.Body, 0); break;
            case InsertionMessageKind.Capture:
                RequireOrdinaryIdentity(frame, reply: false, maximumBudget: 1000); ValidateCaptureBody(frame.Body); break;
            case InsertionMessageKind.Context:
                RequireOrdinaryIdentity(frame, reply: false, maximumBudget: 1000); ValidateContextRequest(frame.Body); break;
            case InsertionMessageKind.Prepare:
            case InsertionMessageKind.Dispatch:
                RequireOrdinaryIdentity(frame, reply: false, maximumBudget: 1000); ValidateTextBody(frame.Body); break;
            case InsertionMessageKind.Observe:
                RequireOrdinaryIdentity(frame, reply: false, maximumBudget: 2000); RequireNonemptyGuidBody(frame.Body); break;
            case InsertionMessageKind.CaptureReply: ValidateOrdinaryReply(frame); ValidateTaggedTokenOrReason(frame.Body); break;
            case InsertionMessageKind.ContextReply: ValidateOrdinaryReply(frame); ValidateContextReply(frame.Body); break;
            case InsertionMessageKind.PrepareReply: ValidateOrdinaryReply(frame); ValidateTaggedTokenOrReason(frame.Body); break;
            case InsertionMessageKind.DispatchReply: ValidateOrdinaryReply(frame); ValidateDispatchReply(frame.Body); break;
            case InsertionMessageKind.ObserveReply: ValidateOrdinaryReply(frame); ValidateObservationReply(frame.Body); break;
            default: throw Invalid();
        }
    }

    private static void RequireControl(InsertionFrame frame, bool epochEmpty, bool requestBudget, uint maximum)
    {
        if (frame.OperationId != Guid.Empty || frame.Generation != 0 || (epochEmpty != (frame.HelperEpoch == Guid.Empty))) throw Invalid();
        if (!requestBudget || frame.RemainingBudgetMilliseconds is 0 || frame.RemainingBudgetMilliseconds > maximum) throw Invalid();
    }

    private static void RequireControlReply(InsertionFrame frame, bool epochEmpty)
    {
        if (frame.OperationId != Guid.Empty || frame.Generation != 0 || (epochEmpty != (frame.HelperEpoch == Guid.Empty)) || frame.RemainingBudgetMilliseconds != 0) throw Invalid();
    }

    private static void RequireOrdinaryIdentity(InsertionFrame frame, bool reply, uint maximumBudget)
    {
        if (frame.OperationId == Guid.Empty || frame.Generation <= 0 || frame.HelperEpoch == Guid.Empty) throw Invalid();
        if (reply ? frame.RemainingBudgetMilliseconds != 0 : frame.RemainingBudgetMilliseconds is 0 || frame.RemainingBudgetMilliseconds > maximumBudget) throw Invalid();
    }

    private static void ValidateOrdinaryReply(InsertionFrame frame) => RequireOrdinaryIdentity(frame, reply: true, maximumBudget: 0);
    private static void ValidateHello(byte[] body)
    {
        if (body.Length < 9 || BinaryPrimitives.ReadUInt32LittleEndian(body) is not (uint)InsertionCapabilities.ImplementedCandidateMask and not (uint)InsertionCapabilities.TargetAddressedMask and not (uint)InsertionCapabilities.ExpectedTargetMask and not (uint)InsertionCapabilities.AutomaticEditableMask ||
            BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(4)) != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(6)) != InsertionPolicySnapshot.CurrentRulesRevision ||
            body[8] > 8 || body.Length != 9 + body[8] * 2) throw Invalid();
        var seen = new HashSet<ushort>();
        for (var index = 0; index < body[8]; index++)
        {
            var key = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(9 + index * 2));
            if (key is 0 or > 255 || !seen.Add(key)) throw Invalid();
        }
    }

    private static void ValidateHelloAck(byte[] body)
    {
        RequireLength(body, 24);
        var capabilities = BinaryPrimitives.ReadUInt32LittleEndian(body);
        if (capabilities is not (uint)InsertionCapabilities.CandidateMask and not (uint)InsertionCapabilities.ImplementedCandidateMask and not (uint)InsertionCapabilities.TargetAddressedMask and not (uint)InsertionCapabilities.ExpectedTargetMask and not (uint)InsertionCapabilities.AutomaticEditableMask ||
            BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(4)) != MaximumFrameBytes ||
            BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(8)) != MaximumUtf16Units ||
            BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(12)) != MaximumEvents ||
            BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(16)) != TargetLeaseMilliseconds ||
            BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(20)) != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(22)) != InsertionPolicySnapshot.CurrentRulesRevision) throw Invalid();
    }

    private static void ValidateContextRequest(byte[] body)
    {
        if (body.Length < 37 || ReadGuid(body) == Guid.Empty || ReadGuid(body.AsSpan(16)) == Guid.Empty ||
            BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(32)) != InsertionPolicySnapshot.CurrentRulesRevision ||
            body[34] > 1) throw Invalid();
        var count = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(35));
        if (count > InsertionPolicySnapshot.MaximumEntries) throw Invalid();
        var offset = 37;
        string? previous = null;
        for (var index = 0; index < count; index++)
        {
            if (offset > body.Length - 5) throw Invalid();
            var slot = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(offset));
            var flags = body[offset + 2];
            var units = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(offset + 3));
            if (slot != index + 1 || flags is < 1 or > 3 || units is 0 or > InsertionPolicyEntry.MaximumProcessBasenameUnits ||
                offset + 5 + checked(units * 2) > body.Length) throw Invalid();
            string name;
            try { name = StrictUtf16LittleEndian.GetString(body.AsSpan(offset + 5, units * 2)); }
            catch (DecoderFallbackException) { throw Invalid(); }
            if (name.Length == 0 || name.Any(unit => unit is < '!' or > '~' or '/' or '\\' or >= 'A' and <= 'Z'))
                throw Invalid();
            if (previous is not null && string.CompareOrdinal(previous, name) >= 0) throw Invalid();
            previous = name;
            offset += 5 + units * 2;
        }
        if (offset != body.Length) throw Invalid();
    }

    private static void ValidateContextReply(byte[] body)
    {
        if (body.Length == 3 && body[0] == 1) { _ = DecodeReason(body.AsSpan(1)); return; }
        if (body.Length != 43 || body[0] != 0 || ReadGuid(body.AsSpan(1)) == Guid.Empty ||
            ReadGuid(body.AsSpan(17)) == Guid.Empty) throw Invalid();
    }

    private static void ValidateTaggedTokenOrReason(byte[] body)
    {
        if (body.Length == 17 && body[0] == 0) { if (ReadGuid(body.AsSpan(1)) == Guid.Empty) throw Invalid(); return; }
        if (body.Length == 3 && body[0] == 1) { _ = DecodeReason(body.AsSpan(1)); return; }
        throw Invalid();
    }

    private static void ValidateDispatchReply(byte[] body)
    {
        if (body.Length == 3 && body[0] == 0) { _ = DecodeReason(body.AsSpan(1)); return; }
        if (body.Length == 5 && body[0] == 1 && BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(1)) <= MaximumEvents) return;
        if (body.Length == 1 && body[0] == 2) return;
        throw Invalid();
    }

    private static void ValidateObservationReply(byte[] body)
    {
        if (body.Length == 1 && body[0] == 0) return;
        if (body.Length == 3 && body[0] == 1) { _ = DecodeReason(body.AsSpan(1)); return; }
        throw Invalid();
    }

    private static void ValidateTextBody(byte[] body)
    {
        if (body.Length < 22 || ReadGuid(body) == Guid.Empty) throw Invalid();
        var count = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(16));
        if (count is 0 or > MaximumUtf16Units || body.Length != 20 + checked((int)count * 2)) throw Invalid();
        try { ValidateText(StrictUtf16LittleEndian.GetString(body.AsSpan(20))); }
        catch (DecoderFallbackException) { throw Invalid(); }
    }

    private static void ValidateText(string text)
    {
        if (text is null || text.Length is 0 or > (int)MaximumUtf16Units) throw Invalid();
        for (var index = 0; index < text.Length; index++)
        {
            var unit = text[index];
            if (char.IsHighSurrogate(unit)) { if (++index >= text.Length || !char.IsLowSurrogate(text[index])) throw Invalid(); continue; }
            if (char.IsLowSurrogate(unit) || unit is <= '\u001f' or >= '\u007f' and <= '\u009f' or '\u2028' or '\u2029') throw Invalid();
        }
    }

    private static void RequireNonemptyGuidBody(byte[] body) { RequireLength(body, 16); if (ReadGuid(body) == Guid.Empty) throw Invalid(); }
    private static void RequireLength(byte[] body, int expected) { if (body.Length != expected) throw Invalid(); }
    private static void RequireKind(InsertionFrame frame, InsertionMessageKind expected) { if (frame.Kind != expected) throw Invalid(); Validate(frame); }
    private static InsertionReplyIdentity ReplyIdentity(InsertionFrame frame) => new(InsertionCall.CurrentProtocolVersion, frame.OperationId, frame.Generation, frame.RequestId, frame.HelperEpoch);
    private static InsertionRefusalReason DecodeReason(ReadOnlySpan<byte> bytes)
    {
        var value = BinaryPrimitives.ReadUInt16LittleEndian(bytes);
        if (value > 12) throw Invalid();
        return (InsertionRefusalReason)value;
    }

    private static void WriteGuid(Guid value, Span<byte> destination)
    {
        if (!value.TryWriteBytes(destination, bigEndian: true, out var written) || written != 16) throw Invalid();
    }
    private static Guid ReadGuid(ReadOnlySpan<byte> bytes) => new(bytes[..16], bigEndian: true);
    private static InsertionProtocolException Invalid() => new();
    private static async Task ReadExactlyAsync(Stream source, Memory<byte> destination, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < destination.Length)
        {
            var read = await source.ReadAsync(destination[offset..], cancellationToken).ConfigureAwait(false);
            if (read == 0) throw Invalid();
            offset += read;
        }
    }
}
