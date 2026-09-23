using WhisperDesk.Core;
using System.Text.Json;

namespace WhisperDesk.Core.Tests;

public sealed class InsertionWireTests
{
    [Fact]
    public void ExpectedCaptureUsesSharedIdentityBytesAndStrictNegotiation()
    {
        var expected = new ExpectedInsertionTarget(0x0102030405060708, 0x1112131415161718,
            0x21222324, 0x3132333435363738, 0x41424344);
        var body = InsertionWire.EncodeCaptureBody(expected);
        Assert.Equal(Hex("expected_capture_body_hex"), body);
        var capture = new InsertionFrame(InsertionMessageKind.Capture, Operation, 1, Request, Epoch, 1000, body);
        Assert.Equal(body, InsertionWire.Parse(InsertionWire.Encode(capture)).Body);
        Assert.Equal(61u, BitConverter.ToUInt32(InsertionWire.EncodeHelloBody([], InsertionDispatchMode.TargetAddressedEdit, true)));
        Assert.Equal(61u, DecodeHelloAckCapabilities(61, InsertionDispatchMode.TargetAddressedEdit, true));
        Assert.Throws<InsertionProtocolException>(() => DecodeHelloAckCapabilities(29, InsertionDispatchMode.TargetAddressedEdit, true));
        Assert.Throws<InsertionProtocolException>(() => DecodeHelloAckCapabilities(61, InsertionDispatchMode.TargetAddressedEdit));
        Assert.Throws<InsertionProtocolException>(() => DecodeHelloAckCapabilities(61));
        Assert.Throws<InsertionProtocolException>(() => InsertionWire.EncodeHelloBody([], requireExpectedTarget: true));
        Assert.Throws<ArgumentException>(() => new WindowsInsertionSettings(Path.GetFullPath("insertion-host.exe"), [], expectedTarget: expected));
        var settings = new WindowsInsertionSettings(Path.GetFullPath("insertion-host.exe"), [],
            dispatchMode: InsertionDispatchMode.TargetAddressedEdit, expectedTarget: expected);
        Assert.Same(expected, settings.ExpectedTarget);
        var automaticSettings = new WindowsInsertionSettings(Path.GetFullPath("insertion-host.exe"), [],
            dispatchMode: InsertionDispatchMode.AutomaticEditableField, expectedTarget: expected);
        Assert.Same(expected, automaticSettings.ExpectedTarget);
        Assert.IsType<TargetedMutationAttempted>(InsertionWire.DecodeDispatchReply(DispatchFrame([2]), InsertionCapabilities.ExpectedTargetMask));
        Assert.Throws<InsertionProtocolException>(() => InsertionWire.DecodeDispatchReply(DispatchFrame([1, 2, 0, 0, 0]), InsertionCapabilities.ExpectedTargetMask));
    }

    [Fact]
    public void ExpectedCaptureRejectsIncompleteIdentityAndMalformedWireForms()
    {
        for (var field = 0; field < 5; field++)
        {
            var values = new ulong[] { 1, 1, 1, 1, 1 };
            values[field] = 0;
            Assert.Throws<ArgumentException>(() => new ExpectedInsertionTarget(values[0], values[1], (uint)values[2], values[3], (uint)values[4]));
        }
        var valid = Hex("expected_capture_body_hex");
        foreach (var (offset, count) in new[] { (1, 8), (9, 8), (17, 4), (21, 8), (29, 4) })
        {
            var body = valid.ToArray();
            Array.Clear(body, offset, count);
            Assert.Throws<InsertionProtocolException>(() => InsertionWire.Encode(new(InsertionMessageKind.Capture, Operation, 1, Request, Epoch, 1000, body)));
        }
        foreach (var length in new[] { 1, 32, 34 })
        {
            var body = valid.ToArray();
            Array.Resize(ref body, length);
            Assert.Throws<InsertionProtocolException>(() => InsertionWire.Encode(new(InsertionMessageKind.Capture, Operation, 1, Request, Epoch, 1000, body)));
        }
        valid[0] = 2;
        Assert.Throws<InsertionProtocolException>(() => InsertionWire.Encode(new(InsertionMessageKind.Capture, Operation, 1, Request, Epoch, 1000, valid)));
    }

    [Fact]
    public void ParentSmartSpacingFlagDoesNotChangeHelperContextBytes()
    {
        var id = Guid.NewGuid();
        var entries = new[] { new InsertionPolicyEntry(1, "outlook.exe", InsertionPolicyEntryFlags.Disabled) };
        var on = new InsertionPolicySnapshot(id, 1, true, entries, true);
        var off = new InsertionPolicySnapshot(id, 1, true, entries, false);
        var target = Guid.NewGuid();
        Assert.Equal(InsertionWire.EncodeContextBody(target, on), InsertionWire.EncodeContextBody(target, off));
    }

