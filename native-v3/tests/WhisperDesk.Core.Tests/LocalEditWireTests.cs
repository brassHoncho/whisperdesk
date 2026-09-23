using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace WhisperDesk.Core.Tests;

public sealed class LocalEditWireTests
{
    private static readonly Guid Session = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
    private static readonly Guid Attempt = Guid.Parse("10213243-5465-7687-98a9-bacbdcedfe0f");
    private static readonly byte[] Engine = Enumerable.Range(1, 20).Select(i => (byte)i).ToArray();
    private static readonly byte[] Build = Enumerable.Range(21, 32).Select(i => (byte)i).ToArray();
    private static readonly byte[] Model = Enumerable.Range(53, 32).Select(i => (byte)i).ToArray();
    private static readonly byte[] Template = Enumerable.Range(85, 32).Select(i => (byte)i).ToArray();

    [Fact]
    public void GoldenHelloUsesExactHeaderAndNetworkOrderGuids()
    {
        var bytes = LocalEditWire.EncodeHello(Session, Attempt, Engine, Build);
        Assert.Equal(102, bytes.Length);
        Assert.Equal("57444556010001003600000000112233445566778899aabbccddeeff102132435465768798a9bacbdcedfe0f00000000", Convert.ToHexString(bytes[..48]).ToLowerInvariant());
        Assert.Equal(Engine, bytes[48..68]);
        Assert.Equal(Build, bytes[68..100]);
        Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(100)));
    }

    [Fact]
    public async Task FragmentedHelloAndCombinedFramesDecodeExactly()
    {
        var stream = new FakeDuplexStream();
        var hello = LocalEditWire.EncodeHello(Session, Attempt, Engine, Build);
        var failure = LocalEditWire.EncodeFailure(Session, Attempt, LocalEditWireFailure.OutputLimit);
        var combined = hello.Concat(failure).ToArray();
        stream.Feed(combined[..3], combined[3..49], combined[49..]);
        stream.CompleteReads();
        var wire = new LocalEditWire(stream);

        var first = Assert.IsType<LocalEditHello>(await wire.ReadPeerAsync(CancellationToken.None));
        var second = Assert.IsType<LocalEditWireFailureMessage>(await wire.ReadPeerAsync(CancellationToken.None));
        Assert.Equal(Session, first.SessionId);
        Assert.Equal(Attempt, first.AttemptId);
        Assert.Equal(LocalEditWireFailure.OutputLimit, second.Failure);
        Assert.Equal("LocalEditWireFailureMessage([redacted])", second.ToString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(12)]
    [InlineData(65535)]
    public void InvalidFailureCodesAreRejected(int code)
    {
        var bytes = LocalEditWire.EncodeFailure(Session, Attempt, LocalEditWireFailure.InvalidRequest);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(48), checked((ushort)code));
        Assert.Throws<LocalEditProtocolException>(() => LocalEditWire.ParsePeerFrame(bytes));
    }

    [Theory]
    [InlineData(1, LocalEditStatus.InvalidRequest)]
    [InlineData(2, LocalEditStatus.InputTooLarge)]
    [InlineData(3, LocalEditStatus.UnsupportedControlContent)]
    [InlineData(4, LocalEditStatus.ModelUnavailable)]
    [InlineData(5, LocalEditStatus.ModelIdentityMismatch)]
    [InlineData(6, LocalEditStatus.UnsupportedModelOrTemplate)]
    [InlineData(7, LocalEditStatus.ContextLimit)]
    [InlineData(8, LocalEditStatus.OutputLimit)]
    [InlineData(9, LocalEditStatus.EmptyCandidate)]
    [InlineData(10, LocalEditStatus.GenerationFailed)]
    [InlineData(11, LocalEditStatus.RuntimeUnavailable)]
    public void AllFiniteWireFailuresMapExplicitly(int code, LocalEditStatus expected) =>
        Assert.Equal(expected, LocalEditWire.MapFailure(
            Assert.IsType<LocalEditWireFailureMessage>(LocalEditWire.ParsePeerFrame(
                HandFrame(LocalEditMessageKind.Failure, 1, [(byte)code, 0]))).Failure));

    [Fact]
    public void OversizeUnknownWrongDirectionAndTrailingFramesAreRejected()
    {
        var hello = LocalEditWire.EncodeHello(Session, Attempt, Engine, Build);
        var huge = hello.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(huge.AsSpan(8), 32769);
        Assert.Throws<LocalEditProtocolException>(() => LocalEditWire.ParsePeerFrame(huge));
        var unknown = hello.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(unknown.AsSpan(6), 99);
        Assert.Throws<LocalEditProtocolException>(() => LocalEditWire.ParsePeerFrame(unknown));

        var begin = LocalEditWire.EncodeBegin(Session, Attempt, "x", "y", @"C:\models\fixture.gguf", 7, Model, LocalEditTemplateProfileId.SyntheticFixture);
        Assert.Throws<LocalEditProtocolException>(() => LocalEditWire.ParsePeerFrame(begin));
        Assert.Throws<LocalEditProtocolException>(() => LocalEditWire.ParsePeerFrame(hello.Concat(new byte[] { 1 }).ToArray()));
    }

    [Fact]
    public void HeaderMagicVersionLengthAndIdentityAreStrict()
    {
        var valid = LocalEditWire.EncodeHello(Session, Attempt, Engine, Build);
        foreach (var mutate in new Action<byte[]>[]
        {
            bytes => bytes[0] = (byte)'X',
            bytes => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4), 2),
            bytes => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), 32769),
            bytes => bytes.AsSpan(12, 16).Clear(),
            bytes => bytes.AsSpan(28, 16).Clear(),
            bytes => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(44), 1)
        })
        {
            var malformed = valid.ToArray();
            mutate(malformed);
            Assert.Throws<LocalEditProtocolException>(() => LocalEditWire.ParsePeerFrame(malformed));
        }
    }

    [Fact]
    public void CandidateRejectsInvalidUtf8ZeroDiscriminantsAndTrailingBody()
    {
        var valid = LocalEditWire.EncodeCandidate(Session, Attempt, "ok", 7, Model, Template,
            LocalEditTemplateProfileId.SyntheticFixture, 1, 1, LocalEditFinishReason.EndOfGeneration,
            LocalEditDevice.Cpu, LocalEditDevice.Unverified);
        var invalidUtf8 = valid.ToArray();
        invalidUtf8[52] = 0xff;
        Assert.Throws<LocalEditProtocolException>(() => LocalEditWire.ParsePeerFrame(invalidUtf8));

        foreach (var bodyOffset in new[] { valid.Length - 3, valid.Length - 2, valid.Length - 1 })
        {
            var malformed = valid.ToArray();
            malformed[bodyOffset] = 0;
            Assert.Throws<LocalEditProtocolException>(() => LocalEditWire.ParsePeerFrame(malformed));
        }
        var trailing = valid.Concat(new byte[] { 0 }).ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(trailing.AsSpan(8), checked((uint)(trailing.Length - 48)));
        Assert.Throws<LocalEditProtocolException>(() => LocalEditWire.ParsePeerFrame(trailing));
    }

    [Fact]
    public void EndRulesFreezeCandidateAndFailureSentinels()
    {
        var hash = System.Security.Cryptography.SHA256.HashData("ok"u8);
        var candidateEnd = LocalEditWire.EncodeEnd(Session, Attempt, LocalEditEndOutcome.Candidate, 2, hash, 0);
        var failureEnd = LocalEditWire.EncodeEnd(Session, Attempt, LocalEditEndOutcome.Failure, 0, new byte[32], (ushort)LocalEditWireFailure.OutputLimit);
        Assert.IsType<LocalEditWireEnd>(LocalEditWire.ParsePeerFrame(candidateEnd));
        Assert.IsType<LocalEditWireEnd>(LocalEditWire.ParsePeerFrame(failureEnd));

        candidateEnd[^1] = 1;
        Assert.Throws<LocalEditProtocolException>(() => LocalEditWire.ParsePeerFrame(candidateEnd));
        failureEnd[49] = 1;
        Assert.Throws<LocalEditProtocolException>(() => LocalEditWire.ParsePeerFrame(failureEnd));
    }

    [Fact]
    public async Task PartialHeaderAndPartialBodyAtEofAreProtocolViolations()
    {
        foreach (var bytes in new[] { new byte[47], LocalEditWire.EncodeHello(Session, Attempt, Engine, Build)[..60] })
        {
            var stream = new FakeDuplexStream();
            stream.Feed(bytes);
            stream.CompleteReads();
            await Assert.ThrowsAsync<LocalEditProtocolException>(() => new LocalEditWire(stream).ReadPeerAsync(CancellationToken.None));
        }
    }

    [Fact]
    public void SensitiveContractsAreRedactedAndImmutableByConstruction()
    {
        var model = new LocalEditModelSpec(@"C:\models\fixture.gguf", 7, Convert.ToHexString(Model).ToLowerInvariant(), LocalEditTemplateProfileId.SyntheticFixture);
        var request = new LocalEditRequest(Session, Attempt, " source \r\n", " rewrite ", model);
        Assert.Equal("LocalEditRequest([redacted])", request.ToString());
        Assert.Equal("LocalEditModelSpec([redacted])", model.ToString());
        Assert.All(typeof(LocalEditRequest).GetProperties(), property => Assert.False(property.CanWrite));
        Assert.All(typeof(LocalEditModelSpec).GetProperties(), property => Assert.False(property.CanWrite));
        Assert.All(typeof(LocalEditCandidate).GetProperties(), property => Assert.False(property.CanWrite));
        Assert.All(typeof(LocalEditEvidence).GetProperties(), property => Assert.False(property.CanWrite));
        Assert.DoesNotContain(typeof(LocalEditResult).GetConstructors(), constructor => constructor.IsPublic);
    }

    [Fact]
    public void PendingWireHashesAreDefensivelyCopied()
    {
        var hello = Assert.IsType<LocalEditHello>(LocalEditWire.ParsePeerFrame(
            LocalEditWire.EncodeHello(Session, Attempt, Engine, Build)));
        var first = hello.EnginePin;
        first[0] ^= 0xff;
        Assert.Equal(Engine, hello.EnginePin);

        var candidate = Assert.IsType<LocalEditWireCandidate>(LocalEditWire.ParsePeerFrame(
            LocalEditWire.EncodeCandidate(Session, Attempt, "ok", 7, Model, Template,
                LocalEditTemplateProfileId.SyntheticFixture, 1, 1,
                LocalEditFinishReason.EndOfGeneration, LocalEditDevice.Cpu, LocalEditDevice.Unverified)));
        var digest = candidate.ActualModelSha256;
        digest[0] ^= 0xff;
        Assert.Equal(Model, candidate.ActualModelSha256);
    }

    [Fact]
    public void FailureFactoryRejectsNonFailureStatusesAndNeverAttachesText()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => LocalEditResult.Failure(Session, Attempt, LocalEditStatus.Unspecified));
        Assert.Throws<ArgumentOutOfRangeException>(() => LocalEditResult.Failure(Session, Attempt, LocalEditStatus.Succeeded));
        Assert.Throws<ArgumentOutOfRangeException>(() => LocalEditResult.Failure(Session, Attempt, (LocalEditStatus)65535));
        var result = LocalEditResult.Failure(Session, Attempt, LocalEditStatus.GenerationFailed);
        Assert.False(result.IsSuccess);
        Assert.Null(result.Candidate);
        Assert.Null(result.Evidence);
        Assert.Equal("LocalEditResult(Status=GenerationFailed)", result.ToString());
        Assert.False(default(LocalEditResult)?.IsSuccess ?? false);
    }

    [Fact]
    public void CompletedFactoryRejectsMissingOrForbiddenEvidence()
    {
        var profile = new LocalEditProfile(Engine, Build, 7, Model, Template,
            LocalEditTemplateProfileId.SyntheticFixture, ["<fixture-control>"], syntheticFixture: true);
        var evidence = LocalEditEvidence.Create(7, Model, Template,
            LocalEditTemplateProfileId.SyntheticFixture, 1, 1,
            LocalEditFinishReason.EndOfGeneration, LocalEditDevice.Cpu, LocalEditDevice.Unverified);
        Assert.Throws<ArgumentNullException>(() => LocalEditResult.Completed(Session, Attempt, null!, evidence, profile));
        Assert.Throws<ArgumentException>(() => LocalEditResult.Completed(Session, Attempt,
            LocalEditCandidate.Create("<fixture-control>"), evidence, profile));
    }

    [Fact]
    public void CandidateByteAndTokenBoundsAreExact()
    {
        var exact = new string('x', LocalEditLimits.CandidateBytes);
        Assert.IsType<LocalEditWireCandidate>(LocalEditWire.ParsePeerFrame(
            LocalEditWire.EncodeCandidate(Session, Attempt, exact, 7, Model, Template,
                LocalEditTemplateProfileId.SyntheticFixture, 7679, LocalEditLimits.GeneratedTokens,
                LocalEditFinishReason.EndOfGeneration, LocalEditDevice.Cpu, LocalEditDevice.Cpu)));
        Assert.Throws<LocalEditProtocolException>(() => LocalEditWire.EncodeCandidate(Session, Attempt,
            exact + "x", 7, Model, Template, LocalEditTemplateProfileId.SyntheticFixture, 1, 1,
            LocalEditFinishReason.EndOfGeneration, LocalEditDevice.Cpu, LocalEditDevice.Cpu));
        Assert.Throws<LocalEditProtocolException>(() => LocalEditWire.EncodeCandidate(Session, Attempt,
            "x", 7, Model, Template, LocalEditTemplateProfileId.SyntheticFixture, 7680, 1,
            LocalEditFinishReason.EndOfGeneration, LocalEditDevice.Cpu, LocalEditDevice.Cpu));
    }

    [Fact]
    public void IndependentCandidateAndEndGoldenVectorsDecode()
    {
        var text = "Aé";
        var textBytes = new byte[] { 0x41, 0xc3, 0xa9 };
        var body = new byte[4 + textBytes.Length + 85];
        BinaryPrimitives.WriteUInt32LittleEndian(body, 3);
        textBytes.CopyTo(body, 4);
        var offset = 7;
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(offset), 7); offset += 8;
        Model.CopyTo(body, offset); offset += 32;
        Template.CopyTo(body, offset); offset += 32;
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(offset), 65535); offset += 2;
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(offset), 8); offset += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(offset), 3); offset += 4;
        body[offset++] = 1; body[offset++] = 1; body[offset] = 2;
        var candidate = Assert.IsType<LocalEditWireCandidate>(LocalEditWire.ParsePeerFrame(
            HandFrame(LocalEditMessageKind.Candidate, 1, body)));
        Assert.Equal(text, candidate.Text);

        var digest = SHA256.HashData(textBytes);
        var endBody = new byte[39];
        endBody[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(endBody.AsSpan(1), 3);
        digest.CopyTo(endBody, 5);
        var end = Assert.IsType<LocalEditWireEnd>(LocalEditWire.ParsePeerFrame(
            HandFrame(LocalEditMessageKind.End, 2, endBody)));
        Assert.Equal(3u, end.CandidateByteCount);
        Assert.Equal(digest, end.CandidateSha256);
    }

    [Fact]
    public void BeginFixedNumericTailIsFrozenIndependently()
    {
        var begin = LocalEditWire.EncodeBegin(Session, Attempt, "s", "i", @"C:\m\f.gguf", 7,
            Model, LocalEditTemplateProfileId.SyntheticFixture);
        Assert.Equal("ffff00200000000200000020000001", Convert.ToHexString(begin[^15..]).ToLowerInvariant());
        Assert.Equal((ushort)LocalEditMessageKind.Begin, BinaryPrimitives.ReadUInt16LittleEndian(begin.AsSpan(6)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(begin.AsSpan(44)));
    }

    [Fact]
    public async Task NullDefaultMalformedConstructionIsRejectedByProductionBoundaries()
    {
        var profile = new LocalEditProfile(Engine, Build, 7, Model, Template,
            LocalEditTemplateProfileId.SyntheticFixture, ["<fixture-control>"], syntheticFixture: true);
        var factory = new FakeLocalEditPeerFactory();
        var provider = new LocalEditProvider(factory, profile, new ManualTimeProvider());
        Assert.Equal(LocalEditStatus.InvalidRequest, (await provider.GenerateAsync(null!, default)).Status);
        Assert.Equal(LocalEditStatus.InvalidRequest, (await provider.GenerateAsync(
            new LocalEditRequest(Session, Attempt, "s", "i", null!), default)).Status);
        Assert.Equal(LocalEditStatus.InvalidRequest, (await provider.GenerateAsync(
            new LocalEditRequest(Guid.Empty, Attempt, "s", "i",
                new LocalEditModelSpec(@"C:\m\f.gguf", 7, Convert.ToHexString(Model).ToLowerInvariant(),
                    LocalEditTemplateProfileId.SyntheticFixture)), default)).Status);
        Assert.False(default(LocalEditAttemptIdentity).IsValid);
        Assert.Equal(0, factory.CreateCount);
        await provider.DisposeAsync();
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("000000000000000000000000000000000000000000000000000000000000000g")]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000 ")]
    public async Task MalformedModelHashesAreRejectedBeforeOwner(string hash)
    {
        var factory = new FakeLocalEditPeerFactory();
        var provider = new LocalEditProvider(factory,
            new LocalEditProfile(Engine, Build, 7, Model, Template,
                LocalEditTemplateProfileId.SyntheticFixture, ["<fixture-control>"], syntheticFixture: true),
            new ManualTimeProvider());
        var request = new LocalEditRequest(Session, Attempt, "s", "i",
            new LocalEditModelSpec(@"C:\m\f.gguf", 7, hash, LocalEditTemplateProfileId.SyntheticFixture));
        Assert.Equal(LocalEditStatus.InvalidRequest, (await provider.GenerateAsync(request, default)).Status);
        Assert.Equal(0, factory.CreateCount);
        await provider.DisposeAsync();
    }

    [Fact]
    public void InvalidProfilesAndMismatchedCompletedEvidenceAreRejected()
    {
        Assert.Throws<ArgumentException>(() => new LocalEditProfile(new byte[20], Build, 7, Model, Template,
            LocalEditTemplateProfileId.SyntheticFixture, ["x"], syntheticFixture: true));
        Assert.Throws<ArgumentException>(() => new LocalEditProfile(Engine, Build, 7, Model, Template,
            LocalEditTemplateProfileId.SyntheticFixture, [], syntheticFixture: true));
        Assert.Throws<ArgumentException>(() => new LocalEditProfile(Engine, Build, 7, Model, Template,
            LocalEditTemplateProfileId.SyntheticFixture, ["x", "x"], syntheticFixture: true));
        Assert.Throws<ArgumentException>(() => new LocalEditProfile(Engine, Build, 7, Model, Template,
            LocalEditTemplateProfileId.SyntheticFixture, ["\ud800"], syntheticFixture: true));
        var profile = new LocalEditProfile(Engine, Build, 7, Model, Template,
            LocalEditTemplateProfileId.SyntheticFixture, ["x"], syntheticFixture: true);
        var candidate = LocalEditCandidate.Create("candidate");
        var evidence = LocalEditEvidence.Create(7, Enumerable.Repeat((byte)9, 32).ToArray(), Template,
            LocalEditTemplateProfileId.SyntheticFixture, 1, 1, LocalEditFinishReason.EndOfGeneration,
            LocalEditDevice.Cpu, LocalEditDevice.Unverified);
        Assert.Throws<ArgumentNullException>(() => LocalEditResult.Completed(Session, Attempt, candidate, null!, profile));
        Assert.Throws<ArgumentException>(() => LocalEditResult.Completed(Session, Attempt, candidate, evidence, profile));
    }

    private static byte[] HandFrame(LocalEditMessageKind kind, uint sequence, byte[] body)
    {
        var frame = new byte[48 + body.Length];
        "WDEV"u8.CopyTo(frame);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6), (ushort)kind);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(8), checked((uint)body.Length));
        Session.TryWriteBytes(frame.AsSpan(12, 16), bigEndian: true, out _);
        Attempt.TryWriteBytes(frame.AsSpan(28, 16), bigEndian: true, out _);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(44), sequence);
        body.CopyTo(frame, 48);
        return frame;
    }
}
