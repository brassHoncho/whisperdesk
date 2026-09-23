using System.Text.Json;
using System.Text.Json.Nodes;
using System.Numerics;
using WhisperDesk.Core;
using WhisperDesk.AsrMeasure;

namespace WhisperDesk.AsrMeasure.Tests;

public sealed class OwnedProcessResourceEvidenceTests
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    internal static OwnedProcessResourceSample Sample(long tick, ulong kernel = 0, ulong user = 0, ulong working = 1000, ulong commit = 2000, ulong peak = 9000) =>
        new(new("ok", tick, tick, kernel, user), new("ok", tick, tick, working, peak, commit));
    internal static OwnedProcessResourceObservation Native(Guid? session = null) => new(session ?? Guid.NewGuid(), Guid.NewGuid(), "native_host", 1000,
        Sample(0), Sample(1000, working: 1500, commit: 2500), Sample(2000, 10_000_000, 10_000_000), Sample(3000), Sample(4000, 10_000_000), null);
    internal static ItemMeasurement Row(OwnedProcessResourceObservation raw)
    {
        var load = raw.ProcessKind == "native_host" ? NativeLoadEvidence.Capture(new(raw.SessionId, 100, 117, 1000, false), raw.SessionId) : NativeLoadEvidence.Unavailable("unsupported_provider_signal");
        return PrivateRunWriter.NotAttempted("one") with { SessionId = raw.SessionId, ReasonCode = "provider_failed", ProviderId = raw.ProcessKind == "native_host" ? "nemo-streaming" : "whisper.cpp",
            LifecycleDetail = raw.ProcessKind == "native_host" ? "fresh-provider" : "fresh-process", NativeLoad = load, OwnedProcessResources = OwnedProcessResourceEvidence.Capture(raw, raw.SessionId, raw.ProcessKind == "native_host", load) };
    }

    [Fact]
    public void ExactCpuIsOneCoreUnclampedAndMemoryLabelsStayDistinct()
    {
        var raw = Native(); var derived = OwnedProcessResourceEvidence.Derive(raw);
        Assert.Equal("20000000", derived.Load.Cpu100ns); Assert.Equal(new ResourceRational("1", "1"), derived.Load.WallSeconds);
        Assert.Equal(new ResourceRational("200", "1"), derived.Load.OneCorePercent);
        Assert.Equal(new ResourceRational("0", "1"), derived.Startup.OneCorePercent);
        Assert.Equal("-500", derived.LoadWorkingSetDeltaBytes); Assert.Equal("-500", derived.LoadPrivateCommitDeltaBytes);
        Assert.Equal(1500UL, derived.BoundaryMaxWorkingSetBytes); Assert.Equal(2500UL, derived.BoundaryMaxPrivateCommitBytes); Assert.Equal(9000UL, derived.LifetimePeakWorkingSetBytes);
        Assert.Equal("unsupported_boundary", derived.CliLifetime.Eligibility);
        var row = Row(raw); OwnedProcessResourceEvidence.Validate(row.OwnedProcessResources!, row);
    }

    [Theory]
    [InlineData("missing", "endpoint_missing")][InlineData("zero", "clock_order_invalid")]
    [InlineData("frequency", "clock_order_invalid")][InlineData("reverse", "clock_order_invalid")]
    [InlineData("overlap", "clock_order_invalid")][InlineData("kernel", "counter_rollback")][InlineData("user", "counter_rollback")]
    [InlineData("failed", "query_failed")][InlineData("handle", "query_failed")]
    public void CpuInvalidityPrecedenceRetainsRawEvidence(string defect, string reason)
    {
        var raw = Native(); var begin = Sample(1000, 10, 20); var end = Sample(2000, 20, 30);
        raw = raw with { BeforeLoad = begin, AfterLoad = end };
        raw = defect switch
        {
            "missing" => raw with { BeforeLoad = null }, "zero" => raw with { AfterLoad = end with { Cpu = end.Cpu with { BeginTicks = 1000 } } },
            "frequency" => raw with { TimestampFrequency = -1 }, "reverse" => raw with { AfterLoad = end with { Cpu = end.Cpu with { EndTicks = 1999 } } },
            "overlap" => raw with { BeforeLoad = begin with { Cpu = begin.Cpu with { EndTicks = 2001 } } },
            "kernel" => raw with { AfterLoad = end with { Cpu = end.Cpu with { Kernel100ns = 9, User100ns = 1000 } } },
            "user" => raw with { AfterLoad = end with { Cpu = end.Cpu with { Kernel100ns = 1000, User100ns = 19 } } },
            "failed" => raw with { TimestampFrequency = -1, BeforeLoad = begin with { Cpu = new("query_failed", 5, 4, null, null) } },
            "handle" => raw with { BeforeLoad = begin with { Cpu = new("handle_unavailable", null, null, null, null) } }, _ => raw
        };
        var evidence = Row(raw).OwnedProcessResources!; Assert.Same(raw, evidence.Observation); Assert.Equal(reason, evidence.Derived!.Load.Eligibility); Assert.Null(evidence.Derived.Load.Cpu100ns);
        OwnedProcessResourceEvidence.Validate(evidence, Row(raw));
    }

    [Fact]
    public void BigIntegerWideningHandlesExtremaAndFrequencyThreeWithoutDecimalLoss()
    {
        var raw = Native() with { TimestampFrequency = 3, BeforeLoad = Sample(long.MinValue), AfterLoad = Sample(long.MaxValue, ulong.MaxValue, ulong.MaxValue) };
        var derived = OwnedProcessResourceEvidence.Derive(raw); var cpu = (BigInteger)ulong.MaxValue * 2; var ticks = (BigInteger)long.MaxValue - long.MinValue;
        Assert.Equal(cpu.ToString(), derived.Load.Cpu100ns); Assert.Equal(ResourceRational.Create(ticks, 3), derived.Load.WallSeconds);
        Assert.Equal(ResourceRational.Create(cpu * 3 * 100, 10_000_000 * ticks), derived.Load.OneCorePercent);
        var third = OwnedProcessResourceEvidence.Derive(raw with { BeforeLoad = Sample(0), AfterLoad = Sample(1, 1, 0) });
        Assert.Equal(new ResourceRational("1", "3"), third.Load.WallSeconds); Assert.Equal(new ResourceRational("3", "100000"), third.Load.OneCorePercent);
    }

    [Fact]
    public void EmptyMaximaAndNativeRequestNeverSubstituteExitForSettlement()
    {
        var raw = new OwnedProcessResourceObservation(Guid.NewGuid(), Guid.NewGuid(), "native_host", 1000, null, null, null, null, null, null);
        var derived = OwnedProcessResourceEvidence.Derive(raw); Assert.Null(derived.BoundaryMaxWorkingSetBytes); Assert.Null(derived.BoundaryMaxPrivateCommitBytes); Assert.Null(derived.LifetimePeakWorkingSetBytes);
        var noSettle = Native() with { Settled = null, ExitObserved = Sample(5000, ulong.MaxValue, ulong.MaxValue) };
        Assert.Equal("endpoint_missing", OwnedProcessResourceEvidence.Derive(noSettle).Request.Eligibility);
        var cli = raw with { ProcessKind = "cli_child", CreatedSuspended = Sample(0), ExitObserved = Sample(1000, 20_000_000) };
        Assert.Equal(new ResourceRational("200", "1"), OwnedProcessResourceEvidence.Derive(cli).CliLifetime.OneCorePercent);
    }

    [Theory]
    [InlineData("cpu")][InlineData("wall")][InlineData("percent")][InlineData("reason")][InlineData("startup")][InlineData("request")][InlineData("cli_lifetime")]
    [InlineData("working")][InlineData("private")][InlineData("peak")][InlineData("delta_working")][InlineData("delta_private")][InlineData("unreduced")]
    public void EntireDerivedObjectMustExactlyRederive(string change)
    {
        var row = Row(Native()); var derived = row.OwnedProcessResources!.Derived!;
        derived = change switch
        {
            "cpu" => derived with { Load = derived.Load with { Cpu100ns = "1" } },
            "wall" => derived with { Load = derived.Load with { WallSeconds = new("2", "1") } },
            "percent" => derived with { Load = derived.Load with { OneCorePercent = new("100", "1") } },
            "reason" => derived with { Load = derived.Load with { Eligibility = "query_failed" } },
            "startup" => derived with { Startup = ResourceCpuInterval.Unavailable("endpoint_missing") },
            "request" => derived with { Request = ResourceCpuInterval.Unavailable("endpoint_missing") },
            "cli_lifetime" => derived with { CliLifetime = ResourceCpuInterval.Unavailable("endpoint_missing") },
            "working" => derived with { BoundaryMaxWorkingSetBytes = 1 }, "private" => derived with { BoundaryMaxPrivateCommitBytes = 1 },
            "peak" => derived with { LifetimePeakWorkingSetBytes = 1 }, "delta_working" => derived with { LoadWorkingSetDeltaBytes = "1" },
            "delta_private" => derived with { LoadPrivateCommitDeltaBytes = "1" },
            "unreduced" => derived with { Load = derived.Load with { WallSeconds = new("2", "2") } }, _ => derived
        };
        var forged = row with { OwnedProcessResources = row.OwnedProcessResources with { Derived = derived } };
        Assert.Throws<PlanValidationException>(() => PrivateRunWriter.SerializeItem(forged, 3));
    }

    [Theory]
    [InlineData("session")][InlineData("generation")][InlineData("kind")][InlineData("query_pair")][InlineData("clock_pair")][InlineData("load")][InlineData("start")][InlineData("cli_boundary")]
    public void RawIdentityQueryPairingAndBoundaryLegalityAreEnforced(string change)
    {
        var row = Row(Native()); var raw = row.OwnedProcessResources!.Observation!;
        raw = change switch
        {
            "session" => raw with { SessionId = Guid.NewGuid() }, "generation" => raw with { ProcessGeneration = null }, "kind" => raw with { ProcessKind = "other" },
            "query_pair" => raw with { BeforeLoad = raw.BeforeLoad! with { Cpu = raw.BeforeLoad.Cpu with { Kernel100ns = null } } },
            "clock_pair" => raw with { BeforeLoad = raw.BeforeLoad! with { Cpu = raw.BeforeLoad.Cpu with { BeginTicks = null } } },
            "start" => raw with { AfterLoad = null }, "cli_boundary" => raw with { ProcessKind = "cli_child" }, _ => raw
        };
        row = row with { OwnedProcessResources = row.OwnedProcessResources with { Observation = raw } };
        if (change == "load") row = row with { NativeLoad = NativeLoadEvidence.Unavailable("observation_missing") };
        Assert.Throws<PlanValidationException>(() => PrivateRunWriter.SerializeItem(row, 3));
    }

    [Theory]
    [InlineData("unknown")][InlineData("duplicate")][InlineData("fraction")][InlineData("exponent")][InlineData("overflow")][InlineData("type")]
    [InlineData("negative")][InlineData("ratio_leading_zero")][InlineData("negative_zero")][InlineData("ratio_size")]
    public void JsonShapeRejectsMalformedNestedObjectsBeforeMaterialization(string change)
    {
        var text = JsonSerializer.Serialize(Row(Native()).OwnedProcessResources, Json);
        text = change switch
        {
            "unknown" => text.Replace("\"kernel_100ns\":0", "\"extra\":0,\"kernel_100ns\":0"),
            "duplicate" => text.Replace("\"kernel_100ns\":0", "\"kernel_100ns\":0,\"kernel_100ns\":0"),
            "fraction" => text.Replace("\"kernel_100ns\":0", "\"kernel_100ns\":0.5"),
            "exponent" => text.Replace("\"kernel_100ns\":0", "\"kernel_100ns\":0e0"),
            "overflow" => text.Replace("\"kernel_100ns\":0", "\"kernel_100ns\":18446744073709551616"),
            "type" => text.Replace("\"kernel_100ns\":0", "\"kernel_100ns\":true"),
            "negative" => text.Replace("\"kernel_100ns\":0", "\"kernel_100ns\":-1"),
            "ratio_leading_zero" => text.Replace("\"numerator\":\"1\"", "\"numerator\":\"01\""),
            "negative_zero" => text.Replace("\"load_working_set_delta_bytes\":\"-500\"", "\"load_working_set_delta_bytes\":\"-0\""),
            "ratio_size" => text.Replace("\"numerator\":\"1\"", "\"numerator\":\"" + new string('1', 129) + "\""), _ => text
        };
        Assert.Throws<PlanValidationException>(() => { using var parsed = StrictJson.Parse(System.Text.Encoding.UTF8.GetBytes(text), 16, "journal_schema_invalid"); OwnedProcessResourceEvidence.ValidateJson(parsed.RootElement); });
    }

    [Fact]
    public void GenerationRulesSpanMissingRowsAndVersionsCannotDiscardResources()
    {
        var first = Row(Native()); var second = Row(Native()) with { Id = "two" };
        second = second with { OwnedProcessResources = second.OwnedProcessResources! with { Observation = second.OwnedProcessResources.Observation! with { ProcessGeneration = first.OwnedProcessResources!.Observation!.ProcessGeneration } } };
        Assert.Throws<PlanValidationException>(() => OwnedProcessResourceEvidence.ValidateLifecycle([first, second]));
        first = first with { LifecycleDetail = "reused-recognizer" }; second = second with { LifecycleDetail = "reused-recognizer" };
        OwnedProcessResourceEvidence.ValidateLifecycle([first, PrivateRunWriter.NotAttempted("missing"), second]);
        Assert.Throws<PlanValidationException>(() => OwnedProcessResourceEvidence.ValidateLifecycle([first, Row(Native()) with { LifecycleDetail = "reused-recognizer" }]));
        foreach (var version in new[] { 1, 2 }) Assert.Throws<PlanValidationException>(() => PrivateRunWriter.SerializeItem(first, version));
        using var json = JsonDocument.Parse(PrivateRunWriter.SerializeItem(first, 3)); var text = json.RootElement.GetProperty("owned_process_resources").GetRawText();
        foreach (var forbidden in new[] { "executable", "model_path", "process_id", "processor_count", "creation_time", "stderr", "transcript" }) Assert.DoesNotContain(forbidden, text);
    }
    [Fact]
    public void V3MissingItemHasExplicitBoundedResources()
    {
        using var json = JsonDocument.Parse(PrivateRunWriter.SerializeItem(PrivateRunWriter.NotAttempted("synthetic"), 3));
        var resource = json.RootElement.GetProperty("owned_process_resources");
        Assert.Equal("not_attempted", resource.GetProperty("availability").GetString());
        Assert.Equal(JsonValueKind.Null, resource.GetProperty("observation").ValueKind);
        Assert.Equal(JsonValueKind.Null, resource.GetProperty("derived").ValueKind);
    }
}
