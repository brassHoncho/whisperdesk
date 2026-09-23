using System.Security.Cryptography;
using System.Text;

namespace WhisperDesk.AsrMeasure.Tests;

public sealed class RunPlanTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "AsrMeasurePlan", Guid.NewGuid().ToString("N"));
    public RunPlanTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    [Fact]
    public void MetadataValidationAcceptsTheFrozenExactSchemaWithoutReadingPayloads()
    {
        var fixture = PlanFixture.Create(_root);
        var validated = RunPlanLoader.ValidateMetadata(fixture.PlanPath);
        Assert.Equal("native-streaming", validated.Plan.Adapter);
        Assert.Single(validated.Corpus);
        Assert.Equal("payload_verification_pending", validated.ReadinessCode);
        Assert.False(Directory.Exists(fixture.Output));
    }

    [Theory]
    [InlineData("\"unexpected\":true,")]
    [InlineData("\"schema_version\":1,")]
    public void DuplicateOrUnknownRootKeyIsRejected(string insertion)
    {
        var fixture = PlanFixture.Create(_root, insertion);
        var error = Assert.Throws<PlanValidationException>(() => RunPlanLoader.ValidateMetadata(fixture.PlanPath));
        Assert.Equal("plan_schema_invalid", error.ReasonCode);
        Assert.DoesNotContain(fixture.PlanPath, error.Message);
    }

    [Fact]
    public void CliWarmCombinationIsRejected()
    {
        var fixture = PlanFixture.Create(_root, adapter: "whisper-cpp-cli", mode: "file-batch-v1", lifetime: "reused-recognizer-v1");
        var error = Assert.Throws<PlanValidationException>(() => RunPlanLoader.ValidateMetadata(fixture.PlanPath));
        Assert.Equal("plan_combination_invalid", error.ReasonCode);
    }

    [Fact]
    public void CorpusAndAnnotationIdentityMustMatch()
    {
        var fixture = PlanFixture.Create(_root);
        File.AppendAllText(fixture.CorpusPath, " ");
        var error = Assert.Throws<PlanValidationException>(() => RunPlanLoader.ValidateMetadata(fixture.PlanPath));
        Assert.Equal("corpus_hash_mismatch", error.ReasonCode);
    }

    [Fact]
    public void OptionalUtf8BomIsAccepted()
    {
        var fixture=PlanFixture.Create(_root); var bytes=File.ReadAllBytes(fixture.PlanPath); File.WriteAllBytes(fixture.PlanPath,new byte[]{0xef,0xbb,0xbf}.Concat(bytes).ToArray());
        Assert.Equal("native-streaming",RunPlanLoader.ValidateMetadata(fixture.PlanPath).Plan.Adapter);
    }

    [Fact]
    public void InvalidCorpusUtf8IsRejected()
    {
        var fixture = PlanFixture.Create(_root);
        var bytes = File.ReadAllBytes(fixture.CorpusPath).Concat(new byte[] { 0xff }).ToArray();
        File.WriteAllBytes(fixture.CorpusPath, bytes);
        File.WriteAllText(fixture.PlanPath, File.ReadAllText(fixture.PlanPath).Replace(
            System.Text.RegularExpressions.Regex.Match(File.ReadAllText(fixture.PlanPath), "(?<=\\\"corpus\\\":\\{\\\"path\\\":\\\"[^\\\"]+\\\",\\\"sha256\\\":\\\")[0-9a-f]{64}").Value,
            PlanFixture.Hash(fixture.CorpusPath)), new UTF8Encoding(false));
        Assert.Equal("corpus_schema_invalid", Assert.Throws<PlanValidationException>(() => RunPlanLoader.ValidateMetadata(fixture.PlanPath)).ReasonCode);
    }

    [Theory]
    [InlineData("\"thread_count\":0", "\"thread_count\":true", "plan_schema_invalid")]
    [InlineData("\"max_feed_lateness_ms\":1.25", "\"max_feed_lateness_ms\":1.1234567", "plan_schema_invalid")]
    [InlineData("\"language\":\"en\"", "\"extra\":1,\"language\":\"en\"", "plan_schema_invalid")]
    public void NestedSchemaAndNumericTypesAreStrict(string from,string to,string reason)
    {
        var fixture=PlanFixture.Create(_root); File.WriteAllText(fixture.PlanPath,File.ReadAllText(fixture.PlanPath).Replace(from,to),new UTF8Encoding(false));
        Assert.Equal(reason,Assert.Throws<PlanValidationException>(()=>RunPlanLoader.ValidateMetadata(fixture.PlanPath)).ReasonCode);
    }

    [Fact]
    public void ExistingOutputIsRejected()
    {
        var fixture=PlanFixture.Create(_root); Directory.CreateDirectory(fixture.Output);
        Assert.Equal("output_collision",Assert.Throws<PlanValidationException>(()=>RunPlanLoader.ValidateMetadata(fixture.PlanPath)).ReasonCode);
    }

    [Fact]
    public void ManifestPathsCollideCaseInsensitively()
    {
        var fixture=PlanFixture.Create(_root); var parsed=RunPlanLoader.ValidateMetadata(fixture.PlanPath); var manifest=parsed.Plan.Runtime.ManifestPath; var oldHash=parsed.Plan.Runtime.ManifestSha256;
        var json=File.ReadAllText(manifest); var duplicate=",{\"path\":\"HOST.EXE\",\"bytes\":1,\"sha256\":\""+PlanFixture.Hash(Path.Combine(parsed.Plan.Runtime.Root,"host.exe"))+"\",\"role\":\"runtime\"}"; json=json.Replace("]}",duplicate+"]}"); File.WriteAllText(manifest,json,new UTF8Encoding(false));
        File.WriteAllText(fixture.PlanPath,File.ReadAllText(fixture.PlanPath).Replace(oldHash,PlanFixture.Hash(manifest)),new UTF8Encoding(false));
        Assert.Equal("runtime_manifest_duplicate_path",Assert.Throws<PlanValidationException>(()=>RunPlanLoader.ValidateMetadata(fixture.PlanPath)).ReasonCode);
    }
}

