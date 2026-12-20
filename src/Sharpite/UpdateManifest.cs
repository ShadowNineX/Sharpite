using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Sharpite;

internal sealed record UpdateManifest(int Format, string AppId, string Target, string Version,
    string Url, long Size, string Sha256, string? Notes = null)
{
    internal const int MaximumEnvelopeBytes = 256 * 1024;
    internal const int MaximumNotesLength = 16 * 1024;
    private const DSASignatureFormat SignatureFormat = DSASignatureFormat.IeeeP1363FixedFieldConcatenation;

    internal (UpdateVersion Version, Uri Url, byte[] Hash) Validate()
    {
        if (Format != 1 || !ValidId(AppId) || !ValidId(Target) || Size <= 0 ||
            Notes?.Length > MaximumNotesLength || Sha256 is not { Length: 64 } ||
            !Sha256.All(char.IsAsciiHexDigit) || !Uri.TryCreate(Url, UriKind.Absolute, out var url) || !IsHttps(url))
            throw new InvalidDataException("Invalid update manifest.");
        return (UpdateVersion.Parse(Version), url, Convert.FromHexString(Sha256));
    }

    internal static bool ValidId(string? value) => value is { Length: > 0 and <= 200 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    internal static bool IsHttps(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        uri.Host.Length > 0 && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;

    internal static void RequireP256(ECDsa key)
    {
        if (key.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
            throw new CryptographicException("Update signing requires a P-256 key.");
    }

    internal byte[] Sign(ECDsa key)
    {
        Validate();
        RequireP256(key);
        var payload = JsonSerializer.SerializeToUtf8Bytes(this, UpdateManifestJson.Default.UpdateManifest);
        var signature = key.SignData(payload, HashAlgorithmName.SHA256, SignatureFormat);
        var result = JsonSerializer.SerializeToUtf8Bytes(new SignedUpdateManifest(payload, signature),
            UpdateManifestJson.Default.SignedUpdateManifest);
        if (result.Length > MaximumEnvelopeBytes) throw new InvalidDataException("The update manifest is too large.");
        return result;
    }

    internal static UpdateManifest Verify(ReadOnlySpan<byte> data, ECDsa key)
    {
        try
        {
            var envelope = JsonSerializer.Deserialize(data, UpdateManifestJson.Default.SignedUpdateManifest);
            if (envelope is not { Payload.Length: > 0, Signature.Length: 64 } ||
                !key.VerifyData(envelope.Payload, envelope.Signature, HashAlgorithmName.SHA256, SignatureFormat))
                throw new InvalidDataException("The update manifest signature is invalid.");
            return JsonSerializer.Deserialize(envelope.Payload, UpdateManifestJson.Default.UpdateManifest)
                ?? throw new InvalidDataException("Invalid update manifest.");
        }
        catch (JsonException ex) { throw new InvalidDataException("Invalid update manifest JSON.", ex); }
    }
}

internal sealed record SignedUpdateManifest(byte[] Payload, byte[] Signature);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(UpdateManifest))]
[JsonSerializable(typeof(SignedUpdateManifest))]
internal sealed partial class UpdateManifestJson : JsonSerializerContext;

internal sealed partial class UpdateVersion : IComparable<UpdateVersion>
{
    private readonly string[] core;
    private readonly string[] prerelease;
    internal bool IsPrerelease => prerelease.Length != 0;

    private UpdateVersion(Match match)
    {
        core = match.Groups[1].Value.Split('.');
        prerelease = match.Groups[2].Success ? match.Groups[2].Value.Split('.') : [];
    }

    [GeneratedRegex(@"\A((?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*))(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z")]
    private static partial Regex SemanticVersion();

    internal static UpdateVersion Parse(string? version) => TryParse(version)
        ?? throw new InvalidDataException("Use a semantic release version such as 1.2.3 or 1.2.3-beta.1.");

    internal static UpdateVersion? TryParse(string? version)
    {
        if (version is { Length: > 0 and <= 128 } && SemanticVersion().Match(version) is { Success: true } match)
        {
            var value = new UpdateVersion(match);
            if (!value.prerelease.Any(part => part.Length > 1 && part[0] == '0' && part.All(char.IsAsciiDigit)))
                return value;
        }
        return null;
    }

    public int CompareTo(UpdateVersion? other)
    {
        if (other is null) return 1;
        for (var index = 0; index < core.Length; index++)
        {
            var comparison = CompareNumber(core[index], other.core[index]);
            if (comparison != 0) return comparison;
        }
        if (prerelease.Length == 0 || other.prerelease.Length == 0)
            return (prerelease.Length == 0).CompareTo(other.prerelease.Length == 0);
        for (var index = 0; index < Math.Min(prerelease.Length, other.prerelease.Length); index++)
        {
            var left = prerelease[index];
            var right = other.prerelease[index];
            var leftNumber = left.All(char.IsAsciiDigit);
            var rightNumber = right.All(char.IsAsciiDigit);
            var comparison = leftNumber && rightNumber ? CompareNumber(left, right) :
                leftNumber != rightNumber ? rightNumber.CompareTo(leftNumber) : string.CompareOrdinal(left, right);
            if (comparison != 0) return comparison;
        }
        return prerelease.Length.CompareTo(other.prerelease.Length);
    }

    private static int CompareNumber(string left, string right) =>
        left.Length == right.Length ? string.CompareOrdinal(left, right) : left.Length.CompareTo(right.Length);
}
