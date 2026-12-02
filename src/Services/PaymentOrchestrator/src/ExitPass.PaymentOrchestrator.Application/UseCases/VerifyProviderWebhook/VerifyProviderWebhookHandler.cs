using ExitPass.PaymentOrchestrator.Application.Abstractions.Integrations;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Persistence;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Providers;
using ExitPass.PaymentOrchestrator.Application.Observability;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Text.Json;

namespace ExitPass.PaymentOrchestrator.Application.UseCases.VerifyProviderWebhook;

/// <summary>
/// Verifies a provider webhook, persists immutable evidence, deduplicates provider events,
/// canonicalizes the provider result, and reports the verified outcome to Central PMS.
///
/// BRD:
/// - 9.10 Payment Processing and Confirmation
/// - 9.13 Timeout, Retry, and Duplicate Handling
/// - 14 Audit, Logging, and Reporting
///
/// SDD:
/// - 10.5.2 Payment Provider Webhook
/// - 10.5.3 Report Verified Payment Outcome
/// - 10.7 Idempotency and Concurrency Rules
///
/// Invariants Enforced:
/// - Only verified provider outcomes may enter the platform.
/// - Duplicate provider callbacks must not create duplicate control transitions.
/// - Only Central PMS may finalize PaymentAttempt state.
/// - Unknown provider sessions must be rejected deterministically and must not surface as unhandled 500 errors.
/// - Only authoritative provider events for the configured rail may mutate platform state.
/// </summary>
public sealed class VerifyProviderWebhookHandler
{
    private static readonly ActivitySource ActivitySource =
        new("ExitPass.PaymentOrchestrator.Application");

    private const string PayMongoProviderCode = "PAYMONGO";
    private const string PayMongoCheckoutSessionProduct = "PAYMONGO_CHECKOUT_SESSION";
    private const string NonAuthoritativePaymentPaidEvent = "payment.paid";
    private static readonly Guid PaymentOrchestratorServiceIdentityId =
        Guid.Parse("d47280c6-5e0f-528d-8b22-f026e13f9cd6");

    private readonly ILogger<VerifyProviderWebhookHandler> _logger;
    private readonly IPaymentProviderAdapter _adapter;
    private readonly IProviderWebhookEventRepository _providerWebhookEventRepository;
    private readonly IProviderSessionRepository _providerSessionRepository;
    private readonly ICentralPmsPaymentOutcomeReporter _centralPmsPaymentOutcomeReporter;
    private readonly PaymentOrchestratorMetrics _metrics;

    /// <summary>
    /// Initializes a new instance of the <see cref="VerifyProviderWebhookHandler"/> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    /// <param name="adapter">The payment provider adapter.</param>
    /// <param name="providerWebhookEventRepository">The provider webhook event repository.</param>
    /// <param name="providerSessionRepository">The provider session repository.</param>
    /// <param name="centralPmsPaymentOutcomeReporter">The Central PMS payment outcome reporter.</param>
    public VerifyProviderWebhookHandler(
        ILogger<VerifyProviderWebhookHandler> logger,
        IPaymentProviderAdapter adapter,
        IProviderWebhookEventRepository providerWebhookEventRepository,
        IProviderSessionRepository providerSessionRepository,
        ICentralPmsPaymentOutcomeReporter centralPmsPaymentOutcomeReporter,
        PaymentOrchestratorMetrics? metrics = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        _providerWebhookEventRepository = providerWebhookEventRepository ?? throw new ArgumentNullException(nameof(providerWebhookEventRepository));
        _providerSessionRepository = providerSessionRepository ?? throw new ArgumentNullException(nameof(providerSessionRepository));
        _centralPmsPaymentOutcomeReporter = centralPmsPaymentOutcomeReporter ?? throw new ArgumentNullException(nameof(centralPmsPaymentOutcomeReporter));
        _metrics = metrics ?? new PaymentOrchestratorMetrics();
    }

    /// <summary>
    /// Verifies and processes a provider webhook request.
    /// </summary>
    /// <param name="request">The provider webhook request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The deterministic webhook handling result.</returns>
    public Task<VerifyProviderWebhookResult> HandleAsync(
        ProviderWebhookRequest request,
        CancellationToken cancellationToken) =>
        HandleAsync(request, verificationEnricher: null, cancellationToken);

