using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class ModelDownloadTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "WhisperDeskModelTests", Guid.NewGuid().ToString("N"));

    public ModelDownloadTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public async Task FreshDownloadStreamsToVerifiedFinalArtifact()
    {
        var payload = Encoding.UTF8.GetBytes("tiny synthetic model");
        var descriptor = Descriptor(payload);
        using var service = new ModelDownloadService(new AppPaths(_root), new SequenceHandler(
            _ => Response(HttpStatusCode.OK, payload)));
        var progress = new ProgressRecorder();

        var path = await service.DownloadAsync(descriptor, progress, default);

        Assert.Equal(Path.Combine(_root, "Models", descriptor.FileName), path);
        Assert.Equal(payload, await File.ReadAllBytesAsync(path));
        Assert.Contains(progress.Items, item => item.Stage == ModelDownloadStage.Downloading);
        Assert.Equal(ModelDownloadStage.Ready, progress.Items[^1].Stage);
    }

    [Fact]
    public void CatalogPinsPreviewCandidateToImmutableFacts()
    {
        var model = ModelCatalog.NemotronEnglish06BQ8Preview;

        Assert.Equal("nemotron-en-0.6b-q8", model.Id);
        Assert.Equal("Nemotron English 0.6B Q8 (preview)", model.DisplayName);
        Assert.Equal("nemotron-speech-streaming-en-0.6b.q8_0.gguf", model.FileName);
        Assert.Equal(699_872_960, model.ExpectedSize);
        Assert.Equal("d9a01898d2a611c8764e23a1c2f45e70bbd5a425dc4de93692ac951dd603812d", model.Sha256);
        Assert.Equal("ebe59e5a817142986528bbbee5dba8db7b38ed50", model.DownloadUri.Segments[^2].TrimEnd('/'));
    }

    [Theory]
    [InlineData("../model.gguf")]
    [InlineData("sub/model.gguf")]
    [InlineData("sub\\model.gguf")]
    [InlineData("model.gguf:secret")]
    [InlineData("CON.gguf")]
    [InlineData("COM¹")]
    [InlineData("COM².txt")]
    [InlineData("COM³.gguf")]
    [InlineData("LPT¹")]
    [InlineData("LPT².txt")]
    [InlineData("LPT³.gguf")]
    [InlineData("model.gguf.")]
    public async Task UnsafeFilenameRejectsBeforeFilesystemOrNetwork(string fileName)
    {
        var payload = Encoding.UTF8.GetBytes("payload");
        var handler = new SequenceHandler(_ => Response(HttpStatusCode.OK, payload));
        using var service = new ModelDownloadService(new AppPaths(Path.Combine(_root, "not-created")), handler);

        var error = await Assert.ThrowsAsync<ModelDownloadException>(() => service.DownloadAsync(Descriptor(payload, fileName: fileName)));

        Assert.Equal(ModelDownloadError.InvalidDescriptor, error.Code);
        Assert.Equal(0, handler.Calls);
        Assert.False(Directory.Exists(Path.Combine(_root, "not-created")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TerminalNewlineInIdOrHashRejectsBeforeFilesystemOrNetwork(bool invalidId)
    {
        var payload = Encoding.UTF8.GetBytes("payload");
        var handler = new SequenceHandler(_ => Response(HttpStatusCode.OK, payload));
        var untouchedRoot = Path.Combine(_root, invalidId ? "bad-id" : "bad-hash");
        using var service = new ModelDownloadService(new AppPaths(untouchedRoot), handler);
        var valid = Descriptor(payload);
        var invalid = invalidId
            ? valid with { Id = valid.Id + "\n" }
            : valid with { Sha256 = valid.Sha256 + "\n" };

        var error = await Assert.ThrowsAsync<ModelDownloadException>(() => service.DownloadAsync(invalid));

        Assert.Equal(ModelDownloadError.InvalidDescriptor, error.Code);
        Assert.Equal(0, handler.Calls);
        Assert.False(Directory.Exists(untouchedRoot));
    }

    [Fact]
    public async Task NonHttpsOrCredentialedUrisRejectBeforeFilesystemOrNetwork()
    {
        var payload = Encoding.UTF8.GetBytes("payload");
        var handler = new SequenceHandler(_ => Response(HttpStatusCode.OK, payload));
        using var service = new ModelDownloadService(new AppPaths(Path.Combine(_root, "not-created")), handler);
        var insecure = Descriptor(payload, uri: new Uri("http://models.example.test/model.gguf"));
        var credentialed = Descriptor(payload, uri: new Uri("https://user:secret@models.example.test/model.gguf"));

        var first = await Assert.ThrowsAsync<ModelDownloadException>(() => service.DownloadAsync(insecure));
        var second = await Assert.ThrowsAsync<ModelDownloadException>(() => service.DownloadAsync(credentialed));

        Assert.Equal(ModelDownloadError.InvalidDescriptor, first.Code);
        Assert.Equal(ModelDownloadError.InvalidDescriptor, second.Code);
        Assert.Equal(0, handler.Calls);
        Assert.False(Directory.Exists(Path.Combine(_root, "not-created")));
    }

    [Fact]
    public async Task InvalidIdentitySizeOrHashRejectsBeforeFilesystemOrNetwork()
    {
        var payload = Encoding.UTF8.GetBytes("payload");
        var handler = new SequenceHandler(_ => Response(HttpStatusCode.OK, payload));
        using var service = new ModelDownloadService(new AppPaths(Path.Combine(_root, "not-created")), handler);
        var valid = Descriptor(payload);
        var invalid = new[]
        {
            valid with { Id = "" },
            valid with { Id = "UPPER CASE" },
            valid with { ExpectedSize = 0 },
            valid with { ExpectedSize = ModelCatalog.MaximumSupportedModelBytes + 1 },
            valid with { Sha256 = "abc" },
            valid with { Sha256 = new string('z', 64) },
        };

        foreach (var descriptor in invalid)
        {
            var error = await Assert.ThrowsAsync<ModelDownloadException>(() => service.DownloadAsync(descriptor));
            Assert.Equal(ModelDownloadError.InvalidDescriptor, error.Code);
        }

        Assert.Equal(0, handler.Calls);
        Assert.False(Directory.Exists(Path.Combine(_root, "not-created")));
    }

    [Fact]
    public async Task CorrectExistingFinalReturnsReadyWithoutNetwork()
    {
        var payload = Encoding.UTF8.GetBytes("already verified");
        var descriptor = Descriptor(payload);
        var paths = new AppPaths(_root);
        Directory.CreateDirectory(paths.Models);
        var expectedPath = Path.Combine(paths.Models, descriptor.FileName);
        await File.WriteAllBytesAsync(expectedPath, payload);
        var handler = new SequenceHandler();
        using var service = new ModelDownloadService(paths, handler);

        var status = await service.GetLocalStatusAsync(descriptor);
        var result = await service.DownloadAsync(descriptor);

        Assert.Equal(ModelLocalState.Ready, status.State);
        Assert.Equal(expectedPath, status.Path);
        Assert.Equal(expectedPath, result);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task MissingLocalStatusDoesNotCreateDirectoriesOrUseNetwork()
    {
        var payload = Encoding.UTF8.GetBytes("missing");
        var missingRoot = Path.Combine(_root, "missing-root");
        var handler = new SequenceHandler();
        using var service = new ModelDownloadService(new AppPaths(missingRoot), handler);

        var status = await service.GetLocalStatusAsync(Descriptor(payload));

        Assert.Equal(ModelLocalState.Missing, status.State);
        Assert.Equal(0, handler.Calls);
        Assert.False(Directory.Exists(missingRoot));
    }

    [Fact]
    public async Task StorageFailureIsStructuredAndDoesNotExposePathOrUseNetwork()
    {
        var payload = Encoding.UTF8.GetBytes("storage failure");
        var blockedRoot = Path.Combine(_root, "sensitive-root-name");
        await File.WriteAllTextAsync(blockedRoot, "not a directory");
        var handler = new SequenceHandler();
        using var service = new ModelDownloadService(new AppPaths(blockedRoot), handler);

        var error = await Assert.ThrowsAsync<ModelDownloadException>(() => service.DownloadAsync(Descriptor(payload)));

        Assert.Equal(ModelDownloadError.Storage, error.Code);
        Assert.DoesNotContain("sensitive-root-name", error.Message);
        Assert.Null(error.InnerException);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task CorruptExistingFinalIsPreservedAndReportedAsConflict()
    {
        var payload = Encoding.UTF8.GetBytes("expected");
        var descriptor = Descriptor(payload);
        var paths = new AppPaths(_root);
        Directory.CreateDirectory(paths.Models);
        var finalPath = Path.Combine(paths.Models, descriptor.FileName);
        await File.WriteAllTextAsync(finalPath, "do not overwrite me");
        using var service = new ModelDownloadService(paths, new SequenceHandler());

        var status = await service.GetLocalStatusAsync(descriptor);
        var error = await Assert.ThrowsAsync<ModelDownloadException>(() => service.DownloadAsync(descriptor));

        Assert.Equal(ModelLocalState.Conflict, status.State);
        Assert.Equal(ModelDownloadError.ExistingArtifactConflict, error.Code);
        Assert.Equal("do not overwrite me", await File.ReadAllTextAsync(finalPath));
    }

    [Fact]
    public async Task CancelledDownloadRetainsOwnedPartialAndResumesWithValidatedRange()
    {
        var payload = Encoding.UTF8.GetBytes("0123456789abcdef");
        var descriptor = Descriptor(payload);
        var paths = new AppPaths(_root);
        using (var cancellation = new CancellationTokenSource())
        using (var first = new ModelDownloadService(paths, new SequenceHandler(_ => ChunkedResponse(payload, 5))))
        {
            var progress = new CallbackProgress(item => { if (item.Stage == ModelDownloadStage.Downloading) cancellation.Cancel(); });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.DownloadAsync(descriptor, progress, cancellation.Token));
        }

        var partial = Assert.Single(Directory.GetFiles(paths.Models, "*.part"));
        Assert.Equal(5, new FileInfo(partial).Length);
        Assert.Single(Directory.GetFiles(paths.Models, "*.state.json"));
        var secondHandler = new SequenceHandler(request =>
        {
            Assert.Equal("bytes=5-", request.Headers.Range!.ToString());
            return PartialResponse(payload[5..], 5, payload.Length - 1, payload.Length);
        });
        using var second = new ModelDownloadService(paths, secondHandler);

        var result = await second.DownloadAsync(descriptor);

        Assert.Equal(payload, await File.ReadAllBytesAsync(result));
        Assert.Empty(Directory.GetFiles(paths.Models, "*.part"));
        Assert.Empty(Directory.GetFiles(paths.Models, "*.state.json"));
    }

    [Fact]
    public async Task RangeIgnoredRestartsOnlyOwnedPartial()
    {
        var payload = Encoding.UTF8.GetBytes("range ignored payload");
        var descriptor = Descriptor(payload);
        var paths = new AppPaths(_root);
        await SeedCancelledPartialAsync(paths, descriptor, payload, 4);
        var handler = new SequenceHandler(request =>
        {
            Assert.NotNull(request.Headers.Range);
            return Response(HttpStatusCode.OK, payload);
        });
        using var service = new ModelDownloadService(paths, handler);

        var result = await service.DownloadAsync(descriptor);

        Assert.Equal(payload, await File.ReadAllBytesAsync(result));
    }

    [Fact]
    public async Task MalformedPartialRangeIsRejectedWithoutChangingPartial()
    {
        var payload = Encoding.UTF8.GetBytes("malformed range");
        var descriptor = Descriptor(payload);
        var paths = new AppPaths(_root);
        await SeedCancelledPartialAsync(paths, descriptor, payload, 4);
        var partial = Assert.Single(Directory.GetFiles(paths.Models, "*.part"));
        var before = await File.ReadAllBytesAsync(partial);
        using var service = new ModelDownloadService(paths, new SequenceHandler(
            _ => PartialResponse(payload[4..], 3, payload.Length - 1, payload.Length)));

        var error = await Assert.ThrowsAsync<ModelDownloadException>(() => service.DownloadAsync(descriptor));

        Assert.Equal(ModelDownloadError.InvalidRange, error.Code);
        Assert.Equal(before, await File.ReadAllBytesAsync(partial));
    }

    [Fact]
    public async Task NonByteContentRangeIsRejected()
    {
        var payload = Encoding.UTF8.GetBytes("range unit");
        var descriptor = Descriptor(payload);
        var paths = new AppPaths(_root);
        await SeedCancelledPartialAsync(paths, descriptor, payload, 3);
        var response = PartialResponse(payload[3..], 3, payload.Length - 1, payload.Length);
        response.Content.Headers.ContentRange!.Unit = "items";
        using var service = new ModelDownloadService(paths, new SequenceHandler(_ => response));

        var error = await Assert.ThrowsAsync<ModelDownloadException>(() => service.DownloadAsync(descriptor));

        Assert.Equal(ModelDownloadError.InvalidRange, error.Code);
        Assert.False(File.Exists(Path.Combine(paths.Models, descriptor.FileName)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BodyLengthMismatchNeverPublishesFinal(bool overrun)
    {
        var expected = Encoding.UTF8.GetBytes("expected bytes");
        var actual = overrun ? [.. expected, (byte)'!'] : expected[..^1];
        var descriptor = Descriptor(expected);
        using var service = new ModelDownloadService(new AppPaths(_root), new SequenceHandler(_ => ChunkedResponse(actual, 3)));

        var error = await Assert.ThrowsAsync<ModelDownloadException>(() => service.DownloadAsync(descriptor));

        Assert.Equal(ModelDownloadError.LengthMismatch, error.Code);
        Assert.False(File.Exists(Path.Combine(_root, "Models", descriptor.FileName)));
    }

    [Fact]
    public async Task PrematureResumedBodyIsRejectedAfterStreamEnds()
    {
        var payload = Encoding.UTF8.GetBytes("resume body expected");
        var descriptor = Descriptor(payload);
        var paths = new AppPaths(_root);
        await SeedCancelledPartialAsync(paths, descriptor, payload, 4);
        using var service = new ModelDownloadService(paths, new SequenceHandler(_ =>
            PartialStreamingResponse(payload[4..^1], 4, payload.Length - 1, payload.Length, 3)));

        var error = await Assert.ThrowsAsync<ModelDownloadException>(() => service.DownloadAsync(descriptor));

        Assert.Equal(ModelDownloadError.LengthMismatch, error.Code);
        Assert.False(File.Exists(Path.Combine(paths.Models, descriptor.FileName)));
        Assert.Single(Directory.GetFiles(paths.Models, "*.part"));
    }

    [Fact]
    public async Task TransferFailureRetainsOwnedPartialForLaterResume()
    {
        var payload = Encoding.UTF8.GetBytes("network interrupted payload");
        var descriptor = Descriptor(payload);
        var paths = new AppPaths(_root);
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new ThrowAfterFirstReadStream(payload, 6)),
        };
        response.Content.Headers.ContentLength = null;
        using var service = new ModelDownloadService(paths, new SequenceHandler(_ => response));

        var error = await Assert.ThrowsAsync<ModelDownloadException>(() => service.DownloadAsync(descriptor));

        Assert.Equal(ModelDownloadError.Transport, error.Code);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("synthetic interrupted stream", error.Message);
        Assert.Equal(6, new FileInfo(Assert.Single(Directory.GetFiles(paths.Models, "*.part"))).Length);
        Assert.Single(Directory.GetFiles(paths.Models, "*.state.json"));
    }

    [Fact]
    public async Task ChecksumMismatchDeletesOwnedCorruptPartialForCleanRetry()
    {
        var payload = Encoding.UTF8.GetBytes("same length bad!");
        var expected = Encoding.UTF8.GetBytes("same length good");
        Assert.Equal(expected.Length, payload.Length);
        var descriptor = Descriptor(expected);
        var paths = new AppPaths(_root);
        using var service = new ModelDownloadService(paths, new SequenceHandler(_ => Response(HttpStatusCode.OK, payload)));

        var error = await Assert.ThrowsAsync<ModelDownloadException>(() => service.DownloadAsync(descriptor));

        Assert.Equal(ModelDownloadError.ChecksumMismatch, error.Code);
        Assert.Empty(Directory.GetFiles(paths.Models, "*.part"));
        Assert.Empty(Directory.GetFiles(paths.Models, "*.state.json"));
        Assert.False(File.Exists(Path.Combine(paths.Models, descriptor.FileName)));
    }

    [Fact]
    public async Task HttpFailureDoesNotExposeProviderBody()
    {
        var payload = Encoding.UTF8.GetBytes("expected");
        using var service = new ModelDownloadService(new AppPaths(_root), new SequenceHandler(_ =>
            Response(HttpStatusCode.ServiceUnavailable, Encoding.UTF8.GetBytes("signed-secret-body"))));

        var error = await Assert.ThrowsAsync<ModelDownloadException>(() => service.DownloadAsync(Descriptor(payload)));

        Assert.Equal(ModelDownloadError.HttpStatus, error.Code);
        Assert.DoesNotContain("signed-secret-body", error.Message);
        Assert.Contains("503", error.Message);
    }

    [Fact]
    public async Task RedirectDowngradeIsRejectedBeforeSecondRequest()
    {
        var payload = Encoding.UTF8.GetBytes("expected");
        var handler = new SequenceHandler(_ => Redirect(HttpStatusCode.Redirect, "http://cdn.example.test/model.gguf"));
        using var service = new ModelDownloadService(new AppPaths(_root), handler);

        var error = await Assert.ThrowsAsync<ModelDownloadException>(() => service.DownloadAsync(Descriptor(payload)));

        Assert.Equal(ModelDownloadError.RedirectPolicy, error.Code);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task RedirectLoopStopsAtBoundWithoutExposingUrls()
    {
        var payload = Encoding.UTF8.GetBytes("expected");
        var handler = new RepeatingHandler((_, request) => Redirect(HttpStatusCode.TemporaryRedirect, request.RequestUri!.AbsoluteUri));
        using var service = new ModelDownloadService(new AppPaths(_root), handler);

        var error = await Assert.ThrowsAsync<ModelDownloadException>(() => service.DownloadAsync(Descriptor(payload)));

        Assert.Equal(ModelDownloadError.RedirectPolicy, error.Code);
        Assert.DoesNotContain("example.test", error.Message);
        Assert.InRange(handler.Calls, 1, 6);
    }

    [Fact]
    public async Task HttpsRedirectIsFollowedManuallyAndPreservesResumeRange()
    {
        var payload = Encoding.UTF8.GetBytes("redirect resume payload");
        var descriptor = Descriptor(payload);
        var paths = new AppPaths(_root);
        await SeedCancelledPartialAsync(paths, descriptor, payload, 4);
        var handler = new SequenceHandler(
            request =>
            {
                Assert.Equal("bytes=4-", request.Headers.Range!.ToString());
                return Redirect(HttpStatusCode.TemporaryRedirect, "https://models.example.test/pinned-object");
            },
            request =>
            {
                Assert.Equal("models.example.test", request.RequestUri!.Host);
                Assert.Equal("bytes=4-", request.Headers.Range!.ToString());
                return PartialResponse(payload[4..], 4, payload.Length - 1, payload.Length);
            });
        using var service = new ModelDownloadService(paths, handler);

        var result = await service.DownloadAsync(descriptor);

        Assert.Equal(payload, await File.ReadAllBytesAsync(result));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task HuggingFaceDescriptorAllowsDocumentedCdnFamilyRedirect()
    {
        var payload = Encoding.UTF8.GetBytes("hf cdn payload");
        var descriptor = Descriptor(payload, uri: new Uri("https://huggingface.co/org/model/resolve/pin/model.gguf"));
        var handler = new SequenceHandler(
            request =>
            {
                Assert.Equal("huggingface.co", request.RequestUri!.Host);
                return Redirect(HttpStatusCode.Redirect, "https://us.aws.cdn.hf.co/object");
            },
            request =>
            {
                Assert.Equal("us.aws.cdn.hf.co", request.RequestUri!.Host);
                return Response(HttpStatusCode.OK, payload);
            });
        using var service = new ModelDownloadService(new AppPaths(_root), handler);

        var path = await service.DownloadAsync(descriptor);

        Assert.Equal(payload, await File.ReadAllBytesAsync(path));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task HuggingFaceRecipientPolicyRemainsBoundToOriginalAcrossMultipleHops()
    {
        var payload = Encoding.UTF8.GetBytes("hf multihop payload");
        var descriptor = Descriptor(payload, uri: new Uri("https://models.huggingface.co/org/model.gguf"));
        var handler = new SequenceHandler(
            _ => Redirect(HttpStatusCode.Redirect, "https://edge.huggingface.co/object"),
            _ => Redirect(HttpStatusCode.TemporaryRedirect, "https://us.aws.cdn.hf.co/object"),
            request =>
            {
                Assert.Equal("us.aws.cdn.hf.co", request.RequestUri!.Host);
                return Response(HttpStatusCode.OK, payload);
            });
        using var service = new ModelDownloadService(new AppPaths(_root), handler);

        var path = await service.DownloadAsync(descriptor);

        Assert.Equal(payload, await File.ReadAllBytesAsync(path));
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task ExternalHttpsRedirectIsRejectedBeforeRecipientContactAndKeepsOwnedPartial()
    {
        var payload = Encoding.UTF8.GetBytes("external redirect payload");
        var paths = new AppPaths(_root);
        var descriptor = Descriptor(payload, uri: new Uri("https://huggingface.co/org/model/resolve/pin/model.gguf"));
        var handler = new SequenceHandler(_ => Redirect(HttpStatusCode.Redirect, "https://downloads.example.test/object"));
        using var service = new ModelDownloadService(paths, handler);

        var error = await Assert.ThrowsAsync<ModelDownloadException>(() => service.DownloadAsync(descriptor));

        Assert.Equal(ModelDownloadError.RedirectPolicy, error.Code);
        Assert.Equal(1, handler.Calls);
        Assert.Single(Directory.GetFiles(paths.Models, "*.part"));
        Assert.Single(Directory.GetFiles(paths.Models, "*.state.json"));
    }

    [Theory]
    [InlineData("https://huggingface.co.evil.test/object")]
    [InlineData("https://evilhuggingface.co/object")]
    [InlineData("https://hf.co.evil.test/object")]
    [InlineData("https://evil-hf.co/object")]
    [InlineData("https://us.aws.cdn.hf.co:444/object")]
    [InlineData("https://192.0.2.1/object")]
    [InlineData("https://[2001:db8::1]/object")]
    [InlineData("https://user@us.aws.cdn.hf.co/object")]
    public async Task HuggingFaceRedirectRejectsLookalikesUnsafeAuthorityAndAlternatePortBeforeContact(string target)
    {
        var payload = Encoding.UTF8.GetBytes("unsafe recipient payload");
        var descriptor = Descriptor(payload, uri: new Uri("https://huggingface.co/org/model/resolve/pin/model.gguf"));
        var handler = new SequenceHandler(_ => Redirect(HttpStatusCode.Redirect, target));
        using var service = new ModelDownloadService(new AppPaths(_root), handler);

        var error = await Assert.ThrowsAsync<ModelDownloadException>(() => service.DownloadAsync(descriptor));

        Assert.Equal(ModelDownloadError.RedirectPolicy, error.Code);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task ChangedArtifactIdentityDoesNotResumeOldPartial()
    {
        var oldPayload = Encoding.UTF8.GetBytes("old artifact");
        var newPayload = Encoding.UTF8.GetBytes("new artifact");
        var paths = new AppPaths(_root);
        await SeedCancelledPartialAsync(paths, Descriptor(oldPayload), oldPayload, 3);
        var newDescriptor = Descriptor(newPayload);
        var handler = new SequenceHandler(request =>
        {
            Assert.Null(request.Headers.Range);
            return Response(HttpStatusCode.OK, newPayload);
        });
        using var service = new ModelDownloadService(paths, handler);

        var result = await service.DownloadAsync(newDescriptor);

        Assert.Equal(newPayload, await File.ReadAllBytesAsync(result));
        Assert.Single(Directory.GetFiles(paths.Models, "*.part"));
    }

    [Fact]
    public async Task PartialWithoutValidMatchingOwnershipStateIsRefused()
    {
        var payload = Encoding.UTF8.GetBytes("owned partial");
        var descriptor = Descriptor(payload);
        var paths = new AppPaths(_root);
        await SeedCancelledPartialAsync(paths, descriptor, payload, 3);
        var state = Assert.Single(Directory.GetFiles(paths.Models, "*.state.json"));
        await File.WriteAllTextAsync(state, "{\"version\":1,\"id\":\"someone-else\"}");
        using var service = new ModelDownloadService(paths, new SequenceHandler());

        var error = await Assert.ThrowsAsync<ModelDownloadException>(() => service.DownloadAsync(descriptor));

        Assert.Equal(ModelDownloadError.PartialStateConflict, error.Code);
    }

    [Fact]
    public async Task PartialWithoutOwnershipSidecarIsNeverClaimed()
    {
        var payload = Encoding.UTF8.GetBytes("orphan partial");
        var descriptor = Descriptor(payload);
        var paths = new AppPaths(_root);
        await SeedCancelledPartialAsync(paths, descriptor, payload, 3);
        File.Delete(Assert.Single(Directory.GetFiles(paths.Models, "*.state.json")));
        using var service = new ModelDownloadService(paths, new SequenceHandler());

        var error = await Assert.ThrowsAsync<ModelDownloadException>(() => service.DownloadAsync(descriptor));

        Assert.Equal(ModelDownloadError.PartialStateConflict, error.Code);
        Assert.Equal(3, new FileInfo(Assert.Single(Directory.GetFiles(paths.Models, "*.part"))).Length);
    }

    [Fact]
    public async Task ExclusiveOwnershipRejectsConcurrentWriterAcrossServiceInstances()
    {
        var payload = Encoding.UTF8.GetBytes("concurrent model");
        var descriptor = Descriptor(payload);
        var paths = new AppPaths(_root);
        var gate = new GateHandler(Response(HttpStatusCode.OK, payload));
        using var first = new ModelDownloadService(paths, gate);
        using var second = new ModelDownloadService(paths, new SequenceHandler(_ => Response(HttpStatusCode.OK, payload)));
        var active = first.DownloadAsync(descriptor);
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var error = await Assert.ThrowsAsync<ModelDownloadException>(() => second.DownloadAsync(descriptor));

        Assert.Equal(ModelDownloadError.DownloadInProgress, error.Code);
        gate.Release.TrySetResult();
        Assert.Equal(payload, await File.ReadAllBytesAsync(await active));
    }

    [Fact]
    public async Task CancellationDuringVerificationRetainsPartialAndNeverPublishes()
    {
        var payload = Encoding.UTF8.GetBytes("cancel verify");
        var descriptor = Descriptor(payload);
        var paths = new AppPaths(_root);
        using var cancellation = new CancellationTokenSource();
        var progress = new CallbackProgress(item => { if (item.Stage == ModelDownloadStage.Verifying) cancellation.Cancel(); });
        using var service = new ModelDownloadService(paths, new SequenceHandler(_ => Response(HttpStatusCode.OK, payload)));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.DownloadAsync(descriptor, progress, cancellation.Token));

        Assert.False(File.Exists(Path.Combine(paths.Models, descriptor.FileName)));
        Assert.Single(Directory.GetFiles(paths.Models, "*.part"));
    }

    [Fact]
    public async Task ExclusivePublishConflictPreservesUnexpectedFinal()
    {
        var payload = Encoding.UTF8.GetBytes("publish race");
        var descriptor = Descriptor(payload);
        var paths = new AppPaths(_root);
        var finalPath = Path.Combine(paths.Models, descriptor.FileName);
        var progress = new CallbackProgress(item =>
        {
            if (item.Stage == ModelDownloadStage.Verifying && !File.Exists(finalPath)) File.WriteAllText(finalPath, "other writer");
        });
        using var service = new ModelDownloadService(paths, new SequenceHandler(_ => Response(HttpStatusCode.OK, payload)));

        var error = await Assert.ThrowsAsync<ModelDownloadException>(() => service.DownloadAsync(descriptor, progress));

        Assert.Equal(ModelDownloadError.PublishConflict, error.Code);
        Assert.Equal("other writer", await File.ReadAllTextAsync(finalPath));
        Assert.Single(Directory.GetFiles(paths.Models, "*.part"));
    }

    [Fact]
    public async Task ExistingReparsePointAtFinalPathIsRefusedWhereSupported()
    {
        var payload = Encoding.UTF8.GetBytes("safe model");
        var descriptor = Descriptor(payload);
        var paths = new AppPaths(_root);
        Directory.CreateDirectory(paths.Models);
        var outside = Path.Combine(_root, "outside.gguf");
        await File.WriteAllTextAsync(outside, "outside");
        var finalPath = Path.Combine(paths.Models, descriptor.FileName);
        try { File.CreateSymbolicLink(finalPath, outside); }
        catch (Exception linkError) when (linkError is UnauthorizedAccessException or IOException or PlatformNotSupportedException) { return; }
        using var service = new ModelDownloadService(paths, new SequenceHandler());

        var error = await Assert.ThrowsAsync<ModelDownloadException>(() => service.GetLocalStatusAsync(descriptor));

        Assert.Equal(ModelDownloadError.UnsafePath, error.Code);
        Assert.Equal("outside", await File.ReadAllTextAsync(outside));
    }

    [Fact]
    public async Task ReparsePointModelDirectoryIsRefusedWhereSupported()
    {
        var payload = Encoding.UTF8.GetBytes("safe model");
        var appRoot = Path.Combine(_root, "app");
        var outside = Path.Combine(_root, "outside-models");
        Directory.CreateDirectory(appRoot);
        Directory.CreateDirectory(outside);
        var paths = new AppPaths(appRoot);
        try { Directory.CreateSymbolicLink(paths.Models, outside); }
        catch (Exception linkError) when (linkError is UnauthorizedAccessException or IOException or PlatformNotSupportedException) { return; }
        using var service = new ModelDownloadService(paths, new SequenceHandler());

        var error = await Assert.ThrowsAsync<ModelDownloadException>(() => service.DownloadAsync(Descriptor(payload)));

        Assert.Equal(ModelDownloadError.UnsafePath, error.Code);
        Assert.Empty(Directory.GetFiles(outside));
    }

    [Fact]
    public async Task ReparsePointOwnedPartialIsRefusedWhereSupported()
    {
        var payload = Encoding.UTF8.GetBytes("safe partial");
        var descriptor = Descriptor(payload);
        var paths = new AppPaths(_root);
        await SeedCancelledPartialAsync(paths, descriptor, payload, 3);
        var partial = Assert.Single(Directory.GetFiles(paths.Models, "*.part"));
        File.Delete(partial);
        var outside = Path.Combine(_root, "outside-partial");
        await File.WriteAllTextAsync(outside, "outside");
        try { File.CreateSymbolicLink(partial, outside); }
        catch (Exception linkError) when (linkError is UnauthorizedAccessException or IOException or PlatformNotSupportedException) { return; }
        using var service = new ModelDownloadService(paths, new SequenceHandler());

        var error = await Assert.ThrowsAsync<ModelDownloadException>(() => service.DownloadAsync(descriptor));

        Assert.Equal(ModelDownloadError.UnsafePath, error.Code);
        Assert.Equal("outside", await File.ReadAllTextAsync(outside));
    }

    private async Task SeedCancelledPartialAsync(AppPaths paths, ModelDescriptor descriptor, byte[] payload, int firstChunk)
    {
        using var cancellation = new CancellationTokenSource();
        using var service = new ModelDownloadService(paths, new SequenceHandler(_ => ChunkedResponse(payload, firstChunk)));
        var progress = new CallbackProgress(item => { if (item.Stage == ModelDownloadStage.Downloading) cancellation.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.DownloadAsync(descriptor, progress, cancellation.Token));
    }

    private static ModelDescriptor Descriptor(byte[] payload, string? fileName = null, string? id = null, Uri? uri = null) => new(
        id ?? "test-model",
        "Test model",
        uri ?? new Uri("https://models.example.test/model.gguf"),
        fileName ?? "model.gguf",
        payload.LongLength,
        Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant(),
        new Uri("https://models.example.test/card"),
        new Uri("https://models.example.test/license"));

    private static HttpResponseMessage Response(HttpStatusCode status, byte[] body)
    {
        var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(body) };
        return response;
    }

    private static HttpResponseMessage ChunkedResponse(byte[] body, int chunkSize)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new ChunkedReadStream(body, chunkSize)) };
        response.Content.Headers.ContentLength = null;
        return response;
    }

    private static HttpResponseMessage PartialResponse(byte[] body, long from, long to, long total)
    {
        var response = Response(HttpStatusCode.PartialContent, body);
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, total);
        return response;
    }

    private static HttpResponseMessage PartialStreamingResponse(byte[] body, long from, long to, long total, int chunkSize)
    {
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new StreamContent(new ChunkedReadStream(body, chunkSize)),
        };
        response.Content.Headers.ContentLength = null;
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, total);
        return response;
    }

    private static HttpResponseMessage Redirect(HttpStatusCode status, string location) => new(status)
    {
        Headers = { Location = new Uri(location) },
    };

    private sealed class SequenceHandler(params Func<HttpRequestMessage, HttpResponseMessage>[] responses) : HttpMessageHandler
    {
        private int _index;
        public int Calls => Volatile.Read(ref _index);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var index = Interlocked.Increment(ref _index) - 1;
            if (index >= responses.Length) throw new InvalidOperationException("Unexpected HTTP request.");
            return Task.FromResult(responses[index](request));
        }
    }

    private sealed class RepeatingHandler(Func<int, HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _calls);
            return Task.FromResult(response(call, request));
        }
    }

    private sealed class GateHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return response;
        }
    }

    private sealed class ChunkedReadStream(byte[] bytes, int chunkSize) : MemoryStream(bytes, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, chunkSize)], cancellationToken);
    }

    private sealed class ThrowAfterFirstReadStream(byte[] bytes, int chunkSize) : MemoryStream(bytes, writable: false)
    {
        private bool _read;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_read) return ValueTask.FromException<int>(new IOException("synthetic interrupted stream"));
            _read = true;
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, chunkSize)], cancellationToken);
        }
    }

    private sealed class CallbackProgress(Action<ModelDownloadProgress> callback) : IProgress<ModelDownloadProgress>
    {
        public void Report(ModelDownloadProgress value) => callback(value);
    }

    private sealed class ProgressRecorder : IProgress<ModelDownloadProgress>
    {
        public List<ModelDownloadProgress> Items { get; } = [];
        public void Report(ModelDownloadProgress value) => Items.Add(value);
    }
}
