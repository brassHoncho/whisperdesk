using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NSec.Cryptography;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

[Collection("NativeLicenseStoreSerial")]
public sealed class NativeLicenseStoreTests
{
    private static readonly DateOnly Today = new(2026, 9, 10);
    private static readonly string FingerprintA = new('a', 64);
    private static readonly string FingerprintB = new('b', 64);

    [Fact]
    public void StatusAndResultContractsHaveNoUndefinedSuccessAndRejectImpossibleCombinations()
    {
        Assert.Equal(typeof(byte), Enum.GetUnderlyingType(typeof(NativeLicenseStoreStatus)));
        Assert.Equal(
            new[] { "Invalid", "Missing", "Verified", "Stored", "Removed", "Rejected", "AcquisitionUnavailable", "AcquisitionUnsupported", "CorruptStorage", "ProtectionUnavailable", "StorageUnavailable", "WriteUncertain" },
            Enum.GetNames<NativeLicenseStoreStatus>());
        Assert.Equal(Enumerable.Range(0, 12).Select(value => (byte)value), Enum.GetValues<NativeLicenseStoreStatus>().Select(value => (byte)value));

        var valid = new OfflineLicenseResult(OfflineLicenseStatus.ValidBound, "lifetime", null, 1);
        var malformed = new OfflineLicenseResult(OfflineLicenseStatus.Malformed);
        var undefinedVerification = new OfflineLicenseResult((OfflineLicenseStatus)byte.MaxValue);
        Assert.ThrowsAny<ArgumentException>(() => new NativeLicenseStoreResult(NativeLicenseStoreStatus.Invalid, null));
        Assert.ThrowsAny<ArgumentException>(() => new NativeLicenseStoreResult(NativeLicenseStoreStatus.Verified, null));
        Assert.ThrowsAny<ArgumentException>(() => new NativeLicenseStoreResult(NativeLicenseStoreStatus.Rejected, valid));
        Assert.ThrowsAny<ArgumentException>(() => new NativeLicenseStoreResult(NativeLicenseStoreStatus.Missing, malformed));
        Assert.ThrowsAny<ArgumentException>(() => new NativeLicenseStoreResult(NativeLicenseStoreStatus.Rejected, undefinedVerification));

        Assert.True(new NativeLicenseStoreResult(NativeLicenseStoreStatus.Verified, valid).IsEntitled);
        Assert.False(new NativeLicenseStoreResult(NativeLicenseStoreStatus.Stored, valid).IsEntitled);
        Assert.False(new NativeLicenseStoreResult(NativeLicenseStoreStatus.Rejected, malformed).IsEntitled);
    }

    [Fact]
    public async Task StoreThenReadUsesActualVerifierPreservesExactCodeAndNeverExposesSecrets()
    {
        using var signer = new SyntheticSigner();
        var code = " \t" + signer.Sign(ValidJson(FingerprintA)) + "\r\n";
        var persistence = new FakePersistence();
        var protector = new XorProtector();
        var store = Create(persistence, signer.Verifier, protector, Ready(FingerprintA));

        var stored = await store.StoreAsync(code, Today, CancellationToken.None);
        var read = await store.ReadAsync(Today, CancellationToken.None);

        Assert.Equal(NativeLicenseStoreStatus.Stored, stored.Status);
        Assert.Equal(OfflineLicenseStatus.ValidBound, stored.Verification!.Status);
        Assert.False(stored.IsEntitled);
        Assert.Equal(NativeLicenseStoreStatus.Verified, read.Status);
        Assert.Equal(OfflineLicenseStatus.ValidBound, read.Verification!.Status);
        Assert.True(read.IsEntitled);
        Assert.Equal(code, protector.LastProtectedText);
        Assert.Equal(code, protector.LastUnprotectedText);
        Assert.All(protector.ProtectedPlaintextMemory.ToArray(), value => Assert.Equal(0, value));
        Assert.Single(persistence.Writes);
        Assert.Equal("native_license_dpapi_v1", persistence.Writes[0].Key);
        Assert.StartsWith("wd-license:1:", persistence.Writes[0].Value, StringComparison.Ordinal);
        Assert.DoesNotContain(code, persistence.Writes[0].Value, StringComparison.Ordinal);
        AssertRedacted(stored, code, FingerprintA, persistence.Writes[0].Value, "synthetic@example.test", "private-error");
        AssertRedacted(read, code, FingerprintA, persistence.Writes[0].Value, "synthetic@example.test", "private-error");
        Assert.All(protector.ReturnedPlaintextBuffers, bytes => Assert.All(bytes, value => Assert.Equal(0, value)));
    }

    [Fact]
    public async Task MissingReadDoesNotAcquireUnprotectOrVerify()
    {
        var persistence = new FakePersistence();
        var protector = new XorProtector();
        var verifier = new OfflineLicenseVerifier(new CountingSignatureVerifier());
        var acquisition = new FakeAcquisition(Ready(FingerprintA));

        var result = await new NativeLicenseStore(persistence, verifier, protector, acquisition).ReadAsync(Today, CancellationToken.None);

        Assert.Equal(NativeLicenseStoreStatus.Missing, result.Status);
        Assert.Equal(1, persistence.ReadCount);
        Assert.Equal(0, protector.UnprotectCalls);
        Assert.Equal(0, acquisition.Calls);
    }

    [Fact]
    public async Task NullEmptyAndOversizedInputsAreMalformedWithoutAcquisitionProtectionOrWrite()
    {
        foreach (var code in new string?[] { null, string.Empty, new string('A', 8_193) })
        {
            var persistence = new FakePersistence { Value = "prior-row" };
            var protector = new XorProtector();
            var acquisition = new FakeAcquisition(Ready(FingerprintA));
            var result = await new NativeLicenseStore(persistence, new OfflineLicenseVerifier(new CountingSignatureVerifier()), protector, acquisition)
                .StoreAsync(code, Today, CancellationToken.None);

            Assert.Equal(NativeLicenseStoreStatus.Rejected, result.Status);
            Assert.Equal(OfflineLicenseStatus.Malformed, result.Verification!.Status);
            Assert.Equal(0, acquisition.Calls);
            Assert.Equal(0, protector.ProtectCalls);
            Assert.Empty(persistence.Writes);
            Assert.Equal("prior-row", persistence.Value);
        }
    }

