using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using WhisperDesk.VadHost;

internal static class VadInitializationDiagnostic
{
    private const int MaximumFrameBytes = 4096;
    private const int MaximumExceptionCount = 8;
    private const int MaximumTypeNameLength = 160;
    private const int MaximumMethodNameLength = 128;
    private const int MaximumDependencyNameLength = 128;
    private const byte ConnectedMarker = 0xd1;
    private const byte AuthenticatedAcknowledgement = 0xa1;

    internal static async Task<int> RunAsync(string[] args)
    {
        return await RunAuthenticatedAsync(args, "diagnose-init", () =>
        {
            DiagnosticEnvelope result;
            try
            {
                using var session = PrivateVadRuntime.OpenSession();
                result = new(2, "ready", [], false);
            }
            catch (Exception exception)
            {
                result = Failed(exception);
            }

            return (SerializeEnvelope(result), result.Status == "ready" ? 0 : 2);
        }).ConfigureAwait(false);
    }

    internal static async Task<int> RunAuthenticatedAsync(
        string[] args, string expectedCommand, Func<(byte[] Body, int ExitCode)> execute)
    {
        try
        {
            if (!TryParseArguments(args, expectedCommand, out var pipeName, out var parentProcessId)) return 1;
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(5000).ConfigureAwait(false);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var actualParent) ||
                actualParent != (uint)parentProcessId) return 1;

            await pipe.WriteAsync(new byte[] { ConnectedMarker }).ConfigureAwait(false);
            await pipe.FlushAsync().ConfigureAwait(false);
            var acknowledgement = new byte[1];
            await pipe.ReadExactlyAsync(acknowledgement).AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            if (acknowledgement[0] != AuthenticatedAcknowledgement) return 1;

