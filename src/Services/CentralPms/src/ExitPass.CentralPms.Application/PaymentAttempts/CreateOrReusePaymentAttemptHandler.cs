using System.Diagnostics;
using ExitPass.CentralPms.Application.Abstractions.Persistence;
using ExitPass.CentralPms.Application.Eventing;
using ExitPass.CentralPms.Application.FiscalReporting;
using ExitPass.CentralPms.Application.Observability;
using ExitPass.CentralPms.Application.PaymentAttempts.Commands;
using ExitPass.CentralPms.Application.PaymentAttempts.Results;
using ExitPass.CentralPms.Domain.Common;
using ExitPass.CentralPms.Domain.PaymentAttempts;
using ExitPass.CentralPms.Domain.PaymentAttempts.Exceptions;
using ExitPass.CentralPms.Domain.PaymentAttempts.Policies;
using ExitPass.CentralPms.Domain.Sessions.Exceptions;
using ExitPass.CentralPms.Domain.Tariffs;
using ExitPass.CentralPms.Domain.Tariffs.Exceptions;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Trace;

namespace ExitPass.CentralPms.Application.PaymentAttempts;

/// <summary>
/// Handles the Central PMS create-or-reuse payment attempt use case.
/// </summary>
/// <remarks>
/// ExitPass v1.2 BRD references:
/// - Section 9.9 Payment Initiation
/// - Section 9.21 Audit and Traceability
/// - Section 10.7.4 One Active Payment Attempt Per Session
///
/// ExitPass v1.2 SDD references:
/// - Section 6.3 Initiate Payment Attempt
/// - Section 8.3 PaymentAttempt State Machine
/// - Section 14.3 Distributed Tracing
/// - Section 14.4 Structured Logging
///
/// ExitPass v1.2 invariants enforced:
/// - Only Central PMS may create or reuse a PaymentAttempt.
/// - ParkingSession and TariffSnapshot existence must be confirmed before invoking the create-or-reuse path.
/// - Idempotent replay must reuse the authoritative DB-backed PaymentAttempt.
/// - Competing active payment attempts must be rejected deterministically by the authoritative DB-backed routine.
/// </remarks>
public sealed class CreateOrReusePaymentAttemptHandler : ICreateOrReusePaymentAttemptUseCase
{
    /// <summary>
    /// Activity source for create-or-reuse payment attempt spans.
    /// </summary>
    private static readonly ActivitySource ActivitySource =
        new("ExitPass.CentralPms.Application.PaymentAttempts");

    private readonly IParkingSessionReadRepository _parkingSessionReadRepository;
    private readonly ITariffSnapshotReadRepository _tariffSnapshotReadRepository;
    private readonly IPaymentAttemptReplayReadRepository _paymentAttemptReplayReadRepository;
    private readonly IPaymentAttemptDbRoutineGateway _paymentAttemptDbRoutineGateway;
    private readonly IPaymentAttemptCreationPolicy _paymentAttemptCreationPolicy;
    private readonly IProviderHandoffFactory _providerHandoffFactory;
    private readonly IIntegrationEventPublisher _eventPublisher;
    private readonly ISystemClock _systemClock;
    private readonly CentralPmsMetrics _metrics;
    private readonly ILogger<CreateOrReusePaymentAttemptHandler> _logger;
    private readonly IFiscalBusinessDateAdmissionGate? _fiscalAdmissionGate;

