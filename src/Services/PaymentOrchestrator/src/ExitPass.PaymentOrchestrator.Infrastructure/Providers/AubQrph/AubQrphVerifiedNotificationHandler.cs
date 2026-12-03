using ExitPass.PaymentOrchestrator.Application.Abstractions.Integrations;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Persistence;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Providers;
using ExitPass.PaymentOrchestrator.Application.Observability;
using ExitPass.PaymentOrchestrator.Application.UseCases.VerifyProviderWebhook;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace ExitPass.PaymentOrchestrator.Infrastructure.Providers.AubQrph;

/// <summary>
/// Connects authenticated AUB notifications to the canonical durable webhook and
/// Central PMS finality pipeline.
/// </summary>
/// <remarks>
/// The notification processor performs the first authenticity gate so an invalid
/// signature never enters this boundary. The canonical handler deliberately
/// verifies the original request again before it persists evidence; this keeps the
/// existing handler's authenticity invariant intact while retaining the exact raw
/// request needed for immutable callback evidence.
/// </remarks>
public sealed class AubQrphVerifiedNotificationHandler : IAubQrphVerifiedNotificationHandler
{
    private readonly VerifyProviderWebhookHandler _handler;
    private readonly IProviderSessionRepository _providerSessions;

    public AubQrphVerifiedNotificationHandler(
        ILogger<VerifyProviderWebhookHandler> logger,
        AubQrphPaymentAdapter adapter,
        IProviderWebhookEventRepository providerWebhookEvents,
        IProviderSessionRepository providerSessions,
        ICentralPmsPaymentOutcomeReporter centralPmsReporter,
        PaymentOrchestratorMetrics metrics)
    {
        _providerSessions = providerSessions ?? throw new ArgumentNullException(nameof(providerSessions));
        _handler = new VerifyProviderWebhookHandler(
            logger,
            adapter,
            providerWebhookEvents,
            providerSessions,
            centralPmsReporter,
            metrics);
    }

    public async Task<AubQrphVerifiedNotificationHandlingResult> HandleVerifiedAsync(
        ProviderWebhookVerificationResult verification,
        ProviderWebhookRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(verification);
        ArgumentNullException.ThrowIfNull(request);

        if (!verification.RawAttributes.TryGetValue("provider_order_reference", out var merchantOrderReference) ||
            string.IsNullOrWhiteSpace(merchantOrderReference))
        {
            return new AubQrphVerifiedNotificationHandlingResult(
                false,
                "AUB_QRPH_NOTIFICATION_ORDER_MISSING");
        }

        var persisted = await _providerSessions.FindByMerchantOrderReferenceAsync(
            ExitPass.PaymentOrchestrator.Contracts.Providers.ProviderCode.Aub,
            merchantOrderReference,
            cancellationToken).ConfigureAwait(false);
        var validationCode = ValidatePersistedBinding(persisted, verification);
        if (validationCode is not null)
        {
            return new AubQrphVerifiedNotificationHandlingResult(false, validationCode);
        }

        var enriched = EnrichWithPersistedCorrelation(
            verification,
            persisted ?? throw new InvalidOperationException("Validated AUB provider session was not available."));
        var result = await _handler.HandleAsync(
            request,
            (reverified, _) => Task.FromResult(MatchesAuthenticatedEvidence(reverified, verification)
                ? enriched
                : reverified with { IsAuthentic = false }),
            cancellationToken).ConfigureAwait(false);
        return new AubQrphVerifiedNotificationHandlingResult(result.Accepted, result.Code);
    }