    /// <summary>
    /// Verifies and processes a provider webhook, allowing a provider-specific
    /// boundary to add only persisted internal correlation after authenticity
    /// has been established.
    /// </summary>
    public async Task<VerifyProviderWebhookResult> HandleAsync(
        ProviderWebhookRequest request,
        Func<ProviderWebhookVerificationResult, CancellationToken, Task<ProviderWebhookVerificationResult>>? verificationEnricher,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var activity = ActivitySource.StartActivity("VerifyProviderWebhook");
        activity?.SetTag("provider.code", _adapter.ProviderCode);
        activity?.SetTag("provider.product", _adapter.ProviderProduct);
        _metrics.ProviderWebhookReceived(_adapter.ProviderCode, _adapter.ProviderProduct);

        var verification = await _adapter.VerifyWebhookAsync(request, cancellationToken);

        if (verification.IsAuthentic && verificationEnricher is not null)
        {
            verification = await verificationEnricher(verification, cancellationToken).ConfigureAwait(false);
        }

        activity?.SetTag("provider_event.id", verification.EventId);
        activity?.SetTag("provider_event.type", verification.EventType);
        activity?.SetTag("payment_attempt.id", verification.PaymentAttemptId);
        activity?.SetTag("provider_session.id", verification.ProviderSessionId);
        activity?.SetTag("provider_reference", verification.ProviderReference);

        if (!verification.IsAuthentic)
        {
            _logger.LogWarning(
                "Rejected provider webhook because authenticity verification failed. ProviderCode {ProviderCode}, EventId {EventId}",
                _adapter.ProviderCode,
                verification.EventId);

            TagRejected(activity, "WEBHOOK_NOT_AUTHENTIC");
            return VerifyProviderWebhookResult.CreateRejected("WEBHOOK_NOT_AUTHENTIC");
        }

        _metrics.ProviderWebhookVerified(_adapter.ProviderCode, _adapter.ProviderProduct, verification.EventType);

        if (ShouldIgnoreAsNonAuthoritativeEvent(verification.EventType))
        {
            _logger.LogInformation(
                "Ignored non-authoritative provider webhook event for rail. ProviderCode {ProviderCode}, ProviderProduct {ProviderProduct}, EventId {EventId}, EventType {EventType}",
                _adapter.ProviderCode,
                _adapter.ProviderProduct,
                verification.EventId,
                verification.EventType);

            activity?.SetTag("webhook.accepted", true);
            activity?.SetTag("webhook.duplicate", false);
            activity?.SetTag("webhook.ignored", true);
            activity?.SetTag("webhook.ignore_reason", "NON_AUTHORITATIVE_EVENT_FOR_RAIL");

            return VerifyProviderWebhookResult.CreateIgnored(verification.EventId);
        }

        if (!TryBuildVerifiedOutcomeReport(_adapter.ProviderCode, verification, out var report, out var rejectionCode))
        {
            var resolvedRejectionCode = rejectionCode ?? "WEBHOOK_REJECTED";

            _logger.LogWarning(
                "Rejected verified provider webhook because required internal attributes are missing. ProviderCode {ProviderCode}, EventId {EventId}, RejectionCode {RejectionCode}",
                _adapter.ProviderCode,
                verification.EventId,
                resolvedRejectionCode);

            TagRejected(activity, resolvedRejectionCode);
            return VerifyProviderWebhookResult.CreateRejected(resolvedRejectionCode);
        }

        var providerSession = await _providerSessionRepository.FindByProviderSessionIdAsync(
            _adapter.ProviderCode,
            verification.ProviderSessionId,
            cancellationToken);
        if (!TryValidateProviderSession(providerSession, verification, out var validationRejectionCode))
        {
            var resolvedRejectionCode = validationRejectionCode ?? "WEBHOOK_PROVIDER_SESSION_INVALID";

            _logger.LogWarning(
                "Rejected verified provider webhook because provider session validation failed. ProviderCode {ProviderCode}, EventId {EventId}, ProviderSessionId {ProviderSessionId}, RejectionCode {RejectionCode}",
                _adapter.ProviderCode,
                verification.EventId,
                verification.ProviderSessionId,
                resolvedRejectionCode);

            TagRejected(activity, resolvedRejectionCode);
            return VerifyProviderWebhookResult.CreateRejected(resolvedRejectionCode);
        }

        var eventRecord = new ProviderWebhookEventRecord(
            Guid.NewGuid(),
            _adapter.ProviderCode,
            verification.EventId,
            verification.EventType,
            verification.ProviderReference,
            verification.ProviderSessionId,
            verification.PaymentAttemptId,
            JsonSerializer.Serialize(request.Headers),
            request.RawBody,
            true,
            false,
            DateTimeOffset.UtcNow);

        var outcomeCommittedTransactionally = false;
        if (_providerWebhookEventRepository is IProviderWebhookOutcomeCommitter outcomeCommitter)
        {
            ProviderWebhookOutcomeCommitResult commitResult;
            try
            {
                commitResult = await outcomeCommitter.CommitVerifiedOutcomeAsync(
                    eventRecord,
                    verification.CanonicalStatus.ToString().ToUpperInvariant(),
                    cancellationToken);
            }
            catch (ProviderWebhookEvidenceConflictException exception)
            {
                _logger.LogWarning(
                    exception,
                    "Rejected provider webhook because its event identifier conflicts with immutable callback evidence. ProviderCode {ProviderCode}, EventId {EventId}",
                    _adapter.ProviderCode,
                    verification.EventId);

                TagRejected(activity, "WEBHOOK_DUPLICATE_EVIDENCE_MISMATCH");
                return VerifyProviderWebhookResult.CreateRejected("WEBHOOK_DUPLICATE_EVIDENCE_MISMATCH");
            }
            catch (UnknownProviderSessionException exception)
            {
                _logger.LogWarning(
                    exception,
                    "Rejected provider webhook because the provider session is unknown at transactional commit. ProviderCode {ProviderCode}, EventId {EventId}, ProviderSessionId {ProviderSessionId}",
                    _adapter.ProviderCode,
                    verification.EventId,
                    verification.ProviderSessionId);

                TagRejected(activity, "WEBHOOK_UNKNOWN_PROVIDER_SESSION");
                return VerifyProviderWebhookResult.CreateRejected("WEBHOOK_UNKNOWN_PROVIDER_SESSION");
            }
            catch (ProviderSessionOutcomeConflictException exception)
            {
                _logger.LogWarning(
                    exception,
                    "Rejected provider webhook because it conflicts with existing terminal provider-session evidence. ProviderCode {ProviderCode}, EventId {EventId}, ProviderSessionId {ProviderSessionId}",
                    _adapter.ProviderCode,
                    verification.EventId,
                    verification.ProviderSessionId);

                TagRejected(activity, "WEBHOOK_PROVIDER_SESSION_OUTCOME_CONFLICT");
                return VerifyProviderWebhookResult.CreateRejected("WEBHOOK_PROVIDER_SESSION_OUTCOME_CONFLICT");
            }

            if (commitResult == ProviderWebhookOutcomeCommitResult.IdenticalDuplicate)
            {
                await ReplayDuplicateTerminalOutcomeAsync(
                    verification,
                    report,
                    activity,
                    cancellationToken);

                _logger.LogInformation(
                    "Accepted exact duplicate provider webhook after transactional commit. ProviderCode {ProviderCode}, EventId {EventId}",
                    _adapter.ProviderCode,
                    verification.EventId);

                activity?.SetTag("webhook.accepted", true);
                activity?.SetTag("webhook.duplicate", true);
                activity?.SetTag("webhook.ignored", false);
                _metrics.ProviderWebhookDuplicateIgnored(_adapter.ProviderCode, _adapter.ProviderProduct);

                return VerifyProviderWebhookResult.CreateAcceptedDuplicate(verification.EventId);
            }

            outcomeCommittedTransactionally = true;
        }

        if (!outcomeCommittedTransactionally)
        {
            var isDuplicate = await _providerWebhookEventRepository.ExistsByProviderEventIdAsync(
                _adapter.ProviderCode,
                verification.EventId,
                cancellationToken);

            if (isDuplicate)
            {
                if (!await IsMatchingDuplicateEvidenceAsync(eventRecord, cancellationToken))
                {
                    TagRejected(activity, "WEBHOOK_DUPLICATE_EVIDENCE_MISMATCH");
                    return VerifyProviderWebhookResult.CreateRejected("WEBHOOK_DUPLICATE_EVIDENCE_MISMATCH");
                }

                await ReplayDuplicateTerminalOutcomeAsync(
                    verification,
                    report,
                    activity,
                    cancellationToken);

                _logger.LogInformation(
                    "Accepted duplicate provider webhook before persistence. ProviderCode {ProviderCode}, EventId {EventId}",
                    _adapter.ProviderCode,
                    verification.EventId);

                activity?.SetTag("webhook.accepted", true);
                activity?.SetTag("webhook.duplicate", true);
                activity?.SetTag("webhook.ignored", false);

                _metrics.ProviderWebhookDuplicateIgnored(_adapter.ProviderCode, _adapter.ProviderProduct);

                return VerifyProviderWebhookResult.CreateAcceptedDuplicate(verification.EventId);
            }

            try
            {
                await _providerWebhookEventRepository.AddAsync(eventRecord, cancellationToken);
            }
            catch (DuplicateProviderWebhookEventException)
            {
                if (!await IsMatchingDuplicateEvidenceAsync(eventRecord, cancellationToken))
                {
                    TagRejected(activity, "WEBHOOK_DUPLICATE_EVIDENCE_MISMATCH");
                    return VerifyProviderWebhookResult.CreateRejected("WEBHOOK_DUPLICATE_EVIDENCE_MISMATCH");
                }

                await ReplayDuplicateTerminalOutcomeAsync(
                    verification,
                    report,
                    activity,
                    cancellationToken);

                _logger.LogInformation(
                    "Accepted duplicate provider webhook after unique-constraint detection. ProviderCode {ProviderCode}, EventId {EventId}",
                    _adapter.ProviderCode,
                    verification.EventId);

                activity?.SetTag("webhook.accepted", true);
                activity?.SetTag("webhook.duplicate", true);
                activity?.SetTag("webhook.ignored", false);

                _metrics.ProviderWebhookDuplicateIgnored(_adapter.ProviderCode, _adapter.ProviderProduct);

                return VerifyProviderWebhookResult.CreateAcceptedDuplicate(verification.EventId);
            }
            catch (UnknownProviderSessionException exception)
            {
                _logger.LogWarning(
                    exception,
                    "Rejected provider webhook because the provider session is unknown. ProviderCode {ProviderCode}, EventId {EventId}, ProviderSessionId {ProviderSessionId}",
                    _adapter.ProviderCode,
                    verification.EventId,
                    verification.ProviderSessionId);

                TagRejected(activity, "WEBHOOK_UNKNOWN_PROVIDER_SESSION");
                return VerifyProviderWebhookResult.CreateRejected("WEBHOOK_UNKNOWN_PROVIDER_SESSION");
            }
            try
            {
                await _providerSessionRepository.MarkWebhookOutcomeAsync(
                    _adapter.ProviderCode,
                    verification.ProviderSessionId,
                    verification.ProviderReference,
                    verification.CanonicalStatus.ToString().ToUpperInvariant(),
                    cancellationToken);
            }
            catch (UnknownProviderSessionException exception)
            {
                _logger.LogWarning(
                    exception,
                    "Rejected provider webhook because the provider session disappeared before outcome update. ProviderCode {ProviderCode}, EventId {EventId}, ProviderSessionId {ProviderSessionId}",
                    _adapter.ProviderCode,
                    verification.EventId,
                    verification.ProviderSessionId);

                TagRejected(activity, "WEBHOOK_UNKNOWN_PROVIDER_SESSION");
                return VerifyProviderWebhookResult.CreateRejected("WEBHOOK_UNKNOWN_PROVIDER_SESSION");
            }
            catch (ProviderSessionOutcomeConflictException exception)
            {
                _logger.LogWarning(
                    exception,
                    "Rejected provider webhook because it conflicts with existing terminal provider-session evidence. ProviderCode {ProviderCode}, EventId {EventId}, ProviderSessionId {ProviderSessionId}",
                    _adapter.ProviderCode,
                    verification.EventId,
                    verification.ProviderSessionId);

                TagRejected(activity, "WEBHOOK_PROVIDER_SESSION_OUTCOME_CONFLICT");
                return VerifyProviderWebhookResult.CreateRejected("WEBHOOK_PROVIDER_SESSION_OUTCOME_CONFLICT");
            }
        }

        if (!verification.IsTerminal)
        {
            _logger.LogInformation(
                "Accepted non-terminal provider webhook without reporting finality to Central PMS. ProviderCode {ProviderCode}, EventId {EventId}, PaymentAttemptId {PaymentAttemptId}, CanonicalStatus {CanonicalStatus}",
                _adapter.ProviderCode,
                verification.EventId,
                verification.PaymentAttemptId,
                verification.CanonicalStatus);

            activity?.SetTag("webhook.accepted", true);
            activity?.SetTag("webhook.duplicate", false);
            activity?.SetTag("webhook.ignored", false);
            activity?.SetTag("central_pms.reported", false);
            activity?.SetTag("payment.canonical_status", verification.CanonicalStatus.ToString().ToUpperInvariant());

            return VerifyProviderWebhookResult.CreateAccepted(verification.EventId);
        }

        var resolvedReport = report ?? throw new InvalidOperationException(
            "Verified payment outcome report must be created before reporting to Central PMS.");

        try
        {
            await _centralPmsPaymentOutcomeReporter.ReportVerifiedOutcomeAsync(resolvedReport, cancellationToken);
        }
        catch (Exception exception)
        {
            _metrics.ProviderWebhookFinalizationFailed(
                _adapter.ProviderCode,
                _adapter.ProviderProduct,
                exception.GetType().Name);
            throw;
        }

        _logger.LogInformation(
            "Reported verified provider outcome to Central PMS. ProviderCode {ProviderCode}, EventId {EventId}, PaymentAttemptId {PaymentAttemptId}, CanonicalStatus {CanonicalStatus}",
            _adapter.ProviderCode,
            verification.EventId,
            verification.PaymentAttemptId,
            verification.CanonicalStatus);

        activity?.SetTag("webhook.accepted", true);
        activity?.SetTag("webhook.duplicate", false);
        activity?.SetTag("webhook.ignored", false);
        activity?.SetTag("payment.canonical_status", verification.CanonicalStatus.ToString().ToUpperInvariant());
        activity?.SetTag("correlation_id", resolvedReport.CorrelationId);
        activity?.SetTag("parking_session_id", resolvedReport.ParkingSessionId);

        return VerifyProviderWebhookResult.CreateAccepted(verification.EventId);
    }