    /// <summary>
    /// Initializes a new instance of the <see cref="CreateOrReusePaymentAttemptHandler"/> class.
    /// </summary>
    /// <param name="parkingSessionReadRepository">Repository used to retrieve parking sessions.</param>
    /// <param name="tariffSnapshotReadRepository">Repository used to retrieve tariff snapshots.</param>
    /// <param name="paymentAttemptReplayReadRepository">Repository used to validate existing idempotent payment attempts before eligibility rejection.</param>
    /// <param name="paymentAttemptDbRoutineGateway">Gateway used to invoke the authoritative DB-backed create-or-reuse routine.</param>
    /// <param name="paymentAttemptCreationPolicy">Policy used to validate the create-or-reuse request.</param>
    /// <param name="providerHandoffFactory">Factory used to create provider handoff payloads.</param>
    /// <param name="eventPublisher">Integration event publisher for successful Central PMS state changes.</param>
    /// <param name="systemClock">System clock used for canonical timestamps.</param>
    /// <param name="metrics">Shared Central PMS business metrics publisher.</param>
    /// <param name="logger">Application logger.</param>
    public CreateOrReusePaymentAttemptHandler(
        IParkingSessionReadRepository parkingSessionReadRepository,
        ITariffSnapshotReadRepository tariffSnapshotReadRepository,
        IPaymentAttemptReplayReadRepository paymentAttemptReplayReadRepository,
        IPaymentAttemptDbRoutineGateway paymentAttemptDbRoutineGateway,
        IPaymentAttemptCreationPolicy paymentAttemptCreationPolicy,
        IProviderHandoffFactory providerHandoffFactory,
        IIntegrationEventPublisher eventPublisher,
        ISystemClock systemClock,
        CentralPmsMetrics metrics,
        ILogger<CreateOrReusePaymentAttemptHandler> logger,
        IFiscalBusinessDateAdmissionGate? fiscalAdmissionGate = null)
    {
        _parkingSessionReadRepository = parkingSessionReadRepository;
        _tariffSnapshotReadRepository = tariffSnapshotReadRepository;
        _paymentAttemptReplayReadRepository = paymentAttemptReplayReadRepository;
        _paymentAttemptDbRoutineGateway = paymentAttemptDbRoutineGateway;
        _paymentAttemptCreationPolicy = paymentAttemptCreationPolicy;
        _providerHandoffFactory = providerHandoffFactory;
        _eventPublisher = eventPublisher;
        _systemClock = systemClock;
        _metrics = metrics;
        _logger = logger;
        _fiscalAdmissionGate = fiscalAdmissionGate;
    }

