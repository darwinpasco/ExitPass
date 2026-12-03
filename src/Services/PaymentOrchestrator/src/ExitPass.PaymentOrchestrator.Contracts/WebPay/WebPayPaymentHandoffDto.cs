namespace ExitPass.PaymentOrchestrator.Contracts.WebPay;

/// <summary>
/// Provider-neutral handoff instructions for continuing a WebPay payment flow.
/// </summary>
public sealed class WebPayPaymentHandoffDto
{
    /// <summary>
    /// Provider-neutral handoff type.
    /// </summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>
    /// Hosted payment or redirect URL, when available.
    /// </summary>
    public string? HandoffUrl { get; set; }

    /// <summary>
    /// QR payload or image URL, when available.
    /// </summary>
    public string? QrCodeUrl { get; set; }

    /// <summary>
    /// Provider-issued EMV QR payload rendered locally by WebPay.
    /// </summary>
    public string? QrPayload { get; set; }

    /// <summary>
    /// Provider-issued HTTPS QR image URL when available as a presentation fallback.
    /// </summary>
    public string? QrImageUrl { get; set; }

    /// <summary>
    /// Optional expiration timestamp for the handoff artifact.
    /// </summary>
    public DateTimeOffset? ExpiresAt { get; set; }
}
