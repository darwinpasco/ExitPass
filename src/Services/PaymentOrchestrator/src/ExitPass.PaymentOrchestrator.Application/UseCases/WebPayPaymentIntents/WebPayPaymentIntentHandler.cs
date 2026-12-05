using ExitPass.PaymentOrchestrator.Application.Abstractions.Integrations;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Persistence;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Providers;
using ExitPass.PaymentOrchestrator.Contracts.Internal;
using ExitPass.PaymentOrchestrator.Contracts.Payments;
using ExitPass.PaymentOrchestrator.Contracts.Providers;
using ExitPass.PaymentOrchestrator.Contracts.Routing;
using ExitPass.PaymentOrchestrator.Contracts.WebPay;
using ExitPass.PaymentOrchestrator.Application.Observability;
using ExitPass.PaymentOrchestrator.Application.UseCases.InitiateProviderPayment;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Text.Json;

namespace ExitPass.PaymentOrchestrator.Application.UseCases.WebPayPaymentIntents;

/// <summary>
/// Orchestrates the WebPay payment intent flow without taking over Central PMS payment finality.
/// </summary>
public sealed class WebPayPaymentIntentHandler
{
    private static readonly TimeSpan InitiationOwnershipFreshnessWindow = TimeSpan.FromMinutes(5);

    private const string RequestedBy = "webpay-api";
    private const string CentralRequestedStatus = "REQUESTED";
    private const string CentralFailedStatus = "FAILED";
    private const string PendingProviderStatus = "PENDING_PROVIDER";
    private const string ActivePaymentAttemptExists = "ACTIVE_PAYMENT_ATTEMPT_EXISTS";
    private const string ApprovedDecisionResult = "APPROVED";
    private const string AppliedApplicationStatus = "APPLIED";
    private const int CommercialTermsEvidenceSchemaVersion = 1;

    private readonly ICentralPmsWebPayClient _centralPmsClient;
    private readonly IPaymentProviderRoutingPolicyResolver _routingPolicyResolver;
    private readonly IProviderProductResolver _providerProductResolver;
    private readonly IProviderPaymentHandoffInitiator _handoffInitiator;
    private readonly IProviderSessionRepository _providerSessionRepository;
    private readonly IProviderPreDispatchAvailabilityResolver? _preDispatchAvailabilityResolver;
    private readonly WebPayReturnUrlOptions _returnUrlOptions;
    private readonly WebPayProviderBindingOptions _providerBindingOptions;
    private readonly ILogger<WebPayPaymentIntentHandler> _logger;
    private readonly PaymentOrchestratorMetrics _metrics;

    /// <summary>
    /// Initializes a new instance of the <see cref="WebPayPaymentIntentHandler"/> class.
    /// </summary>
    /// <param name="centralPmsClient">Central PMS API client.</param>
    /// <param name="routingPolicyResolver">Database-backed provider routing resolver.</param>
    /// <param name="providerProductResolver">Provider product resolver.</param>
    /// <param name="handoffInitiator">Provider handoff initiator.</param>
    /// <param name="providerSessionRepository">Provider session persistence reader.</param>
    /// <param name="returnUrlOptions">WebPay hosted checkout return URL options.</param>
    /// <param name="logger">Structured logger.</param>
    public WebPayPaymentIntentHandler(
        ICentralPmsWebPayClient centralPmsClient,
        IPaymentProviderRoutingPolicyResolver routingPolicyResolver,
        IProviderProductResolver providerProductResolver,
        IProviderPaymentHandoffInitiator handoffInitiator,
        IProviderSessionRepository providerSessionRepository,
        IOptions<WebPayReturnUrlOptions> returnUrlOptions,
        ILogger<WebPayPaymentIntentHandler> logger,
        PaymentOrchestratorMetrics? metrics = null,
        IOptions<WebPayProviderBindingOptions>? providerBindingOptions = null,
        IProviderPreDispatchAvailabilityResolver? preDispatchAvailabilityResolver = null)
    {
        _centralPmsClient = centralPmsClient ?? throw new ArgumentNullException(nameof(centralPmsClient));
        _routingPolicyResolver = routingPolicyResolver ?? throw new ArgumentNullException(nameof(routingPolicyResolver));
        _providerProductResolver = providerProductResolver ?? throw new ArgumentNullException(nameof(providerProductResolver));
        _handoffInitiator = handoffInitiator ?? throw new ArgumentNullException(nameof(handoffInitiator));
        _providerSessionRepository = providerSessionRepository ?? throw new ArgumentNullException(nameof(providerSessionRepository));
        _preDispatchAvailabilityResolver = preDispatchAvailabilityResolver;
        _returnUrlOptions = returnUrlOptions?.Value ?? throw new ArgumentNullException(nameof(returnUrlOptions));
        _providerBindingOptions = providerBindingOptions?.Value ?? new WebPayProviderBindingOptions();
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _metrics = metrics ?? new PaymentOrchestratorMetrics();
    }

    /// <summary>
    /// Handles a WebPay payment intent request by composing Central PMS resolution, provider routing,
    /// Central PMS attempt creation, and provider handoff creation.
    /// </summary>
    /// <param name="request">WebPay request payload.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Successful provider-neutral handoff response or deterministic error.</returns>
    public async Task<WebPayPaymentIntentResult> HandleAsync(
        WebPayPaymentIntentRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var correlationId = request.CorrelationId.GetValueOrDefault(Guid.NewGuid());
        var validationError = Validate(request, correlationId);
        if (validationError is not null)
        {
            return WebPayPaymentIntentResult.Failure(validationError);
        }

        var paymentMethod = Normalize(request.PaymentMethod!);

        _logger.LogInformation(
            "Resolving WebPay parking for payment method {PaymentMethod}, correlation {CorrelationId}.",
            paymentMethod,
            correlationId);

        var parking = await _centralPmsClient.ResolveVendorParkingAsync(
            request.SiteGroupId,
            request.SiteId,
            request.VendorSystemId!,
            request.PlateNumber,
            request.TicketReference,
            correlationId,
            cancellationToken);

        if (!parking.Succeeded || parking.Value is null)
        {
            return WebPayPaymentIntentResult.Failure(MapCentralPmsError(parking.Error, correlationId));
        }

        if (!HasAuthoritativePayableBasis(parking.Value))
        {
            return WebPayPaymentIntentResult.Failure(new WebPayPaymentIntentError(
                409,
                "PAYABLE_BASIS_UNAVAILABLE",
                "The parking session was found, but the live payable amount is temporarily unavailable. Retry parking lookup before paying.",
                true,
                correlationId));
        }

        if (!request.StatutoryDiscountDecisionCommandId.HasValue)
        {
            var payableBasisError = ValidatePayableBasis(request, parking.Value, correlationId);
            if (payableBasisError is not null)
            {
                return WebPayPaymentIntentResult.Failure(payableBasisError);
            }
        }

        var statutoryReadiness = await ValidateStatutoryPaymentReadinessAsync(
            request,
            parking.Value,
            correlationId,
            cancellationToken);
        if (statutoryReadiness.Error is not null)
        {
            return WebPayPaymentIntentResult.Failure(statutoryReadiness.Error);
        }

        var resolvedStatutoryBasisError = ValidateResolvedStatutoryBasisForAttempt(
            parking.Value,
            statutoryReadiness.Decision,
            correlationId);
        if (resolvedStatutoryBasisError is not null)
        {
            return WebPayPaymentIntentResult.Failure(resolvedStatutoryBasisError);
        }

        var payableBasis = ResolvePayableBasisForAttempt(
            request,
            parking.Value,
            statutoryReadiness.Decision);

        var route = await _routingPolicyResolver.ResolveAsync(
            new ResolvePaymentProviderRouteRequest(
                request.SiteId,
                request.SiteGroupId,
                paymentMethod,
                payableBasis.NetPayableMinorUnits!.Value,
                payableBasis.Currency!,
                paymentMethod == PaymentMethodCode.QrPh ? null : request.PreferredProviderCode,
                correlationId),
            cancellationToken);

        if (!route.IsRouted || string.IsNullOrWhiteSpace(route.SelectedProviderCode))
        {
            return WebPayPaymentIntentResult.Failure(new WebPayPaymentIntentError(
                422,
                route.ErrorCode ?? "PAYMENT_PROVIDER_ROUTE_NOT_AVAILABLE",
                "No enabled payment provider route is available for the requested payment method.",
                false,
                correlationId,
                PaymentMethod: paymentMethod,
                AmountMinorUnits: payableBasis.NetPayableMinorUnits,
                Currency: parking.Value.Currency,
                SiteName: WebPayDisplayNameSanitizer.ResolveSiteName(parking.Value.SiteName),
                TicketReference: BlankToNull(parking.Value.TicketReference),
                PlateNumber: BlankToNull(parking.Value.PlateNumber),
                SelectedProviderCode: route.SelectedProviderCode,
                FallbackProviderCode: route.FallbackProviderCode));
        }

        var durableRoute = await ApplyVerifiedTerminalFallbackAsync(
            route,
            payableBasis,
            paymentMethod,
            payableBasis.NetPayableMinorUnits!.Value,
            payableBasis.Currency!,
            correlationId,
            cancellationToken);
        if (durableRoute.Error is not null)
        {
            return WebPayPaymentIntentResult.Failure(durableRoute.Error);
        }

        route = durableRoute.Route
            ?? throw new InvalidOperationException("Durable provider routing returned no route and no error.");
        var durableFallbackRecovery = durableRoute.FallbackRecovery;
        if (durableRoute.ReusableProviderSession is { } reusableProviderSession)
        {
            return await BuildPersistedProviderSessionReplayAsync(
                reusableProviderSession,
                payableBasis,
                paymentMethod,
                route,
                correlationId,
                cancellationToken);
        }

        var availableRoute = ApplyConclusivePreDispatchFallback(
            route,
            parking.Value,
            paymentMethod,
            payableBasis.NetPayableMinorUnits!.Value,
            payableBasis.Currency!,
            correlationId);
        if (availableRoute.Error is not null)
        {
            return WebPayPaymentIntentResult.Failure(availableRoute.Error);
        }

        route = availableRoute.Route
            ?? throw new InvalidOperationException("Provider availability routing returned no route and no error.");
        var selectedProviderCode = route.SelectedProviderCode!;

        if (IsUnsupportedWebPayRoute(selectedProviderCode, paymentMethod))
        {
            return WebPayPaymentIntentResult.Failure(new WebPayPaymentIntentError(
                422,
                "WEBPAY_PROVIDER_ROUTE_NOT_SUPPORTED",
                $"WebPay provider '{selectedProviderCode}' is not supported for payment method '{paymentMethod}'.",
                false,
                correlationId,
                parking.Value.ParkingSessionId,
                PaymentMethod: paymentMethod,
                AmountMinorUnits: payableBasis.NetPayableMinorUnits,
                Currency: parking.Value.Currency,
                SiteName: WebPayDisplayNameSanitizer.ResolveSiteName(parking.Value.SiteName),
                TicketReference: BlankToNull(parking.Value.TicketReference),
                PlateNumber: BlankToNull(parking.Value.PlateNumber),
                SelectedProviderCode: selectedProviderCode,
                FallbackProviderCode: route.FallbackProviderCode));
        }

        var centralPmsPaymentProviderRail = ResolveCentralPmsPaymentProviderRail(
            selectedProviderCode,
            paymentMethod);
        if (centralPmsPaymentProviderRail is null)
        {
            return WebPayPaymentIntentResult.Failure(new WebPayPaymentIntentError(
                422,
                "PAYMENT_PROVIDER_MAPPING_NOT_SUPPORTED",
                $"No Central PMS payment provider rail mapping is configured for provider '{selectedProviderCode}' and payment method '{paymentMethod}'.",
                false,
                correlationId,
                parking.Value.ParkingSessionId,
                PaymentMethod: paymentMethod,
                AmountMinorUnits: payableBasis.NetPayableMinorUnits,
                Currency: parking.Value.Currency,
                SiteName: WebPayDisplayNameSanitizer.ResolveSiteName(parking.Value.SiteName),
                TicketReference: BlankToNull(parking.Value.TicketReference),
                PlateNumber: BlankToNull(parking.Value.PlateNumber),
                SelectedProviderCode: selectedProviderCode,
                FallbackProviderCode: route.FallbackProviderCode));
        }

        string providerProduct;
        try
        {
            providerProduct = _providerProductResolver.ResolveProviderProduct(
                selectedProviderCode,
                paymentMethod);
        }
        catch (InvalidOperationException exception)
        {
            _logger.LogError(
                exception,
                "Failed to resolve WebPay provider product. PaymentMethod {PaymentMethod}, SelectedProviderCode {SelectedProviderCode}, FallbackProviderCode {FallbackProviderCode}, CorrelationId {CorrelationId}",
                paymentMethod,
                selectedProviderCode,
                route.FallbackProviderCode,
                correlationId);

            return WebPayPaymentIntentResult.Failure(BuildProviderConfigurationError(
                exception,
                payableBasis,
                paymentMethod,
                selectedProviderCode,
                route.FallbackProviderCode,
                null,
                correlationId));
        }

        var idempotencyKey = durableFallbackRecovery is null
            ? BuildIdempotencyKey(payableBasis.ParkingSessionId!.Value, paymentMethod, correlationId)
            : BuildFallbackAttemptIdempotencyKey(
                durableFallbackRecovery.PrimaryProviderSession.PaymentAttemptId,
                selectedProviderCode,
                paymentMethod);
        var attemptResolution = durableFallbackRecovery is null
            ? await CreatePaymentAttemptWithOrphanRecoveryAsync(
                payableBasis,
                centralPmsPaymentProviderRail,
                paymentMethod,
                MapInvoiceCustomerInformation(request.InvoiceCustomerInformation),
                idempotencyKey,
                correlationId,
                cancellationToken)
            : await PrepareGovernedFallbackAttemptAsync(
                request,
                durableFallbackRecovery.PrimaryProviderSession,
                payableBasis,
                paymentMethod,
                selectedProviderCode,
                centralPmsPaymentProviderRail,
                MapInvoiceCustomerInformation(request.InvoiceCustomerInformation),
                correlationId,
                cancellationToken);

        if (attemptResolution.Error is not null)
        {
            if (IsActivePaymentAttemptConflictCode(attemptResolution.Error.ErrorCode))
            {
                _metrics.ActivePaymentAttemptConflict(paymentMethod, selectedProviderCode);
            }

            return WebPayPaymentIntentResult.Failure(attemptResolution.Error);
        }

        var attempt = attemptResolution.Attempt
            ?? throw new InvalidOperationException("Payment attempt recovery returned no attempt and no error.");
        var resolvedParking = attemptResolution.Parking ?? parking.Value;

        _logger.LogInformation(
            "WebPay provider handoff route selected. PaymentMethod {PaymentMethod}, SelectedProviderCode {SelectedProviderCode}, FallbackProviderCode {FallbackProviderCode}, CentralPmsPaymentProviderRail {CentralPmsPaymentProviderRail}, ProviderProduct {ProviderProduct}, CorrelationId {CorrelationId}",
            paymentMethod,
            selectedProviderCode,
            route.FallbackProviderCode,
            centralPmsPaymentProviderRail,
            providerProduct,
            correlationId);

        var replayResult = await TryBuildExistingProviderSessionResultAsync(
            attempt,
            resolvedParking,
            paymentMethod,
            route,
            providerProduct,
            correlationId,
            cancellationToken);
        if (replayResult is not null)
        {
            return replayResult;
        }

        var conflictingProviderSession = await _providerSessionRepository.FindLatestByParkingSessionIdAsync(
            resolvedParking.ParkingSessionId!.Value,
            cancellationToken);
        if (conflictingProviderSession is not null &&
            conflictingProviderSession.PaymentAttemptId != attempt.PaymentAttemptId &&
            !IsReplacementAuthorizedByDurableEvidence(conflictingProviderSession))
        {
            return WebPayPaymentIntentResult.Failure(BuildProviderReconciliationError(
                conflictingProviderSession,
                resolvedParking,
                paymentMethod,
                resolvedParking.NetPayableMinorUnits!.Value,
                resolvedParking.Currency!,
                correlationId));
        }

        var customerDisplayName = BuildCustomerDisplayName();
        var customerDescription = BuildCustomerDescription(resolvedParking);
        var metadata = BuildProviderMetadata(
            attempt.PaymentAttemptId,
            resolvedParking,
            paymentMethod,
            route,
            providerProduct,
            correlationId);
        InitiateProviderPaymentResponse handoff;
        try
        {
            var successUrl = BuildReturnUrl(
                _returnUrlOptions.PublicBaseUrl,
                _returnUrlOptions.PaymentSuccessPath,
                attempt.PaymentAttemptId,
                correlationId,
                "success");
            var cancelUrl = BuildReturnUrl(
                _returnUrlOptions.PublicBaseUrl,
                _returnUrlOptions.PaymentCancelPath,
                attempt.PaymentAttemptId,
                correlationId,
                "cancelled");

            LogReturnUrlDiagnostics(successUrl, cancelUrl, correlationId);

            handoff = await _handoffInitiator.InitiateAsync(
                new InitiateProviderPaymentRequest(
                    attempt.PaymentAttemptId,
                    selectedProviderCode,
                    providerProduct,
                    paymentMethod,
                    resolvedParking.NetPayableMinorUnits!.Value,
                    resolvedParking.Currency!,
                    customerDescription,
                    idempotencyKey,
                    successUrl,
                    "/webpay/payment/failed",
                    cancelUrl,
                    "/v1/provider/webhooks",
                    metadata,
                    customerDisplayName,
                    BuildOriginalCommercialTerms(resolvedParking)),
                cancellationToken);
        }
        catch (ProviderSessionInitiationPendingException exception)
        {
            if (exception.FailureClassification is
                ProviderPaymentInitiationFailureClassification.ConclusivePreDispatchUnavailable or
                ProviderPaymentInitiationFailureClassification.VerifiedCreateRejectedNoOrder)
            {
                return await TryRuntimePreDispatchFallbackAsync(
                    request,
                    route,
                    attempt,
                    resolvedParking,
                    paymentMethod,
                    correlationId,
                    exception.FailureClassification.Value,
                    cancellationToken);
            }

            _logger.LogWarning(
                exception,
                "Provider handoff cannot be initiated because durable initiation state already exists. PaymentMethod {PaymentMethod}, SelectedProviderCode {SelectedProviderCode}, PaymentAttemptId {PaymentAttemptId}, ProviderSessionStatus {ProviderSessionStatus}, CorrelationId {CorrelationId}",
                paymentMethod,
                selectedProviderCode,
                attempt.PaymentAttemptId,
                exception.Status,
                correlationId);

            return WebPayPaymentIntentResult.Failure(new WebPayPaymentIntentError(
                409,
                exception.ErrorCode,
                exception.Message,
                exception.Retryable,
                correlationId,
                resolvedParking.ParkingSessionId,
                exception.PaymentAttemptId,
                exception.Status,
                PaymentMethod: paymentMethod,
                AmountMinorUnits: resolvedParking.NetPayableMinorUnits,
                Currency: resolvedParking.Currency,
                SiteName: WebPayDisplayNameSanitizer.ResolveSiteName(resolvedParking.SiteName),
                TicketReference: BlankToNull(resolvedParking.TicketReference),
                PlateNumber: BlankToNull(resolvedParking.PlateNumber),
                SelectedProviderCode: selectedProviderCode,
                FallbackProviderCode: route.FallbackProviderCode));
        }
        catch (InvalidOperationException exception)
        {
            _metrics.ProviderCheckoutCreationFailed(selectedProviderCode, providerProduct, exception.GetType().Name);

            _logger.LogError(
                exception,
                "Failed to initiate WebPay provider handoff. PaymentMethod {PaymentMethod}, SelectedProviderCode {SelectedProviderCode}, FallbackProviderCode {FallbackProviderCode}, ProviderProduct {ProviderProduct}, PaymentAttemptId {PaymentAttemptId}, CorrelationId {CorrelationId}",
                paymentMethod,
                selectedProviderCode,
                route.FallbackProviderCode,
                providerProduct,
                attempt.PaymentAttemptId,
                correlationId);

            return WebPayPaymentIntentResult.Failure(BuildProviderConfigurationError(
                exception,
                resolvedParking,
                paymentMethod,
                selectedProviderCode,
                route.FallbackProviderCode,
                providerProduct,
                correlationId,
                attempt.PaymentAttemptId));
        }

        _metrics.WebPayPaymentIntentCreated(paymentMethod, selectedProviderCode);

        return WebPayPaymentIntentResult.Success(BuildPaymentIntentResponse(
            attempt.PaymentAttemptId,
            resolvedParking,
            paymentMethod,
            route,
            handoff,
            correlationId));
    }

