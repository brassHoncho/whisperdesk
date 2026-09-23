using System.Collections.Concurrent;
using System.Reflection;

namespace WhisperDesk.Core.Tests;

public sealed class LocalEditDevelopmentPreviewTests
{
    private const string Hash = "0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f20";
    private const string ApprovedRoot = @"C:\trusted\root";
    private const string ProductionDirectory = ApprovedRoot + @"\production";
    private const string ExecutablePath = ProductionDirectory + @"\WhisperDesk.Edit.exe";
    private const string ModelPath = @"C:\models\Qwen3.5-2B-Q4_K_M.gguf";

    [Fact]
    public async Task Public_create_is_inert_and_uses_the_real_production_provider_path()
    {
        var preview = LocalEditDevelopmentPreview.Create(Descriptor());

        Assert.IsType<LocalEditProvider>(preview.Provider);
        var factory = typeof(LocalEditProvider).GetField("_factory", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(preview.Provider);
        Assert.IsType<WindowsLocalEditPeerFactory>(factory);
        Assert.Equal("LocalEditDevelopmentPreview([redacted])", preview.ToString());

        await preview.DisposeAsync();
    }

    [Fact]
    public async Task Internal_seam_receives_the_exact_fixed_authority_used_by_create()
    {
        LocalEditDeveloperBuild? build = null;
        LocalEditModelSpec? model = null;
        LocalEditProfile? profile = null;
        var provider = new ControlledProvider();
        var preview = LocalEditDevelopmentPreview.CreateForTest(Descriptor(), (actualBuild, actualModel, actualProfile) =>
        {
            build = actualBuild;
            model = actualModel;
            profile = actualProfile;
            return provider;
        });

        Assert.Same(provider, preview.Provider);
        Assert.Same(model, preview.Model);
        Assert.Equal(ExecutablePath, build!.ExecutablePath);
        Assert.Equal(ProductionDirectory, build.WorkingDirectory);
        Assert.Equal(4_709_888, build.ExecutableBytes);
        Assert.Equal("03e3a25f3edd6c068ebebccf4eed81d15996c3994cccd85e131d4e5c13b94486", build.ExecutableSha256);
        Assert.Equal("3178546605ab2008716f8d5737bd8e0c68291e833306506e1b8941b4f72d91da", build.BuildIdentitySha256);
        Assert.Equal(ApprovedRoot, build.ApprovedRootAnchor!.CanonicalDirectoryPath);
        Assert.Equal(7_113_520u, build.ApprovedRootAnchor.VolumeSerialNumber);
        Assert.Equal(22_517_998_137_659_297ul, build.ApprovedRootAnchor.FileIndex);
        Assert.Equal(ModelPath, model!.LocalAbsolutePath);
        Assert.Equal(1_270_808_448, model.ExpectedBytes);
        Assert.Equal("516a5ce4d26131c7e8278b57fa3ee877ca85c98a8a2bbe8ff0fd52aa8cc4322b", model.ExpectedSha256);
        Assert.Equal(LocalEditTemplateProfileId.Qwen35_2B_NoThinking, model.TemplateProfileId);
        Assert.Equal("5266f24da75dc449bd56cbed7addb9c8e4a6a73e", profile!.EnginePin);
        Assert.Equal(build.BuildIdentitySha256, profile.HelperBuildIdentity);
        Assert.Equal(model.ExpectedBytes, profile.ExpectedModelBytes);
        Assert.Equal(model.ExpectedSha256, profile.ModelSha256);
        Assert.Equal("273d8e0e683b885071fb17e08d71e5f2a5ddfb5309756181681de4f5a1822d80", profile.TemplateSha256);
        Assert.Equal(model.TemplateProfileId, profile.TemplateProfileId);
        foreach (var control in ExpectedQwenControls()) Assert.True(profile.ContainsForbiddenControl(control), control);

        await preview.DisposeAsync();
        Assert.Equal(1, provider.DisposeCount);
    }

    [Fact]
    public void Development_descriptors_are_readonly_and_legacy_build_anchor_is_null()
    {
        var legacy = new LocalEditDeveloperBuild(@"C:\runtime\WhisperDesk.Edit.exe", @"C:\runtime", 17, Hash, Hash);

        Assert.Null(legacy.ApprovedRootAnchor);
        Assert.All(typeof(LocalEditDeveloperBuild).GetProperties(BindingFlags.Instance | BindingFlags.NonPublic),
            property => Assert.False(property.CanWrite));
        Assert.All(typeof(LocalEditApprovedRootAnchor).GetProperties(BindingFlags.Instance | BindingFlags.NonPublic),
            property => Assert.False(property.CanWrite));
        Assert.All(typeof(LocalEditProfile).GetProperties(BindingFlags.Instance | BindingFlags.NonPublic),
            property => Assert.False(property.CanWrite));
        Assert.All(typeof(LocalEditModelSpec).GetProperties(BindingFlags.Instance | BindingFlags.Public),
            property => Assert.False(property.CanWrite));
        Assert.All(typeof(LocalEditPreviewDescriptor).GetProperties(BindingFlags.Instance | BindingFlags.Public),
            property => Assert.False(property.CanWrite));
        Assert.All(typeof(LocalEditDevelopmentPreview).GetProperties(BindingFlags.Instance | BindingFlags.Public),
            property => Assert.False(property.CanWrite));
    }

    [Fact]
    public void Public_api_has_only_descriptor_composition()
    {
        Assert.Empty(typeof(LocalEditDevelopmentPreview).GetConstructors(BindingFlags.Instance | BindingFlags.Public));
        var methods = typeof(LocalEditDevelopmentPreview).GetMethods(BindingFlags.Static | BindingFlags.Public |
            BindingFlags.DeclaredOnly);
        var create = Assert.Single(methods);
        Assert.Equal("Create", create.Name);
        Assert.Equal([typeof(LocalEditPreviewDescriptor)], create.GetParameters().Select(parameter => parameter.ParameterType));
        Assert.Equal(typeof(LocalEditDevelopmentPreview), create.ReturnType);
    }

    [Fact]
    public void Descriptor_exposes_fixed_qwen_pins_and_redacts_identity()
    {
        var descriptor = Descriptor();

        Assert.Equal(1_270_808_448, descriptor.Model.ExpectedBytes);
        Assert.Equal("516a5ce4d26131c7e8278b57fa3ee877ca85c98a8a2bbe8ff0fd52aa8cc4322b",
            descriptor.Model.ExpectedSha256);
        Assert.Equal(LocalEditTemplateProfileId.Qwen35_2B_NoThinking, descriptor.Model.TemplateProfileId);
        Assert.Equal("LocalEditPreviewDescriptor([redacted])", descriptor.ToString());
    }

    [Theory]
    [InlineData(@"C:\models\..\Qwen3.5-2B-Q4_K_M.gguf")]
    [InlineData(@"models\Qwen3.5-2B-Q4_K_M.gguf")]
    [InlineData(@"\\server\models\Qwen3.5-2B-Q4_K_M.gguf")]
    [InlineData(@"C:\models\Qwen3.5-2B-Q4_K_M.bin")]
    [InlineData(@"C:\models\Qwen3.5-2B-Q4_K_M.gguf:stream")]
    public void Descriptor_rejects_noncanonical_or_nonlocal_model_paths(string modelPath)
    {
        Assert.Throws<ArgumentException>(() => new LocalEditPreviewDescriptor(
            ExecutablePath, ProductionDirectory, 17, Hash, Hash, ApprovedRoot, 7, 11, modelPath));
    }

    [Theory]
    [InlineData(null, 7u, 11ul)]
    [InlineData(@"C:\trusted\root", 0u, 11ul)]
    [InlineData(@"C:\trusted\root", 7u, 0ul)]
    public void Descriptor_requires_physical_anchor(string? root, uint volume, ulong index)
    {
        Assert.ThrowsAny<ArgumentException>(() => new LocalEditPreviewDescriptor(
            ExecutablePath, ProductionDirectory, 17, Hash, Hash, root!, volume, index, ModelPath));
    }

    [Theory]
    [InlineData(@"C:/approved/root", 1u, 1ul)]
    [InlineData(@"\\server\approved\root", 1u, 1ul)]
    [InlineData(@"approved\root", 1u, 1ul)]
    [InlineData(@"C:\approved\..\root", 1u, 1ul)]
    [InlineData(@"C:\approved\\root", 1u, 1ul)]
    [InlineData(@"C:\approved\root.", 1u, 1ul)]
    [InlineData(@"C:\approved\ro?ot", 1u, 1ul)]
    [InlineData(@"C:\approved\root", 0u, 1ul)]
    [InlineData(@"C:\approved\root", 1u, 0ul)]
    public void Approved_root_rejects_malformed_paths_and_zero_identities(string path, uint volume, ulong index)
    {
        Assert.Throws<ArgumentException>(() => new LocalEditApprovedRootAnchor(path, volume, index));
    }

    [Fact]
    public void Build_rejects_approved_root_outside_working_directory_component_boundary()
    {
        var anchor = new LocalEditApprovedRootAnchor(@"C:\trusted\root", 7, 11);

        Assert.Throws<ArgumentException>(() => new LocalEditDeveloperBuild(
            @"C:\trusted\root-other\production\WhisperDesk.Edit.exe",
            @"C:\trusted\root-other\production", 17, Hash, Hash, anchor));
    }

    [Fact]
    public void Held_chain_authority_rejects_anchor_absence_collision_or_identity_change()
    {
        var build = AnchoredBuild();
        IReadOnlyList<LocalEditHeldDirectoryIdentity>[] rejected = [
            Chain(),
            Chain(new LocalEditHeldDirectoryIdentity(@"C:\trusted\root-other", 7, 11)),
            Chain(new LocalEditHeldDirectoryIdentity(@"C:\trusted\root", 8, 11)),
            Chain(new LocalEditHeldDirectoryIdentity(@"C:\trusted\root", 7, 12)),
            Chain(new LocalEditHeldDirectoryIdentity(@"C:\trusted\root", 0, 11)),
            Chain(new LocalEditHeldDirectoryIdentity(@"C:\trusted\root", 7, 0))
        ];

        foreach (var held in rejected)
            Assert.Throws<IOException>(() => LocalEditExecutableLease.ValidateHeldChainAuthorityForTest(build, held));
    }

    [Fact]
    public void Held_chain_authority_accepts_exact_and_case_insensitive_equivalent_anchor_path()
    {
        var build = AnchoredBuild();
        var exact = Chain(new LocalEditHeldDirectoryIdentity(@"C:\trusted\root", 7, 11));
        var equivalent = Chain(new LocalEditHeldDirectoryIdentity(@"c:\TRUSTED\ROOT\", 7, 11));

        LocalEditExecutableLease.ValidateHeldChainAuthorityForTest(build, exact);
        LocalEditExecutableLease.ValidateHeldChainAuthorityForTest(build, equivalent);
    }

    [Fact]
    public void Runtime_anchor_validation_preserves_null_anchor_compatibility()
    {
        var legacy = new LocalEditDeveloperBuild(@"C:\runtime\WhisperDesk.Edit.exe", @"C:\runtime", 17, Hash, Hash);

        LocalEditExecutableLease.ValidateHeldChainAuthorityForTest(legacy, []);
    }

    [Fact]
    public async Task Dispose_is_stable_once_concurrent_and_waits_for_actual_provider_completion()
    {
        var release = NewSource();
        var provider = new ControlledProvider(() => new ValueTask(release.Task));
        var preview = LocalEditDevelopmentPreview.CreateForTest(Descriptor(), (_, _, _) => provider);
        var tasks = new ConcurrentBag<Task>();
        try
        {
            Parallel.For(0, 32, _ => tasks.Add(preview.DisposeAsync().AsTask()));
            var first = tasks.First();
            Assert.All(tasks, task => Assert.Same(first, task));
            Assert.Equal(1, provider.DisposeCount);
            Assert.False(first.IsCompleted);

            release.SetResult();
            await first.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(first, preview.DisposeAsync().AsTask());
            Assert.Equal(1, provider.DisposeCount);
        }
        finally
        {
            release.TrySetResult();
            await ObserveAsync(preview.DisposeAsync().AsTask());
        }
    }

    [Fact]
    public async Task Dispose_propagates_provider_fault_through_the_same_completion()
    {
        var failure = new SensitiveFailure("provider disposal failed");
        var provider = new ControlledProvider(() => new ValueTask(Task.FromException(failure)));
        var preview = LocalEditDevelopmentPreview.CreateForTest(Descriptor(), (_, _, _) => provider);

        var first = preview.DisposeAsync().AsTask();
        var second = preview.DisposeAsync().AsTask();
        var actual = await Assert.ThrowsAsync<SensitiveFailure>(() => first);

        Assert.Same(failure, actual);
        Assert.Same(first, second);
        Assert.Equal(1, provider.DisposeCount);
    }

    [Fact]
    public async Task Dispose_propagates_provider_cancellation_through_the_same_completion()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var provider = new ControlledProvider(() => new ValueTask(Task.FromCanceled(cancellation.Token)));
        var preview = LocalEditDevelopmentPreview.CreateForTest(Descriptor(), (_, _, _) => provider);

        var first = preview.DisposeAsync().AsTask();
        var second = preview.DisposeAsync().AsTask();
        var actual = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        Assert.Equal(cancellation.Token, actual.CancellationToken);
        Assert.True(first.IsCanceled);
        Assert.Same(first, second);
        Assert.Equal(1, provider.DisposeCount);
    }

    [Fact]
    public async Task Provider_disposal_can_reenter_without_deadlock_or_second_disposal()
    {
        LocalEditDevelopmentPreview? preview = null;
        Task? reentrant = null;
        var provider = new ControlledProvider(() =>
        {
            reentrant = preview!.DisposeAsync().AsTask();
            return ValueTask.CompletedTask;
        });
        preview = LocalEditDevelopmentPreview.CreateForTest(Descriptor(), (_, _, _) => provider);

        var outer = preview.DisposeAsync().AsTask();
        await outer.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Same(outer, reentrant);
        Assert.Equal(1, provider.DisposeCount);
    }

    private static LocalEditDeveloperBuild AnchoredBuild() => new(
        @"C:\trusted\root\production\WhisperDesk.Edit.exe", @"C:\trusted\root\production", 17, Hash, Hash,
        new LocalEditApprovedRootAnchor(@"C:\trusted\root", 7, 11));

    private static LocalEditPreviewDescriptor Descriptor() => new(
        ExecutablePath, ProductionDirectory, 4_709_888,
        "03e3a25f3edd6c068ebebccf4eed81d15996c3994cccd85e131d4e5c13b94486",
        "3178546605ab2008716f8d5737bd8e0c68291e833306506e1b8941b4f72d91da",
        ApprovedRoot, 7_113_520, 22_517_998_137_659_297, ModelPath);

    private static IReadOnlyList<LocalEditHeldDirectoryIdentity> Chain(
        params LocalEditHeldDirectoryIdentity[] replacement)
    {
        var values = new List<LocalEditHeldDirectoryIdentity>
        {
            new(@"C:\", 7, 1),
            new(@"C:\trusted", 7, 2)
        };
        values.AddRange(replacement);
        values.Add(new(@"C:\trusted\root\production", 7, 13));
        return values;
    }

    private static IEnumerable<string> ExpectedQwenControls()
    {
        string[] active = [
            "<|endoftext|>", "<|im_start|>", "<|im_end|>", "<|object_ref_start|>", "<|object_ref_end|>",
            "<|box_start|>", "<|box_end|>", "<|quad_start|>", "<|quad_end|>", "<|vision_start|>",
            "<|vision_end|>", "<|vision_pad|>", "<|image_pad|>", "<|video_pad|>", "<tool_call>",
            "</tool_call>", "<|fim_prefix|>", "<|fim_middle|>", "<|fim_suffix|>", "<|fim_pad|>",
            "<|repo_name|>", "<|file_sep|>", "<tool_response>", "</tool_response>", "<think>",
            "</think>", "<|audio_start|>", "<|audio_end|>", "<tts_pad>", "<tts_text_bos>",
            "<tts_text_eod>", "<tts_text_bos_single>", "<|audio_pad|>"
        ];
        foreach (var value in active) yield return value;
        for (var id = 248077; id <= 248319; id++) yield return $"[PAD{id}]";
    }

    private static TaskCompletionSource NewSource() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task ObserveAsync(Task task)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch { }
    }

    private sealed class SensitiveFailure(string message) : Exception(message);

    private sealed class ControlledProvider(Func<ValueTask>? dispose = null) : ILocalEditProvider
    {
        private int _disposeCount;
        internal int DisposeCount => Volatile.Read(ref _disposeCount);

        public Task<LocalEditResult> GenerateAsync(LocalEditRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Generation is forbidden in development composition tests.");

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            return dispose?.Invoke() ?? ValueTask.CompletedTask;
        }
    }
}