    private async Task<bool> IsMatchingDuplicateEvidenceAsync(
        ProviderWebhookEventRecord eventRecord,
        CancellationToken cancellationToken)
    {
        if (_providerWebhookEventRepository is IProviderWebhookDuplicateEvidenceVerifier verifier)
        {
            return await verifier.MatchesPersistedEvidenceAsync(eventRecord, cancellationToken);
        }

        // Existing providers retain their established duplicate behavior. AUB notifications
        // must fail closed because their transaction id is also the security-sensitive event id.
        return !string.Equals(_adapter.ProviderCode, "AUB", StringComparison.OrdinalIgnoreCase);
    }

    private async Task ReplayDuplicateTerminalOutcomeAsync(
        ProviderWebhookVerificationResult verification,
        VerifiedPaymentOutcomeReport? report,
        Activity? activity,
        CancellationToken cancellationToken)
    {
        if (!verification.IsTerminal)
        {
            return;
        }

        var resolvedReport = report ?? throw new InvalidOperationException(
            "Verified payment outcome report must be created before replaying terminal finality to Central PMS.");

        try
        {
            await _centralPmsPaymentOutcomeReporter.ReportVerifiedOutcomeAsync(
                resolvedReport,
                cancellationToken);
        }
        catch (Exception exception)
        {
            _metrics.ProviderWebhookFinalizationFailed(
                _adapter.ProviderCode,
                _adapter.ProviderProduct,
                exception.GetType().Name);
            throw;
        }

        _logger.LogInformation(
            "Replayed duplicate verified provider outcome to Central PMS. ProviderCode {ProviderCode}, EventId {EventId}, PaymentAttemptId {PaymentAttemptId}, CanonicalStatus {CanonicalStatus}",
            _adapter.ProviderCode,
            verification.EventId,
            verification.PaymentAttemptId,
            verification.CanonicalStatus);

        activity?.SetTag("central_pms.reported", true);
        activity?.SetTag("payment.canonical_status", verification.CanonicalStatus.ToString().ToUpperInvariant());
        activity?.SetTag("correlation_id", resolvedReport.CorrelationId);
        activity?.SetTag("parking_session_id", resolvedReport.ParkingSessionId);
    }