    private async Task<WebPayPaymentIntentResult> TryRuntimePreDispatchFallbackAsync(
        WebPayPaymentIntentRequest request,
        ResolvePaymentProviderRouteResponse primaryRoute,
        CentralPmsPaymentAttempt primaryAttempt,
        CentralPmsResolvedParking resolvedParking,
        string paymentMethod,
        Guid correlationId,
        ProviderPaymentInitiationFailureClassification primaryFailureClassification,
        CancellationToken cancellationToken)
    {
        var primaryProvider = primaryRoute.SelectedProviderCode ?? string.Empty;
        var secondaryProvider = primaryRoute.FallbackProviderCode;
        if (!primaryRoute.IsFallbackEligible ||
            string.IsNullOrWhiteSpace(secondaryProvider) ||
            string.Equals(primaryProvider, secondaryProvider, StringComparison.OrdinalIgnoreCase))
        {
            return WebPayPaymentIntentResult.Failure(BuildRuntimeProviderUnavailableError(
                resolvedParking,
                paymentMethod,
                primaryProvider,
                secondaryProvider,
                primaryAttempt.PaymentAttemptId,
                correlationId));
        }

        if (_preDispatchAvailabilityResolver is not null &&
            !_preDispatchAvailabilityResolver.Resolve(secondaryProvider, paymentMethod).IsAvailable)
        {
            return WebPayPaymentIntentResult.Failure(BuildRuntimeProviderUnavailableError(
                resolvedParking,
                paymentMethod,
                primaryProvider,
                secondaryProvider,
                primaryAttempt.PaymentAttemptId,
                correlationId));
        }

        var latest = await _providerSessionRepository.FindLatestByParkingSessionIdAsync(
            resolvedParking.ParkingSessionId!.Value,
            cancellationToken);
        var requiresConfirmedRejectionReadback = primaryFailureClassification ==
            ProviderPaymentInitiationFailureClassification.VerifiedCreateRejectedNoOrder;
        if (requiresConfirmedRejectionReadback && latest is null)
        {
            return WebPayPaymentIntentResult.Failure(new WebPayPaymentIntentError(
                409,
                "PAYMENT_PROVIDER_HANDOFF_RECONCILIATION_REQUIRED",
                "The verified provider rejection could not be read back durably. Refresh payment status before starting another provider order.",
                true,
                correlationId,
                resolvedParking.ParkingSessionId,
                primaryAttempt.PaymentAttemptId,
                "DISPATCHING",
                PaymentMethod: paymentMethod,
                AmountMinorUnits: resolvedParking.NetPayableMinorUnits,
                Currency: resolvedParking.Currency,
                SiteName: WebPayDisplayNameSanitizer.ResolveSiteName(resolvedParking.SiteName),
                TicketReference: BlankToNull(resolvedParking.TicketReference),
                PlateNumber: BlankToNull(resolvedParking.PlateNumber),
                SelectedProviderCode: primaryProvider,
                FallbackProviderCode: secondaryProvider));
        }

        if (latest is not null &&
            (latest.PaymentAttemptId != primaryAttempt.PaymentAttemptId ||
             (requiresConfirmedRejectionReadback
                 ? !IsVerifiedCreateRejectedNoOrder(latest)
                 : !IsConclusivePreDispatchFailure(latest))))
        {
            return WebPayPaymentIntentResult.Failure(BuildProviderReconciliationError(
                latest,
                resolvedParking,
                paymentMethod,
                resolvedParking.NetPayableMinorUnits!.Value,
                resolvedParking.Currency!,
                correlationId));
        }

        var fallbackRail = ResolveCentralPmsPaymentProviderRail(secondaryProvider, paymentMethod);
        if (fallbackRail is null)
        {
            return WebPayPaymentIntentResult.Failure(BuildRuntimeProviderUnavailableError(
                resolvedParking,
                paymentMethod,
                primaryProvider,
                secondaryProvider,
                primaryAttempt.PaymentAttemptId,
                correlationId));
        }

        string fallbackProduct;
        try
        {
            fallbackProduct = _providerProductResolver.ResolveProviderProduct(secondaryProvider, paymentMethod);
        }
        catch (InvalidOperationException exception)
        {
            return WebPayPaymentIntentResult.Failure(BuildProviderConfigurationError(
                exception,
                resolvedParking,
                paymentMethod,
                secondaryProvider,
                null,
                null,
                correlationId,
                primaryAttempt.PaymentAttemptId));
        }

        var fallbackRoute = primaryRoute with
        {
            SelectedProviderCode = secondaryProvider,
            FallbackProviderCode = null,
            RoutingReason = primaryFailureClassification ==
                ProviderPaymentInitiationFailureClassification.VerifiedCreateRejectedNoOrder
                    ? "FALLBACK_PROVIDER_SELECTED_CONFIRMED_CREATE_REJECTION"
                    : "FALLBACK_PROVIDER_SELECTED_RUNTIME_PRE_DISPATCH_UNAVAILABLE",
            IsFallbackEligible = false
        };
        var fallbackIdempotencyKey = BuildFallbackAttemptIdempotencyKey(
            primaryAttempt.PaymentAttemptId,
            secondaryProvider,
            paymentMethod);
        PaymentAttemptResolution fallbackAttemptResolution;
        if (requiresConfirmedRejectionReadback)
        {
            fallbackAttemptResolution = await PrepareGovernedFallbackAttemptAsync(
                request,
                latest!,
                resolvedParking,
                paymentMethod,
                secondaryProvider,
                fallbackRail,
                MapInvoiceCustomerInformation(request.InvoiceCustomerInformation),
                correlationId,
                cancellationToken);
        }
        else
        {
            var finalized = await _centralPmsClient.FinalizePaymentAttemptAsync(
                primaryAttempt.PaymentAttemptId,
                CentralFailedStatus,
                RequestedBy,
                BuildFallbackFinalizationIdempotencyKey(primaryAttempt.PaymentAttemptId),
                correlationId,
                cancellationToken);
            if (!finalized.Succeeded || finalized.Value is null)
            {
                return WebPayPaymentIntentResult.Failure(MapCentralPmsError(finalized.Error, correlationId));
            }

            if (finalized.Value.PaymentAttemptId != primaryAttempt.PaymentAttemptId ||
                !string.Equals(finalized.Value.AttemptStatus, CentralFailedStatus, StringComparison.OrdinalIgnoreCase))
            {
                return WebPayPaymentIntentResult.Failure(BuildCentralFallbackStateMismatchError(
                    resolvedParking,
                    paymentMethod,
                    primaryProvider,
                    primaryAttempt.PaymentAttemptId,
                    correlationId,
                    "CENTRAL_PMS_FALLBACK_FINALIZATION_MISMATCH",
                    "Central PMS did not confirm the failed primary payment attempt."));
            }

            var fallbackParkingResolution = await RefreshEquivalentFallbackParkingAsync(
                request,
                resolvedParking,
                paymentMethod,
                primaryProvider,
                secondaryProvider,
                primaryAttempt.PaymentAttemptId,
                correlationId,
                cancellationToken);
            if (fallbackParkingResolution.Error is not null)
            {
                return WebPayPaymentIntentResult.Failure(fallbackParkingResolution.Error);
            }

            var refreshedParking = fallbackParkingResolution.Parking
                ?? throw new InvalidOperationException("Fallback payable-basis refresh returned no parking and no error.");
            fallbackAttemptResolution = await CreateFallbackPaymentAttemptAsync(
                refreshedParking,
                fallbackRail,
                paymentMethod,
                MapInvoiceCustomerInformation(request.InvoiceCustomerInformation),
                fallbackIdempotencyKey,
                primaryAttempt.PaymentAttemptId,
                correlationId,
                cancellationToken);
        }

        if (fallbackAttemptResolution.Error is not null)
        {
            return WebPayPaymentIntentResult.Failure(fallbackAttemptResolution.Error);
        }

        var fallbackAttempt = fallbackAttemptResolution.Attempt
            ?? throw new InvalidOperationException("Fallback payment attempt resolution returned no attempt and no error.");
        var fallbackParking = fallbackAttemptResolution.Parking
            ?? throw new InvalidOperationException("Fallback payment attempt resolution returned no parking and no error.");

        var metadata = BuildProviderMetadata(
            fallbackAttempt.PaymentAttemptId,
            fallbackParking,
            paymentMethod,
            fallbackRoute,
            fallbackProduct,
            correlationId);
        try
        {
            var successUrl = BuildReturnUrl(
                _returnUrlOptions.PublicBaseUrl,
                _returnUrlOptions.PaymentSuccessPath,
                fallbackAttempt.PaymentAttemptId,
                correlationId,
                "success");
            var cancelUrl = BuildReturnUrl(
                _returnUrlOptions.PublicBaseUrl,
                _returnUrlOptions.PaymentCancelPath,
                fallbackAttempt.PaymentAttemptId,
                correlationId,
                "cancelled");
            var fallbackHandoff = await _handoffInitiator.InitiateAsync(
                new InitiateProviderPaymentRequest(
                    fallbackAttempt.PaymentAttemptId,
                    secondaryProvider,
                    fallbackProduct,
                    paymentMethod,
                    fallbackParking.NetPayableMinorUnits!.Value,
                    fallbackParking.Currency!,
                    BuildCustomerDescription(fallbackParking),
                    fallbackIdempotencyKey,
                    successUrl,
                    "/webpay/payment/failed",
                    cancelUrl,
                    "/v1/provider/webhooks",
                    metadata,
                    BuildCustomerDisplayName(),
                    BuildOriginalCommercialTerms(fallbackParking)),
                cancellationToken);

            _metrics.WebPayPaymentIntentCreated(paymentMethod, secondaryProvider);
            _logger.LogWarning(
                "Selected configured secondary after a verified safe create failure. PrimaryProviderCode {PrimaryProviderCode}, SecondaryProviderCode {SecondaryProviderCode}, PrimaryFailureClassification {PrimaryFailureClassification}, PrimaryPaymentAttemptId {PrimaryPaymentAttemptId}, SecondaryPaymentAttemptId {SecondaryPaymentAttemptId}, CorrelationId {CorrelationId}",
                primaryProvider,
                secondaryProvider,
                primaryFailureClassification,
                primaryAttempt.PaymentAttemptId,
                fallbackAttempt.PaymentAttemptId,
                correlationId);
            return WebPayPaymentIntentResult.Success(BuildPaymentIntentResponse(
                fallbackAttempt.PaymentAttemptId,
                fallbackParking,
                paymentMethod,
                fallbackRoute,
                fallbackHandoff,
                correlationId));
        }
        catch (ProviderSessionInitiationPendingException exception)
        {
            var conclusivelyUnavailableBeforeDispatch = exception.FailureClassification ==
                ProviderPaymentInitiationFailureClassification.ConclusivePreDispatchUnavailable;
            var verifiedCreateRejectedNoOrder = exception.FailureClassification ==
                ProviderPaymentInitiationFailureClassification.VerifiedCreateRejectedNoOrder;
            return WebPayPaymentIntentResult.Failure(new WebPayPaymentIntentError(
                conclusivelyUnavailableBeforeDispatch || verifiedCreateRejectedNoOrder ? 503 : 409,
                conclusivelyUnavailableBeforeDispatch
                    ? "PAYMENT_PROVIDER_UNAVAILABLE_BEFORE_DISPATCH"
                    : exception.ErrorCode,
                conclusivelyUnavailableBeforeDispatch
                    ? "Both configured WebPay providers are currently unavailable to accept a new payment order."
                    : exception.Message,
                exception.Retryable,
                correlationId,
                fallbackParking.ParkingSessionId,
                exception.PaymentAttemptId,
                exception.Status,
                PaymentMethod: paymentMethod,
                AmountMinorUnits: fallbackParking.NetPayableMinorUnits,
                Currency: fallbackParking.Currency,
                SiteName: WebPayDisplayNameSanitizer.ResolveSiteName(fallbackParking.SiteName),
                TicketReference: BlankToNull(fallbackParking.TicketReference),
                PlateNumber: BlankToNull(fallbackParking.PlateNumber),
                SelectedProviderCode: secondaryProvider,
                ProviderProduct: fallbackProduct));
        }
        catch (InvalidOperationException exception)
        {
            return WebPayPaymentIntentResult.Failure(BuildProviderConfigurationError(
                exception,
                fallbackParking,
                paymentMethod,
                secondaryProvider,
                null,
                fallbackProduct,
                correlationId,
                fallbackAttempt.PaymentAttemptId));
        }
    }

