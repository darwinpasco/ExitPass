namespace ExitPass.PaymentOrchestrator.Infrastructure.Providers.AubQrph;

/// <summary>
/// Externalized AUB QRPh merchant and transport configuration.
/// </summary>
/// <remarks>
/// BRD v1.2 Reference: Section 12 - Payment Orchestration.
/// SDD v1.2 Reference: Sections 4.2.7 and 11.
/// Authority Boundary: Private-key material remains backend-only and is never exposed to WebPay.
/// </remarks>
public sealed class AubQrphOptions
{
    public const string SectionName = "Payments:Providers:AubQrph";

    /// <summary>
    /// Enables the AUB QRPh adapter for environments whose merchant, key, and route configuration
    /// has been explicitly provisioned. Existing environments remain PayMongo-only by default.
    /// </summary>
    public bool Enabled { get; init; }

    public string GatewayUrl { get; init; } = "https://gateway.wepayez.com/pay/gateway";

    public string MerchantId { get; init; } = string.Empty;

    public string MerchantProfile { get; init; } = string.Empty;

    public string Environment { get; init; } = string.Empty;

    public string SigningPrivateKeyPath { get; init; } = string.Empty;

    /// <summary>
    /// Expected SHA-256 fingerprint of the merchant signing public key's DER SubjectPublicKeyInfo bytes.
    /// </summary>
    public string SigningPublicKeySpkiSha256 { get; init; } = string.Empty;

    public string PlatformVerificationKeyPath { get; init; } = string.Empty;

    /// <summary>
    /// Expected SHA-256 fingerprint of AUB's countersignature public key DER SubjectPublicKeyInfo bytes.
    /// </summary>
    public string PlatformVerificationKeySpkiSha256 { get; init; } = string.Empty;

    public string NotificationUrl { get; init; } = string.Empty;

    public string MerchantCreateIp { get; init; } = string.Empty;

    public string ProviderProductCode { get; init; } =
        ExitPass.PaymentOrchestrator.Contracts.Providers.ProviderProductCode.AubQrPh;

    public int TimeoutSeconds { get; init; } = 10;

    public int QrExpiryMinutes { get; init; } = 15;

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!IsSecureAbsoluteUrl(GatewayUrl)) errors.Add("GatewayUrl must be an absolute HTTPS URL, except for loopback test hosts.");
        if (!IsSecureAbsoluteUrl(NotificationUrl)) errors.Add("NotificationUrl must be an absolute HTTPS URL, except for loopback test hosts.");
        if (string.IsNullOrWhiteSpace(MerchantId)) errors.Add("MerchantId is required.");
        if (string.IsNullOrWhiteSpace(MerchantProfile)) errors.Add("MerchantProfile is required.");
        if (string.IsNullOrWhiteSpace(Environment)) errors.Add("Environment is required.");
        if (string.IsNullOrWhiteSpace(SigningPrivateKeyPath)) errors.Add("SigningPrivateKeyPath is required.");
        if (!IsSha256Fingerprint(SigningPublicKeySpkiSha256)) errors.Add("SigningPublicKeySpkiSha256 must contain 64 hexadecimal characters.");
        if (string.IsNullOrWhiteSpace(PlatformVerificationKeyPath)) errors.Add("PlatformVerificationKeyPath is required.");
        if (!IsSha256Fingerprint(PlatformVerificationKeySpkiSha256)) errors.Add("PlatformVerificationKeySpkiSha256 must contain 64 hexadecimal characters.");
        if (string.IsNullOrWhiteSpace(MerchantCreateIp)) errors.Add("MerchantCreateIp is required.");
        if (!string.Equals(
                ProviderProductCode,
                ExitPass.PaymentOrchestrator.Contracts.Providers.ProviderProductCode.AubQrPh,
                StringComparison.Ordinal))
        {
            errors.Add("ProviderProductCode must be AUB_QRPH.");
        }
        if (TimeoutSeconds is < 1 or > 60) errors.Add("TimeoutSeconds must be between 1 and 60.");
        if (QrExpiryMinutes is < 1 or > 1_440) errors.Add("QrExpiryMinutes must be between 1 and 1440.");
        return errors;
    }

    private static bool IsSecureAbsoluteUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps ||
         (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));

    private static bool IsSha256Fingerprint(string value) =>
        value?.Length == 64 && value.All(Uri.IsHexDigit);
}
