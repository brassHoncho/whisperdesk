using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class OfflineLicenseFingerprintTests
{
    [Fact]
    public void SuccessfulComponentsUseLegacyLabelsOrdinalSortAndSha256()
    {
        var input = new LegacyFingerprintInputs(
            machineGuidReadSucceeded: true,
            machineGuid: "GUID-123",
            cpuReadSucceeded: true,
            cpuVendor: "GenuineIntel",
            cpuIdentifier: "CPU-456",
            biosReadSucceeded: true,
            biosManufacturer: "BoardCo",
            biosProduct: "Model 7",
            fallbackHostname: "unused-host",
            fallbackUsername: "unused-user");

        var actual = LegacyDeviceFingerprint.Format(input);

        Assert.Equal("8ee0c7dd270aae08351af39174b9e4b8c63daad948e6c75d61acc0ae44baec73", actual);
    }

    [Fact]
    public void SuccessfulEmptyReadsRemainComponentsInsteadOfFallingBack()
    {
        var actual = LegacyDeviceFingerprint.Format(Inputs(
            machineSuccess: true,
            cpuSuccess: true,
            biosSuccess: true));

        Assert.Equal("ec50edbee1fa1e600b6afd6866e155358880044b26a56bf777d6554d414dd3f0", actual);
    }

    [Fact]
    public void UnavailableComponentsUseUnnormalizedFallbackValues()
    {
        var actual = LegacyDeviceFingerprint.Format(Inputs(
            hostname: " host ",
            username: "User Name"));

        Assert.Equal("22bd50e3a279d0e58ed9b2e3e661d9ffa6670227e28ca9388ca14c613daaa48d", actual);
    }

    [Fact]
    public void MixedCaseWhitespaceAndUnicodeArePreservedVerbatim()
    {
        var actual = LegacyDeviceFingerprint.Format(Inputs(
            machineSuccess: true,
            machine: " Ab C ",
            cpuSuccess: true,
            vendor: " VenDør ",
            cpu: " ID Ω ",
            biosSuccess: true,
            manufacturer: "Maker",
            product: "Model"));

        Assert.Equal("5ef4fb3c91f27ad93efcadd8bd25c5b448e7260c85e8358daab1fc2d09803152", actual);
    }

    [Fact]
    public void LegacyMotherboardFilterComparesCombinedValueRatherThanFields()
    {
        var actual = LegacyDeviceFingerprint.Format(Inputs(
            biosSuccess: true,
            manufacturer: "To Be Filled By O.E.M.",
            product: string.Empty));

        Assert.Equal("ff9d87b6674854a1d7ebd14bb2f30dcbe9550f67513032ff8a7c72d0e25fd531", actual);
    }

    [Fact]
    public void DiagnosticStringDoesNotRevealRawIdentifiersOrFallbackIdentity()
    {
        var input = Inputs(
            machineSuccess: true,
            machine: "secret-machine",
            cpuSuccess: true,
            vendor: "secret-vendor",
            cpu: "secret-cpu",
            biosSuccess: true,
            manufacturer: "secret-board",
            product: "secret-product",
            hostname: "secret-host",
            username: "secret-user");

        var diagnostic = input.ToString();

        Assert.DoesNotContain("secret", diagnostic, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MachineGuidReadSucceeded = True", diagnostic, StringComparison.Ordinal);
    }

    private static LegacyFingerprintInputs Inputs(
        bool machineSuccess = false,
        string machine = "",
        bool cpuSuccess = false,
        string vendor = "",
        string cpu = "",
        bool biosSuccess = false,
        string manufacturer = "",
        string product = "",
        string hostname = "host",
        string username = "user") => new(
            machineSuccess,
            machine,
            cpuSuccess,
            vendor,
            cpu,
            biosSuccess,
            manufacturer,
            product,
            hostname,
            username);
}
