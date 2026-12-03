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
        string? providerFailureStage = null)
        : base(message)
    {
        ErrorCode = errorCode;
        Classification = classification;
        ProviderDiagnosticCode = providerDiagnosticCode;
        ProviderFailureStage = providerFailureStage;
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
}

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
