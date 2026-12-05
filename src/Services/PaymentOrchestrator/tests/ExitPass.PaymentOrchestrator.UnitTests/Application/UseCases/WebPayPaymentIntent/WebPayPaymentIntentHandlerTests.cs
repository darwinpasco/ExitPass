using System.Net;
using System.Text;
using System.Text.Json;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Integrations;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Persistence;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Providers;
using ExitPass.PaymentOrchestrator.Application.UseCases.InitiateProviderPayment;
using ExitPass.PaymentOrchestrator.Application.UseCases.WebPayPaymentIntents;
using ExitPass.PaymentOrchestrator.Contracts.Internal;
using ExitPass.PaymentOrchestrator.Contracts.Payments;
using ExitPass.PaymentOrchestrator.Contracts.Providers;
using ExitPass.PaymentOrchestrator.Contracts.Routing;
using ExitPass.PaymentOrchestrator.Contracts.WebPay;
using ExitPass.PaymentOrchestrator.Infrastructure.Integrations;
using ExitPass.PaymentOrchestrator.Infrastructure.Providers.PayMongo;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace ExitPass.PaymentOrchestrator.UnitTests.Application.UseCases.WebPayPaymentIntent;

/// <summary>
/// Unit tests for <see cref="WebPayPaymentIntentHandler"/>.
/// </summary>
public sealed class WebPayPaymentIntentHandlerTests
{
    private const string GuidPattern = "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}";

    private static readonly Guid SiteGroupId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid SiteId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid CorrelationId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid ParkingSessionId = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid TariffSnapshotId = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly Guid PaymentAttemptId = Guid.Parse("66666666-6666-6666-6666-666666666666");

