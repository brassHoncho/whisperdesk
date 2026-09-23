using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using NSec.Cryptography;

namespace WhisperDesk.Core;

public enum OfflineLicenseStatus
{
    Malformed,
    InvalidSignature,
    CryptoUnavailable,
    UnsupportedVersion,
    NeedsMigration,
    Expired,
    WrongDevice,
    NeedsActivation,
    ValidBound,
}

public sealed class OfflineLicenseResult
{
    internal OfflineLicenseResult(
        OfflineLicenseStatus status,
        string? licenseType = null,
        DateOnly? expires = null,
        int? seats = null)
    {
        Status = status;
        LicenseType = licenseType;
        Expires = expires;
        Seats = seats;
    }

    public OfflineLicenseStatus Status { get; }
    public bool IsEntitled => Status == OfflineLicenseStatus.ValidBound;
    public string? LicenseType { get; }
    public DateOnly? Expires { get; }
    public int? Seats { get; }

    public override string ToString() =>
        $"OfflineLicenseResult {{ Status = {Status}, LicenseType = {LicenseType ?? "none"}, Expires = {Expires?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "none"}, Seats = {Seats?.ToString(CultureInfo.InvariantCulture) ?? "none"} }}";
}

internal interface IOfflineEd25519Verifier
{
    bool Verify(ReadOnlySpan<byte> signedBytes, ReadOnlySpan<byte> signature);
}

internal sealed class NsecOfflineEd25519Verifier : IOfflineEd25519Verifier
{
    private readonly byte[] _publicPem;

    public NsecOfflineEd25519Verifier(string publicPem)
    {
        _publicPem = Encoding.ASCII.GetBytes(publicPem ?? string.Empty);
    }

    public bool Verify(ReadOnlySpan<byte> signedBytes, ReadOnlySpan<byte> signature)
    {
        var algorithm = SignatureAlgorithm.Ed25519;
        var publicKey = PublicKey.Import(algorithm, _publicPem, KeyBlobFormat.PkixPublicKeyText);
        return algorithm.Verify(publicKey, signedBytes, signature);
    }
}

