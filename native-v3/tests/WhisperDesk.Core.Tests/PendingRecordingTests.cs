using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

[Collection("RecoverySerial")]
public sealed class PendingRecordingTests
{
    [Theory]
    [InlineData("WhisperCpp", 0)]
    [InlineData("Nemo", 0)]
    [InlineData("NemoNative", 1)]
    public void ProviderIdentityAcceptsOnlyTheProviderSpecificExpectedSizeBoundary(string kind, long expectedBytes)
    {
        var identity = RecoveryProviderIdentity.Create(
            kind,
            "local-provider",
            new string('a', 64),
            expectedBytes,
            -1);

        Assert.Equal(expectedBytes, identity.ExpectedModelBytes);
    }

    [Theory]
    [InlineData("WhisperCpp", -1)]
    [InlineData("NemoNative", 0)]
    [InlineData("Cloud", 1)]
    public void ProviderIdentityRejectsUnsafeProviderOrExpectedSizeCombinations(string kind, long expectedBytes)
    {
        Assert.Throws<ArgumentException>(() => RecoveryProviderIdentity.Create(
            kind,
            "local-provider",
            new string('a', 64),
            expectedBytes,
            -1));
    }

    [Fact]
    public void ProviderIdentityRejectsNonCanonicalHashAndOversizedProviderId()
    {
        Assert.Throws<ArgumentException>(() => RecoveryProviderIdentity.Create(
            "WhisperCpp", new string('p', 129), new string('A', 64), 0, -1));
    }

    [Fact]
    public void ProviderIdentityRejectsHashAndProviderSizeIndependently()
    {
        Assert.Throws<ArgumentException>(() => RecoveryProviderIdentity.Create(
            "WhisperCpp", "local", new string('A', 64), 0, -1));
        Assert.Throws<ArgumentException>(() => RecoveryProviderIdentity.Create(
            "WhisperCpp", new string('p', 129), new string('a', 64), 0, -1));
        Assert.Equal(128, RecoveryProviderIdentity.Create(
            "WhisperCpp", new string('p', 128), new string('a', 64), 0, -1).ProviderId.Length);
    }

    [Theory]
    [InlineData(-1, "")]
    [InlineData(32, "builtin-speech-cpu-v1")]
    public void ProviderIdentityAcceptsDeviceAndRuntimeEdges(int device, string runtime)
    {
        var identity = RecoveryProviderIdentity.Create("WhisperCpp", "local", new string('a', 64), 0, device, runtime);
        Assert.Equal(device, identity.RequestedDevice);
        Assert.Equal(runtime, identity.RuntimeSelection);
    }

    [Theory]
    [InlineData(-2, "")]
    [InlineData(33, "")]
    [InlineData(-1, "future-runtime")]
    public void ProviderIdentityRejectsDeviceAndRuntimeOutsideEdges(int device, string runtime) =>
        Assert.ThrowsAny<ArgumentException>(() => RecoveryProviderIdentity.Create("WhisperCpp", "local", new string('a', 64), 0, device, runtime));

    [Fact]
    public void VocabularyCodecPreservesExactOrderAndBoundaryEntryCount()
    {
        var entries = Enumerable.Range(0, 4096)
            .Select(index => new VocabularyEntry(index, "p", index == 4095 ? new string('s', 4096) : "", ""))
            .ToArray();

        var json = RecoveryVocabularyCodec.Encode("p", entries);
        var decoded = RecoveryVocabularyCodec.Decode("p", json);

        Assert.Equal(entries, decoded);
        Assert.Throws<ArgumentException>(() => RecoveryVocabularyCodec.Encode("p", entries.Append(new VocabularyEntry(4096, "p", "", "")).ToArray()));
    }

    [Theory]
    [InlineData("[{\"id\":1,\"profile\":\"p\",\"spoken\":\"s\",\"replacement\":\"r\",\"extra\":1}]")]
    [InlineData("[{\"id\":1,\"id\":2,\"profile\":\"p\",\"spoken\":\"s\",\"replacement\":\"r\"}]")]
    [InlineData("[{\"id\":1,\"profile\":\"other\",\"spoken\":\"s\",\"replacement\":\"r\"}]")]
    public void VocabularyCodecRejectsUnknownDuplicateAndMismatchedProperties(string json)
    {
        Assert.Throws<ArgumentException>(() => RecoveryVocabularyCodec.Decode("p", json));
    }

    [Fact]
    public void VocabularyCodecRejectsInvalidUnicodeBeforeEncoding()
    {
        Assert.Throws<ArgumentException>(() => RecoveryVocabularyCodec.Encode(
            "p", [new VocabularyEntry(1, "p", "\ud800", "replacement")]));
    }

