using System.Text;
using NSec.Cryptography;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class LegacyFingerprintAcquisitionTests
{
    private const string MachineOnlyDigest = "93d40b03f5874a8ee74e35e21b586119976ce72246c9f4d1fd730e39a5ead208";

    [Fact]
    public void PublicAndInternalDiscriminantsUseByteAndExactValues()
    {
        AssertEnum<FingerprintAcquisitionStatus>((nameof(FingerprintAcquisitionStatus.Invalid), 0), (nameof(FingerprintAcquisitionStatus.Ready), 1), (nameof(FingerprintAcquisitionStatus.Unavailable), 2), (nameof(FingerprintAcquisitionStatus.Unsupported), 3));
        AssertEnum<FingerprintBasis>((nameof(FingerprintBasis.Invalid), 0), (nameof(FingerprintBasis.Registry), 1), (nameof(FingerprintBasis.PartialRegistry), 2), (nameof(FingerprintBasis.LegacyFallback), 3));
        AssertEnum<FingerprintIssue>((nameof(FingerprintIssue.Invalid), 0), (nameof(FingerprintIssue.MissingKey), 1), (nameof(FingerprintIssue.MissingValue), 2), (nameof(FingerprintIssue.AccessDenied), 3), (nameof(FingerprintIssue.RegistryIoFailure), 4), (nameof(FingerprintIssue.UnsupportedPlatform), 5), (nameof(FingerprintIssue.UnsupportedRegistryType), 6), (nameof(FingerprintIssue.InconsistentRead), 7), (nameof(FingerprintIssue.InvalidUtf16), 8), (nameof(FingerprintIssue.UnsupportedTextShape), 9), (nameof(FingerprintIssue.FallbackIdentityUnproven), 10), (nameof(FingerprintIssue.SourceFailure), 11), (nameof(FingerprintIssue.TextTooLong), 12));
        AssertEnum<FingerprintField>((nameof(FingerprintField.Invalid), 0), (nameof(FingerprintField.MachineGuid), 1), (nameof(FingerprintField.CpuIdentifier), 2), (nameof(FingerprintField.CpuVendor), 3), (nameof(FingerprintField.BiosProduct), 4), (nameof(FingerprintField.BiosManufacturer), 5), (nameof(FingerprintField.FallbackHostname), 6), (nameof(FingerprintField.FallbackUsername), 7), (nameof(FingerprintField.Acquisition), 8));
        AssertEnum<FingerprintSourceStatus>((nameof(FingerprintSourceStatus.Invalid), 0), (nameof(FingerprintSourceStatus.Available), 1), (nameof(FingerprintSourceStatus.Unavailable), 2), (nameof(FingerprintSourceStatus.Unsupported), 3));
        AssertEnum<FingerprintReadStatus>((nameof(FingerprintReadStatus.Invalid), 0), (nameof(FingerprintReadStatus.Succeeded), 1), (nameof(FingerprintReadStatus.MissingKey), 2), (nameof(FingerprintReadStatus.MissingValue), 3), (nameof(FingerprintReadStatus.AccessDenied), 4), (nameof(FingerprintReadStatus.IoFailure), 5), (nameof(FingerprintReadStatus.UnsupportedType), 6), (nameof(FingerprintReadStatus.InconsistentRead), 7), (nameof(FingerprintReadStatus.NotAttempted), 8), (nameof(FingerprintReadStatus.TextTooLong), 9));
    }

    [Fact]
    public void FullComponentsReuseIndependentGolden()
    {
        var source = new FakeSource(Registry(
            machine: Ok(FingerprintField.MachineGuid, "GUID-123"),
            cpuIdentifier: Ok(FingerprintField.CpuIdentifier, "CPU-456"),
            cpuVendor: Ok(FingerprintField.CpuVendor, "GenuineIntel"),
            biosProduct: Ok(FingerprintField.BiosProduct, "Model 7"),
            biosManufacturer: Ok(FingerprintField.BiosManufacturer, "BoardCo")));

        var result = new LegacyFingerprintAcquisition(source).GetSnapshot();

        AssertReady(result, FingerprintBasis.Registry, "8ee0c7dd270aae08351af39174b9e4b8c63daad948e6c75d61acc0ae44baec73");
        Assert.Equal(0, source.FallbackReads);
    }

    [Fact]
    public void SuccessfulEmptyValuesReuseIndependentGolden()
    {
        var result = Acquire(Registry(
            machine: Ok(FingerprintField.MachineGuid, ""),
            cpuIdentifier: Ok(FingerprintField.CpuIdentifier, ""),
            cpuVendor: Ok(FingerprintField.CpuVendor, ""),
            biosProduct: Ok(FingerprintField.BiosProduct, ""),
            biosManufacturer: Ok(FingerprintField.BiosManufacturer, "")));

        AssertReady(result, FingerprintBasis.Registry, "ec50edbee1fa1e600b6afd6866e155358880044b26a56bf777d6554d414dd3f0");
    }

    [Fact]
    public void ExactFallbackTextReusesIndependentGolden()
    {
        var source = new FakeSource(Registry(), Fallback(" host ", "User Name"));

        var result = new LegacyFingerprintAcquisition(source).GetSnapshot();

        AssertReady(result, FingerprintBasis.LegacyFallback, "22bd50e3a279d0e58ed9b2e3e661d9ffa6670227e28ca9388ca14c613daaa48d");
        Assert.Equal(1, source.FallbackReads);
    }

    [Fact]
    public void MixedCaseWhitespaceUnicodeAndDelimitersRemainLiteral()
    {
        var result = Acquire(Registry(
            machine: Ok(FingerprintField.MachineGuid, " Ab C "),
            cpuIdentifier: Ok(FingerprintField.CpuIdentifier, " ID Ω "),
            cpuVendor: Ok(FingerprintField.CpuVendor, " VenDør "),
            biosProduct: Ok(FingerprintField.BiosProduct, "Model"),
            biosManufacturer: Ok(FingerprintField.BiosManufacturer, "Maker")));

        AssertReady(result, FingerprintBasis.Registry, "5ef4fb3c91f27ad93efcadd8bd25c5b448e7260c85e8358daab1fc2d09803152");

        var literal = Acquire(Registry(machine: Ok(FingerprintField.MachineGuid, "%SYNTH_ENV%:a|b😀")));
        AssertReady(literal, FingerprintBasis.PartialRegistry, "577c7765519805e503d34bf5ed1855e2e3048099b684c06d1ffda9551cbd2b82");
    }

    [Fact]
    public void CombinedMotherboardPlaceholderBehaviorReusesIndependentGolden()
    {
        var result = Acquire(Registry(
            biosProduct: Ok(FingerprintField.BiosProduct, ""),
            biosManufacturer: Ok(FingerprintField.BiosManufacturer, "To Be Filled By O.E.M.")));

        AssertReady(result, FingerprintBasis.PartialRegistry, "ff9d87b6674854a1d7ebd14bb2f30dcbe9550f67513032ff8a7c72d0e25fd531");
    }

    [Theory]
    [InlineData("machine", "93d40b03f5874a8ee74e35e21b586119976ce72246c9f4d1fd730e39a5ead208")]
    [InlineData("cpu", "af4e6c786fa478c8128cbc9f8b0231ccdc4b54dfb655153e1434f24fa59ffbe4")]
    [InlineData("bios", "1ad07619d0ecdc6783d3e399a3a573b250c6ae6bec76f1645c512e7203fe6c61")]
    [InlineData("orphan", "1d6f64c2f310d74c4c32fc757d43994c5486ee3b5eb1fe6f437abbd3a9048fd0")]
    public void PartialRegistryUsesIndependentSyntheticGoldens(string scenario, string expected)
    {
        var snapshot = scenario switch
        {
            "machine" => Registry(machine: Ok(FingerprintField.MachineGuid, "SYNTH-MACHINE-ONLY-001")),
            "cpu" => Registry(cpuIdentifier: Ok(FingerprintField.CpuIdentifier, "SyntheticCpu-001"), cpuVendor: Ok(FingerprintField.CpuVendor, "SyntheticVendor")),
            "bios" => Registry(biosProduct: Ok(FingerprintField.BiosProduct, "SyntheticProduct-001"), biosManufacturer: Ok(FingerprintField.BiosManufacturer, "SyntheticBoard")),
            "orphan" => Registry(machine: Ok(FingerprintField.MachineGuid, "SYNTH-ORPHAN-MACHINE-001"), cpuIdentifier: Ok(FingerprintField.CpuIdentifier, "SYNTH-ORPHAN-CPU-ID-IGNORED"), cpuVendor: Fail(FingerprintField.CpuVendor, FingerprintReadStatus.MissingValue)),
            _ => throw new InvalidOperationException(),
        };

        AssertReady(Acquire(snapshot), FingerprintBasis.PartialRegistry, expected);
    }

    [Theory]
    [InlineData((byte)FingerprintReadStatus.MissingKey, FingerprintIssue.MissingKey)]
    [InlineData((byte)FingerprintReadStatus.MissingValue, FingerprintIssue.MissingValue)]
    public void KnownAbsenceOmitsOnlyComponentAndKeepsFieldDiagnostic(byte statusValue, FingerprintIssue issue)
    {
        var status = (FingerprintReadStatus)statusValue;
        var source = new FakeSource(Registry(
            machine: Ok(FingerprintField.MachineGuid, "SYNTH-MACHINE-ONLY-001"),
            cpuIdentifier: Fail(FingerprintField.CpuIdentifier, status),
            cpuVendor: Fail(FingerprintField.CpuVendor, FingerprintReadStatus.NotAttempted)));

        var result = new LegacyFingerprintAcquisition(source).GetSnapshot();

        AssertReady(result, FingerprintBasis.PartialRegistry, MachineOnlyDigest);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Field == FingerprintField.CpuIdentifier && diagnostic.Issue == issue);
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Field == FingerprintField.CpuVendor);
        Assert.Equal(0, source.FallbackReads);
    }

    [Theory]
    [InlineData((byte)FingerprintReadStatus.AccessDenied, FingerprintIssue.AccessDenied, FingerprintAcquisitionStatus.Unavailable)]
    [InlineData((byte)FingerprintReadStatus.IoFailure, FingerprintIssue.RegistryIoFailure, FingerprintAcquisitionStatus.Unavailable)]
    [InlineData((byte)FingerprintReadStatus.InconsistentRead, FingerprintIssue.InconsistentRead, FingerprintAcquisitionStatus.Unavailable)]
    [InlineData((byte)FingerprintReadStatus.UnsupportedType, FingerprintIssue.UnsupportedRegistryType, FingerprintAcquisitionStatus.Unsupported)]
    [InlineData((byte)FingerprintReadStatus.TextTooLong, FingerprintIssue.TextTooLong, FingerprintAcquisitionStatus.Unsupported)]
    public void EveryBlockingReadFailurePreventsDigest(byte readStatusValue, FingerprintIssue issue, FingerprintAcquisitionStatus expectedStatus)
    {
        var readStatus = (FingerprintReadStatus)readStatusValue;
        var source = new FakeSource(Registry(
            machine: Fail(FingerprintField.MachineGuid, readStatus),
            cpuIdentifier: Ok(FingerprintField.CpuIdentifier, "SyntheticCpu-001"),
            cpuVendor: Ok(FingerprintField.CpuVendor, "SyntheticVendor")));

        var result = new LegacyFingerprintAcquisition(source).GetSnapshot();

        Assert.Equal(expectedStatus, result.Status);
        Assert.Null(result.Fingerprint);
        Assert.Null(result.Basis);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Field == FingerprintField.MachineGuid && diagnostic.Issue == issue);
        Assert.Equal(0, source.FallbackReads);
    }

    [Theory]
    [InlineData(FingerprintField.MachineGuid, (byte)FingerprintReadStatus.AccessDenied, FingerprintAcquisitionStatus.Unavailable)]
    [InlineData(FingerprintField.CpuIdentifier, (byte)FingerprintReadStatus.IoFailure, FingerprintAcquisitionStatus.Unavailable)]
    [InlineData(FingerprintField.CpuVendor, (byte)FingerprintReadStatus.InconsistentRead, FingerprintAcquisitionStatus.Unavailable)]
    [InlineData(FingerprintField.BiosProduct, (byte)FingerprintReadStatus.UnsupportedType, FingerprintAcquisitionStatus.Unsupported)]
    [InlineData(FingerprintField.BiosManufacturer, (byte)FingerprintReadStatus.TextTooLong, FingerprintAcquisitionStatus.Unsupported)]
    public void BlockingFailuresOnEveryRegistryFieldHaveFiniteOutcomes(
        FingerprintField field,
        byte readStatusValue,
        FingerprintAcquisitionStatus expectedStatus)
    {
        var readStatus = (FingerprintReadStatus)readStatusValue;
        var result = Acquire(RegistryWithFailure(field, readStatus));

        Assert.Equal(expectedStatus, result.Status);
        Assert.Null(result.Fingerprint);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Field == field);
    }

    [Fact]
    public void UnsupportedPrecedesUnavailableAndBothDiagnosticsAreRetained()
    {
        var source = new FakeSource(Registry(
            machine: Fail(FingerprintField.MachineGuid, FingerprintReadStatus.AccessDenied),
            cpuIdentifier: Ok(FingerprintField.CpuIdentifier, "\ud800"),
            cpuVendor: Ok(FingerprintField.CpuVendor, "SyntheticVendor")));
        var acquisition = new LegacyFingerprintAcquisition(source);
        var result = acquisition.GetSnapshot();

        Assert.Equal(FingerprintAcquisitionStatus.Unsupported, result.Status);
        Assert.Contains(result.Diagnostics, value => value.Field == FingerprintField.MachineGuid && value.Issue == FingerprintIssue.AccessDenied);
        Assert.Contains(result.Diagnostics, value => value.Field == FingerprintField.CpuIdentifier && value.Issue == FingerprintIssue.InvalidUtf16);
        Assert.Same(result, acquisition.RetryIfUnavailable());
        Assert.Equal(1, source.RegistryReads);
    }

    [Fact]
    public void OrphanMalformedTextIsIgnoredButObservedSizeAndNativeTypeBlock()
    {
        var malformedOrphan = Acquire(Registry(
            machine: Ok(FingerprintField.MachineGuid, "SYNTH-MACHINE-ONLY-001"),
            cpuIdentifier: Ok(FingerprintField.CpuIdentifier, "\0\ud800"),
            cpuVendor: Fail(FingerprintField.CpuVendor, FingerprintReadStatus.MissingValue)));
        AssertReady(malformedOrphan, FingerprintBasis.PartialRegistry, MachineOnlyDigest);
        Assert.DoesNotContain(malformedOrphan.Diagnostics, diagnostic => diagnostic.Field == FingerprintField.CpuIdentifier);

        var oversizedOrphan = Acquire(Registry(
            machine: Ok(FingerprintField.MachineGuid, "SYNTH-MACHINE-ONLY-001"),
            cpuIdentifier: Ok(FingerprintField.CpuIdentifier, new string('x', 4097)),
            cpuVendor: Fail(FingerprintField.CpuVendor, FingerprintReadStatus.MissingValue)));
        Assert.Equal(FingerprintAcquisitionStatus.Unsupported, oversizedOrphan.Status);
        Assert.Contains(oversizedOrphan.Diagnostics, diagnostic => diagnostic.Field == FingerprintField.CpuIdentifier && diagnostic.Issue == FingerprintIssue.TextTooLong);

        var nativeType = Acquire(Registry(
            machine: Ok(FingerprintField.MachineGuid, "SYNTH-MACHINE-ONLY-001"),
            cpuIdentifier: Fail(FingerprintField.CpuIdentifier, FingerprintReadStatus.UnsupportedType),
            cpuVendor: Fail(FingerprintField.CpuVendor, FingerprintReadStatus.NotAttempted)));
        Assert.Equal(FingerprintAcquisitionStatus.Unsupported, nativeType.Status);
    }

    [Fact]
    public void IneligibleCpuWithSecondReadFailureReportsOnlyOperationalIssue()
    {
        var result = Acquire(Registry(
            cpuIdentifier: Ok(FingerprintField.CpuIdentifier, "\ud800"),
            cpuVendor: Fail(FingerprintField.CpuVendor, FingerprintReadStatus.AccessDenied)));

        Assert.Equal(FingerprintAcquisitionStatus.Unavailable, result.Status);
        Assert.Single(result.Diagnostics, diagnostic => diagnostic.Field == FingerprintField.CpuVendor && diagnostic.Issue == FingerprintIssue.AccessDenied);
    }

    [Theory]
    [InlineData(FingerprintField.MachineGuid)]
    [InlineData(FingerprintField.CpuIdentifier)]
    [InlineData(FingerprintField.CpuVendor)]
    [InlineData(FingerprintField.BiosProduct)]
    [InlineData(FingerprintField.BiosManufacturer)]
    public void RegistryFieldLimitAccepts4096AndRejects4097WithoutTruncation(FingerprintField field)
    {
        var accepted = Acquire(RegistryWithCompleteComponent(field, new string('q', LegacyFingerprintAcquisition.MaxFieldUtf16CodeUnits)));
        Assert.Equal(FingerprintAcquisitionStatus.Ready, accepted.Status);

        var rejected = Acquire(RegistryWithCompleteComponent(field, new string('q', LegacyFingerprintAcquisition.MaxFieldUtf16CodeUnits + 1)));
        Assert.Equal(FingerprintAcquisitionStatus.Unsupported, rejected.Status);
        Assert.Contains(rejected.Diagnostics, diagnostic => diagnostic.Field == field && diagnostic.Issue == FingerprintIssue.TextTooLong);
        Assert.Null(rejected.Fingerprint);
        Assert.DoesNotContain(new string('q', 32), rejected.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(FingerprintField.FallbackHostname)]
    [InlineData(FingerprintField.FallbackUsername)]
    public void FallbackFieldLimitAccepts4096AndRejects4097(FingerprintField field)
    {
        var acceptedText = new string('h', LegacyFingerprintAcquisition.MaxFieldUtf16CodeUnits);
        var accepted = Acquire(Registry(), field == FingerprintField.FallbackHostname ? Fallback(acceptedText, "user") : Fallback("host", acceptedText));
        Assert.Equal(FingerprintAcquisitionStatus.Ready, accepted.Status);

        var rejectedText = acceptedText + "h";
        var rejected = Acquire(Registry(), field == FingerprintField.FallbackHostname ? Fallback(rejectedText, "user") : Fallback("host", rejectedText));
        Assert.Equal(FingerprintAcquisitionStatus.Unsupported, rejected.Status);
        Assert.Contains(rejected.Diagnostics, diagnostic => diagnostic.Field == field && diagnostic.Issue == FingerprintIssue.TextTooLong);
    }

    [Fact]
    public void MaximumCanonicalShapesRemainBoundedAndReady()
    {
        var maximum = new string('x', LegacyFingerprintAcquisition.MaxFieldUtf16CodeUnits);
        var registry = Acquire(Registry(
            machine: Ok(FingerprintField.MachineGuid, maximum),
            cpuIdentifier: Ok(FingerprintField.CpuIdentifier, maximum),
            cpuVendor: Ok(FingerprintField.CpuVendor, maximum),
            biosProduct: Ok(FingerprintField.BiosProduct, maximum),
            biosManufacturer: Ok(FingerprintField.BiosManufacturer, maximum)));
        var fallback = Acquire(Registry(), Fallback(maximum, maximum));

        Assert.Equal(FingerprintAcquisitionStatus.Ready, registry.Status);
        Assert.Equal(FingerprintAcquisitionStatus.Ready, fallback.Status);
        Assert.True(20_513 >= ("cpu::|machine_guid:|motherboard::".Length + maximum.Length * 5));
        Assert.True(8_202 >= ("fallback::".Length + maximum.Length * 2));
        Assert.Equal(64, registry.Fingerprint!.Length);
        Assert.Equal(64, fallback.Fingerprint!.Length);
    }

    [Theory]
    [InlineData("nul", FingerprintIssue.UnsupportedTextShape)]
    [InlineData("high", FingerprintIssue.InvalidUtf16)]
    [InlineData("low", FingerprintIssue.InvalidUtf16)]
    [InlineData("nul-high", FingerprintIssue.UnsupportedTextShape)]
    public void ContributingMalformedTextUsesNulThenStrictUtf16Precedence(string scenario, FingerprintIssue issue)
    {
        var text = scenario switch { "nul" => "a\0b", "high" => "a\ud800b", "low" => "a\udfffb", "nul-high" => "\0\ud800", _ => throw new InvalidOperationException() };
        var result = Acquire(Registry(machine: Ok(FingerprintField.MachineGuid, text)));

        Assert.Equal(FingerprintAcquisitionStatus.Unsupported, result.Status);
        Assert.Single(result.Diagnostics, diagnostic => diagnostic.Field == FingerprintField.MachineGuid && diagnostic.Issue == issue);
    }

    [Fact]
    public void LengthPrecedesMalformedTextAndValidSurrogatePairIsAccepted()
    {
        var longMalformed = new string('x', 4096) + "\ud800";
        var rejected = Acquire(Registry(machine: Ok(FingerprintField.MachineGuid, longMalformed)));
        Assert.Single(rejected.Diagnostics, diagnostic => diagnostic.Issue == FingerprintIssue.TextTooLong);

        var accepted = Acquire(Registry(machine: Ok(FingerprintField.MachineGuid, "synthetic-😀")));
        Assert.Equal(FingerprintAcquisitionStatus.Ready, accepted.Status);
    }

    [Theory]
    [InlineData(FingerprintField.MachineGuid)]
    [InlineData(FingerprintField.CpuIdentifier)]
    [InlineData(FingerprintField.CpuVendor)]
    [InlineData(FingerprintField.BiosProduct)]
    [InlineData(FingerprintField.BiosManufacturer)]
    public void EveryContributingRegistryFieldRejectsIsolatedSurrogate(FingerprintField field)
    {
        var result = Acquire(RegistryWithCompleteComponent(field, "\ud800"));

        Assert.Equal(FingerprintAcquisitionStatus.Unsupported, result.Status);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Field == field && diagnostic.Issue == FingerprintIssue.InvalidUtf16);
    }

    [Theory]
    [InlineData(FingerprintField.FallbackHostname)]
    [InlineData(FingerprintField.FallbackUsername)]
    public void EveryFallbackFieldRejectsIsolatedSurrogate(FingerprintField field)
    {
        var fallback = field == FingerprintField.FallbackHostname ? Fallback("\ud800", "user") : Fallback("host", "\ud800");
        var result = Acquire(Registry(), fallback);

        Assert.Equal(FingerprintAcquisitionStatus.Unsupported, result.Status);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Field == field && diagnostic.Issue == FingerprintIssue.InvalidUtf16);
    }

    [Fact]
    public void FallbackIsNeverRequestedForComponentOrBlockerAndIsRequestedOnceForAbsence()
    {
        var partial = new FakeSource(Registry(machine: Ok(FingerprintField.MachineGuid, "x")), Fallback("host", "user"));
        _ = new LegacyFingerprintAcquisition(partial).GetSnapshot();
        Assert.Equal(0, partial.FallbackReads);

        var blocked = new FakeSource(Registry(machine: Fail(FingerprintField.MachineGuid, FingerprintReadStatus.AccessDenied)), Fallback("host", "user"));
        _ = new LegacyFingerprintAcquisition(blocked).GetSnapshot();
        Assert.Equal(0, blocked.FallbackReads);

        var absent = new FakeSource(Registry(), Fallback("host", "user"));
        _ = new LegacyFingerprintAcquisition(absent).GetSnapshot();
        Assert.Equal(1, absent.FallbackReads);
    }

    [Theory]
    [InlineData((byte)FingerprintSourceStatus.Unavailable, FingerprintIssue.SourceFailure, FingerprintAcquisitionStatus.Unavailable)]
    [InlineData((byte)FingerprintSourceStatus.Unsupported, FingerprintIssue.UnsupportedPlatform, FingerprintAcquisitionStatus.Unsupported)]
    public void SourceWideRegistryOutcomeMapsDirectly(byte sourceStatusValue, FingerprintIssue issue, FingerprintAcquisitionStatus expected)
    {
        var sourceStatus = (FingerprintSourceStatus)sourceStatusValue;
        var result = Acquire(new LegacyRegistryFingerprintSnapshot(sourceStatus, [], issue));

        Assert.Equal(expected, result.Status);
        Assert.Equal([(FingerprintField.Acquisition, issue)], result.Diagnostics.Select(value => (value.Field, value.Issue)).ToArray());
    }

    [Theory]
    [InlineData((byte)FingerprintSourceStatus.Unavailable, FingerprintIssue.SourceFailure, FingerprintAcquisitionStatus.Unavailable)]
    [InlineData((byte)FingerprintSourceStatus.Unsupported, FingerprintIssue.FallbackIdentityUnproven, FingerprintAcquisitionStatus.Unsupported)]
    public void FallbackFiniteFailureDoesNotManufactureIdentity(byte sourceStatusValue, FingerprintIssue issue, FingerprintAcquisitionStatus expected)
    {
        var sourceStatus = (FingerprintSourceStatus)sourceStatusValue;
        var result = Acquire(Registry(), new LegacyFallbackIdentitySnapshot(sourceStatus, null, null, issue));

        Assert.Equal(expected, result.Status);
        Assert.Null(result.Fingerprint);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Field == FingerprintField.Acquisition && diagnostic.Issue == issue);
    }

    [Fact]
    public void NullSnapshotAndRecoverableExceptionBecomeOnlyRedactedSourceFailure()
    {
        var nullSource = new FakeSource(null!);
        var nullResult = new LegacyFingerprintAcquisition(nullSource).GetSnapshot();
        AssertSourceFailureOnly(nullResult);

        var marker = "PRIVATE_EXCEPTION_MARKER";
        var throwing = new DelegateSource(() => throw new IOException(marker));
        var exceptionResult = new LegacyFingerprintAcquisition(throwing).GetSnapshot();
        AssertSourceFailureOnly(exceptionResult);
        Assert.DoesNotContain(marker, exceptionResult.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void NullOrThrowingFallbackAlsoBecomesOnlyRedactedSourceFailure()
    {
        var nullFallback = new FallbackDelegateSource(() => null!);
        AssertSourceFailureOnly(new LegacyFingerprintAcquisition(nullFallback).GetSnapshot());

        const string marker = "PRIVATE_FALLBACK_EXCEPTION";
        var throwingFallback = new FallbackDelegateSource(() => throw new IOException(marker));
        var result = new LegacyFingerprintAcquisition(throwingFallback).GetSnapshot();
        AssertSourceFailureOnly(result);
        Assert.DoesNotContain(marker, result.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AllSnapshotAndResultDiagnosticsAreRedacted()
    {
        const string machine = "PRIVATE_MACHINE_VALUE";
        const string host = "PRIVATE_HOST_VALUE";
        const string user = "PRIVATE_USER_VALUE";
        var registry = Registry(machine: Ok(FingerprintField.MachineGuid, machine));
        var fallback = Fallback(host, user);
        var ready = Acquire(registry);

        Assert.DoesNotContain(machine, registry.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(host, fallback.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(user, fallback.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(ready.Fingerprint!, ready.ToString(), StringComparison.Ordinal);
        Assert.All(ready.Diagnostics, diagnostic =>
        {
            Assert.DoesNotContain(machine, diagnostic.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(host, diagnostic.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(user, diagnostic.ToString(), StringComparison.Ordinal);
        });
    }

    [Fact]
    public void SnapshotAndResultConstructorsRejectInvalidStructuresAndDiscriminants()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FingerprintFieldRead((FingerprintField)99, FingerprintReadStatus.Succeeded, "x"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FingerprintFieldRead(FingerprintField.MachineGuid, (FingerprintReadStatus)99, null));
        Assert.Throws<ArgumentException>(() => new FingerprintFieldRead(FingerprintField.MachineGuid, FingerprintReadStatus.Succeeded, null));
        Assert.Throws<ArgumentException>(() => new FingerprintFieldRead(FingerprintField.MachineGuid, FingerprintReadStatus.MissingValue, "x"));
        Assert.Throws<ArgumentException>(() => new LegacyRegistryFingerprintSnapshot(FingerprintSourceStatus.Available, [], null));
        Assert.Throws<ArgumentException>(() => new LegacyRegistryFingerprintSnapshot(FingerprintSourceStatus.Available, [.. Registry().Fields, Registry().Fields[0]], null));
        Assert.Throws<ArgumentException>(() => new LegacyRegistryFingerprintSnapshot(FingerprintSourceStatus.Available, [
            Missing(FingerprintField.MachineGuid),
            Fail(FingerprintField.CpuIdentifier, FingerprintReadStatus.MissingValue), Ok(FingerprintField.CpuVendor, "impossible"),
            Missing(FingerprintField.BiosProduct), Fail(FingerprintField.BiosManufacturer, FingerprintReadStatus.NotAttempted)], null));
        Assert.Throws<ArgumentException>(() => new LegacyRegistryFingerprintSnapshot(FingerprintSourceStatus.Available, [
            Missing(FingerprintField.MachineGuid),
            Ok(FingerprintField.CpuIdentifier, "x"), Fail(FingerprintField.CpuVendor, FingerprintReadStatus.NotAttempted),
            Missing(FingerprintField.BiosProduct), Fail(FingerprintField.BiosManufacturer, FingerprintReadStatus.NotAttempted)], null));
        Assert.Throws<ArgumentException>(() => new LegacyFallbackIdentitySnapshot(FingerprintSourceStatus.Available, "host", null, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FingerprintDiagnostic(FingerprintField.Invalid, FingerprintIssue.MissingValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FingerprintDiagnostic(FingerprintField.MachineGuid, FingerprintIssue.Invalid));
        Assert.Throws<ArgumentException>(() => new FingerprintDiagnostic(FingerprintField.MachineGuid, FingerprintIssue.UnsupportedPlatform));
        Assert.Throws<ArgumentException>(() => new FingerprintDiagnostic(FingerprintField.Acquisition, FingerprintIssue.MissingKey));
        Assert.Throws<ArgumentException>(() => new FingerprintDiagnostic(FingerprintField.FallbackHostname, FingerprintIssue.MissingValue));
        Assert.Throws<ArgumentException>(() => new FingerprintAcquisitionResult(FingerprintAcquisitionStatus.Ready, null, FingerprintBasis.Registry, []));
        Assert.Throws<ArgumentException>(() => new FingerprintAcquisitionResult(FingerprintAcquisitionStatus.Ready, new string('A', 64), FingerprintBasis.Registry, []));
        Assert.Throws<ArgumentException>(() => new FingerprintAcquisitionResult(FingerprintAcquisitionStatus.Unavailable, MachineOnlyDigest, null, [new FingerprintDiagnostic(FingerprintField.Acquisition, FingerprintIssue.SourceFailure)]));
        Assert.Throws<ArgumentException>(() => new FingerprintAcquisitionResult(FingerprintAcquisitionStatus.Unsupported, null, FingerprintBasis.Registry, [new FingerprintDiagnostic(FingerprintField.Acquisition, FingerprintIssue.UnsupportedPlatform)]));
        Assert.Throws<ArgumentException>(() => new FingerprintAcquisitionResult(FingerprintAcquisitionStatus.Unsupported, null, null, [new FingerprintDiagnostic(FingerprintField.MachineGuid, FingerprintIssue.MissingValue)]));
        Assert.Throws<ArgumentException>(() => new FingerprintAcquisitionResult(FingerprintAcquisitionStatus.Unavailable, null, null, [new FingerprintDiagnostic(FingerprintField.MachineGuid, FingerprintIssue.UnsupportedRegistryType)]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FingerprintAcquisitionResult((FingerprintAcquisitionStatus)99, null, null, []));
    }

    [Fact]
    public void DiagnosticsAreSortedDeduplicatedCappedAndRedacted()
    {
        var machine = new FingerprintDiagnostic(FingerprintField.MachineGuid, FingerprintIssue.UnsupportedRegistryType);
        FingerprintDiagnostic[] diagnostics =
        [
            new(FingerprintField.Acquisition, FingerprintIssue.FallbackIdentityUnproven),
            new(FingerprintField.FallbackUsername, FingerprintIssue.UnsupportedTextShape),
            new(FingerprintField.BiosManufacturer, FingerprintIssue.MissingValue),
            new(FingerprintField.CpuVendor, FingerprintIssue.TextTooLong),
            new(FingerprintField.FallbackHostname, FingerprintIssue.InvalidUtf16),
            new(FingerprintField.BiosProduct, FingerprintIssue.AccessDenied),
            new(FingerprintField.CpuIdentifier, FingerprintIssue.InvalidUtf16),
            machine,
            machine,
        ];
        var result = new FingerprintAcquisitionResult(FingerprintAcquisitionStatus.Unsupported, null, null, diagnostics);

        Assert.Equal(8, result.Diagnostics.Count);
        Assert.Equal(result.Diagnostics.OrderBy(value => (byte)value.Field).ThenBy(value => (byte)value.Issue).Select(value => (value.Field, value.Issue)), result.Diagnostics.Select(value => (value.Field, value.Issue)));
        Assert.Equal(result.Diagnostics.Count, result.Diagnostics.DistinctBy(value => (value.Field, value.Issue)).Count());
        Assert.DoesNotContain(MachineOnlyDigest, result.ToString(), StringComparison.Ordinal);

        Assert.Throws<ArgumentException>(() => new FingerprintAcquisitionResult(
            FingerprintAcquisitionStatus.Unsupported,
            null,
            null,
            [machine, new FingerprintDiagnostic(FingerprintField.MachineGuid, FingerprintIssue.TextTooLong)]));
    }

    [Fact]
    public void GetSnapshotCachesExactImmutableObjectAfterReadyUnavailableAndUnsupported()
    {
        foreach (var snapshot in new[]
        {
            Registry(machine: Ok(FingerprintField.MachineGuid, "SYNTH-MACHINE-ONLY-001")),
            Registry(machine: Fail(FingerprintField.MachineGuid, FingerprintReadStatus.AccessDenied)),
            Registry(machine: Fail(FingerprintField.MachineGuid, FingerprintReadStatus.UnsupportedType)),
        })
        {
            var source = new FakeSource(snapshot);
            var acquisition = new LegacyFingerprintAcquisition(source);
            var first = acquisition.GetSnapshot();
            source.RegistrySnapshot = Registry(machine: Ok(FingerprintField.MachineGuid, "changed"));
            var second = acquisition.GetSnapshot();
            Assert.Same(first, second);
            Assert.Equal(1, source.RegistryReads);
        }
    }

    [Fact]
    public void RetryOnlyReplacesUnavailableAndEachFailedRetryCanReadOnce()
    {
        var source = new QueueSource(
            Registry(machine: Fail(FingerprintField.MachineGuid, FingerprintReadStatus.AccessDenied)),
            Registry(machine: Fail(FingerprintField.MachineGuid, FingerprintReadStatus.IoFailure)),
            Registry(machine: Ok(FingerprintField.MachineGuid, "SYNTH-MACHINE-ONLY-001")));
        var acquisition = new LegacyFingerprintAcquisition(source);

        Assert.Equal(FingerprintAcquisitionStatus.Unavailable, acquisition.RetryIfUnavailable().Status);
        Assert.Equal(FingerprintAcquisitionStatus.Unavailable, acquisition.RetryIfUnavailable().Status);
        var ready = acquisition.RetryIfUnavailable();
        AssertReady(ready, FingerprintBasis.PartialRegistry, MachineOnlyDigest);
        Assert.Same(ready, acquisition.RetryIfUnavailable());
        Assert.Equal(3, source.RegistryReads);

        var unsupportedSource = new FakeSource(Registry(machine: Fail(FingerprintField.MachineGuid, FingerprintReadStatus.UnsupportedType)));
        var unsupported = new LegacyFingerprintAcquisition(unsupportedSource);
        Assert.Same(unsupported.GetSnapshot(), unsupported.RetryIfUnavailable());
        Assert.Equal(1, unsupportedSource.RegistryReads);
    }

    [Fact]
    public async Task ConcurrentFirstUsePublishesOneCompleteAttempt()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var contenderAtBoundary = new ManualResetEventSlim(false);
        var boundaryCalls = 0;
        var source = new DelegateSource(() =>
        {
            entered.Set();
            release.Wait();
            return Registry(machine: Ok(FingerprintField.MachineGuid, "SYNTH-MACHINE-ONLY-001"));
        });
        var acquisition = new LegacyFingerprintAcquisition(source, () =>
        {
            if (Interlocked.Increment(ref boundaryCalls) == 2)
            {
                contenderAtBoundary.Set();
            }
        });

        var first = Task.Run(acquisition.GetSnapshot);
        Task<FingerprintAcquisitionResult>? second = null;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            second = Task.Run(acquisition.GetSnapshot);
            Assert.True(contenderAtBoundary.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(first.IsCompleted);
            release.Set();
            var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Same(results[0], results[1]);
            AssertReady(results[0], FingerprintBasis.PartialRegistry, MachineOnlyDigest);
            Assert.Equal(1, source.RegistryReads);
        }
        finally
        {
            release.Set();
            Task<FingerprintAcquisitionResult>[] owned = second is null ? [first] : [first, second];
            await Task.WhenAll(owned).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task RetryRacingInitialReadUsesTheSinglePublishedReadyAttempt()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var contenderAtBoundary = new ManualResetEventSlim(false);
        var boundaryCalls = 0;
        var source = new DelegateSource(() =>
        {
            entered.Set();
            release.Wait();
            return Registry(machine: Ok(FingerprintField.MachineGuid, "SYNTH-MACHINE-ONLY-001"));
        });
        var acquisition = new LegacyFingerprintAcquisition(source, () =>
        {
            if (Interlocked.Increment(ref boundaryCalls) == 2)
            {
                contenderAtBoundary.Set();
            }
        });

        var first = Task.Run(acquisition.GetSnapshot);
        Task<FingerprintAcquisitionResult>? retry = null;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            retry = Task.Run(acquisition.RetryIfUnavailable);
            Assert.True(contenderAtBoundary.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(first.IsCompleted);
            release.Set();
            var results = await Task.WhenAll(first, retry).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Same(results[0], results[1]);
            AssertReady(results[0], FingerprintBasis.PartialRegistry, MachineOnlyDigest);
            Assert.Equal(1, source.RegistryReads);
        }
        finally
        {
            release.Set();
            Task<FingerprintAcquisitionResult>[] owned = retry is null ? [first] : [first, retry];
            await Task.WhenAll(owned).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task ConcurrentFailedRetriesSerializeAndEachMayRunOneAttempt()
    {
        var source = new QueueSource(
            Registry(machine: Fail(FingerprintField.MachineGuid, FingerprintReadStatus.AccessDenied)),
            Registry(machine: Fail(FingerprintField.MachineGuid, FingerprintReadStatus.IoFailure)),
            Registry(machine: Fail(FingerprintField.MachineGuid, FingerprintReadStatus.AccessDenied)));
        var acquisition = new LegacyFingerprintAcquisition(source);
        Assert.Equal(FingerprintAcquisitionStatus.Unavailable, acquisition.GetSnapshot().Status);
        using var gate = new Barrier(3);

        var first = Task.Run(() => { gate.SignalAndWait(); return acquisition.RetryIfUnavailable(); });
        var second = Task.Run(() => { gate.SignalAndWait(); return acquisition.RetryIfUnavailable(); });
        gate.SignalAndWait();
        var results = await Task.WhenAll(first, second);

        Assert.All(results, result => Assert.Equal(FingerprintAcquisitionStatus.Unavailable, result.Status));
        Assert.Equal(3, source.RegistryReads);
    }

    [Fact]
    public void ReadyDigestCanVerifyBoundCodeAndDifferentReadyDigestIsWrongDevice()
    {
        var ready = Acquire(Registry(machine: Ok(FingerprintField.MachineGuid, "SYNTH-MACHINE-ONLY-001")));
        var different = Acquire(Registry(machine: Ok(FingerprintField.MachineGuid, "SYNTH-DIFFERENT-MACHINE")));
        using var signer = new SyntheticSigner();
        var code = signer.Sign(ready.Fingerprint!);
        var verifier = new OfflineLicenseVerifier(signer.PublicPem);

        Assert.Equal(OfflineLicenseStatus.ValidBound, verifier.Verify(code, new DateOnly(2026, 9, 10), ready.Fingerprint).Status);
        Assert.Equal(OfflineLicenseStatus.WrongDevice, verifier.Verify(code, new DateOnly(2026, 9, 10), different.Fingerprint).Status);

        var failure = Acquire(Registry(machine: Fail(FingerprintField.MachineGuid, FingerprintReadStatus.AccessDenied)));
        Assert.Null(failure.Fingerprint);
    }

    private static FingerprintAcquisitionResult Acquire(LegacyRegistryFingerprintSnapshot registry, LegacyFallbackIdentitySnapshot? fallback = null) =>
        new LegacyFingerprintAcquisition(new FakeSource(registry, fallback ?? Fallback("host", "user"))).GetSnapshot();

    private static LegacyRegistryFingerprintSnapshot Registry(
        FingerprintFieldRead? machine = null,
        FingerprintFieldRead? cpuIdentifier = null,
        FingerprintFieldRead? cpuVendor = null,
        FingerprintFieldRead? biosProduct = null,
        FingerprintFieldRead? biosManufacturer = null) => new(
            FingerprintSourceStatus.Available,
            [
                machine ?? Missing(FingerprintField.MachineGuid),
                cpuIdentifier ?? Missing(FingerprintField.CpuIdentifier),
                cpuVendor ?? Fail(FingerprintField.CpuVendor, FingerprintReadStatus.NotAttempted),
                biosProduct ?? Missing(FingerprintField.BiosProduct),
                biosManufacturer ?? Fail(FingerprintField.BiosManufacturer, FingerprintReadStatus.NotAttempted),
            ],
            null);

    private static LegacyRegistryFingerprintSnapshot RegistryWithCompleteComponent(FingerprintField field, string value) => field switch
    {
        FingerprintField.MachineGuid => Registry(machine: Ok(field, value)),
        FingerprintField.CpuIdentifier => Registry(cpuIdentifier: Ok(field, value), cpuVendor: Ok(FingerprintField.CpuVendor, "vendor")),
        FingerprintField.CpuVendor => Registry(cpuIdentifier: Ok(FingerprintField.CpuIdentifier, "identifier"), cpuVendor: Ok(field, value)),
        FingerprintField.BiosProduct => Registry(biosProduct: Ok(field, value), biosManufacturer: Ok(FingerprintField.BiosManufacturer, "manufacturer")),
        FingerprintField.BiosManufacturer => Registry(biosProduct: Ok(FingerprintField.BiosProduct, "product"), biosManufacturer: Ok(field, value)),
        _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };

    private static LegacyRegistryFingerprintSnapshot RegistryWithFailure(FingerprintField field, FingerprintReadStatus status) => field switch
    {
        FingerprintField.MachineGuid => Registry(machine: Fail(field, status)),
        FingerprintField.CpuIdentifier => Registry(cpuIdentifier: Fail(field, status), cpuVendor: Fail(FingerprintField.CpuVendor, FingerprintReadStatus.NotAttempted)),
        FingerprintField.CpuVendor => Registry(cpuIdentifier: Ok(FingerprintField.CpuIdentifier, "identifier"), cpuVendor: Fail(field, status)),
        FingerprintField.BiosProduct => Registry(biosProduct: Fail(field, status), biosManufacturer: Fail(FingerprintField.BiosManufacturer, FingerprintReadStatus.NotAttempted)),
        FingerprintField.BiosManufacturer => Registry(biosProduct: Ok(FingerprintField.BiosProduct, "product"), biosManufacturer: Fail(field, status)),
        _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };

    private static LegacyFallbackIdentitySnapshot Fallback(string hostname, string username) =>
        new(FingerprintSourceStatus.Available, hostname, username, null);

    private static FingerprintFieldRead Ok(FingerprintField field, string value) => new(field, FingerprintReadStatus.Succeeded, value);
    private static FingerprintFieldRead Missing(FingerprintField field) => new(field, FingerprintReadStatus.MissingValue, null);
    private static FingerprintFieldRead Fail(FingerprintField field, FingerprintReadStatus status) => new(field, status, null);

    private static void AssertReady(FingerprintAcquisitionResult result, FingerprintBasis basis, string fingerprint)
    {
        Assert.Equal(FingerprintAcquisitionStatus.Ready, result.Status);
        Assert.Equal(basis, result.Basis);
        Assert.Equal(fingerprint, result.Fingerprint);
    }

    private static void AssertSourceFailureOnly(FingerprintAcquisitionResult result)
    {
        Assert.Equal(FingerprintAcquisitionStatus.Unavailable, result.Status);
        Assert.Null(result.Fingerprint);
        Assert.Null(result.Basis);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(FingerprintField.Acquisition, diagnostic.Field);
        Assert.Equal(FingerprintIssue.SourceFailure, diagnostic.Issue);
    }

    private static void AssertEnum<T>(params (string Name, byte Value)[] expected) where T : struct, Enum
    {
        Assert.Equal(typeof(byte), Enum.GetUnderlyingType(typeof(T)));
        Assert.Equal(expected.Select(item => item.Name), Enum.GetNames<T>());
        Assert.Equal(expected.Select(item => item.Value), Enum.GetValues<T>().Select(value => Convert.ToByte(value)));
    }

    private sealed class FakeSource : ILegacyFingerprintSource
    {
        public FakeSource(LegacyRegistryFingerprintSnapshot registrySnapshot, LegacyFallbackIdentitySnapshot? fallback = null)
        {
            RegistrySnapshot = registrySnapshot;
            FallbackSnapshot = fallback ?? new LegacyFallbackIdentitySnapshot(FingerprintSourceStatus.Unsupported, null, null, FingerprintIssue.FallbackIdentityUnproven);
        }

        public LegacyRegistryFingerprintSnapshot RegistrySnapshot { get; set; }
        public LegacyFallbackIdentitySnapshot FallbackSnapshot { get; set; }
        public int RegistryReads { get; private set; }
        public int FallbackReads { get; private set; }

        public LegacyRegistryFingerprintSnapshot ReadRegistry64Snapshot() { RegistryReads++; return RegistrySnapshot; }
        public LegacyFallbackIdentitySnapshot ReadLegacyFallbackIdentity() { FallbackReads++; return FallbackSnapshot; }
    }

    private sealed class QueueSource(params LegacyRegistryFingerprintSnapshot[] snapshots) : ILegacyFingerprintSource
    {
        private readonly Queue<LegacyRegistryFingerprintSnapshot> _snapshots = new(snapshots);
        public int RegistryReads { get; private set; }
        public LegacyRegistryFingerprintSnapshot ReadRegistry64Snapshot() { RegistryReads++; return _snapshots.Dequeue(); }
        public LegacyFallbackIdentitySnapshot ReadLegacyFallbackIdentity() => throw new InvalidOperationException("fallback must not be called");
    }

    private sealed class DelegateSource(Func<LegacyRegistryFingerprintSnapshot> read) : ILegacyFingerprintSource
    {
        public int RegistryReads { get; private set; }
        public LegacyRegistryFingerprintSnapshot ReadRegistry64Snapshot() { RegistryReads++; return read(); }
        public LegacyFallbackIdentitySnapshot ReadLegacyFallbackIdentity() => throw new InvalidOperationException("fallback must not be called");
    }

    private sealed class FallbackDelegateSource(Func<LegacyFallbackIdentitySnapshot> readFallback) : ILegacyFingerprintSource
    {
        public LegacyRegistryFingerprintSnapshot ReadRegistry64Snapshot() => Registry();
        public LegacyFallbackIdentitySnapshot ReadLegacyFallbackIdentity() => readFallback();
    }

    private sealed class SyntheticSigner : IDisposable
    {
        private readonly SignatureAlgorithm _algorithm = SignatureAlgorithm.Ed25519;
        private readonly Key _key = Key.Create(SignatureAlgorithm.Ed25519);
        public string PublicPem => Encoding.ASCII.GetString(_key.PublicKey.Export(KeyBlobFormat.PkixPublicKeyText));

        public string Sign(string fingerprint)
        {
            var payload = Encoding.UTF8.GetBytes($"{{\"v\":2,\"email\":\"synthetic@example.test\",\"issued\":\"2026-09-10\",\"type\":\"lifetime\",\"max_devices\":1,\"device\":\"{fingerprint}\"}}");
            var signature = Encoding.ASCII.GetBytes(Convert.ToBase64String(_algorithm.Sign(_key, payload)));
            var envelope = new byte[payload.Length + 1 + signature.Length];
            payload.CopyTo(envelope, 0);
            envelope[payload.Length] = (byte)'.';
            signature.CopyTo(envelope, payload.Length + 1);
            return Convert.ToBase64String(envelope).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        public void Dispose() => _key.Dispose();
    }
}
