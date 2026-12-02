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

/// <summary>
/// Provider-specific input for the documented generic merchant-order inquiry used when
/// a create request may have been dispatched but its QR/invoice response was lost.
/// </summary>
public sealed record AubQrphMerchantOrderQueryRequest(
    string OutTradeNo,
    string? TransactionId = null,
    string? Nonce = null);

/// <summary>
/// Authenticated generic inquiry evidence. This response never reconstructs a QR handoff;
/// it is terminal only when the signed response explicitly proves a successful trade.
/// </summary>
public sealed record AubQrphMerchantOrderQueryResponse(
    string OutTradeNo,
    string? TransactionId,
    string SourceStatus,
    bool PaymentCompleted,
    long? TotalFee,
    string? Currency,
    DateTimeOffset? CompletedAtUtc,
    IReadOnlyDictionary<string, string> Fields);