    [Theory]
    [InlineData(OfflineLicenseStatus.Malformed)]
    [InlineData(OfflineLicenseStatus.InvalidSignature)]
    [InlineData(OfflineLicenseStatus.CryptoUnavailable)]
    [InlineData(OfflineLicenseStatus.UnsupportedVersion)]
    [InlineData(OfflineLicenseStatus.NeedsMigration)]
    [InlineData(OfflineLicenseStatus.Expired)]
    [InlineData(OfflineLicenseStatus.WrongDevice)]
    [InlineData(OfflineLicenseStatus.NeedsActivation)]
    public async Task EveryVerifierFailureIsPreservedAndNeverProtectedOrWritten(OfflineLicenseStatus expected)
    {
        var scenario = CreateVerifierScenario(expected);
        var persistence = new FakePersistence();
        var protector = new XorProtector();
        var result = await Create(persistence, scenario.Verifier, protector, Ready(scenario.Fingerprint))
            .StoreAsync(scenario.Code, scenario.Date, CancellationToken.None);

        Assert.Equal(NativeLicenseStoreStatus.Rejected, result.Status);
        Assert.Equal(expected, result.Verification!.Status);
        Assert.False(result.IsEntitled);
        Assert.Equal(0, protector.ProtectCalls);
        Assert.Empty(persistence.Writes);
    }

    [Theory]
    [InlineData(FingerprintAcquisitionStatus.Unavailable, NativeLicenseStoreStatus.AcquisitionUnavailable)]
    [InlineData(FingerprintAcquisitionStatus.Unsupported, NativeLicenseStoreStatus.AcquisitionUnsupported)]
    public async Task AcquisitionFailureIsDistinctAndSkipsProtectionAndPersistence(
        FingerprintAcquisitionStatus acquisitionStatus,
        NativeLicenseStoreStatus expected)
    {
        using var signer = new SyntheticSigner();
        var persistence = new FakePersistence();
        var protector = new XorProtector();
        var acquisition = new FakeAcquisition(FailedAcquisition(acquisitionStatus));

        var result = await new NativeLicenseStore(persistence, signer.Verifier, protector, acquisition)
            .StoreAsync(signer.Sign(ValidJson(FingerprintA)), Today, CancellationToken.None);

        Assert.Equal(expected, result.Status);
        Assert.Null(result.Verification);
        Assert.Equal(0, protector.ProtectCalls);
        Assert.Empty(persistence.Writes);
    }

    [Fact]
    public async Task ChangedDateDeviceAndCorruptCiphertextCannotReuseAnEarlierGrant()
    {
        using var signer = new SyntheticSigner();
        var code = signer.Sign(ValidJson(FingerprintA, expires: "2026-09-10"));
        var persistence = new FakePersistence();
        var protector = new XorProtector();
        var acquisition = new FakeAcquisition(Ready(FingerprintA));
        var store = new NativeLicenseStore(persistence, signer.Verifier, protector, acquisition);
        Assert.Equal(NativeLicenseStoreStatus.Stored, (await store.StoreAsync(code, Today, CancellationToken.None)).Status);
        Assert.Equal(NativeLicenseStoreStatus.Verified, (await store.ReadAsync(Today, CancellationToken.None)).Status);

        var expired = await store.ReadAsync(Today.AddDays(1), CancellationToken.None);
        acquisition.Result = Ready(FingerprintB);
        var wrongDevice = await store.ReadAsync(Today, CancellationToken.None);
        persistence.Value = "wd-license:1:" + Convert.ToBase64String([1, 2, 3]);
        protector.FailUnprotect = true;
        var corrupt = await store.ReadAsync(Today, CancellationToken.None);

        Assert.Equal(OfflineLicenseStatus.Expired, expired.Verification!.Status);
        Assert.Equal(OfflineLicenseStatus.WrongDevice, wrongDevice.Verification!.Status);
        Assert.Equal(NativeLicenseStoreStatus.ProtectionUnavailable, corrupt.Status);
        Assert.False(expired.IsEntitled);
        Assert.False(wrongDevice.IsEntitled);
        Assert.False(corrupt.IsEntitled);
    }

    [Fact]
    public async Task ProtectionCompletesBeforeExactlyOneMutationAndPreWriteFailurePreservesPriorRow()
    {
        using var signer = new SyntheticSigner();
        var events = new List<string>();
        var persistence = new FakePersistence { Value = "prior-row", OnWrite = () => events.Add("write") };
        var protector = new XorProtector { OnProtect = () => events.Add("protect") };
        var store = Create(persistence, signer.Verifier, protector, Ready(FingerprintA));
        var code = signer.Sign(ValidJson(FingerprintA));

        var success = await store.StoreAsync(code, Today, CancellationToken.None);
        Assert.Equal(NativeLicenseStoreStatus.Stored, success.Status);
        Assert.Equal(new[] { "protect", "write" }, events);
        Assert.Single(persistence.Writes);

        persistence.Value = "prior-row";
        protector.FailProtect = true;
        var failed = await store.StoreAsync(code, Today, CancellationToken.None);
        Assert.Equal(NativeLicenseStoreStatus.ProtectionUnavailable, failed.Status);
        Assert.Equal("prior-row", persistence.Value);
        Assert.Single(persistence.Writes);
    }

    [Fact]
    public async Task OversizedProtectedOutputIsUnavailableBeforePersistence()
    {
        using var signer = new SyntheticSigner();
        var persistence = new FakePersistence { Value = "prior-row" };
        var protector = new OversizedProtector();

        var result = await new NativeLicenseStore(persistence, signer.Verifier, protector, new FakeAcquisition(Ready(FingerprintA)))
            .StoreAsync(signer.Sign(ValidJson(FingerprintA)), Today, CancellationToken.None);

        Assert.Equal(NativeLicenseStoreStatus.ProtectionUnavailable, result.Status);
        Assert.Empty(persistence.Writes);
        Assert.Equal("prior-row", persistence.Value);
    }

    [Theory]
    [InlineData("", NativeLicenseStoreStatus.CorruptStorage)]
    [InlineData("wd-license:2:QQ==", NativeLicenseStoreStatus.CorruptStorage)]
    [InlineData("wd-license:1:", NativeLicenseStoreStatus.CorruptStorage)]
    [InlineData("wd-license:1: Q==", NativeLicenseStoreStatus.CorruptStorage)]
    [InlineData("wd-license:1:QQ", NativeLicenseStoreStatus.CorruptStorage)]
    [InlineData("wd-license:1:QR==", NativeLicenseStoreStatus.CorruptStorage)]
    public async Task EnvelopeParserRejectsUnknownEmptyWhitespaceUnpaddedAndNoncanonicalValues(string value, NativeLicenseStoreStatus expected)
    {
        var protector = new XorProtector();
        var persistence = new FakePersistence { Value = value };

        var result = await Create(persistence, new OfflineLicenseVerifier(new CountingSignatureVerifier()), protector, Ready(FingerprintA))
            .ReadAsync(Today, CancellationToken.None);

        Assert.Equal(expected, result.Status);
        Assert.Equal(0, protector.UnprotectCalls);
    }

