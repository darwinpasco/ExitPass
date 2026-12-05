namespace ExitPass.PaymentOrchestrator.Application.Abstractions.Providers;

/// <summary>
/// Carries a provider-neutral, safe classification for a failed provider-session create.
/// Provider adapters must not place raw provider payloads, credentials, or secret paths in
/// this exception.
/// </summary>
public sealed class ProviderPaymentInitiationException : Exception
{
    public ProviderPaymentInitiationException(
        string errorCode,
        string message,
        ProviderPaymentInitiationFailureClassification classification,
        string? providerDiagnosticCode = null,
        string? providerFailureStage = null,
        int? providerHttpStatusCode = null,
        string? providerReasonCode = null,
        string? providerOperation = null,
        bool? hasCompleteErrorEnvelope = null,
        bool? hasContradictoryProviderOrderEvidence = null,
        DateTimeOffset? observedAtUtc = null,
        string? providerStatus = null,
        string? providerMessage = null,
        string? providerResultCode = null,
        string? providerErrorCode = null,
        string? providerErrorMessage = null,
        string? providerSignatureState = null,
        string? providerTextVerification = null)
        : base(message)
    {
        ErrorCode = ProviderDiagnosticTokenSafety.OptionalSafeToken(errorCode, 96) ??
                    "PROVIDER_INITIATION_FAILURE";
        Classification = classification;
        ProviderDiagnosticCode = ProviderDiagnosticTokenSafety.OptionalSafeToken(providerDiagnosticCode, 96);
        ProviderFailureStage = ProviderDiagnosticTokenSafety.OptionalSafeToken(providerFailureStage, 64);
        ProviderHttpStatusCode = providerHttpStatusCode;
        ProviderReasonCode = ProviderDiagnosticTokenSafety.OptionalSafeToken(providerReasonCode, 64);
        ProviderOperation = ProviderDiagnosticTokenSafety.OptionalSafeToken(providerOperation, 32);
        HasCompleteErrorEnvelope = hasCompleteErrorEnvelope;
        HasContradictoryProviderOrderEvidence = hasContradictoryProviderOrderEvidence;
        ObservedAtUtc = observedAtUtc ?? DateTimeOffset.UtcNow;
        ProviderStatus = ProviderDiagnosticTokenSafety.OptionalSafeToken(providerStatus, 64);
        ProviderMessage = ProviderDiagnosticTextSafety.OptionalSafeText(providerMessage, 256);
        ProviderResultCode = ProviderDiagnosticTokenSafety.OptionalSafeToken(providerResultCode, 96);
        ProviderErrorCode = ProviderDiagnosticTokenSafety.OptionalSafeToken(providerErrorCode, 96);
        ProviderErrorMessage = ProviderDiagnosticTextSafety.OptionalSafeText(providerErrorMessage, 256);
        ProviderSignatureState = ProviderDiagnosticTokenSafety.OptionalSafeToken(providerSignatureState, 32);
        ProviderTextVerification = ProviderDiagnosticTokenSafety.OptionalSafeToken(providerTextVerification, 32);
    }

    public string ErrorCode { get; }

    public ProviderPaymentInitiationFailureClassification Classification { get; }

    /// <summary>
    /// Gets an optional safe, provider-specific diagnostic code for internal telemetry.
    /// This value must never contain provider payloads, credentials, or secret paths.
    /// </summary>
    public string? ProviderDiagnosticCode { get; }

    /// <summary>
    /// Gets an optional bounded operation stage for internal telemetry.
    /// </summary>
    public string? ProviderFailureStage { get; }

    /// <summary>
    /// Gets the provider HTTP status observed for the failed operation, when an HTTP response was received.
    /// </summary>
    public int? ProviderHttpStatusCode { get; }

    /// <summary>
    /// Gets the exact provider reason code only after it passed bounded token validation.
    /// Diagnostic storage alone never makes this value eligible for fallback.
    /// </summary>
    public string? ProviderReasonCode { get; }

    /// <summary>
    /// Gets the bounded provider operation name, such as <c>CREATE</c> or <c>INQUIRY</c>.
    /// </summary>
    public string? ProviderOperation { get; }

    /// <summary>
    /// Gets a value indicating whether every relevant member of the provider error envelope was validated.
    /// </summary>
    public bool? HasCompleteErrorEnvelope { get; }

    /// <summary>
    /// Gets a value indicating whether the response also carried checkout, payment, or handoff evidence.
    /// </summary>
    public bool? HasContradictoryProviderOrderEvidence { get; }

    /// <summary>
    /// Gets the time at which the provider failure evidence was observed.
    /// </summary>
    public DateTimeOffset ObservedAtUtc { get; }

    public string? ProviderStatus { get; }

    public string? ProviderMessage { get; }

    public string? ProviderResultCode { get; }

    public string? ProviderErrorCode { get; }

    public string? ProviderErrorMessage { get; }

    public string? ProviderSignatureState { get; }

    public string? ProviderTextVerification { get; }
}

/// <summary>
/// Bounds free-form provider diagnostics and rejects values that could carry secrets,
/// signed payloads, QR data, or authorization material.
/// </summary>
public static class ProviderDiagnosticTextSafety
{
    private static readonly string[] SensitiveMarkers =
    [
        "authorization:",
        "bearer ",
        "basic ",
        "sk_live_",
        "sk_test_",
        "pk_live_",
        "pk_test_",
        "whsec_",
        "-----begin private key-----",
        "-----begin rsa private key-----",
        "private_key=",
        "private-key=",
        "client_secret=",
        "client-secret=",
        "password=",
        "credential=",
        "code_url",
        "qr_payload",
        "qr_code",
        "qrcode",
        "qr data"
    ];

