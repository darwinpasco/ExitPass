namespace ExitPass.PaymentOrchestrator.Infrastructure.Providers.AubQrph;

/// <summary>
/// Represents a deterministic AUB QRPh protocol or authenticity failure.
/// </summary>
/// <remarks>
/// BRD v1.2 Reference: Sections 9.10, 9.13, and 12.
/// SDD v1.2 Reference: Sections 10.5.2, 10.5.3, and 10.7.
/// Authority Boundary: Invalid or ambiguous provider evidence must never be treated as payment finality.
/// </remarks>
public sealed class AubQrphProtocolException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AubQrphProtocolException"/> class.
    /// </summary>
    public AubQrphProtocolException(
        string code,
        string message,
        AubQrphFailureClassification classification = AubQrphFailureClassification.SecurityOrConfiguration)
        : base(message)
    {
        Code = code;
        Classification = classification;
    }

    /// <summary>
    /// Gets the safe deterministic failure code.
    /// </summary>
    public string Code { get; }

    /// <summary>
    /// Gets the fallback-safety classification for the failed operation.
    /// </summary>
    public AubQrphFailureClassification Classification { get; }
}

/// <summary>
/// Distinguishes fallback-safe provider evidence from ambiguous or security-sensitive failures.
/// </summary>
public enum AubQrphFailureClassification
{
    /// <summary>
    /// The provider was unavailable before any create request could be dispatched.
    /// </summary>
    ConclusivePreDispatchUnavailable = 1,

    /// <summary>
    /// A request may have reached the provider and its collectibility must be reconciled.
    /// </summary>
    DispatchUncertain = 2,

    /// <summary>
    /// Authentication, signature, merchant, amount, configuration, or protocol evidence is invalid.
    /// </summary>
    SecurityOrConfiguration = 3,

    /// <summary>
    /// Signed provider evidence proves the prior order is terminal and cannot collect payment.
    /// </summary>
    VerifiedTerminalNonCollectible = 4
}
