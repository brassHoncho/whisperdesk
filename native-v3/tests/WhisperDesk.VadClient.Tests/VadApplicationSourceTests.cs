using System.Reflection;
using WhisperDesk.Core;
using System.Runtime.Versioning;

namespace WhisperDesk.VadClient.Tests;

[SupportedOSPlatform("windows")]
public sealed class VadApplicationSourceTests
{
    [Fact]
    public void ApprovedManifestBytesAreRetainedWithDefensiveOwnership()
    {
        var approval = Resource("WhisperDesk.VadClient.Tests.VadCatalog.approval.json");
        var manifest = Resource("WhisperDesk.VadClient.Tests.VadCatalog.manifest.json");
        var catalog = VadApprovedCatalog.ParseForTests(
            approval,
            Convert.FromHexString("43fb68160edd323f812d5e1bac9862d10b73b6c50c4029c7708205883664582b"),
            manifest);

        Array.Clear(manifest);
        var first = catalog.GetManifestBytes();
        first[0] ^= 1;
        var second = catalog.GetManifestBytes();

        Assert.Equal(38626, second.Length);
        Assert.Equal((byte)'{', second[0]);
    }

    [Fact]
    public void TestOnlyContextDerivesAndHoldsExactPreviewClosure()
    {
        using var fixture = new VadMaterializationFixture();
        using var source = VadApplicationSource.OpenInjectedTestOnly(fixture.Context());

        Assert.Equal(fixture.SourceRoot, source.SourceRoot);
        Assert.Throws<IOException>(() => File.Move(fixture.SourcePath("Runtime/Vad/host/WhisperDesk.VadHost.exe"), fixture.SourcePath("Runtime/Vad/host/moved.exe")));
        source.Recheck();
    }

    [Theory]
    [InlineData("production", null)]
    [InlineData(null, "arm64")]
    public void UnsupportedChannelOrArchitectureIsRejectedBeforeSourceAccess(string? channel, string? architecture)
    {
        using var fixture = new VadMaterializationFixture();

        var error = Assert.Throws<IOException>(() => VadApplicationSource.OpenInjectedTestOnly(fixture.Context(channel, architecture)));

        Assert.Equal("VAD source unavailable.", error.Message);
    }

    [Fact]
    public void ProcessOutsideTrustedAppBaseAndDestinationAsSourceAreRejected()
    {
        using var fixture = new VadMaterializationFixture();
        var outside = Path.Combine(fixture.Root, "outside.exe");
        File.WriteAllBytes(outside, [9]);

        Assert.Throws<IOException>(() => VadApplicationSource.OpenInjectedTestOnly(fixture.Context(processPath: outside)));
        Assert.Throws<IOException>(() => VadApplicationSource.OpenInjectedTestOnly(fixture.Context(appBase: fixture.Destination, processPath: outside)));
    }

    [Theory]
    [InlineData("extra")]
    [InlineData("missing")]
    [InlineData("wrong-length")]
    [InlineData("missing-model")]
    [InlineData("missing-notice")]
    public void IncompleteOrUnexpectedClosureIsRejected(string mutation)
    {
        using var fixture = new VadMaterializationFixture();
        var host = fixture.SourcePath("Runtime/Vad/host/WhisperDesk.VadHost.exe");
        if (mutation == "extra") File.WriteAllBytes(fixture.SourcePath("Runtime/Vad/host/extra.dll"), [1]);
        else if (mutation == "missing") File.Delete(host);
        else if (mutation == "missing-model") File.Delete(fixture.SourcePath("Runtime/Vad/model/silero-v6.2.1.onnx"));
        else if (mutation == "missing-notice") File.Delete(fixture.SourcePath("Runtime/Vad/notices/Silero-VAD-LICENSE.txt"));
        else using (var stream = File.Open(host, FileMode.Append, FileAccess.Write, FileShare.Read)) stream.WriteByte(1);

        Assert.Throws<IOException>(() => VadApplicationSource.OpenInjectedTestOnly(fixture.Context()));
    }

    [Theory]
    [InlineData("wrong-manifest-length")]
    [InlineData("wrong-manifest-hash")]
    public void ChangedManifestBytesAreRejected(string mutation)
    {
        using var fixture = new VadMaterializationFixture();
        var path = fixture.SourcePath("manifest.json");
        var bytes = File.ReadAllBytes(path);
        if (mutation == "wrong-manifest-length") Array.Resize(ref bytes, bytes.Length + 1);
        else bytes[0] ^= 1;
        File.WriteAllBytes(path, bytes);

        Assert.Throws<IOException>(() => VadApplicationSource.OpenInjectedTestOnly(fixture.Context()));
    }