    public static string? OptionalSafeText(string? value, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value) || maximumLength <= 0)
        {
            return null;
        }

        if (SensitiveMarkers.Any(marker => value.Contains(marker, StringComparison.OrdinalIgnoreCase)))
        {
            return "REDACTED";
        }

        var builder = new System.Text.StringBuilder(Math.Min(value.Length, maximumLength));
        var previousWasWhitespace = false;
        foreach (var character in value.Trim())
        {
            if (char.IsControl(character) || char.IsWhiteSpace(character))
            {
                if (!previousWasWhitespace && builder.Length > 0)
                {
                    builder.Append(' ');
                }

                previousWasWhitespace = true;
                continue;
            }

            builder.Append(character);
            previousWasWhitespace = false;
            if (builder.Length >= maximumLength)
            {
                break;
            }
        }

        if (builder.Length == 0)
        {
            return null;
        }

        var safe = builder.ToString();
        if (System.Text.RegularExpressions.Regex.IsMatch(
                safe,
                @"\b(?:authorization\s*(?:(?:[:=]\s*)?(?:basic|bearer)\b|[:=])|(?:basic|bearer)\s+\S+)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase |
                System.Text.RegularExpressions.RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(100)))
        {
            return "REDACTED";
        }

        safe = System.Text.RegularExpressions.Regex.Replace(
            safe,
            @"\b[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}\b",
            "REDACTED",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(100));
        safe = System.Text.RegularExpressions.Regex.Replace(
            safe,
            @"\b\d{9,}\b",
            "REDACTED",
            System.Text.RegularExpressions.RegexOptions.None,
            TimeSpan.FromMilliseconds(100));
        safe = System.Text.RegularExpressions.Regex.Replace(
            safe,
            @"\b[A-Za-z0-9+/]{80,}={0,2}\b",
            "REDACTED",
            System.Text.RegularExpressions.RegexOptions.None,
            TimeSpan.FromMilliseconds(100));
        safe = System.Text.RegularExpressions.Regex.Replace(
            safe,
            @"\b(authorization|(?:access|refresh|id)[_-]?token|api[_-]?key|client[_-]?secret|secret(?:[_-]?key)?|private[_-]?key|password|credential|signature|sign|code[_-]?url|qr[_-]?(?:payload|code|data))\s*[:=]\s*[^\s,;]+",
            "$1=REDACTED",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(100));
        return safe;
    }
}

/// <summary>
/// Validates bounded diagnostic tokens without transforming them. The exact returned value may be
/// used as diagnostic evidence, but this helper never establishes fallback eligibility.
/// </summary>
public static class ProviderDiagnosticTokenSafety
{
    private static readonly string[] CredentialPrefixes =
    [
        "sk_live_",
        "sk_test_",
        "pk_live_",
        "pk_test_",
        "whsec_",
        "bearer",
        "basic"
    ];

    public static string? OptionalSafeToken(
        string? value,
        int maximumLength,
        bool lowercaseOnly = false)
    {
        if (string.IsNullOrEmpty(value) ||
            value.Length > maximumLength ||
            !string.Equals(value, value.Trim(), StringComparison.Ordinal) ||
            LooksCredentialLike(value))
        {
            return null;
        }

        foreach (var character in value)
        {
            var isAllowed =
                character is >= 'a' and <= 'z' ||
                (!lowercaseOnly && character is >= 'A' and <= 'Z') ||
                character is >= '0' and <= '9' ||
                character is '_' or '-' or '.';
            if (!isAllowed)
            {
                return null;
            }
        }

        return value;
    }

    private static bool LooksCredentialLike(string value) =>
        CredentialPrefixes.Any(prefix => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Bounded, sanitized provider-initiation failure evidence suitable for durable provider-session diagnostics.
/// It intentionally excludes raw provider bodies, free-form detail, headers, and credentials.
/// </summary>
public sealed record ProviderPaymentInitiationDiagnosticEvidence(
    string FailureEvidenceCode,
    ProviderPaymentInitiationFailureClassification Classification,
    int? HttpStatusCode,
    string? InternalDiagnosticCode,
    string? ProviderReasonCode,
    string? ProviderOperation,
    string? FailureStage,
    bool? HasCompleteErrorEnvelope,
    bool? HasContradictoryProviderOrderEvidence,
    DateTimeOffset ObservedAtUtc,
    Guid? CorrelationId = null,
    string? ProviderStatus = null,
    string? ProviderMessage = null,
    string? ProviderResultCode = null,
    string? ProviderErrorCode = null,
    string? ProviderErrorMessage = null,
    string? ProviderSignatureState = null,
    string? ProviderTextVerification = null);

/// <summary>
/// Determines whether a failed create can be retried, reconciled, or rejected without
/// treating every provider error as an outage eligible for fallback.
/// </summary>
public enum ProviderPaymentInitiationFailureClassification
{
    ConclusivePreDispatchUnavailable = 1,
    DispatchUncertain = 2,
    SecurityOrConfiguration = 3,
    VerifiedTerminalNonCollectible = 4,

    /// <summary>
    /// The provider received the create request and returned authenticated, documented
    /// evidence that no provider order was created. This is not a pre-dispatch failure:
    /// durable evidence must retain that dispatch occurred before any secondary is selected.
    /// </summary>
    VerifiedCreateRejectedNoOrder = 5
}