    [Fact]
    public async Task EnvelopeAndCiphertextBoundsAreCheckedBeforeUnprotect()
    {
        var protector = new XorProtector();
        var persistence = new FakePersistence { Value = "wd-license:1:" + new string('A', 87_385) };
        var store = Create(persistence, new OfflineLicenseVerifier(new CountingSignatureVerifier()), protector, Ready(FingerprintA));

        Assert.Equal(NativeLicenseStoreStatus.CorruptStorage, (await store.ReadAsync(Today, CancellationToken.None)).Status);
        persistence.Value = "wd-license:1:" + Convert.ToBase64String(new byte[65_537]);
        Assert.Equal(NativeLicenseStoreStatus.CorruptStorage, (await store.ReadAsync(Today, CancellationToken.None)).Status);
        Assert.Equal(0, protector.UnprotectCalls);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("nul")]
    [InlineData("bom")]
    [InlineData("invalid-utf8")]
    [InlineData("too-many-units")]
    public async Task DecryptedTextMustBeBoundedStrictUtf8WithoutBomOrNul(string scenario)
    {
        var plaintext = scenario switch
        {
            "empty" => Array.Empty<byte>(),
            "nul" => Encoding.UTF8.GetBytes("AA\0BB"),
            "bom" => [0xef, 0xbb, 0xbf, (byte)'A'],
            "invalid-utf8" => [0xff],
            "too-many-units" => Encoding.UTF8.GetBytes(new string('A', 8193)),
            _ => throw new InvalidOperationException(),
        };
        var protector = new FixedUnprotectProtector(plaintext);
        var persistence = new FakePersistence { Value = "wd-license:1:QQ==" };

        var result = await new NativeLicenseStore(persistence, new OfflineLicenseVerifier(new CountingSignatureVerifier()), protector, new FakeAcquisition(Ready(FingerprintA)))
            .ReadAsync(Today, CancellationToken.None);

        Assert.Equal(NativeLicenseStoreStatus.CorruptStorage, result.Status);
        Assert.All(protector.ReturnedBuffers, buffer => Assert.All(buffer, value => Assert.Equal(0, value)));
    }

    [Fact]
    public async Task ReadProtectWriteAndDeleteFailuresMapWithoutLeakingRawErrors()
    {
        using var signer = new SyntheticSigner();
        var code = signer.Sign(ValidJson(FingerprintA));
        var persistence = new FakePersistence { ReadException = new IOException("private-read-path") };
        var protector = new XorProtector();
        var store = Create(persistence, signer.Verifier, protector, Ready(FingerprintA));

        var read = await store.ReadAsync(Today, CancellationToken.None);
        persistence.ReadException = null;
        protector.ThrowProtect = new DllNotFoundException("private-protect-native");
        var protect = await store.StoreAsync(code, Today, CancellationToken.None);
        protector.ThrowProtect = null;
        persistence.WriteException = new IOException("private-write-path");
        var write = await store.StoreAsync(code, Today, CancellationToken.None);
        persistence.DeleteException = new IOException("private-delete-path");
        var delete = await store.RemoveAsync(CancellationToken.None);

        Assert.Equal(NativeLicenseStoreStatus.StorageUnavailable, read.Status);
        Assert.Equal(NativeLicenseStoreStatus.ProtectionUnavailable, protect.Status);
        Assert.Equal(NativeLicenseStoreStatus.WriteUncertain, write.Status);
        Assert.Equal(NativeLicenseStoreStatus.WriteUncertain, delete.Status);
        AssertRedacted(read, "private-read-path", "private-protect-native", "private-write-path", "private-delete-path");
        AssertRedacted(protect, "private-read-path", "private-protect-native", "private-write-path", "private-delete-path");
        AssertRedacted(write, "private-read-path", "private-protect-native", "private-write-path", "private-delete-path");
        AssertRedacted(delete, "private-read-path", "private-protect-native", "private-write-path", "private-delete-path");
    }

    [Fact]
    public async Task UnprotectExceptionIsProtectionUnavailableAndNeverAcquiresOrVerifies()
    {
        var persistence = new FakePersistence { Value = "wd-license:1:QQ==" };
        var protector = new ThrowingUnprotectProtector();
        var acquisition = new FakeAcquisition(Ready(FingerprintA));

        var result = await new NativeLicenseStore(persistence, new OfflineLicenseVerifier(new CountingSignatureVerifier()), protector, acquisition)
            .ReadAsync(Today, CancellationToken.None);

        Assert.Equal(NativeLicenseStoreStatus.ProtectionUnavailable, result.Status);
        Assert.Equal(0, acquisition.Calls);
        Assert.DoesNotContain("private-unprotect", result.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancellationExceptionAfterMutationHandoffIsWriteUncertain()
    {
        using var signer = new SyntheticSigner();
        var persistence = new FakePersistence { WriteException = new OperationCanceledException("backend cancellation after handoff") };
        var store = Create(persistence, signer.Verifier, new XorProtector(), Ready(FingerprintA));

        var write = await store.StoreAsync(signer.Sign(ValidJson(FingerprintA)), Today, CancellationToken.None);
        persistence.WriteException = null;
        persistence.DeleteException = new OperationCanceledException("backend cancellation after handoff");
        var delete = await store.RemoveAsync(CancellationToken.None);

        Assert.Equal(NativeLicenseStoreStatus.WriteUncertain, write.Status);
        Assert.Equal(NativeLicenseStoreStatus.WriteUncertain, delete.Status);
    }

    [Fact]
    public async Task CancellationBeforeMutationPropagatesAndLeavesExistingValueUntouched()
    {
        using var signer = new SyntheticSigner();
        using var cancellation = new CancellationTokenSource();
        var persistence = new FakePersistence { Value = "prior-row" };
        var protector = new XorProtector { OnProtect = cancellation.Cancel };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Create(persistence, signer.Verifier, protector, Ready(FingerprintA))
                .StoreAsync(signer.Sign(ValidJson(FingerprintA)), Today, cancellation.Token));

        Assert.Equal("prior-row", persistence.Value);
        Assert.Empty(persistence.Writes);
    }

    [Fact]
    public async Task CancellationDuringCommittedMutationDoesNotDiscardSuccessfulResult()
    {
        using var signer = new SyntheticSigner();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var persistence = new FakePersistence
        {
            WriteBarrier = async () => { entered.SetResult(); await release.Task; }
        };
        var store = Create(persistence, signer.Verifier, new XorProtector(), Ready(FingerprintA));

        var pending = store.StoreAsync(signer.Sign(ValidJson(FingerprintA)), Today, cancellation.Token);
        await entered.Task;
        cancellation.Cancel();
        release.SetResult();

        Assert.Equal(NativeLicenseStoreStatus.Stored, (await pending).Status);
    }

    [Fact]
    public async Task GateCancellationDoesNotEnterBackendAndGateIsReleasedAfterMutationFailure()
    {
        using var signer = new SyntheticSigner();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var persistence = new FakePersistence
        {
            WriteBarrier = async () => { entered.SetResult(); await release.Task; }
        };
        var store = Create(persistence, signer.Verifier, new XorProtector(), Ready(FingerprintA));
        var first = store.StoreAsync(signer.Sign(ValidJson(FingerprintA)), Today, CancellationToken.None);
        await entered.Task;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ReadAsync(Today, cancellation.Token));
        Assert.Equal(0, persistence.ReadCount);
        release.SetResult();
        await first;

        persistence.WriteException = new IOException("synthetic");
        Assert.Equal(NativeLicenseStoreStatus.WriteUncertain, (await store.StoreAsync(signer.Sign(ValidJson(FingerprintA)), Today, CancellationToken.None)).Status);
        persistence.WriteException = null;
        Assert.Equal(NativeLicenseStoreStatus.Verified, (await store.ReadAsync(Today, CancellationToken.None)).Status);
    }

