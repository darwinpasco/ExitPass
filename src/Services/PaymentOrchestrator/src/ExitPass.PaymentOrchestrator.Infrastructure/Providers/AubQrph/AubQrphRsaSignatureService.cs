using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace ExitPass.PaymentOrchestrator.Infrastructure.Providers.AubQrph;

/// <summary>
/// Signs merchant requests and verifies AUB response/notification countersignatures with RSA_1_256.
/// </summary>
/// <remarks>
/// BRD v1.2 Reference: Sections 9.10 and 12.
/// SDD v1.2 Reference: Sections 10.5.1, 10.5.2, and 11.
/// Authority Boundary: Only authenticated provider evidence may be normalized for Central PMS reporting.
/// </remarks>
public sealed class AubQrphRsaSignatureService
{
    private readonly AubQrphOptions _options;

    public AubQrphRsaSignatureService(IOptions<AubQrphOptions> options)
    {
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    }

    public string Sign(IEnumerable<KeyValuePair<string, string?>> fields)
    {
        var canonical = AubQrphCanonicalizer.Canonicalize(fields);
        using var rsa = LoadPrivateKey(_options.SigningPrivateKeyPath);
        RequireFingerprint(
            rsa,
            _options.SigningPublicKeySpkiSha256,
            "AUB_QRPH_SIGNING_KEY_FINGERPRINT_MISMATCH",
            "AUB QRPh signing key did not match its configured public fingerprint.");
        var signature = rsa.SignData(
            Encoding.UTF8.GetBytes(canonical),
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        return Convert.ToBase64String(signature);
    }

    public bool Verify(IEnumerable<KeyValuePair<string, string?>> fields, string signature)
    {
        if (string.IsNullOrWhiteSpace(signature))
        {
            return false;
        }

        byte[] signatureBytes;
        try
        {
            signatureBytes = Convert.FromBase64String(signature);
        }
        catch (FormatException)
        {
            return false;
        }

        var canonical = AubQrphCanonicalizer.Canonicalize(fields);
        using var rsa = LoadPublicKey(_options.PlatformVerificationKeyPath);
        RequireFingerprint(
            rsa,
            _options.PlatformVerificationKeySpkiSha256,
            "AUB_QRPH_PLATFORM_KEY_FINGERPRINT_MISMATCH",
            "AUB platform verification key did not match its configured public fingerprint.");
        return rsa.VerifyData(
            Encoding.UTF8.GetBytes(canonical),
            signatureBytes,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
    }

    /// <summary>
    /// Loads and validates both configured key files without signing or exposing key material.
    /// Enabled AUB environments call this during application startup so an unreadable mount or
    /// invalid key cannot remain latent until the first payment request.
    /// </summary>
    public void ValidateKeyMaterial()
    {
        using var privateKey = LoadPrivateKey(_options.SigningPrivateKeyPath);
        using var platformKey = LoadPublicKey(_options.PlatformVerificationKeyPath);
        RequireFingerprint(
            privateKey,
            _options.SigningPublicKeySpkiSha256,
            "AUB_QRPH_SIGNING_KEY_FINGERPRINT_MISMATCH",
            "AUB QRPh signing key did not match its configured public fingerprint.");
        RequireFingerprint(
            platformKey,
            _options.PlatformVerificationKeySpkiSha256,
            "AUB_QRPH_PLATFORM_KEY_FINGERPRINT_MISMATCH",
            "AUB platform verification key did not match its configured public fingerprint.");
    }

    private static RSA LoadPrivateKey(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new AubQrphProtocolException("AUB_QRPH_SIGNING_KEY_NOT_CONFIGURED", "AUB QRPh signing key path is required.");
        }

        try
        {
            var pem = File.ReadAllText(path);
            var rsa = RSA.Create();
            rsa.ImportFromPem(pem);
            EnsureRsa2048(rsa, "AUB_QRPH_INVALID_SIGNING_KEY");
            _ = rsa.ExportParameters(includePrivateParameters: true);
            return rsa;
        }
        catch (AubQrphProtocolException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            throw new AubQrphProtocolException("AUB_QRPH_SIGNING_KEY_UNREADABLE", "AUB QRPh signing key could not be loaded.");
        }
    }

    private static RSA LoadPublicKey(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new AubQrphProtocolException("AUB_QRPH_PLATFORM_KEY_NOT_CONFIGURED", "AUB platform verification key path is required.");
        }

        try
        {
            var text = File.ReadAllText(path).Trim();
            if (text.Contains("PRIVATE KEY", StringComparison.Ordinal))
            {
                throw new AubQrphProtocolException(
                    "AUB_QRPH_INVALID_PLATFORM_KEY",
                    "AUB platform verification material must contain only a public key.");
            }

            var rsa = RSA.Create();
            if (text.Contains("BEGIN PUBLIC KEY", StringComparison.Ordinal))
            {
                rsa.ImportFromPem(text);
            }
            else
            {
                rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(text), out _);
            }

            EnsureRsa2048(rsa, "AUB_QRPH_INVALID_PLATFORM_KEY");
            return rsa;
        }
        catch (AubQrphProtocolException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or FormatException)
        {
            throw new AubQrphProtocolException("AUB_QRPH_PLATFORM_KEY_UNREADABLE", "AUB platform verification key could not be loaded.");
        }
    }

    private static void EnsureRsa2048(RSA rsa, string code)
    {
        if (rsa.KeySize != 2048)
        {
            rsa.Dispose();
            throw new AubQrphProtocolException(code, "AUB QRPh requires an RSA-2048 key.");
        }
    }

    private static void RequireFingerprint(RSA rsa, string expected, string code, string message)
    {
        var actual = Convert.ToHexString(SHA256.HashData(rsa.ExportSubjectPublicKeyInfo()));
        if (string.IsNullOrWhiteSpace(expected) ||
            !string.Equals(actual, expected.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new AubQrphProtocolException(code, message);
        }
    }
}
