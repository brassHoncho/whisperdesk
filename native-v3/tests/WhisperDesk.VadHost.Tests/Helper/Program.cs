using System.Runtime.InteropServices;
using System.IO.Pipes;
using System.Buffers.Binary;

if (args is ["diagnose-schema-check"]) return VadInitializationDiagnostic.RunSchemaCheck();
if (args is ["diagnose-loader-schema-check"]) return VadNativeLoaderDiagnostic.RunSchemaCheck();
if (args.Length > 0 && args[0] == "diagnose-init") return await VadInitializationDiagnostic.RunAsync(args);
if (args.Length > 0 && args[0] == "diagnose-loader-canonical")
    return await VadNativeLoaderDiagnostic.RunAsync(args, "canonical");
if (args.Length > 0 && args[0] == "diagnose-loader-extended")
    return await VadNativeLoaderDiagnostic.RunAsync(args, "extended");
var mode = args[0];
if (mode.StartsWith("wire-", StringComparison.Ordinal)) return await WirePeer.RunAsync(mode, args[1]);
if (mode is "preload" or "hostile-path")
{
    var root = Path.GetDirectoryName(Path.GetDirectoryName(Environment.ProcessPath))!;
    var unrelated = root + "/unrelated";
    Environment.SetEnvironmentVariable("PATH", unrelated); // Test-child only; no Core/environment policy change.
    if (mode == "preload") _ = NativeLibrary.Load(unrelated + "/vcruntime140.dll");
    return await WhisperDesk.VadHost.Program.Main(args[1..]);
}
using var signal = new NamedPipeClientStream(".", args[1], PipeDirection.InOut, PipeOptions.Asynchronous);
await signal.ConnectAsync(5000);
await signal.WriteAsync(new byte[] { 1 });
var acknowledgement = new byte[1];
if (await signal.ReadAsync(acknowledgement) != 1 || acknowledgement[0] != 1) return 1;
if (mode == "managed-fault") throw new InvalidOperationException("synthetic-managed-fault");
if (mode == "crash") Environment.FailFast("synthetic-native-boundary-crash");
if (mode == "hang") { Thread.Sleep(Timeout.Infinite); return 1; }
if (mode is "output" or "contained-output")
{
    if (mode == "contained-output") WhisperDesk.VadHost.NativeContainment.Initialize();
    Console.WriteLine("synthetic-managed-output"); Console.Error.WriteLine("synthetic-managed-error");
    var ucrt = NativeLibrary.Load(Path.Combine(Environment.SystemDirectory, "ucrtbase.dll"));
    var get = Marshal.GetDelegateForFunctionPointer<GetStream>(NativeLibrary.GetExport(ucrt, "__acrt_iob_func"));
    var write = Marshal.GetDelegateForFunctionPointer<WriteText>(NativeLibrary.GetExport(ucrt, "fputs"));
    if (mode == "contained-output")
    {
        var descriptor = Marshal.GetDelegateForFunctionPointer<FileDescriptor>(NativeLibrary.GetExport(ucrt, "_fileno"));
        var handle = Marshal.GetDelegateForFunctionPointer<OsHandle>(NativeLibrary.GetExport(ucrt, "_get_osfhandle"));
        if (NativeCheck.GetFileType(NativeCheck.GetStdHandle(-11)) != 2 || NativeCheck.GetFileType(NativeCheck.GetStdHandle(-12)) != 2 ||
            NativeCheck.GetFileType(handle(descriptor(get(1)))) != 2 || NativeCheck.GetFileType(handle(descriptor(get(2)))) != 2) return 2;
    }
    _ = write("synthetic-native-output\n", get(1)); _ = write("synthetic-native-error\n", get(2));
    return 0;
}
return 1;

[UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate nint GetStream(uint index);
[UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int WriteText([MarshalAs(UnmanagedType.LPStr)] string text, nint stream);
[UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int FileDescriptor(nint stream);
[UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate nint OsHandle(int descriptor);
internal static class NativeCheck
{
    [DllImport("kernel32.dll")] internal static extern uint GetFileType(nint handle);
    [DllImport("kernel32.dll")] internal static extern nint GetStdHandle(int which);
}

// Test-only independent stateful peer. Never part of production host dispatch or admission.
internal static class WirePeer
{
    internal static async Task<int> RunAsync(string mode, string pipeName)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(5000);
        ulong expected = 1, sequence = 0, count = 0; byte[]? session = null; var ended = false;
        while (true)
        {
            var prefix = new byte[4]; await pipe.ReadExactlyAsync(prefix);
            var size = BinaryPrimitives.ReadInt32LittleEndian(prefix);
            if (size is < 32 or > 8192) return 20;
            var body = new byte[size]; await pipe.ReadExactlyAsync(body);
            if (!body.AsSpan(0, 4).SequenceEqual("WDVD"u8) || BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(4)) != 1 ||
                BinaryPrimitives.ReadUInt64LittleEndian(body.AsSpan(8)) != expected++) return 21;
            var kind = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(6)); byte[] response;
            if (kind == 1 && expected == 2 && size == 74) response = (byte[])body.Clone();
            else if (kind == 3 && expected == 3 && size == 32) { session = body[16..32]; response = (byte[])body.Clone(); }
            else if (kind == 5 && session is not null && !ended && size == 2098)
            {
                if (!body.AsSpan(16, 16).SequenceEqual(session) || BinaryPrimitives.ReadUInt64LittleEndian(body.AsSpan(32)) != sequence ||
                    BinaryPrimitives.ReadUInt64LittleEndian(body.AsSpan(40)) != sequence * 512) return 22;
                var real = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(48)); if (real is < 1 or > 512) return 23;
                sequence++; count += real;
                if (mode == "wire-crash") Environment.FailFast("synthetic-client-crash");
                if (mode == "wire-fault") throw new InvalidOperationException("synthetic-client-fault");
                if (mode == "wire-hang") await Task.Delay(Timeout.Infinite);
                if (mode == "wire-late") await Task.Delay(1500);
                if (mode == "wire-malformed") { await pipe.WriteAsync(new byte[] { 54, 0, 0, 0, 87 }); await pipe.FlushAsync(); return 24; }
                if (mode == "wire-noisy")
                {
                    var noise = new byte[8192]; Array.Fill(noise, (byte)'x');
                    using var stdout = Console.OpenStandardOutput(); using var stderr = Console.OpenStandardError();
                    for (var n = 0; n < 64; n++) { await stdout.WriteAsync(noise); await stderr.WriteAsync(noise); }
                    await stdout.FlushAsync(); await stderr.FlushAsync();
                }
                response = new byte[54]; body.AsSpan(0, 50).CopyTo(response);
                BinaryPrimitives.WriteSingleLittleEndian(response.AsSpan(50), 0.25f);
            }
            else if (kind == 7 && session is not null && !ended && size == 40 && BinaryPrimitives.ReadUInt64LittleEndian(body.AsSpan(32)) == count)
            { ended = true; response = (byte[])body.Clone(); }
            else if (kind == 11 && ended && size == 32) response = (byte[])body.Clone();
            else return 25;
            BinaryPrimitives.WriteUInt16LittleEndian(response.AsSpan(6), checked((ushort)(kind + 1)));
            BinaryPrimitives.WriteInt32LittleEndian(prefix, response.Length);
            await pipe.WriteAsync(prefix); await pipe.WriteAsync(response); await pipe.FlushAsync();
            if (kind == 11) return 0;
        }
    }
}