    [Fact]
    public async Task StoreReadAndRemoveAreSerializedAndRemovalTouchesOnlyNamedSetting()
    {
        using var signer = new SyntheticSigner();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var persistence = new FakePersistence
        {
            OtherValues = { ["safe"] = "keep" },
            WriteBarrier = async () => { entered.SetResult(); await release.Task; }
        };
        var store = Create(persistence, signer.Verifier, new XorProtector(), Ready(FingerprintA));
        var write = store.StoreAsync(signer.Sign(ValidJson(FingerprintA)), Today, CancellationToken.None);
        await entered.Task;
        var read = store.ReadAsync(Today, CancellationToken.None);
        var remove = store.RemoveAsync(CancellationToken.None);
        Assert.Equal(1, persistence.MaximumConcurrentCalls);
        Assert.Equal(0, persistence.ReadCount);
        Assert.Empty(persistence.Deletes);
        release.SetResult();

        Assert.Equal(NativeLicenseStoreStatus.Stored, (await write).Status);
        Assert.Equal(NativeLicenseStoreStatus.Verified, (await read).Status);
        Assert.Equal(NativeLicenseStoreStatus.Removed, (await remove).Status);
        Assert.Equal(new[] { "native_license_dpapi_v1" }, persistence.Deletes);
        Assert.Equal("keep", persistence.OtherValues["safe"]);
    }

    [Fact]
    public async Task DisposableNativeDatabaseStoresOnlyEnvelopeAndSettingsExportExcludesLicenseMaterial()
    {
        var fixtureRoot = CreateOwnedFixtureRoot();
        try
        {
            using var signer = new SyntheticSigner();
            var paths = new AppPaths(Path.Combine(fixtureRoot, "native"));
            var nativeStore = new NativeStore(paths);
            await nativeStore.InitializeAsync();
            await nativeStore.SetSettingAsync("hotkey_enabled", "true");
            var code = signer.Sign(ValidJson(FingerprintA));
            var service = new NativeLicenseStore(new NativeStoreLicensePersistence(nativeStore), signer.Verifier, new XorProtector(), new FakeAcquisition(Ready(FingerprintA)));

            Assert.Equal(NativeLicenseStoreStatus.Stored, (await service.StoreAsync(code, Today, CancellationToken.None)).Status);
            var stored = await nativeStore.GetSettingAsync("native_license_dpapi_v1");
            Assert.NotNull(stored);
            Assert.StartsWith("wd-license:1:", stored, StringComparison.Ordinal);
            Assert.DoesNotContain(code, stored, StringComparison.Ordinal);
            var output = Path.Combine(fixtureRoot, "settings-export.json");
            await new NativeDataTransfer(paths).ExportAsync(output, DataTransferCategories.Settings);
            var export = await File.ReadAllTextAsync(output);
            using var json = JsonDocument.Parse(export);
            Assert.True(json.RootElement.GetProperty("settings").GetProperty("hotkeyEnabled").GetBoolean());
            Assert.DoesNotContain("native_license_dpapi_v1", export, StringComparison.Ordinal);
            Assert.DoesNotContain("wd-license:1:", export, StringComparison.Ordinal);
            Assert.DoesNotContain(code, export, StringComparison.Ordinal);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(fixtureRoot, recursive: true);
            Assert.False(Directory.Exists(fixtureRoot));
        }
    }

    [Fact]
    public void WindowsFactoryDoesNotInitializeDatabaseAcquireIdentityOrInvokeProtection()
    {
        var fixtureRoot = CreateOwnedFixtureRoot();
        try
        {
            using var signer = new SyntheticSigner();
            var paths = new AppPaths(Path.Combine(fixtureRoot, "native"));
            var nativeStore = new NativeStore(paths);
            var source = new NeverReadFingerprintSource();
            var acquisition = new LegacyFingerprintAcquisition(source);

            var service = NativeLicenseStore.CreateWindows(nativeStore, signer.Verifier, acquisition);

            Assert.NotNull(service);
            Assert.False(File.Exists(paths.Database));
            Assert.Equal(0, source.Reads);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(fixtureRoot, recursive: true);
            Assert.False(Directory.Exists(fixtureRoot));
        }
    }

