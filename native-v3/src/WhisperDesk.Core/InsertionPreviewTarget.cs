using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace WhisperDesk.Core;

/// <summary>One controlled target lifetime, never a general foreground-window selector.</summary>
public sealed class InsertionPreviewTargetBinding
{
    public InsertionPreviewTargetBinding(uint processId, ulong creationFileTime, ulong topWindow, ulong editWindow)
    {
        if (processId is 0 or > int.MaxValue || creationFileTime is 0 or > long.MaxValue ||
            topWindow is 0 or > long.MaxValue || editWindow is 0 or > long.MaxValue || topWindow == editWindow)
            throw new ArgumentException("The controlled target binding is invalid.");
        ProcessId = processId; CreationFileTime = creationFileTime; TopWindow = topWindow; EditWindow = editWindow;
    }
    public uint ProcessId { get; }
    public ulong CreationFileTime { get; }
    public ulong TopWindow { get; }
    public ulong EditWindow { get; }
    public override string ToString() => nameof(InsertionPreviewTargetBinding);

    internal static InsertionPreviewTargetBinding ParseHandshake(ReadOnlyMemory<byte> bytes, int ownedProcessId)
    {
        if (bytes.Length is 0 or > 1024) throw new InvalidDataException("Invalid target greeting.");
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 2 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid target greeting.");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != 4 || !properties.Select(item => item.Name).Order(StringComparer.Ordinal)
            .SequenceEqual(new[] { "created", "edit", "pid", "top" })) throw new InvalidDataException("Invalid target greeting.");
        var result = new InsertionPreviewTargetBinding(root.GetProperty("pid").GetUInt32(),
            root.GetProperty("created").GetUInt64(), root.GetProperty("top").GetUInt64(), root.GetProperty("edit").GetUInt64());
        if (result.ProcessId != ownedProcessId) throw new InvalidDataException("Target greeting identity mismatch.");
        return result;
    }
}

/// <summary>Locks the two hash-checked engineering executables for the preview lifetime.</summary>
public sealed class InsertionPreviewArtifacts : IDisposable
{
    private readonly List<FileStream> _leases = [];
    private InsertionPreviewArtifacts(string root) { HelperPath = Path.Combine(root, "insertion-preview-host.exe"); TargetPath = Path.Combine(root, "insertion-preview-target.exe"); }
    public string HelperPath { get; }
    public string TargetPath { get; }
    public static async Task<InsertionPreviewArtifacts> OpenAsync(string directory, CancellationToken token = default)
    {
        if (!Path.IsPathFullyQualified(directory) || directory.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidDataException("Preview artifacts require a local absolute directory.");
        var root = Path.GetFullPath(directory);
        var result = new InsertionPreviewArtifacts(root);
        try
        {
            for (var cursor = new DirectoryInfo(root); cursor is not null; cursor = cursor.Parent)
                if ((cursor.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Linked preview artifacts are unavailable.");
            var manifestPath = Path.Combine(root, "preview-inputs.json");
            if ((File.GetAttributes(manifestPath) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Linked preview manifest is unavailable.");
            using var manifest = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (manifest.Length is 0 or > 16384) throw new InvalidDataException("Invalid preview manifest.");
            using var document = await JsonDocument.ParseAsync(manifest, cancellationToken: token).ConfigureAwait(false);
            var record = document.RootElement;
            if (record.GetProperty("schemaVersion").GetInt32() != 1 || record.GetProperty("architecture").GetString() != "x64" ||
                record.GetProperty("profile").GetString() != "insertion-engineering-preview") throw new InvalidDataException("Invalid preview profile.");
            var files = record.GetProperty("files").EnumerateArray().ToArray();
            if (files.Length != 2) throw new InvalidDataException("The preview requires exactly two executables.");
            foreach (var (role, name) in new[] { ("host", "insertion-preview-host.exe"), ("target", "insertion-preview-target.exe") })
            {
                var item = files.Single(file => file.GetProperty("role").GetString() == role);
                if (item.GetProperty("name").GetString() != name) throw new InvalidDataException("Invalid preview executable name.");
                var path = Path.Combine(root, name);
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Linked preview executable is unavailable.");
                var lease = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                result._leases.Add(lease);
                if (lease.Length != item.GetProperty("bytes").GetInt64() || !string.Equals(
                    Convert.ToHexString(await SHA256.HashDataAsync(lease, token).ConfigureAwait(false)).ToLowerInvariant(),
                    item.GetProperty("sha256").GetString(), StringComparison.Ordinal)) throw new InvalidDataException("Preview executable verification failed.");
            }
            return result;
        }
        catch { result.Dispose(); throw; }
    }
    public void Dispose() { foreach (var lease in _leases) lease.Dispose(); _leases.Clear(); }
}

/// <summary>Owned controlled editor launched only by an explicit engineering-preview action.</summary>
public sealed class InsertionPreviewTarget : IAsyncDisposable
{
    private readonly WindowsOwnedProcess _process;
    private InsertionPreviewTarget(WindowsOwnedProcess process, InsertionPreviewTargetBinding binding) { _process = process; Binding = binding; }
    public InsertionPreviewTargetBinding Binding { get; }
    public Task Exited => _process.ParentExit;
    public bool HasExited => _process.ParentExit.IsCompleted;

    public static async Task<InsertionPreviewTarget> StartAsync(InsertionPreviewArtifacts artifacts, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(artifacts);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var pipe = PrivateInsertionPipe.Create();
        var connected = pipe.Stream.WaitForConnectionAsync(deadline.Token);
        WindowsOwnedProcess? child = null;
        try
        {
            child = await WindowsOwnedProcess.LaunchAsync(new ProcessRequest(artifacts.TargetPath,
                [pipe.Name, Environment.ProcessId.ToString(CultureInfo.InvariantCulture)]), cancellationToken: deadline.Token).ConfigureAwait(false);
            await connected.ConfigureAwait(false);
            pipe.Authenticate(child.ProcessId);
            var prefix = new byte[4];
            await pipe.Stream.ReadExactlyAsync(prefix, deadline.Token).ConfigureAwait(false);
            var count = BinaryPrimitives.ReadUInt32LittleEndian(prefix);
            if (count is 0 or > 1024) throw new InvalidDataException("Invalid target greeting size.");
            var bytes = new byte[count];
            await pipe.Stream.ReadExactlyAsync(bytes, deadline.Token).ConfigureAwait(false);
            var binding = InsertionPreviewTargetBinding.ParseHandshake(bytes, child.ProcessId);
            using var process = Process.GetProcessById(child.ProcessId);
            if (child.ParentExit.IsCompleted || (ulong)process.StartTime.ToUniversalTime().ToFileTimeUtc() != binding.CreationFileTime)
                throw new InvalidDataException("The controlled target lifetime changed.");
            return new(child, binding);
        }
        catch
        {
            deadline.Cancel();
            pipe.Dispose();
            try { await connected.ConfigureAwait(false); } catch { }
            if (child is not null) await child.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
    public ValueTask DisposeAsync() => _process.DisposeAsync();
}