    [Fact]
    public void EscapingHeavyOversizeVocabularyIsRejectedWithoutAllocatingTheUnboundedEncoding()
    {
        var escaped = new string('\u0001', 4096);
        var entries = Enumerable.Range(0, RecoveryVocabularyCodec.MaxEntries)
            .Select(index => new VocabularyEntry(index, "p", escaped, escaped)).ToArray();
        var before = GC.GetAllocatedBytesForCurrentThread();

        Assert.Throws<ArgumentException>(() => RecoveryVocabularyCodec.Encode("p", entries));

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 8 * 1024 * 1024);
    }

    [Fact]
    public void VocabularyCodecAcceptsExactAggregateCapAndRejectsOneByteOverBeforeEncoding()
    {
        var full = new string('x', 4096);
        var entries = Enumerable.Range(0, 254).Select(index => new VocabularyEntry(index, "p", full, full)).ToList();
        var below = RecoveryVocabularyCodec.Encode("p", entries);
        var addedOverhead = 1 + 49 + 3 + 1;
        var remainingPayload = RecoveryVocabularyCodec.MaxJsonBytes - System.Text.Encoding.UTF8.GetByteCount(below) - addedOverhead;
        Assert.InRange(remainingPayload, 1, 4095);
        entries.Add(new VocabularyEntry(254, "p", new string('x', remainingPayload), ""));

        var exact = RecoveryVocabularyCodec.Encode("p", entries);

        Assert.Equal(RecoveryVocabularyCodec.MaxJsonBytes, System.Text.Encoding.UTF8.GetByteCount(exact));
        entries[^1] = entries[^1] with { Spoken = entries[^1].Spoken + "x" };
        Assert.Throws<ArgumentException>(() => RecoveryVocabularyCodec.Encode("p", entries));
        Assert.Throws<ArgumentException>(() => RecoveryVocabularyCodec.Decode("p", exact + "x"));
    }

    [Fact]
    public void TextCapsAreDominatedByUtf16ForValidThreeByteUnicode()
    {
        var profile = new string('\u0800', 256);
        var phrase = new string('\u0800', 4096);
        RecoveryValidation.DemandText(profile, "profile", 256, 1024, true);
        RecoveryValidation.DemandText(phrase, "phrase", 4096, 16384, true);
        Assert.Equal(768, System.Text.Encoding.UTF8.GetByteCount(profile));
        Assert.Equal(12288, System.Text.Encoding.UTF8.GetByteCount(phrase));
        Assert.Throws<ArgumentException>(() => RecoveryValidation.DemandText(profile + "x", "profile", 256, 1024, true));
        Assert.Throws<ArgumentException>(() => RecoveryValidation.DemandText(phrase + "x", "phrase", 4096, 16384, true));
    }

    [Fact]
    public void DescriptorAcceptsUnsignedHighIdentitiesAndCompleteSampleEdges()
    {
        var minimum = Descriptor(acceptedSamples: 1, identity: ulong.MaxValue);
        var maximum = Descriptor(acceptedSamples: CapturePcm16.MaxCaptureSamples, identity: ulong.MaxValue);
        Assert.Equal(ulong.MaxValue, minimum.WavFile);
        Assert.Equal("ffffffffffffffff", RecoveryValidation.Hex(minimum.WavFile));
        Assert.True(RecoveryValidation.TryHex("ffffffffffffffff", out var parsed));
        Assert.Equal(ulong.MaxValue, parsed);
        Assert.Equal(44 + CapturePcm16.MaxCaptureSamples * 2L, maximum.WavBytes);
    }

    [Fact]
    public void DescriptorRejectsIdentityTimeLeafStateVersionAndSampleViolationsIndependently()
    {
        Assert.Throws<ArgumentException>(() => Descriptor(recordingId: Guid.Empty));
        Assert.Throws<ArgumentException>(() => Descriptor(revision: Guid.Empty));
        Assert.Throws<ArgumentException>(() => Descriptor(version: 2));
        Assert.Throws<ArgumentException>(() => Descriptor(created: new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.FromHours(1))));
        Assert.Throws<ArgumentException>(() => Descriptor(leaf: "not-a-canonical.wav"));
        Assert.Throws<ArgumentException>(() => Descriptor(state: (RecoveryState)99));
        Assert.Throws<ArgumentException>(() => Descriptor(acceptedSamples: 0));
        Assert.Throws<ArgumentException>(() => Descriptor(acceptedSamples: CapturePcm16.MaxCaptureSamples + 1L));
        Assert.Throws<ArgumentException>(() => Descriptor(acceptedSamples: 1, committedSamples: 2));
        Assert.Throws<ArgumentException>(() => Descriptor(acceptedSamples: 1, wavBytes: 47));
    }

    private static PendingRecording Descriptor(
        Guid? recordingId = null, Guid? revision = null, int version = 1, DateTimeOffset? created = null,
        string? leaf = null, RecoveryState state = RecoveryState.Pending, long acceptedSamples = 1,
        long? committedSamples = null, long? wavBytes = null, ulong identity = 1)
    {
        var id = recordingId ?? Guid.Parse("11111111-2222-3333-4444-555555555555");
        var wavLeaf = leaf ?? $"capture-{id:N}-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.wav";
        var committed = committedSamples ?? acceptedSamples;
        return new PendingRecording(id, version, created ?? new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero), state,
            revision ?? Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"), wavLeaf,
            identity, identity, identity, identity, identity, identity, acceptedSamples, committed,
            wavBytes ?? checked(44 + acceptedSamples * 2), new string('a', 64),
            RecoveryProviderIdentity.Create("WhisperCpp", "local", new string('b', 64), 0, -1), "p", []);
    }
}
