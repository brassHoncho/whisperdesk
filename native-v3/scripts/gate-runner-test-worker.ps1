param([string]$Mode, [string]$Evidence, [string]$Value)
$ErrorActionPreference = 'Stop'
switch ($Mode) {
    'success' { [Console]::Write($Value); exit 0 }
    'failure' { [Console]::Error.Write('expected failure'); exit 23 }
    'sleep' { [Threading.Thread]::Sleep(30000); exit 0 }
    { $_ -in @('tree-timeout', 'parent-exit') } {
        $info = [Diagnostics.ProcessStartInfo]::new()
        $info.FileName = Join-Path $PSHOME 'pwsh.exe'
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        foreach ($arg in @('-NoLogo', '-NoProfile', '-NonInteractive', '-File', $PSCommandPath, '-Mode', 'sleep')) { $info.ArgumentList.Add($arg) }
        $child = [Diagnostics.Process]::Start($info)
        try {
            @{ ProcessId = $child.Id; StartedUtc = $child.StartTime.ToUniversalTime().ToString('o') } | ConvertTo-Json | Set-Content -LiteralPath $Evidence
            if ($Mode -eq 'tree-timeout') { [Threading.Thread]::Sleep(30000) }
        } finally { $child.Dispose() }
        exit 0
    }
    'flood' {
        $chunk = 'x' * 4096
        for ($i = 0; $i -lt 256; $i++) { [Console]::Out.Write($chunk); [Console]::Error.Write($chunk) }
        exit 0
    }
    'memory' {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class GateMemoryProbe {
    [DllImport("kernel32.dll", SetLastError=true)] public static extern IntPtr VirtualAlloc(IntPtr p, UIntPtr size, uint type, uint protection);
    [DllImport("kernel32.dll")] public static extern bool VirtualFree(IntPtr p, UIntPtr size, uint type);
}
'@
        $small = [GateMemoryProbe]::VirtualAlloc([IntPtr]::Zero, [UIntPtr](1MB), 0x3000, 4)
        if ($small -eq [IntPtr]::Zero) { throw 'Small control allocation failed.' }
        [GateMemoryProbe]::VirtualFree($small, [UIntPtr]::Zero, 0x8000) | Out-Null
        [Console]::Write('small allocation succeeded; ')
        # This exceeds the test job's 512 MiB aggregate cap. Windows must deny it;
        # no bytes are touched, even if the assertion fails.
        $pointer = [GateMemoryProbe]::VirtualAlloc([IntPtr]::Zero, [UIntPtr](768MB), 0x3000, 4)
        if ($pointer -eq [IntPtr]::Zero) { [Console]::Write('allocation denied'); exit 42 }
        [GateMemoryProbe]::VirtualFree($pointer, [UIntPtr]::Zero, 0x8000) | Out-Null
        exit 7
    }
    default { throw 'Unknown synthetic worker mode.' }
}
