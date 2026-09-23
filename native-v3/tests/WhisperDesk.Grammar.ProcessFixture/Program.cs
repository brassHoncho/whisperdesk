using System.Text;
using System.Text.Json;

if (args.Length != 2 || args[0] != "--stdio" || !args[1].StartsWith("--scenario=", StringComparison.Ordinal))
    return 64;
var scenario = args[1]["--scenario=".Length..];
if (scenario is not ("normal" or "malformed-json" or "blocked-diagnostics" or "stderr-flood"))
    return 65;

var input = Console.OpenStandardInput();
var output = Console.OpenStandardOutput();
var privateRoot = Environment.GetEnvironmentVariable("WHISPERDESK_GRAMMAR_PRIVATE_ROOT");
if (string.IsNullOrWhiteSpace(privateRoot) || !Path.IsPathFullyQualified(privateRoot) ||
    !string.Equals(Path.GetFullPath(privateRoot), Path.GetFullPath(Environment.CurrentDirectory), StringComparison.OrdinalIgnoreCase))
    return 66;
if (scenario == "stderr-flood") await Console.Error.WriteAsync(new string('x', 1_048_577));

string? openedText = null;
string? openedUri = null;
var configurationPulls = 0;
var nextConfigurationId = 100L;
long? pendingDocumentConfiguration = null;
var useNullConfigurationFields = scenario != "normal";
while (true)
{
    var body = await ReadFrameAsync(input);
    if (body is null) return 0;
    using var message = JsonDocument.Parse(body);
    var root = message.RootElement;
    var method = root.TryGetProperty("method", out var methodElement) ? methodElement.GetString() : null;
    if (method == "shutdown")
    {
        await File.WriteAllTextAsync(Path.Combine(privateRoot, "shutdown-observed"), "1");
        return 67;
    }
    if (method == "initialize")
    {
        var id = root.GetProperty("id").GetInt64();
        await WriteAsync(output, new { jsonrpc = "2.0", id, result = new { capabilities = new { positionEncoding = "utf-16" } } });
    }
    else if (method == "initialized")
    {
        await WriteIgnoredNotification(output, "window/logMessage");
        await WriteConfigurationRequest(output, nextConfigurationId++, useNullConfigurationFields);
    }
    else if (method == "textDocument/didOpen")
    {
        var document = root.GetProperty("params").GetProperty("textDocument");
        openedText = document.GetProperty("text").GetString();
        openedUri = document.GetProperty("uri").GetString();
        await WriteIgnoredNotification(output, "$/progress");
        pendingDocumentConfiguration = nextConfigurationId++;
        await WriteConfigurationRequest(output, pendingDocumentConfiguration.Value, useNullConfigurationFields);
    }
    else if (method == "textDocument/codeAction")
    {
        var id = root.GetProperty("id").GetInt64();
        var diagnostic = root.GetProperty("params").GetProperty("context").GetProperty("diagnostics")[0];
        var code = diagnostic.GetProperty("code").GetString();
        var range = diagnostic.GetProperty("range");
        var replacement = code switch
        {
            "SpellCheck" => "the",
            "RepeatedWords" => "the ",
            "Capitalization" => "I",
            "AuxiliaryVerb" => "have",
            "VerbForm" => "gone",
            "ActionExact" => "x",
            _ => "",
        };
        var edit = new { range = JsonSerializer.Deserialize<object>(range.GetRawText()), newText = replacement };
        var targetUri = code == "HostileUri" ? "file:///foreign.md" : openedUri!;
        var changes = new Dictionary<string, object[]> { [targetUri] = [edit] };
        var action = new Dictionary<string, object?>
        {
            ["title"] = "Apply correction",
            ["kind"] = "quickfix",
            ["edit"] = new { changes },
        };
        if (openedText == "fixture-stat-command-exact")
            action["command"] = new { title = "Record lint statistic", command = "HarperRecordLint", arguments = new[] { "synthetic-statistic" } };
        else if (openedText == "fixture-stat-command-unknown")
            action["command"] = new { title = "Unknown command", command = "other.command", arguments = Array.Empty<object>() };
        else if (openedText == "fixture-stat-command-malformed")
            action["command"] = "malformed-command-metadata";
        var validAction = new Dictionary<string, object?>(action);
        validAction.Remove("command");
        if (openedText is "fixture-stat-command-unknown" or "fixture-stat-command-malformed")
            action["edit"] = new { changes = new Dictionary<string, object[]> { [targetUri] = [new { range = JsonSerializer.Deserialize<object>(range.GetRawText()), newText = "unsafe" }] } };
        var actions = openedText is "fixture-stat-command-unknown" or "fixture-stat-command-malformed"
            ? new[] { action, validAction }
            : new[] { action };
        await WriteIgnoredNotification(output, "window/logMessage");
        await WriteAsync(output, new { jsonrpc = "2.0", method = "textDocument/publishDiagnostics", @params = new { uri = "file:///foreign.md", version = 1, diagnostics = Array.Empty<object>() } });
        if (code == "ActionOverflow")
            await WriteAsync(output, Enumerable.Range(0, 17).Select(_ => action).ToArray(), id);
        else if (code == "ActionExact")
            await WriteAsync(output, (openedText is "fixture-stat-command-unknown" or "fixture-stat-command-malformed"
                ? actions
                : Enumerable.Range(0, 16).Select(_ => action).ToArray()), id);
        else
            await WriteAsync(output, actions, id);
        if (openedText == "fixture-duplicate-after-action")
            await WriteDiagnosticsPublication(output, openedUri!, new[] { Diagnostic("RepeatedWords", 0, 1) });
    }
    else if (method == "textDocument/didClose")
    {
        var closedText = openedText;
        if (closedText != "fixture-close-timeout")
        {
            var closeDiagnostics = closedText == "fixture-close-nonempty"
                ? new object[] { Diagnostic("RepeatedWords", 0, 1) }
                : Array.Empty<object>();
            if (closedText == "fixture-absent-version")
                await WriteAsync(output, new { jsonrpc = "2.0", method = "textDocument/publishDiagnostics", @params = new { uri = openedUri!, diagnostics = closeDiagnostics } });
            else
                await WriteDiagnosticsPublication(output, openedUri!, closeDiagnostics, null);
            if (closedText == "fixture-close-duplicate")
                await WriteDiagnosticsPublication(output, openedUri!, Array.Empty<object>(), null);
        }
        openedText = null; openedUri = null;
        await WriteIgnoredNotification(output, "window/logMessage");
        if (closedText == "fixture-idle-unexpected-id") await WriteAsync(output, new { unexpected = true }, 999);
    }
    else if (root.TryGetProperty("id", out var responseId) && responseId.ValueKind == JsonValueKind.Number &&
             (responseId.GetInt64() == 100 || responseId.GetInt64() == pendingDocumentConfiguration))
    {
        ValidateConfiguration(root.GetProperty("result"), privateRoot);
        configurationPulls++;
        if (responseId.GetInt64() != 100)
        {
            pendingDocumentConfiguration = null;
            if (scenario == "blocked-diagnostics") continue;
            if (scenario == "malformed-json")
            {
                var malformed = Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"method\":");
                await output.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {malformed.Length}\r\n\r\n"));
                await output.WriteAsync(malformed);
                await output.FlushAsync();
                continue;
            }
            if (openedText == "fixture-malformed-utf8")
            {
                await WriteRawAsync(output, new byte[] { 0xff });
                continue;
            }
            if (openedText == "fixture-duplicate-length")
            {
                var raw = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", method = "textDocument/publishDiagnostics", @params = new { uri = openedUri, version = 1, diagnostics = Array.Empty<object>() } });
                await output.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {raw.Length}\r\nContent-Length: {raw.Length}\r\n\r\n"));
                await output.WriteAsync(raw); await output.FlushAsync(); continue;
            }
            if (openedText == "fixture-duplicate-json")
            {
                var raw = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"method\":\"textDocument/publishDiagnostics\",\"method\":\"x\",\"params\":{{\"uri\":\"{openedUri}\",\"version\":1,\"diagnostics\":[]}}}}");
                await WriteRawAsync(output, raw); continue;
            }
            if (openedText == "fixture-partial-eof")
            {
                await output.WriteAsync(Encoding.ASCII.GetBytes("Content-Length: 100\r\n\r\n{}"));
                await output.FlushAsync(); return 0;
            }
            if (openedText == "fixture-unexpected-id")
            {
                await WriteAsync(output, new { unexpected = true }, 999); continue;
            }
            if (openedText == "fixture-config-flood")
            {
                await WriteAsync(output, new { jsonrpc = "2.0", id = 202L, method = "workspace/configuration", @params = new { items = Enumerable.Range(0, 9).Select(_ => new { scopeUri = (string?)null, section = (string?)null }).ToArray() } });
                continue;
            }
            if (openedText == "fixture-apply-edit")
            {
                await WriteAsync(output, new { jsonrpc = "2.0", id = 200L, method = "workspace/applyEdit", @params = new { edit = new { } } });
                continue;
            }
            if (openedText == "fixture-execute-command")
            {
                await WriteAsync(output, new { jsonrpc = "2.0", id = 201L, method = "workspace/executeCommand", @params = new { command = "forbidden" } });
                continue;
            }
            await WriteDiagnostics(output, openedUri!, openedText!);
        }
    }
    else if (root.TryGetProperty("id", out responseId) && responseId.ValueKind == JsonValueKind.Number &&
             responseId.GetInt64() is 200 or 201)
    {
        var id = responseId.GetInt64();
        if (id == 200 && (!root.TryGetProperty("result", out var applied) || applied.GetProperty("applied").GetBoolean())) return 68;
        if (id == 201 && !root.TryGetProperty("error", out _)) return 69;
        await WriteDiagnostics(output, openedUri!, openedText!);
    }
}

