using System.Collections.ObjectModel;
using System.IO;
using System.Security;
using Microsoft.Win32;

#pragma warning disable CA1416 // This isolated boundary has an explicit runtime Windows guard; pure mapping helpers are cross-platform testable.

namespace WhisperDesk.Core.Windows;

internal sealed class LegacyRegistryValueDescriptor
{
    internal LegacyRegistryValueDescriptor(FingerprintField field, string valueName)
    {
        if (!Enum.IsDefined(field) || field is < FingerprintField.MachineGuid or > FingerprintField.BiosManufacturer)
        {
            throw new ArgumentOutOfRangeException(nameof(field));
        }

        Field = field;
        ValueName = valueName ?? throw new ArgumentNullException(nameof(valueName));
    }

    internal FingerprintField Field { get; }
    internal string ValueName { get; }
}

internal sealed class LegacyRegistryBlockDescriptor
{
    internal LegacyRegistryBlockDescriptor(string subKey, params LegacyRegistryValueDescriptor[] values)
    {
        SubKey = subKey ?? throw new ArgumentNullException(nameof(subKey));
        if (values is null || values.Length is < 1 or > 2)
        {
            throw new ArgumentException("A registry block requires one or two fixed values.", nameof(values));
        }

        Values = Array.AsReadOnly((LegacyRegistryValueDescriptor[])values.Clone());
    }

    internal RegistryHive Hive => RegistryHive.LocalMachine;
    internal RegistryView View => RegistryView.Registry64;
    internal string SubKey { get; }
    internal IReadOnlyList<LegacyRegistryValueDescriptor> Values { get; }
}

internal sealed class WindowsLegacyFingerprintSource : ILegacyFingerprintSource
{
    private const int ErrorFileNotFound = 2;
    private static readonly object MissingValueSentinel = new();
    private static readonly IReadOnlyList<LegacyRegistryBlockDescriptor> Descriptors = Array.AsReadOnly(
        new[]
        {
            new LegacyRegistryBlockDescriptor(
                @"SOFTWARE\Microsoft\Cryptography",
                new LegacyRegistryValueDescriptor(FingerprintField.MachineGuid, "MachineGuid")),
            new LegacyRegistryBlockDescriptor(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0",
                new LegacyRegistryValueDescriptor(FingerprintField.CpuIdentifier, "Identifier"),
                new LegacyRegistryValueDescriptor(FingerprintField.CpuVendor, "VendorIdentifier")),
            new LegacyRegistryBlockDescriptor(
                @"HARDWARE\DESCRIPTION\System\BIOS",
                new LegacyRegistryValueDescriptor(FingerprintField.BiosProduct, "BaseBoardProduct"),
                new LegacyRegistryValueDescriptor(FingerprintField.BiosManufacturer, "BaseBoardManufacturer")),
        });

    internal static IReadOnlyList<LegacyRegistryBlockDescriptor> Registry64Descriptors => Descriptors;
    internal static RegistryValueOptions ValueOptions => RegistryValueOptions.DoNotExpandEnvironmentNames;

