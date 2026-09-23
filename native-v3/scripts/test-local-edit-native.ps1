#Requires -PSEdition Core
#Requires -Version 7.4

[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Setup', 'Compile', 'Managed', 'Native', 'SyntheticSmoke', 'Synthetic', 'RealModel', 'PreparePreview')]
    [string]$Mode,
    [string]$AcceptedBuildRecord,
    [string]$AcceptedBuildRecordSha256,
    [string]$PrivateRuntimeSetupRecord,
    [string]$PrivateRuntimeSetupRecordSha256,
    [string]$ModelPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$WorktreeRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$SourceRoot = Join-Path $WorktreeRoot '.tools\llama-src-v0.4.0'
$NativeSource = Join-Path $WorktreeRoot 'native-v3\src\WhisperDesk.Edit'
$BuildRoot = Join-Path $WorktreeRoot '.tools\local-edit-native-build'
$ArtifactRoot = Join-Path $WorktreeRoot 'native-v3\artifacts\local-edit-native'
$PlanRoot = Join-Path $WorktreeRoot '.superpowers\sdd\OVERHAUL'
$CoreTests = Join-Path $WorktreeRoot 'native-v3\tests\WhisperDesk.Core.Tests\WhisperDesk.Core.Tests.csproj'
$ManagedOutputRoot = Join-Path $WorktreeRoot 'native-v3\tests\WhisperDesk.Core.Tests\bin\Release\net10.0'
$Dotnet = Join-Path $WorktreeRoot '.tools\dotnet\dotnet.exe'
$DotnetHome = Join-Path $WorktreeRoot '.tools\dotnet-home-task12d'
$ExpectedCommit = '5266f24da75dc449bd56cbed7addb9c8e4a6a73e'
$ExpectedFixtureSha = '0e609257ee466e798e94679721e68a3093794e7fd356110f00d43cbb2eda93e6'
$ExpectedFlags = 'static-crt;cpu-only;portable-x64;dependentloadflag-800'
$ManagedRequiredFiles = @(
    'Microsoft.Data.Sqlite.dll',
    'Microsoft.TestPlatform.CommunicationUtilities.dll',
    'Microsoft.TestPlatform.CoreUtilities.dll',
    'Microsoft.TestPlatform.CrossPlatEngine.dll',
    'Microsoft.TestPlatform.PlatformAbstractions.dll',
    'Microsoft.TestPlatform.Utilities.dll',
    'Microsoft.VisualStudio.CodeCoverage.Shim.dll',
    'Microsoft.VisualStudio.TestPlatform.Common.dll',
    'Microsoft.VisualStudio.TestPlatform.ObjectModel.dll',
    'NSec.Cryptography.dll',
    'Newtonsoft.Json.dll',
    'SQLitePCLRaw.batteries_v2.dll',
    'SQLitePCLRaw.core.dll',
    'SQLitePCLRaw.provider.e_sqlite3.dll',
    'WhisperDesk.Core.Tests.deps.json',
    'WhisperDesk.Core.Tests.dll',
    'WhisperDesk.Core.Tests.runtimeconfig.json',
    'WhisperDesk.Core.dll',
    'local-edit-native.json',
    'offline-license.json',
    'qwen35-profile.json',
    'runtimes/win-x64/native/e_sqlite3.dll',
    'runtimes/win-x64/native/libsodium.dll',
    'speech-wire.json',
    'testhost.dll',
    'testhost.exe',
    'xunit.abstractions.dll',
    'xunit.assert.dll',
    'xunit.core.dll',
    'xunit.execution.dotnet.dll',
    'xunit.runner.visualstudio.testadapter.dll'
)
$ManagedOwnedMethods = @(
    'WhisperDesk.Core.Tests.OwnedChildPrivatePipeTests.PrefixIsAcceptedWithExactRandomSuffixAndAuthenticatedClient',
    'WhisperDesk.Core.Tests.OwnedChildPrivatePipeTests.UnsupportedEditLikePrefixRemainsRejected',
    'WhisperDesk.Core.Tests.OwnedChildPrivatePipeTests.SharedPrimitiveRejectsWrongPidAndUsesImmutablePrivateFlags',
    'WhisperDesk.Core.Tests.OwnedChildPrivatePipeTests.ServerHandleIsNotInheritable'
)
$ManagedFilter = 'FullyQualifiedName~WhisperDesk.Core.Tests.LocalEditNativeIntegrationTests.Managed|FullyQualifiedName~WhisperDesk.Core.Tests.LocalEditProviderTests.|FullyQualifiedName~WhisperDesk.Core.Tests.LocalEditWireTests.|FullyQualifiedName=WhisperDesk.Core.Tests.OwnedChildPrivatePipeTests.PrefixIsAcceptedWithExactRandomSuffixAndAuthenticatedClient|FullyQualifiedName=WhisperDesk.Core.Tests.OwnedChildPrivatePipeTests.UnsupportedEditLikePrefixRemainsRejected|FullyQualifiedName=WhisperDesk.Core.Tests.OwnedChildPrivatePipeTests.SharedPrimitiveRejectsWrongPidAndUsesImmutablePrivateFlags|FullyQualifiedName=WhisperDesk.Core.Tests.OwnedChildPrivatePipeTests.ServerHandleIsNotInheritable'
$SyntheticFilter = 'FullyQualifiedName~WhisperDesk.Core.Tests.LocalEditNativeIntegrationTests.Synthetic'
$SyntheticSmokeFilter = 'FullyQualifiedName=WhisperDesk.Core.Tests.LocalEditNativeIntegrationTests.SyntheticScenario0001PublishesOnlyAfterActualExitAndRetirement'
$RealModelFilter = 'FullyQualifiedName=WhisperDesk.Core.Tests.LocalEditNativeIntegrationTests.RealModelFixedFixtureUsesActualProviderOnceAndMatchesWithoutDiagnosticText'
$ExpectedNativeGroups = @('wire-corpus','wire-codec','wire-transfer','held-file','input-validation','vocabulary','prompt-tokenization','generation')
$script:RunSequence = 0
$script:CurrentRunDirectory = $null

function Get-Sha256([string]$Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }

function Get-TextSha256([string]$Text) {
    $bytes = [Text.Encoding]::UTF8.GetBytes($Text)
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
}

function Assert-Contained([string]$Path, [string]$Container) {
    $resolved = [IO.Path]::GetFullPath($Path)
    $root = [IO.Path]::GetFullPath($Container).TrimEnd('\') + '\'
    if (-not $resolved.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) { throw 'Task12d path escaped its owned container.' }
}

function Assert-ExactPath([string]$Actual, [string]$Expected, [string]$Label) {
    if ([IO.Path]::GetFullPath($Actual).TrimEnd('\') -cne [IO.Path]::GetFullPath($Expected).TrimEnd('\')) {
        throw "Task12d $Label path differs."
    }
}

function Get-FileIdentity([string]$Path, [string]$Name) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw "Task12d file is missing: $Path" }
    $item = Get-Item -LiteralPath $Path
    [ordered]@{ name=$Name; path=$item.FullName; bytes=$item.Length; sha256=Get-Sha256 $item.FullName }
}

function Assert-FileIdentity($Expected, [string]$Label) {
    if ($null -eq $Expected -or [string]::IsNullOrWhiteSpace([string]$Expected.path) -or
        [string]$Expected.sha256 -cnotmatch '^[0-9a-f]{64}$' -or
        -not (Test-Path -LiteralPath $Expected.path -PathType Leaf)) {
        throw "Task12d $Label identity is incomplete."
    }
    $item = Get-Item -LiteralPath $Expected.path
    if ($item.Length -ne [long]$Expected.bytes -or (Get-Sha256 $item.FullName) -cne [string]$Expected.sha256) {
        throw "Task12d $Label identity differs."
    }
}

function Initialize-PrivateRuntimeNativeApi {
    if ('Task12d.PrivateRuntimeIntegration.NativeMethods' -as [type]) { return }
    Add-Type -TypeDefinition @'
using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace Task12d.PrivateRuntimeIntegration
{
    public static class NativeMethods
    {
        private const uint GenericWrite = 0x40000000;
        private const uint QualifyingDirectoryAccess = 0x00020081;
        private const uint FileShareRead = 0x00000001;
        private const uint CreateNew = 1;
        private const uint OpenExisting = 3;
        private const uint SequentialScan = 0x08000000;
        private const uint DirectoryOpenFlags = 0x02200000;
        private const int FileAttributeTagInfo = 9;

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeFileTime { internal uint Low; internal uint High; }

        [StructLayout(LayoutKind.Sequential)]
        private struct ByHandleFileInformation
        {
            internal uint FileAttributes;
            internal NativeFileTime CreationTime;
            internal NativeFileTime LastAccessTime;
            internal NativeFileTime LastWriteTime;
            internal uint VolumeSerialNumber;
            internal uint FileSizeHigh;
            internal uint FileSizeLow;
            internal uint NumberOfLinks;
            internal uint FileIndexHigh;
            internal uint FileIndexLow;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileAttributeTag { internal uint Attributes; internal uint ReparseTag; }

        internal struct DirectorySnapshot
        {
            internal string FinalPath;
            internal uint Attributes;
            internal uint ReparseTag;
            internal uint VolumeSerialNumber;
            internal ulong FileIndex;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SecurityAttributes
        {
            internal int Length;
            internal IntPtr SecurityDescriptor;
            internal int InheritHandle;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
            string text, uint revision, out IntPtr descriptor, out uint descriptorBytes);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateDirectoryW(string path, ref SecurityAttributes securityAttributes);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, uint share,
            ref SecurityAttributes securityAttributes, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle OpenExistingDirectoryW(string path, uint access, uint share,
            IntPtr securityAttributes, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle,
            [Out] char[] path, uint pathLength, uint flags);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle,
            out ByHandleFileInformation information);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass,
            out FileAttributeTag information, uint bufferSize);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        public static void CreateDirectoryWithSecurity(string path, string sddl)
        {
            IntPtr descriptor = Convert(sddl);
            try
            {
                SecurityAttributes attributes = Attributes(descriptor);
                if (!CreateDirectoryW(path, ref attributes))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Atomic protected directory creation failed.");
            }
            finally { if (descriptor != IntPtr.Zero) LocalFree(descriptor); }
        }

        public static void CopyToNewProtectedFile(string source, string destination, string sddl)
        {
            IntPtr descriptor = Convert(sddl);
            SafeFileHandle outputHandle = null;
            try
            {
                SecurityAttributes attributes = Attributes(descriptor);
                outputHandle = CreateFileW(destination, GenericWrite, 0, ref attributes, CreateNew, SequentialScan, IntPtr.Zero);
                if (outputHandle.IsInvalid)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Atomic protected file creation failed.");
                using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, FileOptions.SequentialScan))
                using (var output = new FileStream(outputHandle, FileAccess.Write, 131072, false))
                {
                    outputHandle = null;
                    input.CopyTo(output, 131072);
                    output.Flush(true);
                }
            }
            finally
            {
                if (outputHandle != null) outputHandle.Dispose();
                if (descriptor != IntPtr.Zero) LocalFree(descriptor);
            }
        }

        public sealed class CanonicalRootLease : IDisposable
        {
            private SafeFileHandle _logical;
            private List<SafeFileHandle> _physical;
            private List<DirectorySnapshot> _physicalSnapshots;

            internal CanonicalRootLease(string logicalRoot, string canonicalRoot, uint volumeSerialNumber,
                ulong fileIndex, SafeFileHandle logical, List<SafeFileHandle> physical,
                List<DirectorySnapshot> physicalSnapshots)
            {
                LogicalRoot = logicalRoot;
                CanonicalRoot = canonicalRoot;
                VolumeSerialNumber = volumeSerialNumber;
                FileIndex = fileIndex;
                _logical = logical;
                _physical = physical;
                _physicalSnapshots = physicalSnapshots;
            }

            public string LogicalRoot { get; private set; }
            public string CanonicalRoot { get; private set; }
            public uint VolumeSerialNumber { get; private set; }
            public ulong FileIndex { get; private set; }

            public void Revalidate()
            {
                if (_logical == null || _physical == null || _physicalSnapshots == null || _physical.Count == 0 ||
                    _physical.Count != _physicalSnapshots.Count)
                    throw new InvalidOperationException("Canonical root lease is disposed.");
                DirectorySnapshot logical = Snapshot(_logical);
                ValidateDirectory(logical, CanonicalRoot, VolumeSerialNumber);
                if (logical.FileIndex != FileIndex)
                    throw new InvalidOperationException("Canonical root identity changed.");
                string previous = null;
                for (int index = 0; index < _physical.Count; index++)
                {
                    DirectorySnapshot current = Snapshot(_physical[index]);
                    DirectorySnapshot expected = _physicalSnapshots[index];
                    ValidateDirectory(current, expected.FinalPath, expected.VolumeSerialNumber);
                    if (current.FileIndex != expected.FileIndex || current.Attributes != expected.Attributes ||
                        current.ReparseTag != expected.ReparseTag ||
                        (previous != null && !String.Equals(Path.GetDirectoryName(current.FinalPath),
                            Path.TrimEndingDirectorySeparator(previous), StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException("Canonical private runtime ancestry changed.");
                    previous = current.FinalPath;
                }
                DirectorySnapshot physical = Snapshot(_physical[_physical.Count - 1]);
                if (physical.FileIndex != FileIndex || physical.VolumeSerialNumber != VolumeSerialNumber ||
                    !String.Equals(physical.FinalPath, logical.FinalPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Canonical root identity changed.");
            }

            public void Dispose()
            {
                List<Exception> failures = new List<Exception>();
                if (_physical != null)
                {
                    for (int index = _physical.Count - 1; index >= 0; index--)
                    {
                        try { _physical[index].Dispose(); }
                        catch (Exception exception) { failures.Add(exception); }
                    }
                    _physical = null;
                    _physicalSnapshots = null;
                }
                if (_logical != null)
                {
                    try { _logical.Dispose(); }
                    catch (Exception exception) { failures.Add(exception); }
                    _logical = null;
                }
                if (failures.Count != 0) throw new AggregateException("Canonical root cleanup failed.", failures);
            }
        }

        public static CanonicalRootLease HoldCanonicalRoot(string logicalRoot)
        {
            string logical = NormalizeDirectory(logicalRoot);
            SafeFileHandle logicalHandle = null;
            List<SafeFileHandle> physicalHandles = null;
            List<DirectorySnapshot> physicalSnapshots = null;
            try
            {
                logicalHandle = OpenDirectory(logical);
                DirectorySnapshot logicalSnapshot = Snapshot(logicalHandle);
                ValidateDirectory(logicalSnapshot, logicalSnapshot.FinalPath, null);
                string canonical = logicalSnapshot.FinalPath;
                if (!String.Equals(Path.GetFileName(logical), Path.GetFileName(canonical), StringComparison.Ordinal) ||
                    canonical.Length >= 260)
                    throw new InvalidOperationException("Canonical private runtime path shape differs.");
                List<string> chain = PhysicalChain(canonical);
                physicalHandles = new List<SafeFileHandle>(chain.Count);
                physicalSnapshots = new List<DirectorySnapshot>(chain.Count);
                string previous = null;
                for (int index = 0; index < chain.Count; index++)
                {
                    SafeFileHandle handle = null;
                    try
                    {
                        handle = OpenDirectory(chain[index]);
                        DirectorySnapshot snapshot = Snapshot(handle);
                        ValidateDirectory(snapshot, chain[index], logicalSnapshot.VolumeSerialNumber);
                        if (previous != null && !String.Equals(Path.GetDirectoryName(snapshot.FinalPath),
                                Path.TrimEndingDirectorySeparator(previous), StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("Canonical private runtime ancestry differs.");
                        physicalHandles.Add(handle);
                        handle = null;
                        physicalSnapshots.Add(snapshot);
                        previous = snapshot.FinalPath;
                    }
                    finally { if (handle != null) handle.Dispose(); }
                }
                DirectorySnapshot physicalRoot = Snapshot(physicalHandles[physicalHandles.Count - 1]);
                if (logicalSnapshot.VolumeSerialNumber != physicalRoot.VolumeSerialNumber ||
                    logicalSnapshot.FileIndex != physicalRoot.FileIndex ||
                    !String.Equals(logicalSnapshot.FinalPath, physicalRoot.FinalPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Logical and canonical private runtime objects differ.");
                CanonicalRootLease lease = new CanonicalRootLease(logical, canonical,
                    logicalSnapshot.VolumeSerialNumber, logicalSnapshot.FileIndex, logicalHandle, physicalHandles,
                    physicalSnapshots);
                logicalHandle = null;
                physicalHandles = null;
                physicalSnapshots = null;
                try { lease.Revalidate(); return lease; }
                catch (Exception original)
                {
                    try { lease.Dispose(); }
                    catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
                    throw;
                }
            }
            catch (Exception original)
            {
                List<Exception> failures = new List<Exception> { original };
                if (physicalHandles != null)
                {
                    for (int index = physicalHandles.Count - 1; index >= 0; index--)
                    {
                        try { physicalHandles[index].Dispose(); }
                        catch (Exception exception) { failures.Add(exception); }
                    }
                    if (logicalHandle != null)
                    {
                        try { logicalHandle.Dispose(); }
                        catch (Exception exception) { failures.Add(exception); }
                        logicalHandle = null;
                    }
                }
                if (logicalHandle != null)
                {
                    try { logicalHandle.Dispose(); }
                    catch (Exception exception) { failures.Add(exception); }
                }
                if (failures.Count != 1)
                    throw new AggregateException("Canonical root partial cleanup failed.", failures);
                throw;
            }
        }

        private static SafeFileHandle OpenDirectory(string path)
        {
            SafeFileHandle handle = OpenExistingDirectoryW(path, QualifyingDirectoryAccess, FileShareRead,
                IntPtr.Zero, OpenExisting, DirectoryOpenFlags, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error, "Canonical private runtime directory open failed.");
            }
            return handle;
        }

        private static DirectorySnapshot Snapshot(SafeFileHandle handle)
        {
            char[] buffer = new char[4096];
            uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0 || length >= buffer.Length)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Canonical private runtime final path failed.");
            if (!GetFileInformationByHandle(handle, out ByHandleFileInformation identity))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Canonical private runtime identity failed.");
            if (!GetFileInformationByHandleEx(handle, FileAttributeTagInfo, out FileAttributeTag tag,
                    (uint)Marshal.SizeOf<FileAttributeTag>()))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Canonical private runtime attributes failed.");
            string finalPath = new string(buffer, 0, (int)length);
            if (finalPath.StartsWith(@"\\?\", StringComparison.Ordinal)) finalPath = finalPath.Substring(4);
            return new DirectorySnapshot
            {
                FinalPath = NormalizeDirectory(finalPath),
                Attributes = tag.Attributes,
                ReparseTag = tag.ReparseTag,
                VolumeSerialNumber = identity.VolumeSerialNumber,
                FileIndex = ((ulong)identity.FileIndexHigh << 32) | identity.FileIndexLow
            };
        }

        private static void ValidateDirectory(DirectorySnapshot snapshot, string expectedPath, uint? expectedVolume)
        {
            if ((snapshot.Attributes & 0x10) == 0 || (snapshot.Attributes & 0x400) != 0 ||
                snapshot.ReparseTag != 0 || snapshot.VolumeSerialNumber == 0 || snapshot.FileIndex == 0 ||
                (expectedVolume.HasValue && snapshot.VolumeSerialNumber != expectedVolume.Value) ||
                !String.Equals(snapshot.FinalPath, NormalizeDirectory(expectedPath), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Canonical private runtime directory differs.");
        }

        private static List<string> PhysicalChain(string canonicalRoot)
        {
            string canonical = NormalizeDirectory(canonicalRoot);
            string root = Path.GetPathRoot(canonical);
            if (root == null || root.Length != 3 || canonical.IndexOf(':', 2) >= 0 || canonical.Length >= 260)
                throw new InvalidOperationException("Canonical private runtime path shape differs.");
            string[] components = canonical.Substring(root.Length).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            if (components.Length < 1 || components.Length > 64)
                throw new InvalidOperationException("Canonical private runtime component count differs.");
            List<string> result = new List<string>(components.Length + 1) { root };
            string current = root;
            foreach (string component in components)
            {
                if (component.Length < 1 || component.Length > 255 || component == "." || component == ".." ||
                    component.EndsWith(" ", StringComparison.Ordinal) || component.EndsWith(".", StringComparison.Ordinal))
                    throw new InvalidOperationException("Canonical private runtime component differs.");
                current = Path.Combine(current, component);
                result.Add(NormalizeDirectory(current));
            }
            return result;
        }

        private static string NormalizeDirectory(string path) =>
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

        private static IntPtr Convert(string sddl)
        {
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out IntPtr descriptor, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Security descriptor conversion failed.");
            return descriptor;
        }

        private static SecurityAttributes Attributes(IntPtr descriptor) => new SecurityAttributes
        {
            Length = Marshal.SizeOf<SecurityAttributes>(),
            SecurityDescriptor = descriptor,
            InheritHandle = 0
        };
    }
}
'@ | Out-Null
    if (-not ('Task12d.PrivateRuntimeIntegration.NativeMethods' -as [type])) {
        throw 'Task12d private runtime native API is unavailable.'
    }
}

function Get-PrivateRuntimeSecurityDescriptor([bool]$Directory) {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        $current = $identity.User
        if ($null -eq $current) { throw 'Task12d current user SID is unavailable.' }
        $system = [Security.Principal.SecurityIdentifier]::new([Security.Principal.WellKnownSidType]::LocalSystemSid, $null)
        $administrators = [Security.Principal.SecurityIdentifier]::new([Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, $null)
        $flags = if ($Directory) { 'OICI' } else { '' }
        [ordered]@{
            current=$current; system=$system; administrators=$administrators
            sddl=('O:'+$current.Value+'D:P(A;'+$flags+';FA;;;'+$current.Value+')(A;'+$flags+';FA;;;'+$system.Value+')(A;'+$flags+';FA;;;'+$administrators.Value+')')
        }
    } finally { $identity.Dispose() }
}

function Assert-NoReparseComponents([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    $root = [IO.Path]::GetPathRoot($full)
    if ($root -notmatch '^[A-Za-z]:\\$') { throw 'Task12d private runtime path is not drive-absolute.' }
    $current = $root
    foreach ($component in $full.Substring($root.Length).Split([char[]]@('\','/'), [StringSplitOptions]::RemoveEmptyEntries)) {
        $current = [IO.Path]::Combine($current, $component)
        if (-not [IO.Directory]::Exists($current)) { throw 'Task12d private runtime component is missing.' }
        if (([IO.File]::GetAttributes($current) -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw 'Task12d private runtime component is a reparse point.'
        }
    }
}

function Assert-PrivateRuntimeSecurity([string]$Path, [bool]$Directory) {
    if ($Directory) {
        if (-not [IO.Directory]::Exists($Path)) { throw 'Task12d private runtime directory is missing.' }
        $info = [IO.DirectoryInfo]::new($Path)
    } else {
        if (-not [IO.File]::Exists($Path)) { throw 'Task12d private runtime file is missing.' }
        $info = [IO.FileInfo]::new($Path)
    }
    $expected = Get-PrivateRuntimeSecurityDescriptor $Directory
    $sections = [Security.AccessControl.AccessControlSections]::Owner -bor [Security.AccessControl.AccessControlSections]::Access
    $security = [IO.FileSystemAclExtensions]::GetAccessControl($info, $sections)
    $owner = $security.GetOwner([Security.Principal.SecurityIdentifier])
    if (-not $owner.Equals($expected.current) -or -not $security.AreAccessRulesProtected -or -not $security.AreAccessRulesCanonical) {
        throw 'Task12d private runtime owner or DACL protection differs.'
    }
    $allowed = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    [void]$allowed.Add($expected.current.Value); [void]$allowed.Add($expected.system.Value); [void]$allowed.Add($expected.administrators.Value)
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $inheritance = if ($Directory) { [Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [Security.AccessControl.InheritanceFlags]::ObjectInherit } else { [Security.AccessControl.InheritanceFlags]::None }
    $rules = @($security.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]))
    if ($rules.Count -ne 3) { throw 'Task12d private runtime DACL rule count differs.' }
    foreach ($rule in $rules) {
        $sid = [Security.Principal.SecurityIdentifier]$rule.IdentityReference
        if ($rule.IsInherited -or -not $allowed.Contains($sid.Value) -or -not $seen.Add($sid.Value) -or
            $rule.AccessControlType -ne [Security.AccessControl.AccessControlType]::Allow -or
            $rule.FileSystemRights -ne [Security.AccessControl.FileSystemRights]::FullControl -or
            $rule.InheritanceFlags -ne $inheritance -or $rule.PropagationFlags -ne [Security.AccessControl.PropagationFlags]::None) {
            throw 'Task12d private runtime DACL rule differs.'
        }
    }
    if (-not $seen.SetEquals($allowed)) { throw 'Task12d private runtime DACL principals differ.' }
    $attributes = [IO.File]::GetAttributes($Path)
    if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or
        ($Directory -and ($attributes -band [IO.FileAttributes]::Directory) -eq 0) -or
        (-not $Directory -and ($attributes -band [IO.FileAttributes]::Directory) -ne 0)) {
        throw 'Task12d private runtime attributes differ.'
    }
}

function Read-PrivateRuntimeSetupRecord {
    if ([string]::IsNullOrWhiteSpace($PrivateRuntimeSetupRecord) -or $PrivateRuntimeSetupRecordSha256 -cnotmatch '^[0-9a-f]{64}$') {
        throw 'Compile requires the controller-pinned private runtime setup record and lowercase SHA256.'
    }
    $path = [IO.Path]::GetFullPath($PrivateRuntimeSetupRecord)
    Assert-Contained $path $PlanRoot
    if ([IO.Path]::GetFileName($path) -cne 'task-12d-private-runtime-setup-result.json') {
        throw 'Task12d private runtime setup record name differs.'
    }
    if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Sha256 $path) -cne $PrivateRuntimeSetupRecordSha256) {
        throw 'Task12d private runtime setup record identity differs.'
    }
    $evidence = [ordered]@{
        schema='whisperdesk-task12d-private-runtime-setup-evidence-v1'
        record=Get-FileIdentity $path 'task-12d-private-runtime-setup-result.json'
        setupScriptSha256=''
        approvedRoot=''
    }
    Assert-PrivateRuntimeSetupEvidence $evidence
}

function New-PrivateRuntimeSetupRecord {
    # Create only a new owned leaf. Never repair or change an existing ancestor's ACL.
    $local = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath(
        [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)))
    Assert-NoReparseComponents $local
    $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($local))
    if (-not $drive.IsReady -or $drive.DriveType -ne [IO.DriveType]::Fixed) {
        throw 'Private runtime setup requires a fixed local drive.'
    }
    $recordDirectory = Join-Path $PlanRoot ('private-runtime-'+[Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $recordDirectory -Force | Out-Null
    $recordPath = Join-Path $recordDirectory 'task-12d-private-runtime-setup-result.json'
    Assert-Contained $recordPath $PlanRoot
    $root = Join-Path $local ('WhisperDesk-NativeOverhaul-DevRuntime-'+[Guid]::NewGuid().ToString('N'))
    if (Test-Path -LiteralPath $root) { throw 'Private runtime setup root already exists.' }
    Initialize-PrivateRuntimeNativeApi
    $security = Get-PrivateRuntimeSecurityDescriptor $true
    [Task12d.PrivateRuntimeIntegration.NativeMethods]::CreateDirectoryWithSecurity($root, $security.sddl)
    Write-Host "TASK12D_SETUP_CREATED root=$root"
    Assert-NoReparseComponents $root
    Assert-PrivateRuntimeSecurity $root $true
    $lease = Open-CanonicalPrivateRuntimeRoot $root
    try {
        $lease.Revalidate()
        if ([IO.File]::GetAttributes($root) -ne [IO.FileAttributes]::Directory -or
            @(Get-ChildItem -LiteralPath $root -Force).Count -ne 0) {
            throw 'New private runtime root is not an empty ordinary directory.'
        }
        $record = [ordered]@{
            schema='whisperdesk-task12d-private-runtime-setup-v1'; result='PASS'; created=$true
            createdPath=$root; createdUtc=[DateTimeOffset]::UtcNow.ToString('O')
            scriptSha256=Get-Sha256 $PSCommandPath
            localAppDataValidated=$true; parentReparseFree=$true; directChild=$true
            ownerMatches=$true; daclProtected=$true; accessRulesCanonical=$true
            explicitRuleCount=3; inheritedRuleCount=0; allowedPrincipalCount=3
            exactAllowedRules=$true; directoryAttributeOnly=$true; reparsePoint=$false; empty=$true
            attributes=[int][IO.File]::GetAttributes($root)
            canonicalRoot=$lease.CanonicalRoot; heldRootIdentity=Get-HeldRootIdentity $lease
        }
        $lease.Revalidate()
        # Build/run evidence belongs under ArtifactRoot; the historical setup
        # contract explicitly requires this independently pinned record under PlanRoot.
        $record | ConvertTo-Json -Depth 24 | Set-Content -LiteralPath $recordPath -Encoding utf8NoBOM
        [ordered]@{ path=$recordPath; sha256=Get-Sha256 $recordPath; root=$root }
    } finally { [void]$lease.Dispose() }
}

function Assert-PrivateRuntimeSetupEvidence($Evidence) {
    if ($null -eq $Evidence -or $Evidence.schema -cne 'whisperdesk-task12d-private-runtime-setup-evidence-v1') {
        throw 'Task12d private runtime setup evidence schema differs.'
    }
    Assert-Contained $Evidence.record.path $PlanRoot
    if ([IO.Path]::GetFileName([string]$Evidence.record.path) -cne 'task-12d-private-runtime-setup-result.json') {
        throw 'Task12d private runtime setup record name differs.'
    }
    Assert-FileIdentity $Evidence.record 'private runtime setup record'
    $record = Get-Content -Raw -LiteralPath $Evidence.record.path | ConvertFrom-Json
    if ($record.schema -cne 'whisperdesk-task12d-private-runtime-setup-v1' -or $record.result -cne 'PASS' -or
        $record.created -ne $true -or [string]$record.scriptSha256 -cnotmatch '^[0-9a-f]{64}$' -or
        $record.localAppDataValidated -ne $true -or $record.parentReparseFree -ne $true -or $record.directChild -ne $true -or
        $record.ownerMatches -ne $true -or $record.daclProtected -ne $true -or $record.accessRulesCanonical -ne $true -or
        $record.explicitRuleCount -ne 3 -or $record.inheritedRuleCount -ne 0 -or $record.allowedPrincipalCount -ne 3 -or
        $record.exactAllowedRules -ne $true -or $record.directoryAttributeOnly -ne $true -or
        $record.reparsePoint -ne $false -or $record.empty -ne $true) {
        throw 'Task12d private runtime setup record schema/result differs.'
    }
    $local = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)))
    $root = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([string]$record.createdPath))
    $name = [IO.Path]::GetFileName($root)
    if ($name -cnotmatch '^WhisperDesk-NativeOverhaul-DevRuntime-[0-9a-f]{32}$' -or
        -not [string]::Equals([IO.Path]::GetDirectoryName($root), $local, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Task12d private runtime setup root differs.'
    }
    $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($root))
    if (-not $drive.IsReady -or $drive.DriveType -ne [IO.DriveType]::Fixed) { throw 'Task12d private runtime drive differs.' }
    if (-not [string]::IsNullOrWhiteSpace([string]$Evidence.setupScriptSha256) -and
        [string]$Evidence.setupScriptSha256 -cne [string]$record.scriptSha256) {
        throw 'Task12d private runtime setup script identity differs.'
    }
    if (-not [string]::IsNullOrWhiteSpace([string]$Evidence.approvedRoot) -and
        -not [string]::Equals([IO.Path]::GetFullPath([string]$Evidence.approvedRoot), $root, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Task12d private runtime approved root differs.'
    }
    Assert-NoReparseComponents $root
    Assert-PrivateRuntimeSecurity $root $true
    $Evidence.setupScriptSha256=[string]$record.scriptSha256
    $Evidence.approvedRoot=$root
    $Evidence
}

function Open-CanonicalPrivateRuntimeRoot([string]$LogicalRoot) {
    Initialize-PrivateRuntimeNativeApi
    $lease = [Task12d.PrivateRuntimeIntegration.NativeMethods]::HoldCanonicalRoot([IO.Path]::GetFullPath($LogicalRoot))
    $validationFailure = $null
    try {
        Assert-ExactPath $lease.LogicalRoot $LogicalRoot 'logical private runtime root'
        Assert-NoReparseComponents $lease.CanonicalRoot
        Assert-PrivateRuntimeSecurity $lease.CanonicalRoot $true
        $lease.Revalidate()
        $result = $lease
        $lease = $null
        $result
    } catch { $validationFailure = $_.Exception; throw }
    finally {
        if ($null -ne $lease) {
            try { [void]$lease.Dispose() }
            catch {
                if ($null -ne $validationFailure) {
                    throw [AggregateException]::new('Canonical root validation and cleanup failed.',
                        [Exception[]]@($validationFailure,$_.Exception))
                }
                throw
            }
        }
    }
}

function Get-HeldRootIdentity($Lease) {
    [ordered]@{ volumeSerialNumber=[uint32]$Lease.VolumeSerialNumber; fileIndex=[uint64]$Lease.FileIndex }
}

function New-PrivateRuntimeLayout($Setup, $RootLease) {
    $RootLease.Revalidate()
    $canonicalRoot = [IO.Path]::GetFullPath([string]$RootLease.CanonicalRoot)
    Assert-ExactPath $RootLease.LogicalRoot $Setup.approvedRoot 'logical setup root'
    Assert-PrivateRuntimeSecurity $canonicalRoot $true
    $directorySecurity = Get-PrivateRuntimeSecurityDescriptor $true
    $fileSecurity = Get-PrivateRuntimeSecurityDescriptor $false
    $buildDirectory = Join-Path $canonicalRoot ('build-'+[Guid]::NewGuid().ToString('N'))
    $productionDirectory = Join-Path $buildDirectory 'production'
    $syntheticDirectory = Join-Path $buildDirectory 'synthetic'
    foreach ($directory in @($buildDirectory,$productionDirectory,$syntheticDirectory)) {
        if (Test-Path -LiteralPath $directory) { throw 'Task12d generated private runtime directory already exists.' }
        [Task12d.PrivateRuntimeIntegration.NativeMethods]::CreateDirectoryWithSecurity($directory, $directorySecurity.sddl)
        Assert-PrivateRuntimeSecurity $directory $true
    }
    $productionExecutable = Join-Path $productionDirectory 'WhisperDesk.Edit.exe'
    $syntheticExecutable = Join-Path $syntheticDirectory 'WhisperDesk.Edit.SyntheticHelper.exe'
    [Task12d.PrivateRuntimeIntegration.NativeMethods]::CopyToNewProtectedFile((Join-Path $BuildRoot 'WhisperDesk.Edit.exe'), $productionExecutable, $fileSecurity.sddl)
    Assert-PrivateRuntimeSecurity $productionExecutable $false
    [Task12d.PrivateRuntimeIntegration.NativeMethods]::CopyToNewProtectedFile((Join-Path $BuildRoot 'WhisperDesk.Edit.SyntheticHelper.exe'), $syntheticExecutable, $fileSecurity.sddl)
    Assert-PrivateRuntimeSecurity $syntheticExecutable $false
    foreach ($acceptedPath in @($productionDirectory,$productionExecutable,$syntheticDirectory,$syntheticExecutable)) {
        if ([IO.Path]::GetFullPath($acceptedPath).Length -ge 260) { throw 'Task12d accepted runtime path exceeds the bounded launch path.' }
    }
    if (@(Get-ChildItem -Force -LiteralPath $buildDirectory).Count -ne 2 -or
        @(Get-ChildItem -Force -LiteralPath $productionDirectory).Count -ne 1 -or
        @(Get-ChildItem -Force -LiteralPath $syntheticDirectory).Count -ne 1) {
        throw 'Task12d private runtime layout is not finite and single-binary.'
    }
    $RootLease.Revalidate()
    [ordered]@{
        logicalSetupRoot=[IO.Path]::GetFullPath($Setup.approvedRoot)
        canonicalRuntimeRoot=$canonicalRoot; heldRootIdentity=Get-HeldRootIdentity $RootLease
        buildDirectory=[IO.Path]::GetFullPath($buildDirectory)
        productionDirectory=[IO.Path]::GetFullPath($productionDirectory); productionExecutable=[IO.Path]::GetFullPath($productionExecutable)
        syntheticDirectory=[IO.Path]::GetFullPath($syntheticDirectory); syntheticExecutable=[IO.Path]::GetFullPath($syntheticExecutable)
    }
}

function Assert-PrivateRuntimeLayout($Setup, $Layout, $RootLease) {
    $RootLease.Revalidate()
    Assert-ExactPath $Layout.logicalSetupRoot $Setup.approvedRoot 'logical setup root'
    Assert-ExactPath $Layout.canonicalRuntimeRoot $RootLease.CanonicalRoot 'canonical runtime root'
    if ($null -eq $Layout.heldRootIdentity -or
        [uint64]$Layout.heldRootIdentity.volumeSerialNumber -ne [uint64]$RootLease.VolumeSerialNumber -or
        [uint64]$Layout.heldRootIdentity.fileIndex -ne [uint64]$RootLease.FileIndex -or
        [uint64]$Layout.heldRootIdentity.volumeSerialNumber -eq 0 -or [uint64]$Layout.heldRootIdentity.fileIndex -eq 0) {
        throw 'Task12d canonical runtime root identity differs.'
    }
    Assert-Contained $Layout.buildDirectory $RootLease.CanonicalRoot
    if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($Layout.buildDirectory)) -cne [IO.Path]::GetFullPath($RootLease.CanonicalRoot) -or
        [IO.Path]::GetFileName($Layout.buildDirectory) -cnotmatch '^build-[0-9a-f]{32}$') {
        throw 'Task12d private runtime build directory identity differs.'
    }
    Assert-ExactPath $Layout.productionDirectory (Join-Path $Layout.buildDirectory 'production') 'production runtime directory'
    Assert-ExactPath $Layout.syntheticDirectory (Join-Path $Layout.buildDirectory 'synthetic') 'synthetic runtime directory'
    Assert-ExactPath $Layout.productionExecutable (Join-Path $Layout.productionDirectory 'WhisperDesk.Edit.exe') 'production runtime executable'
    Assert-ExactPath $Layout.syntheticExecutable (Join-Path $Layout.syntheticDirectory 'WhisperDesk.Edit.SyntheticHelper.exe') 'synthetic runtime executable'
    foreach ($acceptedPath in @($Layout.productionDirectory,$Layout.productionExecutable,$Layout.syntheticDirectory,$Layout.syntheticExecutable)) {
        if ([IO.Path]::GetFullPath([string]$acceptedPath).Length -ge 260) { throw 'Task12d accepted runtime path exceeds the bounded launch path.' }
    }
    Assert-NoReparseComponents $Layout.buildDirectory
    foreach ($directory in @($RootLease.CanonicalRoot,$Layout.buildDirectory,$Layout.productionDirectory,$Layout.syntheticDirectory)) { Assert-PrivateRuntimeSecurity $directory $true }
    foreach ($file in @($Layout.productionExecutable,$Layout.syntheticExecutable)) { Assert-PrivateRuntimeSecurity $file $false }
    if (@(Get-ChildItem -Force -LiteralPath $Layout.buildDirectory).Count -ne 2 -or
        @(Get-ChildItem -Force -LiteralPath $Layout.productionDirectory).Count -ne 1 -or
        @(Get-ChildItem -Force -LiteralPath $Layout.syntheticDirectory).Count -ne 1) {
        throw 'Task12d accepted private runtime layout differs.'
    }
    $RootLease.Revalidate()
}

function Import-X64MsvcEnvironment {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) { throw 'vswhere.exe is unavailable.' }
    $installation = (& $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath | Select-Object -First 1)
    if ([string]::IsNullOrWhiteSpace($installation)) { throw 'An x64 MSVC installation is unavailable.' }
    $dev = Join-Path $installation 'Common7\Tools\VsDevCmd.bat'
    $lines = & $env:ComSpec /d /s /c "`"$dev`" -no_logo -arch=x64 -host_arch=x64 >nul && set"
    if ($LASTEXITCODE -ne 0) { throw 'The x64 MSVC environment could not be initialized.' }
    foreach ($line in $lines) {
        $separator = $line.IndexOf('=')
        if ($separator -gt 0) { [Environment]::SetEnvironmentVariable($line.Substring(0, $separator), $line.Substring($separator + 1), 'Process') }
    }
    [ordered]@{ installation = $installation; developerCommand = $dev }
}

function New-RunDirectory([string]$Phase) {
    New-Item -ItemType Directory -Force -Path $ArtifactRoot | Out-Null
    $runs = Join-Path $ArtifactRoot 'runs'
    New-Item -ItemType Directory -Force -Path $runs | Out-Null
    $name = '{0}-{1}-{2}' -f ([DateTimeOffset]::UtcNow.ToString('yyyyMMddTHHmmssfffffffZ')), $Phase.ToLowerInvariant(), ([Guid]::NewGuid().ToString('N'))
    $path = Join-Path $runs $name
    Assert-Contained $path $runs
    New-Item -ItemType Directory -Path $path | Out-Null
    [IO.Path]::GetFullPath($path)
}

function Write-JsonEvidence([string]$Path, $Value) {
    Assert-Contained $Path $ArtifactRoot
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Path) | Out-Null
    $Value | ConvertTo-Json -Depth 24 | Set-Content -LiteralPath $Path -Encoding utf8NoBOM
}

function Watch-BoundedProcess {
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$Observation,
        [Parameter(Mandatory)][int]$TimeoutSeconds,
        [Parameter(Mandatory)][string]$Phase,
        [Parameter(Mandatory)][string]$Label,
        [Parameter(Mandatory)][string]$FilePath,
        [Parameter(Mandatory)][AllowEmptyCollection()][string[]]$Arguments,
        [Parameter(Mandatory)][string]$StartedUtc,
        [scriptblock]$ClockMilliseconds,
        [scriptblock]$WaitSlice
    )
    $watch = $null
    if ($null -eq $ClockMilliseconds) {
        $watch = [Diagnostics.Stopwatch]::StartNew()
        $ClockMilliseconds = { $watch.ElapsedMilliseconds }.GetNewClosure()
    }
    if ($null -eq $WaitSlice) {
        $WaitSlice = { param($milliseconds) & $Observation['Wait'] $milliseconds }.GetNewClosure()
    }
    $deadlineMilliseconds = [long]$TimeoutSeconds * 1000L
    $nextProgress = 45000L
    $parentExited = [bool](& $Observation['HasExited'])
    $stdoutStatus = [string](& $Observation['StdoutStatus'])
    $stderrStatus = [string](& $Observation['StderrStatus'])
    while (-not ($parentExited -and $stdoutStatus -cne 'pending' -and $stderrStatus -cne 'pending') -and
        [long](& $ClockMilliseconds) -lt $deadlineMilliseconds) {
        $elapsed = [long](& $ClockMilliseconds)
        if ($elapsed -ge $nextProgress) {
            Write-Host "TASK12D_${Label}_PROGRESS pid=$($Observation['Pid']) elapsedSeconds=$([int]($elapsed / 1000))"
            $nextProgress += 45000L
        }
        $slice = [int][Math]::Max(1L, [Math]::Min(250L, $deadlineMilliseconds - $elapsed))
        [void](& $WaitSlice $slice)
        $parentExited = [bool](& $Observation['HasExited'])
        $stdoutStatus = [string](& $Observation['StdoutStatus'])
        $stderrStatus = [string](& $Observation['StderrStatus'])
    }
    $deadlineExpired = -not ($parentExited -and $stdoutStatus -cne 'pending' -and $stderrStatus -cne 'pending')
    $killAttempted = $false
    $killCallReturned = $false
    $killFailure = $null
    if ($deadlineExpired -and -not $parentExited) {
        $killAttempted = $true
        try {
            [void](& $Observation['KillTree'])
            $killCallReturned = $true
        } catch {
            $killFailure = $_.Exception.ToString()
        }
    }
    if ($deadlineExpired) {
        $settlementDeadline = [long](& $ClockMilliseconds) + 5000L
        do {
            $parentExited = [bool](& $Observation['HasExited'])
            $stdoutStatus = [string](& $Observation['StdoutStatus'])
            $stderrStatus = [string](& $Observation['StderrStatus'])
            if ($parentExited -and $stdoutStatus -cne 'pending' -and $stderrStatus -cne 'pending') { break }
            $remaining = $settlementDeadline - [long](& $ClockMilliseconds)
            if ($remaining -le 0) { break }
            [void](& $WaitSlice ([int][Math]::Min(100L, $remaining)))
        } while ([long](& $ClockMilliseconds) -lt $settlementDeadline)
    }
    $parentExited = [bool](& $Observation['HasExited'])
    $stdoutStatus = [string](& $Observation['StdoutStatus'])
    $stderrStatus = [string](& $Observation['StderrStatus'])
    $stdoutText = if ($stdoutStatus -ceq 'settled') { [string](& $Observation['ReadStdout']) } else { '' }
    $stderrText = if ($stderrStatus -ceq 'settled') { [string](& $Observation['ReadStderr']) } else { '' }
    $stdoutFailure = if ($stdoutStatus -ceq 'faulted') { [string](& $Observation['StdoutFailure']) } else { $null }
    $stderrFailure = if ($stderrStatus -ceq 'faulted') { [string](& $Observation['StderrFailure']) } else { $null }
    $exitCode = if ($parentExited) { & $Observation['ExitCode'] } else { $null }
    $elapsedMilliseconds = [long](& $ClockMilliseconds)
    [ordered]@{
        schema='whisperdesk-local-edit-child-run-v1'; phase=$Phase; label=$Label
        command=[IO.Path]::GetFullPath($FilePath); arguments=@($Arguments); pid=$Observation['Pid']; started=$true
        startedUtc=$StartedUtc; completedUtc=[DateTimeOffset]::UtcNow.ToString('O')
        elapsedSeconds=[Math]::Round($elapsedMilliseconds / 1000.0, 3); timeoutSeconds=$TimeoutSeconds
        parentExited=$parentExited; exitCode=$exitCode; deadlineExpired=$deadlineExpired
        killAttempted=$killAttempted; killCallReturned=$killCallReturned; killFailure=$killFailure
        afterKillExitObserved=($killAttempted -and $parentExited)
        stdoutDrainStatus=$stdoutStatus; stderrDrainStatus=$stderrStatus
        outputSettled=($stdoutStatus -ceq 'settled' -and $stderrStatus -ceq 'settled')
        cleanupUncertain=($deadlineExpired -or -not $parentExited -or $stdoutStatus -cne 'settled' -or $stderrStatus -cne 'settled')
        stdout=$stdoutText; stderr=$stderrText; stdoutDrainFailure=$stdoutFailure; stderrDrainFailure=$stderrFailure
    }
}

function Invoke-BoundedProcess([string]$FilePath, [AllowEmptyCollection()][string[]]$Arguments, [int]$TimeoutSeconds, [string]$Phase,
    [string]$Label, [hashtable]$EnvironmentOverride) {
    $startedUtc = [DateTimeOffset]::UtcNow.ToString('O')
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $FilePath
    $info.WorkingDirectory = $WorktreeRoot
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    if ($null -ne $EnvironmentOverride) {
        $info.Environment.Clear()
        foreach ($name in $EnvironmentOverride.Keys) { $info.Environment[$name] = [string]$EnvironmentOverride[$name] }
    }
    foreach ($argument in $Arguments) { [void]$info.ArgumentList.Add($argument) }
    $process = $null
    $stdout = $null
    $stderr = $null
    $stopState = [ordered]@{ attempted=$false; callReturned=$false; failure=$null }
    try {
        $process = [Diagnostics.Process]::Start($info)
        if ($null -eq $process) { throw "Task12d $Label process could not start." }
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $observation = [ordered]@{
            Pid=$process.Id
            HasExited={ $process.HasExited }.GetNewClosure()
            Wait={ param($milliseconds) if (-not $process.HasExited) { [void]$process.WaitForExit($milliseconds) } else { [Threading.Thread]::Sleep($milliseconds) } }.GetNewClosure()
            KillTree={
                if ($stopState.attempted) { throw 'Task12d exact process tree stop was already attempted.' }
                $stopState.attempted = $true
                $process.Kill($true)
                $stopState.callReturned = $true
            }.GetNewClosure()
            ExitCode={ if ($process.HasExited) { $process.ExitCode } else { $null } }.GetNewClosure()
            StdoutStatus={ if ($stdout.IsCompletedSuccessfully) { 'settled' } elseif ($stdout.IsFaulted) { 'faulted' } elseif ($stdout.IsCanceled) { 'canceled' } else { 'pending' } }.GetNewClosure()
            StderrStatus={ if ($stderr.IsCompletedSuccessfully) { 'settled' } elseif ($stderr.IsFaulted) { 'faulted' } elseif ($stderr.IsCanceled) { 'canceled' } else { 'pending' } }.GetNewClosure()
            ReadStdout={ $stdout.Result }.GetNewClosure()
            ReadStderr={ $stderr.Result }.GetNewClosure()
            StdoutFailure={ [string]$stdout.Exception }.GetNewClosure()
            StderrFailure={ [string]$stderr.Exception }.GetNewClosure()
        }
        Watch-BoundedProcess -Observation $observation -TimeoutSeconds $TimeoutSeconds -Phase $Phase -Label $Label -FilePath $FilePath -Arguments $Arguments -StartedUtc $startedUtc
    } catch {
        $invocationFailure = $_.Exception.ToString()
        $cleanupObservationFailures = @()
        $parentExited = $false
        if ($null -ne $process) {
            try { $parentExited = $process.HasExited } catch { $cleanupObservationFailures += $_.Exception.ToString() }
            if (-not $parentExited -and -not $stopState.attempted) {
                $stopState.attempted = $true
                try { $process.Kill($true); $stopState.callReturned = $true } catch { $stopState.failure = $_.Exception.ToString() }
            }
            $cleanupWatch = [Diagnostics.Stopwatch]::StartNew()
            while ($cleanupWatch.ElapsedMilliseconds -lt 5000) {
                try { $parentExited = $process.HasExited } catch { $cleanupObservationFailures += $_.Exception.ToString(); break }
                $drainsTerminal = ($null -eq $stdout -or $stdout.IsCompleted) -and ($null -eq $stderr -or $stderr.IsCompleted)
                if ($parentExited -and $drainsTerminal) { break }
                try {
                    if (-not $parentExited) { [void]$process.WaitForExit(100) } else { [Threading.Thread]::Sleep(100) }
                } catch {
                    $cleanupObservationFailures += $_.Exception.ToString()
                    break
                }
            }
            try { $parentExited = $process.HasExited } catch { $cleanupObservationFailures += $_.Exception.ToString(); $parentExited = $false }
        }
        $stdoutStatus = if ($null -eq $stdout) { 'unavailable' } elseif ($stdout.IsCompletedSuccessfully) { 'settled' } elseif ($stdout.IsFaulted) { 'faulted' } elseif ($stdout.IsCanceled) { 'canceled' } else { 'pending' }
        $stderrStatus = if ($null -eq $stderr) { 'unavailable' } elseif ($stderr.IsCompletedSuccessfully) { 'settled' } elseif ($stderr.IsFaulted) { 'faulted' } elseif ($stderr.IsCanceled) { 'canceled' } else { 'pending' }
        $observedExitCode = $null
        if ($parentExited) { try { $observedExitCode = $process.ExitCode } catch { $cleanupObservationFailures += $_.Exception.ToString() } }
        [ordered]@{
            schema='whisperdesk-local-edit-child-run-v1'; phase=$Phase; label=$Label
            command=[IO.Path]::GetFullPath($FilePath); arguments=@($Arguments)
            pid=if ($null -ne $process) { $process.Id } else { $null }; started=($null -ne $process)
            startedUtc=$startedUtc; completedUtc=[DateTimeOffset]::UtcNow.ToString('O'); elapsedSeconds=0
            timeoutSeconds=$TimeoutSeconds; parentExited=$parentExited; exitCode=$observedExitCode; deadlineExpired=$false
            killAttempted=$stopState.attempted; killCallReturned=$stopState.callReturned; killFailure=$stopState.failure; afterKillExitObserved=($stopState.attempted -and $parentExited)
            stdoutDrainStatus=$stdoutStatus; stderrDrainStatus=$stderrStatus
            outputSettled=($stdoutStatus -ceq 'settled' -and $stderrStatus -ceq 'settled'); cleanupUncertain=($null -ne $process)
            stdout=if ($stdoutStatus -ceq 'settled') { $stdout.Result } else { '' }; stderr=if ($stderrStatus -ceq 'settled') { $stderr.Result } else { '' }
            stdoutDrainFailure=if ($stdoutStatus -ceq 'faulted') { [string]$stdout.Exception } else { $null }
            stderrDrainFailure=if ($stderrStatus -ceq 'faulted') { [string]$stderr.Exception } else { $null }
            invocationFailure=$invocationFailure; cleanupObservationFailures=$cleanupObservationFailures
        }
    } finally {
        if ($null -ne $process) { try { $process.Dispose() } catch { } }
    }
}

function Invoke-RecordedProcess {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [Parameter(Mandatory)][AllowEmptyCollection()][string[]]$Arguments,
        [Parameter(Mandatory)][int]$TimeoutSeconds,
        [Parameter(Mandatory)][string]$Phase,
        [Parameter(Mandatory)][string]$Label,
        [hashtable]$EnvironmentOverride,
        [scriptblock]$Invoker
    )
    if ($null -eq $Invoker) {
        $Invoker = { param($path,$childArguments,$seconds,$phase,$label,$environment) Invoke-BoundedProcess $path $childArguments $seconds $phase $label $environment }
    }
    $record = & $Invoker $FilePath $Arguments $TimeoutSeconds $Phase $Label $EnvironmentOverride
    $script:RunSequence++
    $safeLabel = ($Label.ToLowerInvariant() -replace '[^a-z0-9_-]', '-')
    $evidencePath = Join-Path $script:CurrentRunDirectory ('{0:D4}-{1}.json' -f $script:RunSequence, $safeLabel)
    $record['evidenceFile'] = [IO.Path]::GetFullPath($evidencePath)
    Write-JsonEvidence $evidencePath $record
    $record
}

function Assert-ProcessSucceeded($Record, [string]$Label) {
    if ($null -eq $Record -or -not $Record.started -or -not $Record.parentExited -or
        $Record.exitCode -ne 0 -or $Record.deadlineExpired -or $Record.killAttempted -or
        -not $Record.outputSettled -or $Record.cleanupUncertain) {
        throw "Task12d $Label did not exit successfully with settled output. Evidence: $($Record.evidenceFile)"
    }
}

function Get-LogicalLines([string]$Path) {
    $lines = @([regex]::Split((Get-Content -Raw -LiteralPath $Path), '\r?\n'))
    if ($lines.Count -eq 1 -and $lines[0] -eq '') { return @() }
    if ($lines.Count -gt 1 -and $lines[-1] -eq '') { return @($lines[0..($lines.Count - 2)]) }
    $lines
}

function Get-ManifestDigest($Entries) {
    $canonical = ''
    foreach ($entry in $Entries) { $canonical += "$($entry.path)|$($entry.bytes)|$($entry.sha256)`n" }
    Get-TextSha256 $canonical
}

function Get-SourceInputEvidence([string]$ManifestPath) {
    $lines = @(Get-LogicalLines $ManifestPath)
    $digestMatch = if ($lines.Count -gt 0) { [regex]::Match($lines[-1], '^source_input_sha256=([0-9a-f]{64})$') } else { $null }
    if ($lines.Count -lt 3 -or $lines[0] -cne 'schema=whisperdesk-local-edit-source-input-v1' -or
        $null -eq $digestMatch -or -not $digestMatch.Success) {
        throw 'Task12d generated source-input manifest schema is invalid.'
    }
    $entries = @()
    $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($line in $lines[1..($lines.Count - 2)]) {
        $match = [regex]::Match($line, '^(?<path>[^|]+)\|(?<bytes>[0-9]+)\|(?<sha>[0-9a-f]{64})$')
        if (-not $match.Success) { throw 'Task12d generated source-input entry is invalid.' }
        $relative = $match.Groups['path'].Value
        if ([IO.Path]::IsPathRooted($relative) -or $relative.Contains('\') -or
            $relative -match '(^|/)\.\.(/|$)' -or -not $names.Add($relative)) {
            throw 'Task12d generated source-input path is not normalized and unique.'
        }
        $entries += [ordered]@{ path=$relative; bytes=[long]$match.Groups['bytes'].Value; sha256=$match.Groups['sha'].Value }
    }
    $digest = $digestMatch.Groups[1].Value
    if ((Get-ManifestDigest $entries) -cne $digest) { throw 'Task12d source-input digest relationship differs.' }
    [ordered]@{
        schema='whisperdesk-local-edit-source-input-v1'
        artifact=Get-FileIdentity $ManifestPath 'local-edit-source-input.manifest'
        digestSha256=$digest
        entries=$entries
    }
}

function Assert-SourceInputEvidence($Expected) {
    if ($null -eq $Expected -or $Expected.schema -cne 'whisperdesk-local-edit-source-input-v1') {
        throw 'Task12d accepted source-input evidence schema differs.'
    }
    Assert-ExactPath $Expected.artifact.path (Join-Path $BuildRoot 'local-edit-source-input.manifest') 'source-input artifact'
    Assert-FileIdentity $Expected.artifact 'source-input artifact'
    $current = Get-SourceInputEvidence $Expected.artifact.path
    if ($current.digestSha256 -cne $Expected.digestSha256 -or $current.entries.Count -ne $Expected.entries.Count) {
        throw 'Task12d accepted source-input manifest differs.'
    }
    for ($index = 0; $index -lt $current.entries.Count; $index++) {
        $actual = $current.entries[$index]
        $recorded = $Expected.entries[$index]
        if ($actual.path -cne $recorded.path -or $actual.bytes -ne [long]$recorded.bytes -or $actual.sha256 -cne $recorded.sha256) {
            throw 'Task12d accepted source-input entry differs.'
        }
        $sourcePath = Join-Path $WorktreeRoot ($actual.path.Replace('/', '\'))
        if (-not (Test-Path -LiteralPath $sourcePath -PathType Leaf) -or
            (Get-Item -LiteralPath $sourcePath).Length -ne $actual.bytes -or (Get-Sha256 $sourcePath) -cne $actual.sha256) {
            throw "Task12d current source input differs: $($actual.path)"
        }
    }
}

function Get-BuildIdentityEvidence([string]$IdentityPath) {
    $lines = @(Get-LogicalLines $IdentityPath)
    $names = @('source_input_sha256','commit','fixture','compiler','flags','build_identity')
    if ($lines.Count -ne $names.Count) { throw 'Task12d build-input field count differs.' }
    $values = [ordered]@{}
    for ($index = 0; $index -lt $names.Count; $index++) {
        $match = [regex]::Match($lines[$index], '^([^=]+)=(.*)$')
        if (-not $match.Success -or $match.Groups[1].Value -cne $names[$index]) { throw 'Task12d build-input field order differs.' }
        $values[$names[$index]] = $match.Groups[2].Value
    }
    if ($values.source_input_sha256 -cnotmatch '^[0-9a-f]{64}$' -or $values.commit -cne $ExpectedCommit -or
        $values.fixture -cne $ExpectedFixtureSha -or [string]::IsNullOrWhiteSpace($values.compiler) -or
        $values.flags -cne $ExpectedFlags -or $values.build_identity -cnotmatch '^[0-9a-f]{64}$') {
        throw 'Task12d build-input values differ.'
    }
    $canonical = (($lines[0..4] -join "`n") + "`n")
    if ((Get-TextSha256 $canonical) -cne $values.build_identity) {
        throw 'Task12d build identity does not hash the exact LF-normalized canonical input.'
    }
    [ordered]@{
        artifact=Get-FileIdentity $IdentityPath 'local-edit-build-input.txt'
        canonicalInputSha256=$values.build_identity
        sourceInputSha256=$values.source_input_sha256
        compiler=$values.compiler
        values=$values
    }
}

function Get-ManagedOutputEvidence {
    if (-not (Test-Path -LiteralPath $ManagedOutputRoot -PathType Container)) { throw 'Task12d fixed managed Release output is missing.' }
    $entries = @()
    foreach ($relative in @($ManagedRequiredFiles | Sort-Object -CaseSensitive)) {
        $identity = Get-FileIdentity (Join-Path $ManagedOutputRoot ($relative.Replace('/', '\'))) $relative
        $entries += [ordered]@{ path=$relative; bytes=$identity.bytes; sha256=$identity.sha256 }
    }
    $deps = Get-Content -Raw -LiteralPath (Join-Path $ManagedOutputRoot 'WhisperDesk.Core.Tests.deps.json')
    foreach ($nativeAsset in @('runtimes/win-x64/native/e_sqlite3.dll','runtimes/win-x64/native/libsodium.dll')) {
        if ($deps -notmatch [regex]::Escape($nativeAsset)) { throw "Task12d deps.json does not reference $nativeAsset." }
    }
    [ordered]@{
        schema='whisperdesk-local-edit-managed-output-v1'; root=[IO.Path]::GetFullPath($ManagedOutputRoot)
        scope='required-present-no-build-files'; presentFilesAreRuntimeLoadProof=$false
        digestSha256=Get-ManifestDigest $entries; entries=$entries
    }
}

function Assert-ManagedOutputEvidence($Expected) {
    if ($null -eq $Expected -or $Expected.schema -cne 'whisperdesk-local-edit-managed-output-v1' -or
        $Expected.scope -cne 'required-present-no-build-files' -or $Expected.presentFilesAreRuntimeLoadProof -ne $false) {
        throw 'Task12d managed output evidence schema/scope differs.'
    }
    Assert-ExactPath $Expected.root $ManagedOutputRoot 'managed output root'
    $current = Get-ManagedOutputEvidence
    if ($current.digestSha256 -cne $Expected.digestSha256 -or $current.entries.Count -ne $Expected.entries.Count) {
        throw 'Task12d managed output manifest differs.'
    }
    for ($index = 0; $index -lt $current.entries.Count; $index++) {
        if ($current.entries[$index].path -cne $Expected.entries[$index].path -or
            $current.entries[$index].bytes -ne [long]$Expected.entries[$index].bytes -or
            $current.entries[$index].sha256 -cne $Expected.entries[$index].sha256) {
            throw 'Task12d managed output entry differs.'
        }
    }
}

function Assert-SourceIdentity {
    if (-not (Test-Path -LiteralPath $SourceRoot -PathType Container)) { throw 'Pinned llama source is missing.' }
    $commit = (& git.exe -C $SourceRoot rev-parse HEAD 2>&1 | Out-String).Trim()
    $status = (& git.exe -C $SourceRoot status --porcelain --untracked-files=all 2>&1 | Out-String).Trim()
    if ($commit -ne $ExpectedCommit -or $status.Length -ne 0) { throw 'Pinned llama source identity/cleanliness differs.' }
    $fixture = Join-Path $WorktreeRoot 'native-v3\tests\WhisperDesk.Edit.TemplateTests\qwen35-profile.json'
    if ((Get-Sha256 $fixture) -ne $ExpectedFixtureSha) { throw 'Accepted renderer fixture identity differs.' }
    [ordered]@{ path=[IO.Path]::GetFullPath($SourceRoot); commit=$commit; clean=$true; fixtureSha256=$ExpectedFixtureSha }
}

function Assert-ToolEvidence($Tools) {
    $requiredRoles = @('cl','cmake','dotnet','dumpbin','link','nmake','pwsh')
    $actualRoles = @($Tools | ForEach-Object { [string]$_.role } | Sort-Object -CaseSensitive)
    if (($actualRoles -join '|') -cne (($requiredRoles | Sort-Object -CaseSensitive) -join '|')) {
        throw 'Task12d accepted tool roles differ.'
    }
    $paths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($tool in $Tools) {
        if (-not $paths.Add([IO.Path]::GetFullPath($tool.path))) { throw 'Task12d accepted tool path is duplicated.' }
        Assert-FileIdentity $tool "tool $($tool.role)"
    }
}

function Assert-GeneratedBuildEvidence($Record) {
    $expected = @(
        @{ name='local-edit-build-input.txt'; path=(Join-Path $BuildRoot 'local-edit-build-input.txt') },
        @{ name='local-edit-source-input.manifest'; path=(Join-Path $BuildRoot 'local-edit-source-input.manifest') },
        @{ name='local_edit_build.generated.h'; path=(Join-Path $BuildRoot 'local_edit_build.generated.h') },
        @{ name='local_edit_policy.generated.h'; path=(Join-Path $BuildRoot 'local_edit_policy.generated.h') }
    )
    if (@($Record.generatedBuildArtifacts).Count -ne $expected.Count) { throw 'Task12d generated build-artifact count differs.' }
    foreach ($definition in $expected) {
        $items = @($Record.generatedBuildArtifacts | Where-Object { $_.name -ceq $definition.name })
        if ($items.Count -ne 1) { throw "Task12d generated build artifact differs: $($definition.name)" }
        Assert-ExactPath $items[0].path $definition.path "generated $($definition.name)"
        Assert-FileIdentity $items[0] "generated $($definition.name)"
    }
}

function Read-AcceptedRecord {
    if ([string]::IsNullOrWhiteSpace($AcceptedBuildRecord) -or $AcceptedBuildRecordSha256 -cnotmatch '^[0-9a-f]{64}$') {
        throw 'Execution requires the controller-accepted record path and independent lowercase SHA256.'
    }
    $path = [IO.Path]::GetFullPath($AcceptedBuildRecord)
    Assert-Contained $path $ArtifactRoot
    if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Sha256 $path) -cne $AcceptedBuildRecordSha256) {
        throw 'Accepted build record identity differs.'
    }
    $record = Get-Content -Raw -LiteralPath $path | ConvertFrom-Json
    if ($record.schema -cne 'whisperdesk-local-edit-accepted-build-v4' -or $record.phase -cne 'Compile' -or
        $record.testsExecuted -ne $false -or $record.helpersExecuted -ne $false -or $record.modelOpened -ne $false) {
        throw 'Accepted build record schema/phase flags differ.'
    }
    Assert-ExactPath $record.worktreeRoot $WorktreeRoot 'worktree root'
    Assert-ExactPath $record.source.path $SourceRoot 'pinned source root'
    Assert-ExactPath $record.buildRoot $BuildRoot 'native build root'
    Assert-ExactPath $record.managedOutput.root $ManagedOutputRoot 'managed output root'
    if ($record.source.commit -cne $ExpectedCommit -or $record.source.clean -ne $true -or
        $record.source.fixtureSha256 -cne $ExpectedFixtureSha) { throw 'Accepted source identity differs.' }
    $currentSource = Assert-SourceIdentity
    if ($currentSource.commit -cne $record.source.commit -or $currentSource.fixtureSha256 -cne $record.source.fixtureSha256) {
        throw 'Current pinned source identity differs from the record.'
    }
    Assert-SourceInputEvidence $record.sourceInputManifest
    Assert-GeneratedBuildEvidence $record
    $buildEvidence = Get-BuildIdentityEvidence (Join-Path $BuildRoot 'local-edit-build-input.txt')
    if ($buildEvidence.canonicalInputSha256 -cne $record.buildIdentitySha256 -or
        $buildEvidence.sourceInputSha256 -cne $record.sourceInputManifest.digestSha256 -or
        $buildEvidence.artifact.sha256 -cne $record.buildInputSha256) {
        throw 'Accepted build-identity relationship differs.'
    }
    $headerText = Get-Content -Raw -LiteralPath (Join-Path $BuildRoot 'local_edit_build.generated.h')
    if ($headerText -notmatch [regex]::Escape("#define WD_EDIT_ENGINE_COMMIT_HEX `"$ExpectedCommit`"") -or
        $headerText -notmatch [regex]::Escape("#define WD_EDIT_BUILD_IDENTITY_HEX `"$($record.buildIdentitySha256)`"")) {
        throw 'Task12d generated header identity differs.'
    }
    Assert-ToolEvidence @($record.tools)
    Assert-ManagedOutputEvidence $record.managedOutput
    $setup = Assert-PrivateRuntimeSetupEvidence $record.privateRuntimeSetup
    $canonicalRootLease = Open-CanonicalPrivateRuntimeRoot $setup.approvedRoot
    $canonicalRootFailure = $null
    try { Assert-PrivateRuntimeLayout $setup $record.privateRuntime $canonicalRootLease }
    catch { $canonicalRootFailure = $_.Exception; throw }
    finally {
        try { [void]$canonicalRootLease.Dispose() }
        catch {
            if ($null -ne $canonicalRootFailure) {
                throw [AggregateException]::new('Accepted canonical root validation and cleanup failed.',
                    [Exception[]]@($canonicalRootFailure,$_.Exception))
            }
            throw
        }
    }
    $expectedBinaries = @(
        @{ name='WhisperDesk.Edit.exe'; path=$record.privateRuntime.productionExecutable },
        @{ name='WhisperDesk.Edit.NativeTests.exe'; path=(Join-Path $BuildRoot 'WhisperDesk.Edit.NativeTests.exe') },
        @{ name='WhisperDesk.Edit.SyntheticHelper.exe'; path=$record.privateRuntime.syntheticExecutable }
    )
    if (@($record.binaries).Count -ne $expectedBinaries.Count) { throw 'Accepted native binary count differs.' }
    $seenPaths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($definition in $expectedBinaries) {
        $items = @($record.binaries | Where-Object { $_.name -ceq $definition.name })
        if ($items.Count -ne 1) { throw "Accepted native binary name differs: $($definition.name)" }
        Assert-ExactPath $items[0].path $definition.path "binary $($definition.name)"
        if (-not $seenPaths.Add([IO.Path]::GetFullPath($items[0].path))) { throw 'Accepted native binary path is duplicated.' }
        Assert-FileIdentity $items[0] "binary $($definition.name)"
    }
    $expectedCompiled = @(
        @{ name='compiled-WhisperDesk.Edit.exe'; path=(Join-Path $BuildRoot 'WhisperDesk.Edit.exe'); staged='WhisperDesk.Edit.exe' },
        @{ name='compiled-WhisperDesk.Edit.SyntheticHelper.exe'; path=(Join-Path $BuildRoot 'WhisperDesk.Edit.SyntheticHelper.exe'); staged='WhisperDesk.Edit.SyntheticHelper.exe' }
    )
    if (@($record.compiledBinarySources).Count -ne $expectedCompiled.Count) { throw 'Accepted compiled binary-source count differs.' }
    foreach ($definition in $expectedCompiled) {
        $compiled = @($record.compiledBinarySources | Where-Object { $_.name -ceq $definition.name })
        $staged = @($record.binaries | Where-Object { $_.name -ceq $definition.staged })
        if ($compiled.Count -ne 1 -or $staged.Count -ne 1) { throw 'Accepted compiled/staged binary relationship is incomplete.' }
        Assert-ExactPath $compiled[0].path $definition.path "compiled binary $($definition.name)"
        Assert-FileIdentity $compiled[0] "compiled binary $($definition.name)"
        if ($compiled[0].bytes -ne $staged[0].bytes -or $compiled[0].sha256 -cne $staged[0].sha256) {
            throw 'Accepted compiled/staged binary identity relationship differs.'
        }
    }
    $record
}

function Invoke-Dotnet([string[]]$Arguments, [int]$TimeoutSeconds, [string]$Phase, [string]$Label, [hashtable]$EnvironmentOverride) {
    $prior = @{}
    foreach ($name in @('DOTNET_CLI_HOME','DOTNET_CLI_TELEMETRY_OPTOUT','DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE','DOTNET_GENERATE_ASPNET_CERTIFICATE')) { $prior[$name]=[Environment]::GetEnvironmentVariable($name) }
    try {
        $env:DOTNET_CLI_HOME=$DotnetHome; $env:DOTNET_CLI_TELEMETRY_OPTOUT='1';
        $env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE='true'; $env:DOTNET_GENERATE_ASPNET_CERTIFICATE='false'
        New-Item -ItemType Directory -Force -Path $DotnetHome | Out-Null
        Invoke-RecordedProcess $Dotnet $Arguments $TimeoutSeconds $Phase $Label $EnvironmentOverride
    } finally { foreach($name in $prior.Keys){[Environment]::SetEnvironmentVariable($name,$prior[$name])} }
}

function New-TestRunEvidence([string]$TrxPath, [string]$Selector) {
    $evidence = [ordered]@{
        schema='whisperdesk-local-edit-test-run-v1'; selector=$Selector; trxPath=[IO.Path]::GetFullPath($TrxPath)
        trxPresent=$false; discovered=0; executed=0; passed=0; failed=0; notExecuted=0
        groups=[ordered]@{ ManagedIntegration=0; Provider=0; Wire=0; OwnedPipe=0; SyntheticSmoke=0; Synthetic=0; RealModel=0 }
        selected=@(); errors=@()
    }
    if (-not (Test-Path -LiteralPath $TrxPath -PathType Leaf)) {
        $evidence.errors += 'TRX result is missing.'
        return $evidence
    }
    $evidence.trxPresent = $true
    [xml]$document = Get-Content -Raw -LiteralPath $TrxPath
    $definitions = @{}
    foreach ($definition in $document.SelectNodes("//*[local-name()='TestDefinitions']/*[local-name()='UnitTest']")) {
        $method = $definition.SelectSingleNode("*[local-name()='TestMethod']")
        if ($null -ne $method) { $definitions[[string]$definition.id] = "$($method.className).$($method.name)" }
    }
    $evidence.discovered = $definitions.Count
    foreach ($result in $document.SelectNodes("//*[local-name()='Results']/*[local-name()='UnitTestResult']")) {
        $id = [string]$result.testId
        $name = if ($definitions.ContainsKey($id)) { $definitions[$id] } else { [string]$result.testName }
        $outcome = [string]$result.outcome
        $group = $null
        $allowed = $false
        if ($Selector -ceq 'Managed') {
            if ($name.StartsWith('WhisperDesk.Core.Tests.LocalEditNativeIntegrationTests.Managed',[StringComparison]::Ordinal)) { $group='ManagedIntegration'; $allowed=$true }
            elseif ($name.StartsWith('WhisperDesk.Core.Tests.LocalEditProviderTests.',[StringComparison]::Ordinal)) { $group='Provider'; $allowed=$true }
            elseif ($name.StartsWith('WhisperDesk.Core.Tests.LocalEditWireTests.',[StringComparison]::Ordinal)) { $group='Wire'; $allowed=$true }
            elseif ($ManagedOwnedMethods -ccontains $name) { $group='OwnedPipe'; $allowed=$true }
        } elseif ($Selector -ceq 'SyntheticSmoke' -and $name -ceq 'WhisperDesk.Core.Tests.LocalEditNativeIntegrationTests.SyntheticScenario0001PublishesOnlyAfterActualExitAndRetirement') {
            $group='SyntheticSmoke'; $allowed=$true
        } elseif ($Selector -ceq 'Synthetic' -and $name.StartsWith('WhisperDesk.Core.Tests.LocalEditNativeIntegrationTests.Synthetic',[StringComparison]::Ordinal)) {
            $group='Synthetic'; $allowed=$true
        } elseif ($Selector -ceq 'RealModel' -and $name -ceq 'WhisperDesk.Core.Tests.LocalEditNativeIntegrationTests.RealModelFixedFixtureUsesActualProviderOnceAndMatchesWithoutDiagnosticText') {
            $group='RealModel'; $allowed=$true
        }
        if (-not $allowed) { $evidence.errors += "Unexpected selected test: $name" }
        if ($null -ne $group) { $evidence.groups[$group]++ }
        $evidence.executed++
        if ($outcome -ceq 'Passed') { $evidence.passed++ }
        elseif ($outcome -ceq 'NotExecuted') { $evidence.notExecuted++ }
        else { $evidence.failed++ }
        $evidence.selected += [ordered]@{ fullyQualifiedName=$name; outcome=$outcome; group=$group }
    }
    $evidence
}

function Assert-TestRunEvidence($Evidence, [string]$Selector) {
    if (-not $Evidence.trxPresent -or $Evidence.executed -le 0 -or $Evidence.errors.Count -ne 0 -or
        $Evidence.failed -ne 0 -or $Evidence.notExecuted -ne 0 -or $Evidence.passed -ne $Evidence.executed) {
        throw "Task12d $Selector selection/result evidence is not a nonempty all-passing execution."
    }
    $required = if ($Selector -ceq 'Managed') { @('ManagedIntegration','Provider','Wire','OwnedPipe') } else { @($Selector) }
    foreach ($group in $required) {
        if ($Evidence.groups[$group] -le 0) { throw "Task12d $Selector required group was empty: $group" }
    }
    if ($Selector -ceq 'SyntheticSmoke' -and $Evidence.executed -ne 1) {
        throw 'Task12d SyntheticSmoke must execute exactly one selected test.'
    }
    if ($Selector -ceq 'Synthetic' -and $Evidence.executed -ne 38) {
        throw 'Task12d Synthetic must execute exactly the fixed 38 selected cases.'
    }
    if ($Selector -ceq 'Managed' -and -not [OperatingSystem]::IsWindows()) {
        throw 'Task12d Windows primitive evidence cannot pass on a non-Windows host.'
    }
}

function New-NativeRunEvidence($Run) {
    $matches = @([regex]::Matches([string]$Run.stdout,
        '(?m)^LOCAL_EDIT_NATIVE_TESTS groups=([a-z0-9,-]+) count=([0-9]+) result=PASS\r?$'))
    $errors = @()
    $groups = @()
    $reportedCount = 0
    if ($matches.Count -ne 1) { $errors += 'Expected exactly one finite native PASS summary.' }
    else {
        $groups = @($matches[0].Groups[1].Value.Split(',', [StringSplitOptions]::RemoveEmptyEntries))
        $reportedCount = [int]$matches[0].Groups[2].Value
        if ($groups.Count -eq 0 -or $reportedCount -ne $groups.Count) { $errors += 'Native group count is empty or inconsistent.' }
        if (@($groups | Sort-Object -Unique).Count -ne $groups.Count) { $errors += 'Native group names are duplicated.' }
        if (($groups -join '|') -cne ($ExpectedNativeGroups -join '|')) { $errors += 'Native group names differ from the required finite set.' }
    }
    [ordered]@{
        schema='whisperdesk-local-edit-native-run-v1'; groups=$groups; reportedCount=$reportedCount
        expectedGroups=$ExpectedNativeGroups; errors=$errors; childEvidence=$Run.evidenceFile
    }
}

function Assert-NativeRunEvidence($Evidence) {
    if ($Evidence.errors.Count -ne 0 -or $Evidence.reportedCount -le 0) {
        throw 'Task12d native component group evidence is incomplete.'
    }
}

function Preserve-AcceptedRecord([string]$RecordPath) {
    if (-not (Test-Path -LiteralPath $RecordPath -PathType Leaf)) { return $null }
    $hash = Get-Sha256 $RecordPath
    $history = Join-Path $ArtifactRoot 'history'
    New-Item -ItemType Directory -Force -Path $history | Out-Null
    $historicalPath = Join-Path $history ("accepted-build-$hash.json")
    if (Test-Path -LiteralPath $historicalPath -PathType Leaf) {
        if ((Get-Sha256 $historicalPath) -cne $hash) { throw 'Historical accepted record path contains different bytes.' }
    } else {
        Copy-Item -LiteralPath $RecordPath -Destination $historicalPath
        if ((Get-Sha256 $historicalPath) -cne $hash) { throw 'Historical accepted record copy identity differs.' }
    }
    [ordered]@{ path=[IO.Path]::GetFullPath($historicalPath); sha256=$hash; status='historical-superseded'; bytes=(Get-Item -LiteralPath $historicalPath).Length }
}

function New-SanitizedEnvironment([string]$TaskTemp, [string]$RecordPath, [string]$RecordSha256, [string]$PrivateFixtureRoot) {
    Assert-Contained $TaskTemp $ArtifactRoot
    New-Item -ItemType Directory -Force -Path $TaskTemp | Out-Null
    $environment = [ordered]@{
        SystemRoot=$env:SystemRoot; WINDIR=$env:WINDIR; ComSpec=$env:ComSpec
        NUMBER_OF_PROCESSORS=$env:NUMBER_OF_PROCESSORS; PROCESSOR_ARCHITECTURE=$env:PROCESSOR_ARCHITECTURE
        TEMP=$TaskTemp; TMP=$TaskTemp; DOTNET_ROOT=(Split-Path -Parent $Dotnet); DOTNET_CLI_HOME=$DotnetHome
        DOTNET_CLI_TELEMETRY_OPTOUT='1'; DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE='true'; DOTNET_GENERATE_ASPNET_CERTIFICATE='false'
        WD_EDIT_TASK_ARTIFACT_DIR=$script:CurrentRunDirectory
    }
    if (-not [string]::IsNullOrWhiteSpace($RecordPath)) {
        $environment['WD_EDIT_ACCEPTED_RECORD'] = [IO.Path]::GetFullPath($RecordPath)
        $environment['WD_EDIT_ACCEPTED_RECORD_SHA256'] = $RecordSha256
    }
    if (-not [string]::IsNullOrWhiteSpace($PrivateFixtureRoot)) {
        $environment['WD_EDIT_PRIVATE_RUNTIME_ROOT'] = [IO.Path]::GetFullPath($PrivateFixtureRoot)
    }
    $environment
}

$script:CurrentRunDirectory = New-RunDirectory $Mode
$phaseSummary = [ordered]@{
    schema='whisperdesk-local-edit-phase-summary-v1'; phase=$Mode; runDirectory=$script:CurrentRunDirectory
    startedUtc=[DateTimeOffset]::UtcNow.ToString('O'); completedUtc=$null; result='RUNNING'; error=$null
    acceptedBuildRecord=$AcceptedBuildRecord; acceptedBuildRecordSha256=$AcceptedBuildRecordSha256
    privateRuntimeSetupRecord=$PrivateRuntimeSetupRecord; privateRuntimeSetupRecordSha256=$PrivateRuntimeSetupRecordSha256
}

try {
    if ($Mode -cnotin @('RealModel','PreparePreview') -and -not [string]::IsNullOrWhiteSpace($ModelPath)) {
        throw 'ModelPath is only accepted by RealModel and PreparePreview.'
    }
    if ($Mode -cin @('RealModel','PreparePreview')) {
        if ([string]::IsNullOrWhiteSpace($ModelPath) -or -not [IO.Path]::IsPathFullyQualified($ModelPath)) {
            throw "$Mode requires an explicit absolute ModelPath."
        }
        $modelIdentity = Get-FileIdentity $ModelPath 'Qwen3.5-2B-Q4_K_M.gguf'
        if ($modelIdentity.bytes -ne 1270808448 -or
            $modelIdentity.sha256 -cne '516a5ce4d26131c7e8278b57fa3ee877ca85c98a8a2bbe8ff0fd52aa8cc4322b') {
            throw "$Mode model bytes differ from the accepted Qwen pin."
        }
        $phaseSummary['model'] = $modelIdentity
    }
    if ($Mode -ceq 'Compile') {
        if ([string]::IsNullOrWhiteSpace($PrivateRuntimeSetupRecord) -or [string]::IsNullOrWhiteSpace($PrivateRuntimeSetupRecordSha256)) {
            throw 'Compile requires the fixed private runtime setup record parameters.'
        }
    } elseif (-not [string]::IsNullOrWhiteSpace($PrivateRuntimeSetupRecord) -or -not [string]::IsNullOrWhiteSpace($PrivateRuntimeSetupRecordSha256)) {
        throw 'Private runtime setup record parameters are Compile-only.'
    }
    if ($Mode -cne 'Setup') { $sourceIdentity = Assert-SourceIdentity }
    switch ($Mode) {
        'PreparePreview' {
            $record = Read-AcceptedRecord
            $runtime = $record.privateRuntime
            $production = @($record.binaries | Where-Object name -ceq 'WhisperDesk.Edit.exe')
            if ($production.Count -ne 1) { throw 'The accepted production binary is ambiguous.' }
            # JSON string escaping is also valid for these C# string literals.
            $exeLiteral = ConvertTo-Json -InputObject ([string]$runtime.productionExecutable) -Compress
            $directoryLiteral = ConvertTo-Json -InputObject ([string]$runtime.productionDirectory) -Compress
            $rootLiteral = ConvertTo-Json -InputObject ([string]$runtime.canonicalRuntimeRoot) -Compress
            $modelLiteral = ConvertTo-Json -InputObject ([string]$modelIdentity.path) -Compress
            $source = @"
// Generated from independently pinned and revalidated local build inputs.
namespace WhisperDesk_App;
internal static class LocalEditPreviewBuild
{
    internal static WhisperDesk.Core.LocalEditPreviewDescriptor CreateDescriptor() => new(
        $exeLiteral,
        $directoryLiteral,
        $($production[0].bytes)L,
        "$($production[0].sha256)",
        "$($record.buildIdentitySha256)",
        $rootLiteral,
        $($runtime.heldRootIdentity.volumeSerialNumber)u,
        $($runtime.heldRootIdentity.fileIndex)ul,
        $modelLiteral);
}
"@
            $descriptorPath = Join-Path $script:CurrentRunDirectory 'LocalEditPreviewBuild.g.cs'
            $source | Set-Content -LiteralPath $descriptorPath -Encoding utf8NoBOM
            $descriptor = Get-FileIdentity $descriptorPath 'LocalEditPreviewBuild.g.cs'
            $phaseSummary['descriptor'] = $descriptor
            $phaseSummary['runtime'] = $runtime
            $phaseSummary['generationExecuted'] = $false
            Write-Host "VOICE_EDIT_PREVIEW_DESCRIPTOR result=PASS path=$($descriptor.path) sha256=$($descriptor.sha256)"
            Write-Output $descriptor
            break
        }
        'Setup' {
            if (-not [string]::IsNullOrWhiteSpace($AcceptedBuildRecord) -or
                -not [string]::IsNullOrWhiteSpace($AcceptedBuildRecordSha256)) {
                throw 'Setup does not accept an existing build record.'
            }
            $setupRecord = New-PrivateRuntimeSetupRecord
            $phaseSummary['setupRecord'] = $setupRecord
            Write-Host "TASK12D_SETUP result=PASS record=$($setupRecord.path) recordSha256=$($setupRecord.sha256) root=$($setupRecord.root)"
            break
        }
        'Compile' {
            $privateSetup = Read-PrivateRuntimeSetupRecord
            $toolchain = Import-X64MsvcEnvironment
            Assert-Contained $BuildRoot (Join-Path $WorktreeRoot '.tools')
            $cmake = (Get-Command cmake.exe -CommandType Application -ErrorAction Stop).Source
            $dumpbin = (Get-Command dumpbin.exe -CommandType Application -ErrorAction Stop).Source
            $configureArgs = @('-S',$NativeSource,'-B',$BuildRoot,'-G','NMake Makefiles','-DCMAKE_BUILD_TYPE=Release',"-DLLAMA_SOURCE_DIR=$SourceRoot",'-DWD_EDIT_BUILD_NATIVE=ON','-DBUILD_SHARED_LIBS=OFF','-DFETCHCONTENT_FULLY_DISCONNECTED=ON')
            $configure = Invoke-RecordedProcess $cmake $configureArgs 600 'Compile' 'CONFIGURE' $null
            Assert-ProcessSucceeded $configure 'configure'
            $targetHelp = Invoke-RecordedProcess $cmake @('--build',$BuildRoot,'--target','help') 30 'Compile' 'TARGET_HELP' $null
            Assert-ProcessSucceeded $targetHelp 'target help'
            if ($targetHelp.stdout -notmatch 'WhisperDesk\.Edit\.Template' -or $targetHelp.stdout -notmatch 'WhisperDesk\.Edit\.NativeTests' -or
                $targetHelp.stdout -notmatch 'WhisperDesk\.Edit\.SyntheticHelper') { throw 'Renderer preservation/native target separation could not be established.' }
            $build = Invoke-RecordedProcess $cmake @('--build',$BuildRoot,'--config','Release','--target','WhisperDesk.Edit','WhisperDesk.Edit.NativeTests','WhisperDesk.Edit.SyntheticHelper','--verbose') 600 'Compile' 'NATIVE_BUILD' $null
            Assert-ProcessSucceeded $build 'native build'
            $managed = Invoke-Dotnet @('build',$CoreTests,'--no-restore','-m:1','-c','Release') 600 'Compile' 'MANAGED_BUILD' $null
            Assert-ProcessSucceeded $managed 'managed build'
            $sourceInputs = Get-SourceInputEvidence (Join-Path $BuildRoot 'local-edit-source-input.manifest')
            $buildEvidence = Get-BuildIdentityEvidence (Join-Path $BuildRoot 'local-edit-build-input.txt')
            if ($sourceInputs.digestSha256 -cne $buildEvidence.sourceInputSha256) { throw 'Task12d source/build identity relationship differs.' }
            $buildIdentity = $buildEvidence.canonicalInputSha256
            $canonicalRootLease = Open-CanonicalPrivateRuntimeRoot $privateSetup.approvedRoot
            $canonicalRootFailure = $null
            try {
            $privateRuntime = New-PrivateRuntimeLayout $privateSetup $canonicalRootLease
            $compiledProduction = Get-FileIdentity (Join-Path $BuildRoot 'WhisperDesk.Edit.exe') 'compiled-WhisperDesk.Edit.exe'
            $compiledSynthetic = Get-FileIdentity (Join-Path $BuildRoot 'WhisperDesk.Edit.SyntheticHelper.exe') 'compiled-WhisperDesk.Edit.SyntheticHelper.exe'
            $stagedProduction = Get-FileIdentity $privateRuntime.productionExecutable 'WhisperDesk.Edit.exe'
            $stagedSynthetic = Get-FileIdentity $privateRuntime.syntheticExecutable 'WhisperDesk.Edit.SyntheticHelper.exe'
            if ($compiledProduction.bytes -ne $stagedProduction.bytes -or $compiledProduction.sha256 -cne $stagedProduction.sha256 -or
                $compiledSynthetic.bytes -ne $stagedSynthetic.bytes -or $compiledSynthetic.sha256 -cne $stagedSynthetic.sha256) {
                throw 'Task12d private staged binary identity differs from the compiled output.'
            }
            $binaries = @($privateRuntime.productionExecutable,(Join-Path $BuildRoot 'WhisperDesk.Edit.NativeTests.exe'),$privateRuntime.syntheticExecutable)
            $binaryRecords = @()
            $inspectionRecords = @()
            foreach ($binary in $binaries) {
                if (-not (Test-Path -LiteralPath $binary -PathType Leaf)) { throw "Compiled binary is missing: $binary" }
                $imports = Invoke-RecordedProcess $dumpbin @('/nologo','/imports',$binary) 30 'Compile' 'PE_IMPORTS' $null
                $loadConfig = Invoke-RecordedProcess $dumpbin @('/nologo','/loadconfig',$binary) 30 'Compile' 'PE_LOADCONFIG' $null
                Assert-ProcessSucceeded $imports 'PE imports'
                Assert-ProcessSucceeded $loadConfig 'PE load config'
                if ($loadConfig.stdout -notmatch '(?im)\b0?800\s+Dependent Load Flag\b') { throw 'PE dependent-load policy differs.' }
                $dlls = @([regex]::Matches($imports.stdout, '(?im)^\s+([A-Z0-9._-]+\.dll)\s*$') | ForEach-Object { $_.Groups[1].Value.ToLowerInvariant() } | Sort-Object -Unique)
                $system32 = Join-Path $env:SystemRoot 'System32'
                $nonSystem = @($dlls | Where-Object { $_ -notlike 'api-ms-win-*' -and $_ -notlike 'ext-ms-win-*' -and -not (Test-Path -LiteralPath (Join-Path $system32 $_) -PathType Leaf) })
                if ($nonSystem.Count -ne 0) { throw "Unexpected PE import closure: $($nonSystem -join ',')" }
                $binaryRecords += Get-FileIdentity $binary ([IO.Path]::GetFileName($binary))
                $inspectionRecords += [ordered]@{ name=[IO.Path]::GetFileName($binary); imports=$dlls; dependentLoadFlags='0x800'; importsOutput=$imports; loadConfigOutput=$loadConfig }
            }
            $toolDefinitions = [ordered]@{ cmake=$cmake; dumpbin=$dumpbin; cl=(Get-Command cl.exe -CommandType Application).Source; link=(Get-Command link.exe -CommandType Application).Source; nmake=(Get-Command nmake.exe -CommandType Application).Source; dotnet=$Dotnet; pwsh=(Join-Path $PSHOME 'pwsh.exe') }
            $toolIdentities = @()
            foreach ($role in $toolDefinitions.Keys) {
                $identity = Get-FileIdentity $toolDefinitions[$role] $role
                $identity['role'] = $role
                $identity['fileVersion'] = (Get-Item -LiteralPath $identity.path).VersionInfo.FileVersion
                $toolIdentities += $identity
            }
            $managedOutput = Get-ManagedOutputEvidence
            $generatedArtifacts = @(
                (Get-FileIdentity (Join-Path $BuildRoot 'local-edit-build-input.txt') 'local-edit-build-input.txt'),
                (Get-FileIdentity (Join-Path $BuildRoot 'local-edit-source-input.manifest') 'local-edit-source-input.manifest'),
                (Get-FileIdentity (Join-Path $BuildRoot 'local_edit_build.generated.h') 'local_edit_build.generated.h'),
                (Get-FileIdentity (Join-Path $BuildRoot 'local_edit_policy.generated.h') 'local_edit_policy.generated.h')
            )
            $record = [ordered]@{
                schema='whisperdesk-local-edit-accepted-build-v4'; phase='Compile'; createdUtc=[DateTimeOffset]::UtcNow.ToString('O')
                worktreeRoot=$WorktreeRoot; buildRoot=$BuildRoot; source=$sourceIdentity; toolchain=$toolchain; tools=$toolIdentities
                privateRuntimeSetup=$privateSetup; privateRuntime=$privateRuntime
                compiledBinarySources=@($compiledProduction,$compiledSynthetic)
                buildIdentitySha256=$buildIdentity; buildInputSha256=$buildEvidence.artifact.sha256
                sourceInputManifest=$sourceInputs; generatedBuildArtifacts=$generatedArtifacts; managedOutput=$managedOutput
                configure=$configure; targetHelp=$targetHelp; nativeBuild=$build; managedBuild=$managed
                binaries=$binaryRecords; peInspection=$inspectionRecords; testsExecuted=$false; helpersExecuted=$false; modelOpened=$false
            }
            $recordPath = Join-Path $ArtifactRoot 'accepted-build.json'
            $historical = Preserve-AcceptedRecord $recordPath
            Write-JsonEvidence $recordPath $record
            $recordSha = Get-Sha256 $recordPath
            $phaseSummary['acceptedRecord'] = [ordered]@{ path=$recordPath; sha256=$recordSha; historicalPrevious=$historical }
            Write-Host "TASK12D_COMPILE result=PASS record=$recordPath recordSha256=$recordSha testsExecuted=false helperExecuted=false modelOpened=false"
            } catch { $canonicalRootFailure = $_.Exception; throw }
            finally {
                try { [void]$canonicalRootLease.Dispose() }
                catch {
                    if ($null -ne $canonicalRootFailure) {
                        throw [AggregateException]::new('Compile canonical root operation and cleanup failed.',
                            [Exception[]]@($canonicalRootFailure,$_.Exception))
                    }
                    throw
                }
            }
            break
        }
        'Managed' {
            $record = Read-AcceptedRecord
            $sanitized = New-SanitizedEnvironment (Join-Path $script:CurrentRunDirectory 'managed-temp') $AcceptedBuildRecord $AcceptedBuildRecordSha256 $record.privateRuntime.canonicalRuntimeRoot
            $trx = Join-Path $script:CurrentRunDirectory 'managed.trx'
            $run = Invoke-Dotnet @('test',$CoreTests,'--no-restore','--no-build','-m:1','-c','Release','--filter',$ManagedFilter,'--logger','trx;LogFileName=managed.trx','--results-directory',$script:CurrentRunDirectory,'--','RunConfiguration.MaxCpuCount=1','xUnit.ParallelizeTestCollections=false') 120 'Managed' 'MANAGED_TESTS' $sanitized
            $testEvidence = New-TestRunEvidence $trx 'Managed'
            Write-JsonEvidence (Join-Path $script:CurrentRunDirectory 'managed-test-evidence.json') $testEvidence
            Assert-ProcessSucceeded $run 'managed tests'
            Assert-TestRunEvidence $testEvidence 'Managed'
            Write-Host "TASK12D_MANAGED result=PASS runDirectory=$script:CurrentRunDirectory helperExecuted=false modelOpened=false"
            break
        }
        'Native' {
            $record = Read-AcceptedRecord
            $sanitized = New-SanitizedEnvironment (Join-Path $script:CurrentRunDirectory 'native-temp') $AcceptedBuildRecord $AcceptedBuildRecordSha256 $null
            $native = @($record.binaries | Where-Object name -ceq 'WhisperDesk.Edit.NativeTests.exe')
            $runNative = Invoke-RecordedProcess $native[0].path @() 30 'Native' 'NATIVE_TESTS' $sanitized
            $nativeEvidence = New-NativeRunEvidence $runNative
            Write-JsonEvidence (Join-Path $script:CurrentRunDirectory 'native-test-evidence.json') $nativeEvidence
            Assert-ProcessSucceeded $runNative 'native tests'
            Assert-NativeRunEvidence $nativeEvidence
            Write-Host "TASK12D_NATIVE result=PASS runDirectory=$script:CurrentRunDirectory groups=$($nativeEvidence.reportedCount) helperExecuted=false modelOpened=false"
            break
        }
        'SyntheticSmoke' {
            [void](Read-AcceptedRecord)
            $sanitized = New-SanitizedEnvironment (Join-Path $script:CurrentRunDirectory 'synthetic-smoke-temp') $AcceptedBuildRecord $AcceptedBuildRecordSha256 $null
            $trx = Join-Path $script:CurrentRunDirectory 'synthetic-smoke.trx'
            $phaseSummary['bounds'] = [ordered]@{ outerSeconds=30; selection='exclusive-scenario-0001' }
            $runSmoke = Invoke-Dotnet @('test',$CoreTests,'--no-restore','--no-build','-m:1','-c','Release','--filter',$SyntheticSmokeFilter,'--logger','trx;LogFileName=synthetic-smoke.trx','--results-directory',$script:CurrentRunDirectory,'--','RunConfiguration.MaxCpuCount=1','xUnit.ParallelizeTestCollections=false') 30 'SyntheticSmoke' 'SYNTHETIC_SMOKE_TEST' $sanitized
            $testEvidence = New-TestRunEvidence $trx 'SyntheticSmoke'
            Write-JsonEvidence (Join-Path $script:CurrentRunDirectory 'synthetic-smoke-test-evidence.json') $testEvidence
            Assert-ProcessSucceeded $runSmoke 'synthetic smoke test'
            Assert-TestRunEvidence $testEvidence 'SyntheticSmoke'
            Write-Host "TASK12D_SYNTHETIC_SMOKE result=PASS runDirectory=$script:CurrentRunDirectory tests=1 modelOpened=false"
            break
        }
        'Synthetic' {
            [void](Read-AcceptedRecord)
            $sanitized = New-SanitizedEnvironment (Join-Path $script:CurrentRunDirectory 'synthetic-temp') $AcceptedBuildRecord $AcceptedBuildRecordSha256 $null
            $trx = Join-Path $script:CurrentRunDirectory 'synthetic.trx'
            $phaseSummary['bounds'] = [ordered]@{ outerSeconds=122; providerSeconds=120; cleanupObservationSeconds=2; retroactivePriorGrantCompliance=$false }
            $runManaged = Invoke-Dotnet @('test',$CoreTests,'--no-restore','--no-build','-m:1','-c','Release','--filter',$SyntheticFilter,'--logger','trx;LogFileName=synthetic.trx','--results-directory',$script:CurrentRunDirectory,'--','RunConfiguration.MaxCpuCount=1','xUnit.ParallelizeTestCollections=false') 122 'Synthetic' 'SYNTHETIC_TESTS' $sanitized
            $testEvidence = New-TestRunEvidence $trx 'Synthetic'
            Write-JsonEvidence (Join-Path $script:CurrentRunDirectory 'synthetic-test-evidence.json') $testEvidence
            Assert-ProcessSucceeded $runManaged 'synthetic managed tests'
            Assert-TestRunEvidence $testEvidence 'Synthetic'
            Write-Host "TASK12D_SYNTHETIC result=PASS runDirectory=$script:CurrentRunDirectory modelOpened=false"
            break
        }
        'RealModel' {
            [void](Read-AcceptedRecord)
            $sanitized = New-SanitizedEnvironment (Join-Path $script:CurrentRunDirectory 'real-model-temp') $AcceptedBuildRecord $AcceptedBuildRecordSha256 $null
            $sanitized['WD_EDIT_REAL_MODEL_PATH'] = $modelIdentity.path
            $trx = Join-Path $script:CurrentRunDirectory 'real-model.trx'
            $run = Invoke-Dotnet @('test',$CoreTests,'--no-restore','--no-build','-m:1','-c','Release','--filter',$RealModelFilter,'--logger','trx;LogFileName=real-model.trx','--results-directory',$script:CurrentRunDirectory,'--','RunConfiguration.MaxCpuCount=1','xUnit.ParallelizeTestCollections=false') 130 'RealModel' 'REAL_MODEL' $sanitized
            $testEvidence = New-TestRunEvidence $trx 'RealModel'
            Write-JsonEvidence (Join-Path $script:CurrentRunDirectory 'real-model-test-evidence.json') $testEvidence
            Assert-ProcessSucceeded $run 'real-model test'
            Assert-TestRunEvidence $testEvidence 'RealModel'
            Write-Host "TASK12D_REALMODEL result=PASS runDirectory=$script:CurrentRunDirectory fixtures=1"
            break
        }
    }
    $phaseSummary.result = 'PASS'
} catch {
    $phaseSummary.result = 'FAIL'
    $phaseSummary.error = $_.Exception.ToString()
    throw
} finally {
    $phaseSummary.completedUtc = [DateTimeOffset]::UtcNow.ToString('O')
    Write-JsonEvidence (Join-Path $script:CurrentRunDirectory 'phase-summary.json') $phaseSummary
}
