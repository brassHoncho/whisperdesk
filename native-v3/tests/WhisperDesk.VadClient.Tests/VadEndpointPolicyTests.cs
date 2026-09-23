using WhisperDesk.Core;

namespace WhisperDesk.VadClient.Tests;

public sealed class VadEndpointPolicyTests
{
    [Fact]
    public void Default_boundary_requires_five_speech_and_sixty_nine_silence_windows()
    {
        var policy = EligiblePolicy();
        for (var i = 0; i < 5; i++) Assert.Null(policy.Observe(0.5f, 512, (i + 1) * 512L, true));
        for (var i = 0; i < 68; i++) Assert.Null(policy.Observe(0.349f, 512, (6 + i) * 512L, true));

        Assert.Equal(37888L, policy.Observe(0.349f, 512, 37888, true));
        Assert.Null(policy.Observe(0.1f, 512, 38400, true));
    }

    [Fact]
    public void Four_speech_windows_and_initial_silence_never_endpoint()
    {
        var policy = EligiblePolicy();
        for (var i = 0; i < 20; i++) Assert.Null(policy.Observe(0.1f, 512, (i + 1) * 512L, true));
        for (var i = 0; i < 4; i++) Assert.Null(policy.Observe(0.9f, 512, (21 + i) * 512L, true));
        for (var i = 0; i < 80; i++) Assert.Null(policy.Observe(0.1f, 512, (25 + i) * 512L, true));
    }

    [Fact]
    public void Ambiguous_probability_breaks_trailing_silence_but_half_is_speech_and_point35_is_not_silence()
    {
        var policy = EligiblePolicy();
        for (var i = 0; i < 5; i++) policy.Observe(0.5f, 512, (i + 1) * 512L, true);
        for (var i = 0; i < 40; i++) Assert.Null(policy.Observe(0.34f, 512, (6 + i) * 512L, true));
        Assert.Null(policy.Observe(0.4f, 512, 23552, true));
        for (var i = 0; i < 68; i++) Assert.Null(policy.Observe(0.34f, 512, 24064 + i * 512L, true));
        Assert.Null(policy.Observe(0.35f, 512, 58880, true));
        for (var i = 0; i < 68; i++) Assert.Null(policy.Observe(0.34f, 512, 59392 + i * 512L, true));
        Assert.NotNull(policy.Observe(0.34f, 512, 94208, true));
    }

    [Theory]
    [InlineData(RecordingOrigin.Manual)]
    [InlineData(RecordingOrigin.Hold)]
    [InlineData((RecordingOrigin)999)]
    public void Ineligible_origins_never_publish(RecordingOrigin origin)
    {
        var policy = new VadEndpointPolicy(new RecorderVadOptions(autoStop: true), origin);
        Feed(policy, 5, 0.9f);
        Assert.All(Feed(policy, 100, 0.1f), Assert.Null);
    }

    [Theory]
    [InlineData(false, RecordingOrigin.Button)]
    [InlineData(true, RecordingOrigin.Manual)]
    [InlineData(true, RecordingOrigin.Hold)]
    public void Endpoint_ineligibility_does_not_hide_sustained_speech_evidence(bool autoStop, RecordingOrigin origin)
    {
        var policy = new VadEndpointPolicy(new RecorderVadOptions(autoStop: autoStop), origin);

        Feed(policy, 5, 0.5f);

        Assert.True(policy.SustainedSpeech);
        Assert.All(Feed(policy, 100, 0.1f), Assert.Null);
    }

    [Fact]
    public void Disabled_auto_stop_and_incomplete_model_coverage_never_publish()
    {
        foreach (var options in new[] { RecorderVadOptions.Disabled, new RecorderVadOptions(autoStop: false) })
        {
            var policy = new VadEndpointPolicy(options, RecordingOrigin.Button);
            Feed(policy, 5, 0.9f);
            Assert.All(Feed(policy, 100, 0.1f), Assert.Null);
        }
        var degraded = EligiblePolicy();
        Feed(degraded, 5, 0.9f);
        for (var i = 0; i < 100; i++) Assert.Null(degraded.Observe(0.1f, 512, (i + 6) * 512L, false));
    }

    [Theory]
    [InlineData(200, 7)]
    [InlineData(10000, 313)]
    public void Accepted_configuration_boundaries_drive_real_sample_duration(int milliseconds, int silenceWindows)
    {
        var policy = new VadEndpointPolicy(new RecorderVadOptions(autoStop: true, trailingSilenceMs: milliseconds), RecordingOrigin.Toggle);
        Feed(policy, 5, 0.9f);
        for (var i = 0; i < silenceWindows - 1; i++) Assert.Null(policy.Observe(0.1f, 512, (i + 6) * 512L, true));
        Assert.NotNull(policy.Observe(0.1f, 512, (silenceWindows + 5) * 512L, true));
    }

    private static VadEndpointPolicy EligiblePolicy() =>
        new(new RecorderVadOptions(autoStop: true), RecordingOrigin.Button);

    private static IReadOnlyList<long?> Feed(VadEndpointPolicy policy, int count, float probability)
    {
        var results = new List<long?>();
        for (var i = 0; i < count; i++) results.Add(policy.Observe(probability, 512, (i + 1) * 512L, true));
        return results;
    }
}