    public LegacyRegistryFingerprintSnapshot ReadRegistry64Snapshot()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new LegacyRegistryFingerprintSnapshot(
                FingerprintSourceStatus.Unsupported,
                [],
                FingerprintIssue.UnsupportedPlatform);
        }

        RegistryKey baseKey;
        try
        {
            baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        }
        catch (Exception exception) when (IsMappedRegistryException(exception))
        {
            var issue = MapRegistryException(exception) == FingerprintReadStatus.AccessDenied
                ? FingerprintIssue.AccessDenied
                : FingerprintIssue.RegistryIoFailure;
            return new LegacyRegistryFingerprintSnapshot(FingerprintSourceStatus.Unavailable, [], issue);
        }

        using (baseKey)
        {
            return CollectAvailableSnapshot(descriptor => ReadBlock(baseKey, descriptor));
        }
    }

    public LegacyFallbackIdentitySnapshot ReadLegacyFallbackIdentity() => new(
        FingerprintSourceStatus.Unsupported,
        null,
        null,
        FingerprintIssue.FallbackIdentityUnproven);

    internal static FingerprintFieldRead ReadMappedValue(
        FingerprintField field,
        RegistryValueKind kind,
        Func<object?> fetchValue)
    {
        ArgumentNullException.ThrowIfNull(fetchValue);
        if (kind is not (RegistryValueKind.String or RegistryValueKind.ExpandString))
        {
            return new FingerprintFieldRead(field, FingerprintReadStatus.UnsupportedType, null);
        }

        var value = fetchValue();
        if (value is not string text)
        {
            return new FingerprintFieldRead(field, FingerprintReadStatus.InconsistentRead, null);
        }

        return text.Length > LegacyFingerprintAcquisition.MaxFieldUtf16CodeUnits
            ? new FingerprintFieldRead(field, FingerprintReadStatus.TextTooLong, null)
            : new FingerprintFieldRead(field, FingerprintReadStatus.Succeeded, text);
    }

    internal static FingerprintReadStatus MapRegistryException(Exception exception) => exception switch
    {
        UnauthorizedAccessException => FingerprintReadStatus.AccessDenied,
        SecurityException => FingerprintReadStatus.AccessDenied,
        IOException => FingerprintReadStatus.IoFailure,
        _ => throw new ArgumentException("The exception has no finite registry mapping.", nameof(exception)),
    };

    internal static IReadOnlyList<FingerprintFieldRead> ReadMappedBlock(
        LegacyRegistryBlockDescriptor descriptor,
        Func<string, RegistryValueKind> getKind,
        Func<string, object?> getValue)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(getKind);
        ArgumentNullException.ThrowIfNull(getValue);
        var reads = new List<FingerprintFieldRead>(descriptor.Values.Count);
        for (var index = 0; index < descriptor.Values.Count; index++)
        {
            var value = descriptor.Values[index];
            if (index > 0 && reads[^1].Status != FingerprintReadStatus.Succeeded)
            {
                reads.Add(new FingerprintFieldRead(value.Field, FingerprintReadStatus.NotAttempted, null));
                continue;
            }

            RegistryValueKind kind;
            try
            {
                kind = getKind(value.ValueName);
            }
            catch (IOException exception)
            {
                reads.Add(new FingerprintFieldRead(
                    value.Field,
                    exception.HResult == ErrorFileNotFound ? FingerprintReadStatus.MissingValue : FingerprintReadStatus.IoFailure,
                    null));
                continue;
            }
            catch (Exception exception) when (IsMappedRegistryException(exception))
            {
                reads.Add(new FingerprintFieldRead(value.Field, MapRegistryException(exception), null));
                continue;
            }

            try
            {
                reads.Add(ReadMappedValue(value.Field, kind, () => getValue(value.ValueName)));
            }
            catch (Exception exception) when (IsMappedRegistryException(exception))
            {
                reads.Add(new FingerprintFieldRead(value.Field, MapRegistryException(exception), null));
            }
        }

        return Array.AsReadOnly(reads.ToArray());
    }

    internal static LegacyRegistryFingerprintSnapshot CollectAvailableSnapshot(
        Func<LegacyRegistryBlockDescriptor, IReadOnlyList<FingerprintFieldRead>> readBlock)
    {
        ArgumentNullException.ThrowIfNull(readBlock);
        var reads = new List<FingerprintFieldRead>(5);
        foreach (var descriptor in Descriptors)
        {
            reads.AddRange(readBlock(descriptor));
        }

        return new LegacyRegistryFingerprintSnapshot(FingerprintSourceStatus.Available, reads, null);
    }

    private static bool IsMappedRegistryException(Exception exception) =>
        exception is UnauthorizedAccessException or SecurityException or IOException;

    private static IReadOnlyList<FingerprintFieldRead> ReadBlock(
        RegistryKey baseKey,
        LegacyRegistryBlockDescriptor descriptor)
    {
        RegistryKey? key;
        try
        {
            key = baseKey.OpenSubKey(descriptor.SubKey, writable: false);
        }
        catch (Exception exception) when (IsMappedRegistryException(exception))
        {
            return FailedBlock(descriptor, MapRegistryException(exception));
        }

        using (key)
        {
            if (key is null)
            {
                return FailedBlock(descriptor, FingerprintReadStatus.MissingKey);
            }

            return ReadMappedBlock(
                descriptor,
                key.GetValueKind,
                name => key.GetValue(name, MissingValueSentinel, ValueOptions));
        }
    }

    internal static IReadOnlyList<FingerprintFieldRead> FailedBlock(
        LegacyRegistryBlockDescriptor descriptor,
        FingerprintReadStatus firstStatus)
    {
        var reads = new List<FingerprintFieldRead>(descriptor.Values.Count);
        reads.Add(new FingerprintFieldRead(descriptor.Values[0].Field, firstStatus, null));
        if (descriptor.Values.Count == 2)
        {
            reads.Add(new FingerprintFieldRead(descriptor.Values[1].Field, FingerprintReadStatus.NotAttempted, null));
        }

        return Array.AsReadOnly(reads.ToArray());
    }
}
