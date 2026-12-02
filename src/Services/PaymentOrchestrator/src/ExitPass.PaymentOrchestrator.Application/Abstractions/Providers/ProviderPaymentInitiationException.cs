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
        ProviderPaymentInitiationFailureClassification classification)
        : base(message)
    {
        ErrorCode = errorCode;
        Classification = classification;
    }

    public string ErrorCode { get; }

    public ProviderPaymentInitiationFailureClassification Classification { get; }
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
    VerifiedTerminalNonCollectible = 4
}
