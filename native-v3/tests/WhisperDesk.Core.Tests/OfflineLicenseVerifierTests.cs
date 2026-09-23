using System.Text;
using System.Text.Json;
using NSec.Cryptography;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class OfflineLicenseVerifierTests
{
    public static TheoryData<string> IndependentPythonCodes
    {
        get
        {
            using var fixture = LoadFixture();
            var variant = fixture.RootElement.GetProperty("python_compact_sorted_ensure_ascii");
            return new TheoryData<string>
            {
                variant.GetProperty("raw_code").GetString()!,
                variant.GetProperty("grouped_code").GetString()!,
            };
        }
    }

    [Theory]
    [MemberData(nameof(IndependentPythonCodes))]
    public void IndependentPythonRawAndGroupedFixturesVerifyExactSignedBytes(string code)
    {
        using var fixture = LoadFixture();
        var publicPem = fixture.RootElement.GetProperty("public_key_pem").GetString()!;
        var verifier = new OfflineLicenseVerifier(publicPem);

        var result = verifier.Verify(code, new DateOnly(2026, 9, 10), new string('a', 64));

        Assert.Equal(OfflineLicenseStatus.ValidBound, result.Status);
        Assert.True(result.IsEntitled);
        Assert.Equal("subscription", result.LicenseType);
        Assert.Equal(new DateOnly(2026, 9, 10), result.Expires);
        Assert.Equal(2, result.Seats);
    }

    [Fact]
    public void GroupedFixturePreservesMeaningfulOuterHyphenAsData()
    {
        using var fixture = LoadFixture();
        var publicPem = fixture.RootElement.GetProperty("public_key_pem").GetString()!;
        var variant = fixture.RootElement.GetProperty("literal_unicode_meaningful_hyphen");
        var raw = variant.GetProperty("raw_code").GetString()!;
        var grouped = variant.GetProperty("grouped_code").GetString()!;
        var meaningfulIndex = variant.GetProperty("meaningful_hyphen_index").GetInt32();
        var verifier = new OfflineLicenseVerifier(publicPem);

        Assert.Equal('-', raw[meaningfulIndex]);
        Assert.Equal(OfflineLicenseStatus.ValidBound, verifier.Verify(raw, new DateOnly(2026, 9, 10), new string('a', 64)).Status);
        Assert.Equal(OfflineLicenseStatus.ValidBound, verifier.Verify(grouped, new DateOnly(2026, 9, 10), new string('a', 64)).Status);
    }

    [Fact]
    public void ExactSignedByteMutationFailsSignatureVerification()
    {
        using var fixture = LoadFixture();
        var publicPem = fixture.RootElement.GetProperty("public_key_pem").GetString()!;
        var code = fixture.RootElement.GetProperty("python_compact_sorted_ensure_ascii").GetProperty("raw_code").GetString()!;
        var envelope = DecodeOuter(code);
        var payloadMarker = Encoding.ASCII.GetBytes("synthetic");
        var offset = envelope.AsSpan().IndexOf(payloadMarker);
        Assert.True(offset >= 0);
        envelope[offset] = (byte)'S';

        var result = new OfflineLicenseVerifier(publicPem).Verify(EncodeOuter(envelope), new DateOnly(2026, 9, 10), new string('a', 64));

        Assert.Equal(OfflineLicenseStatus.InvalidSignature, result.Status);
        AssertNoMetadata(result);
    }

    [Fact]
    public void WrongPublicKeyAndMutatedSignatureAreInvalidSignature()
    {
        using var fixture = LoadFixture();
        var root = fixture.RootElement;
        var code = root.GetProperty("python_compact_sorted_ensure_ascii").GetProperty("raw_code").GetString()!;
        var wrongPem = root.GetProperty("wrong_public_key_pem").GetString()!;
        var wrongKeyResult = new OfflineLicenseVerifier(wrongPem).Verify(code, new DateOnly(2026, 9, 10), new string('a', 64));

        var envelope = DecodeOuter(code);
        envelope[^3] = envelope[^3] == (byte)'A' ? (byte)'B' : (byte)'A';
        var publicPem = root.GetProperty("public_key_pem").GetString()!;
        var mutationResult = new OfflineLicenseVerifier(publicPem).Verify(EncodeOuter(envelope), new DateOnly(2026, 9, 10), new string('a', 64));

        Assert.Equal(OfflineLicenseStatus.InvalidSignature, wrongKeyResult.Status);
        Assert.Equal(OfflineLicenseStatus.InvalidSignature, mutationResult.Status);
    }

    [Fact]
    public void AsciiFormattingWhitespaceIsAllowedButUnicodeWhitespaceIsNot()
    {
        using var fixture = LoadFixture();
        var root = fixture.RootElement;
        var code = root.GetProperty("python_compact_sorted_ensure_ascii").GetProperty("raw_code").GetString()!;
        var verifier = new OfflineLicenseVerifier(root.GetProperty("public_key_pem").GetString()!);
        var formatted = $" \t{code[..20]}\r\n{code[20..]} ";

        Assert.Equal(OfflineLicenseStatus.ValidBound, verifier.Verify(formatted, new DateOnly(2026, 9, 10), new string('a', 64)).Status);
        Assert.Equal(OfflineLicenseStatus.Malformed, verifier.Verify(code.Insert(20, "\u00a0"), new DateOnly(2026, 9, 10), new string('a', 64)).Status);
    }

    [Fact]
    public void CanonicalPaddedAndCorrectlyUnpaddedOuterEncodingAreAccepted()
    {
        using var fixture = LoadFixture();
        var root = fixture.RootElement;
        var unpadded = root.GetProperty("python_compact_sorted_ensure_ascii").GetProperty("raw_code").GetString()!;
        var padded = unpadded + "==";
        var verifier = new OfflineLicenseVerifier(root.GetProperty("public_key_pem").GetString()!);

        Assert.Equal(OfflineLicenseStatus.ValidBound, verifier.Verify(unpadded, new DateOnly(2026, 9, 10), new string('a', 64)).Status);
        Assert.Equal(OfflineLicenseStatus.ValidBound, verifier.Verify(padded, new DateOnly(2026, 9, 10), new string('a', 64)).Status);
    }

    [Theory]
    [InlineData("extra-padding")]
    [InlineData("misplaced-padding")]
    [InlineData("unused-bits")]
    [InlineData("truncated")]
    public void NonCanonicalOuterEncodingIsMalformed(string mutation)
    {
        using var fixture = LoadFixture();
        var root = fixture.RootElement;
        var code = root.GetProperty("python_compact_sorted_ensure_ascii").GetProperty("raw_code").GetString()!;
        var malformed = mutation switch
        {
            "extra-padding" => code + "===",
            "misplaced-padding" => code.Insert(20, "="),
            "unused-bits" => code[..^1] + "R",
            "truncated" => code[..^1],
            _ => throw new InvalidOperationException(),
        };

        var result = new OfflineLicenseVerifier(root.GetProperty("public_key_pem").GetString()!)
            .Verify(malformed, new DateOnly(2026, 9, 10), new string('a', 64));

        Assert.Equal(OfflineLicenseStatus.Malformed, result.Status);
    }

    [Fact]
    public void OriginalInputAndSignedJsonBoundsAreEnforcedBeforeTrust()
    {
        using var signer = new SyntheticSigner();
        var verifier = new OfflineLicenseVerifier(signer.PublicPem);
        var oversizedPayload = Encoding.UTF8.GetBytes("{\"v\":2,\"padding\":\"" + new string('x', 4100) + "\"}");

        Assert.Equal(OfflineLicenseStatus.Malformed, verifier.Verify(new string('A', 8193), new DateOnly(2026, 9, 10), new string('a', 64)).Status);
        Assert.Equal(OfflineLicenseStatus.Malformed, verifier.Verify(signer.Sign(oversizedPayload), new DateOnly(2026, 9, 10), new string('a', 64)).Status);
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("root-array")]
    [InlineData("duplicate")]
    [InlineData("escaped-duplicate")]
    [InlineData("unknown-field")]
    [InlineData("null-optional")]
    [InlineData("bad-type")]
    [InlineData("bad-issued")]
    [InlineData("bad-expires")]
    [InlineData("zero-seats")]
    [InlineData("fractional-seats")]
    [InlineData("uppercase-device")]
    [InlineData("subscription-no-expiry")]
    [InlineData("noninteger-version")]
    public void AuthenticatedMalformedSchemasReturnMalformed(string scenario)
    {
        using var signer = new SyntheticSigner();
        var json = scenario switch
        {
            "not-json" => "{",
            "root-array" => "[]",
            "duplicate" => ValidJson(extra: ",\"v\":2"),
            "escaped-duplicate" => ValidJson(extra: ",\"\\u0076\":2"),
            "unknown-field" => ValidJson(extra: ",\"extra\":true"),
            "null-optional" => ValidJson(expires: "null"),
            "bad-type" => ValidJson(type: "trial"),
            "bad-issued" => ValidJson(issued: "2026-9-9"),
            "bad-expires" => ValidJson(expires: "\"2026-02-30\""),
            "zero-seats" => ValidJson(seats: "0"),
            "fractional-seats" => ValidJson(seats: "1.5"),
            "uppercase-device" => ValidJson(device: "\"" + new string('A', 64) + "\""),
            "subscription-no-expiry" => ValidJson(expires: null),
            "noninteger-version" => ValidJson(version: "2.0"),
            _ => throw new InvalidOperationException(),
        };

        var result = new OfflineLicenseVerifier(signer.PublicPem)
            .Verify(signer.Sign(Encoding.UTF8.GetBytes(json)), new DateOnly(2026, 9, 10), new string('a', 64));

        Assert.Equal(OfflineLicenseStatus.Malformed, result.Status);
        AssertNoMetadata(result);
    }

    [Fact]
    public void InvalidUtf8CommentsTrailingCommaAndExcessDepthAreMalformed()
    {
        using var signer = new SyntheticSigner();
        var verifier = new OfflineLicenseVerifier(signer.PublicPem);
        var invalidUtf8 = new byte[] { (byte)'{', (byte)'\"', (byte)'v', (byte)'\"', (byte)':', 0xff, (byte)'}' };
        var comment = "{\"v\":2/*comment*/}";
        var trailingComma = "{\"v\":2,}";
        var tooDeep = "{\"v\":2,\"x\":" + new string('[', 8) + "0" + new string(']', 8) + "}";

        Assert.Equal(OfflineLicenseStatus.Malformed, verifier.Verify(signer.Sign(invalidUtf8), new DateOnly(2026, 9, 10), new string('a', 64)).Status);
        Assert.Equal(OfflineLicenseStatus.Malformed, verifier.Verify(signer.Sign(comment), new DateOnly(2026, 9, 10), new string('a', 64)).Status);
        Assert.Equal(OfflineLicenseStatus.Malformed, verifier.Verify(signer.Sign(trailingComma), new DateOnly(2026, 9, 10), new string('a', 64)).Status);
        Assert.Equal(OfflineLicenseStatus.Malformed, verifier.Verify(signer.Sign(tooDeep), new DateOnly(2026, 9, 10), new string('a', 64)).Status);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"v\":1,\"anything\":true}")]
    [InlineData("{\"v\":-999999999999999999999999999999}")]
    public void MissingOrOlderIntegerVersionNeedsMigration(string json)
    {
        using var signer = new SyntheticSigner();
        var result = new OfflineLicenseVerifier(signer.PublicPem)
            .Verify(signer.Sign(json), new DateOnly(2026, 9, 10), new string('a', 64));

        Assert.Equal(OfflineLicenseStatus.NeedsMigration, result.Status);
        Assert.False(result.IsEntitled);
        AssertNoMetadata(result);
    }

    [Theory]
    [InlineData("{\"v\":3}")]
    [InlineData("{\"v\":999999999999999999999999999999}")]
    public void FutureIntegerVersionIsUnsupported(string json)
    {
        using var signer = new SyntheticSigner();
        var result = new OfflineLicenseVerifier(signer.PublicPem)
            .Verify(signer.Sign(json), new DateOnly(2026, 9, 10), new string('a', 64));

        Assert.Equal(OfflineLicenseStatus.UnsupportedVersion, result.Status);
        Assert.False(result.IsEntitled);
    }

    [Fact]
    public void ExpiryIsInclusiveAndPrecedesBinding()
    {
        using var signer = new SyntheticSigner();
        var code = signer.Sign(ValidJson(device: "\"" + new string('b', 64) + "\""));
        var verifier = new OfflineLicenseVerifier(signer.PublicPem);

        Assert.Equal(OfflineLicenseStatus.WrongDevice, verifier.Verify(code, new DateOnly(2026, 9, 10), new string('a', 64)).Status);
        Assert.Equal(OfflineLicenseStatus.Expired, verifier.Verify(code, new DateOnly(2026, 9, 11), "not-a-fingerprint").Status);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("7")]
    [InlineData("\"abc\"")]
    [InlineData("\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\"")]
    public void ExpiredLicenseWithMalformedPresentDeviceIsMalformedWithoutMetadata(string deviceJson)
    {
        using var signer = new SyntheticSigner();
        var code = signer.Sign(ValidJson(expires: "\"2026-09-09\"", device: deviceJson));

        var result = new OfflineLicenseVerifier(signer.PublicPem)
            .Verify(code, new DateOnly(2026, 9, 10), new string('a', 64));

        Assert.Equal(OfflineLicenseStatus.Malformed, result.Status);
        Assert.False(result.IsEntitled);
        AssertNoMetadata(result);
    }

    [Fact]
    public void TomorrowUtcIssueDateDoesNotInvalidateLocalEntitlement()
    {
        using var signer = new SyntheticSigner();
        var code = signer.Sign(ValidJson(issued: "2026-09-11"));

        var result = new OfflineLicenseVerifier(signer.PublicPem)
            .Verify(code, new DateOnly(2026, 9, 10), new string('a', 64));

        Assert.Equal(OfflineLicenseStatus.ValidBound, result.Status);
    }

    [Fact]
    public void LifetimeWithoutExpiryIsValidAndExplicitLifetimeExpiryIsHonored()
    {
        using var signer = new SyntheticSigner();
        var verifier = new OfflineLicenseVerifier(signer.PublicPem);
        var noExpiry = signer.Sign(ValidJson(type: "lifetime", expires: null));
        var expired = signer.Sign(ValidJson(type: "lifetime", expires: "\"2026-09-09\""));

        Assert.Equal(OfflineLicenseStatus.ValidBound, verifier.Verify(noExpiry, new DateOnly(2026, 9, 10), new string('a', 64)).Status);
        Assert.Equal(OfflineLicenseStatus.Expired, verifier.Verify(expired, new DateOnly(2026, 9, 10), new string('a', 64)).Status);
    }

    [Fact]
    public void BoundWrongAndUnboundStatesAreDistinctAndOnlyMatchIsEntitled()
    {
        using var signer = new SyntheticSigner();
        var verifier = new OfflineLicenseVerifier(signer.PublicPem);
        var bound = signer.Sign(ValidJson());
        var unbound = signer.Sign(ValidJson(device: "ABSENT"));

        var match = verifier.Verify(bound, new DateOnly(2026, 9, 10), new string('a', 64));
        var wrong = verifier.Verify(bound, new DateOnly(2026, 9, 10), new string('b', 64));
        var needsActivation = verifier.Verify(unbound, new DateOnly(2026, 9, 10), new string('a', 64));
        var invalidLocal = verifier.Verify(unbound, new DateOnly(2026, 9, 10), "invalid");

        Assert.Equal(OfflineLicenseStatus.ValidBound, match.Status);
        Assert.True(match.IsEntitled);
        Assert.Equal(OfflineLicenseStatus.WrongDevice, wrong.Status);
        Assert.False(wrong.IsEntitled);
        Assert.Equal(OfflineLicenseStatus.NeedsActivation, needsActivation.Status);
        Assert.False(needsActivation.IsEntitled);
        Assert.Equal(OfflineLicenseStatus.Malformed, invalidLocal.Status);
        Assert.False(invalidLocal.IsEntitled);
    }

    [Fact]
    public void InvalidPublicKeyAndInjectedLibraryFailureAreCryptoUnavailable()
    {
        using var signer = new SyntheticSigner();
        var code = signer.Sign(ValidJson());

        var invalidPem = new OfflineLicenseVerifier("not a public key")
            .Verify(code, new DateOnly(2026, 9, 10), new string('a', 64));
        var injected = new OfflineLicenseVerifier(new ThrowingVerifier())
            .Verify(code, new DateOnly(2026, 9, 10), new string('a', 64));

        Assert.Equal(OfflineLicenseStatus.CryptoUnavailable, invalidPem.Status);
        Assert.Equal(OfflineLicenseStatus.CryptoUnavailable, injected.Status);
        AssertNoMetadata(injected);
        Assert.DoesNotContain("private-test-detail", injected.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ResultDiagnosticsExposeNoCodeEmailDeviceOrFingerprint()
    {
        using var signer = new SyntheticSigner();
        const string email = "private-person@example.test";
        var fingerprint = new string('a', 64);
        var code = signer.Sign(ValidJson(email: email));

        var result = new OfflineLicenseVerifier(signer.PublicPem).Verify(code, new DateOnly(2026, 9, 10), fingerprint);
        var diagnostic = result.ToString();

        Assert.DoesNotContain(code, diagnostic, StringComparison.Ordinal);
        Assert.DoesNotContain(email, diagnostic, StringComparison.Ordinal);
        Assert.DoesNotContain(fingerprint, diagnostic, StringComparison.Ordinal);
        Assert.Contains("Status = ValidBound", diagnostic, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("missing-email")]
    [InlineData("missing-issued")]
    [InlineData("missing-type")]
    [InlineData("missing-seats")]
    [InlineData("empty-email")]
    [InlineData("oversized-email")]
    [InlineData("numeric-email")]
    [InlineData("capitalized-type")]
    [InlineData("int-overflow-seats")]
    [InlineData("decimal-integer-seats")]
    [InlineData("null-device")]
    public void V2RequiredFieldAndScalarConstraintsAreStrict(string scenario)
    {
        using var signer = new SyntheticSigner();
        var json = scenario switch
        {
            "missing-email" => RemoveField(ValidJson(), "email"),
            "missing-issued" => RemoveField(ValidJson(), "issued"),
            "missing-type" => RemoveField(ValidJson(), "type"),
            "missing-seats" => RemoveField(ValidJson(), "max_devices"),
            "empty-email" => ValidJson(email: ""),
            "oversized-email" => ValidJson(email: new string('e', 1025)),
            "numeric-email" => ValidJson().Replace("\"synthetic@example.test\"", "7", StringComparison.Ordinal),
            "capitalized-type" => ValidJson(type: "Lifetime"),
            "int-overflow-seats" => ValidJson(seats: "2147483648"),
            "decimal-integer-seats" => ValidJson(seats: "2.0"),
            "null-device" => ValidJson(device: "null"),
            _ => throw new InvalidOperationException(),
        };

        var result = new OfflineLicenseVerifier(signer.PublicPem)
            .Verify(signer.Sign(json), new DateOnly(2026, 9, 10), new string('a', 64));

        Assert.Equal(OfflineLicenseStatus.Malformed, result.Status);
        AssertNoMetadata(result);
    }

    [Theory]
    [InlineData("unpadded-inner")]
    [InlineData("url-alphabet-inner")]
    [InlineData("short-inner")]
    [InlineData("bad-inner-padding")]
    public void InnerSignatureMustBeCanonicalStandardBase64OfExactly64Bytes(string scenario)
    {
        using var fixture = LoadFixture();
        var root = fixture.RootElement;
        var publicPem = root.GetProperty("public_key_pem").GetString()!;
        var code = root.GetProperty("python_compact_sorted_ensure_ascii").GetProperty("raw_code").GetString()!;
        var envelope = DecodeOuter(code);
        var separator = Array.LastIndexOf(envelope, (byte)'.');
        var payload = envelope[..separator];
        var signatureText = Encoding.ASCII.GetString(envelope[(separator + 1)..]);
        var changed = scenario switch
        {
            "unpadded-inner" => signatureText.TrimEnd('='),
            "url-alphabet-inner" => signatureText.Replace('+', '-').Replace('/', '_'),
            "short-inner" => Convert.ToBase64String(new byte[63]),
            "bad-inner-padding" => signatureText[..^1] + "A",
            _ => throw new InvalidOperationException(),
        };
        var malformedEnvelope = Encoding.ASCII.GetBytes(Encoding.UTF8.GetString(payload) + "." + changed);

        var result = new OfflineLicenseVerifier(publicPem)
            .Verify(EncodeOuter(malformedEnvelope), new DateOnly(2026, 9, 10), new string('a', 64));

        Assert.Equal(OfflineLicenseStatus.Malformed, result.Status);
    }

    [Fact]
    public void ExactInputAndJsonLimitsAreAccepted()
    {
        using var signer = new SyntheticSigner();
        var baseJson = ValidJson();
        var payload = baseJson.Insert(baseJson.Length - 1, new string(' ', 4096 - Encoding.UTF8.GetByteCount(baseJson)));
        Assert.Equal(4096, Encoding.UTF8.GetByteCount(payload));
        var code = signer.Sign(payload);
        var exactInput = new string(' ', 8192 - code.Length) + code;

        var result = new OfflineLicenseVerifier(signer.PublicPem)
            .Verify(exactInput, new DateOnly(2026, 9, 10), new string('a', 64));

        Assert.Equal(OfflineLicenseStatus.ValidBound, result.Status);
    }

    [Fact]
    public void SignedWhitespaceOrderAndLiteralUnicodeLayoutsVerifyWithoutReserialization()
    {
        using var signer = new SyntheticSigner();
        var json = "{\n  \"type\": \"subscription\", \"v\": 2, \"email\": \"x\u083e@example.test\", \"device\": \"" +
            new string('a', 64) + "\", \"max_devices\": 2, \"expires\": \"2026-09-10\", \"issued\": \"2026-09-11\"\n}";

        var result = new OfflineLicenseVerifier(signer.PublicPem)
            .Verify(signer.Sign(json), new DateOnly(2026, 9, 10), new string('a', 64));

        Assert.Equal(OfflineLicenseStatus.ValidBound, result.Status);
    }

    [Fact]
    public void CandidateArbitrationRejectsTwoAuthenticatedSchemasButKeepsSingleValidResult()
    {
        using var signer = new SyntheticSigner();
        var verifier = new OfflineLicenseVerifier(signer.PublicPem);
        var first = DecodeOuter(signer.Sign(ValidJson(email: "first@example.test")));
        var second = DecodeOuter(signer.Sign(ValidJson(email: "second@example.test")));
        var invalid = (byte[])second.Clone();
        invalid[^3] = invalid[^3] == (byte)'A' ? (byte)'B' : (byte)'A';

        var ambiguous = verifier.VerifyDecodedCandidates([first, second], new DateOnly(2026, 9, 10), new string('a', 64));
        var oneValid = verifier.VerifyDecodedCandidates([first, invalid], new DateOnly(2026, 9, 10), new string('a', 64));

        Assert.Equal(OfflineLicenseStatus.Malformed, ambiguous.Status);
        Assert.Equal(OfflineLicenseStatus.ValidBound, oneValid.Status);
    }

    [Fact]
    public void CryptoUnavailablePrecedesInvalidSignatureWhenNoCandidateAuthenticates()
    {
        using var signer = new SyntheticSigner();
        var first = DecodeOuter(signer.Sign(ValidJson(email: "crypto@example.test")));
        var second = DecodeOuter(signer.Sign(ValidJson(email: "invalid@example.test")));
        var verifier = new OfflineLicenseVerifier(new MixedFailureVerifier());

        var result = verifier.VerifyDecodedCandidates([first, second], new DateOnly(2026, 9, 10), new string('a', 64));

        Assert.Equal(OfflineLicenseStatus.CryptoUnavailable, result.Status);
    }

    [Fact]
    public void JsonDepthEightIsAcceptedForLegacyValidationAndDepthNineIsMalformed()
    {
        using var signer = new SyntheticSigner();
        var verifier = new OfflineLicenseVerifier(signer.PublicPem);
        var depthEight = "{\"v\":1,\"legacy\":" + new string('[', 7) + "0" + new string(']', 7) + "}";
        var depthNine = "{\"v\":1,\"legacy\":" + new string('[', 8) + "0" + new string(']', 8) + "}";

        Assert.Equal(OfflineLicenseStatus.NeedsMigration, verifier.Verify(signer.Sign(depthEight), new DateOnly(2026, 9, 10), new string('a', 64)).Status);
        Assert.Equal(OfflineLicenseStatus.Malformed, verifier.Verify(signer.Sign(depthNine), new DateOnly(2026, 9, 10), new string('a', 64)).Status);
    }

    [Fact]
    public void V2ScalarUpperBoundsAreInclusive()
    {
        using var signer = new SyntheticSigner();
        var json = ValidJson(email: new string('e', 1024), seats: int.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture));

        var result = new OfflineLicenseVerifier(signer.PublicPem)
            .Verify(signer.Sign(json), new DateOnly(2026, 9, 10), new string('a', 64));

        Assert.Equal(OfflineLicenseStatus.ValidBound, result.Status);
        Assert.Equal(int.MaxValue, result.Seats);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("\u00e9")]
    [InlineData("AAAA+AAA")]
    [InlineData("AAAAAAAA-")]
    public void UntrustedMalformedTextNeverEscapesExceptions(string? code)
    {
        using var signer = new SyntheticSigner();

        var result = new OfflineLicenseVerifier(signer.PublicPem)
            .Verify(code, new DateOnly(2026, 9, 10), new string('a', 64));

        Assert.Equal(OfflineLicenseStatus.Malformed, result.Status);
    }

    [Theory]
    [InlineData("value")]
    [InlineData("property-name")]
    public void SignedLoneSurrogateJsonIsSanitizedMalformedWithoutEscaping(string scenario)
    {
        using var signer = new SyntheticSigner();
        var json = scenario switch
        {
            "value" => ValidJson().Replace("synthetic@example.test", "\\uD800", StringComparison.Ordinal),
            "property-name" => ValidJson(extra: ",\"\\uD800\":true"),
            _ => throw new InvalidOperationException(),
        };

        var result = new OfflineLicenseVerifier(signer.PublicPem)
            .Verify(signer.Sign(json), new DateOnly(2026, 9, 10), new string('a', 64));

        Assert.Equal(OfflineLicenseStatus.Malformed, result.Status);
        Assert.False(result.IsEntitled);
        AssertNoMetadata(result);
    }

    private static string ValidJson(
        string version = "2",
        string email = "synthetic@example.test",
        string issued = "2026-09-09",
        string type = "subscription",
        string? expires = "\"2026-09-10\"",
        string seats = "2",
        string? device = null,
        string extra = "")
    {
        device ??= "\"" + new string('a', 64) + "\"";
        var expiresField = expires is null ? string.Empty : ",\"expires\":" + expires;
        var deviceField = device == "ABSENT" ? string.Empty : ",\"device\":" + device;
        return $"{{\"v\":{version},\"email\":{JsonSerializer.Serialize(email)},\"issued\":{JsonSerializer.Serialize(issued)},\"type\":{JsonSerializer.Serialize(type)},\"max_devices\":{seats}{expiresField}{deviceField}{extra}}}";
    }

    private static byte[] DecodeOuter(string code)
    {
        var standard = code.Replace('-', '+').Replace('_', '/');
        standard += new string('=', (4 - standard.Length % 4) % 4);
        return Convert.FromBase64String(standard);
    }

    private static string EncodeOuter(byte[] envelope) =>
        Convert.ToBase64String(envelope).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static void AssertNoMetadata(OfflineLicenseResult result)
    {
        Assert.Null(result.LicenseType);
        Assert.Null(result.Expires);
        Assert.Null(result.Seats);
    }

    private static string RemoveField(string json, string propertyName)
    {
        var values = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
        Assert.True(values.Remove(propertyName));
        return JsonSerializer.Serialize(values);
    }

    private sealed class SyntheticSigner : IDisposable
    {
        private readonly SignatureAlgorithm _algorithm = SignatureAlgorithm.Ed25519;
        private readonly Key _key = Key.Create(SignatureAlgorithm.Ed25519);

        public string PublicPem => Encoding.ASCII.GetString(_key.PublicKey.Export(KeyBlobFormat.PkixPublicKeyText));

        public string Sign(string json) => Sign(Encoding.UTF8.GetBytes(json));

        public string Sign(byte[] payload)
        {
            var signature = _algorithm.Sign(_key, payload);
            var signatureText = Encoding.ASCII.GetBytes(Convert.ToBase64String(signature));
            var envelope = new byte[payload.Length + 1 + signatureText.Length];
            payload.CopyTo(envelope, 0);
            envelope[payload.Length] = (byte)'.';
            signatureText.CopyTo(envelope, payload.Length + 1);
            return EncodeOuter(envelope);
        }

        public void Dispose() => _key.Dispose();
    }

    private sealed class ThrowingVerifier : IOfflineEd25519Verifier
    {
        public bool Verify(ReadOnlySpan<byte> signedBytes, ReadOnlySpan<byte> signature) =>
            throw new DllNotFoundException("private-test-detail");
    }

    private sealed class MixedFailureVerifier : IOfflineEd25519Verifier
    {
        private int _attempt;

        public bool Verify(ReadOnlySpan<byte> signedBytes, ReadOnlySpan<byte> signature)
        {
            if (_attempt++ == 0)
            {
                throw new DllNotFoundException("synthetic");
            }

            return false;
        }
    }

    private static JsonDocument LoadFixture() => JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "offline-license.json")));
}
