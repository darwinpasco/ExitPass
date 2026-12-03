using System;

namespace ExitPass.PaymentOrchestrator.Application.Abstractions.Persistence;

/// <summary>
/// Represents persisted provider session evidence owned by the Payment Orchestrator.
///
/// BRD:
/// - 14 Audit, Logging, and Reporting
///
/// SDD:
/// - 9.2 Payments Domain
///
/// Invariants Enforced:
/// - Provider session evidence must remain traceable to one PaymentAttempt.
/// </summary>
/// <param name="ProviderSessionRecordId">The internal provider session record identifier.</param>
/// <param name="PaymentAttemptId">The canonical PaymentAttempt identifier.</param>
/// <param name="ProviderCode">The provider code.</param>
/// <param name="ProviderProduct">The provider product code.</param>
/// <param name="ProviderSessionId">The provider-specific session identifier.</param>
/// <param name="ProviderReference">The provider reference, when available.</param>
/// <param name="SessionStatus">The normalized session status.</param>
/// <param name="RedirectUrl">The provider redirect URL, when applicable.</param>
/// <param name="QrPayload">The QR payload, when applicable.</param>
/// <param name="ExpiresAtUtc">The provider expiry timestamp, when applicable.</param>
/// <param name="IdempotencyKey">The idempotency key used during creation.</param>
/// <param name="CorrelationId">The cross-service correlation identifier, when available.</param>
/// <param name="RequestPayloadJson">The serialized request payload for evidence persistence.</param>
/// <param name="ResponsePayloadJson">The serialized response payload for evidence persistence.</param>
/// <param name="CreatedAtUtc">The creation timestamp in UTC.</param>
/// <param name="AmountMinorUnits">The requested provider amount in minor currency units, when loaded from persistence.</param>
/// <param name="CurrencyCode">The requested provider currency code, when loaded from persistence.</param>
/// <param name="MerchantProfileCode">The immutable merchant profile selected for this provider order.</param>
/// <param name="ProviderEnvironment">The immutable provider environment selected for this provider order.</param>
/// <param name="MerchantOrderReference">The merchant order reference persisted before provider dispatch.</param>
/// <param name="RoutingPolicyId">The routing policy snapshot used for this attempt.</param>
/// <param name="FallbackProviderCode">The configured secondary provider snapshot, when applicable.</param>
/// <param name="DispatchState">The durable provider-dispatch state.</param>
/// <param name="QrImageUrl">The provider-hosted QR image URL, when supplied.</param>
/// <param name="ParkingSessionId">The authoritative Central PMS parking session identifier.</param>
public sealed record ProviderSessionRecord(
    Guid ProviderSessionRecordId,
    Guid PaymentAttemptId,
    string ProviderCode,
    string ProviderProduct,
    string ProviderSessionId,
    string? ProviderReference,
    string SessionStatus,
    string? RedirectUrl,
    string? QrPayload,
    DateTimeOffset? ExpiresAtUtc,
    string IdempotencyKey,
    Guid? CorrelationId,
    string RequestPayloadJson,
    string ResponsePayloadJson,
    DateTimeOffset CreatedAtUtc,
    long? AmountMinorUnits = null,
    string? CurrencyCode = null,
    string? MerchantProfileCode = null,
    string? ProviderEnvironment = null,
    string? MerchantOrderReference = null,
    Guid? RoutingPolicyId = null,
    string? FallbackProviderCode = null,
    string DispatchState = "NOT_DISPATCHED",
    string? QrImageUrl = null,
    Guid? ParkingSessionId = null);
