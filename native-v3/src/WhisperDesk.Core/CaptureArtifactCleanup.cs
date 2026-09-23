using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace WhisperDesk.Core;

public enum ArtifactCleanupResult { Deleted, Preserved }

public static class CaptureArtifactCleanup
{
    /// <summary>No path deletion: exclusive delete-rights handle is checked, then marked for deletion.</summary>
    public static ArtifactCleanupResult Delete(CaptureArtifact artifact)
    {
        try
        {
            var nativePath = VadNativePath.ForIo(artifact.Path);
            using var lease = CaptureDirectoryLease.AcquireValidatedExtendedPath(Path.GetDirectoryName(artifact.Path)!);
            using var handle = CreateFile(nativePath, 0x00010000 | 0x80, 0, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
            if (handle.IsInvalid || !Matches(handle, artifact)) return ArtifactCleanupResult.Preserved;
            var delete = 1;
            return SetFileInformationByHandle(handle, 4, ref delete, 4) ? ArtifactCleanupResult.Deleted : ArtifactCleanupResult.Preserved;
        }
        catch { return ArtifactCleanupResult.Preserved; }
    }

    internal static IDisposable LockForRetry(CaptureArtifact artifact)
    {
        CaptureDirectoryLease? directory = null; SafeFileHandle? handle = null;
        try
        {
            var nativePath = VadNativePath.ForIo(artifact.Path);
            directory = CaptureDirectoryLease.AcquireValidatedExtendedPath(Path.GetDirectoryName(artifact.Path)!);
            handle = CreateFile(nativePath, 0x80000000, 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
            if (handle.IsInvalid || !Matches(handle, artifact)) throw new IOException();
            return new RetryLease(directory, handle);
        }
        catch
        {
            handle?.Dispose(); directory?.Dispose();
            throw new TranscriptionException(TranscriptionErrorCode.AudioInvalid, "Retained audio identity could not be verified; the file was preserved.");
        }
    }
    private sealed class RetryLease(CaptureDirectoryLease directory, SafeFileHandle handle) : IDisposable
    { public void Dispose() { handle.Dispose(); directory.Dispose(); } }
    private static bool Matches(SafeFileHandle handle, CaptureArtifact artifact)
    {
        var identity = CaptureHandleIdentityReader.Read(handle);
        CaptureDirectoryLease.DemandLocal(identity.FinalPath);
        if (!GetFileInformationByHandle(handle, out var info) || info.NumberOfLinks != 1) return false;
        return (identity.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0 &&
            identity.VolumeSerialNumber == artifact.VolumeSerialNumber && identity.FileIndex == artifact.FileIndex &&
            string.Equals(identity.FinalPath, artifact.Path, StringComparison.OrdinalIgnoreCase);
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfo
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint Volume, SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, ref int information, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfo info);
}
