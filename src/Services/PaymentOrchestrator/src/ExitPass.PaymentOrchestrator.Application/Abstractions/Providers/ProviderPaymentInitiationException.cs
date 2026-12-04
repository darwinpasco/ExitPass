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
        DateTimeOffset? observedAtUtc = null)
        : base(message)
    {
        ErrorCode = errorCode;
        Classification = classification;
        ProviderDiagnosticCode = providerDiagnosticCode;
        ProviderFailureStage = providerFailureStage;
        ProviderHttpStatusCode = providerHttpStatusCode;
        ProviderReasonCode = providerReasonCode;
        ProviderOperation = providerOperation;
        HasCompleteErrorEnvelope = hasCompleteErrorEnvelope;
        HasContradictoryProviderOrderEvidence = hasContradictoryProviderOrderEvidence;
        ObservedAtUtc = observedAtUtc ?? DateTimeOffset.UtcNow;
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
    DateTimeOffset ObservedAtUtc);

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
