using System.Net;

namespace ExitPass.PaymentOrchestrator.Infrastructure.Providers.PayMongo;

/// <summary>
/// Represents a sanitized PayMongo provider API failure.
/// </summary>
public sealed class PayMongoProviderApiException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PayMongoProviderApiException"/> class.
    /// </summary>
    internal PayMongoProviderApiException(
        HttpStatusCode statusCode,
        PayMongoProviderFailureEvidence failureEvidence)
        : base(
            $"PayMongo provider request failed with status {(int)statusCode} " +
            $"({failureEvidence.DiagnosticCode}).")
    {
        StatusCode = statusCode;
        ReasonCode = failureEvidence.DiagnosticCode;
        ValidatedProviderReasonCode = failureEvidence.ValidatedProviderReasonCode;
        HasCompleteErrorEnvelope = failureEvidence.HasCompleteErrorEnvelope;
        HasContradictoryProviderOrderEvidence = failureEvidence.HasContradictoryProviderOrderEvidence;
        ObservedAtUtc = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Gets the provider HTTP status code.
    /// </summary>
    public HttpStatusCode StatusCode { get; }

    /// <summary>
    /// Gets the bounded internal diagnostic code. This value never contains an arbitrary provider error code.
    /// </summary>
    public string ReasonCode { get; }

    /// <summary>
    /// Gets the single provider reason code only when every error-envelope member was validated.
    /// </summary>
    internal string? ValidatedProviderReasonCode { get; }

    /// <summary>
    /// Gets a value indicating whether every member of the provider error envelope was validated.
    /// </summary>
    public bool HasCompleteErrorEnvelope { get; }

    /// <summary>
    /// Gets a value indicating whether the error response also carried checkout, payment, or handoff evidence.
    /// </summary>
    public bool HasContradictoryProviderOrderEvidence { get; }

    /// <summary>
    /// Gets the time at which the provider response was classified.
    /// </summary>
    public DateTimeOffset ObservedAtUtc { get; }
}

/// <summary>
/// Carries the complete, sanitized result of validating a PayMongo error response.
/// </summary>
/// <remarks>
/// BRD v1.2: Section 12 - Payment Orchestration.
/// SDD v1.2: Section 10.5.1 - Initiate Provider Payment.
/// Authority boundary: provider error evidence may guide orchestration only after the complete response is validated.
/// </remarks>
internal sealed record PayMongoProviderFailureEvidence(
    string DiagnosticCode,
    string? ValidatedProviderReasonCode,
    bool HasCompleteErrorEnvelope,
    bool HasContradictoryProviderOrderEvidence);
