using System.IO;
using System.Security;
using Microsoft.Win32;
using WhisperDesk.Core;
using WhisperDesk.Core.Windows;

#pragma warning disable CA1416 // Registry enums are treated as pure descriptor data; these tests never open the Windows source.

namespace WhisperDesk.Core.Tests;

public sealed class WindowsLegacyFingerprintSourceContractTests
{
    [Fact]
    public void DescriptorsPinHklmRegistry64PathsAndQueryOrder()
    {
        var descriptors = WindowsLegacyFingerprintSource.Registry64Descriptors;

        Assert.Equal(3, descriptors.Count);
        Assert.All(descriptors, descriptor =>
        {
            Assert.Equal(RegistryHive.LocalMachine, descriptor.Hive);
            Assert.Equal(RegistryView.Registry64, descriptor.View);
        });
        Assert.Equal("SOFTWARE\\Microsoft\\Cryptography", descriptors[0].SubKey);
        Assert.Equal([(FingerprintField.MachineGuid, "MachineGuid")], descriptors[0].Values.Select(value => (value.Field, value.ValueName)).ToArray());
        Assert.Equal("HARDWARE\\DESCRIPTION\\System\\CentralProcessor\\0", descriptors[1].SubKey);
        Assert.Equal([(FingerprintField.CpuIdentifier, "Identifier"), (FingerprintField.CpuVendor, "VendorIdentifier")], descriptors[1].Values.Select(value => (value.Field, value.ValueName)).ToArray());
        Assert.Equal("HARDWARE\\DESCRIPTION\\System\\BIOS", descriptors[2].SubKey);
        Assert.Equal([(FingerprintField.BiosProduct, "BaseBoardProduct"), (FingerprintField.BiosManufacturer, "BaseBoardManufacturer")], descriptors[2].Values.Select(value => (value.Field, value.ValueName)).ToArray());
        Assert.Equal(RegistryValueOptions.DoNotExpandEnvironmentNames, WindowsLegacyFingerprintSource.ValueOptions);
    }

    [Theory]
    [InlineData(RegistryValueKind.String)]
    [InlineData(RegistryValueKind.ExpandString)]
    public void SupportedStringKindsFetchOnceAndPreserveLiteralText(RegistryValueKind kind)
    {
        var fetches = 0;
        var read = WindowsLegacyFingerprintSource.ReadMappedValue(FingerprintField.MachineGuid, kind, () =>
        {
            fetches++;
            return "%SYNTHETIC_ENV%";
        });

        Assert.Equal(1, fetches);
        Assert.Equal(FingerprintReadStatus.Succeeded, read.Status);
        Assert.Equal("%SYNTHETIC_ENV%", read.Text);
    }

    public static TheoryData<RegistryValueKind> RejectedKinds => new()
    {
        RegistryValueKind.Binary,
        RegistryValueKind.DWord,
        RegistryValueKind.MultiString,
        RegistryValueKind.None,
        RegistryValueKind.QWord,
        RegistryValueKind.Unknown,
        (RegistryValueKind)999,
    };

    [Theory]
    [MemberData(nameof(RejectedKinds))]
    public void UnsupportedKindsNeverFetchOrStringify(RegistryValueKind kind)
    {
        var fetches = 0;
        var read = WindowsLegacyFingerprintSource.ReadMappedValue(FingerprintField.MachineGuid, kind, () =>
        {
            fetches++;
            return new PrivateValue();
        });

        Assert.Equal(0, fetches);
        Assert.Equal(FingerprintReadStatus.UnsupportedType, read.Status);
        Assert.Null(read.Text);
    }

    [Theory]
    [InlineData(RegistryValueKind.String)]
    [InlineData(RegistryValueKind.ExpandString)]
    public void SupportedKindWithMissingOrNonStringDataIsInconsistent(RegistryValueKind kind)
    {
        Assert.Equal(FingerprintReadStatus.InconsistentRead, WindowsLegacyFingerprintSource.ReadMappedValue(FingerprintField.MachineGuid, kind, () => null).Status);
        Assert.Equal(FingerprintReadStatus.InconsistentRead, WindowsLegacyFingerprintSource.ReadMappedValue(FingerprintField.MachineGuid, kind, () => 7).Status);
    }