internal sealed record PlanFixture(string PlanPath, string CorpusPath, string AudioPath, string Output)
{
    internal static PlanFixture Create(string root, string insertion = "", string adapter = "native-streaming", string mode = "streamed-realtime-v1", string lifetime = "fresh-request-v1")
    {
        var folder = Path.Combine(root, Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder);
        var corpus = Path.Combine(folder, "corpus.jsonl"); var audio = Path.Combine(folder, "audio.wav");
        WriteWav(audio, 1600); var audioHash = Hash(audio);
        File.WriteAllText(corpus, "{\"id\":\"one\",\"audio_path\":\"audio.wav\",\"reference\":\"hello\",\"category\":\"short\",\"consent\":true,\"sha256\":\"" + audioHash + "\"}\n", new UTF8Encoding(false));
        var corpusHash = Hash(corpus);
        var annotations = Path.Combine(folder, "annotations.json");
        File.WriteAllText(annotations, "{\"schema_version\":1,\"corpus_sha256\":\"" + corpusHash + "\",\"revision\":\"r1\",\"items\":[{\"id\":\"one\",\"speech_end_sample\":1200,\"method\":\"manual\",\"review_status\":\"reviewed\"}]}", new UTF8Encoding(false));
        var runtime = Path.Combine(folder, "runtime"); Directory.CreateDirectory(runtime); Directory.CreateDirectory(Path.Combine(runtime, "lib"));
        File.WriteAllBytes(Path.Combine(runtime, "host.exe"), [1]); File.WriteAllBytes(Path.Combine(runtime, "lib", "runtime.dll"), [2]); File.WriteAllBytes(Path.Combine(runtime, "receipt.json"), [3]);
        var manifest = Path.Combine(folder, "manifest.json");
        File.WriteAllText(manifest, "{\"schema_version\":1,\"source_commit\":\"" + new string('a',40) + "\",\"source_tree_sha256\":\"" + new string('b',64) + "\",\"files\":[{\"path\":\"host.exe\",\"bytes\":1,\"sha256\":\"" + Hash(Path.Combine(runtime,"host.exe")) + "\",\"role\":\"executable\"},{\"path\":\"lib/runtime.dll\",\"bytes\":1,\"sha256\":\"" + Hash(Path.Combine(runtime,"lib","runtime.dll")) + "\",\"role\":\"runtime\"},{\"path\":\"receipt.json\",\"bytes\":1,\"sha256\":\"" + Hash(Path.Combine(runtime,"receipt.json")) + "\",\"role\":\"metadata\"}]}", new UTF8Encoding(false));
        var model = Path.Combine(folder, "model.bin"); File.WriteAllBytes(model, Encoding.UTF8.GetBytes("fake-model")); var output = Path.Combine(root, "output-" + Guid.NewGuid().ToString("N"));
        var primerPath = Path.Combine(folder,"primer.wav"); if (lifetime != "fresh-request-v1") WriteWav(primerPath, 800);
        var primer = lifetime == "fresh-request-v1" ? "null" : "{\"audio_path\":\"" + J(primerPath) + "\",\"sha256\":\"" + Hash(primerPath) + "\",\"consent\":true}";
        var runtimeDirectory = adapter == "native-streaming" ? "\"" + J(Path.Combine(runtime,"lib")) + "\"" : "null";
        var plan = Path.Combine(folder, "plan.json");
        var json = "{" + insertion + "\"schema_version\":1,\"adapter\":\""+adapter+"\",\"mode\":\""+mode+"\",\"lifetime\":\""+lifetime+"\",\"corpus\":{\"path\":\""+J(corpus)+"\",\"sha256\":\""+corpusHash+"\",\"version\":\"v1\",\"evaluation_split\":\"held-out\"},\"annotations\":{\"path\":\""+J(annotations)+"\",\"sha256\":\""+Hash(annotations)+"\"},\"runtime\":{\"root\":\""+J(runtime)+"\",\"manifest_path\":\""+J(manifest)+"\",\"manifest_sha256\":\""+Hash(manifest)+"\",\"executable\":\""+J(Path.Combine(runtime,"host.exe"))+"\",\"runtime_directory\":"+runtimeDirectory+",\"archive_label\":\"artifact-1\"},\"model\":{\"path\":\""+J(model)+"\",\"sha256\":\""+Hash(model)+"\",\"bytes\":"+new FileInfo(model).Length+",\"quantization\":\"q4\"},\"machine\":{\"id\":\"machine-a\",\"hardware_tier\":\"tier-a\"},\"provider\":{\"language\":\"en\",\"device\":-1,\"thread_count\":0},\"limits\":{\"item_deadline_ms\":120000,\"teardown_deadline_ms\":5000,\"max_feed_lateness_ms\":1.25,\"max_output_bytes\":16777216},\"output_directory\":\""+J(output)+"\",\"primer\":"+primer+"}";
        File.WriteAllText(plan, json, new UTF8Encoding(false)); return new(plan, corpus, audio, output);
    }
    internal static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
    private static string J(string path) => path.Replace("\\", "\\\\");
    internal static void WriteWav(string path, int samples)
    {
        using var file = File.Create(path); using var w = new BinaryWriter(file, Encoding.ASCII);
        w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + samples * 2); w.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(16000); w.Write(32000); w.Write((short)2); w.Write((short)16); w.Write(Encoding.ASCII.GetBytes("data")); w.Write(samples * 2); for (var i=0;i<samples;i++) w.Write((short)i);
    }
}
