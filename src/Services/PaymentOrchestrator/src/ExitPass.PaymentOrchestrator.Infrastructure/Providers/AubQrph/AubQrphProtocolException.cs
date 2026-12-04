using ExitPass.PaymentOrchestrator.Application.Abstractions.Providers;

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
        AubQrphFailureClassification classification = AubQrphFailureClassification.SecurityOrConfiguration,
        AubQrphResponseDiagnostic? diagnostic = null)
        : base(message)
    {
        Code = code;
        Classification = classification;
        Diagnostic = diagnostic;
    }

    /// <summary>
    /// Gets the safe deterministic failure code.
    /// </summary>
    public string Code { get; }

    /// <summary>
    /// Gets the fallback-safety classification for the failed operation.
    /// </summary>
    public AubQrphFailureClassification Classification { get; }

    /// <summary>
    /// Gets bounded provider response diagnostics. Provider text is explicitly labelled
    /// verified or unverified and never establishes payment finality or fallback eligibility.
    /// </summary>
    public AubQrphResponseDiagnostic? Diagnostic { get; }

    public AubQrphProtocolException WithDiagnostic(AubQrphResponseDiagnostic diagnostic) =>
        new(Code, Message, Classification, diagnostic with { InternalDiagnosticCode = Code });
}

/// <summary>
/// Bounded AUB response evidence retained independently of the response's authority.
/// </summary>
public sealed record AubQrphResponseDiagnostic(
    int? HttpStatusCode,
    string? Operation,
    string? FailureStage,
    string? Status,
    string? Message,
    string? ResultCode,
    string? ErrorCode,
    string? ErrorMessage,
    AubQrphSignatureState SignatureState,
    string? InternalDiagnosticCode,
    DateTimeOffset ObservedAtUtc)
{
    public string ProviderTextVerification =>
        SignatureState == AubQrphSignatureState.Verified ? "VERIFIED" : "UNVERIFIED";

    public static AubQrphResponseDiagnostic Create(
        int? httpStatusCode,
        string? operation,
        string? failureStage,
        AubQrphSignatureState signatureState,
        IReadOnlyDictionary<string, string>? fields = null,
        string? internalDiagnosticCode = null,
        DateTimeOffset? observedAtUtc = null) =>
        new(
            httpStatusCode,
            ProviderDiagnosticTokenSafety.OptionalSafeToken(operation, 64),
            ProviderDiagnosticTokenSafety.OptionalSafeToken(failureStage, 64),
            OptionalToken(fields, "status", 64),
            OptionalText(fields, "message"),
            OptionalToken(fields, "result_code", 96),
            OptionalToken(fields, "err_code", 96),
            OptionalText(fields, "err_msg"),
            signatureState,
            ProviderDiagnosticTokenSafety.OptionalSafeToken(internalDiagnosticCode, 96),
            observedAtUtc ?? DateTimeOffset.UtcNow);

    private static string? OptionalToken(
        IReadOnlyDictionary<string, string>? fields,
        string name,
        int maximumLength) =>
        fields is not null && fields.TryGetValue(name, out var value)
            ? ProviderDiagnosticTokenSafety.OptionalSafeToken(value, maximumLength)
            : null;

    private static string? OptionalText(IReadOnlyDictionary<string, string>? fields, string name) =>
        fields is not null && fields.TryGetValue(name, out var value)
            ? ProviderDiagnosticTextSafety.OptionalSafeText(value, 256)
            : null;
}

public enum AubQrphSignatureState
{
    NotEvaluated = 0,
    Missing = 1,
    Invalid = 2,
    Verified = 3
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