    private static readonly JsonElement Vectors = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "insertion-wire-v2.json"))).RootElement.Clone();
    private static readonly Guid Operation = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
    private static readonly Guid Request = Guid.Parse("10213243-5465-7687-98a9-bacbdcedfe0f");
    private static readonly Guid Epoch = Guid.Parse("ffeeddcc-bbaa-9988-7766-554433221100");

    [Fact]
    public void CaptureGoldenVectorUsesCanonicalUuidNetworkOrder()
    {
        var frame = new InsertionFrame(InsertionMessageKind.Capture, Operation, 1, Request, Epoch, 1000, []);
        Assert.Equal(
            Vectors.GetProperty("capture_frame_hex").GetString(),
            Convert.ToHexString(InsertionWire.Encode(frame)).ToLowerInvariant());
        Assert.Equal(frame, InsertionWire.Parse(InsertionWire.Encode(frame)));
    }

    [Fact]
    public void SharedFixtureRequiresStrictProtocolVersionTwo()
    {
        Assert.Equal(2, Vectors.GetProperty("protocol_version").GetInt32());
        Assert.Equal(2, InsertionCall.CurrentProtocolVersion);
        Assert.Throws<InsertionProtocolException>(() =>
            InsertionWire.Parse(Convert.FromHexString(Vectors.GetProperty("v1_capture_frame_hex").GetString()!)));
    }

    [Fact]
    public void SharedFixtureDrivesExactHelloAndContextBodies()
    {
        Assert.Equal(Hex("hello_body_hex"), InsertionWire.EncodeHelloBody([17, 240]));
        Assert.Equal(Hex("context_request_body_hex"), InsertionWire.EncodeContextBody(
            Guid.Parse(Vectors.GetProperty("target").GetString()!),
            new InsertionPolicySnapshot(
                Guid.Parse(Vectors.GetProperty("snapshot").GetString()!), 1, true,
                [new InsertionPolicyEntry(1, "outlook.exe", InsertionPolicyEntryFlags.Disabled)])));

        var ack = new InsertionFrame(InsertionMessageKind.HelloAck, Guid.Empty, 0, Request, Epoch, 0, Hex("hello_ack_body_hex"));
        Assert.Equal(InsertionCapabilities.ImplementedCandidateMask, InsertionWire.DecodeHelloAckCapabilities(ack));

        var reply = new InsertionFrame(InsertionMessageKind.ContextReply, Operation, 1, Request, Epoch, 0, Hex("context_success_body_hex"));
        var ready = Assert.IsType<ContextReady>(InsertionWire.DecodeContextReply(reply));
        Assert.Equal(Guid.Parse(Vectors.GetProperty("evidence").GetString()!), ready.Evidence.Value);
        Assert.Equal(Guid.Parse(Vectors.GetProperty("snapshot").GetString()!), ready.Policy.SnapshotId);
        Assert.Equal(InsertionCleanupCategory.Email, ready.Policy.Category);
        Assert.Equal(ContextSentenceBoundary.Continuation, ready.Facts.Sentence);
        Assert.Equal(ContextSeparatorBoundary.Permit, ready.Facts.Leading);
        Assert.Equal(ContextSeparatorBoundary.Suppress, ready.Facts.Trailing);
        Assert.Equal((ushort)1, ready.Policy.MatchedSlot);
    }

    [Fact]
    public void RejectsMalformedContextBodiesAndPreContextCapabilityMasks()
    {
        foreach (var hex in Vectors.GetProperty("invalid_context_bodies_hex").EnumerateArray())
        {
            var frame = new InsertionFrame(InsertionMessageKind.ContextReply, Operation, 1, Request, Epoch, 0,
                Convert.FromHexString(hex.GetString()!));
            Assert.Throws<InsertionProtocolException>(() => InsertionWire.DecodeContextReply(frame));
        }
        Assert.Throws<InsertionProtocolException>(() => DecodeHelloAckCapabilities(7));
        Assert.Equal(11u, DecodeHelloAckCapabilities(11));
        Assert.Equal(15u, DecodeHelloAckCapabilities(15));
    }

    [Fact]
    public void RejectsHighBitGenerationBeforeBodyUse()
    {
        var bytes = InsertionWire.Encode(new InsertionFrame(InsertionMessageKind.Capture, Operation, 1, Request, Epoch, 1000, []));
        bytes[28] = 0x00;
        bytes[35] = 0x80;
        Assert.Throws<InsertionProtocolException>(() => InsertionWire.Parse(bytes));
    }

    [Theory]
    [InlineData(67)]
    [InlineData(32765)]
    public void RejectsInvalidFollowingByteLengthBeforeAllocation(int length)
    {
        var prefix = BitConverter.GetBytes(length);
        Assert.Throws<InsertionProtocolException>(() => InsertionWire.ValidateFollowingLength(prefix));
    }

    [Fact]
    public void RejectsUnknownRefusalAndTrailingAlternativeBytes()
    {
        Assert.Throws<InsertionProtocolException>(() => InsertionWire.DecodeCaptureReply(
            new InsertionFrame(InsertionMessageKind.CaptureReply, Operation, 1, Request, Epoch, 0, [1, 13, 0])));
        Assert.Throws<InsertionProtocolException>(() => InsertionWire.DecodeCaptureReply(
            new InsertionFrame(InsertionMessageKind.CaptureReply, Operation, 1, Request, Epoch, 0, [1, 0, 0, 0])));
    }

    [Fact]
    public void RejectsExactObservationWhenCapabilityWasNotAdvertised()
    {
        var frame = new InsertionFrame(InsertionMessageKind.ObserveReply, Operation, 1, Request, Epoch, 0, [0]);
        Assert.Throws<InsertionProtocolException>(() => InsertionWire.DecodeObservationReply(frame, InsertionCapabilities.CandidateMask));
    }

    [Fact]
    public void AcceptsOnlyContextCapableCandidateMasks()
    {
        Assert.Equal(11u, DecodeHelloAckCapabilities(11));
        Assert.Equal(15u, DecodeHelloAckCapabilities(15));
        Assert.Throws<InsertionProtocolException>(() => DecodeHelloAckCapabilities(1));
        Assert.Throws<InsertionProtocolException>(() => DecodeHelloAckCapabilities(7));
    }

    [Fact]
    public void DispatchModesAdvertiseAndRequireTheirExactCapabilityFamilies()
    {
        Assert.Equal(15u, BitConverter.ToUInt32(InsertionWire.EncodeHelloBody([17, 240]), 0));
        Assert.Equal(29u, BitConverter.ToUInt32(
            InsertionWire.EncodeHelloBody([17, 240], InsertionDispatchMode.TargetAddressedEdit), 0));

        Assert.Equal(29u, DecodeHelloAckCapabilities(29, InsertionDispatchMode.TargetAddressedEdit));
        Assert.Throws<InsertionProtocolException>(() =>
            DecodeHelloAckCapabilities(15, InsertionDispatchMode.TargetAddressedEdit));
        Assert.Throws<InsertionProtocolException>(() => DecodeHelloAckCapabilities(29));
        Assert.Throws<InsertionProtocolException>(() =>
            InsertionWire.EncodeHelloBody([], (InsertionDispatchMode)99));
        Assert.Equal(127u, BitConverter.ToUInt32(
            InsertionWire.EncodeHelloBody([17, 240], InsertionDispatchMode.AutomaticEditableField), 0));
        Assert.Equal(127u, DecodeHelloAckCapabilities(127, InsertionDispatchMode.AutomaticEditableField));
        Assert.Equal(127u, DecodeHelloAckCapabilities(127, InsertionDispatchMode.AutomaticEditableField, true));
        Assert.Throws<InsertionProtocolException>(() =>
            DecodeHelloAckCapabilities(29, InsertionDispatchMode.AutomaticEditableField));
    }

    [Fact]
    public void DispatchRepliesRemainModeSpecificAndTargetedAttemptHasNoCount()
    {
        var refusal = DispatchFrame([0, 0, 0]);
        var legacy = DispatchFrame([1, 3, 0, 0, 0]);
        var targeted = DispatchFrame([2]);

        Assert.IsType<NoInputSubmitted>(InsertionWire.DecodeDispatchReply(refusal));
        Assert.Equal(3, Assert.IsType<SubmissionCount>(InsertionWire.DecodeDispatchReply(legacy)).AcceptedEvents);
        Assert.IsType<NoInputSubmitted>(InsertionWire.DecodeDispatchReply(
            refusal, InsertionCapabilities.TargetAddressedMask));
        Assert.IsType<TargetedMutationAttempted>(InsertionWire.DecodeDispatchReply(
            targeted, InsertionCapabilities.TargetAddressedMask));
        Assert.Throws<InsertionProtocolException>(() => InsertionWire.DecodeDispatchReply(targeted));
        Assert.Throws<InsertionProtocolException>(() => InsertionWire.DecodeDispatchReply(
            legacy, InsertionCapabilities.TargetAddressedMask));
        Assert.Throws<InsertionProtocolException>(() => InsertionWire.Parse(
            InsertionWire.Encode(DispatchFrame([2, 0]))));
    }

    [Fact]
    public void AutomaticEditableFieldAcceptsEitherDispatchReceiptWithoutLegacyFallback()
    {
        var count = DispatchFrame([1, 3, 0, 0, 0]);
        var targeted = DispatchFrame([2]);
        Assert.Equal(3, Assert.IsType<SubmissionCount>(InsertionWire.DecodeDispatchReply(
            count, InsertionCapabilities.AutomaticEditableMask)).AcceptedEvents);
        Assert.IsType<TargetedMutationAttempted>(InsertionWire.DecodeDispatchReply(
            targeted, InsertionCapabilities.AutomaticEditableMask));
        Assert.Throws<InsertionProtocolException>(() => InsertionWire.DecodeDispatchReply(
            targeted, InsertionCapabilities.ImplementedCandidateMask));
        Assert.Throws<InsertionProtocolException>(() => InsertionWire.DecodeDispatchReply(
            count, InsertionCapabilities.TargetAddressedMask));
    }

    [Fact]
    public void ExactObservationSuccessDecodesOnlyWithNegotiatedCapability()
    {
        var frame = new InsertionFrame(InsertionMessageKind.ObserveReply, Operation, 1, Request, Epoch, 0, [0]);
        Assert.IsType<ExactInsertedSpanObserved>(InsertionWire.DecodeObservationReply(
            frame,
            InsertionCapabilities.CandidateMask | InsertionCapabilities.ExactSpanObservationV1));
        Assert.Throws<InsertionProtocolException>(() =>
            InsertionWire.DecodeObservationReply(frame, InsertionCapabilities.CandidateMask));
    }

    [Fact]
    public async Task ReadsFragmentedFrameAndRejectsTruncation()
    {
        var encoded = InsertionWire.Encode(new InsertionFrame(InsertionMessageKind.Capture, Operation, 1, Request, Epoch, 1000, []));
        await using var fragmented = new FragmentedReadStream(encoded, 1);
        Assert.Equal(InsertionMessageKind.Capture, (await new InsertionWire(fragmented).ReadAsync(default)).Kind);
        await using var truncated = new MemoryStream(encoded[..^1]);
        await Assert.ThrowsAsync<InsertionProtocolException>(() => new InsertionWire(truncated).ReadAsync(default));
    }

    [Fact]
    public void RejectsMalformedUtf16BeforePayloadConstruction()
    {
        var body = InsertionWire.EncodeTextBody(Guid.Parse("11111111-2222-3333-4444-555555555555"), "valid");
        body[16] = 1; body[17] = 0; body[18] = 0; body[19] = 0;
        body[20] = 0x00; body[21] = 0xd8;
        Array.Resize(ref body, 22);
        var frame = new InsertionFrame(InsertionMessageKind.Prepare, Operation, 1, Request, Epoch, 1000, body);
        Assert.Throws<InsertionProtocolException>(() => InsertionWire.Encode(frame));
    }

    private sealed class FragmentedReadStream(byte[] bytes, int fragment) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(fragment, buffer.Length)], cancellationToken);
    }

    private static byte[] Hex(string property) =>
        Convert.FromHexString(Vectors.GetProperty(property).GetString()!);


    private static InsertionFrame DispatchFrame(byte[] body) =>
        new(InsertionMessageKind.DispatchReply, Operation, 1, Request, Epoch, 0, body);

    private static uint DecodeHelloAckCapabilities(uint capabilities,
        InsertionDispatchMode mode = InsertionDispatchMode.UnicodeKeyboardBatch, bool requireExpectedTarget = false)
    {
        var body = new byte[24];
        BitConverter.GetBytes(capabilities).CopyTo(body, 0);
        BitConverter.GetBytes(InsertionWire.MaximumFrameBytes).CopyTo(body, 4);
        BitConverter.GetBytes(InsertionWire.MaximumUtf16Units).CopyTo(body, 8);
        BitConverter.GetBytes(InsertionWire.MaximumEvents).CopyTo(body, 12);
        BitConverter.GetBytes(InsertionWire.TargetLeaseMilliseconds).CopyTo(body, 16);
        BitConverter.GetBytes((ushort)1).CopyTo(body, 20);
        BitConverter.GetBytes((ushort)1).CopyTo(body, 22);
        var frame = new InsertionFrame(InsertionMessageKind.HelloAck, Guid.Empty, 0, Request, Epoch, 0, body);
        var parsed = InsertionWire.Parse(InsertionWire.Encode(frame));
        return (uint)InsertionWire.DecodeHelloAckCapabilities(parsed, mode, requireExpectedTarget);
    }
}