    /// <summary>
    /// Creates a new payment attempt or reuses an idempotent prior attempt through the authoritative DB-backed path.
    /// </summary>
    /// <param name="command">Create-or-reuse payment attempt command.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A created or reused payment attempt result.</returns>
    public async Task<CreateOrReusePaymentAttemptResult> ExecuteAsync(
        CreateOrReusePaymentAttemptCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        using var activity = ActivitySource.StartActivity("CreateOrReusePaymentAttempt", ActivityKind.Internal);

        activity?.SetTag("operation", "create_or_reuse_payment_attempt");
        activity?.SetTag("parking_session_id", command.ParkingSessionId);
        activity?.SetTag("tariff_snapshot_id", command.TariffSnapshotId);
        activity?.SetTag("payment_provider_code", command.PaymentProviderCode);
        activity?.SetTag("idempotency_key", command.IdempotencyKey);
        activity?.SetTag("requested_by", command.RequestedBy);
        activity?.SetTag("correlation_id", command.CorrelationId);

        using var scope = _logger.BeginScope(new Dictionary<string, object?>
        {
            ["parking_session_id"] = command.ParkingSessionId,
            ["tariff_snapshot_id"] = command.TariffSnapshotId,
            ["payment_provider_code"] = command.PaymentProviderCode,
            ["idempotency_key"] = command.IdempotencyKey,
            ["requested_by"] = command.RequestedBy,
            ["correlation_id"] = command.CorrelationId
        });

        _logger.LogInformation("CreateOrReusePaymentAttempt started.");

        try
        {
            var parkingSession = await _parkingSessionReadRepository.GetByIdAsync(
                command.ParkingSessionId,
                cancellationToken);

            if (parkingSession is null)
            {
                activity?.SetStatus(ActivityStatusCode.Error, "Parking session not found");
                activity?.SetTag("rejection_reason", "PARKING_SESSION_NOT_FOUND");

                _logger.LogWarning(
                    "Payment attempt creation rejected because parking session was not found.");

                throw new ParkingSessionNotFoundException(command.ParkingSessionId);
            }

            if (!parkingSession.IsEligibleForPaymentAttempt())
            {
                activity?.SetStatus(ActivityStatusCode.Error, "Parking session not eligible");
                activity?.SetTag("rejection_reason", "PARKING_SESSION_NOT_ELIGIBLE");

                _logger.LogWarning(
                    "Payment attempt creation rejected because parking session is not eligible for payment attempt creation.");

                throw new InvalidOperationException(
                    $"Parking session '{command.ParkingSessionId}' is not eligible for payment attempt creation.");
            }

            await using var fiscalAdmission = _fiscalAdmissionGate is null
                ? null
                : await _fiscalAdmissionGate.AcquireOpenAsync(
                    Guid.Parse(parkingSession.SiteId),
                    command.CorrelationId,
                    command.RequestedBy,
                    cancellationToken).ConfigureAwait(false);

            var tariffSnapshot = await _tariffSnapshotReadRepository.GetByIdAsync(
                command.TariffSnapshotId,
                cancellationToken);

            if (tariffSnapshot is null)
            {
                activity?.SetStatus(ActivityStatusCode.Error, "Tariff snapshot not found");
                activity?.SetTag("rejection_reason", "TARIFF_SNAPSHOT_NOT_FOUND");

                _logger.LogWarning(
                    "Payment attempt creation rejected because tariff snapshot was not found.");

                throw new TariffSnapshotNotFoundException(command.TariffSnapshotId);
            }

            if (tariffSnapshot.ParkingSessionId != command.ParkingSessionId)
            {
                activity?.SetStatus(ActivityStatusCode.Error, "Tariff snapshot session mismatch");
                activity?.SetTag("rejection_reason", "TARIFF_SNAPSHOT_SESSION_MISMATCH");

                _logger.LogWarning(
                    "Payment attempt creation rejected because tariff snapshot belongs to a different parking session.");

                throw new TariffSnapshotNotEligibleException(
                    command.TariffSnapshotId,
                    tariffSnapshot.SnapshotStatus,
                    tariffSnapshot.ExpiresAt,
                    tariffSnapshot.ConsumedByPaymentAttemptId);
            }

            var provider = PaymentProvider.FromCode(command.PaymentProviderCode);

            _paymentAttemptCreationPolicy.ValidateRequest(new CreateOrReusePaymentAttemptPolicyInput
            {
                ParkingSessionId = command.ParkingSessionId,
                TariffSnapshotId = command.TariffSnapshotId,
                PaymentProvider = provider,
                IdempotencyKey = command.IdempotencyKey
            });

            var replayRecord = await _paymentAttemptReplayReadRepository.GetByIdempotencyKeyAsync(
                command.IdempotencyKey,
                cancellationToken);

            if (replayRecord is not null)
            {
                if (!IsSemanticReplayMatch(replayRecord, command, provider, tariffSnapshot))
                {
                    activity?.SetStatus(ActivityStatusCode.Error, "Idempotency semantic conflict");
                    activity?.SetTag("rejection_reason", "IDEMPOTENCY_CONFLICT");
                    activity?.SetTag("existing_payment_attempt_id", replayRecord.PaymentAttemptId);

                    _logger.LogWarning(
                        "Payment attempt idempotent replay rejected because the request does not match the existing attempt. payment_attempt_id={PaymentAttemptId}",
                        replayRecord.PaymentAttemptId);

                    throw new IdempotencyConflictException(command.IdempotencyKey);
                }

                activity?.SetTag("idempotent_replay_prevalidated", true);
                activity?.SetTag("existing_payment_attempt_id", replayRecord.PaymentAttemptId);

                _logger.LogInformation(
                    "Payment attempt idempotent replay matched existing attempt before tariff effective-basis eligibility checks. payment_attempt_id={PaymentAttemptId}",
                    replayRecord.PaymentAttemptId);

                return await InvokeCreateOrReuseRoutineAsync(command, provider, activity, cancellationToken);
            }

            if (RequiresRefreshForExpiredPayableBasis(tariffSnapshot))
            {
                activity?.SetStatus(ActivityStatusCode.Error, "Payable basis refresh required");
                activity?.SetTag("rejection_reason", "PAYABLE_BASIS_EXPIRED");

                _logger.LogWarning(
                    "Payment attempt creation rejected because submitted tariff snapshot has expired and must be refreshed.");

                throw new PayableBasisRefreshRequiredException(
                    command.TariffSnapshotId,
                    command.ParkingSessionId,
                    $"Tariff snapshot '{command.TariffSnapshotId}' has expired. Refresh the payable basis before retrying payment.");
            }

            if (tariffSnapshot.SnapshotStatus == TariffSnapshotStatus.Consumed &&
                await _tariffSnapshotReadRepository.WasConsumedOnlyByFailedPaymentAttemptAsync(
                    command.TariffSnapshotId,
                    cancellationToken))
            {
                activity?.SetStatus(ActivityStatusCode.Error, "Payable basis refresh required");
                activity?.SetTag("rejection_reason", "PAYABLE_BASIS_REFRESH_REQUIRED");

                _logger.LogWarning(
                    "Payment attempt creation rejected because submitted tariff snapshot was consumed by a failed payment attempt and must be refreshed.");

                throw new PayableBasisRefreshRequiredException(
                    command.TariffSnapshotId,
                    command.ParkingSessionId,
                    $"Tariff snapshot '{command.TariffSnapshotId}' was consumed by a failed payment attempt. Refresh the payable basis before retrying payment.");
            }

            var effectiveAppliedTariffSnapshot = await _tariffSnapshotReadRepository.GetEffectiveAppliedTariffSnapshotAsync(
                command.ParkingSessionId,
                cancellationToken);

            if (effectiveAppliedTariffSnapshot is { IsValid: false })
            {
                activity?.SetStatus(ActivityStatusCode.Error, "Effective payable basis invalid");
                activity?.SetTag("rejection_reason", effectiveAppliedTariffSnapshot.InvalidReasonCode ?? "EFFECTIVE_PAYABLE_BASIS_INVALID");
                activity?.SetTag("statutory_discount_application_id", effectiveAppliedTariffSnapshot.StatutoryDiscountApplicationId);

                _logger.LogWarning(
                    "Payment attempt creation rejected because the effective applied payable basis is invalid. reason_code={ReasonCode}",
                    effectiveAppliedTariffSnapshot.InvalidReasonCode);

                throw new EffectivePayableBasisInvalidException(
                    command.ParkingSessionId,
                    effectiveAppliedTariffSnapshot.StatutoryDiscountApplicationId,
                    effectiveAppliedTariffSnapshot.InvalidReasonCode);
            }

            if (effectiveAppliedTariffSnapshot is { AppliedTariffSnapshotId: { } appliedTariffSnapshotId } &&
                appliedTariffSnapshotId != command.TariffSnapshotId)
            {
                activity?.SetStatus(ActivityStatusCode.Error, "Stale tariff snapshot");
                activity?.SetTag("rejection_reason", "STALE_TARIFF_SNAPSHOT");
                activity?.SetTag("effective_tariff_snapshot_id", appliedTariffSnapshotId);
                activity?.SetTag("statutory_discount_application_id", effectiveAppliedTariffSnapshot.StatutoryDiscountApplicationId);

                _logger.LogWarning(
                    "Payment attempt creation rejected because submitted tariff snapshot is stale. effective_tariff_snapshot_id={EffectiveTariffSnapshotId}",
                    appliedTariffSnapshotId);

                throw new StaleTariffSnapshotException(
                    command.TariffSnapshotId,
                    appliedTariffSnapshotId,
                    command.ParkingSessionId,
                    effectiveAppliedTariffSnapshot.StatutoryDiscountApplicationId);
            }

            return await InvokeCreateOrReuseRoutineAsync(command, provider, activity, cancellationToken);
        }
        catch (Exception ex) when (IsExpectedBusinessRejection(ex))
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
            activity?.AddException(ex);
            activity?.SetTag("rejection_exception_type", ex.GetType().Name);
            activity?.SetTag("outcome", ResolveRejectionOutcome(ex));

            _metrics.ExceptionObserved(ex.GetType().Name, "CREATE_OR_REUSE_PAYMENT_ATTEMPT");

            _logger.LogWarning(
                ex,
                "CreateOrReusePaymentAttempt was rejected by fail-closed business rules.");

            throw;
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.AddException(ex);
            activity?.SetTag("outcome", "failed");

            _metrics.ExceptionObserved(ex.GetType().Name, "CREATE_OR_REUSE_PAYMENT_ATTEMPT");

            _logger.LogError(
                ex,
                "Unexpected failure while creating or reusing payment attempt.");

            throw;
        }
    }

    private async Task<CreateOrReusePaymentAttemptResult> InvokeCreateOrReuseRoutineAsync(
        CreateOrReusePaymentAttemptCommand command,
        PaymentProvider provider,
        Activity? activity,
        CancellationToken cancellationToken)
    {
        var dbRequest = new CreateOrReusePaymentAttemptDbRequest
        {
            ParkingSessionId = command.ParkingSessionId,
            TariffSnapshotId = command.TariffSnapshotId,
            PaymentProviderCode = provider.Code,
            PaymentMethodCode = command.PaymentMethodCode,
            IdempotencyKey = command.IdempotencyKey,
            RequestedBy = command.RequestedBy,
            CorrelationId = command.CorrelationId,
            RequestedAt = _systemClock.UtcNow
        };

        _logger.LogInformation("Invoking authoritative DB-backed create-or-reuse payment attempt routine.");

        var dbStart = _systemClock.UtcNow;

        var dbResult = await _paymentAttemptDbRoutineGateway.CreateOrReusePaymentAttemptAsync(
            dbRequest,
            cancellationToken);

        var dbDuration = _systemClock.UtcNow - dbStart;

        activity?.SetTag("db_outcome_code", dbResult.OutcomeCode);
        activity?.SetTag("outcome", ResolveOperationalOutcome(dbResult.OutcomeCode, dbResult.WasReused));
        activity?.SetTag("payment_attempt_id", dbResult.PaymentAttemptId);
        activity?.SetTag("attempt_status", dbResult.AttemptStatus);
        activity?.SetTag("was_reused", dbResult.WasReused);
        activity?.SetTag("db.duration_ms", dbDuration.TotalMilliseconds);

        _logger.LogInformation(
            "Authoritative DB routine completed with outcome code {OutcomeCode}.",
            dbResult.OutcomeCode);

        ThrowForRejectedOutcome(dbResult, command.TariffSnapshotId);

        var result = new CreateOrReusePaymentAttemptResult
        {
            PaymentAttemptId = dbResult.PaymentAttemptId,
            ParkingSessionId = dbResult.ParkingSessionId,
            TariffSnapshotId = dbResult.TariffSnapshotId,
            AttemptStatus = dbResult.AttemptStatus,
            PaymentProviderCode = dbResult.PaymentProviderCode,
            WasReused = dbResult.WasReused,
            ProviderHandoff = _providerHandoffFactory.CreatePlaceholder(provider, dbResult.PaymentAttemptId)
        };

        activity?.SetStatus(ActivityStatusCode.Ok);
        activity?.SetTag("payment_attempt_id", result.PaymentAttemptId);
        activity?.SetTag("attempt_status", result.AttemptStatus);
        activity?.SetTag("provider_handoff_channel", result.ProviderHandoff.Type);

        _metrics.PaymentAttemptCreated(result.PaymentProviderCode);

        if (result.WasReused)
        {
            _logger.LogInformation(
                "Payment attempt was reused successfully. payment_attempt_id={PaymentAttemptId} attempt_status={AttemptStatus}",
                result.PaymentAttemptId,
                result.AttemptStatus);
        }
        else
        {
            _logger.LogInformation(
                "Payment attempt was created successfully. payment_attempt_id={PaymentAttemptId} attempt_status={AttemptStatus}",
                result.PaymentAttemptId,
                result.AttemptStatus);
        }

        await _eventPublisher.PublishAsync(
            CreatePaymentAttemptEventEnvelope(result, dbResult, command.CorrelationId),
            cancellationToken);

        return result;
    }

    private static bool IsSemanticReplayMatch(
        PaymentAttemptReplayRecord replayRecord,
        CreateOrReusePaymentAttemptCommand command,
        PaymentProvider provider,
        TariffSnapshot tariffSnapshot)
    {
        return replayRecord.ParkingSessionId == command.ParkingSessionId
            && replayRecord.TariffSnapshotId == command.TariffSnapshotId
            && string.Equals(replayRecord.IdempotencyKey, command.IdempotencyKey, StringComparison.Ordinal)
            && PaymentProviderMatches(replayRecord, provider)
            && replayRecord.Amount == tariffSnapshot.NetPayable
            && string.Equals(
                replayRecord.CurrencyCode.Trim(),
                tariffSnapshot.CurrencyCode.Trim(),
                StringComparison.OrdinalIgnoreCase);
    }

    private static bool PaymentProviderMatches(
        PaymentAttemptReplayRecord replayRecord,
        PaymentProvider provider)
    {
        if (string.Equals(replayRecord.RailCode, provider.Code, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(replayRecord.ProviderCode, provider.Code, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (provider.Equals(PaymentProvider.AubQrPh) &&
            string.Equals(replayRecord.ProviderCode, "AUB", StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(replayRecord.RailCode, "AUB_QRPH", StringComparison.OrdinalIgnoreCase) ||
             StartsWithIgnoreCase(replayRecord.RailCode, "AUB_QRPH_")))
        {
            return true;
        }

        /*
         * The current payment_attempts schema stores payment_rail_id, not the caller's WebPay method code.
         * Some seeded rails resolve GCASH/MAYA/CARD through generic provider rows such as PAYMONGO.
         * Treat those generic PayMongo rows as non-discriminating only for the established non-AUB aliases;
         * if a future schema stores the submitted method directly, the explicit comparison above will enforce it.
         */
        return IsSupportedPayMongoAlias(provider) && IsPayMongoBackedRail(replayRecord);
    }

    private static bool IsSupportedPayMongoAlias(PaymentProvider provider)
    {
        return provider.Equals(PaymentProvider.GCash)
            || provider.Equals(PaymentProvider.Maya)
            || provider.Equals(PaymentProvider.Card)
            || provider.Equals(PaymentProvider.Bank)
            || provider.Equals(PaymentProvider.PayMongoCheckoutSession);
    }

    private static bool IsPayMongoBackedRail(PaymentAttemptReplayRecord replayRecord)
    {
        return string.Equals(replayRecord.ProviderCode, "PAYMONGO", StringComparison.OrdinalIgnoreCase)
            || string.Equals(replayRecord.ProviderCode, "MOCK", StringComparison.OrdinalIgnoreCase)
            || string.Equals(replayRecord.ProviderCode, "MOCK_PAYMENT_PROVIDER", StringComparison.OrdinalIgnoreCase)
            || StartsWithIgnoreCase(replayRecord.RailCode, "PAYMONGO_")
            || StartsWithIgnoreCase(replayRecord.RailCode, "WEBPAY_")
            || StartsWithIgnoreCase(replayRecord.RailCode, "MOCK_")
            || string.Equals(replayRecord.RailCode, "QRPH_TEST", StringComparison.OrdinalIgnoreCase)
            || string.Equals(replayRecord.RailCode, "HOSTED_CHECKOUT_TEST", StringComparison.OrdinalIgnoreCase);
    }

    private static bool StartsWithIgnoreCase(string? value, string prefix)
    {
        return value is not null && value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private bool RequiresRefreshForExpiredPayableBasis(TariffSnapshot tariffSnapshot)
    {
        return tariffSnapshot.ConsumedByPaymentAttemptId is null &&
            (tariffSnapshot.SnapshotStatus == TariffSnapshotStatus.Expired ||
             (tariffSnapshot.SnapshotStatus == TariffSnapshotStatus.Active &&
              tariffSnapshot.IsExpired(_systemClock)));
    }

    /// <summary>
    /// Converts DB outcome codes into deterministic domain exceptions.
    /// BRD 9.9 Payment Initiation and BRD 10.7.4 One Active Payment Attempt Per Session require idempotent
    /// replays to reuse the authoritative active attempt; SDD 6.3 Initiate Payment Attempt and SDD 8.3
    /// PaymentAttempt State Machine keep the database routine as the source of truth for that invariant.
    /// </summary>
    /// <param name="dbResult">DB routine result.</param>
    /// <param name="tariffSnapshotId">Tariff snapshot ID associated with the request.</param>
    private void ThrowForRejectedOutcome(CreateOrReusePaymentAttemptDbResult dbResult, Guid tariffSnapshotId)
    {
        switch (dbResult.OutcomeCode)
        {
            case "CREATED":
            case "REUSED":
            case "REUSED_BY_IDEMPOTENCY_KEY":
                return;

            case "ACTIVE_ATTEMPT_EXISTS":
            case "REJECTED_ACTIVE_ATTEMPT_EXISTS":
                throw new ActivePaymentAttemptAlreadyExistsException(
                    dbResult.ParkingSessionId,
                    dbResult.PaymentAttemptId);

            case "REJECTED_IDEMPOTENCY_CONFLICT":
                throw new IdempotencyConflictException(dbResult.IdempotencyKey ?? string.Empty);

            case "REJECTED_SNAPSHOT_NOT_FOUND":
                throw new TariffSnapshotNotFoundException(tariffSnapshotId);

            case "REJECTED_SNAPSHOT_INVALID":
            case "REJECTED_SNAPSHOT_EXPIRED":
            case "REJECTED_SNAPSHOT_ALREADY_BOUND":
            case "REJECTED_SNAPSHOT_SESSION_MISMATCH":
            case "TARIFF_SNAPSHOT_NOT_ELIGIBLE":
                throw new TariffSnapshotNotEligibleException(
                    tariffSnapshotId,
                    TariffSnapshotStatus.Invalidated,
                    _systemClock.UtcNow,
                    null);

            default:
                throw new InvalidOperationException(
                    $"Unsupported create-or-reuse payment attempt outcome '{dbResult.OutcomeCode}'.");
        }
    }

    /// <summary>
    /// Creates the integration event envelope for a successful create-or-reuse payment attempt outcome.
    /// </summary>
    /// <param name="result">Application result returned to the caller.</param>
    /// <param name="dbResult">Authoritative database routine result.</param>
    /// <param name="correlationId">End-to-end correlation identifier.</param>
    /// <returns>The integration event envelope to publish.</returns>
    private IntegrationEventEnvelope CreatePaymentAttemptEventEnvelope(
        CreateOrReusePaymentAttemptResult result,
        CreateOrReusePaymentAttemptDbResult dbResult,
        Guid correlationId)
    {
        var eventType = result.WasReused
            ? IntegrationEventTypes.PaymentAttemptReused
            : IntegrationEventTypes.PaymentAttemptCreated;

        object payload = result.WasReused
            ? new PaymentAttemptReusedPayload
            {
                PaymentAttemptId = result.PaymentAttemptId,
                ParkingSessionId = result.ParkingSessionId,
                TariffSnapshotId = result.TariffSnapshotId,
                Status = result.AttemptStatus,
                ReuseReason = dbResult.OutcomeCode
            }
            : new PaymentAttemptCreatedPayload
            {
                PaymentAttemptId = result.PaymentAttemptId,
                ParkingSessionId = result.ParkingSessionId,
                TariffSnapshotId = result.TariffSnapshotId,
                NetPayableMinorUnits = ToMinorUnits(dbResult.NetAmountDueSnapshot),
                Currency = dbResult.CurrencyCode,
                ProviderCode = result.PaymentProviderCode,
                Status = result.AttemptStatus
            };

        return new IntegrationEventEnvelope
        {
            EventType = eventType,
            OccurredAtUtc = _systemClock.UtcNow,
            CorrelationId = correlationId,
            AggregateId = result.PaymentAttemptId.ToString(),
            AggregateType = nameof(PaymentAttempt),
            Payload = payload
        };
    }

    /// <summary>
    /// Converts a decimal major-unit amount to minor currency units.
    /// </summary>
    /// <param name="amount">Major-unit amount.</param>
    /// <returns>Minor-unit amount rounded away from zero.</returns>
    private static long ToMinorUnits(decimal amount)
    {
        return decimal.ToInt64(decimal.Round(amount * 100m, 0, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// Determines whether an exception is an expected fail-closed business rejection.
    /// </summary>
    /// <param name="ex">Exception to evaluate.</param>
    /// <returns><c>true</c> if the exception is an expected business rejection; otherwise, <c>false</c>.</returns>
    private static bool IsExpectedBusinessRejection(Exception ex)
    {
        return ex is ParkingSessionNotFoundException
            or TariffSnapshotNotFoundException
            or TariffSnapshotNotEligibleException
            or StaleTariffSnapshotException
            or PayableBasisRefreshRequiredException
            or EffectivePayableBasisInvalidException
            or ActivePaymentAttemptAlreadyExistsException
            or IdempotencyConflictException
            or InvalidOperationException;
    }

    /// <summary>
    /// Resolves the v1.2 operational outcome label used for payment-attempt creation trace evidence.
    /// </summary>
    /// <param name="outcomeCode">Authoritative database routine outcome code.</param>
    /// <param name="wasReused">Whether the authoritative routine reused an existing attempt.</param>
    /// <returns>The bounded operational outcome label.</returns>
    private static string ResolveOperationalOutcome(string outcomeCode, bool wasReused)
    {
        if (wasReused || outcomeCode.StartsWith("REUSED", StringComparison.OrdinalIgnoreCase))
        {
            return "reused";
        }

        if (string.Equals(outcomeCode, "CREATED", StringComparison.OrdinalIgnoreCase))
        {
            return "created";
        }

        if (outcomeCode.Contains("CONFLICT", StringComparison.OrdinalIgnoreCase) ||
            outcomeCode.Contains("ACTIVE_ATTEMPT_EXISTS", StringComparison.OrdinalIgnoreCase))
        {
            return "conflict";
        }

        return outcomeCode.StartsWith("REJECTED", StringComparison.OrdinalIgnoreCase)
            ? "rejected"
            : "unknown";
    }

    /// <summary>
    /// Resolves the v1.2 operational outcome label for deterministic payment-attempt rejections.
    /// </summary>
    /// <param name="exception">The deterministic rejection exception.</param>
    /// <returns>The bounded operational outcome label.</returns>
    private static string ResolveRejectionOutcome(Exception exception)
    {
        return exception is ActivePaymentAttemptAlreadyExistsException or IdempotencyConflictException
            ? "conflict"
            : "rejected";
    }
}