    private bool ShouldIgnoreAsNonAuthoritativeEvent(string eventType)
    {
        if (!string.Equals(_adapter.ProviderCode, PayMongoProviderCode, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.Equals(_adapter.ProviderProduct, PayMongoCheckoutSessionProduct, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return string.Equals(eventType, NonAuthoritativePaymentPaidEvent, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Builds the verified outcome report from provider verification output.
    /// Missing internal attributes must produce deterministic business rejection,
    /// not unhandled 500 errors.
    /// </summary>
    /// <param name="providerCode">The normalized payment provider code from the active adapter.</param>
    /// <param name="verification">The provider verification result.</param>
    /// <param name="report">The resolved verified outcome report.</param>
    /// <param name="rejectionCode">The deterministic rejection code when the report cannot be built.</param>
    /// <returns><see langword="true"/> when a valid report was produced, otherwise <see langword="false"/>.</returns>
    private static bool TryBuildVerifiedOutcomeReport(
        string providerCode,
        ProviderWebhookVerificationResult verification,
        out VerifiedPaymentOutcomeReport? report,
        out string? rejectionCode)
    {
        var rawAttributes = verification.RawAttributes ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (!TryGetRequiredGuid(rawAttributes, "parking_session_id", out var parkingSessionId))
        {
            report = null;
            rejectionCode = "WEBHOOK_MISSING_PARKING_SESSION_ID";
            return false;
        }

        var requestedByUserId = ResolveRequestedByUserId(rawAttributes);

        report = new VerifiedPaymentOutcomeReport(
            PaymentAttemptId: verification.PaymentAttemptId,
            ParkingSessionId: parkingSessionId,
            RequestedByUserId: requestedByUserId,
            CorrelationId: ResolveCorrelationId(rawAttributes),
            ProviderCode: providerCode,
            ProviderReference: verification.ProviderReference,
            ProviderSessionId: verification.ProviderSessionId,
            CanonicalStatus: verification.CanonicalStatus.ToString().ToUpperInvariant(),
            OccurredAtUtc: verification.OccurredAtUtc,
            AmountMinor: verification.AmountMinor,
            Currency: verification.Currency,
            EventId: verification.EventId,
            IsTerminal: verification.IsTerminal,
            IsSuccess: verification.IsSuccess,
            RawAttributes: rawAttributes);

        rejectionCode = null;
        return true;
    }

    private static Guid ResolveRequestedByUserId(IReadOnlyDictionary<string, string> rawAttributes)
    {
        return TryGetRequiredGuid(rawAttributes, "requested_by_user_id", out var requestedByUserId)
            ? requestedByUserId
            : PaymentOrchestratorServiceIdentityId;
    }

    private static bool TryValidateProviderSession(
        ProviderSessionRecord? providerSession,
        ProviderWebhookVerificationResult verification,
        out string? rejectionCode)
    {
        if (providerSession is null)
        {
            rejectionCode = "WEBHOOK_UNKNOWN_PROVIDER_SESSION";
            return false;
        }

        if (providerSession.PaymentAttemptId != Guid.Empty &&
            providerSession.PaymentAttemptId != verification.PaymentAttemptId)
        {
            rejectionCode = "WEBHOOK_PAYMENT_ATTEMPT_MISMATCH";
            return false;
        }

        if (providerSession.AmountMinorUnits is long expectedAmount &&
            expectedAmount != verification.AmountMinor)
        {
            rejectionCode = "WEBHOOK_AMOUNT_MISMATCH";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(providerSession.CurrencyCode) &&
            !string.Equals(providerSession.CurrencyCode, verification.Currency, StringComparison.OrdinalIgnoreCase))
        {
            rejectionCode = "WEBHOOK_CURRENCY_MISMATCH";
            return false;
        }

        var persistedStatus = NormalizeProviderSessionStatus(providerSession.SessionStatus);
        var incomingStatus = NormalizeProviderSessionStatus(verification.CanonicalStatus.ToString());
        if (IsTerminalProviderSessionStatus(persistedStatus) &&
            !string.Equals(persistedStatus, incomingStatus, StringComparison.Ordinal))
        {
            rejectionCode = "WEBHOOK_PROVIDER_SESSION_OUTCOME_CONFLICT";
            return false;
        }

        if (IsTerminalProviderSessionStatus(persistedStatus) &&
            !string.IsNullOrWhiteSpace(providerSession.ProviderReference) &&
            !string.IsNullOrWhiteSpace(verification.ProviderReference) &&
            !string.Equals(providerSession.ProviderReference, verification.ProviderReference, StringComparison.Ordinal))
        {
            rejectionCode = "WEBHOOK_PROVIDER_REFERENCE_CONFLICT";
            return false;
        }

        rejectionCode = null;
        return true;
    }

    private static string NormalizeProviderSessionStatus(string? status) =>
        status?.Trim().ToUpperInvariant() switch
        {
            "SUCCESS" or "SUCCEEDED" or "PAID" or "CONFIRMED" => "PAID",
            "FAILED" => "FAILED",
            "EXPIRED" => "EXPIRED",
            "CANCELLED" => "CANCELLED",
            _ => "PENDING"
        };

    private static bool IsTerminalProviderSessionStatus(string status) =>
        status is "PAID" or "FAILED" or "EXPIRED" or "CANCELLED";

    private static bool TryGetRequiredGuid(
        IReadOnlyDictionary<string, string> rawAttributes,
        string key,
        out Guid value)
    {
        value = Guid.Empty;

        if (!rawAttributes.TryGetValue(key, out var rawValue) ||
            string.IsNullOrWhiteSpace(rawValue) ||
            !Guid.TryParse(rawValue, out var parsed))
        {
            return false;
        }

        value = parsed;
        return true;
    }

    private static Guid ResolveCorrelationId(IReadOnlyDictionary<string, string> rawAttributes)
    {
        if (rawAttributes.TryGetValue("correlation_id", out var value) &&
            Guid.TryParse(value, out var parsed))
        {
            return parsed;
        }

        return Guid.NewGuid();
    }

    private static void TagRejected(Activity? activity, string rejectionCode)
    {
        activity?.SetTag("webhook.accepted", false);
        activity?.SetTag("webhook.duplicate", false);
        activity?.SetTag("webhook.ignored", false);
        activity?.SetTag("webhook.rejection_code", rejectionCode);
        activity?.SetTag("failure_class", "BUSINESS_REJECTION");
    }
}

/// <summary>
/// Represents the deterministic result of provider webhook verification and handling.
/// </summary>
/// <param name="Accepted">Indicates whether the webhook was accepted.</param>
/// <param name="Duplicate">Indicates whether the webhook was treated as a duplicate.</param>
/// <param name="Ignored">Indicates whether the webhook was intentionally ignored.</param>
/// <param name="Code">The deterministic result code or event identifier.</param>
public sealed record VerifyProviderWebhookResult(
    bool Accepted,
    bool Duplicate,
    bool Ignored,
    string Code)
{
    /// <summary>
    /// Creates a rejected webhook handling result.
    /// </summary>
    /// <param name="code">The rejection code.</param>
    /// <returns>The rejected result.</returns>
    public static VerifyProviderWebhookResult CreateRejected(string code) => new(false, false, false, code);

    /// <summary>
    /// Creates an accepted webhook handling result.
    /// </summary>
    /// <param name="eventId">The provider event identifier.</param>
    /// <returns>The accepted result.</returns>
    public static VerifyProviderWebhookResult CreateAccepted(string eventId) => new(true, false, false, eventId);

    /// <summary>
    /// Creates an accepted duplicate webhook handling result.
    /// </summary>
    /// <param name="eventId">The provider event identifier.</param>
    /// <returns>The accepted duplicate result.</returns>
    public static VerifyProviderWebhookResult CreateAcceptedDuplicate(string eventId) => new(true, true, false, eventId);

    /// <summary>
    /// Creates an ignored webhook handling result.
    /// </summary>
    /// <param name="eventId">The provider event identifier.</param>
    /// <returns>The ignored result.</returns>
    public static VerifyProviderWebhookResult CreateIgnored(string eventId) => new(true, false, true, eventId);
}