public sealed class OfflineLicenseVerifier
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly IOfflineEd25519Verifier _signatureVerifier;

    public OfflineLicenseVerifier(string publicKeyPem)
        : this(new NsecOfflineEd25519Verifier(publicKeyPem))
    {
    }

    internal OfflineLicenseVerifier(IOfflineEd25519Verifier signatureVerifier)
    {
        _signatureVerifier = signatureVerifier ?? throw new ArgumentNullException(nameof(signatureVerifier));
    }

    public OfflineLicenseResult Verify(string? code, DateOnly localDate, string? currentFingerprint)
    {
        if (code is null || code.Length == 0 || code.Length > 8192)
        {
            return Result(OfflineLicenseStatus.Malformed);
        }

        if (!TryNormalize(code, out var normalized))
        {
            return Result(OfflineLicenseStatus.Malformed);
        }

        var candidates = new List<byte[]>(2);
        AddDecodedCandidate(normalized, candidates);
        if (TryRemoveGroupedSeparators(normalized, out var ungrouped))
        {
            AddDecodedCandidate(ungrouped, candidates);
        }

        return VerifyDecodedCandidates(candidates, localDate, currentFingerprint);
    }

    internal OfflineLicenseResult VerifyDecodedCandidates(
        IReadOnlyList<byte[]> candidates,
        DateOnly localDate,
        string? currentFingerprint)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        var accepted = new List<OfflineLicenseResult>(2);
        var sawCryptoUnavailable = false;
        var sawInvalidSignature = false;

        foreach (var envelope in candidates)
        {
            if (!TrySplitEnvelope(envelope, out var payload, out var signature))
            {
                continue;
            }

            bool authentic;
            try
            {
                authentic = _signatureVerifier.Verify(payload, signature);
            }
            catch
            {
                sawCryptoUnavailable = true;
                continue;
            }

            if (!authentic)
            {
                sawInvalidSignature = true;
                continue;
            }

            if (TryReadAuthenticatedPayload(payload, localDate, currentFingerprint, out var result))
            {
                accepted.Add(result);
            }
        }

        if (accepted.Count == 1)
        {
            return accepted[0];
        }

        if (accepted.Count > 1)
        {
            return Result(OfflineLicenseStatus.Malformed);
        }

        if (sawCryptoUnavailable)
        {
            return Result(OfflineLicenseStatus.CryptoUnavailable);
        }

        return Result(sawInvalidSignature ? OfflineLicenseStatus.InvalidSignature : OfflineLicenseStatus.Malformed);
    }

    private static bool TryNormalize(string code, out string normalized)
    {
        var builder = new StringBuilder(code.Length);
        foreach (var character in code)
        {
            if (character is ' ' or '\t' or '\r' or '\n')
            {
                continue;
            }

            if (char.IsWhiteSpace(character))
            {
                normalized = string.Empty;
                return false;
            }

            builder.Append(character);
        }

        normalized = builder.ToString();
        return normalized.Length > 0;
    }

    private static bool TryRemoveGroupedSeparators(string value, out string ungrouped)
    {
        if (value.Length < 10)
        {
            ungrouped = string.Empty;
            return false;
        }

        var builder = new StringBuilder(value.Length);
        var index = 0;
        var groups = 0;
        while (index < value.Length)
        {
            var remaining = value.Length - index;
            var dataLength = Math.Min(8, remaining);
            if (remaining > 8)
            {
                dataLength = 8;
            }

            builder.Append(value, index, dataLength);
            index += dataLength;
            groups++;

            if (index == value.Length)
            {
                break;
            }

            if (value[index] != '-')
            {
                ungrouped = string.Empty;
                return false;
            }

            index++;
            if (index == value.Length)
            {
                ungrouped = string.Empty;
                return false;
            }
        }

        if (groups < 2)
        {
            ungrouped = string.Empty;
            return false;
        }

        ungrouped = builder.ToString();
        return true;
    }

    private static void AddDecodedCandidate(string encoded, List<byte[]> candidates)
    {
        if (!TryDecodeBase64Url(encoded, out var decoded))
        {
            return;
        }

        if (!candidates.Any(candidate => candidate.AsSpan().SequenceEqual(decoded)))
        {
            candidates.Add(decoded);
        }
    }

    private static bool TryDecodeBase64Url(string encoded, out byte[] decoded)
    {
        decoded = [];
        var paddingAt = encoded.IndexOf('=');
        var contentLength = paddingAt < 0 ? encoded.Length : paddingAt;
        var paddingLength = encoded.Length - contentLength;

        if (paddingLength > 2 || (paddingAt >= 0 && encoded.AsSpan(paddingAt).IndexOfAnyExcept('=') >= 0))
        {
            return false;
        }

        for (var index = 0; index < contentLength; index++)
        {
            var character = encoded[index];
            if (!(character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_'))
            {
                return false;
            }
        }

        var remainder = contentLength % 4;
        if (remainder == 1 || (paddingLength > 0 && encoded.Length % 4 != 0) ||
            (paddingLength == 1 && remainder != 3) || (paddingLength == 2 && remainder != 2))
        {
            return false;
        }

        if (remainder is 2 or 3)
        {
            var value = Base64UrlValue(encoded[contentLength - 1]);
            if ((remainder == 2 && (value & 0x0f) != 0) || (remainder == 3 && (value & 0x03) != 0))
            {
                return false;
            }
        }

        var standard = encoded[..contentLength].Replace('-', '+').Replace('_', '/');
        standard += new string('=', (4 - remainder) % 4);
        try
        {
            decoded = Convert.FromBase64String(standard);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static int Base64UrlValue(char character) => character switch
    {
        >= 'A' and <= 'Z' => character - 'A',
        >= 'a' and <= 'z' => character - 'a' + 26,
        >= '0' and <= '9' => character - '0' + 52,
        '-' => 62,
        '_' => 63,
        _ => -1,
    };

    private static bool TrySplitEnvelope(byte[] envelope, out byte[] payload, out byte[] signature)
    {
        payload = [];
        signature = [];
        var separator = Array.LastIndexOf(envelope, (byte)'.');
        if (separator < 0 || separator > 4096 || separator == envelope.Length - 1)
        {
            return false;
        }

        var signatureText = Encoding.ASCII.GetString(envelope, separator + 1, envelope.Length - separator - 1);
        try
        {
            signature = Convert.FromBase64String(signatureText);
        }
        catch (FormatException)
        {
            return false;
        }

        if (signature.Length != 64 || !string.Equals(Convert.ToBase64String(signature), signatureText, StringComparison.Ordinal))
        {
            signature = [];
            return false;
        }

        payload = envelope[..separator];
        return true;
    }

    private static bool TryReadAuthenticatedPayload(
        byte[] payload,
        DateOnly localDate,
        string? currentFingerprint,
        out OfflineLicenseResult result)
    {
        result = Result(OfflineLicenseStatus.Malformed);
        JsonDocument document;
        try
        {
            _ = StrictUtf8.GetCharCount(payload);
            document = JsonDocument.Parse(payload, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 8,
            });
        }
        catch (Exception exception) when (exception is JsonException or DecoderFallbackException)
        {
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !TryValidateMaterializedJson(root, out var hasDuplicateNames) || hasDuplicateNames)
            {
                return false;
            }

            if (!root.TryGetProperty("v", out var version))
            {
                result = Result(OfflineLicenseStatus.NeedsMigration);
                return true;
            }

            if (!TryReadInteger(version, out var versionNumber))
            {
                return false;
            }

            if (versionNumber < 2)
            {
                result = Result(OfflineLicenseStatus.NeedsMigration);
                return true;
            }

            if (versionNumber > 2)
            {
                result = Result(OfflineLicenseStatus.UnsupportedVersion);
                return true;
            }

            if (root.EnumerateObject().Any(property => property.Name is not ("v" or "email" or "issued" or "type" or "max_devices" or "expires" or "device")) ||
                !root.TryGetProperty("email", out var email) || email.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(email.GetString()) || email.GetString()!.Length > 1024 ||
                !root.TryGetProperty("issued", out var issued) || !TryDate(issued, out _) ||
                !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() is not ("lifetime" or "subscription") ||
                !root.TryGetProperty("max_devices", out var seats) || !TryReadPositiveInt32(seats, out var seatCount))
            {
                return false;
            }

            DateOnly? expires = null;
            if (root.TryGetProperty("expires", out var expiresElement))
            {
                if (!TryDate(expiresElement, out var parsedExpires))
                {
                    return false;
                }

                expires = parsedExpires;
            }

            var licenseType = type.GetString()!;
            if (licenseType == "subscription" && expires is null)
            {
                return false;
            }

            string? licensedDevice = null;
            var hasDevice = root.TryGetProperty("device", out var device);
            if (hasDevice)
            {
                if (device.ValueKind != JsonValueKind.String || !IsFingerprint(device.GetString()))
                {
                    return false;
                }

                licensedDevice = device.GetString();
            }

            if (expires is not null && localDate > expires.Value)
            {
                result = new OfflineLicenseResult(OfflineLicenseStatus.Expired, licenseType, expires, seatCount);
                return true;
            }

            if (!IsFingerprint(currentFingerprint))
            {
                return false;
            }

            if (!hasDevice)
            {
                result = new OfflineLicenseResult(OfflineLicenseStatus.NeedsActivation, licenseType, expires, seatCount);
                return true;
            }

            result = new OfflineLicenseResult(
                string.Equals(licensedDevice, currentFingerprint, StringComparison.Ordinal)
                    ? OfflineLicenseStatus.ValidBound
                    : OfflineLicenseStatus.WrongDevice,
                licenseType,
                expires,
                seatCount);
            return true;
        }
    }

    private static bool TryValidateMaterializedJson(JsonElement element, out bool hasDuplicateNames)
    {
        try
        {
            hasDuplicateNames = HasDuplicatePropertyNamesAndMaterializeStrings(element);
            return true;
        }
        catch (InvalidOperationException)
        {
            hasDuplicateNames = false;
            return false;
        }
    }

    private static bool HasDuplicatePropertyNamesAndMaterializeStrings(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!names.Add(property.Name) || HasDuplicatePropertyNamesAndMaterializeStrings(property.Value))
                    {
                        return true;
                    }
                }

                break;
            }

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (HasDuplicatePropertyNamesAndMaterializeStrings(item))
                    {
                        return true;
                    }
                }

                break;

            case JsonValueKind.String:
                _ = element.GetString();
                break;
            }

        return false;
    }

    private static bool TryReadInteger(JsonElement element, out BigInteger value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Number)
        {
            return false;
        }

        var raw = element.GetRawText();
        if (raw.IndexOfAny('.', 'e', 'E') >= 0)
        {
            return false;
        }

        return BigInteger.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryReadPositiveInt32(JsonElement element, out int value)
    {
        value = default;
        return TryReadInteger(element, out var integer) &&
            integer > 0 && integer <= int.MaxValue &&
            (value = (int)integer) > 0;
    }

    private static bool TryDate(JsonElement element, out DateOnly date)
    {
        date = default;
        return element.ValueKind == JsonValueKind.String &&
            DateOnly.TryParseExact(element.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    private static bool IsFingerprint(string? value) =>
        value is { Length: 64 } && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static OfflineLicenseResult Result(OfflineLicenseStatus status) => new(status);
}
