using System.Text;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class InsertionPreviewBindingTests
{
    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("{\"created\":1,\"edit\":2,\"pid\":3}")]
    [InlineData("{\"created\":1,\"edit\":2,\"pid\":3,\"top\":4,\"extra\":5}")]
    [InlineData("{\"created\":1,\"edit\":2,\"pid\":3,\"top\":4,\"top\":5}")]
    [InlineData("{\"created\":1,\"edit\":2,\"pid\":3,\"unknown\":4}")]
    public void ParseHandshakeRejectsMalformedDuplicateAndUnknownProperties(string json)
    {
        Assert.ThrowsAny<Exception>(() => Parse(json, 3));
    }

    [Fact]
    public void ParseHandshakeRejectsOversizedPayloadAndPidMismatch()
    {
        Assert.ThrowsAny<Exception>(() => Parse(new string('x', 1025), 3));
        Assert.Throws<InvalidDataException>(() => Parse("{\"created\":1,\"edit\":2,\"pid\":4,\"top\":3}", 3));
    }

    [Fact]
    public void ParseHandshakeAcceptsValidDecimalNumericFields()
    {
        var result = Parse("{\"created\":9007199254740991,\"edit\":12,\"pid\":42,\"top\":11}", 42);

        Assert.Equal((uint)42, result.ProcessId);
        Assert.Equal((ulong)9007199254740991, result.CreationFileTime);
        Assert.Equal((ulong)11, result.TopWindow);
        Assert.Equal((ulong)12, result.EditWindow);
    }

    [Theory]
    [InlineData(0u, 1UL, 2UL, 3UL)]
    [InlineData(1u, 0UL, 2UL, 3UL)]
    [InlineData(1u, 1UL, 0UL, 3UL)]
    [InlineData(1u, 1UL, 2UL, 0UL)]
    [InlineData(1u, 1UL, 2UL, 2UL)]
    public void BindingRejectsZeroOrSameHandles(uint pid, ulong created, ulong top, ulong edit)
    {
        Assert.Throws<ArgumentException>(() => new InsertionPreviewTargetBinding(pid, created, top, edit));
    }

    [Theory]
    [InlineData(2147483648u, 1UL, 2UL, 3UL)]
    [InlineData(1u, 9223372036854775808UL, 2UL, 3UL)]
    [InlineData(1u, 1UL, 9223372036854775808UL, 3UL)]
    [InlineData(1u, 1UL, 2UL, 9223372036854775808UL)]
    public void BindingRejectsValuesOutsideProcessAndNativeHandleRanges(uint pid, ulong created, ulong top, ulong edit)
    {
        Assert.Throws<ArgumentException>(() => new InsertionPreviewTargetBinding(pid, created, top, edit));
    }

    [Fact]
    public void PreviewBindingRequiresDedicatedHelperFilename()
    {
        var binding = ValidBinding();
        var ordinary = Path.Combine(Path.GetTempPath(), "insertion-host.exe");

        Assert.Throws<ArgumentException>(() => new WindowsInsertionSettings(ordinary, [], binding));
        _ = new WindowsInsertionSettings(Path.Combine(Path.GetTempPath(), "insertion-preview-host.exe"), [], binding);
    }

    [Fact]
    public void ProductionLaunchArgumentsRemainPipeAndParentOnly()
    {
        var settings = new WindowsInsertionSettings(Path.Combine(Path.GetTempPath(), "insertion-host.exe"), []);

        Assert.Equal(InsertionDispatchMode.UnicodeKeyboardBatch, settings.DispatchMode);
        Assert.Equal(new[] { "pipe-name", "123" }, settings.LaunchArguments("pipe-name", 123));
    }

    [Fact]
    public void TargetAddressedModeIsExplicitAndCannotUsePreviewBinding()
    {
        var ordinary = new WindowsInsertionSettings(
            Path.Combine(Path.GetTempPath(), "insertion-host.exe"), [], dispatchMode: InsertionDispatchMode.TargetAddressedEdit);

        Assert.Equal(InsertionDispatchMode.TargetAddressedEdit, ordinary.DispatchMode);
        Assert.Throws<ArgumentException>(() => new WindowsInsertionSettings(
            Path.Combine(Path.GetTempPath(), "insertion-preview-host.exe"), [], ValidBinding(),
            InsertionDispatchMode.TargetAddressedEdit));
    }

    [Fact]
    public void SettingsRejectUnknownDispatchMode()
    {
        Assert.Throws<ArgumentException>(() => new WindowsInsertionSettings(
            Path.Combine(Path.GetTempPath(), "insertion-host.exe"), [], dispatchMode: (InsertionDispatchMode)99));
    }

    [Fact]
    public void PreviewLaunchArgumentsUseFixedSequenceAndExactDecimalValues()
    {
        var settings = new WindowsInsertionSettings(
            Path.Combine(Path.GetTempPath(), "insertion-preview-host.exe"), [],
            new InsertionPreviewTargetBinding(42, 9007199254740991, 11, 12));

        Assert.Equal(new[] { "pipe-name", "123", "--preview-target", "42", "9007199254740991", "11", "12" },
            settings.LaunchArguments("pipe-name", 123));
    }

    [Fact]
    public void DiagnosticsDoNotExposeRawBindingValues()
    {
        var binding = new InsertionPreviewTargetBinding(424242, 9007199254740991, 987654321, 987654322);
        var settings = new WindowsInsertionSettings(
            Path.Combine(Path.GetTempPath(), "insertion-preview-host.exe"), [], binding);

        Assert.DoesNotContain("424242", binding.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("9007199254740991", binding.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("987654321", binding.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("424242", settings.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("9007199254740991", settings.ToString(), StringComparison.Ordinal);
    }

    private static InsertionPreviewTargetBinding Parse(string json, int ownedPid) =>
        InsertionPreviewTargetBinding.ParseHandshake(Encoding.UTF8.GetBytes(json), ownedPid);

    private static InsertionPreviewTargetBinding ValidBinding() =>
        new(42, 100, 200, 201);
}
