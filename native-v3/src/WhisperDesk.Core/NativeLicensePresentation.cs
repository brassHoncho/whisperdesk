using System.Globalization;

namespace WhisperDesk.Core;

public static class NativeLicensePresentation
{
    public static string Describe(NativeLicenseOperationOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        return outcome.Kind switch
        {
            NativeLicenseOperationKind.Completed when outcome.Result is not null => DescribeCompleted(outcome.Result, outcome.LocalDate),
            NativeLicenseOperationKind.NotAdmitted => "The license action cannot start while another protected operation is active.",
            NativeLicenseOperationKind.Cancelled => "License action cancelled. A save or removal already handed to storage may still have completed; check again.",
            NativeLicenseOperationKind.Failed => "The local license action could not complete. Try again.",
            NativeLicenseOperationKind.Suppressed => string.Empty,
            _ => "The local license status is unavailable.",
        };
    }

    public static string DescribeBusy(bool cancellationRequested) => cancellationRequested
        ? "Cancelling… Waiting for the local storage operation to finish."
        : "Checking local license storage…";

    private static string DescribeCompleted(NativeLicenseStoreResult result, DateOnly? localDate) => result.Status switch
    {
        NativeLicenseStoreStatus.Missing => "No native saved license copy was found.",
        NativeLicenseStoreStatus.Verified when localDate is not null =>
            $"The saved native license is valid for {Format(localDate.Value)}.",
        NativeLicenseStoreStatus.Stored =>
            "The bound license code was saved on this device. Use Check saved license to verify it for the current date.",
        NativeLicenseStoreStatus.Removed =>
            "The native saved license copy was removed. This did not change a server seat or legacy license.",
        NativeLicenseStoreStatus.Rejected when result.Verification is not null =>
            DescribeRejection(result.Verification.Status, localDate),
        NativeLicenseStoreStatus.AcquisitionUnavailable =>
            "Device identity is temporarily unavailable. Restart WhisperDesk, then use Check saved license explicitly.",
        NativeLicenseStoreStatus.AcquisitionUnsupported =>
            "This device identity is unsupported, so the saved license could not be checked.",
        NativeLicenseStoreStatus.CorruptStorage =>
            "The native saved license copy is unreadable or corrupt.",
        NativeLicenseStoreStatus.ProtectionUnavailable =>
            "Windows protection for the native saved license is unavailable.",
        NativeLicenseStoreStatus.StorageUnavailable =>
            "Native license storage is unavailable.",
        NativeLicenseStoreStatus.WriteUncertain =>
            "The storage result is uncertain. Use Check saved license explicitly; no rollback is claimed.",
        _ => "The local license status is unavailable.",
    };

    private static string DescribeRejection(OfflineLicenseStatus status, DateOnly? localDate) => status switch
    {
        OfflineLicenseStatus.Malformed => "The bound license code is malformed.",
        OfflineLicenseStatus.InvalidSignature => "The bound license signature is invalid.",
        OfflineLicenseStatus.CryptoUnavailable => "License signature verification is unavailable on this device.",
        OfflineLicenseStatus.UnsupportedVersion => "This license code version is unsupported.",
        OfflineLicenseStatus.NeedsMigration => "This license requires migration, which is unavailable in this preview.",
        OfflineLicenseStatus.Expired when localDate is not null => $"The saved license was expired on {Format(localDate.Value)}.",
        OfflineLicenseStatus.Expired => "The saved license is expired.",
        OfflineLicenseStatus.WrongDevice => "The saved license is bound to a different device.",
        OfflineLicenseStatus.NeedsActivation => "This code still needs online activation, which is unavailable in this preview.",
        _ => "The bound license was rejected.",
    };

    private static string Format(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