    private static string? ValidatePersistedBinding(
        ProviderSessionRecord? persisted,
        ProviderWebhookVerificationResult verification)
    {
        if (persisted is null) return "AUB_QRPH_NOTIFICATION_UNKNOWN_SESSION";
        if (verification.PaymentAttemptId != Guid.Empty &&
            persisted.PaymentAttemptId != verification.PaymentAttemptId)
            return "AUB_QRPH_NOTIFICATION_ATTEMPT_MISMATCH";
        if (!string.Equals(persisted.ProviderSessionId, verification.ProviderSessionId, StringComparison.Ordinal))
            return "AUB_QRPH_NOTIFICATION_SESSION_MISMATCH";
        if (!string.Equals(
                persisted.ProviderProduct,
                ExitPass.PaymentOrchestrator.Contracts.Providers.ProviderProductCode.AubQrPh,
                StringComparison.Ordinal))
            return "AUB_QRPH_NOTIFICATION_PRODUCT_MISMATCH";
        if (persisted.AmountMinorUnits != verification.AmountMinor)
            return "AUB_QRPH_NOTIFICATION_AMOUNT_MISMATCH";
        if (!string.Equals(persisted.CurrencyCode, verification.Currency, StringComparison.Ordinal))
            return "AUB_QRPH_NOTIFICATION_CURRENCY_MISMATCH";
        if (persisted.ParkingSessionId is not Guid parkingSessionId || parkingSessionId == Guid.Empty)
            return "AUB_QRPH_NOTIFICATION_PARKING_SESSION_MISSING";
        if (!MatchesAttribute(verification, "provider_order_reference", persisted.MerchantOrderReference))
            return "AUB_QRPH_NOTIFICATION_ORDER_MISMATCH";
        if (!MatchesAttribute(verification, "merchant_profile", persisted.MerchantProfileCode))
            return "AUB_QRPH_NOTIFICATION_PROFILE_MISMATCH";
        if (!TryReadPersistedMerchantId(persisted.RequestPayloadJson, out var persistedMerchantId) ||
            !MatchesAttribute(verification, "mch_id", persistedMerchantId))
            return "AUB_QRPH_NOTIFICATION_MERCHANT_MISMATCH";
        if (!MatchesAttribute(verification, "provider_environment", persisted.ProviderEnvironment))
            return "AUB_QRPH_NOTIFICATION_ENVIRONMENT_MISMATCH";
        return null;
    }

    private static bool TryReadPersistedMerchantId(string requestPayloadJson, out string merchantId)
    {
        merchantId = string.Empty;
        if (string.IsNullOrWhiteSpace(requestPayloadJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(requestPayloadJson);
            if (!document.RootElement.TryGetProperty("Metadata", out var metadata) ||
                metadata.ValueKind != JsonValueKind.Object ||
                !metadata.TryGetProperty(AubQrphPaymentAdapter.MerchantIdMetadataKey, out var value) ||
                value.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            merchantId = value.GetString() ?? string.Empty;
            return !string.IsNullOrWhiteSpace(merchantId);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static ProviderWebhookVerificationResult EnrichWithPersistedCorrelation(
        ProviderWebhookVerificationResult verification,
        ProviderSessionRecord persisted)
    {
        var attributes = new Dictionary<string, string>(verification.RawAttributes, StringComparer.Ordinal)
        {
            ["parking_session_id"] = persisted.ParkingSessionId!.Value.ToString("D")
        };
        if (persisted.CorrelationId is Guid correlationId && correlationId != Guid.Empty)
        {
            attributes["correlation_id"] = correlationId.ToString("D");
        }

        return verification with
        {
            PaymentAttemptId = persisted.PaymentAttemptId,
            RawAttributes = attributes
        };
    }

    private static bool MatchesAttribute(
        ProviderWebhookVerificationResult verification,
        string key,
        string? expected) =>
        !string.IsNullOrWhiteSpace(expected) &&
        verification.RawAttributes.TryGetValue(key, out var actual) &&
        string.Equals(actual, expected, StringComparison.Ordinal);

    private static bool MatchesAuthenticatedEvidence(
        ProviderWebhookVerificationResult left,
        ProviderWebhookVerificationResult right) =>
        left.IsAuthentic &&
        left.PaymentAttemptId == right.PaymentAttemptId &&
        left.AmountMinor == right.AmountMinor &&
        string.Equals(left.EventId, right.EventId, StringComparison.Ordinal) &&
        string.Equals(left.ProviderSessionId, right.ProviderSessionId, StringComparison.Ordinal) &&
        string.Equals(left.ProviderReference, right.ProviderReference, StringComparison.Ordinal) &&
        string.Equals(left.Currency, right.Currency, StringComparison.Ordinal);
}