static async Task WriteConfigurationRequest(Stream output, long id, bool includeNullFields)
{
    object item = includeNullFields ? new { scopeUri = (string?)null, section = (string?)null } : new { };
    await WriteAsync(output, new { jsonrpc = "2.0", id, method = "workspace/configuration", @params = new { items = new[] { item } } });
}

static async Task WriteIgnoredNotification(Stream output, string method) =>
    await WriteAsync(output, new { jsonrpc = "2.0", method, @params = new { value = "discarded" } });

static void ValidateConfiguration(JsonElement result, string privateRoot)
{
    if (result.ValueKind != JsonValueKind.Array || result.GetArrayLength() != 1) throw new InvalidDataException();
    var config = result[0].GetProperty("harper-ls");
    foreach (var key in new[] { "userDictPath", "workspaceDictPath", "fileDictPath", "ignoredLintsPath" })
    {
        var path = config.GetProperty(key).GetString()!;
        if (!Path.IsPathFullyQualified(path) || !Path.GetFullPath(path).StartsWith(Path.GetFullPath(privateRoot), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
    }
    if (config.TryGetProperty("statsPath", out _)) throw new InvalidDataException();
}

static async Task WriteDiagnostics(Stream output, string uri, string text)
{
    var diagnostics = new List<object>();
    if (text == "fixture-wrong-uri")
        await WriteAsync(output, new { jsonrpc = "2.0", method = "textDocument/publishDiagnostics", @params = new { uri = "file:///foreign.md", version = 1, diagnostics = Array.Empty<object>() } });
    if (text == "teh cat") diagnostics.Add(Diagnostic("SpellCheck", 0, 3));
    else if (text == "the the cat") diagnostics.Add(Diagnostic("RepeatedWords", 0, 8));
    else if (text == "i has went")
    {
        diagnostics.Add(Diagnostic("Capitalization", 0, 1));
        diagnostics.Add(Diagnostic("AuxiliaryVerb", 2, 5));
        diagnostics.Add(Diagnostic("VerbForm", 6, 10));
    }
    else if (text == "fixture-hostile-edit") diagnostics.Add(Diagnostic("HostileUri", 0, 1));
    else if (text == "fixture-actions-overflow") diagnostics.Add(Diagnostic("ActionOverflow", 0, 1));
    else if (text == "fixture-diagnostics-overflow")
        diagnostics.AddRange(Enumerable.Range(0, 65).Select(_ => Diagnostic("RepeatedWords", 0, 1)));
    else if (text == "fixture-diagnostics-exact")
        diagnostics.AddRange(Enumerable.Range(0, 64).Select(_ => Diagnostic("SpellCheck", 0, 1)));
    else if (text is "fixture-actions-exact" or "fixture-stat-command-exact" or "fixture-stat-command-unknown" or "fixture-stat-command-malformed")
        diagnostics.Add(Diagnostic("ActionExact", 0, 1));
    else if (text == "fixture-duplicate-diagnostics") diagnostics.Add(Diagnostic("RepeatedWords", 0, 1));
    else if (text == "fixture-duplicate-after-action") diagnostics.Add(Diagnostic("RepeatedWords", 0, 1));
    int? version = text == "fixture-wrong-version" ? 2 : text == "fixture-null-version" ? null : 1;
    if (text == "fixture-absent-version")
        await WriteAsync(output, new { jsonrpc = "2.0", method = "textDocument/publishDiagnostics", @params = new { uri, diagnostics } });
    else
        await WriteDiagnosticsPublication(output, uri, diagnostics, version);
    if (text == "fixture-duplicate-diagnostics")
        await WriteDiagnosticsPublication(output, uri, diagnostics);
    if (text == "fixture-duplicate-empty-diagnostics")
        await WriteDiagnosticsPublication(output, uri, diagnostics);
}

static async Task WriteDiagnosticsPublication(Stream output, string uri, IEnumerable<object> diagnostics, int? version = 1) =>
    await WriteAsync(output, new { jsonrpc = "2.0", method = "textDocument/publishDiagnostics", @params = new { uri, version, diagnostics } });

static object Diagnostic(string code, int start, int end) => new
{
    range = new { start = new { line = 0, character = start }, end = new { line = 0, character = end } },
    severity = 2, code, source = "harper-ls", message = "redacted fixture diagnostic",
};

static async Task WriteAsync(Stream output, object value, long? id = null)
{
    object payload = id is null ? value : new { jsonrpc = "2.0", id = id.Value, result = value };
    var body = JsonSerializer.SerializeToUtf8Bytes(payload);
    await output.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"));
    await output.WriteAsync(body);
    await output.FlushAsync();
}

static async Task WriteRawAsync(Stream output, byte[] body)
{
    await output.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"));
    await output.WriteAsync(body);
    await output.FlushAsync();
}

static async Task<byte[]?> ReadFrameAsync(Stream input)
{
    var header = new List<byte>();
    while (header.Count < 4096)
    {
        var value = input.ReadByte();
        if (value < 0) return header.Count == 0 ? null : throw new EndOfStreamException();
        header.Add((byte)value);
        var count = header.Count;
        if (count >= 4 && header[count - 4] == '\r' && header[count - 3] == '\n' && header[count - 2] == '\r' && header[count - 1] == '\n') break;
    }
    var text = Encoding.ASCII.GetString(header.ToArray());
    var lengthLine = text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Single(line => line.StartsWith("Content-Length: ", StringComparison.OrdinalIgnoreCase));
    var length = int.Parse(lengthLine["Content-Length: ".Length..]);
    var body = new byte[length];
    await input.ReadExactlyAsync(body);
    return body;
}