            var (body, exitCode) = execute();
            if (body.Length is <= 0 or > MaximumFrameBytes) return 1;
            var prefix = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(prefix, body.Length);
            await pipe.WriteAsync(prefix).ConfigureAwait(false);
            await pipe.WriteAsync(body).ConfigureAwait(false);
            await pipe.FlushAsync().ConfigureAwait(false);
            return exitCode;
        }
        catch
        {
            return 1;
        }
    }

    internal static int RunSchemaCheck()
    {
        try
        {
            CheckSchema();
            Console.WriteLine("SCHEMA_CHECK_OK");
            return 0;
        }
        catch
        {
            Console.Error.WriteLine("SCHEMA_CHECK_FAILED");
            return 2;
        }
    }

    internal static bool ArgumentsAreValid(string[] args, string expectedCommand) =>
        TryParseArguments(args, expectedCommand, out _, out _);

    private static bool TryParseArguments(string[] args, string expectedCommand,
        out string pipeName, out int parentProcessId)
    {
        pipeName = string.Empty;
        parentProcessId = 0;
        if (args.Length != 5 || args[0] != expectedCommand || args[1] != "--pipe" ||
            args[3] != "--parent-pid") return false;
        pipeName = args[2];
        var processId = args[4];
        return pipeName.Length == 48 && pipeName.StartsWith("whisperdesk-vad-", StringComparison.Ordinal) &&
            pipeName[16..].All(character => character is (>= '0' and <= '9') or (>= 'a' and <= 'f')) &&
            processId.Length > 0 && processId.All(character => character is >= '0' and <= '9') &&
            int.TryParse(processId, NumberStyles.None, CultureInfo.InvariantCulture, out parentProcessId) &&
            parentProcessId > 0;
    }

    private static DiagnosticEnvelope Failed(Exception exception)
    {
        var errors = new List<DiagnosticError>(MaximumExceptionCount);
        Exception? current = exception;
        while (current is not null && errors.Count < MaximumExceptionCount)
        {
            var target = current.TargetSite;
            errors.Add(new(
                BoundedName(current.GetType().FullName, MaximumTypeNameLength),
                current.HResult,
                BoundedName(target?.DeclaringType?.FullName, MaximumTypeNameLength),
                BoundedName(target?.Name, MaximumMethodNameLength),
                DependencyBasename(current),
                HistoricalIlOffset(current)));
            current = current.InnerException;
        }
        return new(2, "failed", errors, current is not null);
    }

    private static int? HistoricalIlOffset(Exception exception)
    {
        try
        {
            var frame = new StackTrace(exception, false).GetFrame(0);
            var method = frame?.GetMethod();
            if (method?.DeclaringType?.FullName != "WhisperDesk.VadHost.PrivateVadRuntime" ||
                method.Name != "OpenSession" ||
                method.Module.Assembly.GetName().Name != "WhisperDesk.VadHost") return null;
            var offset = frame!.GetILOffset();
            return offset is >= 0 and < 689 ? offset : null;
        }
        catch
        {
            // Optional metadata must not suppress the original failure envelope.
            return null;
        }
    }

    private static byte[] SerializeEnvelope(DiagnosticEnvelope envelope)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(envelope);
        if (body.Length is > 0 and <= MaximumFrameBytes) return body;
        for (var count = envelope.Errors.Count - 1; count >= 1; count--)
        {
            var bounded = new DiagnosticEnvelope(envelope.Schema, envelope.Status,
                envelope.Errors.Take(count).ToArray(), true);
            body = JsonSerializer.SerializeToUtf8Bytes(bounded);
            if (body.Length is > 0 and <= MaximumFrameBytes) return body;
        }
        throw new InvalidOperationException();
    }

    private static void CheckSchema()
    {
        var ready = new DiagnosticEnvelope(2, "ready", [], false);
        var readyDirect = JsonSerializer.SerializeToUtf8Bytes(ready);
        var readyBody = SerializeEnvelope(ready);
        Require(readyBody.AsSpan().SequenceEqual(readyDirect));
        CheckEnvelope(readyBody, "ready", false, 0, null);

        var shortOuter = new DiagnosticError("System.InvalidOperationException", -2146233079,
            "WhisperDesk.VadHost.PrivateVadRuntime", "OpenSession", null, 688);
        var shortFailure = new DiagnosticEnvelope(2, "failed", [shortOuter], false);
        var shortDirect = JsonSerializer.SerializeToUtf8Bytes(shortFailure);
        var shortBody = SerializeEnvelope(shortFailure);
        Require(shortBody.AsSpan().SequenceEqual(shortDirect));
        CheckEnvelope(shortBody, "failed", false, 1, shortOuter);

        var maximumAscii = Enumerable.Range(0, MaximumExceptionCount).Select(index => new DiagnosticError(
            new string('A', MaximumTypeNameLength), index,
            new string('B', MaximumTypeNameLength), new string('C', MaximumMethodNameLength),
            new string('D', MaximumDependencyNameLength))).ToArray();
        var asciiBody = SerializeEnvelope(new(2, "failed", maximumAscii, false));
        CheckEnvelope(asciiBody, "failed", true, null, maximumAscii[0]);

        var maximumEscaped = Enumerable.Range(0, MaximumExceptionCount).Select(index => new DiagnosticError(
            new string('+', MaximumTypeNameLength), index,
            new string('+', MaximumTypeNameLength), new string('+', MaximumMethodNameLength),
            new string('+', MaximumDependencyNameLength))).ToArray();
        var escapedBody = SerializeEnvelope(new(2, "failed", maximumEscaped, false));
        CheckEnvelope(escapedBody, "failed", true, null, maximumEscaped[0]);

        var countTruncated = Enumerable.Range(0, MaximumExceptionCount).Select(index => new DiagnosticError(
            "Synthetic.Exception" + index, index, "Synthetic.Type", "Method", null)).ToArray();
        var countTruncatedEnvelope = new DiagnosticEnvelope(2, "failed", countTruncated, true);
        var countTruncatedDirect = JsonSerializer.SerializeToUtf8Bytes(countTruncatedEnvelope);
        var countTruncatedBody = SerializeEnvelope(countTruncatedEnvelope);
        Require(countTruncatedBody.AsSpan().SequenceEqual(countTruncatedDirect));
        CheckEnvelope(countTruncatedBody, "failed", true, MaximumExceptionCount, countTruncated[0]);
    }

    private static void CheckEnvelope(byte[] body, string expectedStatus, bool expectedTruncated,
        int? expectedErrorCount, DiagnosticError? expectedOuter)
    {
        Require(body.Length is > 0 and <= MaximumFrameBytes);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        Require(root.EnumerateObject().Select(property => property.Name).Order().SequenceEqual(
            new[] { "Errors", "Schema", "Status", "Truncated" }));
        Require(root.GetProperty("Schema").GetInt32() == 2);
        Require(root.GetProperty("Status").GetString() == expectedStatus);
        var truncated = root.GetProperty("Truncated").GetBoolean();
        Require(truncated == expectedTruncated);
        var errors = root.GetProperty("Errors");
        Require(errors.ValueKind == JsonValueKind.Array);
        var count = errors.GetArrayLength();
        if (expectedStatus == "ready") Require(count == 0 && !truncated);
        else Require(count is >= 1 and <= MaximumExceptionCount);
        if (expectedErrorCount.HasValue) Require(count == expectedErrorCount.Value);
        foreach (var error in errors.EnumerateArray())
        {
            var ilOffset = error.GetProperty("IlOffset");
            if (ilOffset.ValueKind == JsonValueKind.Null) continue;
            Require(ilOffset.ValueKind == JsonValueKind.Number);
            Require(ilOffset.TryGetInt32(out var offset));
            Require(offset is >= 0 and <= 688);
            Require(error.GetProperty("DeclaringType").GetString() ==
                "WhisperDesk.VadHost.PrivateVadRuntime");
            Require(error.GetProperty("Method").GetString() == "OpenSession");
        }
        if (expectedOuter is null) return;
        var outer = errors[0];
        Require(outer.GetProperty("Type").GetString() == expectedOuter.Type);
        Require(outer.GetProperty("HResult").GetInt32() == expectedOuter.HResult);
        Require(outer.GetProperty("DeclaringType").GetString() == expectedOuter.DeclaringType);
        Require(outer.GetProperty("Method").GetString() == expectedOuter.Method);
        var dependency = outer.GetProperty("Dependency");
        if (expectedOuter.Dependency is null) Require(dependency.ValueKind == JsonValueKind.Null);
        else Require(dependency.GetString() == expectedOuter.Dependency);
        var expectedOffset = outer.GetProperty("IlOffset");
        if (expectedOuter.IlOffset is null) Require(expectedOffset.ValueKind == JsonValueKind.Null);
        else Require(expectedOffset.GetInt32() == expectedOuter.IlOffset.Value);
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidOperationException();
    }

    private static string BoundedName(string? value, int maximumLength)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var bounded = value.Length <= maximumLength ? value : value[..maximumLength];
        return new string(bounded.Select(character => char.IsAsciiLetterOrDigit(character) ||
            character is '.' or '+' or '_' or '`' ? character : '_').ToArray());
    }

    private static string? DependencyBasename(Exception exception)
    {
        var fileName = exception switch
        {
            FileNotFoundException missing => missing.FileName,
            FileLoadException load => load.FileName,
            BadImageFormatException image => image.FileName,
            _ => null
        };
        if (string.IsNullOrEmpty(fileName)) return null;
        try
        {
            return BoundedName(Path.GetFileName(fileName), MaximumDependencyNameLength);
        }
        catch
        {
            return null;
        }
    }

    private sealed record DiagnosticEnvelope(int Schema, string Status, IReadOnlyList<DiagnosticError> Errors, bool Truncated);
    private sealed record DiagnosticError(string Type, int HResult, string DeclaringType, string Method,
        string? Dependency, int? IlOffset = null);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint id);
}