    [Fact]
    public void MapperEnforcesProductionLengthWithoutRetainingOrTruncating()
    {
        var accepted = WindowsLegacyFingerprintSource.ReadMappedValue(FingerprintField.MachineGuid, RegistryValueKind.String, () => new string('x', 4096));
        var rejected = WindowsLegacyFingerprintSource.ReadMappedValue(FingerprintField.MachineGuid, RegistryValueKind.String, () => new string('x', 4097));

        Assert.Equal(FingerprintReadStatus.Succeeded, accepted.Status);
        Assert.Equal(4096, accepted.Text!.Length);
        Assert.Equal(FingerprintReadStatus.TextTooLong, rejected.Status);
        Assert.Null(rejected.Text);
    }

    [Theory]
    [InlineData(RegistryValueKind.DWord, 1)]
    [InlineData(RegistryValueKind.String, 4097)]
    public void BlockingFirstPairedReadStopsSecondValueQuery(RegistryValueKind firstKind, int firstLength)
    {
        var descriptor = WindowsLegacyFingerprintSource.Registry64Descriptors[1];
        var kindReads = new List<string>();
        var valueReads = new List<string>();

        var reads = WindowsLegacyFingerprintSource.ReadMappedBlock(
            descriptor,
            name => { kindReads.Add(name); return name == "Identifier" ? firstKind : RegistryValueKind.String; },
            name => { valueReads.Add(name); return new string('x', name == "Identifier" ? firstLength : 1); });

        Assert.Equal(["Identifier"], kindReads);
        Assert.Equal(firstKind == RegistryValueKind.String ? ["Identifier"] : [], valueReads);
        Assert.Equal(FingerprintReadStatus.NotAttempted, reads[1].Status);
    }

    [Fact]
    public void SemanticInvalidityDoesNotStopSecondPairedSourceRead()
    {
        var descriptor = WindowsLegacyFingerprintSource.Registry64Descriptors[1];
        var valueReads = new List<string>();

        var reads = WindowsLegacyFingerprintSource.ReadMappedBlock(
            descriptor,
            _ => RegistryValueKind.String,
            name => { valueReads.Add(name); return name == "Identifier" ? "\ud800" : "vendor"; });

        Assert.Equal(["Identifier", "VendorIdentifier"], valueReads);
        Assert.All(reads, read => Assert.Equal(FingerprintReadStatus.Succeeded, read.Status));
    }

    [Fact]
    public void MissingSubkeyMarksFirstAndDoesNotAttemptPartner()
    {
        var descriptor = WindowsLegacyFingerprintSource.Registry64Descriptors[2];
        var reads = WindowsLegacyFingerprintSource.FailedBlock(descriptor, FingerprintReadStatus.MissingKey);

        Assert.Equal(FingerprintReadStatus.MissingKey, reads[0].Status);
        Assert.Equal(FingerprintReadStatus.NotAttempted, reads[1].Status);
    }

    [Fact]
    public void IndependentBlocksContinueAfterEarlierFailure()
    {
        var visited = new List<string>();
        var snapshot = WindowsLegacyFingerprintSource.CollectAvailableSnapshot(descriptor =>
        {
            visited.Add(descriptor.SubKey);
            if (descriptor.Values.Count == 1)
            {
                return WindowsLegacyFingerprintSource.FailedBlock(descriptor, FingerprintReadStatus.AccessDenied);
            }

            return WindowsLegacyFingerprintSource.ReadMappedBlock(
                descriptor,
                _ => RegistryValueKind.String,
                _ => "synthetic");
        });

        Assert.Equal(3, visited.Count);
        Assert.Equal(FingerprintReadStatus.AccessDenied, snapshot.Fields.Single(value => value.Field == FingerprintField.MachineGuid).Status);
        Assert.Equal(FingerprintReadStatus.Succeeded, snapshot.Fields.Single(value => value.Field == FingerprintField.CpuVendor).Status);
        Assert.Equal(FingerprintReadStatus.Succeeded, snapshot.Fields.Single(value => value.Field == FingerprintField.BiosManufacturer).Status);
    }