    [Fact]
    public async Task PrepareImportVerifiesAndProtectsWithoutWritingOrExposingTheEnvelope()
    {
        using var signer = new SyntheticSigner();
        var code = signer.Sign(ValidJson(FingerprintA));
        var persistence = new FakePersistence();
        var protector = new XorProtector();
        var store = Create(persistence, signer.Verifier, protector, Ready(FingerprintA));

        var result = await store.PrepareImportAsync(code, Today, CancellationToken.None);

        Assert.Equal(NativeLicenseStoreStatus.Verified, result.Status);
        Assert.Equal(OfflineLicenseStatus.ValidBound, result.Verification!.Status);
        Assert.NotNull(result.Preparation);
        Assert.Empty(persistence.Writes);
        Assert.All(protector.ProtectedPlaintextMemory.ToArray(), value => Assert.Equal(0, value));
        Assert.DoesNotContain(code, result.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(FingerprintA, result.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(code, result.Preparation!.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(result.Preparation.GetType().GetProperties(), property => property.GetMethod?.IsPublic == true);
    }

    [Theory]
    [InlineData(OfflineLicenseStatus.Malformed)]
    [InlineData(OfflineLicenseStatus.InvalidSignature)]
    [InlineData(OfflineLicenseStatus.CryptoUnavailable)]
    [InlineData(OfflineLicenseStatus.UnsupportedVersion)]
    [InlineData(OfflineLicenseStatus.NeedsMigration)]
    [InlineData(OfflineLicenseStatus.Expired)]
    [InlineData(OfflineLicenseStatus.WrongDevice)]
    [InlineData(OfflineLicenseStatus.NeedsActivation)]
    public async Task PrepareImportPreservesEveryFiniteVerifierRejectionWithoutWriting(OfflineLicenseStatus expected)
    {
        var scenario = CreateVerifierScenario(expected);
        var persistence = new FakePersistence();
        var protector = new XorProtector();
        var result = await Create(persistence, scenario.Verifier, protector, Ready(scenario.Fingerprint))
            .PrepareImportAsync(scenario.Code, scenario.Date, CancellationToken.None);

        Assert.Equal(NativeLicenseStoreStatus.Rejected, result.Status);
        Assert.Equal(expected, result.Verification!.Status);
        Assert.Null(result.Preparation);
        Assert.Empty(persistence.Writes);
        Assert.Equal(0, protector.ProtectCalls);
    }

    [Theory]
    [InlineData(FingerprintAcquisitionStatus.Unavailable, NativeLicenseStoreStatus.AcquisitionUnavailable)]
    [InlineData(FingerprintAcquisitionStatus.Unsupported, NativeLicenseStoreStatus.AcquisitionUnsupported)]
    public async Task PrepareImportSuppressesAcquisitionFailureBeforeProtectionOrCallback(
        FingerprintAcquisitionStatus acquisitionStatus,
        NativeLicenseStoreStatus expected)
    {
        using var signer = new SyntheticSigner();
        var persistence = new FakePersistence();
        var protector = new XorProtector();
        var acquisition = new FakeAcquisition(FailedAcquisition(acquisitionStatus));
        var result = await new NativeLicenseStore(persistence, signer.Verifier, protector, acquisition)
            .PrepareImportAsync(signer.Sign(ValidJson(FingerprintA)), Today, CancellationToken.None);

        Assert.Equal(expected, result.Status);
        Assert.Null(result.Preparation);
        Assert.Empty(persistence.Writes);
        Assert.Equal(0, protector.ProtectCalls);
    }

    [Fact]
    public async Task PrepareImportMapsProtectionFailureWithoutWritingOrReturningACapability()
    {
        using var signer = new SyntheticSigner();
        var persistence = new FakePersistence();
        var protector = new XorProtector { FailProtect = true };
        var result = await Create(persistence, signer.Verifier, protector, Ready(FingerprintA))
            .PrepareImportAsync(signer.Sign(ValidJson(FingerprintA)), Today, CancellationToken.None);

        Assert.Equal(NativeLicenseStoreStatus.ProtectionUnavailable, result.Status);
        Assert.Null(result.Preparation);
        Assert.Empty(persistence.Writes);
        Assert.Equal(1, protector.ProtectCalls);
    }

    [Fact]
    public async Task CommitRechecksCurrentDateAndDeviceBeforeInvokingCallback()
    {
        using var signer = new SyntheticSigner();
        var persistence = new FakePersistence();
        var acquisition = new FakeAcquisition(Ready(FingerprintA));
        var store = new NativeLicenseStore(persistence, signer.Verifier, new XorProtector(), acquisition);
        var prepared = (await store.PrepareImportAsync(signer.Sign(ValidJson(FingerprintA)), Today, CancellationToken.None)).Preparation!;
        var callbackCalls = 0;
        NativeLicenseImportPersistenceCallback callback = (_, _) => { callbackCalls++; return Task.CompletedTask; };

        acquisition.Result = Ready(FingerprintB);
        var result = await store.CommitPreparedImportAsync(prepared, Today, callback, CancellationToken.None);

        Assert.Equal(NativeLicenseStoreStatus.Rejected, result.Status);
        Assert.Equal(0, callbackCalls);
        Assert.Empty(persistence.Writes);
    }

    [Fact]
    public async Task CommitRechecksCurrentDateForAnExpiredPreparedEnvelope()
    {
        using var signer = new SyntheticSigner();
        var persistence = new FakePersistence();
        var store = Create(persistence, signer.Verifier, new XorProtector(), Ready(FingerprintA));
        var prepared = (await store.PrepareImportAsync(
            signer.Sign(ValidJson(FingerprintA, type: "subscription", expires: "2026-09-10")),
            Today,
            CancellationToken.None)).Preparation!;
        var callbackCalls = 0;

        var result = await store.CommitPreparedImportAsync(
            prepared,
            Today.AddDays(1),
            (_, _) => { callbackCalls++; return Task.CompletedTask; },
            CancellationToken.None);

        Assert.Equal(NativeLicenseStoreStatus.Rejected, result.Status);
        Assert.Equal(0, callbackCalls);
        Assert.Empty(persistence.Writes);
    }

    [Fact]
    public async Task CommitInvokesOnlyTheInternalCallbackAndNeverStandaloneLicenseWrite()
    {
        using var signer = new SyntheticSigner();
        var persistence = new FakePersistence();
        var store = Create(persistence, signer.Verifier, new XorProtector(), Ready(FingerprintA));
        var prepared = (await store.PrepareImportAsync(signer.Sign(ValidJson(FingerprintA)), Today, CancellationToken.None)).Preparation!;
        var callbackCalls = 0;
        NativeLicenseImportPersistenceCallback callback = (_, _) => { callbackCalls++; return Task.CompletedTask; };

        var result = await store.CommitPreparedImportAsync(prepared, Today, callback, CancellationToken.None);

        Assert.Equal(NativeLicenseStoreStatus.Stored, result.Status);
        Assert.Equal(1, callbackCalls);
        Assert.Empty(persistence.Writes);
        Assert.False(result.IsEntitled);
    }

    [Fact]
    public async Task CommitRejectsForeignAndConsumedCapabilitiesBeforeCallback()
    {
        using var signer = new SyntheticSigner();
        var persistenceA = new FakePersistence();
        var persistenceB = new FakePersistence();
        var protectorA = new XorProtector();
        var acquisitionA = new FakeAcquisition(Ready(FingerprintA));
        var signatureVerifier = new CountingNsecSignatureVerifier(signer.PublicPem);
        var storeA = new NativeLicenseStore(persistenceA, new OfflineLicenseVerifier(signatureVerifier), protectorA, acquisitionA);
        var storeB = Create(persistenceB, signer.Verifier, new XorProtector(), Ready(FingerprintA));
        var prepared = (await storeA.PrepareImportAsync(signer.Sign(ValidJson(FingerprintA)), Today, CancellationToken.None)).Preparation!;
        var callbackCalls = 0;
        NativeLicenseImportPersistenceCallback callback = (_, _) => { callbackCalls++; return Task.CompletedTask; };

        var foreign = await storeB.CommitPreparedImportAsync(prepared, Today, callback, CancellationToken.None);
        var first = await storeA.CommitPreparedImportAsync(prepared, Today, callback, CancellationToken.None);
        var unprotectCalls = protectorA.UnprotectCalls;
        var acquisitionCalls = acquisitionA.Calls;
        var verifierCalls = signatureVerifier.Calls;
        protectorA.FailUnprotect = true;
        acquisitionA.Result = FailedAcquisition(FingerprintAcquisitionStatus.Unavailable);
        var replay = await storeA.CommitPreparedImportAsync(prepared, Today, callback, CancellationToken.None);

        Assert.Equal(NativeLicenseStoreStatus.Rejected, foreign.Status);
        Assert.Equal(NativeLicenseStoreStatus.Stored, first.Status);
        Assert.Equal(NativeLicenseStoreStatus.Rejected, replay.Status);
        Assert.Equal(1, callbackCalls);
        Assert.Empty(persistenceA.Writes);
        Assert.Empty(persistenceB.Writes);
        Assert.Equal(unprotectCalls, protectorA.UnprotectCalls);
        Assert.Equal(acquisitionCalls, acquisitionA.Calls);
        Assert.Equal(verifierCalls, signatureVerifier.Calls);
    }

    [Fact]
    public void PrivatePreparationOutcomeToStringIsRedacted()
    {
        var helperType = typeof(NativeLicenseStore).GetNestedType("PreparedEnvelopeOutcome", System.Reflection.BindingFlags.NonPublic)!;
        var helper = Activator.CreateInstance(
            helperType,
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            binder: null,
            args: [NativeLicenseStoreStatus.Verified, new OfflineLicenseResult(OfflineLicenseStatus.ValidBound), "private-envelope"],
            culture: null)!;

        Assert.DoesNotContain("private-envelope", helper.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("private-envelope", helperType.GetMethod("ToString")!.Invoke(helper, null)!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DisposeDuringAdmittedCallbackPreservesOutcomeAndRejectsQueuedNormalOperation()
    {
        using var signer = new SyntheticSigner();
        var persistence = new FakePersistence();
        var store = Create(persistence, signer.Verifier, new XorProtector(), Ready(FingerprintA));
        var prepared = (await store.PrepareImportAsync(signer.Sign(ValidJson(FingerprintA)), Today, CancellationToken.None)).Preparation!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        NativeLicenseImportPersistenceCallback callback = async (_, _) =>
        {
            entered.SetResult();
            await release.Task;
        };

        var commit = store.CommitPreparedImportAsync(prepared, Today, callback, CancellationToken.None);
        await entered.Task;
        var queuedRead = store.ReadAsync(Today, CancellationToken.None);
        store.Dispose();
        release.SetResult();

        Assert.Equal(NativeLicenseStoreStatus.Stored, (await commit).Status);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => queuedRead);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => store.ReadAsync(Today, CancellationToken.None));
    }

    [Fact]
    public async Task CommitRejectsCapabilityAfterOwningStoreIsDisposed()
    {
        using var signer = new SyntheticSigner();
        var persistence = new FakePersistence();
        var store = Create(persistence, signer.Verifier, new XorProtector(), Ready(FingerprintA));
        var prepared = (await store.PrepareImportAsync(signer.Sign(ValidJson(FingerprintA)), Today, CancellationToken.None)).Preparation!;
        var callbackCalls = 0;
        store.Dispose();

        var result = await store.CommitPreparedImportAsync(
            prepared,
            Today,
            (_, _) => { callbackCalls++; return Task.CompletedTask; },
            CancellationToken.None);

        Assert.Equal(NativeLicenseStoreStatus.Rejected, result.Status);
        Assert.Equal(0, callbackCalls);
        Assert.Empty(persistence.Writes);
    }

    [Fact]
    public async Task CallbackFailureConsumesCapabilityAndReleasesLicenseGate()
    {
        using var signer = new SyntheticSigner();
        var persistence = new FakePersistence();
        var store = Create(persistence, signer.Verifier, new XorProtector(), Ready(FingerprintA));
        var prepared = (await store.PrepareImportAsync(signer.Sign(ValidJson(FingerprintA)), Today, CancellationToken.None)).Preparation!;
        NativeLicenseImportPersistenceCallback failing = (_, _) => throw new InvalidOperationException("synthetic callback failure");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.CommitPreparedImportAsync(prepared, Today, failing, CancellationToken.None));

        var replay = await store.CommitPreparedImportAsync(prepared, Today, (_, _) => Task.CompletedTask, CancellationToken.None);
        Assert.Equal(NativeLicenseStoreStatus.Rejected, replay.Status);
        Assert.Equal(NativeLicenseStoreStatus.Missing, (await store.ReadAsync(Today, CancellationToken.None)).Status);
    }

    [Fact]
    public async Task CommitHoldsTheSameGateAcrossCallbackAndDoesNotRecheckCancellationAfterSuccess()
    {
        using var signer = new SyntheticSigner();
        using var cancellation = new CancellationTokenSource();
        var persistence = new FakePersistence();
        var store = Create(persistence, signer.Verifier, new XorProtector(), Ready(FingerprintA));
        var prepared = (await store.PrepareImportAsync(signer.Sign(ValidJson(FingerprintA)), Today, CancellationToken.None)).Preparation!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        NativeLicenseImportPersistenceCallback callback = async (_, _) => { entered.SetResult(); await release.Task; cancellation.Cancel(); };

        var commit = store.CommitPreparedImportAsync(prepared, Today, callback, cancellation.Token);
        await entered.Task;
        var read = store.ReadAsync(Today, CancellationToken.None);
        Assert.Equal(0, persistence.ReadCount);
        release.SetResult();

        Assert.Equal(NativeLicenseStoreStatus.Stored, (await commit).Status);
        Assert.Equal(NativeLicenseStoreStatus.Missing, (await read).Status);
    }

    [Fact]
    public async Task PrecommitCancellationSuppressesCallbackAndLeavesExistingLicenseUntouched()
    {
        using var signer = new SyntheticSigner();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var persistence = new FakePersistence { Value = "prior-row" };
        var store = Create(persistence, signer.Verifier, new XorProtector(), Ready(FingerprintA));
        var prepared = (await store.PrepareImportAsync(signer.Sign(ValidJson(FingerprintA)), Today, CancellationToken.None)).Preparation!;
        var callbackCalls = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.CommitPreparedImportAsync(prepared, Today, (_, _) => { callbackCalls++; return Task.CompletedTask; }, cancellation.Token));

        Assert.Equal(0, callbackCalls);
        Assert.Equal("prior-row", persistence.Value);
        Assert.Empty(persistence.Writes);
    }

    private static NativeLicenseStore Create(FakePersistence persistence, OfflineLicenseVerifier verifier, INativeLicenseDataProtector protector, FingerprintAcquisitionResult acquisition) =>
        new(persistence, verifier, protector, new FakeAcquisition(acquisition));

    private static FingerprintAcquisitionResult Ready(string fingerprint) =>
        new(FingerprintAcquisitionStatus.Ready, fingerprint, FingerprintBasis.Registry, []);

    private static FingerprintAcquisitionResult FailedAcquisition(FingerprintAcquisitionStatus status) => status switch
    {
        FingerprintAcquisitionStatus.Unavailable => new(status, null, null, [new FingerprintDiagnostic(FingerprintField.Acquisition, FingerprintIssue.SourceFailure)]),
        FingerprintAcquisitionStatus.Unsupported => new(status, null, null, [new FingerprintDiagnostic(FingerprintField.Acquisition, FingerprintIssue.UnsupportedPlatform)]),
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    private static string ValidJson(string? fingerprint, string version = "2", string type = "lifetime", string? expires = null)
    {
        var device = fingerprint is null ? string.Empty : $",\"device\":\"{fingerprint}\"";
        var expiry = expires is null ? string.Empty : $",\"expires\":\"{expires}\"";
        return $"{{\"v\":{version},\"email\":\"synthetic@example.test\",\"issued\":\"2026-09-10\",\"type\":\"{type}\",\"max_devices\":1{expiry}{device}}}";
    }

    private static VerifierScenario CreateVerifierScenario(OfflineLicenseStatus status)
    {
        using var signer = new SyntheticSigner();
        return status switch
        {
            OfflineLicenseStatus.Malformed => new(signer.Verifier, "not-code", Today, FingerprintA),
            OfflineLicenseStatus.InvalidSignature => InvalidSignatureScenario(signer.Sign(ValidJson(FingerprintA))),
            OfflineLicenseStatus.CryptoUnavailable => new(new OfflineLicenseVerifier(new ThrowingSignatureVerifier()), signer.Sign(ValidJson(FingerprintA)), Today, FingerprintA),
            OfflineLicenseStatus.UnsupportedVersion => new(signer.Verifier, signer.Sign(ValidJson(FingerprintA, version: "3")), Today, FingerprintA),
            OfflineLicenseStatus.NeedsMigration => new(signer.Verifier, signer.Sign("{\"v\":1}"), Today, FingerprintA),
            OfflineLicenseStatus.Expired => new(signer.Verifier, signer.Sign(ValidJson(FingerprintA, type: "subscription", expires: "2026-09-09")), Today, FingerprintA),
            OfflineLicenseStatus.WrongDevice => new(signer.Verifier, signer.Sign(ValidJson(FingerprintA)), Today, FingerprintB),
            OfflineLicenseStatus.NeedsActivation => new(signer.Verifier, signer.Sign(ValidJson(null)), Today, FingerprintA),
            _ => throw new ArgumentOutOfRangeException(nameof(status)),
        };
    }

    private static VerifierScenario InvalidSignatureScenario(string code)
    {
        using var other = new SyntheticSigner();
        return new(other.Verifier, code, Today, FingerprintA);
    }

    private static void AssertRedacted(NativeLicenseStoreResult result, params string[] markers)
    {
        var text = result.ToString();
        foreach (var marker in markers) Assert.DoesNotContain(marker, text, StringComparison.Ordinal);
        Assert.Contains(result.Status.ToString(), text, StringComparison.Ordinal);
    }

    private static string CreateOwnedFixtureRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null &&
               !(Directory.Exists(Path.Combine(current.FullName, "native-v3", "src")) &&
                 (File.Exists(Path.Combine(current.FullName, ".git")) || Directory.Exists(Path.Combine(current.FullName, ".git")))))
            current = current.Parent;
        Assert.NotNull(current);
        var worktreePath = current!.FullName;
        if (worktreePath.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase)) worktreePath = worktreePath[4..];
        var worktree = new DirectoryInfo(worktreePath);
        var tools = Path.GetFullPath(Path.Combine(worktreePath, ".tools"));
        Assert.Equal(".tools", Path.GetFileName(tools));
        Assert.StartsWith(Path.GetFullPath(worktree.FullName) + Path.DirectorySeparatorChar, tools + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        var owned = Path.GetFullPath(Path.Combine(tools, "task-13b-fixtures"));
        Assert.StartsWith(tools + Path.DirectorySeparatorChar, owned + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        Directory.CreateDirectory(owned);
        Assert.False(new DirectoryInfo(owned).Attributes.HasFlag(FileAttributes.ReparsePoint));
        var unique = Path.Combine(owned, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(unique);
        AssertNoReparsePoints(worktree, new DirectoryInfo(unique));
        return unique;
    }

    private static void AssertNoReparsePoints(DirectoryInfo worktree, DirectoryInfo descendant)
    {
        var current = descendant;
        while (true)
        {
            Assert.False(current.Attributes.HasFlag(FileAttributes.ReparsePoint), $"Fixture path alias is not permitted: {current.FullName}");
            if (string.Equals(current.FullName, worktree.FullName, StringComparison.OrdinalIgnoreCase)) break;
            current = current.Parent ?? throw new InvalidOperationException("Fixture path escaped its expected worktree.");
        }
    }

    private sealed record VerifierScenario(OfflineLicenseVerifier Verifier, string Code, DateOnly Date, string Fingerprint);

    private sealed class FakeAcquisition(FingerprintAcquisitionResult result) : INativeLicenseFingerprintAcquisition
    {
        public FingerprintAcquisitionResult Result { get; set; } = result;
        public int Calls { get; private set; }
        public FingerprintAcquisitionResult GetSnapshot() { Calls++; return Result; }
    }

    private sealed class FakePersistence : INativeLicensePersistence
    {
        private int _active;
        public string? Value { get; set; }
        public Exception? ReadException { get; set; }
        public Exception? WriteException { get; set; }
        public Exception? DeleteException { get; set; }
        public Func<Task>? WriteBarrier { get; set; }
        public Action? OnWrite { get; set; }
        public int ReadCount { get; private set; }
        public int MaximumConcurrentCalls { get; private set; }
        public List<(string Key, string Value)> Writes { get; } = [];
        public List<string> Deletes { get; } = [];
        public Dictionary<string, string> OtherValues { get; } = new(StringComparer.Ordinal);

        public async Task<string?> ReadAsync(string key, CancellationToken cancellationToken)
        {
            Enter();
            try { ReadCount++; cancellationToken.ThrowIfCancellationRequested(); if (ReadException is not null) throw ReadException; await Task.Yield(); return Value; }
            finally { Exit(); }
        }

        public async Task WriteAsync(string key, string value)
        {
            Enter();
            try
            {
                OnWrite?.Invoke();
                if (WriteBarrier is not null) await WriteBarrier();
                Writes.Add((key, value));
                if (WriteException is not null) throw WriteException;
                Value = value;
            }
            finally { Exit(); }
        }

        public Task DeleteAsync(string key)
        {
            Enter();
            try { Deletes.Add(key); if (DeleteException is not null) throw DeleteException; Value = null; return Task.CompletedTask; }
            finally { Exit(); }
        }

        private void Enter()
        {
            var current = Interlocked.Increment(ref _active);
            MaximumConcurrentCalls = Math.Max(MaximumConcurrentCalls, current);
        }

        private void Exit() => Interlocked.Decrement(ref _active);
    }

    private class XorProtector : INativeLicenseDataProtector
    {
        public int ProtectCalls { get; private set; }
        public int UnprotectCalls { get; private set; }
        public bool FailProtect { get; set; }
        public bool FailUnprotect { get; set; }
        public Exception? ThrowProtect { get; set; }
        public Action? OnProtect { get; set; }
        public string? LastProtectedText { get; private set; }
        public string? LastUnprotectedText { get; private set; }
        public ReadOnlyMemory<byte> ProtectedPlaintextMemory { get; private set; }
        public List<byte[]> ReturnedPlaintextBuffers { get; } = [];

        public virtual bool TryProtect(ReadOnlyMemory<byte> plaintext, out byte[] ciphertext)
        {
            ProtectCalls++;
            ProtectedPlaintextMemory = plaintext;
            LastProtectedText = new UTF8Encoding(false, true).GetString(plaintext.Span);
            OnProtect?.Invoke();
            if (ThrowProtect is not null) throw ThrowProtect;
            ciphertext = FailProtect ? [] : plaintext.ToArray();
            if (!FailProtect) for (var i = 0; i < ciphertext.Length; i++) ciphertext[i] ^= 0xa5;
            return !FailProtect;
        }

        public virtual bool TryUnprotect(ReadOnlyMemory<byte> ciphertext, out byte[] plaintext)
        {
            UnprotectCalls++;
            plaintext = FailUnprotect ? [] : ciphertext.ToArray();
            if (FailUnprotect) return false;
            for (var i = 0; i < plaintext.Length; i++) plaintext[i] ^= 0xa5;
            LastUnprotectedText = new UTF8Encoding(false, true).GetString(plaintext);
            ReturnedPlaintextBuffers.Add(plaintext);
            return true;
        }
    }

    private sealed class FixedUnprotectProtector(byte[] bytes) : INativeLicenseDataProtector
    {
        public List<byte[]> ReturnedBuffers { get; } = [];
        public bool TryProtect(ReadOnlyMemory<byte> plaintext, out byte[] ciphertext) { ciphertext = []; return false; }
        public bool TryUnprotect(ReadOnlyMemory<byte> ciphertext, out byte[] plaintext)
        {
            plaintext = bytes.ToArray();
            ReturnedBuffers.Add(plaintext);
            return true;
        }
    }

    private sealed class OversizedProtector : INativeLicenseDataProtector
    {
        public bool TryProtect(ReadOnlyMemory<byte> plaintext, out byte[] ciphertext) { ciphertext = new byte[65_537]; return true; }
        public bool TryUnprotect(ReadOnlyMemory<byte> ciphertext, out byte[] plaintext) { plaintext = []; return false; }
    }

    private sealed class ThrowingUnprotectProtector : INativeLicenseDataProtector
    {
        public bool TryProtect(ReadOnlyMemory<byte> plaintext, out byte[] ciphertext) { ciphertext = []; return false; }
        public bool TryUnprotect(ReadOnlyMemory<byte> ciphertext, out byte[] plaintext) => throw new DllNotFoundException("private-unprotect");
    }

    private sealed class NeverReadFingerprintSource : ILegacyFingerprintSource
    {
        public int Reads { get; private set; }
        public LegacyRegistryFingerprintSnapshot ReadRegistry64Snapshot() { Reads++; throw new InvalidOperationException("must remain inert"); }
        public LegacyFallbackIdentitySnapshot ReadLegacyFallbackIdentity() { Reads++; throw new InvalidOperationException("must remain inert"); }
    }

    private sealed class CountingSignatureVerifier : IOfflineEd25519Verifier
    {
        public int Calls { get; private set; }
        public bool Verify(ReadOnlySpan<byte> signedBytes, ReadOnlySpan<byte> signature) { Calls++; return false; }
    }

    private sealed class CountingNsecSignatureVerifier : IOfflineEd25519Verifier
    {
        private readonly SignatureAlgorithm _algorithm = SignatureAlgorithm.Ed25519;
        private readonly PublicKey _publicKey;

        public CountingNsecSignatureVerifier(string publicPem)
        {
            _publicKey = PublicKey.Import(_algorithm, Encoding.ASCII.GetBytes(publicPem), KeyBlobFormat.PkixPublicKeyText);
        }

        public int Calls { get; private set; }

        public bool Verify(ReadOnlySpan<byte> signedBytes, ReadOnlySpan<byte> signature)
        {
            Calls++;
            return _algorithm.Verify(_publicKey, signedBytes, signature);
        }

    }

    private sealed class ThrowingSignatureVerifier : IOfflineEd25519Verifier
    {
        public bool Verify(ReadOnlySpan<byte> signedBytes, ReadOnlySpan<byte> signature) => throw new DllNotFoundException("private-error");
    }

    private sealed class SyntheticSigner : IDisposable
    {
        private readonly SignatureAlgorithm _algorithm = SignatureAlgorithm.Ed25519;
        private readonly Key _key = Key.Create(SignatureAlgorithm.Ed25519);
        public OfflineLicenseVerifier Verifier => new(Encoding.ASCII.GetString(_key.PublicKey.Export(KeyBlobFormat.PkixPublicKeyText)));
        public string PublicPem => Encoding.ASCII.GetString(_key.PublicKey.Export(KeyBlobFormat.PkixPublicKeyText));
        public string Sign(string json)
        {
            var payload = Encoding.UTF8.GetBytes(json);
            var signature = Encoding.ASCII.GetBytes(Convert.ToBase64String(_algorithm.Sign(_key, payload)));
            var envelope = new byte[payload.Length + 1 + signature.Length];
            payload.CopyTo(envelope, 0);
            envelope[payload.Length] = (byte)'.';
            signature.CopyTo(envelope, payload.Length + 1);
            return Convert.ToBase64String(envelope).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
        public void Dispose() => _key.Dispose();
    }
}

[CollectionDefinition("NativeLicenseStoreSerial", DisableParallelization = true)]
public sealed class NativeLicenseStoreSerialCollection;
