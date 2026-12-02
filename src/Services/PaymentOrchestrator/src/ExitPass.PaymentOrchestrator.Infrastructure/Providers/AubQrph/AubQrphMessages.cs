namespace ExitPass.PaymentOrchestrator.Infrastructure.Providers.AubQrph;

/// <summary>
/// Provider-specific input for an AUB merchant-presented QR creation request.
/// </summary>
public sealed record AubQrphCreateRequest(
    string OutTradeNo,
    string Body,
    long TotalFee,
    string Attach,
    DateTimeOffset ExpirationUtc,
    string? Nonce = null);

/// <summary>
/// Authenticated AUB QR creation response.
/// </summary>
public sealed record AubQrphCreateResponse(
    string InvoiceId,
    string OutTradeNo,
    string? TransactionId,
    string QrPayload,
    string? QrImageUrl,
    DateTimeOffset? ExpiresAtUtc,
    IReadOnlyDictionary<string, string> Fields);

/// <summary>
/// Provider-specific input for an AUB QRPh order inquiry.
/// </summary>
public sealed record AubQrphQueryRequest(
    string InvoiceId,
    string? OutTradeNo,
    string? TransactionId,
    string? Nonce = null);

/// <summary>
/// Authenticated AUB QRPh order inquiry response.
/// </summary>
public sealed record AubQrphQueryResponse(
    string InvoiceId,
    string? OutTradeNo,
    string? TransactionId,
    bool PaymentCompleted,
    long? TotalFee,
    string? Currency,
    DateTimeOffset? CompletedAtUtc,
    IReadOnlyDictionary<string, string> Fields);
