using System.Security.Cryptography;
using System.Text;

namespace WhisperDesk.Core;

public sealed class LegacyFingerprintInputs
{
    public LegacyFingerprintInputs(
        bool machineGuidReadSucceeded,
        string machineGuid,
        bool cpuReadSucceeded,
        string cpuVendor,
        string cpuIdentifier,
        bool biosReadSucceeded,
        string biosManufacturer,
        string biosProduct,
        string fallbackHostname,
        string fallbackUsername)
    {
        MachineGuidReadSucceeded = machineGuidReadSucceeded;
        MachineGuid = machineGuid ?? throw new ArgumentNullException(nameof(machineGuid));
        CpuReadSucceeded = cpuReadSucceeded;
        CpuVendor = cpuVendor ?? throw new ArgumentNullException(nameof(cpuVendor));
        CpuIdentifier = cpuIdentifier ?? throw new ArgumentNullException(nameof(cpuIdentifier));
        BiosReadSucceeded = biosReadSucceeded;
        BiosManufacturer = biosManufacturer ?? throw new ArgumentNullException(nameof(biosManufacturer));
        BiosProduct = biosProduct ?? throw new ArgumentNullException(nameof(biosProduct));
        FallbackHostname = fallbackHostname ?? throw new ArgumentNullException(nameof(fallbackHostname));
        FallbackUsername = fallbackUsername ?? throw new ArgumentNullException(nameof(fallbackUsername));
    }

    public bool MachineGuidReadSucceeded { get; }
    public string MachineGuid { get; }
    public bool CpuReadSucceeded { get; }
    public string CpuVendor { get; }
    public string CpuIdentifier { get; }
    public bool BiosReadSucceeded { get; }
    public string BiosManufacturer { get; }
    public string BiosProduct { get; }
    public string FallbackHostname { get; }
    public string FallbackUsername { get; }

    public override string ToString() =>
        $"LegacyFingerprintInputs {{ MachineGuidReadSucceeded = {MachineGuidReadSucceeded}, CpuReadSucceeded = {CpuReadSucceeded}, BiosReadSucceeded = {BiosReadSucceeded} }}";
}

public static class LegacyDeviceFingerprint
{
    public static string Format(LegacyFingerprintInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);

        var components = new List<string>(3);
        if (inputs.MachineGuidReadSucceeded)
        {
            components.Add($"machine_guid:{inputs.MachineGuid}");
        }

        if (inputs.CpuReadSucceeded)
        {
            components.Add($"cpu:{inputs.CpuVendor}:{inputs.CpuIdentifier}");
        }

        if (inputs.BiosReadSucceeded)
        {
            var board = $"{inputs.BiosManufacturer}:{inputs.BiosProduct}";
            if (board.ToLowerInvariant() is not ("to be filled by o.e.m." or "default string" or ""))
            {
                components.Add($"motherboard:{board}");
            }
        }

        if (components.Count == 0)
        {
            components.Add($"fallback:{inputs.FallbackHostname}:{inputs.FallbackUsername}");
        }

        components.Sort(StringComparer.Ordinal);
        var combined = string.Join('|', components);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(combined))).ToLowerInvariant();
    }
}
