using ExitPass.PaymentOrchestrator.Application.Abstractions.Providers;
using Microsoft.Extensions.Logging;

namespace ExitPass.PaymentOrchestrator.Infrastructure.Providers.AubQrph;

/// <summary>
/// Acknowledges an AUB notification only after authenticity verification and durable outcome handling complete.
/// </summary>
/// <remarks>
/// BRD v1.2 Reference: Sections 9.10, 9.13, 12, and 14.
/// SDD v1.2 Reference: Sections 10.5.2, 10.5.3, and 10.7.
/// Authority Boundary: The processor never equates an HTTP/provider protocol success with Central PMS finality.
/// </remarks>
public sealed class AubQrphNotificationProcessor
{
    public const string SuccessAcknowledgement = "success";

    private static readonly TimeSpan DefaultDurableHandlingDeadline = TimeSpan.FromSeconds(4);

    private readonly AubQrphPaymentAdapter _adapter;
    private readonly IAubQrphVerifiedNotificationHandler _handler;
    private readonly ILogger<AubQrphNotificationProcessor> _logger;
    private readonly TimeSpan _durableHandlingDeadline;

    public AubQrphNotificationProcessor(
        AubQrphPaymentAdapter adapter,
        IAubQrphVerifiedNotificationHandler handler,
        ILogger<AubQrphNotificationProcessor> logger,
        TimeSpan? durableHandlingDeadline = null)
    {
        _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _durableHandlingDeadline = durableHandlingDeadline ?? DefaultDurableHandlingDeadline;
        if (_durableHandlingDeadline <= TimeSpan.Zero || _durableHandlingDeadline >= TimeSpan.FromSeconds(5))
        {
            throw new ArgumentOutOfRangeException(
                nameof(durableHandlingDeadline),
                "AUB durable notification handling must complete inside the provider's five-second acknowledgement window.");
        }
    }

    public async Task<AubQrphNotificationProcessResult> ProcessAsync(
        ProviderWebhookRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(_durableHandlingDeadline);
            var verification = await _adapter.VerifyWebhookAsync(request, deadline.Token);
            if (!verification.IsAuthentic)
            {
                return AubQrphNotificationProcessResult.Rejected(
                    verification.EventId,
                    401,
                    retryable: false);
            }

            var result = await _handler.HandleVerifiedAsync(verification, request, deadline.Token);
            if (!result.DurablyHandled)
            {
                return AubQrphNotificationProcessResult.Rejected(
                    result.Code,
                    503,
                    retryable: true);
            }

            return AubQrphNotificationProcessResult.Accepted(result.Code);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning(
                "AUB QRPh notification handling exceeded the durable acknowledgement deadline and was not acknowledged.");
            return AubQrphNotificationProcessResult.Rejected(
                "AUB_QRPH_NOTIFICATION_DURABILITY_TIMEOUT",
                503,
                retryable: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AUB QRPh notification handling did not reach the durable acknowledgement boundary.");
            return AubQrphNotificationProcessResult.Rejected(
                "AUB_QRPH_NOTIFICATION_DURABILITY_FAILED",
                503,
                retryable: true);
        }
    }
}

/// <summary>
/// Durable application boundary for an already-authenticated AUB notification.
/// </summary>
public interface IAubQrphVerifiedNotificationHandler
{
    Task<AubQrphVerifiedNotificationHandlingResult> HandleVerifiedAsync(
        ProviderWebhookVerificationResult verification,
        ProviderWebhookRequest request,
        CancellationToken cancellationToken);
}

public sealed record AubQrphVerifiedNotificationHandlingResult(bool DurablyHandled, string Code);

public sealed record AubQrphNotificationProcessResult(
    bool Acknowledged,
    string? ResponseBody,
    string Code,
    int StatusCode,
    bool Retryable)
{
    public static AubQrphNotificationProcessResult Accepted(string code) =>
        new(true, AubQrphNotificationProcessor.SuccessAcknowledgement, code, 200, false);

    public static AubQrphNotificationProcessResult Rejected(string code, int statusCode, bool retryable) =>
        new(false, null, code, statusCode, retryable);
}