    /// <summary>
    /// Verifies WebPay provider routing is normalized into Central PMS payment provider rails.
    /// </summary>
    /// <param name="selectedProvider">The provider selected by routing policy.</param>
    /// <param name="paymentMethod">The customer-selected payment method.</param>
    /// <param name="expectedCentralPmsProvider">The Central PMS provider rail code.</param>
    [Theory]
    [InlineData("PAYMONGO", "QRPH", "PAYMONGO_CHECKOUT_SESSION")]
    [InlineData("PAYMONGO", "GCASH", "PAYMONGO_CHECKOUT_SESSION")]
    [InlineData("PAYMONGO", "MAYA", "PAYMONGO_CHECKOUT_SESSION")]
    [InlineData("PAYMONGO", "CARD", "PAYMONGO_CHECKOUT_SESSION")]
    [InlineData("AUB", "QRPH", "AUB_QRPH")]
    public async Task WebPayPaymentIntent_WhenRouteIsSupported_SendsCentralPmsProviderRailAndPaymentMethod(
        string selectedProvider,
        string paymentMethod,
        string expectedCentralPmsProvider)
    {
        var fixture = CreateFixture(paymentMethod, selectedProvider, null);

        var result = await fixture.Sut.HandleAsync(DefaultRequest(paymentMethod), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(expectedCentralPmsProvider, fixture.CapturedPaymentProvider);
        Assert.Equal(paymentMethod, fixture.CapturedPaymentMethod);
        Assert.NotEqual(paymentMethod, fixture.CapturedPaymentProvider);
    }

    [Fact]
    public async Task WebPayPaymentIntent_CarriesTrimmedInvoiceCustomerInformationWithoutChangingAmount()
    {
        var fixture = CreateFixture("GCASH", "PAYMONGO", null);
        var request = DefaultRequest("GCASH");
        request.InvoiceCustomerInformation = new WebPayInvoiceCustomerInformation
        {
            CustomerName = "  Juan Dela Cruz  ",
            Address = "  100 Sample Street  ",
            Tin = "  123-456-789  ",
            BusinessStyle = "  Sample Trading  "
        };

        var result = await fixture.Sut.HandleAsync(request, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal("Juan Dela Cruz", fixture.CentralPms.CapturedInvoiceCustomerInformation?.CustomerName);
        Assert.Equal("100 Sample Street", fixture.CentralPms.CapturedInvoiceCustomerInformation?.Address);
        Assert.Equal("123-456-789", fixture.CentralPms.CapturedInvoiceCustomerInformation?.Tin);
        Assert.Equal("Sample Trading", fixture.CentralPms.CapturedInvoiceCustomerInformation?.BusinessStyle);
        Assert.Equal(12500, result.Response?.AmountMinorUnits);
    }

    /// <summary>
    /// Verifies WebPay customer-facing methods route through PayMongo from the DB-backed policy result.
    /// </summary>
    [Theory]
    [InlineData("QRPH")]
    [InlineData("GCASH")]
    [InlineData("MAYA")]
    [InlineData("CARD")]
    public async Task WebPayPaymentIntent_WhenAllowedMethodRequested_SelectsPayMongoFromRoutingPolicy(string paymentMethod)
    {
        var fixture = CreateFixture(paymentMethod, "PAYMONGO", null);

        var result = await fixture.Sut.HandleAsync(DefaultRequest(paymentMethod), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal("PAYMONGO", result.Response!.SelectedProviderCode);
        Assert.Null(result.Response.FallbackProviderCode);
        Assert.Equal(paymentMethod, fixture.CapturedRouteRequest!.PaymentMethod);
        Assert.Equal("PAYMONGO_CHECKOUT_SESSION", fixture.CapturedPaymentProvider);
        Assert.Equal(paymentMethod, fixture.CapturedPaymentMethod);
        Assert.Equal("PAYMONGO_CHECKOUT_SESSION", fixture.CapturedInitiateRequest!.ProviderProduct);
        Assert.Equal(paymentMethod, fixture.CapturedInitiateRequest.PaymentMethod);
    }

    /// <summary>
    /// Verifies AUB is an approved WebPay-only QRPh route and retains provider binding.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenQrphRouteSelectsAub_CreatesAubQrphHandoff()
    {
        var fixture = CreateFixture("QRPH", "AUB", "PAYMONGO");

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal("AUB", result.Response!.SelectedProviderCode);
        Assert.Equal("PAYMONGO", result.Response.FallbackProviderCode);
        Assert.Equal("QRPH", fixture.CapturedRouteRequest!.PaymentMethod);
        Assert.True(fixture.CreatePaymentAttemptWasCalled);
        Assert.Equal("AUB_QRPH", fixture.CapturedPaymentProvider);
        Assert.Equal(ProviderProductCode.AubQrPh, fixture.CapturedInitiateRequest!.ProviderProduct);
        Assert.Equal("AUB_DEV", fixture.CapturedInitiateRequest.Metadata["merchant_profile_code"]);
        Assert.Equal("TEST", fixture.CapturedInitiateRequest.Metadata["provider_environment"]);
        Assert.Equal(32, fixture.CapturedInitiateRequest.Metadata["merchant_order_reference"].Length);
    }

    [Theory]
    [InlineData("PAYMONGO", "AUB", "PAYMONGO", "AUB", "AUB_QRPH")]
    [InlineData("AUB", "PAYMONGO", "AUB", "PAYMONGO", "PAYMONGO_CHECKOUT_SESSION")]
    public async Task WebPayPaymentIntent_WhenPrimaryIsConclusiveUnavailableBeforeDispatch_SelectsConfiguredSecondary(
        string primary,
        string secondary,
        string unavailableProvider,
        string expectedSelected,
        string expectedProduct)
    {
        var availability = new FakePreDispatchAvailabilityResolver();
        availability.SetUnavailable(unavailableProvider, "PROVIDER_DISABLED_FOR_TEST");
        var fixture = CreateFixture(
            "QRPH",
            primary,
            secondary,
            preDispatchAvailabilityResolver: availability);

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(expectedSelected, result.Response!.SelectedProviderCode);
        Assert.Null(result.Response.FallbackProviderCode);
        Assert.Equal("FALLBACK_PROVIDER_SELECTED_PRE_DISPATCH_UNAVAILABLE", result.Response.RoutingReason);
        Assert.Equal(expectedProduct, fixture.CapturedInitiateRequest!.ProviderProduct);
        Assert.Equal(1, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(1, fixture.Handoff.InitiateCallCount);
    }

    [Fact]
    public async Task WebPayPaymentIntent_WhenBothProvidersAreConclusiveUnavailableBeforeDispatch_CreatesNoAttemptOrProviderOrder()
    {
        var availability = new FakePreDispatchAvailabilityResolver();
        availability.SetUnavailable("PAYMONGO", "PAYMONGO_DISABLED_FOR_TEST");
        availability.SetUnavailable("AUB", "AUB_DISABLED_FOR_TEST");
        var fixture = CreateFixture(
            "QRPH",
            "PAYMONGO",
            "AUB",
            preDispatchAvailabilityResolver: availability);

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(503, result.Error!.StatusCode);
        Assert.Equal("PAYMENT_PROVIDER_UNAVAILABLE_BEFORE_DISPATCH", result.Error.ErrorCode);
        Assert.False(fixture.CreatePaymentAttemptWasCalled);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    [Theory]
    [InlineData("PAYMONGO", "AUB", "AUB_QRPH", "AUB_QRPH")]
    [InlineData("AUB", "PAYMONGO", "PAYMONGO_CHECKOUT_SESSION", "PAYMONGO_CHECKOUT_SESSION")]
    public async Task WebPayPaymentIntent_WhenEnabledPrimaryFailsConclusivelyBeforeDispatch_CreatesSecondaryOrderOnce(
        string primary,
        string secondary,
        string expectedCentralRail,
        string expectedProduct)
    {
        var fixture = CreateFixture("QRPH", primary, secondary);
        var replacementAttemptId = Guid.Parse("88888888-8888-8888-8888-888888888888");
        fixture.CentralPms.EnqueueCreateAttemptResult(CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Success(
            new CentralPmsPaymentAttempt(PaymentAttemptId, "REQUESTED", ResolveExpectedRail(primary), false)));
        fixture.CentralPms.EnqueueCreateAttemptResult(CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Success(
            new CentralPmsPaymentAttempt(replacementAttemptId, "REQUESTED", expectedCentralRail, false)));
        fixture.Handoff.EnqueueException(new ProviderSessionInitiationPendingException(
            "PAYMENT_PROVIDER_UNAVAILABLE",
            "The selected payment provider is unavailable before dispatch.",
            retryable: true,
            PaymentAttemptId,
            "FAILED",
            ProviderPaymentInitiationFailureClassification.ConclusivePreDispatchUnavailable));

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(secondary, result.Response!.SelectedProviderCode);
        Assert.Equal("FALLBACK_PROVIDER_SELECTED_RUNTIME_PRE_DISPATCH_UNAVAILABLE", result.Response.RoutingReason);
        Assert.Equal(replacementAttemptId, result.Response.PaymentAttemptId);
        Assert.Equal(2, fixture.Handoff.InitiateCallCount);
        Assert.Equal(new[] { primary, secondary }, fixture.Handoff.CapturedRequests.Select(item => item.ProviderCode));
        Assert.Equal(expectedProduct, fixture.Handoff.CapturedRequests[1].ProviderProduct);
        Assert.Equal(new[] { ResolveExpectedRail(primary), expectedCentralRail }, fixture.CentralPms.CapturedPaymentProviders);
        Assert.Equal(1, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(PaymentAttemptId, fixture.CentralPms.FinalizedPaymentAttemptId);
    }

    [Theory]
    [InlineData("api_key_not_found")]
    [InlineData("account_not_activated")]
    [InlineData("api_key_required")]
    [InlineData("authentication_invalid")]
    [InlineData("secret_key_required")]
    public async Task WebPayPaymentIntent_WhenPayMongoConfirmsCreateRejectedWithoutOrder_CreatesAubOrderOnce(
        string reasonCode)
    {
        var providerFailure = await CapturePayMongoCreateFailureAsync(
            $$"""{ "errors": [ { "code": "{{reasonCode}}" } ] }""");
        Assert.Equal(
            ProviderPaymentInitiationFailureClassification.VerifiedCreateRejectedNoOrder,
            providerFailure.Classification);

        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        var replacementAttemptId = Guid.Parse("88888888-8888-8888-8888-888888888888");
        fixture.CentralPms.EnqueueCreateAttemptResult(CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Success(
            new CentralPmsPaymentAttempt(PaymentAttemptId, "REQUESTED", "PAYMONGO_CHECKOUT_SESSION", false)));
        fixture.CentralPms.EnqueueCreateAttemptResult(CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Success(
            new CentralPmsPaymentAttempt(replacementAttemptId, "REQUESTED", "AUB_QRPH", false)));
        fixture.Handoff.EnqueueException(new ProviderSessionInitiationPendingException(
            "PAYMENT_PROVIDER_CREATE_REJECTED_NO_ORDER",
            "The provider rejected the create request without creating an order.",
            retryable: false,
            PaymentAttemptId,
            "FAILED",
            providerFailure.Classification));
        fixture.ProviderSessions.EnqueueLatestProviderSessionByParking(null);
        fixture.ProviderSessions.EnqueueLatestProviderSessionByParking(null);
        fixture.ProviderSessions.EnqueueLatestProviderSessionByParking(
            VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB", reasonCode) with
            {
                PaymentAttemptId = PaymentAttemptId
            });

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal("AUB", result.Response!.SelectedProviderCode);
        Assert.Equal("FALLBACK_PROVIDER_SELECTED_CONFIRMED_CREATE_REJECTION", result.Response.RoutingReason);
        Assert.Equal(replacementAttemptId, result.Response.PaymentAttemptId);
        Assert.Equal(2, fixture.Handoff.InitiateCallCount);
        Assert.Equal(new[] { "PAYMONGO", "AUB" }, fixture.Handoff.CapturedRequests.Select(item => item.ProviderCode));
        Assert.Equal(PaymentAttemptId, fixture.Handoff.CapturedRequests[0].PaymentAttemptId);
        Assert.Equal(replacementAttemptId, fixture.Handoff.CapturedRequests[1].PaymentAttemptId);
        Assert.Equal(1, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(PaymentAttemptId, fixture.CentralPms.FinalizedPaymentAttemptId);
        Assert.Equal(2, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(new[] { "PAYMONGO_CHECKOUT_SESSION", "AUB_QRPH" }, fixture.CentralPms.CapturedPaymentProviders);
    }

    [Fact]
    public async Task WebPayPaymentIntent_OrdinaryCentralJsonEffectiveSnapshot_PersistsEvidenceAndFallsBackToAubOnce()
    {
        var mappedParking = await MapOrdinaryCentralResponseAsync();
        Assert.False(mappedParking.StatutoryDiscountApplied);
        Assert.Equal(TariffSnapshotId, mappedParking.EffectiveTariffSnapshotId);

        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        var replacementAttemptId = Guid.Parse("87878787-8787-4787-8787-878787878787");
        fixture.CentralPms.ResolveResult =
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(mappedParking);
        var initialStatus = Assert.IsType<CentralPmsWebPayPaymentAttemptStatus>(
            fixture.CentralPms.PaymentAttemptStatusResult.Value);
        fixture.CentralPms.PaymentAttemptStatusResult =
            CentralPmsWebPayResult<CentralPmsWebPayPaymentAttemptStatus>.Success(
                initialStatus with
                {
                    TicketReference = mappedParking.TicketReference,
                    PlateNumber = mappedParking.PlateNumber
                });
        fixture.CentralPms.EnqueueCreateAttemptResult(
            CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Success(
                new CentralPmsPaymentAttempt(
                    PaymentAttemptId,
                    "REQUESTED",
                    ProviderProductCode.PayMongoCheckoutSession,
                    WasReused: false)));
        fixture.CentralPms.EnqueueCreateAttemptResult(
            CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Success(
                new CentralPmsPaymentAttempt(
                    replacementAttemptId,
                    "REQUESTED",
                    ProviderProductCode.AubQrPh,
                    WasReused: false)));
        fixture.Handoff.OnInitiate = request =>
        {
            if (!string.Equals(request.ProviderCode, ProviderCode.PayMongo, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var persisted = VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
            {
                PaymentAttemptId = request.PaymentAttemptId,
                AmountMinorUnits = request.AmountMinor,
                CurrencyCode = request.Currency,
                ParkingSessionId = mappedParking.ParkingSessionId,
                RequestPayloadJson = JsonSerializer.Serialize(request)
            };
            fixture.ProviderSessions.LatestProviderSessionByParking = persisted;
            fixture.ProviderSessions.LatestProviderSessionByPaymentAttempt = persisted;
        };
        fixture.Handoff.EnqueueException(new ProviderSessionInitiationPendingException(
            "PAYMENT_PROVIDER_CREATE_REJECTED_NO_ORDER",
            "The provider rejected the create request without creating an order.",
            retryable: false,
            PaymentAttemptId,
            "FAILED",
            ProviderPaymentInitiationFailureClassification.VerifiedCreateRejectedNoOrder));

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        var persistedProviderSession = Assert.IsType<ProviderSessionRecord>(
            fixture.ProviderSessions.LatestProviderSessionByPaymentAttempt);
        var persistedRequest = JsonSerializer.Deserialize<InitiateProviderPaymentRequest>(
            persistedProviderSession.RequestPayloadJson);
        var persistedTerms = Assert.IsType<ProviderPaymentCommercialTerms>(
            persistedRequest?.OriginalCommercialTerms);
        Assert.Equal(persistedProviderSession.PaymentAttemptId, persistedRequest!.PaymentAttemptId);
        Assert.Equal(persistedProviderSession.ProviderCode, persistedRequest.ProviderCode);
        Assert.Equal(persistedProviderSession.ProviderProduct, persistedRequest.ProviderProduct);
        Assert.Equal(persistedProviderSession.ParkingSessionId, persistedTerms.ParkingSessionId);
        Assert.Equal(persistedProviderSession.AmountMinorUnits, persistedTerms.NetPayableMinorUnits);
        Assert.Equal(persistedProviderSession.CurrencyCode, persistedTerms.Currency);
        Assert.Equal(persistedRequest.AmountMinor, persistedTerms.NetPayableMinorUnits);
        Assert.Equal(persistedRequest.Currency, persistedTerms.Currency);
        Assert.Equal(1, persistedTerms.SchemaVersion);
        Assert.Equal(persistedTerms.TariffSnapshotId, persistedTerms.EffectiveTariffSnapshotId);
        Assert.False(persistedTerms.StatutoryDiscountApplied);
        Assert.Null(persistedTerms.StatutoryDiscountValidationId);
        Assert.Null(persistedTerms.StatutoryDiscountApplicationId);
        Assert.Null(persistedTerms.StatutoryDiscountDecisionCommandId);
        Assert.Null(persistedTerms.OriginalTariffSnapshotId);
        Assert.Null(persistedTerms.AppliedTariffSnapshotId);
        Assert.True(string.IsNullOrWhiteSpace(persistedTerms.PolicyResolutionBasis));
        Assert.Null(persistedTerms.StatutoryDiscountPolicyReferenceId);
        Assert.True(string.IsNullOrWhiteSpace(persistedTerms.BenefitType));
        Assert.True(string.IsNullOrWhiteSpace(persistedTerms.StatutoryDiscountEntitlementType));
        Assert.Null(persistedTerms.StatutoryDiscountAmountMinorUnits);
        Assert.Null(persistedTerms.StatutoryDiscountFinalPayableMinorUnits);
        Assert.Null(persistedTerms.StatutoryDiscountDecisionTimestamp);
        Assert.True(
            result.Succeeded,
            $"{result.Error?.ErrorCode}: {result.Error?.Message}");
        Assert.Equal(replacementAttemptId, result.Response!.PaymentAttemptId);
        Assert.Equal("AUB", result.Response.SelectedProviderCode);
        Assert.Equal(2, fixture.Handoff.InitiateCallCount);
        Assert.Single(
            fixture.Handoff.CapturedRequests,
            request => string.Equals(request.ProviderCode, "AUB", StringComparison.Ordinal));
        Assert.Equal(1, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.NotNull(persistedRequest?.OriginalCommercialTerms);
        Assert.False(persistedRequest!.OriginalCommercialTerms!.StatutoryDiscountApplied);
        Assert.Equal(TariffSnapshotId, persistedRequest.OriginalCommercialTerms.EffectiveTariffSnapshotId);
        Assert.Null(persistedRequest.OriginalCommercialTerms.OriginalTariffSnapshotId);
        Assert.Null(persistedRequest.OriginalCommercialTerms.AppliedTariffSnapshotId);
    }

    [Fact]
    public async Task WebPayPaymentIntent_WhenConfirmedCreateRejectionCannotBeReadBack_CreatesNoSecondaryOrder()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        fixture.Handoff.EnqueueException(new ProviderSessionInitiationPendingException(
            "PAYMENT_PROVIDER_CREATE_REJECTED_NO_ORDER",
            "The provider rejected the create request without creating an order.",
            retryable: false,
            PaymentAttemptId,
            "FAILED",
            ProviderPaymentInitiationFailureClassification.VerifiedCreateRejectedNoOrder));

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(409, result.Error!.StatusCode);
        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_RECONCILIATION_REQUIRED", result.Error.ErrorCode);
        Assert.Single(fixture.Handoff.CapturedRequests);
        Assert.Equal("PAYMONGO", fixture.Handoff.CapturedRequests[0].ProviderCode);
        Assert.Equal(0, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(1, fixture.CentralPms.CreatePaymentAttemptCallCount);
    }

    [Fact]
    public async Task WebPayPaymentIntent_WhenConfirmedCreateRejectionReadbackBelongsToAnotherAttempt_CreatesNoSecondaryOrder()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        fixture.Handoff.EnqueueException(new ProviderSessionInitiationPendingException(
            "PAYMENT_PROVIDER_CREATE_REJECTED_NO_ORDER",
            "The provider rejected the create request without creating an order.",
            retryable: false,
            PaymentAttemptId,
            "FAILED",
            ProviderPaymentInitiationFailureClassification.VerifiedCreateRejectedNoOrder));
        fixture.ProviderSessions.EnqueueLatestProviderSessionByParking(null);
        fixture.ProviderSessions.EnqueueLatestProviderSessionByParking(null);
        fixture.ProviderSessions.EnqueueLatestProviderSessionByParking(
            VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB"));

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(409, result.Error!.StatusCode);
        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_RECONCILIATION_REQUIRED", result.Error.ErrorCode);
        Assert.Single(fixture.Handoff.CapturedRequests);
        Assert.Equal(0, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(1, fixture.CentralPms.CreatePaymentAttemptCallCount);
    }

    [Theory]
    [MemberData(nameof(InvalidPayMongoNoOrderEvidenceResponses))]
    public async Task WebPayPaymentIntent_WhenPayMongoNoOrderEvidenceIsInvalid_CreatesNoSecondaryOrder(
        string responseJson,
        string expectedDiagnosticCode)
    {
        var providerFailure = await CapturePayMongoCreateFailureAsync(responseJson);
        Assert.Equal(
            ProviderPaymentInitiationFailureClassification.SecurityOrConfiguration,
            providerFailure.Classification);
        Assert.Equal(expectedDiagnosticCode, providerFailure.ProviderDiagnosticCode);

        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        fixture.Handoff.EnqueueException(new ProviderSessionInitiationPendingException(
            "PAYMENT_PROVIDER_HANDOFF_REJECTED",
            "The provider rejected the create request or its configuration could not be verified.",
            retryable: false,
            PaymentAttemptId,
            "DISPATCHING",
            providerFailure.Classification));

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(409, result.Error!.StatusCode);
        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_REJECTED", result.Error.ErrorCode);
        Assert.Equal("PAYMONGO", result.Error.SelectedProviderCode);
        Assert.Equal("AUB", result.Error.FallbackProviderCode);
        Assert.Single(fixture.Handoff.CapturedRequests);
        Assert.Equal("PAYMONGO", fixture.Handoff.CapturedRequests[0].ProviderCode);
        Assert.Equal(0, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(1, fixture.CentralPms.CreatePaymentAttemptCallCount);
    }

    [Fact]
    public async Task WebPayPaymentIntent_WhenPayMongoConfirmsCreateRejectedAndAubIsDisabled_CreatesNoSecondaryOrder()
    {
        var availability = new FakePreDispatchAvailabilityResolver();
        availability.SetUnavailable("AUB", "AUB_DISABLED_FOR_TEST");
        var fixture = CreateFixture(
            "QRPH",
            "PAYMONGO",
            "AUB",
            preDispatchAvailabilityResolver: availability);
        fixture.Handoff.EnqueueException(new ProviderSessionInitiationPendingException(
            "PAYMENT_PROVIDER_CREATE_REJECTED_NO_ORDER",
            "The provider rejected the create request without creating an order.",
            retryable: false,
            PaymentAttemptId,
            "FAILED",
            ProviderPaymentInitiationFailureClassification.VerifiedCreateRejectedNoOrder));
        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(503, result.Error!.StatusCode);
        Assert.Equal("PAYMENT_PROVIDER_UNAVAILABLE_BEFORE_DISPATCH", result.Error.ErrorCode);
        Assert.Equal("PAYMONGO", result.Error.SelectedProviderCode);
        Assert.Equal("AUB", result.Error.FallbackProviderCode);
        Assert.Single(fixture.Handoff.CapturedRequests);
        Assert.Equal("PAYMONGO", fixture.Handoff.CapturedRequests[0].ProviderCode);
        Assert.Equal(0, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(1, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(
            new[] { (ProviderCode: "PAYMONGO", PaymentMethod: "QRPH"), (ProviderCode: "AUB", PaymentMethod: "QRPH") },
            availability.CapturedRequests);
    }

    [Fact]
    public async Task WebPayPaymentIntent_WhenAubPrimaryFailsConclusivelyAndPayMongoFallbackIsDisabled_CreatesNoSecondaryOrder()
    {
        var availability = new FakePreDispatchAvailabilityResolver();
        availability.SetUnavailable("PAYMONGO", "PAYMONGO_DISABLED_FOR_TEST");
        var fixture = CreateFixture(
            "QRPH",
            "AUB",
            "PAYMONGO",
            preDispatchAvailabilityResolver: availability);
        fixture.Handoff.EnqueueException(new ProviderSessionInitiationPendingException(
            "PAYMENT_PROVIDER_UNAVAILABLE",
            "The selected payment provider is unavailable before dispatch.",
            retryable: true,
            PaymentAttemptId,
            "FAILED",
            ProviderPaymentInitiationFailureClassification.ConclusivePreDispatchUnavailable));

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(503, result.Error!.StatusCode);
        Assert.Equal("PAYMENT_PROVIDER_UNAVAILABLE_BEFORE_DISPATCH", result.Error.ErrorCode);
        Assert.Equal("AUB", result.Error.SelectedProviderCode);
        Assert.Equal("PAYMONGO", result.Error.FallbackProviderCode);
        Assert.Single(fixture.Handoff.CapturedRequests);
        Assert.Equal("AUB", fixture.Handoff.CapturedRequests[0].ProviderCode);
        Assert.Equal(1, fixture.Handoff.InitiateCallCount);
        Assert.Equal(0, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(1, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Single(fixture.CentralPms.CapturedPaymentProviders);
        Assert.Equal("AUB_QRPH", fixture.CentralPms.CapturedPaymentProviders[0]);
        Assert.Equal(
            new[] { (ProviderCode: "AUB", PaymentMethod: "QRPH"), (ProviderCode: "PAYMONGO", PaymentMethod: "QRPH") },
            availability.CapturedRequests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("AUB")]
    public async Task WebPayPaymentIntent_OnRestartWithVerifiedRejectionAndNoEligibleFallback_CreatesNoNewAttempt(
        string? configuredFallback)
    {
        var fixture = CreateFixture(
            "QRPH",
            "PAYMONGO",
            configuredFallback,
            isFallbackEligible: false);
        fixture.ProviderSessions.LatestProviderSessionByParking =
            VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
            {
                PaymentAttemptId = PaymentAttemptId
            };

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(503, result.Error!.StatusCode);
        Assert.Equal("PAYMENT_PROVIDER_UNAVAILABLE_BEFORE_DISPATCH", result.Error.ErrorCode);
        Assert.Equal("PAYMONGO", result.Error.SelectedProviderCode);
        Assert.Equal(configuredFallback, result.Error.FallbackProviderCode);
        Assert.Equal(PaymentAttemptId, result.Error.PaymentAttemptId);
        Assert.Equal(0, fixture.CentralPms.GetPaymentAttemptStatusCallCount);
        Assert.Equal(0, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(0, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    [Fact]
    public async Task WebPayPaymentIntent_OnRestartWithVerifiedRejectionAndUnavailableFallback_CreatesNoNewAttempt()
    {
        var availability = new FakePreDispatchAvailabilityResolver();
        availability.SetUnavailable("AUB", "AUB_DISABLED_FOR_TEST");
        var fixture = CreateFixture(
            "QRPH",
            "PAYMONGO",
            "AUB",
            preDispatchAvailabilityResolver: availability);
        fixture.ProviderSessions.LatestProviderSessionByParking =
            VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
            {
                PaymentAttemptId = PaymentAttemptId
            };

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(503, result.Error!.StatusCode);
        Assert.Equal("PAYMENT_PROVIDER_UNAVAILABLE_BEFORE_DISPATCH", result.Error.ErrorCode);
        Assert.Equal("AUB", result.Error.SelectedProviderCode);
        Assert.Null(result.Error.FallbackProviderCode);
        Assert.Equal(0, fixture.CentralPms.GetPaymentAttemptStatusCallCount);
        Assert.Equal(0, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(0, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
        Assert.Equal(
            new[] { (ProviderCode: "AUB", PaymentMethod: "QRPH") },
            availability.CapturedRequests);
    }

    [Fact]
    public async Task WebPayPaymentIntent_WhenPrimaryCreateResponseIsLost_DoesNotCreateSecondaryOrder()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        fixture.Handoff.EnqueueException(new ProviderSessionInitiationPendingException(
            "PAYMENT_PROVIDER_HANDOFF_RECONCILIATION_REQUIRED",
            "The provider create result is uncertain.",
            retryable: true,
            PaymentAttemptId,
            "DISPATCHING",
            ProviderPaymentInitiationFailureClassification.DispatchUncertain));

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(409, result.Error!.StatusCode);
        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_RECONCILIATION_REQUIRED", result.Error.ErrorCode);
        Assert.Equal(1, fixture.Handoff.InitiateCallCount);
        Assert.Equal(0, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Single(fixture.CentralPms.CapturedPaymentProviders);
    }

    [Fact]
    public async Task WebPayPaymentIntent_WhenPayMongoSecondaryConfirmsCreateRejected_DoesNotLoopOrMisreportPreDispatch()
    {
        var fixture = CreateFixture("QRPH", "AUB", "PAYMONGO");
        var replacementAttemptId = Guid.Parse("88888888-8888-8888-8888-888888888888");
        fixture.CentralPms.EnqueueCreateAttemptResult(CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Success(
            new CentralPmsPaymentAttempt(PaymentAttemptId, "REQUESTED", "AUB_QRPH", false)));
        fixture.CentralPms.EnqueueCreateAttemptResult(CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Success(
            new CentralPmsPaymentAttempt(replacementAttemptId, "REQUESTED", "PAYMONGO_CHECKOUT_SESSION", false)));
        fixture.Handoff.EnqueueException(new ProviderSessionInitiationPendingException(
            "PAYMENT_PROVIDER_UNAVAILABLE",
            "The selected payment provider is unavailable before dispatch.",
            retryable: true,
            PaymentAttemptId,
            "FAILED",
            ProviderPaymentInitiationFailureClassification.ConclusivePreDispatchUnavailable));
        fixture.Handoff.EnqueueException(new ProviderSessionInitiationPendingException(
            "PAYMENT_PROVIDER_CREATE_REJECTED_NO_ORDER",
            "The provider rejected the create request and verified that no payment order was created.",
            retryable: false,
            replacementAttemptId,
            "FAILED",
            ProviderPaymentInitiationFailureClassification.VerifiedCreateRejectedNoOrder));

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(503, result.Error!.StatusCode);
        Assert.Equal("PAYMENT_PROVIDER_CREATE_REJECTED_NO_ORDER", result.Error.ErrorCode);
        Assert.DoesNotContain("before dispatch", result.Error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("PAYMONGO", result.Error.SelectedProviderCode);
        Assert.Equal(replacementAttemptId, result.Error.PaymentAttemptId);
        Assert.Equal(2, fixture.Handoff.InitiateCallCount);
        Assert.Equal(new[] { "AUB", "PAYMONGO" }, fixture.Handoff.CapturedRequests.Select(item => item.ProviderCode));
        Assert.Equal(1, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(2, fixture.CentralPms.CreatePaymentAttemptCallCount);
    }

    [Fact]
    public async Task WebPayPaymentIntent_AfterRestartWithDurableConclusiveFailure_FinalizesActivePrimaryAndCreatesOneSecondary()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        var replacementAttemptId = Guid.Parse("88888888-8888-8888-8888-888888888888");
        var failedPrimary = ConclusivePreDispatchProviderSession("PAYMONGO", "AUB") with
        {
            PaymentAttemptId = PaymentAttemptId
        };
        fixture.ProviderSessions.LatestProviderSessionByParking = failedPrimary;
        fixture.ProviderSessions.LatestProviderSessionByPaymentAttempt = failedPrimary;
        fixture.CentralPms.EnqueueCreateAttemptResult(CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Success(
            new CentralPmsPaymentAttempt(replacementAttemptId, "REQUESTED", "AUB_QRPH", false)));

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal("AUB", result.Response!.SelectedProviderCode);
        Assert.Equal("FALLBACK_PROVIDER_SELECTED_RUNTIME_PRE_DISPATCH_UNAVAILABLE", result.Response.RoutingReason);
        Assert.Equal(replacementAttemptId, result.Response.PaymentAttemptId);
        Assert.Equal(1, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(PaymentAttemptId, fixture.CentralPms.FinalizedPaymentAttemptId);
        Assert.Equal(1, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(1, fixture.CentralPms.GetPaymentAttemptStatusCallCount);
        Assert.Equal(1, fixture.Handoff.InitiateCallCount);
        Assert.Equal("AUB", fixture.Handoff.CapturedRequest!.ProviderCode);
    }

    [Fact]
    public async Task WebPayPaymentIntent_AfterRestartWithDurableConfirmedCreateRejection_CreatesOneSecondary()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        var replacementAttemptId = Guid.Parse("88888888-8888-8888-8888-888888888888");
        var failedPrimary = VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
        {
            PaymentAttemptId = PaymentAttemptId
        };
        fixture.ProviderSessions.LatestProviderSessionByParking = failedPrimary;
        fixture.ProviderSessions.LatestProviderSessionByPaymentAttempt = failedPrimary;
        fixture.CentralPms.EnqueueCreateAttemptResult(
            CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Success(
                new CentralPmsPaymentAttempt(
                    replacementAttemptId,
                    "REQUESTED",
                    "AUB_QRPH",
                    WasReused: false)));
        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal("AUB", result.Response!.SelectedProviderCode);
        Assert.Equal("FALLBACK_PROVIDER_SELECTED_CONFIRMED_CREATE_REJECTION", result.Response.RoutingReason);
        Assert.Equal(replacementAttemptId, result.Response.PaymentAttemptId);
        Assert.Equal(1, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(new[] { "AUB_QRPH" }, fixture.CentralPms.CapturedPaymentProviders);
        Assert.Equal(1, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(PaymentAttemptId, fixture.CentralPms.FinalizedPaymentAttemptId);
        Assert.Equal(1, fixture.CentralPms.GetPaymentAttemptStatusCallCount);
        Assert.Equal(1, fixture.Handoff.InitiateCallCount);
        Assert.Equal("AUB", fixture.Handoff.CapturedRequest!.ProviderCode);
        Assert.Equal(replacementAttemptId, fixture.Handoff.CapturedRequest.PaymentAttemptId);
        Assert.Equal(
            $"webpay-provider-fallback-finalize:{PaymentAttemptId:N}",
            fixture.CentralPms.CapturedFinalizeIdempotencyKeys.Single());
        Assert.Equal(
            $"webpay-provider-fallback:{PaymentAttemptId:N}:AUB:QRPH",
            fixture.CentralPms.CapturedCreateIdempotencyKeys.Single());
        var persistedRequest = JsonSerializer.Deserialize<InitiateProviderPaymentRequest>(
            failedPrimary.RequestPayloadJson);
        Assert.Equal(TariffSnapshotId, persistedRequest!.OriginalCommercialTerms!.EffectiveTariffSnapshotId);
    }

    [Fact]
    public async Task WebPayPaymentIntent_AfterRestartWithInconsistentPersistedEffectiveSnapshot_BlocksBeforeFinalization()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        var ordinaryParking = Assert.IsType<CentralPmsResolvedParking>(fixture.CentralPms.ResolveResult.Value);
        fixture.ProviderSessions.LatestProviderSessionByParking =
            VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
            {
                PaymentAttemptId = PaymentAttemptId,
                RequestPayloadJson = OriginalCommercialTermsRequestPayload(
                    ordinaryParking with { EffectiveTariffSnapshotId = Guid.NewGuid() })
            };

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_RECONCILIATION_REQUIRED", result.Error!.ErrorCode);
        Assert.Equal(0, fixture.CentralPms.GetPaymentAttemptStatusCallCount);
        Assert.Equal(0, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(0, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    [Fact]
    public async Task WebPayPaymentIntent_AfterRestartWithOrdinaryEvidenceContainingStatutoryMetadata_BlocksBeforeFinalization()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        var ordinaryParking = Assert.IsType<CentralPmsResolvedParking>(fixture.CentralPms.ResolveResult.Value);
        fixture.ProviderSessions.LatestProviderSessionByParking =
            VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
            {
                PaymentAttemptId = PaymentAttemptId,
                RequestPayloadJson = OriginalCommercialTermsRequestPayload(
                    ordinaryParking with { StatutoryDiscountValidationId = Guid.NewGuid() })
            };

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_RECONCILIATION_REQUIRED", result.Error!.ErrorCode);
        Assert.Equal(0, fixture.CentralPms.GetPaymentAttemptStatusCallCount);
        Assert.Equal(0, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(0, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    [Fact]
    public async Task WebPayPaymentIntent_WhenRefreshedOrdinaryEffectiveSnapshotIsInconsistent_BlocksSecondaryDispatch()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        var ordinaryParking = Assert.IsType<CentralPmsResolvedParking>(fixture.CentralPms.ResolveResult.Value);
        fixture.CentralPms.EnqueueResolveResult(
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(ordinaryParking));
        fixture.CentralPms.EnqueueResolveResult(
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(
                ordinaryParking with { EffectiveTariffSnapshotId = Guid.NewGuid() }));
        fixture.ProviderSessions.LatestProviderSessionByParking =
            VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
            {
                PaymentAttemptId = PaymentAttemptId
            };

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("PAYABLE_BASIS_CHANGED_DURING_PROVIDER_FALLBACK", result.Error!.ErrorCode);
        Assert.Equal(1, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(0, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    [Fact]
    public async Task WebPayPaymentIntent_AfterVerifiedRejection_AllowsEquivalentRefreshedTariffSnapshot()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        var replacementAttemptId = Guid.Parse("88888888-8888-8888-8888-888888888888");
        var refreshedTariffSnapshotId = Guid.Parse("99999999-9999-9999-9999-999999999999");
        var originalParking = Assert.IsType<CentralPmsResolvedParking>(fixture.CentralPms.ResolveResult.Value);
        fixture.CentralPms.EnqueueResolveResult(
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(originalParking));
        fixture.CentralPms.EnqueueResolveResult(
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(
                originalParking with
                {
                    TariffSnapshotId = refreshedTariffSnapshotId,
                    EffectiveTariffSnapshotId = refreshedTariffSnapshotId
                }));
        fixture.ProviderSessions.LatestProviderSessionByParking =
            VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
            {
                PaymentAttemptId = PaymentAttemptId
            };
        fixture.CentralPms.EnqueueCreateAttemptResult(
            CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Success(
                new CentralPmsPaymentAttempt(
                    replacementAttemptId,
                    "REQUESTED",
                    "AUB_QRPH",
                    WasReused: false)));

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(replacementAttemptId, result.Response!.PaymentAttemptId);
        Assert.Equal(refreshedTariffSnapshotId, result.Response.TariffSnapshotId);
        Assert.Equal(new[] { refreshedTariffSnapshotId }, fixture.CentralPms.CapturedTariffSnapshotIds);
        Assert.Equal(1, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal("AUB", fixture.Handoff.CapturedRequest!.ProviderCode);
    }

    [Fact]
    public async Task WebPayPaymentIntent_AfterRestartWithFailedPrimary_AllowsAlreadyRefreshedEquivalentSnapshot()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        var replacementAttemptId = Guid.Parse("88888888-8888-8888-8888-888888888888");
        var refreshedTariffSnapshotId = Guid.Parse("99999999-9999-9999-9999-999999999999");
        var originalParking = Assert.IsType<CentralPmsResolvedParking>(fixture.CentralPms.ResolveResult.Value);
        fixture.CentralPms.ResolveResult =
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(
                originalParking with
                {
                    TariffSnapshotId = refreshedTariffSnapshotId,
                    EffectiveTariffSnapshotId = refreshedTariffSnapshotId
                });
        fixture.ProviderSessions.LatestProviderSessionByParking =
            VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
            {
                PaymentAttemptId = PaymentAttemptId
            };
        var oldSnapshotStatus = Assert.IsType<CentralPmsWebPayPaymentAttemptStatus>(
            fixture.CentralPms.PaymentAttemptStatusResult.Value);
        fixture.CentralPms.PaymentAttemptStatusResult =
            CentralPmsWebPayResult<CentralPmsWebPayPaymentAttemptStatus>.Success(
                oldSnapshotStatus with { PaymentStatus = "FAILED" });
        fixture.CentralPms.EnqueueCreateAttemptResult(
            CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Success(
                new CentralPmsPaymentAttempt(
                    replacementAttemptId,
                    "REQUESTED",
                    "AUB_QRPH",
                    WasReused: false)));

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(replacementAttemptId, result.Response!.PaymentAttemptId);
        Assert.Equal(refreshedTariffSnapshotId, result.Response.TariffSnapshotId);
        Assert.Equal(new[] { refreshedTariffSnapshotId }, fixture.CentralPms.CapturedTariffSnapshotIds);
        Assert.Equal(0, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal("AUB", fixture.Handoff.CapturedRequest!.ProviderCode);
    }

    [Fact]
    public async Task WebPayPaymentIntent_AfterRestart_UsesPersistedOriginalCommercialTermsInsteadOfPairwiseFreshReads()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        var currentParking = Assert.IsType<CentralPmsResolvedParking>(fixture.CentralPms.ResolveResult.Value) with
        {
            GrossAmountMinorUnits = 12600,
            CouponDiscountAmountMinorUnits = 100
        };
        fixture.CentralPms.ResolveResult =
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(currentParking);
        fixture.ProviderSessions.LatestProviderSessionByParking =
            VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
            {
                PaymentAttemptId = PaymentAttemptId
            };

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("PAYABLE_BASIS_CHANGED_DURING_PROVIDER_FALLBACK", result.Error!.ErrorCode);
        Assert.Equal(1, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(0, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    [Fact]
    public async Task WebPayPaymentIntent_AfterRestartWithoutOriginalCommercialTerms_BlocksBeforeFinalization()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        fixture.ProviderSessions.LatestProviderSessionByParking =
            VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
            {
                PaymentAttemptId = PaymentAttemptId,
                RequestPayloadJson = "{}"
            };

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_RECONCILIATION_REQUIRED", result.Error!.ErrorCode);
        Assert.Equal(0, fixture.CentralPms.GetPaymentAttemptStatusCallCount);
        Assert.Equal(0, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(0, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    [Fact]
    public async Task WebPayPaymentIntent_AfterRestartWithIncompleteOriginalStatutoryLineage_BlocksBeforeFinalization()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        var resolvedParking = Assert.IsType<CentralPmsResolvedParking>(fixture.CentralPms.ResolveResult.Value);
        var authoritativeStatutoryParking = AppliedStatutoryParking(
            resolvedParking,
            TariffSnapshotId,
            Guid.Parse("10101010-1010-4010-8010-101010101010"));
        fixture.CentralPms.ResolveResult =
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(authoritativeStatutoryParking);
        fixture.ProviderSessions.LatestProviderSessionByParking =
            VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
            {
                PaymentAttemptId = PaymentAttemptId,
                AmountMinorUnits = 10000,
                RequestPayloadJson = OriginalCommercialTermsRequestPayload(
                    authoritativeStatutoryParking with { StatutoryDiscountApplicationId = null })
            };
        var requestedStatus = Assert.IsType<CentralPmsWebPayPaymentAttemptStatus>(
            fixture.CentralPms.PaymentAttemptStatusResult.Value);
        fixture.CentralPms.PaymentAttemptStatusResult =
            CentralPmsWebPayResult<CentralPmsWebPayPaymentAttemptStatus>.Success(
                requestedStatus with { AmountMinorUnits = 10000 });

        var result = await fixture.Sut.HandleAsync(
            DefaultStatutoryPaymentRequest("QRPH"),
            CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_RECONCILIATION_REQUIRED", result.Error!.ErrorCode);
        Assert.Equal(0, fixture.CentralPms.GetPaymentAttemptStatusCallCount);
        Assert.Equal(0, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(0, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    [Fact]
    public async Task WebPayPaymentIntent_StatutoryFallback_WhenCentralCannotResolveEffectiveBasis_StaysFailedWithoutSecondaryLoop()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        var resolvedParking = Assert.IsType<CentralPmsResolvedParking>(fixture.CentralPms.ResolveResult.Value);
        var statutoryParking = AppliedStatutoryParking(
            resolvedParking,
            TariffSnapshotId,
            Guid.Parse("10101010-1010-4010-8010-101010101010"));
        var effectiveBasisError = new CentralPmsWebPayError(
            409,
            "EFFECTIVE_PAYABLE_BASIS_INVALID",
            "The effective payable basis is unavailable after the failed payment attempt.",
            false,
            CorrelationId);
        fixture.CentralPms.EnqueueResolveResult(
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(statutoryParking));
        fixture.CentralPms.EnqueueResolveResult(
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Failure(effectiveBasisError));
        fixture.ProviderSessions.LatestProviderSessionByParking =
            VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
            {
                PaymentAttemptId = PaymentAttemptId,
                AmountMinorUnits = 10000,
                RequestPayloadJson = OriginalCommercialTermsRequestPayload(statutoryParking)
            };
        var requestedStatus = Assert.IsType<CentralPmsWebPayPaymentAttemptStatus>(
            fixture.CentralPms.PaymentAttemptStatusResult.Value);
        fixture.CentralPms.PaymentAttemptStatusResult =
            CentralPmsWebPayResult<CentralPmsWebPayPaymentAttemptStatus>.Success(
                requestedStatus with { AmountMinorUnits = 10000 });

        var initial = await fixture.Sut.HandleAsync(
            DefaultStatutoryPaymentRequest("QRPH"),
            CancellationToken.None);

        Assert.False(initial.Succeeded);
        Assert.Equal("EFFECTIVE_PAYABLE_BASIS_INVALID", initial.Error!.ErrorCode);
        Assert.Equal(1, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(PaymentAttemptId, fixture.CentralPms.FinalizedPaymentAttemptId);
        Assert.Equal("FAILED", fixture.CentralPms.FinalAttemptStatus);
        Assert.Equal(0, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
        Assert.Equal("PAYMONGO", fixture.ProviderSessions.LatestProviderSessionByParking!.ProviderCode);
        Assert.Equal(PaymentAttemptId, fixture.ProviderSessions.LatestProviderSessionByParking.PaymentAttemptId);

        fixture.CentralPms.PaymentAttemptStatusResult =
            CentralPmsWebPayResult<CentralPmsWebPayPaymentAttemptStatus>.Success(
                requestedStatus with
                {
                    AmountMinorUnits = 10000,
                    PaymentStatus = "FAILED"
                });
        fixture.CentralPms.ResolveResult =
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Failure(effectiveBasisError);

        var replay = await fixture.Sut.HandleAsync(
            DefaultStatutoryPaymentRequest("QRPH"),
            CancellationToken.None);

        Assert.False(replay.Succeeded);
        Assert.Equal("EFFECTIVE_PAYABLE_BASIS_INVALID", replay.Error!.ErrorCode);
        Assert.Equal(1, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal("FAILED", fixture.CentralPms.FinalAttemptStatus);
        Assert.Equal(0, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
        Assert.Equal(1, fixture.CentralPms.GetPaymentAttemptStatusCallCount);
        Assert.Equal("FAILED", fixture.CentralPms.PaymentAttemptStatusResult.Value!.PaymentStatus);
        Assert.Equal("PAYMONGO", fixture.ProviderSessions.LatestProviderSessionByParking!.ProviderCode);
    }

    [Theory]
    [InlineData("validation")]
    [InlineData("decision")]
    [InlineData("policy-basis")]
    [InlineData("policy-reference")]
    [InlineData("benefit")]
    [InlineData("entitlement")]
    [InlineData("discount-amount")]
    [InlineData("final-payable")]
    [InlineData("decision-timestamp")]
    [InlineData("currency")]
    [InlineData("snapshot-lineage")]
    [InlineData("missing-application")]
    public async Task WebPayPaymentIntent_StatutoryRestart_BlocksBasisNotBoundToAuthoritativeDecision(string mismatch)
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        var refreshedTariffSnapshotId = Guid.Parse("99999999-9999-9999-9999-999999999998");
        var resolvedParking = Assert.IsType<CentralPmsResolvedParking>(fixture.CentralPms.ResolveResult.Value);
        var invalidParking = AppliedStatutoryParking(
            resolvedParking,
            refreshedTariffSnapshotId,
            Guid.Parse("20202020-2020-4020-8020-202020202020"));
        invalidParking = mismatch switch
        {
            "validation" => invalidParking with { StatutoryDiscountValidationId = Guid.NewGuid() },
            "decision" => invalidParking with { StatutoryDiscountDecisionCommandId = Guid.NewGuid() },
            "policy-basis" => invalidParking with { PolicyResolutionBasis = "LOCAL_ORDINANCE" },
            "policy-reference" => invalidParking with { StatutoryDiscountPolicyReferenceId = Guid.NewGuid() },
            "benefit" => invalidParking with { BenefitType = "DIFFERENT_BENEFIT" },
            "entitlement" => invalidParking with { StatutoryDiscountEntitlementType = "PWD" },
            "discount-amount" => invalidParking with { StatutoryDiscountAmountMinorUnits = 2499 },
            "final-payable" => invalidParking with { StatutoryDiscountFinalPayableMinorUnits = 9999 },
            "decision-timestamp" => invalidParking with
            {
                StatutoryDiscountDecisionTimestamp = invalidParking.StatutoryDiscountDecisionTimestamp!.Value.AddSeconds(1)
            },
            "currency" => invalidParking with { Currency = "USD" },
            "snapshot-lineage" => invalidParking with { EffectiveTariffSnapshotId = TariffSnapshotId },
            "missing-application" => invalidParking with { StatutoryDiscountApplicationId = null },
            _ => throw new InvalidOperationException($"Unknown mismatch '{mismatch}'.")
        };
        // Both initial resolution and the subsequent fallback read would agree with each other;
        // authoritative decision binding, not pairwise equality, must reject the shared bad basis.
        fixture.CentralPms.ResolveResult =
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(invalidParking);
        fixture.CentralPms.EnqueueResolveResult(
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(invalidParking));
        fixture.CentralPms.EnqueueResolveResult(
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(invalidParking));
        fixture.ProviderSessions.LatestProviderSessionByParking =
            VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
            {
                PaymentAttemptId = PaymentAttemptId,
                AmountMinorUnits = 10000,
                RequestPayloadJson = OriginalCommercialTermsRequestPayload(invalidParking)
            };

        var result = await fixture.Sut.HandleAsync(
            DefaultStatutoryPaymentRequest("QRPH"),
            CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("STATUTORY_DISCOUNT_PAYABLE_BASIS_MISMATCH", result.Error!.ErrorCode);
        Assert.Equal(0, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(0, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    [Theory]
    [InlineData("applied")]
    [InlineData("validation")]
    [InlineData("application")]
    [InlineData("decision")]
    [InlineData("policy-basis")]
    [InlineData("policy-reference")]
    [InlineData("benefit")]
    [InlineData("entitlement")]
    [InlineData("discount-amount")]
    [InlineData("final-payable")]
    [InlineData("decision-timestamp")]
    [InlineData("snapshot-lineage")]
    public async Task WebPayPaymentIntent_StatutoryFallback_BlocksChangedStatutoryBasis(string mismatch)
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        var refreshedTariffSnapshotId = Guid.Parse("99999999-9999-9999-9999-999999999998");
        var originalParking = Assert.IsType<CentralPmsResolvedParking>(fixture.CentralPms.ResolveResult.Value);
        var originalStatutoryParking = AppliedStatutoryParking(
            originalParking,
            TariffSnapshotId,
            Guid.Parse("10101010-1010-4010-8010-101010101010"));
        var refreshedStatutoryParking = AppliedStatutoryParking(
            originalParking,
            refreshedTariffSnapshotId,
            Guid.Parse("20202020-2020-4020-8020-202020202020"));
        var changedParking = mismatch switch
        {
            "applied" => refreshedStatutoryParking with { StatutoryDiscountApplied = false },
            "validation" => refreshedStatutoryParking with { StatutoryDiscountValidationId = Guid.NewGuid() },
            "application" => refreshedStatutoryParking with { StatutoryDiscountApplicationId = Guid.NewGuid() },
            "decision" => refreshedStatutoryParking with { StatutoryDiscountDecisionCommandId = Guid.NewGuid() },
            "policy-basis" => refreshedStatutoryParking with { PolicyResolutionBasis = "LOCAL_ORDINANCE" },
            "policy-reference" => refreshedStatutoryParking with { StatutoryDiscountPolicyReferenceId = Guid.NewGuid() },
            "benefit" => refreshedStatutoryParking with { BenefitType = "DIFFERENT_BENEFIT" },
            "entitlement" => refreshedStatutoryParking with { StatutoryDiscountEntitlementType = "PWD" },
            "discount-amount" => refreshedStatutoryParking with { StatutoryDiscountAmountMinorUnits = 2499 },
            "final-payable" => refreshedStatutoryParking with { StatutoryDiscountFinalPayableMinorUnits = 9999 },
            "decision-timestamp" => refreshedStatutoryParking with
            {
                StatutoryDiscountDecisionTimestamp = refreshedStatutoryParking.StatutoryDiscountDecisionTimestamp!.Value.AddSeconds(1)
            },
            "snapshot-lineage" => refreshedStatutoryParking with { AppliedTariffSnapshotId = TariffSnapshotId },
            _ => throw new InvalidOperationException($"Unknown mismatch '{mismatch}'.")
        };
        fixture.CentralPms.EnqueueResolveResult(
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(originalStatutoryParking));
        fixture.CentralPms.EnqueueResolveResult(
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(changedParking));
        fixture.ProviderSessions.LatestProviderSessionByParking =
            VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
            {
                PaymentAttemptId = PaymentAttemptId,
                AmountMinorUnits = 10000,
                RequestPayloadJson = OriginalCommercialTermsRequestPayload(originalStatutoryParking)
            };
        var requestedStatus = Assert.IsType<CentralPmsWebPayPaymentAttemptStatus>(
            fixture.CentralPms.PaymentAttemptStatusResult.Value);
        fixture.CentralPms.PaymentAttemptStatusResult =
            CentralPmsWebPayResult<CentralPmsWebPayPaymentAttemptStatus>.Success(
                requestedStatus with { AmountMinorUnits = 10000 });

        var result = await fixture.Sut.HandleAsync(
            DefaultStatutoryPaymentRequest("QRPH"),
            CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(
            mismatch == "application"
                ? "PAYABLE_BASIS_CHANGED_DURING_PROVIDER_FALLBACK"
                : "STATUTORY_DISCOUNT_PAYABLE_BASIS_MISMATCH",
            result.Error!.ErrorCode);
        Assert.Equal(1, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(0, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    [Fact]
    public async Task WebPayPaymentIntent_StatutoryFallback_BlocksChangedOriginalLineageWhenAppliedSnapshotIsUnchanged()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        var originalParking = Assert.IsType<CentralPmsResolvedParking>(fixture.CentralPms.ResolveResult.Value);
        var originalStatutoryParking = AppliedStatutoryParking(
            originalParking,
            TariffSnapshotId,
            Guid.Parse("10101010-1010-4010-8010-101010101010"));
        var changedLineageParking = originalStatutoryParking with
        {
            OriginalTariffSnapshotId = Guid.Parse("20202020-2020-4020-8020-202020202020")
        };
        fixture.CentralPms.EnqueueResolveResult(
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(originalStatutoryParking));
        fixture.CentralPms.EnqueueResolveResult(
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(changedLineageParking));
        fixture.ProviderSessions.LatestProviderSessionByParking =
            VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
            {
                PaymentAttemptId = PaymentAttemptId,
                AmountMinorUnits = 10000,
                RequestPayloadJson = OriginalCommercialTermsRequestPayload(originalStatutoryParking)
            };
        var requestedStatus = Assert.IsType<CentralPmsWebPayPaymentAttemptStatus>(
            fixture.CentralPms.PaymentAttemptStatusResult.Value);
        fixture.CentralPms.PaymentAttemptStatusResult =
            CentralPmsWebPayResult<CentralPmsWebPayPaymentAttemptStatus>.Success(
                requestedStatus with { AmountMinorUnits = 10000 });

        var result = await fixture.Sut.HandleAsync(
            DefaultStatutoryPaymentRequest("QRPH"),
            CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("PAYABLE_BASIS_CHANGED_DURING_PROVIDER_FALLBACK", result.Error!.ErrorCode);
        Assert.Equal(1, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(0, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    [Fact]
    public async Task WebPayPaymentIntent_StatutoryFallback_AllowsRefreshedAppliedSnapshotWithSameOriginalLineage()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        var replacementAttemptId = Guid.Parse("89898989-8989-4989-8989-898989898989");
        var refreshedTariffSnapshotId = Guid.Parse("98989898-9898-4989-8989-989898989898");
        var originalLineageId = Guid.Parse("10101010-1010-4010-8010-101010101010");
        var originalParking = Assert.IsType<CentralPmsResolvedParking>(fixture.CentralPms.ResolveResult.Value);
        var originalStatutoryParking = AppliedStatutoryParking(
            originalParking,
            TariffSnapshotId,
            originalLineageId);
        var refreshedStatutoryParking = AppliedStatutoryParking(
            originalParking,
            refreshedTariffSnapshotId,
            originalLineageId);
        fixture.CentralPms.EnqueueResolveResult(
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(originalStatutoryParking));
        fixture.CentralPms.EnqueueResolveResult(
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(refreshedStatutoryParking));
        fixture.ProviderSessions.LatestProviderSessionByParking =
            VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
            {
                PaymentAttemptId = PaymentAttemptId,
                AmountMinorUnits = 10000,
                RequestPayloadJson = OriginalCommercialTermsRequestPayload(originalStatutoryParking)
            };
        var requestedStatus = Assert.IsType<CentralPmsWebPayPaymentAttemptStatus>(
            fixture.CentralPms.PaymentAttemptStatusResult.Value);
        fixture.CentralPms.PaymentAttemptStatusResult =
            CentralPmsWebPayResult<CentralPmsWebPayPaymentAttemptStatus>.Success(
                requestedStatus with { AmountMinorUnits = 10000 });
        fixture.CentralPms.EnqueueCreateAttemptResult(
            CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Success(
                new CentralPmsPaymentAttempt(
                    replacementAttemptId,
                    "REQUESTED",
                    "AUB_QRPH",
                    WasReused: false)));

        var result = await fixture.Sut.HandleAsync(
            DefaultStatutoryPaymentRequest("QRPH"),
            CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(replacementAttemptId, result.Response!.PaymentAttemptId);
        Assert.Equal(refreshedTariffSnapshotId, result.Response.TariffSnapshotId);
        Assert.Equal(new[] { refreshedTariffSnapshotId }, fixture.CentralPms.CapturedTariffSnapshotIds);
        Assert.Equal(1, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal("AUB", fixture.Handoff.CapturedRequest!.ProviderCode);
    }

    [Theory]
    [InlineData("net")]
    [InlineData("gross")]
    [InlineData("coupon")]
    [InlineData("tariff-name")]
    [InlineData("tariff-version")]
    [InlineData("tariff-source")]
    [InlineData("missing-gross")]
    [InlineData("missing-coupon")]
    public async Task WebPayPaymentIntent_AfterVerifiedRejection_BlocksChangedCommercialTerms(string mismatch)
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        var originalParking = Assert.IsType<CentralPmsResolvedParking>(fixture.CentralPms.ResolveResult.Value);
        var refreshedParking = originalParking with
        {
            TariffSnapshotId = Guid.Parse("99999999-9999-9999-9999-999999999999")
        };
        refreshedParking = mismatch switch
        {
            "net" => refreshedParking with { NetPayableMinorUnits = originalParking.NetPayableMinorUnits + 1 },
            "gross" => refreshedParking with { GrossAmountMinorUnits = originalParking.GrossAmountMinorUnits + 1 },
            "coupon" => refreshedParking with
            {
                CouponDiscountAmountMinorUnits = originalParking.CouponDiscountAmountMinorUnits + 1
            },
            "tariff-name" => refreshedParking with { TariffName = "CHANGED_TARIFF" },
            "tariff-version" => refreshedParking with { TariffVersion = "changed-version" },
            "tariff-source" => refreshedParking with { TariffSource = "CHANGED_SOURCE" },
            "missing-gross" => refreshedParking with { GrossAmountMinorUnits = null },
            "missing-coupon" => refreshedParking with { CouponDiscountAmountMinorUnits = null },
            _ => throw new InvalidOperationException($"Unknown mismatch '{mismatch}'.")
        };
        fixture.CentralPms.EnqueueResolveResult(
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(originalParking));
        fixture.CentralPms.EnqueueResolveResult(
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(refreshedParking));
        fixture.ProviderSessions.LatestProviderSessionByParking =
            VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
            {
                PaymentAttemptId = PaymentAttemptId
            };

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("PAYABLE_BASIS_CHANGED_DURING_PROVIDER_FALLBACK", result.Error!.ErrorCode);
        Assert.Equal(1, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(0, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    [Fact]
    public async Task WebPayPaymentIntent_WhenStatusUsesRailInsteadOfProviderCode_DoesNotFinalizeOrDispatchSecondary()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        fixture.ProviderSessions.LatestProviderSessionByParking =
            VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
            {
                PaymentAttemptId = PaymentAttemptId
            };
        var requestedStatus = Assert.IsType<CentralPmsWebPayPaymentAttemptStatus>(
            fixture.CentralPms.PaymentAttemptStatusResult.Value);
        fixture.CentralPms.PaymentAttemptStatusResult =
            CentralPmsWebPayResult<CentralPmsWebPayPaymentAttemptStatus>.Success(
                requestedStatus with { PaymentProvider = "PAYMONGO_CHECKOUT_SESSION" });

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_RECONCILIATION_REQUIRED", result.Error!.ErrorCode);
        Assert.Equal(0, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(0, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("CARD")]
    public async Task WebPayPaymentIntent_WhenRejectedPrimaryStatusHasNoExactQrPhMethod_DoesNotFinalizeOrDispatchSecondary(
        string? paymentMethod)
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        fixture.ProviderSessions.LatestProviderSessionByParking =
            VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
            {
                PaymentAttemptId = PaymentAttemptId
            };
        var requestedStatus = Assert.IsType<CentralPmsWebPayPaymentAttemptStatus>(
            fixture.CentralPms.PaymentAttemptStatusResult.Value);
        fixture.CentralPms.PaymentAttemptStatusResult =
            CentralPmsWebPayResult<CentralPmsWebPayPaymentAttemptStatus>.Success(
                requestedStatus with { PaymentMethod = paymentMethod });

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_RECONCILIATION_REQUIRED", result.Error!.ErrorCode);
        Assert.Equal(0, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(0, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    [Fact]
    public async Task WebPayPaymentIntent_WhenPrimaryFinalizationIsNotConfirmed_DoesNotCreateSecondaryAttempt()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        fixture.ProviderSessions.LatestProviderSessionByParking =
            VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
            {
                PaymentAttemptId = PaymentAttemptId
            };
        fixture.CentralPms.FinalizeAttemptResult =
            CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Success(
                new CentralPmsPaymentAttempt(
                    PaymentAttemptId,
                    "REQUESTED",
                    "PAYMONGO_CHECKOUT_SESSION",
                    WasReused: false));

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_RECONCILIATION_REQUIRED", result.Error!.ErrorCode);
        Assert.Equal(1, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(0, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    [Theory]
    [InlineData("FAILED", "AUB_QRPH", false)]
    [InlineData("REQUESTED", "PAYMONGO_CHECKOUT_SESSION", false)]
    [InlineData("REQUESTED", "AUB_QRPH", true)]
    public async Task WebPayPaymentIntent_WhenSecondaryAttemptBindingIsInvalid_DoesNotDispatch(
        string attemptStatus,
        string rail,
        bool reusePrimaryAttemptId)
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        fixture.ProviderSessions.LatestProviderSessionByParking =
            VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
            {
                PaymentAttemptId = PaymentAttemptId
            };
        fixture.CentralPms.EnqueueCreateAttemptResult(
            CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Success(
                new CentralPmsPaymentAttempt(
                    reusePrimaryAttemptId
                        ? PaymentAttemptId
                        : Guid.Parse("88888888-8888-8888-8888-888888888888"),
                    attemptStatus,
                    rail,
                    WasReused: false)));

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("CENTRAL_PMS_FALLBACK_ATTEMPT_MISMATCH", result.Error!.ErrorCode);
        Assert.Equal(1, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    [Fact]
    public async Task WebPayPaymentIntent_WhenRejectedPrimaryAttemptIsNoLongerPending_DoesNotDispatchSecondary()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        var failedPrimary = VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
        {
            PaymentAttemptId = PaymentAttemptId
        };
        fixture.ProviderSessions.LatestProviderSessionByParking = failedPrimary;
        fixture.ProviderSessions.LatestProviderSessionByPaymentAttempt = failedPrimary;
        var pendingStatus = Assert.IsType<CentralPmsWebPayPaymentAttemptStatus>(
            fixture.CentralPms.PaymentAttemptStatusResult.Value);
        fixture.CentralPms.PaymentAttemptStatusResult =
            CentralPmsWebPayResult<CentralPmsWebPayPaymentAttemptStatus>.Success(
                pendingStatus with { PaymentStatus = "CONFIRMED" });

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_RECONCILIATION_REQUIRED", result.Error!.ErrorCode);
        Assert.Equal(1, fixture.CentralPms.GetPaymentAttemptStatusCallCount);
        Assert.Equal(0, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(0, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    [Fact]
    public async Task WebPayPaymentIntent_AfterCrashBetweenPrimaryFinalizationAndSecondaryCreation_ResumesAndReusesOneSecondary()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        var replacementAttemptId = Guid.Parse("88888888-8888-8888-8888-888888888888");
        var failedPrimary = ConclusivePreDispatchProviderSession("PAYMONGO", "AUB") with
        {
            PaymentAttemptId = PaymentAttemptId
        };
        fixture.ProviderSessions.LatestProviderSessionByParking = failedPrimary;
        var requestedStatus = Assert.IsType<CentralPmsWebPayPaymentAttemptStatus>(
            fixture.CentralPms.PaymentAttemptStatusResult.Value);
        fixture.CentralPms.PaymentAttemptStatusResult =
            CentralPmsWebPayResult<CentralPmsWebPayPaymentAttemptStatus>.Success(
                requestedStatus with { PaymentStatus = "FAILED" });
        fixture.CentralPms.EnqueueCreateAttemptResult(CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Success(
            new CentralPmsPaymentAttempt(replacementAttemptId, "REQUESTED", "AUB_QRPH", false)));
        fixture.CentralPms.EnqueueCreateAttemptResult(CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Success(
            new CentralPmsPaymentAttempt(replacementAttemptId, "REQUESTED", "AUB_QRPH", true)));

        var resumed = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.True(resumed.Succeeded);
        Assert.Equal("AUB", resumed.Response!.SelectedProviderCode);
        Assert.Equal(replacementAttemptId, resumed.Response.PaymentAttemptId);
        Assert.Equal(0, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(1, fixture.Handoff.InitiateCallCount);

        var durableSecondary = failedPrimary with
        {
            PaymentAttemptId = replacementAttemptId,
            ProviderCode = "AUB",
            ProviderProduct = ProviderProductCode.AubQrPh,
            ProviderSessionId = "1234567890123456",
            ProviderReference = "AUB-TXN-RESTART-1",
            SessionStatus = "PENDING",
            RedirectUrl = null,
            QrPayload = "000201010212restart-qr",
            QrImageUrl = "https://aub.test/qr/restart",
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(15),
            MerchantProfileCode = "AUB_DEV",
            MerchantOrderReference = "EP_RESTART_FALLBACK_0001",
            FallbackProviderCode = null,
            DispatchState = "DISPATCH_CONFIRMED",
            ResponsePayloadJson = "{}"
        };
        fixture.ProviderSessions.LatestProviderSessionByParking = durableSecondary;
        fixture.ProviderSessions.LatestProviderSessionByPaymentAttempt = durableSecondary;
        fixture.CentralPms.PaymentAttemptStatusResult =
            CentralPmsWebPayResult<CentralPmsWebPayPaymentAttemptStatus>.Success(
                requestedStatus with
                {
                    PaymentAttemptId = replacementAttemptId,
                    PaymentProvider = "AUB",
                    PaymentStatus = "REQUESTED"
                });

        var replay = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.True(replay.Succeeded);
        Assert.Equal("AUB", replay.Response!.SelectedProviderCode);
        Assert.Equal(replacementAttemptId, replay.Response.PaymentAttemptId);
        Assert.Equal(1, fixture.Handoff.InitiateCallCount);
        Assert.Equal(1, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(0, fixture.CentralPms.FinalizePaymentAttemptCallCount);
    }

    [Fact]
    public async Task WebPayPaymentIntent_FallbackReplay_ReusesDistinctAubAttemptOnFrozenSnapshot()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        var replacementAttemptId = Guid.Parse("88888888-8888-8888-8888-888888888888");
        var refreshedTariffSnapshotId = Guid.Parse("99999999-9999-9999-9999-999999999998");
        var originalParking = Assert.IsType<CentralPmsResolvedParking>(fixture.CentralPms.ResolveResult.Value);
        var frozenReplacementParking = originalParking with
        {
            TariffSnapshotId = refreshedTariffSnapshotId,
            EffectiveTariffSnapshotId = refreshedTariffSnapshotId
        };
        fixture.CentralPms.EnqueueResolveResult(
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(originalParking));
        fixture.CentralPms.EnqueueResolveResult(
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(frozenReplacementParking));
        fixture.ProviderSessions.LatestProviderSessionByParking =
            VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
            {
                PaymentAttemptId = PaymentAttemptId
            };
        var primaryStatus = Assert.IsType<CentralPmsWebPayPaymentAttemptStatus>(
            fixture.CentralPms.PaymentAttemptStatusResult.Value);
        fixture.CentralPms.EnqueueCreateAttemptResult(
            CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Success(
                new CentralPmsPaymentAttempt(
                    replacementAttemptId,
                    "REQUESTED",
                    "AUB_QRPH",
                    WasReused: false)));

        var initial = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.True(initial.Succeeded);
        Assert.Equal(replacementAttemptId, initial.Response!.PaymentAttemptId);
        Assert.Equal(refreshedTariffSnapshotId, initial.Response.TariffSnapshotId);
        Assert.Equal(1, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(1, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(1, fixture.Handoff.InitiateCallCount);

        var durableSecondary = VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
        {
            PaymentAttemptId = replacementAttemptId,
            ProviderCode = "AUB",
            ProviderProduct = ProviderProductCode.AubQrPh,
            ProviderSessionId = "1234567890123456",
            ProviderReference = "AUB-TXN-FROZEN-1",
            SessionStatus = "PENDING",
            RedirectUrl = null,
            QrPayload = "000201010212frozen-fallback-qr",
            QrImageUrl = "https://aub.test/qr/frozen-fallback",
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(15),
            MerchantProfileCode = "AUB_DEV",
            MerchantOrderReference = "EP_FROZEN_FALLBACK_0001",
            FallbackProviderCode = null,
            DispatchState = "DISPATCH_CONFIRMED",
            ResponsePayloadJson = "{}",
            AmountMinorUnits = 12500,
            CurrencyCode = "PHP"
        };
        fixture.ProviderSessions.LatestProviderSessionByParking = durableSecondary;
        fixture.ProviderSessions.LatestProviderSessionByPaymentAttempt = durableSecondary;
        fixture.CentralPms.ResolveResult =
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(frozenReplacementParking);
        fixture.CentralPms.PaymentAttemptStatusResult =
            CentralPmsWebPayResult<CentralPmsWebPayPaymentAttemptStatus>.Success(
                primaryStatus with
                {
                    PaymentAttemptId = replacementAttemptId,
                    TariffSnapshotId = refreshedTariffSnapshotId,
                    AmountMinorUnits = 12500,
                    PaymentProvider = "AUB",
                    PaymentStatus = "REQUESTED"
                });

        var replay = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.True(replay.Succeeded);
        Assert.Equal(replacementAttemptId, replay.Response!.PaymentAttemptId);
        Assert.Equal(refreshedTariffSnapshotId, replay.Response.TariffSnapshotId);
        Assert.Equal("AUB", replay.Response.SelectedProviderCode);
        Assert.Equal("PERSISTED_PROVIDER_SESSION_REUSED", replay.Response.RoutingReason);
        Assert.Equal("000201010212frozen-fallback-qr", replay.Response.Handoff.QrPayload);
        Assert.Equal(1, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(1, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(1, fixture.Handoff.InitiateCallCount);
    }

    private static string ResolveExpectedRail(string provider) =>
        string.Equals(provider, "AUB", StringComparison.OrdinalIgnoreCase)
            ? "AUB_QRPH"
            : "PAYMONGO_CHECKOUT_SESSION";

    [Theory]
    [InlineData("PAYMONGO", "AUB", "AUB", "AUB_QRPH")]
    public async Task WebPayPaymentIntent_WhenPreviousPrimaryIsVerifiedNonCollectible_SelectsSecondaryForNewAttempt(
        string primary,
        string secondary,
        string expectedSelected,
        string expectedProviderProduct)
    {
        var fixture = CreateFixture("QRPH", primary, secondary);
        fixture.ProviderSessions.LatestProviderSessionByParking = TerminalProviderSession(primary, secondary);

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(expectedSelected, result.Response!.SelectedProviderCode);
        Assert.Null(result.Response.FallbackProviderCode);
        Assert.Equal("FALLBACK_PROVIDER_SELECTED_VERIFIED_NONCOLLECTIBLE", result.Response.RoutingReason);
        Assert.Equal(expectedProviderProduct, fixture.CapturedInitiateRequest!.ProviderProduct);
        Assert.DoesNotContain("fallback_provider_code", fixture.CapturedInitiateRequest.Metadata.Keys);
    }

    [Fact]
    public async Task WebPayPaymentIntent_WhenPreviousDispatchIsUncertain_DoesNotCreateSecondaryOrder()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        fixture.ProviderSessions.LatestProviderSessionByParking = TerminalProviderSession(
            "PAYMONGO",
            "AUB") with { DispatchState = "DISPATCHING" };

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(409, result.Error!.StatusCode);
        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_RECONCILIATION_REQUIRED", result.Error.ErrorCode);
        Assert.Equal("PAYMONGO", result.Error.SelectedProviderCode);
        Assert.False(fixture.CreatePaymentAttemptWasCalled);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    [Fact]
    public async Task WebPayPaymentIntent_WhenPersistedCreateRejectionEvidenceIsNotAllowlisted_RequiresReconciliation()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        fixture.ProviderSessions.LatestProviderSessionByParking =
            VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
            {
                ResponsePayloadJson =
                    "{\"failure_classification\":\"VERIFIED_CREATE_REJECTED_NO_ORDER\",\"failure_evidence_code\":\"PAYMONGO_CREATE_REJECTED_NO_ORDER\",\"provider_http_status\":401,\"provider_diagnostic_code\":\"PAYMONGO_ERROR_ENVELOPE_VALID\",\"provider_reason_code\":\"unsupported_auth_code\",\"provider_operation\":\"CREATE\",\"provider_failure_stage\":\"CREATE_HTTP_RESPONSE\",\"error_envelope_complete\":true,\"contradictory_order_evidence\":false}"
            };

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(409, result.Error!.StatusCode);
        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_RECONCILIATION_REQUIRED", result.Error.ErrorCode);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
        Assert.False(fixture.CreatePaymentAttemptWasCalled);
    }

    [Fact]
    public async Task WebPayPaymentIntent_WhenAuthenticationRejectionCameFromInquiry_CannotAuthorizeCreateFallback()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        var inquiryEvidence = VerifiedCreateRejectedProviderSession("PAYMONGO", "AUB") with
        {
            ResponsePayloadJson =
                "{\"failure_classification\":\"VERIFIED_CREATE_REJECTED_NO_ORDER\",\"failure_evidence_code\":\"PAYMONGO_CREATE_REJECTED_NO_ORDER\",\"provider_http_status\":401,\"provider_diagnostic_code\":\"PAYMONGO_ERROR_ENVELOPE_VALID\",\"provider_reason_code\":\"api_key_not_found\",\"provider_operation\":\"INQUIRY\",\"provider_failure_stage\":\"INQUIRY_HTTP_RESPONSE\",\"error_envelope_complete\":true,\"contradictory_order_evidence\":false}"
        };
        fixture.ProviderSessions.LatestProviderSessionByParking = inquiryEvidence;

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_RECONCILIATION_REQUIRED", result.Error!.ErrorCode);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
        Assert.False(fixture.CreatePaymentAttemptWasCalled);
    }

    [Fact]
    public async Task WebPayPaymentIntent_WhenPersistedCollectibleHandoffDoesNotMatchCentralAttempt_BlocksProviderDispatch()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        fixture.ProviderSessions.LatestProviderSessionByParking = TerminalProviderSession(
            "AUB",
            null) with
        {
            PaymentAttemptId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            SessionStatus = "PENDING",
            DispatchState = "DISPATCH_CONFIRMED",
            RedirectUrl = "https://payments.test/existing-collectible-handoff"
        };

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(409, result.Error!.StatusCode);
        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_RECONCILIATION_REQUIRED", result.Error.ErrorCode);
        Assert.Equal(1, fixture.CentralPms.GetPaymentAttemptStatusCallCount);
        Assert.False(fixture.CreatePaymentAttemptWasCalled);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    [Theory]
    [InlineData("PAYMONGO", "AUB", "https://payments.test/existing-primary-checkout", null)]
    [InlineData("AUB", "PAYMONGO", null, "000201010212existing-primary-aub")]
    public async Task WebPayPaymentIntent_WhenConfiguredPrimaryHandoffIsCollectible_UsesCentralConflictResumePath(
        string primary,
        string secondary,
        string? redirectUrl,
        string? qrPayload)
    {
        var fixture = CreateFixture("QRPH", primary, secondary);
        var primarySession = TerminalProviderSession(primary, secondary) with
        {
            PaymentAttemptId = PaymentAttemptId,
            ProviderSessionId = primary == "AUB" ? "aub-existing-primary" : "cs_existing_primary",
            SessionStatus = "PENDING",
            DispatchState = "DISPATCH_CONFIRMED",
            RedirectUrl = redirectUrl,
            QrPayload = qrPayload,
            QrImageUrl = qrPayload is null ? null : "https://payments.test/existing-primary-aub.png",
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(15)
        };
        fixture.ProviderSessions.LatestProviderSessionByParking = primarySession;
        fixture.ProviderSessions.LatestProviderSessionByPaymentAttempt = primarySession;
        fixture.CentralPms.CreateAttemptResult =
            CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Failure(
                new CentralPmsWebPayError(
                    409,
                    "ACTIVE_PAYMENT_ATTEMPT_EXISTS",
                    "An active payment attempt already exists for parking session.",
                    false,
                    CorrelationId,
                    PaymentAttemptId));

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("ACTIVE_PAYMENT_ATTEMPT_EXISTS", result.Error!.ErrorCode);
        Assert.Equal(PaymentAttemptId, result.Error.PaymentAttemptId);
        Assert.Equal(primary, result.Error.SelectedProviderCode);
        Assert.Equal(secondary, result.Error.FallbackProviderCode);
        Assert.Equal(redirectUrl, result.Error.Handoff!.HandoffUrl);
        Assert.Equal(qrPayload, result.Error.Handoff.QrPayload);
        Assert.Equal(1, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(0, fixture.CentralPms.GetPaymentAttemptStatusCallCount);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    [Theory]
    [InlineData("PAYMONGO", "AUB", null, "000201010212existing-secondary-aub")]
    [InlineData("AUB", "PAYMONGO", "https://payments.test/existing-secondary-checkout", null)]
    public async Task WebPayPaymentIntent_WhenConfiguredSecondaryHandoffIsCollectible_ReusesWithoutCreateOrDispatch(
        string primary,
        string secondary,
        string? redirectUrl,
        string? qrPayload)
    {
        var fixture = CreateFixture("QRPH", primary, secondary);
        var secondarySession = TerminalProviderSession(secondary, null) with
        {
            PaymentAttemptId = PaymentAttemptId,
            ProviderSessionId = secondary == "AUB" ? "aub-existing-secondary" : "cs_existing_secondary",
            SessionStatus = "PENDING",
            DispatchState = "DISPATCH_CONFIRMED",
            RedirectUrl = redirectUrl,
            QrPayload = qrPayload,
            QrImageUrl = qrPayload is null ? null : "https://payments.test/existing-secondary-aub.png",
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(15)
        };
        fixture.ProviderSessions.LatestProviderSessionByParking = secondarySession;
        var status = Assert.IsType<CentralPmsWebPayPaymentAttemptStatus>(
            fixture.CentralPms.PaymentAttemptStatusResult.Value);
        fixture.CentralPms.PaymentAttemptStatusResult =
            CentralPmsWebPayResult<CentralPmsWebPayPaymentAttemptStatus>.Success(
                status with { PaymentProvider = secondary });

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(PaymentAttemptId, result.Response!.PaymentAttemptId);
        Assert.Equal(secondary, result.Response.SelectedProviderCode);
        Assert.Equal("PERSISTED_PROVIDER_SESSION_REUSED", result.Response.RoutingReason);
        Assert.Equal(redirectUrl, result.Response.Handoff.HandoffUrl);
        Assert.Equal(qrPayload, result.Response.Handoff.QrPayload);
        Assert.Equal(0, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(1, fixture.CentralPms.GetPaymentAttemptStatusCallCount);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    [Fact]
    public async Task WebPayPaymentIntent_WhenLegacyAubHandoffIsCollectible_ReusesRecordedBindingWithoutNewInitiation()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        var legacySession = TerminalProviderSession("AUB", null) with
        {
            PaymentAttemptId = PaymentAttemptId,
            ProviderProduct = "AUB_QRPH_DEV",
            ProviderSessionId = "aub-existing-legacy",
            SessionStatus = "PENDING",
            DispatchState = "DISPATCH_CONFIRMED",
            QrPayload = "000201010212existing-legacy-aub",
            QrImageUrl = "https://payments.test/existing-legacy-aub.png",
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(15)
        };
        fixture.ProviderSessions.LatestProviderSessionByParking = legacySession;
        var status = Assert.IsType<CentralPmsWebPayPaymentAttemptStatus>(
            fixture.CentralPms.PaymentAttemptStatusResult.Value);
        fixture.CentralPms.PaymentAttemptStatusResult =
            CentralPmsWebPayResult<CentralPmsWebPayPaymentAttemptStatus>.Success(
                status with { PaymentProvider = "AUB" });

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(PaymentAttemptId, result.Response!.PaymentAttemptId);
        Assert.Equal("AUB", result.Response.SelectedProviderCode);
        Assert.Equal("PERSISTED_PROVIDER_SESSION_REUSED", result.Response.RoutingReason);
        Assert.Equal(0, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(1, fixture.CentralPms.GetPaymentAttemptStatusCallCount);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    [Theory]
    [InlineData("AUB", "PAYMONGO", null)]
    [InlineData("AUB", "PAYMONGO", "PAYMONGO")]
    public async Task WebPayPaymentIntent_WhenSecondaryIsVerifiedNonCollectible_ReturnsProviderOrderExhausted(
        string primary,
        string secondary,
        string? persistedFallback)
    {
        var fixture = CreateFixture("QRPH", primary, secondary);
        fixture.ProviderSessions.LatestProviderSessionByParking = TerminalProviderSession(
            secondary,
            persistedFallback);

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(503, result.Error!.StatusCode);
        Assert.Equal("PAYMENT_PROVIDER_ORDER_EXHAUSTED", result.Error.ErrorCode);
        Assert.Equal(secondary, result.Error.SelectedProviderCode);
        Assert.Equal(persistedFallback, result.Error.FallbackProviderCode);
        Assert.False(fixture.CreatePaymentAttemptWasCalled);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    [Fact]
    public async Task WebPayPaymentIntent_WhenSecondaryAlsoFailedBeforeDispatch_DoesNotLoopBackToPrimary()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        fixture.ProviderSessions.LatestProviderSessionByParking =
            ConclusivePreDispatchProviderSession("AUB", fallback: null);

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(503, result.Error!.StatusCode);
        Assert.Equal("PAYMENT_PROVIDER_ORDER_EXHAUSTED", result.Error.ErrorCode);
        Assert.Equal("AUB", result.Error.SelectedProviderCode);
        Assert.False(fixture.CreatePaymentAttemptWasCalled);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    [Fact]
    public async Task WebPayPaymentIntent_WhenSecondaryConfirmedCreateRejected_DoesNotLoopBackToPrimary()
    {
        var fixture = CreateFixture("QRPH", "AUB", "PAYMONGO");
        fixture.ProviderSessions.LatestProviderSessionByParking =
            VerifiedCreateRejectedProviderSession("PAYMONGO", fallback: null);

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(503, result.Error!.StatusCode);
        Assert.Equal("PAYMENT_PROVIDER_ORDER_EXHAUSTED", result.Error.ErrorCode);
        Assert.Equal("PAYMONGO", result.Error.SelectedProviderCode);
        Assert.False(fixture.CreatePaymentAttemptWasCalled);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    [Fact]
    public async Task WebPayPaymentIntent_WhenAubFailureDoesNotProveOrderNoncollectible_RefusesSecondaryOrder()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        fixture.ProviderSessions.LatestProviderSessionByParking = TerminalProviderSession("AUB", null) with
        {
            SessionStatus = "FAILED"
        };

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(409, result.Error!.StatusCode);
        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_RECONCILIATION_REQUIRED", result.Error.ErrorCode);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
        Assert.False(fixture.CreatePaymentAttemptWasCalled);
    }

    /// <summary>
    /// Verifies current-day PayMongo checkout display text uses parker-facing context instead of internal UUIDs.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenCreatingPayMongoCheckoutForMay23Ticket_UsesParkerFriendlyDisplayText()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        fixture.CentralPms.ResolveResult = CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(
            new CentralPmsResolvedParking(
                ParkingSessionId,
                TariffSnapshotId,
                10000,
                "PHP",
                "25831de5-7144-4a34-a6ea-4ef2bd65c89c",
                CorrelationId,
                SiteName: "WebPay Test Site 2026-05-23",
                TicketReference: "WEBPAY-20260523-FRESH-001",
                PlateNumber: "WEBPAY001",
                SiteGroupId: SiteGroupId,
                SiteId: SiteId));

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.True(result.Succeeded);
        var request = fixture.CapturedInitiateRequest!;
        Assert.Equal("PAYMONGO", result.Response!.SelectedProviderCode);
        Assert.Equal("ExitPass Parking Fee", request.CustomerDisplayName);
        Assert.Equal("Site: WebPay Test Site 2026-05-23", request.Description);
        Assert.DoesNotContain("WEBPAY-20260523-FRESH-001", request.CustomerDisplayName);
        Assert.DoesNotContain("WEBPAY-20260523-FRESH-001", request.Description);
        Assert.DoesNotContain("WEBPAY001", request.Description);
        Assert.DoesNotContain("Amount:", request.Description);
        Assert.DoesNotContain("PHP 100.00", request.Description);
        Assert.DoesNotMatch(GuidPattern, request.CustomerDisplayName);
        Assert.DoesNotMatch(GuidPattern, request.Description);
        Assert.Equal(PaymentAttemptId.ToString(), request.Metadata["payment_attempt_id"]);
        Assert.Equal(ParkingSessionId.ToString(), request.Metadata["parking_session_id"]);
        Assert.Equal(TariffSnapshotId.ToString(), request.Metadata["tariff_snapshot_id"]);
        Assert.Equal(CorrelationId.ToString(), request.Metadata["correlation_id"]);
        Assert.DoesNotContain("ticket_reference", request.Metadata.Keys);
        Assert.DoesNotContain("plate_number", request.Metadata.Keys);
        Assert.StartsWith("https://webpay.public.test/webpay/payment-return?", request.SuccessUrl);
        Assert.Contains($"paymentAttemptId={PaymentAttemptId}", request.SuccessUrl);
        Assert.Contains($"correlationId={CorrelationId}", request.SuccessUrl);
        Assert.Contains("result=success", request.SuccessUrl);
        Assert.DoesNotContain("ticketReference=", request.SuccessUrl);
        Assert.DoesNotContain("plateNumber=", request.SuccessUrl);
        Assert.StartsWith("https://webpay.public.test/webpay/payment-cancelled?", request.CancelUrl);
        Assert.Contains($"paymentAttemptId={PaymentAttemptId}", request.CancelUrl);
        Assert.Contains($"correlationId={CorrelationId}", request.CancelUrl);
        Assert.Contains("result=cancelled", request.CancelUrl);
        Assert.DoesNotContain("ticketReference=", request.CancelUrl);
        Assert.DoesNotContain("plateNumber=", request.CancelUrl);
    }

    /// <summary>
    /// Verifies a plate-originated checkout uses only its durable payment-attempt return identity.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenCreatingPlateOnlyCheckout_UsesPaymentAttemptInReturnUrls()
    {
        var fixture = CreateFixture("CARD", "PAYMONGO", null);
        fixture.CentralPms.ResolveResult = CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(
            new CentralPmsResolvedParking(
                ParkingSessionId,
                TariffSnapshotId,
                2500,
                "PHP",
                "HIKCENTRAL",
                CorrelationId,
                SiteName: "Restart 35 Site A",
                TicketReference: null,
                PlateNumber: "R35-PLATE-A",
                SiteGroupId: SiteGroupId,
                SiteId: SiteId));

        var result = await fixture.Sut.HandleAsync(DefaultRequest("CARD"), CancellationToken.None);

        Assert.True(result.Succeeded);
        var request = fixture.CapturedInitiateRequest!;
        Assert.Contains($"paymentAttemptId={PaymentAttemptId}", request.SuccessUrl);
        Assert.Contains($"paymentAttemptId={PaymentAttemptId}", request.CancelUrl);
        Assert.DoesNotContain("plateNumber=", request.SuccessUrl);
        Assert.DoesNotContain("plateNumber=", request.CancelUrl);
        Assert.DoesNotContain("ticketReference=", request.SuccessUrl);
        Assert.DoesNotContain("ticketReference=", request.CancelUrl);
    }

    /// <summary>
    /// Verifies expired historical tariff data is rejected without weakening Central PMS eligibility.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenHistoricalMay21TariffIsRejected_ReturnsTariffEligibilityError()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        fixture.CentralPms.ResolveResult = CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(
            new CentralPmsResolvedParking(
                ParkingSessionId,
                TariffSnapshotId,
                10000,
                "PHP",
                "25831de5-7144-4a34-a6ea-4ef2bd65c89c",
                CorrelationId,
                SiteName: "WebPay Test Site 2026-05-21",
                TicketReference: "WEBPAY-20260521-FRESH-001",
                PlateNumber: "WEBPAY001",
                SiteGroupId: SiteGroupId,
                SiteId: SiteId));
        fixture.CentralPms.CreateAttemptResult = CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Failure(
            new CentralPmsWebPayError(
                409,
                "TARIFF_SNAPSHOT_INVALID",
                "Tariff snapshot is not eligible for payment.",
                false,
                CorrelationId));

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(409, result.Error!.StatusCode);
        Assert.Equal("TARIFF_SNAPSHOT_INVALID", result.Error.ErrorCode);
        Assert.Contains("not eligible", result.Error.Message);
        Assert.Equal("PAYMONGO_CHECKOUT_SESSION", fixture.CapturedPaymentProvider);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    /// <summary>
    /// Verifies expired payable basis errors are surfaced as recoverable refresh-required results.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenCentralPmsRequiresPayableBasisRefresh_ReturnsRecoverableRefreshError()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        fixture.CentralPms.CreateAttemptResult = CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Failure(
            new CentralPmsWebPayError(
                409,
                "PAYABLE_BASIS_REFRESH_REQUIRED",
                "Tariff snapshot has expired. Refresh the payable basis before retrying payment.",
                true,
                CorrelationId,
                ParkingSessionId));

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(409, result.Error!.StatusCode);
        Assert.Equal("PAYABLE_BASIS_REFRESH_REQUIRED", result.Error.ErrorCode);
        Assert.True(result.Error.Retryable);
        Assert.Contains("Refresh", result.Error.Message);
        Assert.Equal("PAYMONGO_CHECKOUT_SESSION", fixture.CapturedPaymentProvider);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    /// <summary>
    /// Verifies a browser-held payable basis is submitted to Central PMS so expired snapshots surface as refresh-required.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenBrowserHeldSnapshotDiffersButAmountMatches_DelegatesEligibilityToCentralPms()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        var browserHeldTariffSnapshotId = Guid.Parse("77777777-7777-7777-7777-777777777777");
        var request = DefaultRequest("QRPH");
        request.TariffSnapshotId = browserHeldTariffSnapshotId;
        request.ExpectedAmountMinorUnits = 12500;
        fixture.CentralPms.CreateAttemptResult = CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Failure(
            new CentralPmsWebPayError(
                409,
                "PAYABLE_BASIS_REFRESH_REQUIRED",
                "Tariff snapshot has expired. Refresh the payable basis before retrying payment.",
                true,
                CorrelationId,
                ParkingSessionId));

        var result = await fixture.Sut.HandleAsync(request, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(409, result.Error!.StatusCode);
        Assert.Equal("PAYABLE_BASIS_REFRESH_REQUIRED", result.Error.ErrorCode);
        Assert.True(result.Error.Retryable);
        Assert.Equal(1, fixture.CentralPms.ResolveVendorParkingCallCount);
        Assert.Equal(1, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(browserHeldTariffSnapshotId, fixture.CentralPms.CapturedTariffSnapshotIds.Single());
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    /// <summary>
    /// Verifies WebPay cannot create a payment attempt against a stale payable basis after coupon or statutory changes.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenExpectedPayableBasisDoesNotMatchCurrentCentralPmsBasis_ReturnsLockedError()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        var request = DefaultRequest("QRPH");
        request.TariffSnapshotId = Guid.Parse("77777777-7777-7777-7777-777777777777");
        request.ExpectedAmountMinorUnits = 7500;

        var result = await fixture.Sut.HandleAsync(request, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(409, result.Error!.StatusCode);
        Assert.Equal("PAYABLE_BASIS_LOCKED", result.Error.ErrorCode);
        Assert.False(fixture.CreatePaymentAttemptWasCalled);
        Assert.Null(fixture.CapturedRouteRequest);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    /// <summary>
    /// Verifies unsupported methods are rejected before vendor resolution, routing, attempt creation, or handoff.
    /// </summary>
    [Theory]
    [InlineData("BANK_TRANSFER")]
    [InlineData("PAYPAL")]
    public async Task WebPayPaymentIntent_WhenUnsupportedMethodRequested_ReturnsUnsupportedPaymentMethod(string paymentMethod)
    {
        var fixture = CreateFixture(paymentMethod, "PAYMONGO", null);

        var result = await fixture.Sut.HandleAsync(DefaultRequest(paymentMethod), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(422, result.Error!.StatusCode);
        Assert.Equal("UNSUPPORTED_PAYMENT_METHOD", result.Error.ErrorCode);
        Assert.Equal(paymentMethod, result.Error.PaymentMethod);
        Assert.False(fixture.ResolveVendorParkingWasCalled);
        Assert.Null(fixture.CapturedRouteRequest);
        Assert.False(fixture.CreatePaymentAttemptWasCalled);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    /// <summary>
    /// Verifies the WebPay browser cannot override the administrator-managed QRPh provider order.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenQrphPreferredProviderIsSupplied_IgnoresBrowserOverride()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB", routingReason: "PRIMARY_PROVIDER_SELECTED");
        var request = DefaultRequest("QRPH");
        request.PreferredProviderCode = "AUB";

        var result = await fixture.Sut.HandleAsync(request, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal("PAYMONGO", result.Response!.SelectedProviderCode);
        Assert.Null(fixture.CapturedRouteRequest!.PreferredProviderCode);
        Assert.Equal("PRIMARY_PROVIDER_SELECTED", result.Response.RoutingReason);
    }

    /// <summary>
    /// Verifies unsupported preferred provider routes fail deterministically before attempt creation.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenPreferredProviderUnsupported_ReturnsValidationError()
    {
        var fixture = CreateFixture("GCASH", null, null, isRouted: false, errorCode: "PREFERRED_PROVIDER_UNSUPPORTED");
        var request = DefaultRequest("GCASH");
        request.PreferredProviderCode = "UNSUPPORTED";

        var result = await fixture.Sut.HandleAsync(request, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(422, result.Error!.StatusCode);
        Assert.Equal("PREFERRED_PROVIDER_UNSUPPORTED", result.Error.ErrorCode);
        Assert.False(fixture.CreatePaymentAttemptWasCalled);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    /// <summary>
    /// Verifies provider rail mappings reject unsupported combinations before creating a payment attempt.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenProviderRailMappingIsUnsupported_ReturnsDeterministicError()
    {
        var fixture = CreateFixture("QRPH", null, null, isRouted: false, errorCode: "PAYMENT_PROVIDER_MAPPING_NOT_SUPPORTED");

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(422, result.Error!.StatusCode);
        Assert.Equal("PAYMENT_PROVIDER_MAPPING_NOT_SUPPORTED", result.Error.ErrorCode);
        Assert.False(fixture.CreatePaymentAttemptWasCalled);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    /// <summary>
    /// Verifies provider configuration failures return diagnosable payment-intent errors.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenProviderHandoffConfigurationFails_ReturnsProviderDiagnostics()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        fixture.Handoff.ExceptionToThrow = new InvalidOperationException("PayMongo checkout configuration is required.");

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(502, result.Error!.StatusCode);
        Assert.Equal("PAYMENT_PROVIDER_CONFIGURATION_ERROR", result.Error.ErrorCode);
        Assert.Equal("PAYMONGO", result.Error.SelectedProviderCode);
        Assert.Null(result.Error.FallbackProviderCode);
        Assert.Equal("PAYMONGO_CHECKOUT_SESSION", result.Error.ProviderProduct);
        Assert.Equal(PaymentAttemptId, result.Error.PaymentAttemptId);
        Assert.Contains("PayMongo checkout configuration is required.", result.Error.Message);
    }

    /// <summary>
    /// Verifies PayMongo hosted checkout creation fails closed when no public WebPay return base URL is configured.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenWebPayPublicBaseUrlIsMissing_ReturnsProviderDiagnosticsWithoutHandoff()
    {
        var fixture = CreateFixture(
            "QRPH",
            "PAYMONGO",
            null,
            returnUrlOptions: new WebPayReturnUrlOptions
            {
                PublicBaseUrl = string.Empty,
                PaymentSuccessPath = "/webpay/payment-return",
                PaymentCancelPath = "/webpay/payment-cancelled"
            });

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(502, result.Error!.StatusCode);
        Assert.Equal("PAYMENT_PROVIDER_CONFIGURATION_ERROR", result.Error.ErrorCode);
        Assert.Equal("PAYMONGO", result.Error.SelectedProviderCode);
        Assert.Equal("PAYMONGO_CHECKOUT_SESSION", result.Error.ProviderProduct);
        Assert.Contains("WEBPAY_PUBLIC_BASE_URL", result.Error.Message);
        Assert.True(fixture.CreatePaymentAttemptWasCalled);
        Assert.Null(fixture.CapturedInitiateRequest);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    /// <summary>
    /// Verifies ticketReference works without QR source metadata.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenTicketReferenceProvided_DoesNotRequireQrSourceMetadata()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        var request = DefaultRequest("QRPH");
        request.PlateNumber = null;
        request.TicketReference = "TICKET-QR-NORMALIZED-001";

        var result = await fixture.Sut.HandleAsync(request, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal("TICKET-QR-NORMALIZED-001", fixture.CapturedTicketReference);
        Assert.Equal(CorrelationId, result.Response!.CorrelationId);
    }

    /// <summary>
    /// Verifies missing plate and ticket data returns a bad request.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenPlateAndTicketMissing_ReturnsBadRequest()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        var request = DefaultRequest("QRPH");
        request.PlateNumber = null;
        request.TicketReference = null;

        var result = await fixture.Sut.HandleAsync(request, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(400, result.Error!.StatusCode);
        Assert.False(fixture.ResolveVendorParkingWasCalled);
    }

    /// <summary>
    /// Verifies vendor not found maps to a 404 response without provider routing.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenVendorNotFound_ReturnsNotFound()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        fixture.CentralPms.ResolveResult = CentralPmsWebPayResult<CentralPmsResolvedParking>.Failure(
            new CentralPmsWebPayError(404, "SESSION_NOT_FOUND", "Vendor parking session was not found.", false));

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(404, result.Error!.StatusCode);
        Assert.Equal("SESSION_NOT_FOUND", result.Error.ErrorCode);
        Assert.Null(fixture.CapturedRouteRequest);
    }

    /// <summary>
    /// Verifies active payment attempt conflicts remain conflicts and do not start a provider handoff.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenCentralPmsReturnsActivePaymentAttemptConflict_Returns409()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        fixture.CentralPms.CreateAttemptResult = CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Failure(
            new CentralPmsWebPayError(
                409,
                "ACTIVE_PAYMENT_ATTEMPT_EXISTS",
                "An active payment attempt already exists for parking session.",
                false,
                CorrelationId));

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(409, result.Error!.StatusCode);
        Assert.Equal("ACTIVE_PAYMENT_ATTEMPT_EXISTS", result.Error.ErrorCode);
        Assert.Equal(CorrelationId, result.Error.CorrelationId);
        Assert.True(fixture.CreatePaymentAttemptWasCalled);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    /// <summary>
    /// Verifies active payment conflicts surface an existing provider checkout URL without creating a new handoff.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenActivePaymentAttemptHasProviderSession_ReturnsResumeHandoff()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        fixture.CentralPms.CreateAttemptResult = CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Failure(
            new CentralPmsWebPayError(
                409,
                "ACTIVE_PAYMENT_ATTEMPT_EXISTS",
                "An active payment attempt already exists for parking session.",
                false,
                CorrelationId));
        fixture.ProviderSessions.LatestActiveProviderSession = new ProviderSessionRecord(
            Guid.Parse("99999999-9999-9999-9999-999999999999"),
            PaymentAttemptId,
            "PAYMONGO",
            "PAYMONGO_CHECKOUT_SESSION",
            "cs_test_existing",
            "pi_test_existing",
            "PENDING",
            "https://payments.test/existing-checkout",
            null,
            DateTimeOffset.UtcNow.AddMinutes(15),
            "existing-idempotency-key",
            CorrelationId,
            "{}",
            "{}",
            DateTimeOffset.UtcNow);

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("ACTIVE_PAYMENT_ATTEMPT_EXISTS", result.Error!.ErrorCode);
        Assert.Equal(PaymentAttemptId, result.Error.PaymentAttemptId);
        Assert.Equal("https://payments.test/existing-checkout", result.Error.Handoff!.HandoffUrl);
        Assert.Equal(12500, result.Error.AmountMinorUnits);
        Assert.Equal("PHP", result.Error.Currency);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    /// <summary>
    /// Verifies active AUB QRPh attempts return their persisted browser-safe QR handoff and provider binding.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenActiveAubAttemptHasQrSession_ReturnsResumeQrHandoff()
    {
        var fixture = CreateFixture("QRPH", "AUB", "PAYMONGO");
        fixture.CentralPms.CreateAttemptResult = CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Failure(
            new CentralPmsWebPayError(
                409,
                "ACTIVE_PAYMENT_ATTEMPT_EXISTS",
                "An active payment attempt already exists for parking session.",
                false,
                CorrelationId));
        fixture.ProviderSessions.LatestActiveProviderSession = new ProviderSessionRecord(
            Guid.Parse("99999999-9999-9999-9999-999999999998"),
            PaymentAttemptId,
            "AUB",
            "AUB_QRPH",
            "aub_invoice_existing",
            "EPexisting",
            "PENDING",
            null,
            "000201010212...AUB-EXISTING",
            DateTimeOffset.UtcNow.AddMinutes(10),
            "existing-aub-idempotency-key",
            CorrelationId,
            "{}",
            "{}",
            DateTimeOffset.UtcNow,
            AmountMinorUnits: 12500,
            CurrencyCode: "PHP",
            FallbackProviderCode: "PAYMONGO",
            DispatchState: "DISPATCH_CONFIRMED",
            QrImageUrl: "https://payments.test/aub-qr.png");

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("ACTIVE_PAYMENT_ATTEMPT_EXISTS", result.Error!.ErrorCode);
        Assert.Equal("AUB", result.Error.SelectedProviderCode);
        Assert.Equal("PAYMONGO", result.Error.FallbackProviderCode);
        Assert.Equal("AUB_QRPH", result.Error.ProviderProduct);
        Assert.Equal("QrDisplay", result.Error.Handoff!.Type);
        Assert.Equal("000201010212...AUB-EXISTING", result.Error.Handoff.QrPayload);
        Assert.Equal("https://payments.test/aub-qr.png", result.Error.Handoff.QrImageUrl);
        Assert.Null(result.Error.Handoff.HandoffUrl);
        Assert.Equal(0, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    /// <summary>
    /// Verifies Central PMS payment attempt creation or reuse happens before provider handoff creation.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenPlateResolved_ReturnsPaymentHandoff()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(PaymentAttemptId, result.Response!.PaymentAttemptId);
        Assert.Equal(ParkingSessionId, result.Response.ParkingSessionId);
        Assert.Equal(TariffSnapshotId, result.Response.TariffSnapshotId);
        Assert.Equal(12500, result.Response.AmountMinorUnits);
        Assert.Equal("PHP", result.Response.Currency);
        Assert.Equal("https://payments.test/handoff", result.Response.Handoff.HandoffUrl);
        Assert.DoesNotContain("merchantReferenceNumber", SerializePublicResponse(result.Response), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("providerProduct", SerializePublicResponse(result.Response), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("rawResponse", SerializePublicResponse(result.Response), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Verifies identical payment-intent replay reuses durable provider-session evidence before provider initiation.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenPaymentAttemptReplayHasProviderSession_ReturnsExistingHandoffWithoutProviderCall()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        fixture.ProviderSessions.LatestProviderSessionByPaymentAttempt = ExistingProviderSession(
            "cs_test_replay",
            "https://payments.test/replay-checkout",
            "PENDING");

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(PaymentAttemptId, result.Response!.PaymentAttemptId);
        Assert.Equal("PENDING", result.Response.Status);
        Assert.Equal("Pending Payment", result.Response.PaymentStatus);
        Assert.Equal("https://payments.test/replay-checkout", result.Response.Handoff.HandoffUrl);
        Assert.Null(fixture.CapturedInitiateRequest);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    /// <summary>
    /// Verifies restart/resume preserves the provider and route snapshot persisted with the existing order,
    /// even when the administrator has since reversed the configured provider order for new attempts.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenPaymentAttemptReplayRoutePreferenceChanged_UsesPersistedProviderBinding()
    {
        var fixture = CreateFixture("QRPH", "AUB", "PAYMONGO");
        fixture.ProviderSessions.LatestProviderSessionByPaymentAttempt = ExistingProviderSession(
            "cs_test_replay",
            "https://payments.test/replay-checkout",
            "PENDING") with
        {
            ProviderCode = "PAYMONGO",
            FallbackProviderCode = "AUB",
            RoutingPolicyId = Guid.Parse("88888888-8888-8888-8888-888888888888")
        };

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal("PAYMONGO", result.Response!.SelectedProviderCode);
        Assert.Equal("AUB", result.Response.FallbackProviderCode);
        Assert.Equal("PERSISTED_PROVIDER_SESSION_REUSED", result.Response.RoutingReason);
        Assert.Equal("https://payments.test/replay-checkout", result.Response.Handoff.HandoffUrl);
        Assert.Null(fixture.CapturedInitiateRequest);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    /// <summary>
    /// Verifies non-resumable provider-session evidence is reported safely instead of creating a second handoff.
    /// </summary>
    [Theory]
    [InlineData("FAILED")]
    [InlineData("EXPIRED")]
    [InlineData("UNKNOWN")]
    public async Task WebPayPaymentIntent_WhenPaymentAttemptReplayHasNonReusableProviderSession_ReturnsSafeRecovery(
        string sessionStatus)
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        fixture.ProviderSessions.LatestProviderSessionByPaymentAttempt = ExistingProviderSession(
            "cs_test_nonreusable",
            "https://payments.test/nonreusable",
            sessionStatus);

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(409, result.Error!.StatusCode);
        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_NOT_REUSABLE", result.Error.ErrorCode);
        Assert.Equal(PaymentAttemptId, result.Error.PaymentAttemptId);
        Assert.Equal(sessionStatus, result.Error.Status);
        Assert.Null(fixture.CapturedInitiateRequest);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    /// <summary>
    /// Verifies an incomplete durable initiation reservation is reported as in progress instead of starting another handoff.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenPaymentAttemptReplayHasFreshIncompleteProviderReservation_ReturnsInProgress()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        fixture.ProviderSessions.LatestProviderSessionByPaymentAttempt = ExistingProviderSession(
            string.Empty,
            string.Empty,
            "CREATED");

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(409, result.Error!.StatusCode);
        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_IN_PROGRESS", result.Error.ErrorCode);
        Assert.Equal(PaymentAttemptId, result.Error.PaymentAttemptId);
        Assert.Equal("CREATED", result.Error.Status);
        Assert.Null(fixture.CapturedInitiateRequest);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
    }

    /// <summary>
    /// Verifies payment is blocked until the statutory decision has completed Operator Console review.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenStatutoryDecisionAwaitsReview_BlocksPaymentSideEffects()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        fixture.CentralPms.StatutoryDecisionResult = CentralPmsWebPayResult<CentralPmsStatutoryDiscountDecision>.Success(
            StatutoryDecision(
                decisionCommandStatus: "AWAITING_REVIEW",
                decisionResultStatus: "NOT_DECIDED",
                applicationCommandStatus: "NOT_REQUESTED",
                payableBasisReady: false,
                readinessStatus: "AWAITING_REVIEW",
                readinessAction: "POLL_READBACK"));

        var request = DefaultStatutoryPaymentRequest("QRPH");
        var result = await fixture.Sut.HandleAsync(request, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("STATUTORY_DISCOUNT_AWAITING_REVIEW", result.Error!.ErrorCode);
        Assert.Equal(1, fixture.CentralPms.GetStatutoryDiscountDecisionCallCount);
        Assert.False(fixture.CreatePaymentAttemptWasCalled);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    /// <summary>
    /// Verifies rejected statutory decisions never create a payment attempt.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenStatutoryDecisionRejected_BlocksPaymentSideEffects()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        fixture.CentralPms.StatutoryDecisionResult = CentralPmsWebPayResult<CentralPmsStatutoryDiscountDecision>.Success(
            StatutoryDecision(
                decisionResultStatus: "REJECTED",
                applicationCommandStatus: "NOT_REQUESTED",
                payableBasisReady: false,
                readinessStatus: "DECISION_REJECTED",
                readinessAction: "DO_NOT_RETRY"));

        var result = await fixture.Sut.HandleAsync(DefaultStatutoryPaymentRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("STATUTORY_DISCOUNT_DECISION_REJECTED", result.Error!.ErrorCode);
        Assert.False(fixture.CreatePaymentAttemptWasCalled);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    /// <summary>
    /// Verifies approved-but-unapplied decisions require the explicit application-intent path before payment.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenApplicationIntentRequired_BlocksPaymentSideEffects()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        fixture.CentralPms.StatutoryDecisionResult = CentralPmsWebPayResult<CentralPmsStatutoryDiscountDecision>.Success(
            StatutoryDecision(
                applicationCommandStatus: "NOT_REQUESTED",
                payableBasisReady: false,
                readinessStatus: "DECISION_APPROVED_APPLICATION_NOT_REQUESTED",
                readinessAction: "SUBMIT_APPLICATION_INTENT"));

        var result = await fixture.Sut.HandleAsync(DefaultStatutoryPaymentRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("STATUTORY_DISCOUNT_APPLICATION_INTENT_REQUIRED", result.Error!.ErrorCode);
        Assert.False(fixture.CreatePaymentAttemptWasCalled);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    /// <summary>
    /// Verifies in-flight application processing remains pending and does not start a payment.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenApplicationProcessing_BlocksPaymentSideEffects()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        fixture.CentralPms.StatutoryDecisionResult = CentralPmsWebPayResult<CentralPmsStatutoryDiscountDecision>.Success(
            StatutoryDecision(
                applicationCommandStatus: "PROCESSING",
                payableBasisReady: false,
                readinessStatus: "APPLICATION_PROCESSING",
                readinessAction: "POLL_READBACK",
                retryable: true));

        var result = await fixture.Sut.HandleAsync(DefaultStatutoryPaymentRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("STATUTORY_DISCOUNT_APPLICATION_PROCESSING", result.Error!.ErrorCode);
        Assert.True(result.Error.Retryable);
        Assert.False(fixture.CreatePaymentAttemptWasCalled);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    /// <summary>
    /// Verifies retryable Central PMS statutory readback failures block payment and do not call the provider.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenStatutoryReadbackTemporarilyUnavailable_BlocksPaymentSideEffects()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        fixture.CentralPms.StatutoryDecisionResult = CentralPmsWebPayResult<CentralPmsStatutoryDiscountDecision>.Failure(
            new CentralPmsWebPayError(
                503,
                "STATUTORY_DISCOUNT_PAYABLE_BASIS_APPLICATION_TEMPORARILY_UNAVAILABLE",
                "Statutory-discount readback is temporarily unavailable.",
                true,
                CorrelationId));

        var result = await fixture.Sut.HandleAsync(DefaultStatutoryPaymentRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("STATUTORY_DISCOUNT_TEMPORARILY_UNAVAILABLE", result.Error!.ErrorCode);
        Assert.True(result.Error.Retryable);
        Assert.False(fixture.CreatePaymentAttemptWasCalled);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    /// <summary>
    /// Verifies authoritative statutory payable-basis facts must match the requested payment.
    /// </summary>
    [Theory]
    [InlineData("snapshot")]
    [InlineData("amount")]
    [InlineData("currency")]
    [InlineData("session")]
    public async Task WebPayPaymentIntent_WhenStatutoryAppliedFactsMismatch_BlocksPaymentSideEffects(string mismatch)
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        var request = DefaultStatutoryPaymentRequest("QRPH");

        if (mismatch == "snapshot")
        {
            request.TariffSnapshotId = Guid.Parse("77777777-7777-7777-7777-777777777777");
        }
        else if (mismatch == "amount")
        {
            request.ExpectedAmountMinorUnits = 9900;
        }
        else if (mismatch == "currency")
        {
            request.ExpectedCurrency = "USD";
        }
        else
        {
            fixture.CentralPms.StatutoryDecisionResult = CentralPmsWebPayResult<CentralPmsStatutoryDiscountDecision>.Success(
                StatutoryDecision(parkingSessionId: Guid.Parse("88888888-8888-8888-8888-888888888888")));
        }

        var result = await fixture.Sut.HandleAsync(request, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("MISMATCH", result.Error!.ErrorCode, StringComparison.OrdinalIgnoreCase);
        Assert.False(fixture.CreatePaymentAttemptWasCalled);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    /// <summary>
    /// Verifies missing applied statutory payable-basis facts block payment.
    /// </summary>
    [Theory]
    [InlineData("snapshot")]
    [InlineData("amount")]
    [InlineData("currency")]
    public async Task WebPayPaymentIntent_WhenAppliedStatutoryFactsAreMissing_BlocksPaymentSideEffects(string missing)
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        fixture.CentralPms.StatutoryDecisionResult = CentralPmsWebPayResult<CentralPmsStatutoryDiscountDecision>.Success(
            StatutoryDecision(
                appliedTariffSnapshotId: TariffSnapshotId,
                finalAmount: missing == "amount" ? null : 10000,
                currency: missing == "currency" ? null : "PHP",
                omitAppliedTariffSnapshot: missing == "snapshot"));

        var result = await fixture.Sut.HandleAsync(DefaultStatutoryPaymentRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("_MISSING", result.Error!.ErrorCode, StringComparison.OrdinalIgnoreCase);
        Assert.False(fixture.CreatePaymentAttemptWasCalled);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    /// <summary>
    /// Verifies payment is allowed only after Central PMS marks the statutory payable basis ready.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenStatutoryPayableBasisReady_UsesAppliedSnapshotAmountAndCurrency()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        var appliedTariffSnapshotId = Guid.Parse("77777777-7777-7777-7777-777777777777");
        fixture.CentralPms.StatutoryDecisionResult = CentralPmsWebPayResult<CentralPmsStatutoryDiscountDecision>.Success(
            StatutoryDecision(
                appliedTariffSnapshotId: appliedTariffSnapshotId,
                finalAmount: 9500,
                currency: "PHP"));
        var resolvedParking = Assert.IsType<CentralPmsResolvedParking>(fixture.CentralPms.ResolveResult.Value);
        fixture.CentralPms.ResolveResult = CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(
            AppliedStatutoryParking(
                resolvedParking,
                appliedTariffSnapshotId,
                TariffSnapshotId,
                netPayableMinorUnits: 9500));
        var request = DefaultStatutoryPaymentRequest("QRPH");
        request.TariffSnapshotId = appliedTariffSnapshotId;
        request.ExpectedAmountMinorUnits = 9500;
        request.ExpectedCurrency = "PHP";

        var result = await fixture.Sut.HandleAsync(request, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(appliedTariffSnapshotId, result.Response!.TariffSnapshotId);
        Assert.Equal(9500, result.Response.AmountMinorUnits);
        Assert.Equal("PHP", result.Response.Currency);
        Assert.Equal(appliedTariffSnapshotId, fixture.CentralPms.CapturedTariffSnapshotIds.Single());
        Assert.Equal(1, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(1, fixture.Handoff.InitiateCallCount);
    }

    /// <summary>
    /// Verifies safe Central PMS parking summary fields are passed through to WebPay.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenCentralPmsReturnsSummaryFields_MapsThemToResponse()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        fixture.CentralPms.ResolveResult = CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(
            new CentralPmsResolvedParking(
                ParkingSessionId,
                TariffSnapshotId,
                12500,
                "PHP",
                "HIKCENTRAL",
                CorrelationId,
                "Mactan Newtown Parking",
                "TICKET-TEST-023",
                "ABC 1234",
                DateTimeOffset.Parse("2026-05-18T10:42:00+08:00"),
                DateTimeOffset.Parse("2026-05-18T11:15:00+08:00"),
                "Weekend Rate",
                "PAYABLE",
                DateTimeOffset.Parse("2026-05-18T11:30:00+08:00"),
                "Not Started",
                SiteGroupId,
                SiteId,
                "WebPay Test Site Group"));

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal("Mactan Newtown Parking", result.Response!.SiteName);
        Assert.Equal(SiteGroupId, result.Response.SiteGroupId);
        Assert.Equal(SiteId, result.Response.SiteId);
        Assert.Equal("HIKCENTRAL", result.Response.VendorSystemId);
        Assert.Equal("WebPay Test Site Group", result.Response.SiteGroupName);
        Assert.Equal("TICKET-TEST-023", result.Response.TicketReference);
        Assert.Equal("ABC 1234", result.Response.PlateNumber);
        Assert.Equal("Weekend Rate", result.Response.TariffName);
        Assert.Equal("Pending Payment", result.Response.PaymentStatus);
        Assert.Equal(DateTimeOffset.Parse("2026-05-18T11:30:00+08:00"), result.Response.FeeValidUntil);
    }

    /// <summary>
    /// Verifies the pre-payment parking session resolve path returns summary fields without creating payment records.
    /// </summary>
    [Fact]
    public async Task WebPayParkingSessionResolve_WhenCentralPmsReturnsSummaryFields_DoesNotCreatePaymentAttemptOrHandoff()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        fixture.CentralPms.ResolveResult = CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(
            new CentralPmsResolvedParking(
                ParkingSessionId,
                TariffSnapshotId,
                12500,
                "PHP",
                "HIKCENTRAL",
                CorrelationId,
                "Mactan Newtown Parking",
                "TICKET-TEST-027",
                "ABC 1234",
                DateTimeOffset.Parse("2026-05-18T10:42:00+08:00"),
                DateTimeOffset.Parse("2026-05-18T11:15:00+08:00"),
                "Weekend Rate",
                "PAYABLE",
                DateTimeOffset.Parse("2026-05-18T11:30:00+08:00"),
                "Not Started",
                SiteGroupId,
                SiteId,
                "WebPay Test Site Group"));

        var result = await fixture.Sut.ResolveAsync(new WebPayParkingSessionResolveRequest
        {
            SiteGroupId = SiteGroupId,
            SiteId = SiteId,
            VendorSystemId = "HIKCENTRAL",
            TicketReference = "TICKET-TEST-027",
            CorrelationId = CorrelationId
        }, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(SiteGroupId, result.Response!.SiteGroupId);
        Assert.Equal(SiteId, result.Response.SiteId);
        Assert.Equal("HIKCENTRAL", result.Response.VendorSystemId);
        Assert.Equal("WebPay Test Site Group", result.Response.SiteGroupName);
        Assert.Equal("Mactan Newtown Parking", result.Response!.SiteName);
        Assert.Equal("TICKET-TEST-027", result.Response.TicketReference);
        Assert.Equal("PAYABLE", result.Response.ParkingStatus);
        Assert.Equal("Not Started", result.Response.PaymentStatus);
        Assert.Equal(12500, result.Response.AmountMinorUnits);
        Assert.True(fixture.ResolveVendorParkingWasCalled);
        Assert.False(fixture.CreatePaymentAttemptWasCalled);
        Assert.Null(fixture.CapturedRouteRequest);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    [Fact]
    public async Task WebPayParkingSessionResolve_WhenProjectionSessionReturned_ShowsSessionWithoutFinancialAuthority()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        var projectionId = Guid.Parse("455bfa51-98b3-4fbf-9efb-336339596a34");
        fixture.CentralPms.ResolveResult = CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(
            new CentralPmsResolvedParking(
                ParkingSessionId: null,
                TariffSnapshotId: null,
                NetPayableMinorUnits: null,
                Currency: null,
                VendorSystemId: "HIKCENTRAL",
                CorrelationId,
                SiteName: "PITX Level 3",
                TicketReference: "1474119573147",
                PlateNumber: "ABC1147",
                EntryTime: DateTimeOffset.Parse("2026-10-05T08:00:00+08:00"),
                ParkingStatus: "ACTIVE",
                SiteGroupId: SiteGroupId,
                SiteId: SiteId,
                SessionFound: true,
                SessionSource: "VENDOR_SESSION_PROJECTION",
                Degraded: true,
                PayableBasisAvailable: false,
                VendorSessionProjectionId: projectionId,
                ProjectionStatus: "ACTIVE"));

        var result = await fixture.Sut.ResolveAsync(new WebPayParkingSessionResolveRequest
        {
            SiteGroupId = SiteGroupId,
            SiteId = SiteId,
            VendorSystemId = "HIKCENTRAL",
            TicketReference = "1474119573147",
            CorrelationId = CorrelationId
        }, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.True(result.Response!.SessionFound);
        Assert.True(result.Response.Degraded);
        Assert.False(result.Response.PayableBasisAvailable);
        Assert.Equal("VENDOR_SESSION_PROJECTION", result.Response.SessionSource);
        Assert.Equal("1474119573147", result.Response.TicketReference);
        Assert.Equal("ABC1147", result.Response.PlateNumber);
        Assert.Equal(projectionId, result.Response.VendorSessionProjectionId);
        Assert.Null(result.Response.ParkingSessionId);
        Assert.Null(result.Response.TariffSnapshotId);
        Assert.Null(result.Response.AmountMinorUnits);
        Assert.Null(result.Response.Currency);
        Assert.Null(result.Response.PaymentStatus);
        Assert.False(fixture.CreatePaymentAttemptWasCalled);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    [Fact]
    public async Task WebPayPaymentIntent_WhenProjectionSessionReturned_BlocksBeforeRoutingOrPaymentCreation()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        fixture.CentralPms.ResolveResult = CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(
            new CentralPmsResolvedParking(
                ParkingSessionId: null,
                TariffSnapshotId: null,
                NetPayableMinorUnits: null,
                Currency: null,
                VendorSystemId: "HIKCENTRAL",
                CorrelationId,
                TicketReference: "1474119573147",
                PlateNumber: "ABC1147",
                SessionFound: true,
                SessionSource: "VENDOR_SESSION_PROJECTION",
                Degraded: true,
                PayableBasisAvailable: false));

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(409, result.Error!.StatusCode);
        Assert.Equal("PAYABLE_BASIS_UNAVAILABLE", result.Error.ErrorCode);
        Assert.False(fixture.CreatePaymentAttemptWasCalled);
        Assert.Null(fixture.CapturedRouteRequest);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    [Fact]
    public async Task WebPayPaymentIntent_WhenProjectionHasContinuityPayableBasis_UsesNormalPaymentFlow()
    {
        var fixture = CreateFixture("GCASH", "PAYMONGO", null);
        fixture.CentralPms.ResolveResult = CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(
            new CentralPmsResolvedParking(
                ParkingSessionId,
                TariffSnapshotId,
                10000,
                "PHP",
                "HIKCENTRAL",
                CorrelationId,
                TicketReference: "1474119573147",
                PlateNumber: "ABC1147",
                SiteGroupId: SiteGroupId,
                SiteId: SiteId,
                SessionFound: true,
                SessionSource: "VENDOR_SESSION_PROJECTION",
                Degraded: true,
                PayableBasisAvailable: true,
                TariffSource: "EXITPASS_CONTINUITY",
                ManualExitRequired: true));

        var result = await fixture.Sut.HandleAsync(DefaultRequest("GCASH"), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.True(fixture.CreatePaymentAttemptWasCalled);
        Assert.NotNull(fixture.CapturedRouteRequest);
        Assert.Equal(10000, fixture.CapturedRouteRequest!.AmountMinorUnits);
        Assert.NotNull(fixture.CapturedInitiateRequest);
    }

    /// <summary>
    /// Verifies fallback-looking backend site names are not exposed in the WebPay parking-session response.
    /// </summary>
    [Fact]
    public async Task WebPayParkingSessionResolve_WhenCentralPmsReturnsGeneratedSiteNames_ReturnsSafeGenericNames()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        fixture.CentralPms.ResolveResult = CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(
            new CentralPmsResolvedParking(
                ParkingSessionId,
                TariffSnapshotId,
                12500,
                "PHP",
                "HIKCENTRAL",
                CorrelationId,
                SiteName: "Site a153da55e9895cdbafb8373eccf589e0",
                TicketReference: "TICKET-TEST-028",
                PlateNumber: "ABC 1234",
                SiteGroupId: SiteGroupId,
                SiteId: SiteId,
                SiteGroupName: "Site Group bca924a0a27f5b9dacca291bf1391b49"));

        var result = await fixture.Sut.ResolveAsync(new WebPayParkingSessionResolveRequest
        {
            SiteGroupId = SiteGroupId,
            SiteId = SiteId,
            VendorSystemId = "HIKCENTRAL",
            TicketReference = "TICKET-TEST-028",
            CorrelationId = CorrelationId
        }, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal("Parking Group", result.Response!.SiteGroupName);
        Assert.Equal("Parking Site", result.Response.SiteName);
        Assert.DoesNotContain("bca924a0a27f5b9dacca291bf1391b49", result.Response.SiteGroupName);
        Assert.DoesNotContain("a153da55e9895cdbafb8373eccf589e0", result.Response.SiteName);
        Assert.False(fixture.CreatePaymentAttemptWasCalled);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    /// <summary>
    /// Verifies missing provider-session evidence can never be treated as proof that an active attempt is non-collectible.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenActivePaymentAttemptHasNoProviderSession_DoesNotFinalizeOrRetry()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        fixture.CentralPms.EnqueueCreateAttemptResult(CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Failure(
            new CentralPmsWebPayError(
                409,
                "ACTIVE_PAYMENT_ATTEMPT_EXISTS",
                "An active payment attempt already exists for parking session.",
                false,
                CorrelationId,
                PaymentAttemptId)));
        fixture.CentralPms.EnqueueCreateAttemptResult(CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Success(
            new CentralPmsPaymentAttempt(Guid.Parse("77777777-7777-7777-7777-777777777777"), "REQUESTED", "PAYMONGO_CHECKOUT_SESSION", false)));

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("ACTIVE_PAYMENT_ATTEMPT_EXISTS", result.Error!.ErrorCode);
        Assert.Equal(1, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(0, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    /// <summary>
    /// Verifies unknown provider state and a blank checkout URL cannot be treated as terminal evidence.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task WebPayPaymentIntent_WhenActivePaymentAttemptHasBlankCheckoutUrl_DoesNotFinalizeOrRetry(
        string? checkoutUrl)
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        fixture.CentralPms.EnqueueCreateAttemptResult(CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Failure(
            new CentralPmsWebPayError(
                409,
                "ACTIVE_PAYMENT_ATTEMPT_EXISTS",
                "An active payment attempt already exists for parking session.",
                false,
                CorrelationId,
                PaymentAttemptId)));
        fixture.CentralPms.EnqueueCreateAttemptResult(CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Success(
            new CentralPmsPaymentAttempt(Guid.Parse("77777777-7777-7777-7777-777777777777"), "REQUESTED", "PAYMONGO_CHECKOUT_SESSION", false)));
        fixture.ProviderSessions.LatestProviderSessionByPaymentAttempt = new ProviderSessionRecord(
            Guid.Parse("99999999-9999-9999-9999-999999999999"),
            PaymentAttemptId,
            "PAYMONGO",
            "PAYMONGO_CHECKOUT_SESSION",
            "cs_test_orphan",
            "pi_test_orphan",
            "PENDING",
            checkoutUrl,
            null,
            DateTimeOffset.UtcNow.AddMinutes(15),
            "existing-idempotency-key",
            CorrelationId,
            "{}",
            "{}",
            DateTimeOffset.UtcNow);

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("ACTIVE_PAYMENT_ATTEMPT_EXISTS", result.Error!.ErrorCode);
        Assert.Equal(1, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(0, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(0, fixture.Handoff.InitiateCallCount);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    /// <summary>
    /// Verifies a dispatch-started provider reservation remains reconciliation-owned even without a handoff URL.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenActivePaymentAttemptDispatchIsUncertain_DoesNotFinalizeOrRetry()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", "AUB");
        fixture.CentralPms.EnqueueCreateAttemptResult(CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Failure(
            new CentralPmsWebPayError(
                409,
                "ACTIVE_PAYMENT_ATTEMPT_EXISTS",
                "An active payment attempt already exists for parking session.",
                false,
                CorrelationId,
                PaymentAttemptId)));
        fixture.ProviderSessions.LatestProviderSessionByPaymentAttempt = TerminalProviderSession(
            "PAYMONGO",
            "AUB") with
        {
            PaymentAttemptId = PaymentAttemptId,
            SessionStatus = "PENDING",
            DispatchState = "DISPATCHING",
            RedirectUrl = null,
            QrPayload = null,
            QrImageUrl = null
        };

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("ACTIVE_PAYMENT_ATTEMPT_EXISTS", result.Error!.ErrorCode);
        Assert.Equal("DISPATCHING", fixture.ProviderSessions.LatestProviderSessionByPaymentAttempt.DispatchState);
        Assert.Equal(0, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(1, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Null(fixture.CapturedInitiateRequest);
    }

    /// <summary>
    /// Verifies replacement remains possible only after durable provider evidence proves the active attempt terminal and non-collectible.
    /// </summary>
    [Fact]
    public async Task WebPayPaymentIntent_WhenActivePaymentAttemptIsVerifiedTerminalNonCollectible_FinalizesAndRetriesOnce()
    {
        var fixture = CreateFixture("QRPH", "PAYMONGO", null);
        var replacementAttemptId = Guid.Parse("77777777-7777-7777-7777-777777777777");
        fixture.CentralPms.EnqueueCreateAttemptResult(CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Failure(
            new CentralPmsWebPayError(
                409,
                "ACTIVE_PAYMENT_ATTEMPT_EXISTS",
                "An active payment attempt already exists for parking session.",
                false,
                CorrelationId,
                PaymentAttemptId)));
        fixture.CentralPms.EnqueueCreateAttemptResult(CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Success(
            new CentralPmsPaymentAttempt(replacementAttemptId, "REQUESTED", "PAYMONGO_CHECKOUT_SESSION", false)));
        fixture.ProviderSessions.LatestProviderSessionByPaymentAttempt = TerminalProviderSession(
            "PAYMONGO",
            fallback: null) with { PaymentAttemptId = PaymentAttemptId };

        var result = await fixture.Sut.HandleAsync(DefaultRequest("QRPH"), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(replacementAttemptId, result.Response!.PaymentAttemptId);
        Assert.Equal(PaymentAttemptId, fixture.CentralPms.FinalizedPaymentAttemptId);
        Assert.Equal("FAILED", fixture.CentralPms.FinalAttemptStatus);
        Assert.Equal(1, fixture.CentralPms.FinalizePaymentAttemptCallCount);
        Assert.Equal(2, fixture.CentralPms.CreatePaymentAttemptCallCount);
        Assert.Equal(replacementAttemptId, fixture.CapturedInitiateRequest!.PaymentAttemptId);
    }

    private static Fixture CreateFixture(
        string paymentMethod,
        string? selectedProvider,
        string? fallbackProvider,
        bool isRouted = true,
        string routingReason = "PRIMARY_PROVIDER",
        string? errorCode = null,
        WebPayReturnUrlOptions? returnUrlOptions = null,
        IProviderPreDispatchAvailabilityResolver? preDispatchAvailabilityResolver = null,
        bool? isFallbackEligible = null)
    {
        var centralPms = new FakeCentralPmsWebPayClient();
        var routing = new CapturingRoutingPolicyResolver(
            new ResolvePaymentProviderRouteResponse(
                isRouted,
                paymentMethod,
                selectedProvider,
                fallbackProvider,
                Guid.Parse("77777777-7777-7777-7777-777777777777"),
                routingReason,
                isFallbackEligible ?? (fallbackProvider is not null),
                CorrelationId,
                errorCode));
        var handoff = new CapturingProviderPaymentHandoffInitiator();
        var providerSessions = new FakeProviderSessionRepository();

        var sut = new WebPayPaymentIntentHandler(
            centralPms,
            routing,
            new ProviderProductResolver(),
            handoff,
            providerSessions,
            Options.Create(returnUrlOptions ?? new WebPayReturnUrlOptions
            {
                PublicBaseUrl = "https://webpay.public.test",
                PaymentSuccessPath = "/webpay/payment-return",
                PaymentCancelPath = "/webpay/payment-cancelled"
            }),
            NullLogger<WebPayPaymentIntentHandler>.Instance,
            preDispatchAvailabilityResolver: preDispatchAvailabilityResolver);

        return new Fixture(sut, centralPms, routing, handoff, providerSessions);
    }

    private static async Task<CentralPmsResolvedParking> MapOrdinaryCentralResponseAsync()
    {
        var handler = new StaticCentralParkingResponseHandler(new
        {
            parkingSessionId = ParkingSessionId,
            tariffSnapshotId = TariffSnapshotId,
            effectiveTariffSnapshotId = TariffSnapshotId,
            siteGroupId = SiteGroupId,
            siteId = SiteId,
            lookupOutcome = "RESOLVED",
            plateNumber = "ABC1234",
            ticketReference = "BOUNDARY-TICKET-001",
            netPayableMinorUnits = 12500,
            grossAmountMinorUnits = 12500,
            couponDiscountAmountMinorUnits = 0,
            currency = "PHP",
            vendorSystemId = "HIKCENTRAL",
            correlationId = CorrelationId,
            sessionFound = true,
            payableBasisAvailable = true,
            statutoryDiscountApplied = false
        });
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Integrations:CentralPms:BaseUrl"] = "http://central-pms.test"
            })
            .Build();
        var client = new CentralPmsWebPayClient(
            new HttpClient(handler),
            configuration,
            NullLogger<CentralPmsWebPayClient>.Instance);

        var result = await client.ResolveVendorParkingAsync(
            SiteGroupId,
            SiteId,
            "HIKCENTRAL",
            "ABC1234",
            null,
            CorrelationId,
            CancellationToken.None);

        Assert.True(result.Succeeded);
        return Assert.IsType<CentralPmsResolvedParking>(result.Value);
    }

    private static WebPayPaymentIntentRequest DefaultRequest(string paymentMethod)
    {
        return new WebPayPaymentIntentRequest
        {
            SiteGroupId = SiteGroupId,
            SiteId = SiteId,
            VendorSystemId = "HIKCENTRAL",
            PlateNumber = "ABC1234",
            PaymentMethod = paymentMethod,
            CorrelationId = CorrelationId
        };
    }

    public static IEnumerable<object[]> InvalidPayMongoNoOrderEvidenceResponses()
    {
        yield return new object[]
        {
            """{ "errors": [ { "code": "api_key_not_found" }, {} ] }""",
            "PAYMONGO_INVALID_ERROR_ENVELOPE"
        };
        yield return new object[]
        {
            """
            {
              "errors": [ { "code": "api_key_not_found" } ],
              "data": {
                "id": "cs_review_fixture",
                "type": "checkout_session",
                "attributes": {
                  "checkout_url": "https://checkout.paymongo.com/review-fixture",
                  "payment_intent": { "id": "pi_review_fixture" }
                }
              }
            }
            """,
            "PAYMONGO_CONTRADICTORY_ORDER_EVIDENCE"
        };
        yield return new object[]
        {
            """{ "errors": [ { "code": "sk_test_review_fixture_credential" } ] }""",
            "PAYMONGO_INVALID_ERROR_ENVELOPE"
        };
        yield return new object[]
        {
            """
            {
              "errors": [
                {
                  "code": "api_key_not_found",
                  "data": {
                    "id": "cs_nested_review_fixture",
                    "type": "checkout_session",
                    "attributes": {
                      "checkout_url": "https://checkout.paymongo.com/nested-review-fixture",
                      "payment_intent": { "id": "pi_nested_review_fixture" }
                    }
                  }
                }
              ]
            }
            """,
            "PAYMONGO_CONTRADICTORY_ORDER_EVIDENCE"
        };
    }

    private static async Task<ProviderPaymentInitiationException> CapturePayMongoCreateFailureAsync(
        string responseJson)
    {
        var options = Options.Create(new PayMongoOptions
        {
            Enabled = true,
            BaseUrl = "https://api.paymongo.test",
            SecretKey = "sk_test_unit",
            PublicKey = "pk_test_unit",
            WebhookSecretKey = "whsec_unit",
            IsLiveMode = false,
            AllowedPaymentMethodTypes = new[] { "qrph" }
        });
        var adapter = new PayMongoCheckoutAdapter(
            new PayMongoClient(
                new HttpClient(new PayMongoFailureResponseHandler(responseJson)),
                options),
            options);

        return await Assert.ThrowsAsync<ProviderPaymentInitiationException>(() =>
            adapter.CreatePaymentSessionAsync(
                new CreateProviderPaymentSessionCommand(
                    PaymentAttemptId,
                    "QRPH",
                    12500,
                    "PHP",
                    "ExitPass parking payment",
                    "webpay-invalid-paymongo-evidence",
                    "https://webpay.test/success",
                    "/failed",
                    "https://webpay.test/cancelled",
                    "/webhook",
                    new Dictionary<string, string>(),
                    "ExitPass Parking Fee"),
                CancellationToken.None));
    }

    private static WebPayPaymentIntentRequest DefaultStatutoryPaymentRequest(string paymentMethod)
    {
        var request = DefaultRequest(paymentMethod);
        request.TariffSnapshotId = TariffSnapshotId;
        request.ExpectedAmountMinorUnits = 10000;
        request.ExpectedCurrency = "PHP";
        request.StatutoryDiscountDecisionCommandId = Guid.Parse("99999999-9999-9999-9999-999999999999");
        request.StatutoryDiscountPayableBasisApplicationCommandId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        return request;
    }

    private static CentralPmsResolvedParking AppliedStatutoryParking(
        CentralPmsResolvedParking parking,
        Guid appliedTariffSnapshotId,
        Guid originalTariffSnapshotId,
        long netPayableMinorUnits = 10000,
        long statutoryDiscountAmountMinorUnits = 2500) => parking with
        {
            TariffSnapshotId = appliedTariffSnapshotId,
            NetPayableMinorUnits = netPayableMinorUnits,
            StatutoryDiscountApplied = true,
            StatutoryDiscountValidationId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc"),
            StatutoryDiscountApplicationId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd"),
            StatutoryDiscountDecisionCommandId = Guid.Parse("99999999-9999-9999-9999-999999999999"),
            OriginalTariffSnapshotId = originalTariffSnapshotId,
            EffectiveTariffSnapshotId = appliedTariffSnapshotId,
            AppliedTariffSnapshotId = appliedTariffSnapshotId,
            PolicyResolutionBasis = "STATUTORY",
            StatutoryDiscountPolicyReferenceId = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee"),
            BenefitType = "STATUTORY_DISCOUNT_VAT_EXEMPT",
            StatutoryDiscountEntitlementType = "SENIOR_CITIZEN",
            StatutoryDiscountAmountMinorUnits = statutoryDiscountAmountMinorUnits,
            StatutoryDiscountFinalPayableMinorUnits = netPayableMinorUnits,
            StatutoryDiscountDecisionTimestamp = DateTimeOffset.Parse("2026-05-16T12:05:00Z")
        };

    private static ProviderSessionRecord ExistingProviderSession(
        string providerSessionId,
        string checkoutUrl,
        string sessionStatus)
    {
        return new ProviderSessionRecord(
            Guid.Parse("99999999-9999-9999-9999-999999999999"),
            PaymentAttemptId,
            "PAYMONGO",
            "PAYMONGO_CHECKOUT_SESSION",
            providerSessionId,
            "pi_test_existing",
            sessionStatus,
            checkoutUrl,
            null,
            DateTimeOffset.UtcNow.AddMinutes(15),
            "existing-idempotency-key",
            CorrelationId,
            "{}",
            "{}",
            DateTimeOffset.UtcNow,
            12500,
            "PHP");
    }

    private static ProviderSessionRecord TerminalProviderSession(string provider, string? fallback) =>
        new(
            Guid.Parse("99999999-9999-9999-9999-999999999998"),
            Guid.Parse("66666666-6666-6666-6666-666666666665"),
            provider,
            provider == "AUB" ? ProviderProductCode.AubQrPh : ProviderProductCode.PayMongoCheckoutSession,
            "terminal-provider-session",
            "terminal-provider-reference",
            "EXPIRED",
            null,
            "000201010212",
            DateTimeOffset.UtcNow.AddMinutes(-1),
            "terminal-idempotency-key",
            CorrelationId,
            OriginalCommercialTermsRequestPayload(DefaultResolvedParking()),
            "{}",
            DateTimeOffset.UtcNow.AddMinutes(-20),
            12500,
            "PHP",
            provider == "AUB" ? "AUB_DEV" : "PAYMONGO_CONFIGURED",
            "TEST",
            "EP666666666666666666666666666666",
            Guid.Parse("77777777-7777-7777-7777-777777777777"),
            fallback,
            "DISPATCH_CONFIRMED");

    private static ProviderSessionRecord ConclusivePreDispatchProviderSession(string provider, string? fallback) =>
        TerminalProviderSession(provider, fallback) with
        {
            ProviderSessionId = string.Empty,
            ProviderReference = null,
            SessionStatus = "FAILED",
            RedirectUrl = null,
            QrPayload = null,
            QrImageUrl = null,
            ExpiresAtUtc = null,
            ResponsePayloadJson =
                "{\"failure_classification\":\"CONCLUSIVE_PRE_DISPATCH_UNAVAILABLE\",\"failure_evidence_code\":\"SYNTHETIC_DNS_FAILURE\"}",
            DispatchState = "NOT_DISPATCHED"
        };

    private static ProviderSessionRecord VerifiedCreateRejectedProviderSession(
        string provider,
        string? fallback,
        string reasonCode = "api_key_not_found") =>
        TerminalProviderSession(provider, fallback) with
        {
            ProviderSessionId = string.Empty,
            ProviderReference = null,
            SessionStatus = "FAILED",
            RedirectUrl = null,
            QrPayload = null,
            QrImageUrl = null,
            ExpiresAtUtc = null,
            ResponsePayloadJson =
                $$"""{"failure_classification":"VERIFIED_CREATE_REJECTED_NO_ORDER","failure_evidence_code":"PAYMONGO_CREATE_REJECTED_NO_ORDER","provider_http_status":401,"provider_diagnostic_code":"PAYMONGO_ERROR_ENVELOPE_VALID","provider_reason_code":"{{reasonCode}}","provider_operation":"CREATE","provider_failure_stage":"CREATE_HTTP_RESPONSE","error_envelope_complete":true,"contradictory_order_evidence":false}""",
            DispatchState = "DISPATCH_CONFIRMED"
        };

    private static CentralPmsResolvedParking DefaultResolvedParking() => new(
        ParkingSessionId,
        TariffSnapshotId,
        12500,
        "PHP",
        "HIKCENTRAL",
        CorrelationId,
        EffectiveTariffSnapshotId: TariffSnapshotId,
        GrossAmountMinorUnits: 12500,
        CouponDiscountAmountMinorUnits: 0);

    private static string OriginalCommercialTermsRequestPayload(CentralPmsResolvedParking parking)
    {
        var terms = new ProviderPaymentCommercialTerms(
            1,
            Assert.IsType<Guid>(parking.ParkingSessionId),
            Assert.IsType<Guid>(parking.TariffSnapshotId),
            parking.SiteGroupId,
            parking.SiteId,
            parking.VendorSystemId,
            parking.TicketReference,
            parking.PlateNumber,
            parking.EntryTime,
            Assert.IsType<long>(parking.GrossAmountMinorUnits),
            Assert.IsType<long>(parking.CouponDiscountAmountMinorUnits),
            Assert.IsType<long>(parking.NetPayableMinorUnits),
            Assert.IsType<string>(parking.Currency),
            parking.TariffName,
            parking.TariffVersion,
            parking.TariffSource,
            parking.VehicleTypeCode,
            parking.ManualExitRequired,
            parking.StatutoryDiscountApplied,
            parking.StatutoryDiscountValidationId,
            parking.StatutoryDiscountApplicationId,
            parking.StatutoryDiscountDecisionCommandId,
            parking.OriginalTariffSnapshotId,
            parking.EffectiveTariffSnapshotId,
            parking.AppliedTariffSnapshotId,
            parking.PolicyResolutionBasis,
            parking.StatutoryDiscountPolicyReferenceId,
            parking.BenefitType,
            parking.StatutoryDiscountEntitlementType,
            parking.StatutoryDiscountAmountMinorUnits,
            parking.StatutoryDiscountFinalPayableMinorUnits,
            parking.StatutoryDiscountDecisionTimestamp);

        return JsonSerializer.Serialize(new InitiateProviderPaymentRequest(
            PaymentAttemptId,
            ProviderCode.PayMongo,
            ProviderProductCode.PayMongoCheckoutSession,
            "QRPH",
            terms.NetPayableMinorUnits,
            terms.Currency,
            "test",
            "persisted-original-terms",
            "https://webpay.test/success",
            "https://webpay.test/failure",
            "https://webpay.test/cancel",
            "https://webpay.test/webhook",
            new Dictionary<string, string>(),
            "test",
            terms));
    }

    private static CentralPmsStatutoryDiscountDecision StatutoryDecision(
        Guid? parkingSessionId = null,
        Guid? appliedTariffSnapshotId = null,
        long? finalAmount = 10000,
        string? currency = "PHP",
        string decisionCommandStatus = "COMPLETED",
        string? decisionResultStatus = "APPROVED",
        string applicationCommandStatus = "APPLIED",
        bool payableBasisReady = true,
        string readinessStatus = "READY",
        string? readinessAction = null,
        bool retryable = false,
        bool omitAppliedTariffSnapshot = false)
    {
        return new CentralPmsStatutoryDiscountDecision(
            Guid.Parse("99999999-9999-9999-9999-999999999999"),
            Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
            Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc"),
            parkingSessionId ?? ParkingSessionId,
            "WEBPAY",
            "SENIOR_CITIZEN",
            decisionResultStatus ?? "NOT_DECIDED",
            "STATUTORY",
            Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee"),
            null,
            false,
            12500,
            11161,
            1339,
            "VAT_EXEMPT_SENIOR_CITIZEN",
            finalAmount.HasValue ? 2500 : null,
            finalAmount,
            currency,
            true,
            true,
            null,
            null,
            CorrelationId,
            DateTimeOffset.Parse("2026-05-16T12:00:00Z"),
            decisionResultStatus == "APPROVED" ? DateTimeOffset.Parse("2026-05-16T12:05:00Z") : null,
            applicationCommandStatus == "APPLIED" ? DateTimeOffset.Parse("2026-05-16T12:10:00Z") : null,
            TariffSnapshotId,
            omitAppliedTariffSnapshot ? null : appliedTariffSnapshotId ?? TariffSnapshotId,
            decisionCommandStatus,
            decisionResultStatus ?? "NOT_DECIDED",
            payableBasisReady ? "APPLIED" : "PENDING",
            "statutory-discount-decision:sha256:v2",
            retryable,
            retryable ? "RETRYABLE" : "NONE",
            retryable ? "POLL_READBACK" : null,
            null,
            decisionCommandStatus,
            decisionResultStatus,
            retryable,
            retryable ? "RETRYABLE" : "NONE",
            retryable ? "POLL_READBACK" : null,
            Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            applicationCommandStatus != "NOT_REQUESTED",
            applicationCommandStatus,
            applicationCommandStatus == "APPLIED" ? "APPLIED" : applicationCommandStatus,
            "statutory-discount-payable-basis-application:sha256:v1",
            retryable,
            retryable ? "RETRYABLE" : "NONE",
            retryable ? "POLL_READBACK" : null,
            payableBasisReady ? "APPLIED" : "PENDING",
            payableBasisReady,
            SiteId,
            SiteGroupId,
            payableBasisReady,
            readinessStatus,
            readinessAction)
        {
            BenefitType = "STATUTORY_DISCOUNT_VAT_EXEMPT"
        };
    }

    private static string SerializePublicResponse(object response)
    {
        return System.Text.Json.JsonSerializer.Serialize(response);
    }

    private sealed class Fixture
    {
        public Fixture(
            WebPayPaymentIntentHandler sut,
            FakeCentralPmsWebPayClient centralPms,
            CapturingRoutingPolicyResolver routing,
            CapturingProviderPaymentHandoffInitiator handoff,
            FakeProviderSessionRepository providerSessions)
        {
            Sut = sut;
            CentralPms = centralPms;
            Routing = routing;
            Handoff = handoff;
            ProviderSessions = providerSessions;
        }

        public WebPayPaymentIntentHandler Sut { get; }

        public FakeCentralPmsWebPayClient CentralPms { get; }

        public CapturingRoutingPolicyResolver Routing { get; }

        public CapturingProviderPaymentHandoffInitiator Handoff { get; }

        public FakeProviderSessionRepository ProviderSessions { get; }

        public ResolvePaymentProviderRouteRequest? CapturedRouteRequest => Routing.CapturedRequest;

        public InitiateProviderPaymentRequest? CapturedInitiateRequest => Handoff.CapturedRequest;

        public string? CapturedPaymentProvider => CentralPms.CapturedPaymentProvider;

        public string? CapturedPaymentMethod => CentralPms.CapturedPaymentMethod;

        public string? CapturedTicketReference => CentralPms.CapturedTicketReference;

        public bool ResolveVendorParkingWasCalled => CentralPms.ResolveVendorParkingWasCalled;

        public bool CreatePaymentAttemptWasCalled => CentralPms.CreatePaymentAttemptWasCalled;
    }

    private sealed class FakeCentralPmsWebPayClient : ICentralPmsWebPayClient
    {
        public CentralPmsWebPayResult<CentralPmsResolvedParking> ResolveResult { get; set; } =
            CentralPmsWebPayResult<CentralPmsResolvedParking>.Success(new CentralPmsResolvedParking(
                ParkingSessionId,
                TariffSnapshotId,
                12500,
                "PHP",
                "HIKCENTRAL",
                CorrelationId,
                EffectiveTariffSnapshotId: TariffSnapshotId,
                GrossAmountMinorUnits: 12500,
                CouponDiscountAmountMinorUnits: 0));

        public CentralPmsWebPayResult<CentralPmsPaymentAttempt>? CreateAttemptResult { get; set; }

        public CentralPmsWebPayResult<CentralPmsWebPayPaymentAttemptStatus> PaymentAttemptStatusResult { get; set; } =
            CentralPmsWebPayResult<CentralPmsWebPayPaymentAttemptStatus>.Success(
                new CentralPmsWebPayPaymentAttemptStatus(
                    PaymentAttemptId,
                    ParkingSessionId,
                    TariffSnapshotId,
                    SiteGroupId,
                    SiteId,
                    null,
                    null,
                    null,
                    null,
                    12500,
                    "PHP",
                    "QRPH",
                    "PAYMONGO",
                    null,
                    null,
                    null,
                    "REQUESTED",
                    "ACTIVE",
                    null,
                    null,
                    null,
                    CorrelationId));

        public CentralPmsWebPayResult<CentralPmsStatutoryDiscountDecision> StatutoryDecisionResult { get; set; } =
            CentralPmsWebPayResult<CentralPmsStatutoryDiscountDecision>.Success(StatutoryDecision());

        public CentralPmsWebPayResult<CentralPmsStatutoryDiscountAvailability> StatutoryAvailabilityResult { get; set; } =
            CentralPmsWebPayResult<CentralPmsStatutoryDiscountAvailability>.Success(StatutoryAvailability());

        public CentralPmsWebPayResult<CentralPmsStatutoryDiscountPendingLifecycleRediscovery> PendingLifecycleRediscoveryResult { get; set; } =
            CentralPmsWebPayResult<CentralPmsStatutoryDiscountPendingLifecycleRediscovery>.Success(new CentralPmsStatutoryDiscountPendingLifecycleRediscovery(
                "NOT_FOUND",
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                "NOT_FOUND",
                false,
                CorrelationId,
                null,
                null,
                null,
                null,
                null));

        private readonly Queue<CentralPmsWebPayResult<CentralPmsPaymentAttempt>> _createAttemptResults = new();
        private readonly Queue<CentralPmsWebPayResult<CentralPmsResolvedParking>> _resolveResults = new();
        private readonly List<Guid> _capturedTariffSnapshotIds = new();
        private readonly List<string> _capturedPaymentProviders = new();
        private readonly List<string> _capturedCreateIdempotencyKeys = new();
        private readonly List<string> _capturedFinalizeIdempotencyKeys = new();

        public bool ResolveVendorParkingWasCalled { get; private set; }

        public int ResolveVendorParkingCallCount { get; private set; }

        public bool CreatePaymentAttemptWasCalled { get; private set; }

        public int CreatePaymentAttemptCallCount { get; private set; }

        public int FinalizePaymentAttemptCallCount { get; private set; }

        public int GetPaymentAttemptStatusCallCount { get; private set; }

        public int GetStatutoryDiscountDecisionCallCount { get; private set; }

        public int ResolveStatutoryDiscountAvailabilityCallCount { get; private set; }

        public int RediscoverStatutoryDiscountPendingLifecycleCallCount { get; private set; }

        public Guid? FinalizedPaymentAttemptId { get; private set; }

        public string? FinalAttemptStatus { get; private set; }

        public string? CapturedPaymentProvider { get; private set; }

        public string? CapturedPaymentMethod { get; private set; }

        public CentralPmsInvoiceCustomerInformation? CapturedInvoiceCustomerInformation { get; private set; }

        public CentralPmsWebPayResult<CentralPmsPaymentAttempt>? FinalizeAttemptResult { get; set; }

        public string? CapturedTicketReference { get; private set; }

        public IReadOnlyList<Guid> CapturedTariffSnapshotIds => _capturedTariffSnapshotIds;

        public IReadOnlyList<string> CapturedPaymentProviders => _capturedPaymentProviders;

        public IReadOnlyList<string> CapturedCreateIdempotencyKeys => _capturedCreateIdempotencyKeys;

        public IReadOnlyList<string> CapturedFinalizeIdempotencyKeys => _capturedFinalizeIdempotencyKeys;

        public void EnqueueCreateAttemptResult(CentralPmsWebPayResult<CentralPmsPaymentAttempt> result)
        {
            _createAttemptResults.Enqueue(result);
        }

        public void EnqueueResolveResult(CentralPmsWebPayResult<CentralPmsResolvedParking> result)
        {
            _resolveResults.Enqueue(result);
        }

        public Task<CentralPmsWebPayResult<CentralPmsResolvedParking>> ResolveVendorParkingAsync(
            Guid? siteGroupId,
            Guid? siteId,
            string vendorSystemId,
            string? plateNumber,
            string? ticketReference,
            Guid correlationId,
            CancellationToken cancellationToken)
        {
            ResolveVendorParkingWasCalled = true;
            ResolveVendorParkingCallCount++;
            CapturedTicketReference = ticketReference;
            if (_resolveResults.Count > 0)
            {
                return Task.FromResult(_resolveResults.Dequeue());
            }

            return Task.FromResult(ResolveResult);
        }

        public Task<CentralPmsWebPayResult<CentralPmsPaymentAttempt>> CreateOrReusePaymentAttemptAsync(
            Guid parkingSessionId,
            Guid tariffSnapshotId,
            string paymentProvider,
            string paymentMethod,
            CentralPmsInvoiceCustomerInformation? invoiceCustomerInformation,
            string idempotencyKey,
            Guid correlationId,
            CancellationToken cancellationToken)
        {
            CreatePaymentAttemptWasCalled = true;
            CreatePaymentAttemptCallCount++;
            CapturedPaymentProvider = paymentProvider;
            _capturedPaymentProviders.Add(paymentProvider);
            _capturedCreateIdempotencyKeys.Add(idempotencyKey);
            CapturedPaymentMethod = paymentMethod;
            CapturedInvoiceCustomerInformation = invoiceCustomerInformation;
            _capturedTariffSnapshotIds.Add(tariffSnapshotId);

            if (_createAttemptResults.Count > 0)
            {
                return Task.FromResult(_createAttemptResults.Dequeue());
            }

            return Task.FromResult(CreateAttemptResult ?? CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Success(
                new CentralPmsPaymentAttempt(PaymentAttemptId, "REQUESTED", paymentProvider, false)));
        }

        public Task<CentralPmsWebPayResult<CentralPmsPaymentAttempt>> FinalizePaymentAttemptAsync(
            Guid paymentAttemptId,
            string finalAttemptStatus,
            string requestedBy,
            string idempotencyKey,
            Guid correlationId,
            CancellationToken cancellationToken)
        {
            FinalizePaymentAttemptCallCount++;
            FinalizedPaymentAttemptId = paymentAttemptId;
            FinalAttemptStatus = finalAttemptStatus;
            _capturedFinalizeIdempotencyKeys.Add(idempotencyKey);

            return Task.FromResult(FinalizeAttemptResult ??
                CentralPmsWebPayResult<CentralPmsPaymentAttempt>.Success(
                    new CentralPmsPaymentAttempt(paymentAttemptId, finalAttemptStatus, string.Empty, false)));
        }

        public Task<CentralPmsWebPayResult<CentralPmsWebPayReceiptPresentation>> GetReceiptPresentationAsync(
            Guid paymentAttemptId,
            Guid correlationId,
            CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }

        public Task<CentralPmsWebPayResult<CentralPmsWebPayReceiptPresentation>> GetStatutoryReceiptPresentationAsync(
            Guid applicationCommandId,
            Guid decisionCommandId,
            Guid parkingSessionId,
            Guid correlationId,
            CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }

        public Task<CentralPmsWebPayResult<CentralPmsWebPayPaymentAttemptStatus>> GetPaymentAttemptStatusAsync(
            Guid paymentAttemptId,
            Guid correlationId,
            CancellationToken cancellationToken)
        {
            GetPaymentAttemptStatusCallCount++;
            return Task.FromResult(PaymentAttemptStatusResult);
        }

        public Task<CentralPmsWebPayResult<CentralPmsStatutoryDiscountDecision>> SubmitStatutoryDiscountDecisionAsync(
            CentralPmsStatutoryDiscountDecisionRequest request,
            string idempotencyKey,
            Guid correlationId,
            CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }

        public Task<CentralPmsWebPayResult<CentralPmsStatutoryDiscountAvailability>> ResolveStatutoryDiscountAvailabilityAsync(
            CentralPmsStatutoryDiscountAvailabilityRequest request,
            Guid correlationId,
            CancellationToken cancellationToken)
        {
            ResolveStatutoryDiscountAvailabilityCallCount++;
            return Task.FromResult(StatutoryAvailabilityResult);
        }

        public Task<CentralPmsWebPayResult<CentralPmsStatutoryDiscountPendingLifecycleRediscovery>> RediscoverStatutoryDiscountPendingLifecycleAsync(
            CentralPmsStatutoryDiscountPendingLifecycleRediscoveryRequest request,
            Guid correlationId,
            CancellationToken cancellationToken)
        {
            RediscoverStatutoryDiscountPendingLifecycleCallCount++;
            return Task.FromResult(PendingLifecycleRediscoveryResult);
        }

        public Task<CentralPmsWebPayResult<CentralPmsStatutoryDiscountDecision>> GetStatutoryDiscountDecisionAsync(
            Guid statutoryDiscountDecisionCommandId,
            Guid correlationId,
            CancellationToken cancellationToken)
        {
            GetStatutoryDiscountDecisionCallCount++;
            return Task.FromResult(StatutoryDecisionResult);
        }

        public Task<CentralPmsWebPayResult<CentralPmsStatutoryDiscountDecision>> ApplyStatutoryDiscountPayableBasisAsync(
            CentralPmsStatutoryDiscountDecisionRequest request,
            string idempotencyKey,
            Guid correlationId,
            CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }
    }

    private static CentralPmsStatutoryDiscountAvailability StatutoryAvailability(
        IReadOnlyList<string>? coveredEntitlementTypes = null,
        string availabilityStatus = "AVAILABLE",
        bool statutoryParkingBenefitAvailable = true,
        bool retryable = false) =>
        new(
            Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
            ParkingSessionId,
            Guid.Parse("22222222-2222-2222-2222-222222222222"),
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            availabilityStatus,
            statutoryParkingBenefitAvailable,
            coveredEntitlementTypes ?? new[] { "SENIOR_CITIZEN", "PWD" },
            null,
            null,
            retryable,
            retryable ? "WAIT_AND_RETRY" : "CONTINUE_WITH_ORDINARY_PAYMENT",
            Array.Empty<CentralPmsStatutoryDiscountAvailabilityEvidenceRequirement>(),
            CorrelationId);

    private sealed class FakeProviderSessionRepository : IProviderSessionRepository
    {
        private readonly Queue<ProviderSessionRecord?> _latestProviderSessionsByParking = new();

        public ProviderSessionRecord? LatestActiveProviderSession { get; set; }

        public ProviderSessionRecord? LatestProviderSessionByParking { get; set; }

        public ProviderSessionRecord? LatestProviderSessionByPaymentAttempt { get; set; }

        public void EnqueueLatestProviderSessionByParking(ProviderSessionRecord? providerSession) =>
            _latestProviderSessionsByParking.Enqueue(providerSession);

        public Task<ProviderSessionInitiationReservationResult> TryReserveInitiationAsync(
            ProviderSessionInitiationReservation reservation,
            CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }

        public Task CompleteInitiationAsync(
            Guid providerSessionRecordId,
            ProviderSessionRecord record,
            CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }

        public Task MarkInitiationDispatchStartedAsync(
            Guid providerSessionRecordId,
            Guid paymentAttemptId,
            CancellationToken cancellationToken) => Task.CompletedTask;

        public Task AddAsync(ProviderSessionRecord record, CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }

        public Task<ProviderSessionRecord?> FindByProviderSessionIdAsync(
            string providerCode,
            string providerSessionId,
            CancellationToken cancellationToken)
        {
            return Task.FromResult<ProviderSessionRecord?>(null);
        }

        public Task<ProviderSessionRecord?> FindLatestActiveByParkingSessionIdAsync(
            Guid parkingSessionId,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(LatestActiveProviderSession);
        }

        public Task<ProviderSessionRecord?> FindLatestByParkingSessionIdAsync(
            Guid parkingSessionId,
            CancellationToken cancellationToken) =>
            Task.FromResult(_latestProviderSessionsByParking.Count > 0
                ? _latestProviderSessionsByParking.Dequeue()
                : LatestProviderSessionByParking);

        public Task<ProviderSessionRecord?> FindLatestByPaymentAttemptIdAsync(
            Guid paymentAttemptId,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(LatestProviderSessionByPaymentAttempt?.PaymentAttemptId == paymentAttemptId
                ? LatestProviderSessionByPaymentAttempt
                : null);
        }

        public Task MarkWebhookOutcomeAsync(
            string providerCode,
            string providerSessionId,
            string? providerReference,
            string sessionStatus,
            CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class CapturingRoutingPolicyResolver : IPaymentProviderRoutingPolicyResolver
    {
        private readonly ResolvePaymentProviderRouteResponse _response;

        public CapturingRoutingPolicyResolver(ResolvePaymentProviderRouteResponse response)
        {
            _response = response;
        }

        public ResolvePaymentProviderRouteRequest? CapturedRequest { get; private set; }

        public Task<ResolvePaymentProviderRouteResponse> ResolveAsync(
            ResolvePaymentProviderRouteRequest request,
            CancellationToken cancellationToken)
        {
            CapturedRequest = request;
            return Task.FromResult(_response);
        }
    }

    private sealed class CapturingProviderPaymentHandoffInitiator : IProviderPaymentHandoffInitiator
    {
        private readonly Queue<Exception> _exceptions = new();
        private readonly List<InitiateProviderPaymentRequest> _capturedRequests = new();

        public InitiateProviderPaymentRequest? CapturedRequest { get; private set; }

        public IReadOnlyList<InitiateProviderPaymentRequest> CapturedRequests => _capturedRequests;

        public int InitiateCallCount { get; private set; }

        public Exception? ExceptionToThrow { get; set; }

        public Action<InitiateProviderPaymentRequest>? OnInitiate { get; set; }

        public void EnqueueException(Exception exception) => _exceptions.Enqueue(exception);

        public Task<InitiateProviderPaymentResponse> InitiateAsync(
            InitiateProviderPaymentRequest request,
            CancellationToken cancellationToken)
        {
            InitiateCallCount++;
            CapturedRequest = request;
            _capturedRequests.Add(request);
            OnInitiate?.Invoke(request);
            if (_exceptions.Count > 0)
            {
                throw _exceptions.Dequeue();
            }

            if (ExceptionToThrow is not null)
            {
                throw ExceptionToThrow;
            }

            return Task.FromResult(new InitiateProviderPaymentResponse(
                request.PaymentAttemptId,
                request.ProviderCode,
                request.ProviderProduct,
                "session_test_001",
                "reference_test_001",
                "PENDING_PROVIDER",
                new ProviderHandoffDto(
                    ProviderHandoffType.Redirect,
                    "https://payments.test/handoff",
                    null,
                    null,
                    null,
                    null,
                    DateTimeOffset.UtcNow.AddMinutes(15)),
                DateTimeOffset.UtcNow.AddMinutes(15)));
        }
    }

    private sealed class StaticCentralParkingResponseHandler : HttpMessageHandler
    {
        private readonly string _responseJson;

        public StaticCentralParkingResponseHandler(object response) =>
            _responseJson = JsonSerializer.Serialize(response);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_responseJson, Encoding.UTF8, "application/json")
            });
    }

    private sealed class PayMongoFailureResponseHandler : HttpMessageHandler
    {
        private readonly string _responseJson;

        public PayMongoFailureResponseHandler(string responseJson) => _responseJson = responseJson;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent(_responseJson)
            });
    }

    private sealed class FakePreDispatchAvailabilityResolver : IProviderPreDispatchAvailabilityResolver
    {
        private readonly Dictionary<string, ProviderPreDispatchAvailability> _results =
            new(StringComparer.OrdinalIgnoreCase);

        public List<(string ProviderCode, string PaymentMethod)> CapturedRequests { get; } = [];

        public void SetUnavailable(string providerCode, string evidenceCode)
        {
            _results[providerCode] = ProviderPreDispatchAvailability.Unavailable(evidenceCode);
        }

        public ProviderPreDispatchAvailability Resolve(string providerCode, string paymentMethod)
        {
            CapturedRequests.Add((providerCode, paymentMethod));
            return _results.TryGetValue(providerCode, out var result)
                ? result
                : ProviderPreDispatchAvailability.Available();
        }
    }
}