    private async Task<PaymentAttemptResolution> PrepareGovernedFallbackAttemptAsync(
        WebPayPaymentIntentRequest request,
        ProviderSessionRecord rejectedPrimary,
        CentralPmsResolvedParking originalParking,
        string paymentMethod,
        string secondaryProvider,
        string secondaryRail,
        CentralPmsInvoiceCustomerInformation? invoiceCustomerInformation,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        if (!TryReadOriginalCommercialTerms(
                rejectedPrimary,
                request.StatutoryDiscountDecisionCommandId,
                correlationId,
                out var authoritativeOriginalParking))
        {
            return PaymentAttemptResolution.Failure(BuildProviderReconciliationError(
                rejectedPrimary,
                originalParking,
                paymentMethod,
                originalParking.NetPayableMinorUnits!.Value,
                originalParking.Currency!,
                correlationId));
        }

        var statusResult = await _centralPmsClient.GetPaymentAttemptStatusAsync(
            rejectedPrimary.PaymentAttemptId,
            correlationId,
            cancellationToken);
        if (!statusResult.Succeeded || statusResult.Value is null)
        {
            return PaymentAttemptResolution.Failure(MapCentralPmsError(statusResult.Error, correlationId));
        }

        var status = statusResult.Value;
        if (!MatchesRejectedPrimaryAttempt(
                status,
                rejectedPrimary,
                authoritativeOriginalParking,
                paymentMethod))
        {
            return PaymentAttemptResolution.Failure(BuildProviderReconciliationError(
                rejectedPrimary,
                originalParking,
                paymentMethod,
                originalParking.NetPayableMinorUnits!.Value,
                originalParking.Currency!,
                correlationId));
        }

        if (string.Equals(status.PaymentStatus, CentralRequestedStatus, StringComparison.OrdinalIgnoreCase))
        {
            var finalized = await _centralPmsClient.FinalizePaymentAttemptAsync(
                rejectedPrimary.PaymentAttemptId,
                CentralFailedStatus,
                RequestedBy,
                BuildFallbackFinalizationIdempotencyKey(rejectedPrimary.PaymentAttemptId),
                correlationId,
                cancellationToken);
            if (!finalized.Succeeded || finalized.Value is null)
            {
                return PaymentAttemptResolution.Failure(MapCentralPmsError(finalized.Error, correlationId));
            }

            if (finalized.Value.PaymentAttemptId != rejectedPrimary.PaymentAttemptId ||
                !string.Equals(finalized.Value.AttemptStatus, CentralFailedStatus, StringComparison.OrdinalIgnoreCase))
            {
                return PaymentAttemptResolution.Failure(BuildProviderReconciliationError(
                    rejectedPrimary,
                    originalParking,
                    paymentMethod,
                    originalParking.NetPayableMinorUnits!.Value,
                    originalParking.Currency!,
                    correlationId));
            }
        }

        var refreshed = await RefreshEquivalentFallbackParkingAsync(
            request,
            authoritativeOriginalParking,
            paymentMethod,
            rejectedPrimary.ProviderCode,
            secondaryProvider,
            rejectedPrimary.PaymentAttemptId,
            correlationId,
            cancellationToken);
        if (refreshed.Error is not null)
        {
            return PaymentAttemptResolution.Failure(refreshed.Error);
        }

        return await CreateFallbackPaymentAttemptAsync(
            refreshed.Parking
                ?? throw new InvalidOperationException("Fallback payable-basis refresh returned no parking and no error."),
            secondaryRail,
            paymentMethod,
            invoiceCustomerInformation,
            BuildFallbackAttemptIdempotencyKey(
                rejectedPrimary.PaymentAttemptId,
                secondaryProvider,
                paymentMethod),
            rejectedPrimary.PaymentAttemptId,
            correlationId,
            cancellationToken);
    }

