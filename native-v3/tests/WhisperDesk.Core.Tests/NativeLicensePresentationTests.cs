using System.Runtime.CompilerServices;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class NativeLicensePresentationTests
{
    private static readonly DateOnly Today = new(2026, 9, 10);

    [Theory]
    [InlineData(NativeLicenseOperationKind.NotAdmitted, "The license action cannot start while another protected operation is active.")]
    [InlineData(NativeLicenseOperationKind.Cancelled, "License action cancelled. A save or removal already handed to storage may still have completed; check again.")]
    [InlineData(NativeLicenseOperationKind.Failed, "The local license action could not complete. Try again.")]
    [InlineData(NativeLicenseOperationKind.Suppressed, "")]
    public void NonCompletedOutcomesHaveFiniteNonAuthoritativeText(NativeLicenseOperationKind kind, string expected)
    {
        var outcome = new NativeLicenseOperationOutcome(kind, null, null);

        Assert.Equal(expected, NativeLicensePresentation.Describe(outcome));
    }

    [Theory]
    [InlineData(NativeLicenseStoreStatus.Missing, "No native saved license copy was found.")]
    [InlineData(NativeLicenseStoreStatus.Verified, "The saved native license is valid for 2026-09-10.")]
    [InlineData(NativeLicenseStoreStatus.Stored, "The bound license code was saved on this device. Use Check saved license to verify it for the current date.")]
    [InlineData(NativeLicenseStoreStatus.Removed, "The native saved license copy was removed. This did not change a server seat or legacy license.")]
    [InlineData(NativeLicenseStoreStatus.AcquisitionUnavailable, "Device identity is temporarily unavailable. Restart WhisperDesk, then use Check saved license explicitly.")]
    [InlineData(NativeLicenseStoreStatus.AcquisitionUnsupported, "This device identity is unsupported, so the saved license could not be checked.")]
    [InlineData(NativeLicenseStoreStatus.CorruptStorage, "The native saved license copy is unreadable or corrupt.")]
    [InlineData(NativeLicenseStoreStatus.ProtectionUnavailable, "Windows protection for the native saved license is unavailable.")]
    [InlineData(NativeLicenseStoreStatus.StorageUnavailable, "Native license storage is unavailable.")]
    [InlineData(NativeLicenseStoreStatus.WriteUncertain, "The storage result is uncertain. Use Check saved license explicitly; no rollback is claimed.")]
    public void EveryStoreStatusHasAConservativeFiniteDescription(NativeLicenseStoreStatus status, string expected)
    {
        var result = status switch
        {
            NativeLicenseStoreStatus.Verified or NativeLicenseStoreStatus.Stored =>
                new NativeLicenseStoreResult(status, new OfflineLicenseResult(OfflineLicenseStatus.ValidBound, "private-type", Today, 9)),
            _ => new NativeLicenseStoreResult(status, null),
        };
        DateOnly? date = status is NativeLicenseStoreStatus.Verified or NativeLicenseStoreStatus.Stored ? Today : null;

        var actual = NativeLicensePresentation.Describe(
            new NativeLicenseOperationOutcome(NativeLicenseOperationKind.Completed, result, date));

        Assert.Equal(expected, actual);
        Assert.DoesNotContain("private-type", actual, StringComparison.Ordinal);
        if (status == NativeLicenseStoreStatus.Stored) Assert.DoesNotContain("valid", actual, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(OfflineLicenseStatus.Malformed, "The bound license code is malformed.")]
    [InlineData(OfflineLicenseStatus.InvalidSignature, "The bound license signature is invalid.")]
    [InlineData(OfflineLicenseStatus.CryptoUnavailable, "License signature verification is unavailable on this device.")]
    [InlineData(OfflineLicenseStatus.UnsupportedVersion, "This license code version is unsupported.")]
    [InlineData(OfflineLicenseStatus.NeedsMigration, "This license requires migration, which is unavailable in this preview.")]
    [InlineData(OfflineLicenseStatus.Expired, "The saved license was expired on 2026-09-10.")]
    [InlineData(OfflineLicenseStatus.WrongDevice, "The saved license is bound to a different device.")]
    [InlineData(OfflineLicenseStatus.NeedsActivation, "This code still needs online activation, which is unavailable in this preview.")]
    public void EveryRejectedVerificationStatusIsDistinctAndRedacted(OfflineLicenseStatus verification, string expected)
    {
        var result = new NativeLicenseStoreResult(
            NativeLicenseStoreStatus.Rejected,
            new OfflineLicenseResult(verification, "secret-plan", new DateOnly(2040, 1, 2), 77));
        var outcome = new NativeLicenseOperationOutcome(NativeLicenseOperationKind.Completed, result, Today);

        var actual = NativeLicensePresentation.Describe(outcome);

        Assert.Equal(expected, actual);
        Assert.DoesNotContain("secret-plan", actual, StringComparison.Ordinal);
        Assert.DoesNotContain("2040", actual, StringComparison.Ordinal);
        Assert.DoesNotContain("77", actual, StringComparison.Ordinal);
    }

    [Fact]
    public void BusyTextDistinguishesWorkFromCancellationRequest()
    {
        Assert.Equal("Checking local license storage…", NativeLicensePresentation.DescribeBusy(false));
        Assert.Equal("Cancelling… Waiting for the local storage operation to finish.", NativeLicensePresentation.DescribeBusy(true));
    }

    [Fact]
    public void InvalidRuntimeStateFallsBackWithoutThrowingOrRevealingMetadata()
    {
        var invalidOutcome = (NativeLicenseOperationOutcome)RuntimeHelpers.GetUninitializedObject(typeof(NativeLicenseOperationOutcome));
        var invalidStore = (NativeLicenseStoreResult)RuntimeHelpers.GetUninitializedObject(typeof(NativeLicenseStoreResult));
        var completedWithInvalidStore = new NativeLicenseOperationOutcome(NativeLicenseOperationKind.Completed, invalidStore, null);

        Assert.Equal("The local license status is unavailable.", NativeLicensePresentation.Describe(invalidOutcome));
        Assert.Equal("The local license status is unavailable.", NativeLicensePresentation.Describe(completedWithInvalidStore));
        Assert.Throws<ArgumentNullException>(() => NativeLicensePresentation.Describe(null!));
    }

    [Fact]
    public void DateFormattingIsInvariantAndOutcomeTextContainsOnlyFiniteFields()
    {
        var priorCulture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new("ar-SA");
            var result = new NativeLicenseStoreResult(
                NativeLicenseStoreStatus.Verified,
                new OfflineLicenseResult(OfflineLicenseStatus.ValidBound, "secret", null, 1));
            var outcome = new NativeLicenseOperationOutcome(NativeLicenseOperationKind.Completed, result, Today);

            Assert.Equal("The saved native license is valid for 2026-09-10.", NativeLicensePresentation.Describe(outcome));
            var text = outcome.ToString();
            Assert.Contains("2026-09-10", text, StringComparison.Ordinal);
            Assert.DoesNotContain("secret", text, StringComparison.Ordinal);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = priorCulture;
        }
    }
}
