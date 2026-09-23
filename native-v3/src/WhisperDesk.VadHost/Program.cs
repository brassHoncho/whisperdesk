using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace WhisperDesk.VadHost;

internal static class Program
{
    internal static async Task<int> Main(string[] args)
    {
        Console.SetOut(TextWriter.Null); Console.SetError(TextWriter.Null);
        try
        {
            NativeContainment.Initialize();
            if (args.Length != 4 || args[0] != "--pipe" || args[2] != "--parent-pid" ||
                args[1].Length != 48 || !args[1].StartsWith("whisperdesk-vad-", StringComparison.Ordinal) ||
                args[1][16..].Any(c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) ||
                args[3].Length == 0 || args[3].Any(c => c is < '0' or > '9') ||
                !int.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out var parent) || parent <= 0) return 1;
            using var pipe = new NamedPipeClientStream(".", args[1], PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(5000).ConfigureAwait(false);
            return await VadServer.RunAsync(pipe,
                () => GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var actual) && actual == (uint)parent,
                PrivateVadRuntime.OpenSession).ConfigureAwait(false);
        }
        catch { return 1; }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint id);
}