    [Fact]
    public void NarrowQueriesAreCaseInsensitiveAtRegistryBoundaryAndRequestExactlyFiveFixedNames()
    {
        var stored = new Dictionary<string, (RegistryValueKind Kind, object Value)>(StringComparer.OrdinalIgnoreCase)
        {
            ["machineguid"] = (RegistryValueKind.String, "synthetic-machine"),
            ["identifier"] = (RegistryValueKind.String, "synthetic-identifier"),
            ["vendoridentifier"] = (RegistryValueKind.String, "synthetic-vendor"),
            ["baseboardproduct"] = (RegistryValueKind.String, "synthetic-product"),
            ["baseboardmanufacturer"] = (RegistryValueKind.String, "synthetic-manufacturer"),
        };
        var kindQueries = new List<string>();
        var valueQueries = new List<string>();

        var snapshot = WindowsLegacyFingerprintSource.CollectAvailableSnapshot(descriptor =>
            WindowsLegacyFingerprintSource.ReadMappedBlock(
                descriptor,
                name => { kindQueries.Add(name); return stored[name].Kind; },
                name => { valueQueries.Add(name); return stored[name].Value; }));

        string[] expected = ["MachineGuid", "Identifier", "VendorIdentifier", "BaseBoardProduct", "BaseBoardManufacturer"];
        Assert.Equal(expected, kindQueries);
        Assert.Equal(expected, valueQueries);
        Assert.All(snapshot.Fields, read => Assert.Equal(FingerprintReadStatus.Succeeded, read.Status));
    }

    [Theory]
    [InlineData(2, (byte)FingerprintReadStatus.MissingValue)]
    [InlineData(unchecked((int)0x80070002), (byte)FingerprintReadStatus.IoFailure)]
    [InlineData(5, (byte)FingerprintReadStatus.IoFailure)]
    [InlineData(unchecked((int)0x80131620), (byte)FingerprintReadStatus.IoFailure)]
    public void NarrowKindQueryDistinguishesRawMissingCodeFromOtherIoErrors(int hresult, byte expectedValue)
    {
        var descriptor = WindowsLegacyFingerprintSource.Registry64Descriptors[0];
        var expected = (FingerprintReadStatus)expectedValue;

        var reads = WindowsLegacyFingerprintSource.ReadMappedBlock(
            descriptor,
            _ => throw new IOException("PRIVATE_NATIVE_ERROR", hresult),
            _ => throw new InvalidOperationException("value fetch must not run"));

        var read = Assert.Single(reads);
        Assert.Equal(expected, read.Status);
        Assert.Null(read.Text);
        Assert.DoesNotContain("PRIVATE_NATIVE_ERROR", read.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void NarrowKindQueryMapsAccessDeniedWithoutFetchingValue()
    {
        var fetches = 0;
        var reads = WindowsLegacyFingerprintSource.ReadMappedBlock(
            WindowsLegacyFingerprintSource.Registry64Descriptors[0],
            _ => throw new UnauthorizedAccessException("PRIVATE_ACCESS_ERROR"),
            _ => { fetches++; return "unreachable"; });

        Assert.Equal(0, fetches);
        Assert.Equal(FingerprintReadStatus.AccessDenied, Assert.Single(reads).Status);
    }

    [Theory]
    [InlineData(typeof(UnauthorizedAccessException), (byte)FingerprintReadStatus.AccessDenied)]
    [InlineData(typeof(SecurityException), (byte)FingerprintReadStatus.AccessDenied)]
    [InlineData(typeof(IOException), (byte)FingerprintReadStatus.IoFailure)]
    public void RecoverableRegistryErrorsHaveFiniteMapping(Type exceptionType, byte expectedValue)
    {
        var expected = (FingerprintReadStatus)expectedValue;
        var exception = (Exception)Activator.CreateInstance(exceptionType, "PRIVATE_NATIVE_ERROR")!;

        Assert.Equal(expected, WindowsLegacyFingerprintSource.MapRegistryException(exception));
    }

    [Fact]
    public void FieldReadDiagnosticNeverContainsRawValue()
    {
        var marker = "PRIVATE_FIELD_VALUE";
        var read = WindowsLegacyFingerprintSource.ReadMappedValue(FingerprintField.MachineGuid, RegistryValueKind.String, () => marker);

        Assert.DoesNotContain(marker, read.ToString(), StringComparison.Ordinal);
    }

    private sealed class PrivateValue
    {
        public override string ToString() => throw new InvalidOperationException("must not stringify");
    }
}
