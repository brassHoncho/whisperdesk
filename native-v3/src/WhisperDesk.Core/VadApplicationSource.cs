using System.Runtime.InteropServices;

namespace WhisperDesk.Core;

internal sealed class VadSourceApproval
{
    private readonly byte[] _manifestBytes;
    private VadSourceApproval(
        string deliveryChannel,
        string profile,
        string architecture,
        string sourceLayout,
        string reviewIdentity,
        ReadOnlySpan<byte> manifestBytes,
        IReadOnlyList<VadRuntimeEntry> entries)
    {
        DeliveryChannel = deliveryChannel;
        Profile = profile;
        Architecture = architecture;
        SourceLayout = sourceLayout;
        ReviewIdentity = reviewIdentity;
        _manifestBytes = manifestBytes.ToArray();
        Entries = Array.AsReadOnly(entries.ToArray());
    }

    internal string DeliveryChannel { get; }
    internal string Profile { get; }
    internal string Architecture { get; }
    internal string SourceLayout { get; }
    internal string ReviewIdentity { get; }
    internal byte[] GetManifestBytes() => _manifestBytes.ToArray();
    internal IReadOnlyList<VadRuntimeEntry> Entries { get; }

    internal static VadSourceApproval FromCatalog(VadApprovedCatalog catalog) =>
        new(catalog.DeliveryChannel, catalog.Profile, catalog.Architecture, catalog.SourceLayout,
            catalog.SourceAcceptanceRevision, catalog.GetManifestBytes(), catalog.Entries);

    internal static VadSourceApproval CreateSyntheticTestOnly(
        string deliveryChannel,
        string profile,
        string architecture,
        string sourceLayout,
        string reviewIdentity,
        ReadOnlySpan<byte> manifestBytes,
        IReadOnlyList<VadRuntimeEntry> entries) =>
        new(deliveryChannel, profile, architecture, sourceLayout, reviewIdentity, manifestBytes, entries);

    internal VadSourceApproval WithTestOnlyOverrides(string? channel, string? architecture) =>
        new(channel ?? DeliveryChannel, Profile, architecture ?? Architecture, SourceLayout, ReviewIdentity, _manifestBytes, Entries);
}

internal sealed record VadApplicationSourceTestContext(
    VadSourceApproval Approval,
    string ApplicationBaseDirectory,
    string ProcessPath,
    Architecture ProcessArchitecture,
    VadSourceIoTestObserver? Observer = null);

internal sealed class VadSourceIoTestObserver
{
    private readonly List<(int Requested, int Returned)> _reads = [];
    internal int EnumeratedEntries { get; private set; }
    internal IReadOnlyList<(int Requested, int Returned)> Reads => _reads;
    internal void ObserveEnumeration() => EnumeratedEntries++;
    internal void ObserveRead(int requested, int returned) => _reads.Add((requested, returned));
}

internal sealed class VadApplicationSource : IDisposable
{
    private readonly VadSourceFileAccess _files;

    private VadApplicationSource(string sourceRoot, VadSourceApproval approval, VadSourceFileAccess files)
    {
        SourceRoot = sourceRoot;
        Approval = approval;
        _files = files;
    }

    internal string SourceRoot { get; }
    internal VadSourceApproval Approval { get; }

    internal static VadApplicationSource? OpenCurrentApplication()
    {
        var catalog = VadApprovedCatalog.LoadCompiled();
        if (catalog is null) return null;
        var processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath)) throw Unavailable();
        return Open(VadSourceApproval.FromCatalog(catalog), AppContext.BaseDirectory, processPath, RuntimeInformation.ProcessArchitecture, null);
    }

    internal static VadApplicationSource OpenInjectedTestOnly(VadApplicationSourceTestContext context)
        => Open(context.Approval, context.ApplicationBaseDirectory, context.ProcessPath, context.ProcessArchitecture, context.Observer);

    private static VadApplicationSource Open(
        VadSourceApproval approval,
        string applicationBaseDirectory,
        string processPath,
        Architecture processArchitecture,
        VadSourceIoTestObserver? observer)
    {
        try
        {
            if (approval.DeliveryChannel != "engineering-preview" || approval.Profile != "vad-dev-preview-v1" ||
                approval.Architecture != "x64" || approval.SourceLayout != "WhisperDesk.VadPreview" || processArchitecture != Architecture.X64)
                throw Unavailable();
            var appBase = VadSourceFileAccess.CanonicalLocalPath(applicationBaseDirectory, directory: true);
            var process = VadSourceFileAccess.CanonicalLocalPath(processPath, directory: false);
            if (!VadSourceFileAccess.IsWithin(appBase, process)) throw Unavailable();
            var root = VadSourceFileAccess.CanonicalLocalPath(Path.Combine(appBase, approval.SourceLayout), directory: true);
            return new(root, approval, VadSourceFileAccess.Open(appBase, process, root, approval, observer));
        }
        catch (IOException exception) when (exception.Message != "VAD source unavailable.") { throw Unavailable(exception); }
        catch (UnauthorizedAccessException exception) { throw Unavailable(exception); }
        catch (ArgumentException exception) { throw Unavailable(exception); }
        catch (NotSupportedException exception) { throw Unavailable(exception); }
        catch (System.ComponentModel.Win32Exception exception) { throw Unavailable(exception); }
    }

    internal void Recheck() => _files.Recheck();

    internal Task<long> CopyVerifiedAsync(string relativePath, Stream destination, long bytes, string sha256, CancellationToken token) =>
        _files.CopyVerifiedAsync(relativePath, destination, bytes, sha256, token);

    public void Dispose() => _files.Dispose();

    private static IOException Unavailable(Exception? inner = null) => new("VAD source unavailable.", inner);
}