    private async Task<PaymentAttemptResolution> CreateFallbackPaymentAttemptAsync(
        CentralPmsResolvedParking parking,
        string secondaryRail,
        string paymentMethod,
        CentralPmsInvoiceCustomerInformation? invoiceCustomerInformation,
        string idempotencyKey,
        Guid primaryPaymentAttemptId,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        var result = await _centralPmsClient.CreateOrReusePaymentAttemptAsync(
            parking.ParkingSessionId!.Value,
            parking.TariffSnapshotId!.Value,
            secondaryRail,
            paymentMethod,
            invoiceCustomerInformation,
            idempotencyKey,
            correlationId,
            cancellationToken);
        if (!result.Succeeded || result.Value is null)
        {
            return PaymentAttemptResolution.Failure(MapCentralPmsError(result.Error, correlationId));
        }

        if (result.Value.PaymentAttemptId == primaryPaymentAttemptId ||
            !string.Equals(result.Value.AttemptStatus, CentralRequestedStatus, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(result.Value.PaymentProvider, secondaryRail, StringComparison.OrdinalIgnoreCase))
        {
            return PaymentAttemptResolution.Failure(new WebPayPaymentIntentError(
                409,
                "CENTRAL_PMS_FALLBACK_ATTEMPT_MISMATCH",
                "Central PMS did not return the expected secondary payment attempt binding.",
                false,
                correlationId,
                parking.ParkingSessionId,
                result.Value.PaymentAttemptId,
                result.Value.AttemptStatus,
                PaymentMethod: paymentMethod,
                AmountMinorUnits: parking.NetPayableMinorUnits,
                Currency: parking.Currency,
                SiteName: WebPayDisplayNameSanitizer.ResolveSiteName(parking.SiteName),
                TicketReference: BlankToNull(parking.TicketReference),
                PlateNumber: BlankToNull(parking.PlateNumber),
                SelectedProviderCode: ResolveProviderCodeForRail(secondaryRail)));
        }

        return PaymentAttemptResolution.Success(result.Value, parking);
    }

    private async Task<FallbackParkingResolution> RefreshEquivalentFallbackParkingAsync(
        WebPayPaymentIntentRequest request,
        CentralPmsResolvedParking originalParking,
        string paymentMethod,
        string primaryProvider,
        string? secondaryProvider,
        Guid primaryPaymentAttemptId,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        var refreshed = await _centralPmsClient.ResolveVendorParkingAsync(
            originalParking.SiteGroupId,
            originalParking.SiteId,
            originalParking.VendorSystemId,
            originalParking.PlateNumber,
            originalParking.TicketReference,
            correlationId,
            cancellationToken);
        if (!refreshed.Succeeded || refreshed.Value is null)
        {
            return FallbackParkingResolution.Failure(MapCentralPmsError(refreshed.Error, correlationId));
        }

        var fallbackParking = refreshed.Value;
        if (!HasAuthoritativePayableBasis(fallbackParking))
        {
            return FallbackParkingResolution.Failure(BuildChangedFallbackPayableBasisError(
                originalParking,
                fallbackParking,
                paymentMethod,
                primaryProvider,
                secondaryProvider,
                primaryPaymentAttemptId,
                correlationId));
        }

        if (request.StatutoryDiscountDecisionCommandId.HasValue)
        {
            var statutoryReadiness = await ValidateStatutoryPaymentReadinessAsync(
                request,
                fallbackParking,
                correlationId,
                cancellationToken,
                allowEquivalentSnapshotRefresh: true);
            if (statutoryReadiness.Error is not null)
            {
                return FallbackParkingResolution.Failure(statutoryReadiness.Error);
            }

            var decision = statutoryReadiness.Decision
                ?? throw new InvalidOperationException("Statutory payment readiness returned no decision and no error.");
            if (!IsResolvedStatutoryBasisBoundToDecision(originalParking, decision) ||
                !IsResolvedStatutoryBasisBoundToDecision(fallbackParking, decision))
            {
                return FallbackParkingResolution.Failure(BuildStatutoryPaymentBlockedError(
                    "STATUTORY_DISCOUNT_PAYABLE_BASIS_MISMATCH",
                    "The refreshed payable basis does not match the authoritative statutory-discount decision.",
                    correlationId,
                    fallbackParking,
                    retryable: false));
            }

            if (fallbackParking.NetPayableMinorUnits != decision.NetPayableAmountMinorUnits ||
                !string.Equals(fallbackParking.Currency, decision.Currency, StringComparison.OrdinalIgnoreCase))
            {
                return FallbackParkingResolution.Failure(BuildStatutoryPaymentBlockedError(
                    "STATUTORY_DISCOUNT_PAYABLE_BASIS_MISMATCH",
                    "The refreshed payable basis no longer matches the approved statutory-discount decision.",
                    correlationId,
                    fallbackParking,
                    retryable: true));
            }

            // Central PMS owns snapshot lifecycle. After the failed primary consumes its original
            // snapshot, retain the newly resolved eligible snapshot rather than restoring the
            // decision's now-consumed snapshot identifier.
        }

        if (!HasEquivalentFallbackCommercialTerms(originalParking, fallbackParking, request))
        {
            return FallbackParkingResolution.Failure(BuildChangedFallbackPayableBasisError(
                originalParking,
                fallbackParking,
                paymentMethod,
                primaryProvider,
                secondaryProvider,
                primaryPaymentAttemptId,
                correlationId));
        }

        return FallbackParkingResolution.Success(fallbackParking);
    }

    private static bool MatchesRejectedPrimaryAttempt(
        CentralPmsWebPayPaymentAttemptStatus status,
        ProviderSessionRecord rejectedPrimary,
        CentralPmsResolvedParking originalParking,
        string paymentMethod)
    {
        var statusIsRequested =
            string.Equals(status.PaymentStatus, CentralRequestedStatus, StringComparison.OrdinalIgnoreCase);
        var statusIsFailed =
            string.Equals(status.PaymentStatus, CentralFailedStatus, StringComparison.OrdinalIgnoreCase);
        var snapshotIdentityIsValid = statusIsFailed ||
            status.TariffSnapshotId == originalParking.TariffSnapshotId;

        return (statusIsRequested || statusIsFailed) &&
            status.PaymentAttemptId == rejectedPrimary.PaymentAttemptId &&
            status.ParkingSessionId == originalParking.ParkingSessionId &&
            snapshotIdentityIsValid &&
            status.AmountMinorUnits == originalParking.NetPayableMinorUnits &&
            string.Equals(status.Currency, originalParking.Currency, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(status.PaymentProvider, rejectedPrimary.ProviderCode, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(status.PaymentMethod, paymentMethod, StringComparison.OrdinalIgnoreCase) &&
            (!originalParking.SiteGroupId.HasValue || status.SiteGroupId == originalParking.SiteGroupId.Value) &&
            (!originalParking.SiteId.HasValue || status.SiteId == originalParking.SiteId.Value) &&
            SameOptionalIdentifier(status.TicketReference, originalParking.TicketReference) &&
            SameOptionalIdentifier(status.PlateNumber, originalParking.PlateNumber);
    }

    private static bool HasEquivalentFallbackCommercialTerms(
        CentralPmsResolvedParking original,
        CentralPmsResolvedParking refreshed,
        WebPayPaymentIntentRequest request)
    {
        return original.ParkingSessionId == refreshed.ParkingSessionId &&
            original.GrossAmountMinorUnits.HasValue &&
            refreshed.GrossAmountMinorUnits.HasValue &&
            original.GrossAmountMinorUnits == refreshed.GrossAmountMinorUnits &&
            original.CouponDiscountAmountMinorUnits.HasValue &&
            refreshed.CouponDiscountAmountMinorUnits.HasValue &&
            original.CouponDiscountAmountMinorUnits == refreshed.CouponDiscountAmountMinorUnits &&
            original.NetPayableMinorUnits == refreshed.NetPayableMinorUnits &&
            string.Equals(original.Currency, refreshed.Currency, StringComparison.OrdinalIgnoreCase) &&
            original.SiteGroupId == refreshed.SiteGroupId &&
            original.SiteId == refreshed.SiteId &&
            string.Equals(original.VendorSystemId, refreshed.VendorSystemId, StringComparison.OrdinalIgnoreCase) &&
            SameOptionalIdentifier(original.TicketReference, refreshed.TicketReference) &&
            SameOptionalIdentifier(original.PlateNumber, refreshed.PlateNumber) &&
            original.EntryTime == refreshed.EntryTime &&
            string.Equals(original.TariffName, refreshed.TariffName, StringComparison.Ordinal) &&
            string.Equals(original.TariffVersion, refreshed.TariffVersion, StringComparison.Ordinal) &&
            string.Equals(original.TariffSource, refreshed.TariffSource, StringComparison.Ordinal) &&
            string.Equals(original.VehicleTypeCode, refreshed.VehicleTypeCode, StringComparison.OrdinalIgnoreCase) &&
            original.ManualExitRequired == refreshed.ManualExitRequired &&
            HasEquivalentStatutoryPayableBasis(original, refreshed) &&
            (!request.ExpectedAmountMinorUnits.HasValue ||
             request.ExpectedAmountMinorUnits.Value == refreshed.NetPayableMinorUnits) &&
            (string.IsNullOrWhiteSpace(request.ExpectedCurrency) ||
             string.Equals(request.ExpectedCurrency, refreshed.Currency, StringComparison.OrdinalIgnoreCase));
    }

    private static bool ProductsIdentifySamePersistedBinding(
        string providerCode,
        string left,
        string right) =>
        (string.Equals(providerCode, ProviderCode.Aub, StringComparison.OrdinalIgnoreCase) &&
         ProviderProductCode.IsPersistedAubQrPh(left) &&
         ProviderProductCode.IsPersistedAubQrPh(right)) ||
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static ProviderPaymentCommercialTerms? BuildOriginalCommercialTerms(
        CentralPmsResolvedParking parking)
    {
        if (parking.ParkingSessionId is not { } parkingSessionId || parkingSessionId == Guid.Empty ||
            parking.TariffSnapshotId is not { } tariffSnapshotId || tariffSnapshotId == Guid.Empty ||
            parking.GrossAmountMinorUnits is not { } grossAmountMinorUnits || grossAmountMinorUnits < 0 ||
            parking.CouponDiscountAmountMinorUnits is not { } couponDiscountAmountMinorUnits || couponDiscountAmountMinorUnits < 0 ||
            parking.NetPayableMinorUnits is not { } netPayableMinorUnits || netPayableMinorUnits < 0 ||
            string.IsNullOrWhiteSpace(parking.Currency) ||
            string.IsNullOrWhiteSpace(parking.VendorSystemId))
        {
            return null;
        }

        return new ProviderPaymentCommercialTerms(
            CommercialTermsEvidenceSchemaVersion,
            parkingSessionId,
            tariffSnapshotId,
            parking.SiteGroupId,
            parking.SiteId,
            parking.VendorSystemId,
            BlankToNull(parking.TicketReference),
            BlankToNull(parking.PlateNumber),
            parking.EntryTime,
            grossAmountMinorUnits,
            couponDiscountAmountMinorUnits,
            netPayableMinorUnits,
            parking.Currency,
            BlankToNull(parking.TariffName),
            BlankToNull(parking.TariffVersion),
            BlankToNull(parking.TariffSource),
            BlankToNull(parking.VehicleTypeCode),
            parking.ManualExitRequired,
            parking.StatutoryDiscountApplied,
            parking.StatutoryDiscountValidationId,
            parking.StatutoryDiscountApplicationId,
            parking.StatutoryDiscountDecisionCommandId,
            parking.OriginalTariffSnapshotId,
            parking.EffectiveTariffSnapshotId,
            parking.AppliedTariffSnapshotId,
            BlankToNull(parking.PolicyResolutionBasis),
            parking.StatutoryDiscountPolicyReferenceId,
            BlankToNull(parking.BenefitType),
            BlankToNull(parking.StatutoryDiscountEntitlementType),
            parking.StatutoryDiscountAmountMinorUnits,
            parking.StatutoryDiscountFinalPayableMinorUnits,
            parking.StatutoryDiscountDecisionTimestamp);
    }

    private static bool TryReadOriginalCommercialTerms(
        ProviderSessionRecord providerSession,
        Guid? expectedStatutoryDecisionCommandId,
        Guid correlationId,
        out CentralPmsResolvedParking parking)
    {
        parking = default!;
        if (string.IsNullOrWhiteSpace(providerSession.RequestPayloadJson))
        {
            return false;
        }

        try
        {
            var request = JsonSerializer.Deserialize<InitiateProviderPaymentRequest>(providerSession.RequestPayloadJson);
            var terms = request?.OriginalCommercialTerms;
            if (request is null ||
                terms is null ||
                terms.SchemaVersion != CommercialTermsEvidenceSchemaVersion ||
                terms.ParkingSessionId == Guid.Empty ||
                terms.TariffSnapshotId == Guid.Empty ||
                terms.GrossAmountMinorUnits < 0 ||
                terms.CouponDiscountAmountMinorUnits < 0 ||
                terms.NetPayableMinorUnits < 0 ||
                string.IsNullOrWhiteSpace(terms.Currency) ||
                string.IsNullOrWhiteSpace(terms.VendorSystemId) ||
                !HasCompleteOriginalStatutoryEvidence(terms, expectedStatutoryDecisionCommandId) ||
                request.PaymentAttemptId != providerSession.PaymentAttemptId ||
                !string.Equals(request.ProviderCode, providerSession.ProviderCode, StringComparison.OrdinalIgnoreCase) ||
                !ProductsIdentifySamePersistedBinding(
                    providerSession.ProviderCode,
                    request.ProviderProduct,
                    providerSession.ProviderProduct) ||
                request.AmountMinor != terms.NetPayableMinorUnits ||
                providerSession.AmountMinorUnits != terms.NetPayableMinorUnits ||
                !string.Equals(request.Currency, terms.Currency, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(providerSession.CurrencyCode, terms.Currency, StringComparison.OrdinalIgnoreCase) ||
                (providerSession.ParkingSessionId is Guid persistedParkingSessionId &&
                 persistedParkingSessionId != terms.ParkingSessionId))
            {
                return false;
            }

            parking = new CentralPmsResolvedParking(
                terms.ParkingSessionId,
                terms.TariffSnapshotId,
                terms.NetPayableMinorUnits,
                terms.Currency,
                terms.VendorSystemId,
                correlationId,
                TicketReference: terms.TicketReference,
                PlateNumber: terms.PlateNumber,
                EntryTime: terms.EntryTime,
                SiteGroupId: terms.SiteGroupId,
                SiteId: terms.SiteId,
                TariffSource: terms.TariffSource,
                ManualExitRequired: terms.ManualExitRequired,
                VehicleTypeCode: terms.VehicleTypeCode,
                TariffVersion: terms.TariffVersion,
                StatutoryDiscountApplied: terms.StatutoryDiscountApplied,
                StatutoryDiscountValidationId: terms.StatutoryDiscountValidationId,
                StatutoryDiscountApplicationId: terms.StatutoryDiscountApplicationId,
                StatutoryDiscountDecisionCommandId: terms.StatutoryDiscountDecisionCommandId,
                OriginalTariffSnapshotId: terms.OriginalTariffSnapshotId,
                EffectiveTariffSnapshotId: terms.EffectiveTariffSnapshotId,
                AppliedTariffSnapshotId: terms.AppliedTariffSnapshotId,
                PolicyResolutionBasis: terms.PolicyResolutionBasis,
                StatutoryDiscountPolicyReferenceId: terms.StatutoryDiscountPolicyReferenceId,
                BenefitType: terms.BenefitType,
                StatutoryDiscountEntitlementType: terms.StatutoryDiscountEntitlementType,
                StatutoryDiscountAmountMinorUnits: terms.StatutoryDiscountAmountMinorUnits,
                StatutoryDiscountFinalPayableMinorUnits: terms.StatutoryDiscountFinalPayableMinorUnits,
                StatutoryDiscountDecisionTimestamp: terms.StatutoryDiscountDecisionTimestamp,
                GrossAmountMinorUnits: terms.GrossAmountMinorUnits,
                CouponDiscountAmountMinorUnits: terms.CouponDiscountAmountMinorUnits)
            {
                TariffName = terms.TariffName
            };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private static bool HasCompleteOriginalStatutoryEvidence(
        ProviderPaymentCommercialTerms terms,
        Guid? expectedDecisionCommandId)
    {
        if (!terms.StatutoryDiscountApplied)
        {
            return !expectedDecisionCommandId.HasValue &&
                terms.EffectiveTariffSnapshotId == terms.TariffSnapshotId &&
                !terms.StatutoryDiscountValidationId.HasValue &&
                !terms.StatutoryDiscountApplicationId.HasValue &&
                !terms.StatutoryDiscountDecisionCommandId.HasValue &&
                !terms.OriginalTariffSnapshotId.HasValue &&
                !terms.AppliedTariffSnapshotId.HasValue &&
                string.IsNullOrWhiteSpace(terms.PolicyResolutionBasis) &&
                !terms.StatutoryDiscountPolicyReferenceId.HasValue &&
                string.IsNullOrWhiteSpace(terms.BenefitType) &&
                string.IsNullOrWhiteSpace(terms.StatutoryDiscountEntitlementType) &&
                !terms.StatutoryDiscountAmountMinorUnits.HasValue &&
                !terms.StatutoryDiscountFinalPayableMinorUnits.HasValue &&
                !terms.StatutoryDiscountDecisionTimestamp.HasValue;
        }

        return terms.StatutoryDiscountValidationId is { } validationId && validationId != Guid.Empty &&
            terms.StatutoryDiscountApplicationId is { } applicationId && applicationId != Guid.Empty &&
            terms.StatutoryDiscountDecisionCommandId is { } decisionCommandId && decisionCommandId != Guid.Empty &&
            (!expectedDecisionCommandId.HasValue || expectedDecisionCommandId.Value == decisionCommandId) &&
            terms.OriginalTariffSnapshotId is { } originalSnapshotId && originalSnapshotId != Guid.Empty &&
            terms.EffectiveTariffSnapshotId == terms.TariffSnapshotId &&
            terms.AppliedTariffSnapshotId == terms.TariffSnapshotId &&
            originalSnapshotId != terms.TariffSnapshotId &&
            !string.IsNullOrWhiteSpace(terms.PolicyResolutionBasis) &&
            terms.StatutoryDiscountPolicyReferenceId is { } policyReferenceId && policyReferenceId != Guid.Empty &&
            !string.IsNullOrWhiteSpace(terms.BenefitType) &&
            !string.IsNullOrWhiteSpace(terms.StatutoryDiscountEntitlementType) &&
            terms.StatutoryDiscountAmountMinorUnits is >= 0 &&
            terms.StatutoryDiscountFinalPayableMinorUnits == terms.NetPayableMinorUnits &&
            terms.StatutoryDiscountDecisionTimestamp.HasValue;
    }

    private static bool HasEquivalentStatutoryPayableBasis(
        CentralPmsResolvedParking original,
        CentralPmsResolvedParking refreshed)
    {
        if (original.StatutoryDiscountApplied != refreshed.StatutoryDiscountApplied)
        {
            return false;
        }

        if (!original.StatutoryDiscountApplied)
        {
            return HasConsistentOrdinaryEffectiveSnapshot(original) &&
                HasConsistentOrdinaryEffectiveSnapshot(refreshed);
        }

        return HasConsistentAppliedStatutorySnapshot(original) &&
            HasConsistentAppliedStatutorySnapshot(refreshed) &&
            original.StatutoryDiscountValidationId == refreshed.StatutoryDiscountValidationId &&
            original.StatutoryDiscountApplicationId == refreshed.StatutoryDiscountApplicationId &&
            original.StatutoryDiscountDecisionCommandId == refreshed.StatutoryDiscountDecisionCommandId &&
            string.Equals(
                original.PolicyResolutionBasis,
                refreshed.PolicyResolutionBasis,
                StringComparison.OrdinalIgnoreCase) &&
            original.StatutoryDiscountPolicyReferenceId == refreshed.StatutoryDiscountPolicyReferenceId &&
            string.Equals(original.BenefitType, refreshed.BenefitType, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(
                original.StatutoryDiscountEntitlementType,
                refreshed.StatutoryDiscountEntitlementType,
                StringComparison.OrdinalIgnoreCase) &&
            original.StatutoryDiscountAmountMinorUnits == refreshed.StatutoryDiscountAmountMinorUnits &&
            original.StatutoryDiscountFinalPayableMinorUnits == refreshed.StatutoryDiscountFinalPayableMinorUnits &&
            original.StatutoryDiscountDecisionTimestamp == refreshed.StatutoryDiscountDecisionTimestamp &&
            original.OriginalTariffSnapshotId == refreshed.OriginalTariffSnapshotId;
    }

    private static bool HasConsistentOrdinaryEffectiveSnapshot(CentralPmsResolvedParking parking) =>
        !parking.StatutoryDiscountApplied &&
        parking.TariffSnapshotId is { } tariffSnapshotId &&
        tariffSnapshotId != Guid.Empty &&
        parking.EffectiveTariffSnapshotId == tariffSnapshotId &&
        !parking.StatutoryDiscountValidationId.HasValue &&
        !parking.StatutoryDiscountApplicationId.HasValue &&
        !parking.StatutoryDiscountDecisionCommandId.HasValue &&
        !parking.OriginalTariffSnapshotId.HasValue &&
        !parking.AppliedTariffSnapshotId.HasValue &&
        string.IsNullOrWhiteSpace(parking.PolicyResolutionBasis) &&
        !parking.StatutoryDiscountPolicyReferenceId.HasValue &&
        string.IsNullOrWhiteSpace(parking.BenefitType) &&
        string.IsNullOrWhiteSpace(parking.StatutoryDiscountEntitlementType) &&
        !parking.StatutoryDiscountAmountMinorUnits.HasValue &&
        !parking.StatutoryDiscountFinalPayableMinorUnits.HasValue &&
        !parking.StatutoryDiscountDecisionTimestamp.HasValue;

    private static bool HasConsistentAppliedStatutorySnapshot(CentralPmsResolvedParking parking) =>
        parking.StatutoryDiscountApplied &&
        parking.TariffSnapshotId is { } tariffSnapshotId &&
        tariffSnapshotId != Guid.Empty &&
        parking.OriginalTariffSnapshotId is { } originalTariffSnapshotId &&
        originalTariffSnapshotId != Guid.Empty &&
        originalTariffSnapshotId != tariffSnapshotId &&
        parking.EffectiveTariffSnapshotId == tariffSnapshotId &&
        parking.AppliedTariffSnapshotId == tariffSnapshotId &&
        parking.StatutoryDiscountValidationId is { } validationId &&
        validationId != Guid.Empty &&
        parking.StatutoryDiscountApplicationId is { } applicationId &&
        applicationId != Guid.Empty &&
        parking.StatutoryDiscountDecisionCommandId is { } decisionCommandId &&
        decisionCommandId != Guid.Empty &&
        parking.StatutoryDiscountFinalPayableMinorUnits == parking.NetPayableMinorUnits;

    private static WebPayPaymentIntentError? ValidateResolvedStatutoryBasisForAttempt(
        CentralPmsResolvedParking parking,
        CentralPmsStatutoryDiscountDecision? decision,
        Guid correlationId)
    {
        if (decision is null || IsResolvedStatutoryBasisBoundToDecision(parking, decision))
        {
            return null;
        }

        return BuildStatutoryPaymentBlockedError(
            "STATUTORY_DISCOUNT_PAYABLE_BASIS_MISMATCH",
            "The resolved payable basis does not match the authoritative statutory-discount decision.",
            correlationId,
            parking,
            retryable: false);
    }

    private static bool IsResolvedStatutoryBasisBoundToDecision(
        CentralPmsResolvedParking parking,
        CentralPmsStatutoryDiscountDecision decision)
    {
        if (parking.TariffSnapshotId == decision.AppliedTariffSnapshotId &&
            !HasAnyStatutoryBasisMetadata(parking))
        {
            // Compatibility path for a Central response produced before the public statutory
            // basis fields were added. The exact snapshot, amount, currency, and command facts
            // remain governed by the authoritative decision readback validated above.
            return true;
        }

        return HasConsistentAppliedStatutorySnapshot(parking) &&
            decision.StatutoryDiscountPayableBasisApplicationCommandId is { } applicationCommandId &&
            applicationCommandId != Guid.Empty &&
            parking.StatutoryDiscountValidationId == decision.StatutoryDiscountValidationId &&
            parking.StatutoryDiscountDecisionCommandId == decision.StatutoryDiscountDecisionCommandId &&
            parking.StatutoryDiscountApplicationId is { } applicationId &&
            applicationId != Guid.Empty &&
            string.Equals(
                parking.PolicyResolutionBasis,
                decision.PolicyResolutionBasis,
                StringComparison.OrdinalIgnoreCase) &&
            parking.StatutoryDiscountPolicyReferenceId == decision.AppliedPolicyReferenceId &&
            !string.IsNullOrWhiteSpace(parking.BenefitType) &&
            string.Equals(parking.BenefitType, decision.BenefitType, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(
                parking.StatutoryDiscountEntitlementType,
                decision.EntitlementType,
                StringComparison.OrdinalIgnoreCase) &&
            parking.StatutoryDiscountAmountMinorUnits == decision.StatutoryDiscountAmountMinorUnits &&
            parking.StatutoryDiscountFinalPayableMinorUnits == decision.NetPayableAmountMinorUnits &&
            parking.NetPayableMinorUnits == decision.NetPayableAmountMinorUnits &&
            string.Equals(parking.Currency, decision.Currency, StringComparison.OrdinalIgnoreCase) &&
            parking.StatutoryDiscountDecisionTimestamp == decision.DecidedAt;
    }

    private static bool HasAnyStatutoryBasisMetadata(CentralPmsResolvedParking parking) =>
        parking.StatutoryDiscountApplied ||
        parking.StatutoryDiscountValidationId.HasValue ||
        parking.StatutoryDiscountApplicationId.HasValue ||
        parking.StatutoryDiscountDecisionCommandId.HasValue ||
        parking.OriginalTariffSnapshotId.HasValue ||
        parking.EffectiveTariffSnapshotId.HasValue ||
        parking.AppliedTariffSnapshotId.HasValue ||
        !string.IsNullOrWhiteSpace(parking.PolicyResolutionBasis) ||
        parking.StatutoryDiscountPolicyReferenceId.HasValue ||
        !string.IsNullOrWhiteSpace(parking.BenefitType) ||
        !string.IsNullOrWhiteSpace(parking.StatutoryDiscountEntitlementType) ||
        parking.StatutoryDiscountAmountMinorUnits.HasValue ||
        parking.StatutoryDiscountFinalPayableMinorUnits.HasValue ||
        parking.StatutoryDiscountDecisionTimestamp.HasValue;

    private static bool SameOptionalIdentifier(string? left, string? right) =>
        string.Equals(BlankToNull(left), BlankToNull(right), StringComparison.OrdinalIgnoreCase);

    private static WebPayPaymentIntentError BuildChangedFallbackPayableBasisError(
        CentralPmsResolvedParking originalParking,
        CentralPmsResolvedParking fallbackParking,
        string paymentMethod,
        string primaryProvider,
        string? secondaryProvider,
        Guid primaryPaymentAttemptId,
        Guid correlationId) => new(
            409,
            "PAYABLE_BASIS_CHANGED_DURING_PROVIDER_FALLBACK",
            "The payable basis changed while selecting the secondary payment provider. Refresh parking details before retrying.",
            true,
            correlationId,
            originalParking.ParkingSessionId,
            primaryPaymentAttemptId,
            PaymentMethod: paymentMethod,
            AmountMinorUnits: fallbackParking.NetPayableMinorUnits,
            Currency: fallbackParking.Currency,
            SiteName: WebPayDisplayNameSanitizer.ResolveSiteName(fallbackParking.SiteName),
            TicketReference: BlankToNull(fallbackParking.TicketReference),
            PlateNumber: BlankToNull(fallbackParking.PlateNumber),
            SelectedProviderCode: primaryProvider,
            FallbackProviderCode: secondaryProvider);

    private static WebPayPaymentIntentError BuildCentralFallbackStateMismatchError(
        CentralPmsResolvedParking parking,
        string paymentMethod,
        string selectedProvider,
        Guid paymentAttemptId,
        Guid correlationId,
        string errorCode,
        string message) => new(
            409,
            errorCode,
            message,
            false,
            correlationId,
            parking.ParkingSessionId,
            paymentAttemptId,
            PaymentMethod: paymentMethod,
            AmountMinorUnits: parking.NetPayableMinorUnits,
            Currency: parking.Currency,
            SiteName: WebPayDisplayNameSanitizer.ResolveSiteName(parking.SiteName),
            TicketReference: BlankToNull(parking.TicketReference),
            PlateNumber: BlankToNull(parking.PlateNumber),
            SelectedProviderCode: selectedProvider);

    private static string? ResolveProviderCodeForRail(string rail) => Normalize(rail) switch
    {
        "PAYMONGO_CHECKOUT_SESSION" => ProviderCode.PayMongo,
        "AUB_QRPH" => ProviderCode.Aub,
        _ => null
    };

    private static WebPayPaymentIntentError BuildRuntimeProviderUnavailableError(
        CentralPmsResolvedParking parking,
        string paymentMethod,
        string primaryProvider,
        string? secondaryProvider,
        Guid paymentAttemptId,
        Guid correlationId) => new(
            503,
            "PAYMENT_PROVIDER_UNAVAILABLE_BEFORE_DISPATCH",
            "No configured WebPay provider is currently available to accept a new payment order.",
            true,
            correlationId,
            parking.ParkingSessionId,
            paymentAttemptId,
            PaymentMethod: paymentMethod,
            AmountMinorUnits: parking.NetPayableMinorUnits,
            Currency: parking.Currency,
            SiteName: WebPayDisplayNameSanitizer.ResolveSiteName(parking.SiteName),
            TicketReference: BlankToNull(parking.TicketReference),
            PlateNumber: BlankToNull(parking.PlateNumber),
            SelectedProviderCode: primaryProvider,
            FallbackProviderCode: secondaryProvider);

    private async Task<WebPayPaymentIntentResult> BuildPersistedProviderSessionReplayAsync(
        ProviderSessionRecord providerSession,
        CentralPmsResolvedParking resolvedParking,
        string paymentMethod,
        ResolvePaymentProviderRouteResponse route,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        string expectedProviderProduct;
        try
        {
            expectedProviderProduct = _providerProductResolver.ResolveProviderProduct(
                providerSession.ProviderCode,
                paymentMethod);
        }
        catch (InvalidOperationException exception)
        {
            return WebPayPaymentIntentResult.Failure(BuildProviderConfigurationError(
                exception,
                resolvedParking,
                paymentMethod,
                providerSession.ProviderCode,
                providerSession.FallbackProviderCode,
                providerSession.ProviderProduct,
                correlationId));
        }

        var statusResult = await _centralPmsClient.GetPaymentAttemptStatusAsync(
            providerSession.PaymentAttemptId,
            correlationId,
            cancellationToken);
        if (!statusResult.Succeeded || statusResult.Value is null)
        {
            return WebPayPaymentIntentResult.Failure(MapCentralPmsError(statusResult.Error, correlationId));
        }

        if (!ProductsIdentifySamePersistedBinding(
                providerSession.ProviderCode,
                providerSession.ProviderProduct,
                expectedProviderProduct) ||
            !MatchesReusableProviderSessionAttempt(
                statusResult.Value,
                providerSession,
                resolvedParking,
                paymentMethod))
        {
            return WebPayPaymentIntentResult.Failure(BuildProviderReconciliationError(
                providerSession,
                resolvedParking,
                paymentMethod,
                resolvedParking.NetPayableMinorUnits!.Value,
                resolvedParking.Currency!,
                correlationId));
        }

        return BuildReusableProviderSessionResult(
            providerSession,
            resolvedParking,
            paymentMethod,
            route,
            correlationId);
    }

    private static bool MatchesReusableProviderSessionAttempt(
        CentralPmsWebPayPaymentAttemptStatus status,
        ProviderSessionRecord providerSession,
        CentralPmsResolvedParking parking,
        string paymentMethod) =>
        string.Equals(status.PaymentStatus, CentralRequestedStatus, StringComparison.OrdinalIgnoreCase) &&
        status.PaymentAttemptId == providerSession.PaymentAttemptId &&
        status.ParkingSessionId == parking.ParkingSessionId &&
        status.TariffSnapshotId == parking.TariffSnapshotId &&
        status.AmountMinorUnits == parking.NetPayableMinorUnits &&
        providerSession.AmountMinorUnits == parking.NetPayableMinorUnits &&
        string.Equals(status.Currency, parking.Currency, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(providerSession.CurrencyCode, parking.Currency, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(status.PaymentMethod, paymentMethod, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(status.PaymentProvider, providerSession.ProviderCode, StringComparison.OrdinalIgnoreCase) &&
        (!parking.SiteGroupId.HasValue || status.SiteGroupId == parking.SiteGroupId.Value) &&
        (!parking.SiteId.HasValue || status.SiteId == parking.SiteId.Value) &&
        SameOptionalIdentifier(status.TicketReference, parking.TicketReference) &&
        SameOptionalIdentifier(status.PlateNumber, parking.PlateNumber);

    private async Task<WebPayPaymentIntentResult?> TryBuildExistingProviderSessionResultAsync(
        CentralPmsPaymentAttempt attempt,
        CentralPmsResolvedParking resolvedParking,
        string paymentMethod,
        ResolvePaymentProviderRouteResponse route,
        string providerProduct,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        var providerSession = await _providerSessionRepository.FindLatestByPaymentAttemptIdAsync(
            attempt.PaymentAttemptId,
            cancellationToken);

        if (providerSession is null)
        {
            return null;
        }

        if (!IsReusableProviderSession(providerSession))
        {
            if (IsIncompleteInitiationReservation(providerSession))
            {
                var age = DateTimeOffset.UtcNow - providerSession.CreatedAtUtc;
                var isFresh = age <= InitiationOwnershipFreshnessWindow;
                return WebPayPaymentIntentResult.Failure(new WebPayPaymentIntentError(
                    409,
                    isFresh ? "PAYMENT_PROVIDER_HANDOFF_IN_PROGRESS" : "PAYMENT_PROVIDER_HANDOFF_RECONCILIATION_REQUIRED",
                    isFresh
                        ? "The payment provider handoff is already being prepared. Please retry payment status shortly."
                        : "The payment provider handoff could not be confirmed safely. Please refresh payment status before retrying.",
                    true,
                    correlationId,
                    resolvedParking.ParkingSessionId,
                    attempt.PaymentAttemptId,
                    providerSession.SessionStatus,
                    PaymentMethod: paymentMethod,
                    AmountMinorUnits: resolvedParking.NetPayableMinorUnits,
                    Currency: resolvedParking.Currency,
                    SiteName: WebPayDisplayNameSanitizer.ResolveSiteName(resolvedParking.SiteName),
                    TicketReference: BlankToNull(resolvedParking.TicketReference),
                    PlateNumber: BlankToNull(resolvedParking.PlateNumber),
                    SelectedProviderCode: route.SelectedProviderCode,
                    FallbackProviderCode: route.FallbackProviderCode));
            }

            return WebPayPaymentIntentResult.Failure(new WebPayPaymentIntentError(
                409,
                "PAYMENT_PROVIDER_HANDOFF_NOT_REUSABLE",
                "The existing provider handoff for this payment attempt cannot be resumed safely. Please refresh payment status before starting another provider handoff.",
                true,
                correlationId,
                resolvedParking.ParkingSessionId,
                attempt.PaymentAttemptId,
                providerSession.SessionStatus,
                PaymentMethod: paymentMethod,
                AmountMinorUnits: resolvedParking.NetPayableMinorUnits,
                Currency: resolvedParking.Currency,
                SiteName: WebPayDisplayNameSanitizer.ResolveSiteName(resolvedParking.SiteName),
                TicketReference: BlankToNull(resolvedParking.TicketReference),
                PlateNumber: BlankToNull(resolvedParking.PlateNumber),
                SelectedProviderCode: route.SelectedProviderCode,
                FallbackProviderCode: route.FallbackProviderCode));
        }

        return BuildReusableProviderSessionResult(
            providerSession,
            resolvedParking,
            paymentMethod,
            route,
            correlationId);
    }

    private WebPayPaymentIntentResult BuildReusableProviderSessionResult(
        ProviderSessionRecord providerSession,
        CentralPmsResolvedParking resolvedParking,
        string paymentMethod,
        ResolvePaymentProviderRouteResponse route,
        Guid correlationId)
    {
        _logger.LogInformation(
            "Reusing existing provider session for WebPay payment intent replay. PaymentAttemptId {PaymentAttemptId}, ProviderCode {ProviderCode}, ProviderProduct {ProviderProduct}, ProviderSessionStatus {ProviderSessionStatus}, CorrelationId {CorrelationId}",
            providerSession.PaymentAttemptId,
            providerSession.ProviderCode,
            providerSession.ProviderProduct,
            providerSession.SessionStatus,
            correlationId);

        var persistedRoute = route with
        {
            SelectedProviderCode = providerSession.ProviderCode,
            FallbackProviderCode = providerSession.FallbackProviderCode,
            RoutingPolicyId = providerSession.RoutingPolicyId ?? route.RoutingPolicyId,
            RoutingReason = "PERSISTED_PROVIDER_SESSION_REUSED",
            IsFallbackEligible = !string.IsNullOrWhiteSpace(providerSession.FallbackProviderCode)
        };
        var handoff = BuildProviderHandoffResponseFromRecord(
            providerSession,
            persistedRoute.SelectedProviderCode ?? string.Empty,
            providerSession.ProviderProduct,
            providerSession.PaymentAttemptId);

        return WebPayPaymentIntentResult.Success(BuildPaymentIntentResponse(
            providerSession.PaymentAttemptId,
            resolvedParking,
            paymentMethod,
            persistedRoute,
            handoff,
            correlationId));
    }

    private static WebPayPaymentIntentResponse BuildPaymentIntentResponse(
        Guid paymentAttemptId,
        CentralPmsResolvedParking resolvedParking,
        string paymentMethod,
        ResolvePaymentProviderRouteResponse route,
        InitiateProviderPaymentResponse handoff,
        Guid correlationId)
    {
        return new WebPayPaymentIntentResponse
        {
            PaymentAttemptId = paymentAttemptId,
            ParkingSessionId = resolvedParking.ParkingSessionId!.Value,
            TariffSnapshotId = resolvedParking.TariffSnapshotId!.Value,
            SiteGroupId = resolvedParking.SiteGroupId,
            SiteId = resolvedParking.SiteId,
            VendorSystemId = BlankToNull(resolvedParking.VendorSystemId),
            SiteGroupName = WebPayDisplayNameSanitizer.ResolveSiteGroupName(resolvedParking.SiteGroupName),
            AmountMinorUnits = resolvedParking.NetPayableMinorUnits!.Value,
            Currency = resolvedParking.Currency!,
            SiteName = WebPayDisplayNameSanitizer.ResolveSiteName(resolvedParking.SiteName),
            TicketReference = BlankToNull(resolvedParking.TicketReference),
            PlateNumber = BlankToNull(resolvedParking.PlateNumber),
            EntryTime = resolvedParking.EntryTime,
            CurrentFeeCalculationTime = resolvedParking.CurrentFeeCalculationTime,
            TariffName = BlankToNull(resolvedParking.TariffName),
            ParkingStatus = BlankToNull(resolvedParking.ParkingStatus),
            PaymentStatus = MapPaymentStatusForDisplay(handoff.SessionStatus),
            FeeValidUntil = resolvedParking.FeeValidUntil,
            PaymentMethod = route.PaymentMethod,
            SelectedProviderCode = route.SelectedProviderCode ?? string.Empty,
            FallbackProviderCode = route.FallbackProviderCode,
            RoutingReason = route.RoutingReason,
            Status = string.IsNullOrWhiteSpace(handoff.SessionStatus) ? PendingProviderStatus : handoff.SessionStatus,
            Handoff = new WebPayPaymentHandoffDto
            {
                Type = handoff.ProviderHandoff.Type.ToString(),
                HandoffUrl = handoff.ProviderHandoff.RedirectUrl,
                QrCodeUrl = handoff.ProviderHandoff.QrImageUrl,
                QrPayload = handoff.ProviderHandoff.QrPayload,
                QrImageUrl = handoff.ProviderHandoff.QrImageUrl,
                ExpiresAt = handoff.ProviderHandoff.ExpiresAtUtc ?? handoff.ExpiresAtUtc
            },
            CorrelationId = correlationId
        };
    }

    /// <summary>
    /// Resolves the parking session and payable amount without creating a PaymentAttempt or provider session.
    /// </summary>
    /// <param name="request">WebPay pre-payment resolve request.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Parking session summary or deterministic error.</returns>
    public async Task<WebPayParkingSessionResolveResult> ResolveAsync(
        WebPayParkingSessionResolveRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var correlationId = request.CorrelationId.GetValueOrDefault(Guid.NewGuid());
        var validationError = ValidateResolve(request, correlationId);
        if (validationError is not null)
        {
            return WebPayParkingSessionResolveResult.Failure(validationError);
        }

        var parking = await _centralPmsClient.ResolveVendorParkingAsync(
            request.SiteGroupId,
            request.SiteId,
            request.VendorSystemId!,
            request.PlateNumber,
            request.TicketReference,
            correlationId,
            cancellationToken);

        if (!parking.Succeeded || parking.Value is null)
        {
            return WebPayParkingSessionResolveResult.Failure(MapCentralPmsError(parking.Error, correlationId));
        }

        return WebPayParkingSessionResolveResult.Success(BuildResolveResponse(parking.Value, correlationId));
    }

    private static WebPayPaymentIntentError? Validate(
        WebPayPaymentIntentRequest request,
        Guid correlationId)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(request.PlateNumber) &&
            string.IsNullOrWhiteSpace(request.TicketReference))
        {
            errors.Add("Either plateNumber or ticketReference is required.");
        }

        if (string.IsNullOrWhiteSpace(request.PaymentMethod))
        {
            errors.Add("paymentMethod is required.");
        }

        if (string.IsNullOrWhiteSpace(request.VendorSystemId))
        {
            errors.Add("vendorSystemId is required.");
        }

        if (request.StatutoryDiscountPayableBasisApplicationCommandId.HasValue &&
            !request.StatutoryDiscountDecisionCommandId.HasValue)
        {
            errors.Add("statutoryDiscountDecisionCommandId is required when statutoryDiscountPayableBasisApplicationCommandId is supplied.");
        }

        ValidateOptionalLength(errors, request.InvoiceCustomerInformation?.CustomerName, 160, "invoiceCustomerInformation.customerName");
        ValidateOptionalLength(errors, request.InvoiceCustomerInformation?.Address, 300, "invoiceCustomerInformation.address");
        ValidateOptionalLength(errors, request.InvoiceCustomerInformation?.Tin, 40, "invoiceCustomerInformation.tin");
        ValidateOptionalLength(errors, request.InvoiceCustomerInformation?.BusinessStyle, 160, "invoiceCustomerInformation.businessStyle");
        ValidateOptionalLength(errors, request.InvoiceCustomerInformation?.StatutoryIdNumber, 80, "invoiceCustomerInformation.statutoryIdNumber");

        if (errors.Count > 0)
        {
            return new WebPayPaymentIntentError(
                400,
                "INVALID_REQUEST",
                $"The request is invalid. correlationId={correlationId}; errors={string.Join(" ", errors)}",
                false);
        }

        if (!IsSupportedWebPayPaymentMethod(request.PaymentMethod!))
        {
            /*
             * ExitPass v1.2 BRD 18.3 Payment Initiation.
             * ExitPass v1.2 SDD 10.2.4 Initiate Payment Attempt.
             * Invariant: WebPay exposes customer-facing methods only when they remain PAYMONGO-only.
             */
            return new WebPayPaymentIntentError(
                422,
                "UNSUPPORTED_PAYMENT_METHOD",
                "WebPay supports QRPH through its configured provider order and GCASH, MAYA, and CARD through PayMongo.",
                false,
                correlationId,
                PaymentMethod: Normalize(request.PaymentMethod!));
        }

        return null;
    }

    private static void ValidateOptionalLength(List<string> errors, string? value, int maximumLength, string fieldName)
    {
        if (value?.Trim().Length > maximumLength)
        {
            errors.Add($"{fieldName} must not exceed {maximumLength} characters.");
        }
    }

    private static CentralPmsInvoiceCustomerInformation? MapInvoiceCustomerInformation(
        WebPayInvoiceCustomerInformation? value)
    {
        if (value is null)
        {
            return null;
        }

        return new CentralPmsInvoiceCustomerInformation(
            BlankToNull(value.CustomerName),
            BlankToNull(value.Address),
            BlankToNull(value.Tin),
            BlankToNull(value.BusinessStyle),
            BlankToNull(value.StatutoryIdNumber));
    }

    private static WebPayPaymentIntentError? ValidateResolve(
        WebPayParkingSessionResolveRequest request,
        Guid correlationId)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(request.PlateNumber) &&
            string.IsNullOrWhiteSpace(request.TicketReference))
        {
            errors.Add("Either plateNumber or ticketReference is required.");
        }

        if (string.IsNullOrWhiteSpace(request.VendorSystemId))
        {
            errors.Add("vendorSystemId is required.");
        }

        if (errors.Count == 0)
        {
            return null;
        }

        return new WebPayPaymentIntentError(
            400,
            "INVALID_REQUEST",
            $"The request is invalid. correlationId={correlationId}; errors={string.Join(" ", errors)}",
            false);
    }

    /// <summary>
    /// Confirms WebPay payment initiation still targets the displayed payable amount and fails closed on amount changes.
    /// </summary>
    /// <param name="request">WebPay payment-intent request.</param>
    /// <param name="parking">Current server-resolved parking payable basis.</param>
    /// <param name="correlationId">End-to-end correlation identifier.</param>
    /// <returns>A deterministic payable-basis error, or <see langword="null"/> when the basis matches.</returns>
    private static WebPayPaymentIntentError? ValidatePayableBasis(
        WebPayPaymentIntentRequest request,
        CentralPmsResolvedParking parking,
        Guid correlationId)
    {
        /*
         * ExitPass v1.2 BRD 9.9 Payment Initiation.
         * ExitPass v1.2 SDD 8.2 TariffSnapshot State Machine.
         * Invariant: PaymentAttempt creation must fail closed if WebPay submits a stale pre-coupon or
         * pre-statutory amount. Snapshot lifecycle eligibility remains owned by Central PMS.
         */
        if (request.ExpectedAmountMinorUnits.HasValue &&
            request.ExpectedAmountMinorUnits.Value != parking.NetPayableMinorUnits)
        {
            return new WebPayPaymentIntentError(
                409,
                "PAYABLE_BASIS_LOCKED",
                "The payable amount changed before payment initiation. Restart from parking lookup.",
                false,
                correlationId,
                parking.ParkingSessionId,
                PaymentMethod: Normalize(request.PaymentMethod!),
                AmountMinorUnits: parking.NetPayableMinorUnits,
                Currency: parking.Currency,
                SiteName: WebPayDisplayNameSanitizer.ResolveSiteName(parking.SiteName),
                TicketReference: BlankToNull(parking.TicketReference),
                PlateNumber: BlankToNull(parking.PlateNumber));
        }

        return null;
    }

    private async Task<StatutoryReadinessValidation> ValidateStatutoryPaymentReadinessAsync(
        WebPayPaymentIntentRequest request,
        CentralPmsResolvedParking parking,
        Guid correlationId,
        CancellationToken cancellationToken,
        bool allowEquivalentSnapshotRefresh = false)
    {
        if (!request.StatutoryDiscountDecisionCommandId.HasValue)
        {
            return StatutoryReadinessValidation.Success(null);
        }

        var readback = await _centralPmsClient.GetStatutoryDiscountDecisionAsync(
            request.StatutoryDiscountDecisionCommandId.Value,
            correlationId,
            cancellationToken);

        if (!readback.Succeeded || readback.Value is null)
        {
            return StatutoryReadinessValidation.Failure(MapStatutoryReadbackError(readback.Error, parking, correlationId));
        }

        var decision = readback.Value;
        if (decision.ParkingSessionId != parking.ParkingSessionId)
        {
            return StatutoryReadinessValidation.Failure(BuildStatutoryPaymentBlockedError(
                "STATUTORY_DISCOUNT_PARKING_SESSION_MISMATCH",
                "The statutory-discount decision does not belong to the resolved parking session.",
                correlationId,
                parking,
                retryable: false));
        }

        if (request.StatutoryDiscountPayableBasisApplicationCommandId.HasValue &&
            request.StatutoryDiscountPayableBasisApplicationCommandId !=
            decision.StatutoryDiscountPayableBasisApplicationCommandId)
        {
            return StatutoryReadinessValidation.Failure(BuildStatutoryPaymentBlockedError(
                "STATUTORY_DISCOUNT_APPLICATION_COMMAND_MISMATCH",
                "The statutory-discount payable-basis application does not match Central PMS readback.",
                correlationId,
                parking,
                retryable: false));
        }

        if (!string.Equals(decision.DecisionResultStatus, ApprovedDecisionResult, StringComparison.OrdinalIgnoreCase))
        {
            return StatutoryReadinessValidation.Failure(MapNonApprovedDecision(decision, parking, correlationId));
        }

        if (!string.Equals(decision.ApplicationCommandStatus, AppliedApplicationStatus, StringComparison.OrdinalIgnoreCase))
        {
            return StatutoryReadinessValidation.Failure(MapNonAppliedApplication(decision, parking, correlationId));
        }

        if (!decision.PayableBasisReady)
        {
            return StatutoryReadinessValidation.Failure(BuildStatutoryPaymentBlockedError(
                "STATUTORY_DISCOUNT_PAYABLE_BASIS_FACTS_UNAVAILABLE",
                "The statutory-discount payable basis is not ready for payment.",
                correlationId,
                parking,
                decision.ApplicationRetryable || decision.Retryable || decision.DecisionRetryable));
        }

        if (!decision.AppliedTariffSnapshotId.HasValue)
        {
            return StatutoryReadinessValidation.Failure(BuildStatutoryPaymentBlockedError(
                "STATUTORY_DISCOUNT_APPLIED_TARIFF_SNAPSHOT_MISSING",
                "Central PMS has not returned an applied statutory-discount tariff snapshot.",
                correlationId,
                parking,
                retryable: true));
        }

        if (!decision.NetPayableAmountMinorUnits.HasValue)
        {
            return StatutoryReadinessValidation.Failure(BuildStatutoryPaymentBlockedError(
                "STATUTORY_DISCOUNT_FINAL_PAYABLE_AMOUNT_MISSING",
                "Central PMS has not returned the approved final payable amount.",
                correlationId,
                parking,
                retryable: true));
        }

        if (string.IsNullOrWhiteSpace(decision.Currency))
        {
            return StatutoryReadinessValidation.Failure(BuildStatutoryPaymentBlockedError(
                "STATUTORY_DISCOUNT_CURRENCY_MISSING",
                "Central PMS has not returned the approved payable currency.",
                correlationId,
                parking,
                retryable: true));
        }

        if (!allowEquivalentSnapshotRefresh &&
            request.TariffSnapshotId.HasValue &&
            request.TariffSnapshotId.Value != decision.AppliedTariffSnapshotId.Value)
        {
            return StatutoryReadinessValidation.Failure(BuildStatutoryPaymentBlockedError(
                "STATUTORY_DISCOUNT_APPLIED_SNAPSHOT_MISMATCH",
                "The selected tariff snapshot no longer matches the approved statutory-discount payable basis.",
                correlationId,
                parking,
                retryable: false));
        }

        if (request.ExpectedAmountMinorUnits.HasValue &&
            request.ExpectedAmountMinorUnits.Value != decision.NetPayableAmountMinorUnits.Value)
        {
            return StatutoryReadinessValidation.Failure(BuildStatutoryPaymentBlockedError(
                "STATUTORY_DISCOUNT_FINAL_PAYABLE_AMOUNT_MISMATCH",
                "The selected payable amount no longer matches the approved statutory-discount payable basis.",
                correlationId,
                parking,
                retryable: false));
        }

        if (!string.IsNullOrWhiteSpace(request.ExpectedCurrency) &&
            !string.Equals(request.ExpectedCurrency.Trim(), decision.Currency.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return StatutoryReadinessValidation.Failure(BuildStatutoryPaymentBlockedError(
                "STATUTORY_DISCOUNT_CURRENCY_MISMATCH",
                "The selected currency no longer matches the approved statutory-discount payable basis.",
                correlationId,
                parking,
                retryable: false));
        }

        return StatutoryReadinessValidation.Success(decision);
    }

    private static WebPayPaymentIntentError MapNonApprovedDecision(
        CentralPmsStatutoryDiscountDecision decision,
        CentralPmsResolvedParking parking,
        Guid correlationId)
    {
        if (string.Equals(decision.DecisionResultStatus, "REJECTED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(decision.PayableBasisReadinessStatus, "DECISION_REJECTED", StringComparison.OrdinalIgnoreCase))
        {
            return BuildStatutoryPaymentBlockedError(
                "STATUTORY_DISCOUNT_DECISION_REJECTED",
                "The statutory-discount request was not approved.",
                correlationId,
                parking,
                retryable: false);
        }

        if (string.Equals(decision.DecisionCommandStatus, "AWAITING_REVIEW", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(decision.PayableBasisReadinessStatus, "AWAITING_REVIEW", StringComparison.OrdinalIgnoreCase))
        {
            return BuildStatutoryPaymentBlockedError(
                "STATUTORY_DISCOUNT_AWAITING_REVIEW",
                "The statutory-discount request is awaiting review.",
                correlationId,
                parking,
                retryable: true);
        }

        return BuildStatutoryPaymentBlockedError(
            "STATUTORY_DISCOUNT_TERMINAL_FAILURE",
            "The statutory-discount request is not approved for payment.",
            correlationId,
            parking,
            decision.Retryable || decision.DecisionRetryable);
    }

    private static WebPayPaymentIntentError MapNonAppliedApplication(
        CentralPmsStatutoryDiscountDecision decision,
        CentralPmsResolvedParking parking,
        Guid correlationId)
    {
        var readiness = decision.PayableBasisReadinessStatus;
        if (string.Equals(readiness, "DECISION_APPROVED_APPLICATION_NOT_REQUESTED", StringComparison.OrdinalIgnoreCase))
        {
            return BuildStatutoryPaymentBlockedError(
                "STATUTORY_DISCOUNT_APPLICATION_INTENT_REQUIRED",
                "The statutory-discount request is approved and still needs payable-basis application before payment.",
                correlationId,
                parking,
                retryable: false);
        }

        if (string.Equals(readiness, "APPLICATION_PROCESSING", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(decision.ApplicationCommandStatus, "PROCESSING", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(decision.ApplicationCommandStatus, "RECEIVED", StringComparison.OrdinalIgnoreCase))
        {
            return BuildStatutoryPaymentBlockedError(
                "STATUTORY_DISCOUNT_APPLICATION_PROCESSING",
                "The statutory-discount payable basis is still being applied.",
                correlationId,
                parking,
                retryable: true);
        }

        if (string.Equals(readiness, "REQUIRED_FACTS_UNAVAILABLE", StringComparison.OrdinalIgnoreCase))
        {
            return BuildStatutoryPaymentBlockedError(
                "STATUTORY_DISCOUNT_PAYABLE_BASIS_FACTS_UNAVAILABLE",
                "The statutory-discount payable basis is missing required authoritative facts.",
                correlationId,
                parking,
                retryable: false);
        }

        if (decision.ApplicationRetryable ||
            string.Equals(decision.SafeErrorCode, "STATUTORY_DISCOUNT_PAYABLE_BASIS_APPLICATION_TEMPORARILY_UNAVAILABLE", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(readiness, "RETRYABLE_FAILURE", StringComparison.OrdinalIgnoreCase))
        {
            return BuildStatutoryPaymentBlockedError(
                "STATUTORY_DISCOUNT_TEMPORARILY_UNAVAILABLE",
                "The statutory-discount payable basis is temporarily unavailable. Retry using the original request.",
                correlationId,
                parking,
                retryable: true);
        }

        return BuildStatutoryPaymentBlockedError(
            "STATUTORY_DISCOUNT_TERMINAL_FAILURE",
            "The statutory-discount payable basis is not available for payment.",
            correlationId,
            parking,
            retryable: false);
    }

    private static WebPayPaymentIntentError MapStatutoryReadbackError(
        CentralPmsWebPayError? error,
        CentralPmsResolvedParking parking,
        Guid correlationId)
    {
        if (error is not null &&
            error.Retryable &&
            string.Equals(
                error.ErrorCode,
                "STATUTORY_DISCOUNT_PAYABLE_BASIS_APPLICATION_TEMPORARILY_UNAVAILABLE",
                StringComparison.OrdinalIgnoreCase))
        {
            return BuildStatutoryPaymentBlockedError(
                "STATUTORY_DISCOUNT_TEMPORARILY_UNAVAILABLE",
                "The statutory-discount payable basis is temporarily unavailable. Retry using the original request.",
                error.CorrelationId ?? correlationId,
                parking,
                retryable: true);
        }

        return MapCentralPmsError(error, correlationId);
    }

    private static WebPayPaymentIntentError BuildStatutoryPaymentBlockedError(
        string errorCode,
        string message,
        Guid correlationId,
        CentralPmsResolvedParking parking,
        bool retryable)
    {
        return new WebPayPaymentIntentError(
            409,
            errorCode,
            message,
            retryable,
            correlationId,
            parking.ParkingSessionId,
            PaymentMethod: null,
            AmountMinorUnits: parking.NetPayableMinorUnits,
            Currency: parking.Currency,
            SiteName: WebPayDisplayNameSanitizer.ResolveSiteName(parking.SiteName),
            TicketReference: BlankToNull(parking.TicketReference),
            PlateNumber: BlankToNull(parking.PlateNumber));
    }

    private static CentralPmsResolvedParking ResolvePayableBasisForAttempt(
        WebPayPaymentIntentRequest request,
        CentralPmsResolvedParking parking,
        CentralPmsStatutoryDiscountDecision? statutoryDecision = null)
    {
        var retainResolvedStatutorySnapshot = statutoryDecision is not null &&
            parking.TariffSnapshotId.HasValue &&
            parking.TariffSnapshotId != statutoryDecision.AppliedTariffSnapshotId;
        var tariffSnapshotId = retainResolvedStatutorySnapshot
            ? parking.TariffSnapshotId
            : statutoryDecision?.AppliedTariffSnapshotId ??
              request.TariffSnapshotId.GetValueOrDefault(parking.TariffSnapshotId.GetValueOrDefault());
        var amountMinorUnits = statutoryDecision?.NetPayableAmountMinorUnits ??
            request.ExpectedAmountMinorUnits.GetValueOrDefault(parking.NetPayableMinorUnits.GetValueOrDefault());
        var currency = string.IsNullOrWhiteSpace(statutoryDecision?.Currency)
            ? parking.Currency
            : statutoryDecision.Currency!;

        return parking with
        {
            TariffSnapshotId = tariffSnapshotId,
            NetPayableMinorUnits = amountMinorUnits,
            Currency = currency
        };
    }

    private static WebPayParkingSessionResolveResponse BuildResolveResponse(
        CentralPmsResolvedParking parking,
        Guid fallbackCorrelationId)
    {
        return new WebPayParkingSessionResolveResponse
        {
            ParkingSessionId = parking.ParkingSessionId,
            TariffSnapshotId = parking.TariffSnapshotId,
            SessionFound = parking.SessionFound,
            SessionSource = parking.SessionSource,
            Degraded = parking.Degraded,
            PayableBasisAvailable = parking.PayableBasisAvailable,
            TariffSource = parking.TariffSource,
            ManualExitRequired = parking.ManualExitRequired,
            VehicleTypeCode = parking.VehicleTypeCode,
            TariffVersion = parking.TariffVersion,
            SiteGroupId = parking.SiteGroupId,
            SiteId = parking.SiteId,
            VendorSystemId = BlankToNull(parking.VendorSystemId),
            SiteGroupName = WebPayDisplayNameSanitizer.ResolveSiteGroupName(parking.SiteGroupName),
            AmountMinorUnits = parking.NetPayableMinorUnits,
            CustomerInformationSubmitted = parking.CustomerInformationSubmitted,
            Currency = parking.Currency,
            SiteName = WebPayDisplayNameSanitizer.ResolveSiteName(parking.SiteName),
            TicketReference = BlankToNull(parking.TicketReference),
            PlateNumber = BlankToNull(parking.PlateNumber),
            EntryTime = parking.EntryTime,
            CurrentFeeCalculationTime = parking.CurrentFeeCalculationTime,
            TariffName = BlankToNull(parking.TariffName),
            ParkingStatus = BlankToNull(parking.ParkingStatus),
            PaymentStatus = HasAuthoritativePayableBasis(parking)
                ? BlankToNull(parking.PaymentStatus) ?? "Not Started"
                : null,
            FeeValidUntil = parking.FeeValidUntil,
            VendorSessionProjectionId = parking.VendorSessionProjectionId,
            ProjectionStatus = parking.ProjectionStatus,
            ProjectionLastRefreshedAt = parking.ProjectionLastRefreshedAt,
            ProjectionFreshnessAgeSeconds = parking.ProjectionFreshnessAgeSeconds,
            CorrelationId = parking.CorrelationId == Guid.Empty ? fallbackCorrelationId : parking.CorrelationId
        };
    }

    private static bool HasAuthoritativePayableBasis(CentralPmsResolvedParking parking) =>
        parking.SessionFound &&
        parking.PayableBasisAvailable &&
        (!parking.Degraded ||
            (string.Equals(parking.SessionSource, "VENDOR_SESSION_PROJECTION", StringComparison.Ordinal) &&
             string.Equals(parking.TariffSource, "EXITPASS_CONTINUITY", StringComparison.Ordinal) &&
             parking.ManualExitRequired)) &&
        parking.ParkingSessionId.HasValue &&
        parking.ParkingSessionId.Value != Guid.Empty &&
        parking.TariffSnapshotId.HasValue &&
        parking.TariffSnapshotId.Value != Guid.Empty &&
        parking.NetPayableMinorUnits.HasValue &&
        parking.NetPayableMinorUnits.Value >= 0 &&
        !string.IsNullOrWhiteSpace(parking.Currency);

    private static WebPayPaymentIntentError MapCentralPmsError(
        CentralPmsWebPayError? error,
        Guid correlationId)
    {
        if (error is null)
        {
            return new WebPayPaymentIntentError(
                502,
                "CENTRAL_PMS_ERROR",
                $"Central PMS returned an invalid response. correlationId={correlationId}",
                true);
        }

        return new WebPayPaymentIntentError(
            error.StatusCode,
            error.ErrorCode,
            error.Message,
            error.Retryable,
            error.CorrelationId ?? correlationId);
    }

    private async Task<PaymentAttemptResolution> CreatePaymentAttemptWithOrphanRecoveryAsync(
        CentralPmsResolvedParking parking,
        string centralPmsPaymentProviderRail,
        string paymentMethod,
        CentralPmsInvoiceCustomerInformation? invoiceCustomerInformation,
        string idempotencyKey,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        var attempt = await _centralPmsClient.CreateOrReusePaymentAttemptAsync(
            parking.ParkingSessionId!.Value,
            parking.TariffSnapshotId!.Value,
            centralPmsPaymentProviderRail,
            paymentMethod,
            invoiceCustomerInformation,
            idempotencyKey,
            correlationId,
            cancellationToken);

        if (attempt.Succeeded && attempt.Value is not null)
        {
            return PaymentAttemptResolution.Success(attempt.Value, parking);
        }

        if (!IsActivePaymentAttemptConflict(attempt.Error))
        {
            return PaymentAttemptResolution.Failure(MapCentralPmsError(attempt.Error, correlationId));
        }

        var activeAttemptId = attempt.Error?.PaymentAttemptId;
        var providerSession = await FindProviderSessionForActiveAttemptAsync(
            activeAttemptId,
            parking.ParkingSessionId!.Value,
            cancellationToken);

        if (activeAttemptId is null || activeAttemptId == Guid.Empty ||
            providerSession is null ||
            !IsReplacementAuthorizedByDurableEvidence(providerSession))
        {
            return PaymentAttemptResolution.Failure(BuildActivePaymentAttemptError(
                attempt.Error,
                parking,
                paymentMethod,
                correlationId,
                providerSession));
        }

        /*
         * ExitPass v1.2 BRD 9.13 Timeout, Retry, and Duplicate Handling.
         * ExitPass v1.2 SDD 6.4 Finalize Payment and 9.2 Payments Domain.
         * Invariant: only durable dispatch-confirmed terminal non-collectible evidence or a durable
         * conclusive pre-dispatch failure permits an active PaymentAttempt to be failed and replaced.
         * Missing, uncertain, unknown, or reusable handoff evidence remains reconciliation-owned and
         * cannot authorize a second collectible provider order.
         */
        var recovery = await _centralPmsClient.FinalizePaymentAttemptAsync(
            activeAttemptId.Value,
            "FAILED",
            RequestedBy,
            BuildRecoveryIdempotencyKey(activeAttemptId.Value, correlationId),
            correlationId,
            cancellationToken);

        if (!recovery.Succeeded)
        {
            return PaymentAttemptResolution.Failure(MapCentralPmsError(recovery.Error, correlationId));
        }

        var refreshedParking = await _centralPmsClient.ResolveVendorParkingAsync(
            parking.SiteGroupId,
            parking.SiteId,
            parking.VendorSystemId ?? string.Empty,
            parking.PlateNumber,
            parking.TicketReference,
            correlationId,
            cancellationToken);

        if (!refreshedParking.Succeeded || refreshedParking.Value is null)
        {
            return PaymentAttemptResolution.Failure(MapCentralPmsError(refreshedParking.Error, correlationId));
        }

        if (!HasAuthoritativePayableBasis(refreshedParking.Value))
        {
            return PaymentAttemptResolution.Failure(new WebPayPaymentIntentError(
                409,
                "PAYABLE_BASIS_UNAVAILABLE",
                "The live payable amount became unavailable during payment recovery. Retry parking lookup.",
                true,
                correlationId));
        }

        parking = refreshedParking.Value;

        var retry = await _centralPmsClient.CreateOrReusePaymentAttemptAsync(
            parking.ParkingSessionId!.Value,
            parking.TariffSnapshotId!.Value,
            centralPmsPaymentProviderRail,
            paymentMethod,
            invoiceCustomerInformation,
            idempotencyKey,
            correlationId,
            cancellationToken);

        if (retry.Succeeded && retry.Value is not null)
        {
            return PaymentAttemptResolution.Success(retry.Value, parking);
        }

        return PaymentAttemptResolution.Failure(IsActivePaymentAttemptConflict(retry.Error)
            ? BuildActivePaymentAttemptError(retry.Error, parking, paymentMethod, correlationId, providerSession)
            : MapCentralPmsError(retry.Error, correlationId));
    }

    private async Task<ProviderSessionRecord?> FindProviderSessionForActiveAttemptAsync(
        Guid? activeAttemptId,
        Guid parkingSessionId,
        CancellationToken cancellationToken)
    {
        if (activeAttemptId is not null && activeAttemptId != Guid.Empty)
        {
            return await _providerSessionRepository.FindLatestByPaymentAttemptIdAsync(
                activeAttemptId.Value,
                cancellationToken);
        }

        return await _providerSessionRepository.FindLatestActiveByParkingSessionIdAsync(
            parkingSessionId,
            cancellationToken);
    }

    private static WebPayPaymentIntentError BuildActivePaymentAttemptError(
        CentralPmsWebPayError? error,
        CentralPmsResolvedParking parking,
        string paymentMethod,
        Guid correlationId,
        ProviderSessionRecord? providerSession)
    {
        return new WebPayPaymentIntentError(
            error?.StatusCode ?? 409,
            error?.ErrorCode ?? ActivePaymentAttemptExists,
            error?.Message ?? "An active payment attempt already exists for this parking session.",
            error?.Retryable ?? false,
            error?.CorrelationId ?? correlationId,
            parking.ParkingSessionId,
            providerSession?.PaymentAttemptId ?? error?.PaymentAttemptId,
            providerSession?.SessionStatus,
            BuildResumableHandoff(providerSession),
            paymentMethod,
            parking.NetPayableMinorUnits,
            parking.Currency,
            WebPayDisplayNameSanitizer.ResolveSiteName(parking.SiteName),
            BlankToNull(parking.TicketReference),
            BlankToNull(parking.PlateNumber),
            providerSession?.ProviderCode,
            providerSession?.FallbackProviderCode,
            providerSession?.ProviderProduct);
    }

    private static WebPayPaymentHandoffDto? BuildResumableHandoff(ProviderSessionRecord? providerSession)
    {
        if (providerSession is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(providerSession.RedirectUrl))
        {
            return new WebPayPaymentHandoffDto
            {
                Type = "Redirect",
                HandoffUrl = providerSession.RedirectUrl,
                ExpiresAt = providerSession.ExpiresAtUtc
            };
        }

        if (string.IsNullOrWhiteSpace(providerSession.QrPayload) &&
            string.IsNullOrWhiteSpace(providerSession.QrImageUrl))
        {
            return null;
        }

        return new WebPayPaymentHandoffDto
        {
            Type = "QrDisplay",
            QrCodeUrl = providerSession.QrImageUrl,
            QrPayload = providerSession.QrPayload,
            QrImageUrl = providerSession.QrImageUrl,
            ExpiresAt = providerSession.ExpiresAtUtc
        };
    }

    private static bool IsReusableProviderSession(ProviderSessionRecord providerSession)
    {
        if (string.IsNullOrWhiteSpace(providerSession.RedirectUrl) &&
            string.IsNullOrWhiteSpace(providerSession.QrPayload))
        {
            return false;
        }

        return Normalize(providerSession.SessionStatus) is
            "CREATED" or
            "ACTIVE" or
            "HANDOFF_READY" or
            "PENDING" or
            "PENDING_PROVIDER" or
            "PAID" or
            "SUCCEEDED" or
            "SUCCESS" or
            "CONFIRMED";
    }

    private static bool IsIncompleteInitiationReservation(ProviderSessionRecord providerSession)
    {
        if (!string.IsNullOrWhiteSpace(providerSession.ProviderSessionId))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(providerSession.RedirectUrl) ||
            !string.IsNullOrWhiteSpace(providerSession.QrPayload))
        {
            return false;
        }

        return Normalize(providerSession.SessionStatus) is "CREATED" or "PENDING" or "ACTIVE";
    }

    private static InitiateProviderPaymentResponse BuildProviderHandoffResponseFromRecord(
        ProviderSessionRecord providerSession,
        string selectedProviderCode,
        string providerProduct,
        Guid paymentAttemptId)
    {
        var handoffType = !string.IsNullOrWhiteSpace(providerSession.RedirectUrl)
            ? ProviderHandoffType.Redirect
            : ProviderHandoffType.QrDisplay;

        return new InitiateProviderPaymentResponse(
            paymentAttemptId,
            string.IsNullOrWhiteSpace(providerSession.ProviderCode)
                ? selectedProviderCode
                : providerSession.ProviderCode,
            string.IsNullOrWhiteSpace(providerSession.ProviderProduct)
                ? providerProduct
                : providerSession.ProviderProduct,
            providerSession.ProviderSessionId,
            providerSession.ProviderReference,
            providerSession.SessionStatus,
            new ProviderHandoffDto(
                handoffType,
                providerSession.RedirectUrl,
                null,
                null,
                providerSession.QrPayload,
                null,
                providerSession.ExpiresAtUtc,
                providerSession.QrImageUrl),
            providerSession.ExpiresAtUtc);
    }

    private static WebPayPaymentIntentError BuildProviderConfigurationError(
        Exception exception,
        CentralPmsResolvedParking parking,
        string paymentMethod,
        string selectedProviderCode,
        string? fallbackProviderCode,
        string? providerProduct,
        Guid correlationId,
        Guid? paymentAttemptId = null)
    {
        return new WebPayPaymentIntentError(
            502,
            "PAYMENT_PROVIDER_CONFIGURATION_ERROR",
            $"Payment provider handoff could not be created. selectedProviderCode={selectedProviderCode}; providerProduct={providerProduct ?? "unresolved"}; correlationId={correlationId}; detail={exception.Message}",
            true,
            correlationId,
            parking.ParkingSessionId,
            paymentAttemptId,
            PaymentMethod: paymentMethod,
            AmountMinorUnits: parking.NetPayableMinorUnits,
            Currency: parking.Currency,
            SiteName: WebPayDisplayNameSanitizer.ResolveSiteName(parking.SiteName),
            TicketReference: BlankToNull(parking.TicketReference),
            PlateNumber: BlankToNull(parking.PlateNumber),
            SelectedProviderCode: selectedProviderCode,
            FallbackProviderCode: fallbackProviderCode,
            ProviderProduct: providerProduct);
    }

    private async Task<ProviderRouteResolution> ApplyVerifiedTerminalFallbackAsync(
        ResolvePaymentProviderRouteResponse route,
        CentralPmsResolvedParking parking,
        string paymentMethod,
        long amountMinorUnits,
        string currency,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(route.SelectedProviderCode))
        {
            return ProviderRouteResolution.Success(route);
        }

        var previous = await _providerSessionRepository.FindLatestByParkingSessionIdAsync(
            parking.ParkingSessionId!.Value,
            cancellationToken);
        if (previous is null)
        {
            return ProviderRouteResolution.Success(route);
        }

        var isConclusivePreDispatchFailure = IsConclusivePreDispatchFailure(previous);
        var isVerifiedCreateRejection = IsVerifiedCreateRejectedNoOrder(previous);
        var previousWasConfiguredSecondary =
            !string.IsNullOrWhiteSpace(route.FallbackProviderCode) &&
            string.Equals(previous.ProviderCode, route.FallbackProviderCode, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(previous.FallbackProviderCode) ||
             string.Equals(previous.FallbackProviderCode, previous.ProviderCode, StringComparison.OrdinalIgnoreCase));
        if (!isConclusivePreDispatchFailure &&
            !isVerifiedCreateRejection &&
            !IsVerifiedTerminalNonCollectible(previous))
        {
            if (IsReusableProviderSession(previous))
            {
                // A persisted secondary handoff is not rediscoverable through the current primary
                // create-or-reuse call. Validate and reuse it directly. An ordinary primary handoff
                // must retain the established Central conflict/readback path so active-attempt
                // ownership and its structured resume response remain authoritative.
                return previousWasConfiguredSecondary
                    ? ProviderRouteResolution.Success(route, reusableProviderSession: previous)
                    : ProviderRouteResolution.Success(route);
            }

            return ProviderRouteResolution.Failure(BuildProviderReconciliationError(
                previous,
                parking,
                paymentMethod,
                amountMinorUnits,
                currency,
                correlationId));
        }

        var samePayableAndPolicy =
            previous.RoutingPolicyId == route.RoutingPolicyId &&
            previous.AmountMinorUnits == amountMinorUnits &&
            string.Equals(previous.CurrencyCode, currency, StringComparison.OrdinalIgnoreCase);
        if (!samePayableAndPolicy)
        {
            return ProviderRouteResolution.Success(route);
        }

        var previousMatchesCurrentPrimary =
            string.Equals(previous.ProviderCode, route.SelectedProviderCode, StringComparison.OrdinalIgnoreCase);
        var hasEligibleConfiguredFallback =
            route.IsFallbackEligible &&
            !string.IsNullOrWhiteSpace(route.FallbackProviderCode) &&
            !string.Equals(route.SelectedProviderCode, route.FallbackProviderCode, StringComparison.OrdinalIgnoreCase);
        if (!hasEligibleConfiguredFallback)
        {
            return (isVerifiedCreateRejection || isConclusivePreDispatchFailure) && previousMatchesCurrentPrimary
                ? ProviderRouteResolution.Failure(BuildRuntimeProviderUnavailableError(
                    parking,
                    paymentMethod,
                    previous.ProviderCode,
                    route.FallbackProviderCode,
                    previous.PaymentAttemptId,
                    correlationId))
                : ProviderRouteResolution.Success(route);
        }

        var previousWasConfiguredPrimary =
            previousMatchesCurrentPrimary &&
            string.Equals(previous.FallbackProviderCode, route.FallbackProviderCode, StringComparison.OrdinalIgnoreCase);
        if (!previousWasConfiguredPrimary)
        {
            return previousWasConfiguredSecondary
                ? ProviderRouteResolution.Failure(BuildProviderOrderExhaustedError(
                    previous,
                    parking,
                    paymentMethod,
                    amountMinorUnits,
                    currency,
                    correlationId))
                : ProviderRouteResolution.Success(route);
        }

        _logger.LogInformation(
            "Selecting the configured secondary provider after verified non-collectible evidence. ParkingSessionId {ParkingSessionId}, PreviousPaymentAttemptId {PreviousPaymentAttemptId}, PreviousProviderCode {PreviousProviderCode}, SelectedProviderCode {SelectedProviderCode}, RequiresGovernedReplacementAttempt {RequiresGovernedReplacementAttempt}, RoutingPolicyId {RoutingPolicyId}",
            parking.ParkingSessionId,
            previous.PaymentAttemptId,
            previous.ProviderCode,
            route.FallbackProviderCode,
            isVerifiedCreateRejection || isConclusivePreDispatchFailure,
            route.RoutingPolicyId);

        return ProviderRouteResolution.Success(route with
        {
            SelectedProviderCode = route.FallbackProviderCode,
            FallbackProviderCode = null,
            RoutingReason = isConclusivePreDispatchFailure
                ? "FALLBACK_PROVIDER_SELECTED_RUNTIME_PRE_DISPATCH_UNAVAILABLE"
                : isVerifiedCreateRejection
                    ? "FALLBACK_PROVIDER_SELECTED_CONFIRMED_CREATE_REJECTION"
                : "FALLBACK_PROVIDER_SELECTED_VERIFIED_NONCOLLECTIBLE",
            IsFallbackEligible = false
        }, isVerifiedCreateRejection || isConclusivePreDispatchFailure
            ? new DurableFallbackRecovery(previous)
            : null);
    }

    private ProviderRouteResolution ApplyConclusivePreDispatchFallback(
        ResolvePaymentProviderRouteResponse route,
        CentralPmsResolvedParking parking,
        string paymentMethod,
        long amountMinorUnits,
        string currency,
        Guid correlationId)
    {
        if (_preDispatchAvailabilityResolver is null || string.IsNullOrWhiteSpace(route.SelectedProviderCode))
        {
            return ProviderRouteResolution.Success(route);
        }

        var selectedAvailability = _preDispatchAvailabilityResolver.Resolve(
            route.SelectedProviderCode,
            paymentMethod);
        if (selectedAvailability.IsAvailable)
        {
            return ProviderRouteResolution.Success(route);
        }

        var hasConfiguredFallback = route.IsFallbackEligible &&
            !string.IsNullOrWhiteSpace(route.FallbackProviderCode) &&
            !string.Equals(route.SelectedProviderCode, route.FallbackProviderCode, StringComparison.OrdinalIgnoreCase);
        if (hasConfiguredFallback)
        {
            var fallbackAvailability = _preDispatchAvailabilityResolver.Resolve(
                route.FallbackProviderCode!,
                paymentMethod);
            if (fallbackAvailability.IsAvailable)
            {
                _logger.LogWarning(
                    "Selecting the configured secondary provider because the primary is conclusively unavailable before dispatch. PaymentMethod {PaymentMethod}, PrimaryProviderCode {PrimaryProviderCode}, SecondaryProviderCode {SecondaryProviderCode}, AvailabilityEvidenceCode {AvailabilityEvidenceCode}, RoutingPolicyId {RoutingPolicyId}, CorrelationId {CorrelationId}",
                    paymentMethod,
                    route.SelectedProviderCode,
                    route.FallbackProviderCode,
                    selectedAvailability.EvidenceCode,
                    route.RoutingPolicyId,
                    correlationId);

                return ProviderRouteResolution.Success(route with
                {
                    SelectedProviderCode = route.FallbackProviderCode,
                    FallbackProviderCode = null,
                    RoutingReason = "FALLBACK_PROVIDER_SELECTED_PRE_DISPATCH_UNAVAILABLE",
                    IsFallbackEligible = false
                });
            }

            _logger.LogWarning(
                "Both configured WebPay providers are conclusively unavailable before dispatch. PaymentMethod {PaymentMethod}, PrimaryProviderCode {PrimaryProviderCode}, PrimaryEvidenceCode {PrimaryEvidenceCode}, SecondaryProviderCode {SecondaryProviderCode}, SecondaryEvidenceCode {SecondaryEvidenceCode}, RoutingPolicyId {RoutingPolicyId}, CorrelationId {CorrelationId}",
                paymentMethod,
                route.SelectedProviderCode,
                selectedAvailability.EvidenceCode,
                route.FallbackProviderCode,
                fallbackAvailability.EvidenceCode,
                route.RoutingPolicyId,
                correlationId);
        }
        else
        {
            _logger.LogWarning(
                "The selected WebPay provider is conclusively unavailable before dispatch and no configured secondary is eligible. PaymentMethod {PaymentMethod}, ProviderCode {ProviderCode}, AvailabilityEvidenceCode {AvailabilityEvidenceCode}, RoutingPolicyId {RoutingPolicyId}, CorrelationId {CorrelationId}",
                paymentMethod,
                route.SelectedProviderCode,
                selectedAvailability.EvidenceCode,
                route.RoutingPolicyId,
                correlationId);
        }

        return ProviderRouteResolution.Failure(new WebPayPaymentIntentError(
            503,
            "PAYMENT_PROVIDER_UNAVAILABLE_BEFORE_DISPATCH",
            "No configured WebPay provider is currently available to accept a new payment order.",
            true,
            correlationId,
            parking.ParkingSessionId,
            PaymentMethod: paymentMethod,
            AmountMinorUnits: amountMinorUnits,
            Currency: currency,
            SiteName: WebPayDisplayNameSanitizer.ResolveSiteName(parking.SiteName),
            TicketReference: BlankToNull(parking.TicketReference),
            PlateNumber: BlankToNull(parking.PlateNumber),
            SelectedProviderCode: route.SelectedProviderCode,
            FallbackProviderCode: route.FallbackProviderCode));
    }

    private static WebPayPaymentIntentError BuildProviderReconciliationError(
        ProviderSessionRecord previous,
        CentralPmsResolvedParking parking,
        string paymentMethod,
        long amountMinorUnits,
        string currency,
        Guid correlationId) =>
        new(
            409,
            "PAYMENT_PROVIDER_HANDOFF_RECONCILIATION_REQUIRED",
            "A previous provider order may still be collectible. Refresh payment status before starting another provider order.",
            true,
            correlationId,
            parking.ParkingSessionId,
            previous.PaymentAttemptId,
            previous.SessionStatus,
            BuildResumableHandoff(previous),
            paymentMethod,
            amountMinorUnits,
            currency,
            WebPayDisplayNameSanitizer.ResolveSiteName(parking.SiteName),
            BlankToNull(parking.TicketReference),
            BlankToNull(parking.PlateNumber),
            previous.ProviderCode,
            previous.FallbackProviderCode,
            previous.ProviderProduct);

    private static WebPayPaymentIntentError BuildProviderOrderExhaustedError(
        ProviderSessionRecord previous,
        CentralPmsResolvedParking parking,
        string paymentMethod,
        long amountMinorUnits,
        string currency,
        Guid correlationId) =>
        new(
            503,
            "PAYMENT_PROVIDER_ORDER_EXHAUSTED",
            "The configured primary and secondary provider orders are terminal and non-collectible. No further automatic provider switch is permitted.",
            false,
            correlationId,
            parking.ParkingSessionId,
            previous.PaymentAttemptId,
            previous.SessionStatus,
            PaymentMethod: paymentMethod,
            AmountMinorUnits: amountMinorUnits,
            Currency: currency,
            SiteName: WebPayDisplayNameSanitizer.ResolveSiteName(parking.SiteName),
            TicketReference: BlankToNull(parking.TicketReference),
            PlateNumber: BlankToNull(parking.PlateNumber),
            SelectedProviderCode: previous.ProviderCode,
            FallbackProviderCode: previous.FallbackProviderCode,
            ProviderProduct: previous.ProviderProduct);

    private static bool IsVerifiedTerminalNonCollectible(ProviderSessionRecord session)
    {
        // AUB Instapay QR does not expose the documented close capability needed to prove
        // that a failed/expired-looking order can no longer collect. Keep it reconciliation-
        // owned so a late authenticated success remains possible.
        if (string.Equals(session.ProviderCode, ProviderCode.Aub, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(session.ProviderSessionId) &&
            string.Equals(session.DispatchState, "DISPATCH_CONFIRMED", StringComparison.Ordinal) &&
            Normalize(session.SessionStatus) is "FAILED" or "EXPIRED" or "CANCELLED";
    }

    private static bool IsReplacementAuthorizedByDurableEvidence(ProviderSessionRecord session) =>
        IsSafeCreateFailureForFallback(session) || IsVerifiedTerminalNonCollectible(session);

    private static bool IsSafeCreateFailureForFallback(ProviderSessionRecord session) =>
        IsConclusivePreDispatchFailure(session) || IsVerifiedCreateRejectedNoOrder(session);

    private static bool IsVerifiedCreateRejectedNoOrder(ProviderSessionRecord session)
    {
        if (!string.Equals(session.ProviderCode, ProviderCode.PayMongo, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(session.DispatchState, "DISPATCH_CONFIRMED", StringComparison.Ordinal) ||
            !string.Equals(Normalize(session.SessionStatus), "FAILED", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(session.ResponsePayloadJson);
            var root = document.RootElement;
            return root.TryGetProperty("failure_classification", out var classification) &&
                string.Equals(
                    classification.GetString(),
                    "VERIFIED_CREATE_REJECTED_NO_ORDER",
                    StringComparison.Ordinal) &&
                root.TryGetProperty("failure_evidence_code", out var failureEvidenceCode) &&
                string.Equals(
                    failureEvidenceCode.GetString(),
                    "PAYMONGO_CREATE_REJECTED_NO_ORDER",
                    StringComparison.Ordinal) &&
                root.TryGetProperty("provider_http_status", out var httpStatus) &&
                httpStatus.ValueKind == JsonValueKind.Number &&
                httpStatus.TryGetInt32(out var statusCode) &&
                statusCode == 401 &&
                root.TryGetProperty("provider_diagnostic_code", out var diagnosticCode) &&
                string.Equals(
                    diagnosticCode.GetString(),
                    "PAYMONGO_ERROR_ENVELOPE_VALID",
                    StringComparison.Ordinal) &&
                root.TryGetProperty("provider_reason_code", out var providerReasonCode) &&
                providerReasonCode.GetString() is
                    "api_key_not_found" or
                    "account_not_activated" or
                    "api_key_required" or
                    "authentication_invalid" or
                    "secret_key_required" &&
                root.TryGetProperty("provider_operation", out var providerOperation) &&
                string.Equals(providerOperation.GetString(), "CREATE", StringComparison.Ordinal) &&
                root.TryGetProperty("provider_failure_stage", out var failureStage) &&
                string.Equals(failureStage.GetString(), "CREATE_HTTP_RESPONSE", StringComparison.Ordinal) &&
                root.TryGetProperty("error_envelope_complete", out var completeEnvelope) &&
                completeEnvelope.ValueKind is JsonValueKind.True &&
                root.TryGetProperty("contradictory_order_evidence", out var contradictoryEvidence) &&
                contradictoryEvidence.ValueKind is JsonValueKind.False;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsConclusivePreDispatchFailure(ProviderSessionRecord session)
    {
        if (!string.Equals(session.DispatchState, "NOT_DISPATCHED", StringComparison.Ordinal) ||
            !string.Equals(Normalize(session.SessionStatus), "FAILED", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(session.ResponsePayloadJson);
            return document.RootElement.TryGetProperty("failure_classification", out var classification) &&
                string.Equals(
                    classification.GetString(),
                    "CONCLUSIVE_PRE_DISPATCH_UNAVAILABLE",
                    StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsUnsupportedWebPayRoute(string selectedProviderCode, string paymentMethod)
    {
        var provider = Normalize(selectedProviderCode);
        var method = Normalize(paymentMethod);
        return method == PaymentMethodCode.QrPh
            ? provider is not (ProviderCode.PayMongo or ProviderCode.Aub)
            : IsSupportedWebPayPaymentMethod(method) && provider != ProviderCode.PayMongo;
    }

    private static bool IsSupportedWebPayPaymentMethod(string paymentMethod)
    {
        return Normalize(paymentMethod) is PaymentMethodCode.QrPh
            or PaymentMethodCode.GCash
            or PaymentMethodCode.Maya
            or PaymentMethodCode.Card;
    }

    private static bool IsActivePaymentAttemptConflict(CentralPmsWebPayError? error)
    {
        return error?.StatusCode == 409 &&
            string.Equals(error.ErrorCode, ActivePaymentAttemptExists, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsActivePaymentAttemptConflictCode(string? errorCode)
    {
        return string.Equals(errorCode, ActivePaymentAttemptExists, StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildIdempotencyKey(Guid parkingSessionId, string paymentMethod, Guid correlationId)
    {
        return $"webpay:{parkingSessionId:N}:{Normalize(paymentMethod)}:{correlationId:N}";
    }

    private static string BuildRecoveryIdempotencyKey(Guid paymentAttemptId, Guid correlationId)
    {
        return $"webpay-recover-orphan:{paymentAttemptId:N}:{correlationId:N}";
    }

    private static string BuildFallbackFinalizationIdempotencyKey(Guid primaryPaymentAttemptId) =>
        $"webpay-provider-fallback-finalize:{primaryPaymentAttemptId:N}";

    private static string BuildFallbackAttemptIdempotencyKey(
        Guid primaryPaymentAttemptId,
        string secondaryProvider,
        string paymentMethod) =>
        $"webpay-provider-fallback:{primaryPaymentAttemptId:N}:{Normalize(secondaryProvider)}:{Normalize(paymentMethod)}";

    private static string BuildCustomerDisplayName() => "ExitPass Parking Fee";

    private static string BuildCustomerDescription(CentralPmsResolvedParking parking)
    {
        var parts = new List<string>();

        AddDisplayPart(parts, "Site", WebPayDisplayNameSanitizer.ResolveSiteName(parking.SiteName));

        return parts.Count == 0
            ? "ExitPass Parking Fee"
            : string.Join("  ", parts);
    }

    private Dictionary<string, string> BuildProviderMetadata(
        Guid paymentAttemptId,
        CentralPmsResolvedParking parking,
        string paymentMethod,
        ResolvePaymentProviderRouteResponse route,
        string providerProduct,
        Guid correlationId)
    {
        var metadata = new Dictionary<string, string>
        {
            ["payment_attempt_id"] = paymentAttemptId.ToString(),
            ["parking_session_id"] = parking.ParkingSessionId!.Value.ToString(),
            ["tariff_snapshot_id"] = parking.TariffSnapshotId!.Value.ToString(),
            ["payment_method"] = paymentMethod,
            ["requested_by"] = RequestedBy,
            ["correlation_id"] = correlationId.ToString(),
            ["selected_provider_code"] = route.SelectedProviderCode ?? string.Empty,
            ["provider_product"] = providerProduct,
            ["merchant_order_reference"] = BuildMerchantOrderReference(paymentAttemptId)
        };

        if (route.RoutingPolicyId.HasValue)
        {
            metadata["routing_policy_id"] = route.RoutingPolicyId.Value.ToString("D");
        }

        AddMetadata(metadata, "fallback_provider_code", route.FallbackProviderCode);
        var isAub = string.Equals(route.SelectedProviderCode, ProviderCode.Aub, StringComparison.OrdinalIgnoreCase);
        metadata["merchant_profile_code"] = isAub
            ? _providerBindingOptions.AubMerchantProfileCode
            : _providerBindingOptions.PayMongoMerchantProfileCode;
        metadata["provider_environment"] = isAub
            ? _providerBindingOptions.AubEnvironment
            : _providerBindingOptions.PayMongoEnvironment;
        if (isAub)
        {
            AddMetadata(metadata, "merchant_id", _providerBindingOptions.AubMerchantId);
        }

        AddMetadata(metadata, "site_name", WebPayDisplayNameSanitizer.ResolveSiteName(parking.SiteName));
        return metadata;
    }

    private static string BuildMerchantOrderReference(Guid paymentAttemptId) =>
        "EP" + paymentAttemptId.ToString("N")[..30];

    private static string BuildReturnUrl(
        string publicBaseUrl,
        string configuredPath,
        Guid paymentAttemptId,
        Guid correlationId,
        string result)
    {
        if (string.IsNullOrWhiteSpace(publicBaseUrl))
        {
            throw new InvalidOperationException("WEBPAY_PUBLIC_BASE_URL is required for PayMongo Checkout Session return URLs.");
        }

        var path = string.IsNullOrWhiteSpace(configuredPath)
            ? "/webpay/payment-return"
            : configuredPath.Trim();
        if (!path.StartsWith('/'))
        {
            path = "/" + path;
        }

        var builder = new UriBuilder(new Uri(new Uri(publicBaseUrl.TrimEnd('/') + "/", UriKind.Absolute), path.TrimStart('/')));

        var query = new List<string>
        {
            $"paymentAttemptId={Uri.EscapeDataString(paymentAttemptId.ToString())}",
            $"correlationId={Uri.EscapeDataString(correlationId.ToString())}",
            $"result={Uri.EscapeDataString(result)}"
        };

        builder.Query = string.Join("&", query);
        return builder.Uri.ToString();
    }

    private void LogReturnUrlDiagnostics(
        string successUrl,
        string cancelUrl,
        Guid correlationId)
    {
        var success = BuildReturnUrlLogParts(successUrl);
        var cancel = BuildReturnUrlLogParts(cancelUrl);

        _logger.LogInformation(
            "WebPay hosted checkout return URLs configured. PublicBaseUrlConfigured {PublicBaseUrlConfigured}, SuccessUrlHost {SuccessUrlHost}, SuccessUrlPath {SuccessUrlPath}, SuccessUrlQuery {SuccessUrlQuery}, CancelUrlHost {CancelUrlHost}, CancelUrlPath {CancelUrlPath}, CancelUrlQuery {CancelUrlQuery}, CorrelationId {CorrelationId}",
            !string.IsNullOrWhiteSpace(_returnUrlOptions.PublicBaseUrl),
            success.Host,
            success.Path,
            success.Query,
            cancel.Host,
            cancel.Path,
            cancel.Query,
            correlationId);
    }

    private static ReturnUrlLogParts BuildReturnUrlLogParts(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var absolute))
        {
            return new ReturnUrlLogParts(
                absolute.Host,
                absolute.AbsolutePath,
                absolute.Query);
        }

        if (Uri.TryCreate(url, UriKind.Relative, out var relative))
        {
            var raw = relative.ToString();
            var queryStart = raw.IndexOf('?', StringComparison.Ordinal);
            return queryStart < 0
                ? new ReturnUrlLogParts("<relative>", raw, string.Empty)
                : new ReturnUrlLogParts("<relative>", raw[..queryStart], raw[queryStart..]);
        }

        return new ReturnUrlLogParts("<invalid>", "<invalid>", string.Empty);
    }

    private static void AddDisplayPart(List<string> parts, string label, string? value)
    {
        var normalized = BlankToNull(value);
        if (normalized is not null)
        {
            parts.Add($"{label}: {normalized}");
        }
    }

    private static void AddMetadata(Dictionary<string, string> metadata, string key, string? value)
    {
        var normalized = BlankToNull(value);
        if (normalized is not null)
        {
            metadata[key] = normalized;
        }
    }

    private static string? ResolveCentralPmsPaymentProviderRail(string selectedProviderCode, string paymentMethod)
    {
        var provider = Normalize(selectedProviderCode);
        var method = Normalize(paymentMethod);

        // Central PMS accepts concrete payment provider rail codes. WebPay paymentMethod remains
        // the customer-selected method and must not be sent as the provider code.
        return (provider, method) switch
        {
            (ProviderCode.PayMongo, PaymentMethodCode.QrPh) => "PAYMONGO_CHECKOUT_SESSION",
            (ProviderCode.PayMongo, PaymentMethodCode.GCash) => "PAYMONGO_CHECKOUT_SESSION",
            (ProviderCode.PayMongo, PaymentMethodCode.Maya) => "PAYMONGO_CHECKOUT_SESSION",
            (ProviderCode.PayMongo, PaymentMethodCode.Card) => "PAYMONGO_CHECKOUT_SESSION",
            (ProviderCode.Aub, PaymentMethodCode.QrPh) => "AUB_QRPH",
            _ => null
        };
    }

    private static string Normalize(string value)
    {
        return value.Trim().ToUpperInvariant();
    }

    private static string? BlankToNull(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string MapPaymentStatusForDisplay(string? status)
    {
        return Normalize(status ?? PendingProviderStatus) switch
        {
            "REQUESTED" or "PENDING" or "PENDING_PROVIDER" or "ACTIVE" => "Pending Payment",
            "CONFIRMED" or "PAID" or "FINALIZED" or "SUCCEEDED" or "SUCCESS" => "Paid",
            "FAILED" or "CANCELLED" or "DECLINED" => "Failed",
            "EXPIRED" => "Expired",
            _ => PendingProviderStatus
        };
    }

    private sealed record PaymentAttemptResolution(
        CentralPmsPaymentAttempt? Attempt,
        CentralPmsResolvedParking? Parking,
        WebPayPaymentIntentError? Error)
    {
        public static PaymentAttemptResolution Success(
            CentralPmsPaymentAttempt attempt,
            CentralPmsResolvedParking parking)
        {
            return new PaymentAttemptResolution(attempt, parking, null);
        }

        public static PaymentAttemptResolution Failure(WebPayPaymentIntentError error)
        {
            return new PaymentAttemptResolution(null, null, error);
        }
    }

    private sealed record StatutoryReadinessValidation(
        CentralPmsStatutoryDiscountDecision? Decision,
        WebPayPaymentIntentError? Error)
    {
        public static StatutoryReadinessValidation Success(CentralPmsStatutoryDiscountDecision? decision) =>
            new(decision, null);

        public static StatutoryReadinessValidation Failure(WebPayPaymentIntentError error) =>
            new(null, error);
    }

    private sealed record ProviderRouteResolution(
        ResolvePaymentProviderRouteResponse? Route,
        WebPayPaymentIntentError? Error,
        DurableFallbackRecovery? FallbackRecovery,
        ProviderSessionRecord? ReusableProviderSession)
    {
        public static ProviderRouteResolution Success(
            ResolvePaymentProviderRouteResponse route,
            DurableFallbackRecovery? fallbackRecovery = null,
            ProviderSessionRecord? reusableProviderSession = null) =>
            new(route, null, fallbackRecovery, reusableProviderSession);

        public static ProviderRouteResolution Failure(WebPayPaymentIntentError error) =>
            new(null, error, null, null);
    }

    private sealed record DurableFallbackRecovery(ProviderSessionRecord PrimaryProviderSession);

    private sealed record FallbackParkingResolution(
        CentralPmsResolvedParking? Parking,
        WebPayPaymentIntentError? Error)
    {
        public static FallbackParkingResolution Success(CentralPmsResolvedParking parking) =>
            new(parking, null);

        public static FallbackParkingResolution Failure(WebPayPaymentIntentError error) =>
            new(null, error);
    }

    private sealed record ReturnUrlLogParts(string Host, string Path, string Query);
}