    [Fact]
    public void ApprovalInventoryAboveConfiguredFileLimitIsRejected()
    {
        using var fixture = new VadMaterializationFixture();
        var observer = new VadSourceIoTestObserver();
        var entries = Enumerable.Range(0, 513)
            .Select(index => new VadRuntimeEntry($"Runtime/Vad/bounded/{index:D3}.bin", 1, new string('0', 64)))
            .ToArray();
        var approval = VadSourceApproval.CreateSyntheticTestOnly(
            "engineering-preview", "vad-dev-preview-v1", "x64", "WhisperDesk.VadPreview", new string('a', 40),
            fixture.Approval.GetManifestBytes(), entries);

        Assert.Throws<IOException>(() => VadApplicationSource.OpenInjectedTestOnly(
            new(approval, fixture.AppBase, fixture.ProcessPath, System.Runtime.InteropServices.Architecture.X64, observer)));
        Assert.Equal(0, observer.EnumeratedEntries);
        Assert.Empty(observer.Reads);
    }

    [Fact]
    public async Task HeldSourceReadUsesBoundedRequestAndOneByteExcessProbe()
    {
        using var fixture = new VadMaterializationFixture();
        var observer = new VadSourceIoTestObserver();
        using var source = VadApplicationSource.OpenInjectedTestOnly(fixture.Context(observer: observer));
        var entry = fixture.Approval.Entries[0];
        using var destination = new MemoryStream();

        var delivered = await source.CopyVerifiedAsync(
            entry.RelativePath, destination, entry.Bytes, entry.Sha256, CancellationToken.None);

        Assert.Equal(entry.Bytes, delivered);
        Assert.Equal([(checked((int)entry.Bytes), checked((int)entry.Bytes)), (1, 0)], observer.Reads);
        Assert.All(observer.Reads, read => Assert.InRange(read.Requested, 1, 128 * 1024));
    }

    [Fact]
    public void UnexpectedClosureEnumerationStopsAtSyntheticClosureBound()
    {
        using var fixture = new VadMaterializationFixture();
        var observer = new VadSourceIoTestObserver();
        for (var index = 0; index < 100; index++)
            File.WriteAllBytes(fixture.SourcePath($"unexpected-{index:D3}.bin"), [1]);

        Assert.Throws<IOException>(() => VadApplicationSource.OpenInjectedTestOnly(fixture.Context(observer: observer)));

        Assert.InRange(observer.EnumeratedEntries, 1, 35);
        Assert.Empty(observer.Reads);
    }

    [Fact]
    public void SourceFileSymlinkCapabilityIsRecordedAndRejectedWhenAvailable()
    {
        using var fixture = new VadMaterializationFixture();
        var outcome = fixture.TryReplaceFileWithUnprivilegedSymbolicLink("Runtime/Vad/host/WhisperDesk.VadHost.exe");

        if (outcome.Created)
            Assert.Throws<IOException>(() => VadApplicationSource.OpenInjectedTestOnly(fixture.Context()));
        else
            Assert.NotEqual(0, outcome.Win32Error);
    }

    [Fact]
    public void OutsideRootCatalogPathAndHardlinkAliasAreRejected()
    {
        using var fixture = new VadMaterializationFixture();
        var outsideEntries = fixture.Approval.Entries.ToArray();
        outsideEntries[0] = outsideEntries[0] with { RelativePath = "Runtime/Vad/host/../../../../outside.exe" };
        var outsideApproval = VadSourceApproval.CreateSyntheticTestOnly(
            "engineering-preview", "vad-dev-preview-v1", "x64", "WhisperDesk.VadPreview", new string('a', 40), fixture.Approval.GetManifestBytes(), outsideEntries);
        Assert.Throws<IOException>(() => VadApplicationSource.OpenInjectedTestOnly(new(outsideApproval, fixture.AppBase, fixture.ProcessPath, System.Runtime.InteropServices.Architecture.X64)));

        fixture.ReplaceWithHardLink("Runtime/Vad/host/WhisperDesk.VadHost.exe");
        Assert.Throws<IOException>(() => VadApplicationSource.OpenInjectedTestOnly(fixture.Context()));
    }

    [Theory]
    [InlineData("source-directory")]
    [InlineData("application-ancestor")]
    public void ReparseDirectoryOrAncestorIsRejected(string location)
    {
        using var fixture = new VadMaterializationFixture();
        var context = fixture.Context();
        if (location == "source-directory") fixture.ReplaceDirectoryWithJunction("Runtime/Vad/model");
        else context = fixture.ContextThroughJunctionAncestor();

        Assert.Throws<IOException>(() => VadApplicationSource.OpenInjectedTestOnly(context));
    }

    private static byte[] Resource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name) ?? throw new InvalidOperationException(name);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}
