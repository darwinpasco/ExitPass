using System;
using System.Collections.Generic;

namespace ExitPass.PaymentOrchestrator.Contracts.Internal;

/// <summary>
/// Internal request from Central PMS to Payment Orchestrator to create a provider payment session.
///
/// BRD:
/// - 9.9 Payment Initiation
/// - 12 Payment Orchestration
///
/// SDD:
/// - 10.5.1 Initiate Provider Payment
///
/// Invariants Enforced:
/// - POA receives a payment intent derived from Central PMS authority.
/// - POA must not create independent financial truth.
/// </summary>
/// <param name="PaymentAttemptId">The canonical PaymentAttempt identifier from Central PMS.</param>
/// <param name="ProviderCode">The target provider code.</param>
/// <param name="ProviderProduct">The target provider product code.</param>
/// <param name="PaymentMethod">The canonical customer-selected payment method code.</param>
/// <param name="AmountMinor">The payable amount in minor currency units.</param>
/// <param name="Currency">The ISO currency code.</param>
/// <param name="Description">The human-readable payment description.</param>
/// <param name="IdempotencyKey">The idempotency key for safe retries.</param>
/// <param name="SuccessUrl">The success return URL for the parker flow.</param>
/// <param name="FailureUrl">The failure return URL for the parker flow.</param>
/// <param name="CancelUrl">The cancel return URL for the parker flow.</param>
/// <param name="WebhookUrl">The provider callback URL exposed by POA.</param>
/// <param name="Metadata">Additional metadata to correlate provider activity with ExitPass records.</param>
/// <param name="CustomerDisplayName">Customer-facing product or line-item name shown by the provider, when supported.</param>
/// <param name="OriginalCommercialTerms">Authoritative Central PMS commercial terms retained before provider dispatch for governed fallback recovery.</param>
public sealed record InitiateProviderPaymentRequest(
    Guid PaymentAttemptId,
    string ProviderCode,
    string ProviderProduct,
    string PaymentMethod,
    long AmountMinor,
    string Currency,
    string Description,
    string IdempotencyKey,
    string SuccessUrl,
    string FailureUrl,
    string CancelUrl,
    string WebhookUrl,
    IReadOnlyDictionary<string, string> Metadata,
    string? CustomerDisplayName = null,
    ProviderPaymentCommercialTerms? OriginalCommercialTerms = null);

/// <summary>
/// Immutable authoritative payable-basis evidence retained with a provider-session reservation.
/// </summary>
/// <remarks>
/// BRD v1.2 References: Sections 9.9, 9.13, and 12.
/// SDD v1.2 References: Sections 10.5.1 and 10.7.
/// Authority Boundary: Central PMS supplies the terms; Payment Orchestrator only compares them before governed fallback.
/// </remarks>
public sealed record ProviderPaymentCommercialTerms(
    int SchemaVersion,
    Guid ParkingSessionId,
    Guid TariffSnapshotId,
    Guid? SiteGroupId,
    Guid? SiteId,
    string VendorSystemId,
    string? TicketReference,
    string? PlateNumber,
    DateTimeOffset? EntryTime,
    long GrossAmountMinorUnits,
    long CouponDiscountAmountMinorUnits,
    long NetPayableMinorUnits,
    string Currency,
    string? TariffName,
    string? TariffVersion,
    string? TariffSource,
    string? VehicleTypeCode,
    bool ManualExitRequired,
    bool StatutoryDiscountApplied,
    Guid? StatutoryDiscountValidationId,
    Guid? StatutoryDiscountApplicationId,
    Guid? StatutoryDiscountDecisionCommandId,
    Guid? OriginalTariffSnapshotId,
    Guid? EffectiveTariffSnapshotId,
    Guid? AppliedTariffSnapshotId,
    string? PolicyResolutionBasis,
    Guid? StatutoryDiscountPolicyReferenceId,
    string? BenefitType,
    string? StatutoryDiscountEntitlementType,
    long? StatutoryDiscountAmountMinorUnits,
    long? StatutoryDiscountFinalPayableMinorUnits,
    DateTimeOffset? StatutoryDiscountDecisionTimestamp);
