using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Integrations;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Persistence;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Providers;
using ExitPass.PaymentOrchestrator.Application.UseCases.InitiateProviderPayment;
using ExitPass.PaymentOrchestrator.Application.UseCases.QueryProviderSessionStatus;
using ExitPass.PaymentOrchestrator.Application.UseCases.RecoverProviderPaymentOutcome;
using ExitPass.PaymentOrchestrator.Contracts.Internal;
using ExitPass.PaymentOrchestrator.Contracts.Payments;
using ExitPass.PaymentOrchestrator.Infrastructure.Providers.AubQrph;
using ExitPass.PaymentOrchestrator.Infrastructure.Providers.PayMongo;
using ExitPass.PaymentOrchestrator.UnitTests.Infrastructure.Providers.AubQrph;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace ExitPass.PaymentOrchestrator.UnitTests.Application.UseCases.InitiateProviderPayment;

/// <summary>
/// Unit tests for <see cref="InitiateProviderPaymentHandler"/>.
///
/// BRD:
/// - 9.9 Payment Initiation
/// - 12 Payment Orchestration
///
/// SDD:
/// - 10.5.1 Initiate Provider Payment
///
/// Invariants Enforced:
/// - Provider session creation must remain traceable to a single PaymentAttempt.
/// - POA may initiate provider flows but may not finalize PaymentAttempt state.
/// </summary>
public sealed class InitiateProviderPaymentHandlerTests
{
    private static readonly Guid StablePaymentAttemptId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    [Fact]
    public async Task AubCreateWithoutTransactionId_PersistsAbsenceAndFirstInquiryUsesOnlyMerchantOrder()
    {
        using var fixture = new AubQrphTestFixture();
        var transport = new SequencedAubHandler(
            fixture.SignProviderFields(new Dictionary<string, string?>
            {
                ["status"] = "0",
                ["result_code"] = "0",
                ["mch_id"] = fixture.Options.MerchantId,
                ["out_trade_no"] = "EP_ORDER_0001",
                ["invoiceId"] = "1234567890123456",
                ["code_url"] = "000201010212qr-payload",
                ["code_img_url"] = "https://aub.test/qr/123",
                ["expiration_date"] = "20261202210000"
            }),
            SignedPaidQueryResponse(fixture),
            SignedPaidQueryResponse(fixture));
        var adapter = new AubQrphPaymentAdapter(
            fixture.CreateClient(transport),
            Options.Create(fixture.Options),
            fixture.Codec,
            fixture.SignatureService);
        var registry = Substitute.For<IPaymentProviderRegistry>();
        registry.GetRequired("AUB", "AUB_QRPH").Returns(adapter);
        var repository = new InMemoryProviderSessionRepository();
        var initiate = new InitiateProviderPaymentHandler(
            NullLogger<InitiateProviderPaymentHandler>.Instance,
            registry,
            repository);
        var parkingSessionId = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
        var request = new InitiateProviderPaymentRequest(
            StablePaymentAttemptId,
            "AUB",
            "AUB_QRPH",
            "QRPH",
            5000,
            "PHP",
            "ExitPass parking payment",
            "aub-create-inquiry-persistence",
            "https://webpay.test/success",
            "https://webpay.test/failure",
            "https://webpay.test/cancel",
            "https://webpay.test/v1/provider/aub/qrph/notifications",
            new Dictionary<string, string>
            {
                ["payment_attempt_id"] = StablePaymentAttemptId.ToString("D"),
                ["correlation_id"] = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb",
                ["parking_session_id"] = parkingSessionId.ToString("D"),
                [AubQrphPaymentAdapter.MerchantOrderReferenceMetadataKey] = "EP_ORDER_0001",
                [AubQrphPaymentAdapter.MerchantProfileCodeMetadataKey] = "AUB_DEV",
                [AubQrphPaymentAdapter.MerchantIdMetadataKey] = fixture.Options.MerchantId,
                [AubQrphPaymentAdapter.ProviderEnvironmentMetadataKey] = "TEST"
            },
            CustomerDisplayName: null,
            OriginalCommercialTerms: new ProviderPaymentCommercialTerms(
                SchemaVersion: 1,
                ParkingSessionId: parkingSessionId,
                TariffSnapshotId: Guid.Parse("dddddddd-0000-0000-0000-000000000001"),
                SiteGroupId: null,
                SiteId: null,
                VendorSystemId: "HIKCENTRAL",
                TicketReference: "25741199001",
                PlateNumber: "DURABLE1",
                EntryTime: DateTimeOffset.Parse("2026-12-05T08:00:00+08:00"),
                GrossAmountMinorUnits: 5000,
                CouponDiscountAmountMinorUnits: 0,
                NetPayableMinorUnits: 5000,
                Currency: "PHP",
                TariffName: "TEST TARIFF",
                TariffVersion: "v1",
                TariffSource: "HIKCENTRAL",
                VehicleTypeCode: "CAR",
                ManualExitRequired: false,
                StatutoryDiscountApplied: false,
                StatutoryDiscountValidationId: null,
                StatutoryDiscountApplicationId: null,
                StatutoryDiscountDecisionCommandId: null,
                OriginalTariffSnapshotId: null,
                EffectiveTariffSnapshotId: Guid.Parse("dddddddd-0000-0000-0000-000000000001"),
                AppliedTariffSnapshotId: null,
                PolicyResolutionBasis: null,
                StatutoryDiscountPolicyReferenceId: null,
                BenefitType: null,
                StatutoryDiscountEntitlementType: null,
                StatutoryDiscountAmountMinorUnits: null,
                StatutoryDiscountFinalPayableMinorUnits: null,
                StatutoryDiscountDecisionTimestamp: null));

        var initiated = await initiate.HandleAsync(request, CancellationToken.None);
        var persistedAfterCreate = Assert.Single(repository.Records);
        Assert.Null(initiated.ProviderReference);
        Assert.Null(persistedAfterCreate.ProviderReference);
        Assert.Equal("EP_ORDER_0001", persistedAfterCreate.MerchantOrderReference);
        using (var persistedRequest = JsonDocument.Parse(persistedAfterCreate.RequestPayloadJson))
        {
            var commercialTerms = persistedRequest.RootElement.GetProperty("OriginalCommercialTerms");
            Assert.Equal(1, commercialTerms.GetProperty("SchemaVersion").GetInt32());
            Assert.Equal(5000, commercialTerms.GetProperty("GrossAmountMinorUnits").GetInt64());
            Assert.Equal(0, commercialTerms.GetProperty("CouponDiscountAmountMinorUnits").GetInt64());
            Assert.Equal(5000, commercialTerms.GetProperty("NetPayableMinorUnits").GetInt64());
            Assert.Equal("PHP", commercialTerms.GetProperty("Currency").GetString());
            Assert.Equal(
                Guid.Parse("dddddddd-0000-0000-0000-000000000001"),
                commercialTerms.GetProperty("EffectiveTariffSnapshotId").GetGuid());
        }
        Assert.DoesNotContain("OriginalCommercialTerms", transport.RequestBodies[0], StringComparison.Ordinal);

        var query = new QueryProviderSessionStatusHandler(
            NullLogger<QueryProviderSessionStatusHandler>.Instance,
            repository,
            new IProviderStatusQueryAdapter[] { adapter });
        var reporter = new FailOnceOutcomeReporter();
        var recover = new RecoverProviderPaymentOutcomeHandler(
            NullLogger<RecoverProviderPaymentOutcomeHandler>.Instance,
            repository,
            query,
            reporter);
        var recovery = new RecoverProviderPaymentOutcomeCommand(
            StablePaymentAttemptId,
            parkingSessionId,
            5000,
            "PHP",
            Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            recover.HandleAsync(recovery, CancellationToken.None));
        var retry = await recover.HandleAsync(recovery, CancellationToken.None);

        Assert.True(retry.Reported);
        Assert.Equal("EP_ORDER_0001", Assert.Single(repository.Records).ProviderReference);
        Assert.Equal(3, transport.RequestBodies.Count);
        var firstInquiry = fixture.Codec.Parse(transport.RequestBodies[1]).Fields;
        Assert.Equal("EP_ORDER_0001", firstInquiry["out_trade_no"]);
        Assert.False(firstInquiry.ContainsKey("transaction_id"));
        var retryInquiry = fixture.Codec.Parse(transport.RequestBodies[2]).Fields;
        Assert.Equal("EP_ORDER_0001", retryInquiry["out_trade_no"]);
        Assert.Equal("EP_ORDER_0001", retryInquiry["transaction_id"]);
        Assert.Equal(2, reporter.Attempts);
    }

    /// <summary>
    /// Verifies that the handler returns a redirect handoff for a PayMongo Checkout Session flow.
    /// </summary>
    [Fact]
    public async Task HandleAsync_ReturnsRedirectHandoff_ForPayMongoCheckout()
    {
        var registry = Substitute.For<IPaymentProviderRegistry>();
        var repository = Substitute.For<IProviderSessionRepository>();
        var adapter = Substitute.For<IPaymentProviderAdapter>();
        CreateProviderPaymentSessionCommand? capturedCommand = null;

        var paymentAttemptId = Guid.NewGuid();

        registry.GetRequired("PAYMONGO", "PAYMONGO_CHECKOUT_SESSION").Returns(adapter);
        repository.TryReserveInitiationAsync(
                Arg.Any<ProviderSessionInitiationReservation>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var reservation = call.Arg<ProviderSessionInitiationReservation>();
                return new ProviderSessionInitiationReservationResult(
                    ProviderSessionInitiationReservationOutcome.Acquired,
                    ReservedProviderSession(reservation));
            });
        repository.CompleteInitiationAsync(
                Arg.Any<Guid>(),
                Arg.Any<ProviderSessionRecord>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        adapter.CreatePaymentSessionAsync(
                Arg.Any<CreateProviderPaymentSessionCommand>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedCommand = call.Arg<CreateProviderPaymentSessionCommand>();
                return new CreateProviderPaymentSessionResult(
                    "cs_test_123",
                    "cs_test_123",
                    "PENDING_PROVIDER",
                    new ProviderHandoffDto(
                        ProviderHandoffType.Redirect,
                        "https://checkout.paymongo.test/session",
                        "GET",
                        null,
                        null,
                        null,
                        DateTimeOffset.UtcNow.AddMinutes(30)),
                    DateTimeOffset.UtcNow.AddMinutes(30),
                    "{\"data\":{}}");
            });

        var handler = new InitiateProviderPaymentHandler(
            NullLogger<InitiateProviderPaymentHandler>.Instance,
            registry,
            repository);

        var request = new InitiateProviderPaymentRequest(
            paymentAttemptId,
            "PAYMONGO",
            "PAYMONGO_CHECKOUT_SESSION",
            "QRPH",
            15000,
            "PHP",
            "ExitPass parking payment",
            Guid.NewGuid().ToString("N"),
            "https://example.test/success",
            "https://example.test/failure",
            "https://example.test/cancel",
            "https://example.test/webhook",
            new Dictionary<string, string> { ["payment_attempt_id"] = paymentAttemptId.ToString() });

        var response = await handler.HandleAsync(request, CancellationToken.None);

        Assert.Equal(paymentAttemptId, response.PaymentAttemptId);
        Assert.Equal("PAYMONGO", response.ProviderCode);
        Assert.Equal("PAYMONGO_CHECKOUT_SESSION", response.ProviderProduct);
        Assert.Equal("cs_test_123", response.ProviderSessionId);
        Assert.Equal(ProviderHandoffType.Redirect, response.ProviderHandoff.Type);
        Assert.Equal("https://checkout.paymongo.test/session", response.ProviderHandoff.RedirectUrl);
        Assert.Equal("QRPH", capturedCommand!.PaymentMethod);
    }

    /// <summary>
    /// Verifies that the handler completes the durable provider-session reservation after successful provider creation.
    /// </summary>
    [Fact]
    public async Task HandleAsync_CompletesProviderSessionReservation()
    {
        var registry = Substitute.For<IPaymentProviderRegistry>();
        var repository = Substitute.For<IProviderSessionRepository>();
        var adapter = Substitute.For<IPaymentProviderAdapter>();

        var paymentAttemptId = Guid.NewGuid();

        registry.GetRequired("PAYMONGO", "PAYMONGO_CHECKOUT_SESSION").Returns(adapter);
        repository.TryReserveInitiationAsync(
                Arg.Any<ProviderSessionInitiationReservation>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var reservation = call.Arg<ProviderSessionInitiationReservation>();
                return new ProviderSessionInitiationReservationResult(
                    ProviderSessionInitiationReservationOutcome.Acquired,
                    ReservedProviderSession(reservation));
            });
        repository.CompleteInitiationAsync(
                Arg.Any<Guid>(),
                Arg.Any<ProviderSessionRecord>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        adapter.CreatePaymentSessionAsync(
                Arg.Any<CreateProviderPaymentSessionCommand>(),
                Arg.Any<CancellationToken>())
            .Returns(new CreateProviderPaymentSessionResult(
                "cs_test_456",
                "cs_test_456",
                "PENDING_PROVIDER",
                new ProviderHandoffDto(
                    ProviderHandoffType.Redirect,
                    "https://checkout.paymongo.test/another-session",
                    "GET",
                    null,
                    null,
                    null,
                    DateTimeOffset.UtcNow.AddMinutes(30)),
                DateTimeOffset.UtcNow.AddMinutes(30),
                "{\"data\":{\"id\":\"cs_test_456\"}}"));

        var handler = new InitiateProviderPaymentHandler(
            NullLogger<InitiateProviderPaymentHandler>.Instance,
            registry,
            repository);

        var request = new InitiateProviderPaymentRequest(
            paymentAttemptId,
            "PAYMONGO",
            "PAYMONGO_CHECKOUT_SESSION",
            "CARD",
            25000,
            "PHP",
            "ExitPass parking payment",
            Guid.NewGuid().ToString("N"),
            "https://example.test/success",
            "https://example.test/failure",
            "https://example.test/cancel",
            "https://example.test/webhook",
            new Dictionary<string, string> { ["payment_attempt_id"] = paymentAttemptId.ToString() });

        await handler.HandleAsync(request, CancellationToken.None);

        await repository.Received(1).CompleteInitiationAsync(
            Arg.Any<Guid>(),
            Arg.Is<ProviderSessionRecord>(x =>
                x.PaymentAttemptId == paymentAttemptId &&
                x.ProviderCode == "PAYMONGO" &&
                x.ProviderProduct == "PAYMONGO_CHECKOUT_SESSION" &&
                x.ProviderSessionId == "cs_test_456" &&
                x.SessionStatus == "PENDING_PROVIDER"),
            Arg.Any<CancellationToken>());
        await repository.DidNotReceive().AddAsync(
            Arg.Any<ProviderSessionRecord>(),
            Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Verifies an existing durable provider session is replayed without provider initiation or duplicate persistence.
    /// </summary>
    [Fact]
    public async Task HandleAsync_WhenProviderSessionAlreadyExists_ReconstructsResponseWithoutProviderCall()
    {
        var registry = new FakePaymentProviderRegistry(new CapturingPaymentProviderAdapter());
        var repository = new InMemoryProviderSessionRepository();
        repository.Seed(ExistingProviderSession("cs_test_existing", "https://checkout.paymongo.test/existing", "PENDING"));
        var handler = new InitiateProviderPaymentHandler(
            NullLogger<InitiateProviderPaymentHandler>.Instance,
            registry,
            repository);

        var response = await handler.HandleAsync(DefaultRequest(), CancellationToken.None);

        Assert.Equal(StablePaymentAttemptId, response.PaymentAttemptId);
        Assert.Equal("cs_test_existing", response.ProviderSessionId);
        Assert.Equal("https://checkout.paymongo.test/existing", response.ProviderHandoff.RedirectUrl);
        Assert.Equal(0, registry.Adapter.CreateCallCount);
        Assert.Equal(0, repository.AddCallCount);
        Assert.Equal(0, repository.CompleteCallCount);
    }

    /// <summary>
    /// Verifies concurrent identical initiations converge on one provider call and one durable provider session.
    /// </summary>
    [Fact]
    public async Task HandleAsync_WhenConcurrentRequestsTargetSameAttempt_CreatesOneProviderSession()
    {
        var adapter = new CapturingPaymentProviderAdapter();
        var registry = new FakePaymentProviderRegistry(adapter);
        var repository = new InMemoryProviderSessionRepository();
        var handler = new InitiateProviderPaymentHandler(
            NullLogger<InitiateProviderPaymentHandler>.Instance,
            registry,
            repository);

        var first = handler.HandleAsync(DefaultRequest(), CancellationToken.None);
        var second = handler.HandleAsync(DefaultRequest(), CancellationToken.None);

        var responses = await Task.WhenAll(first, second);

        Assert.All(responses, response =>
        {
            Assert.Equal(StablePaymentAttemptId, response.PaymentAttemptId);
            Assert.Equal("cs_test_created_001", response.ProviderSessionId);
            Assert.Equal("https://checkout.paymongo.test/created", response.ProviderHandoff.RedirectUrl);
        });
        Assert.Equal(1, adapter.CreateCallCount);
        Assert.Equal(1, repository.CompleteCallCount);
        Assert.Single(repository.Records);
    }

    /// <summary>
    /// Verifies independently constructed handlers converge through durable repository reservation.
    /// </summary>
    [Fact]
    public async Task HandleAsync_WhenIndependentHandlersRace_UsesOneDurableProviderInitiation()
    {
        var adapter = new CapturingPaymentProviderAdapter();
        var registry = new FakePaymentProviderRegistry(adapter);
        var repository = new InMemoryProviderSessionRepository();
        var firstHandler = new InitiateProviderPaymentHandler(
            NullLogger<InitiateProviderPaymentHandler>.Instance,
            registry,
            repository);
        var secondHandler = new InitiateProviderPaymentHandler(
            NullLogger<InitiateProviderPaymentHandler>.Instance,
            registry,
            repository);

        var first = firstHandler.HandleAsync(DefaultRequest(), CancellationToken.None);
        var second = secondHandler.HandleAsync(DefaultRequest(), CancellationToken.None);

        var responses = await Task.WhenAll(first, second);

        Assert.All(responses, response =>
        {
            Assert.Equal(StablePaymentAttemptId, response.PaymentAttemptId);
            Assert.Equal("cs_test_created_001", response.ProviderSessionId);
            Assert.Equal("https://checkout.paymongo.test/created", response.ProviderHandoff.RedirectUrl);
        });
        Assert.Equal(1, adapter.CreateCallCount);
        Assert.Equal(1, repository.AcquiredReservationCount);
        Assert.Equal(1, repository.ExistingReservationCount);
        Assert.Equal(1, repository.CompleteCallCount);
        Assert.Single(repository.Records);
    }

    [Fact]
    public async Task HandleAsync_WhenProviderDispatchIsUncertain_ReturnsControlledReconciliationAndPreservesBinding()
    {
        var adapter = new CapturingPaymentProviderAdapter
        {
            InitiationFailure = new ProviderPaymentInitiationException(
                "PROVIDER_CREATE_UNCERTAIN",
                "safe provider message",
                ProviderPaymentInitiationFailureClassification.DispatchUncertain)
        };
        var repository = new InMemoryProviderSessionRepository();
        var handler = new InitiateProviderPaymentHandler(
            NullLogger<InitiateProviderPaymentHandler>.Instance,
            new FakePaymentProviderRegistry(adapter),
            repository);

        var exception = await Assert.ThrowsAsync<ProviderSessionInitiationPendingException>(
            () => handler.HandleAsync(DefaultRequest(), CancellationToken.None));

        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_RECONCILIATION_REQUIRED", exception.ErrorCode);
        Assert.True(exception.Retryable);
        Assert.Equal("DISPATCHING", exception.Status);
        Assert.Single(repository.Records);
        Assert.Equal("DISPATCHING", repository.Records[0].DispatchState);
        Assert.Equal(0, repository.CompleteCallCount);
        Assert.Equal(1, adapter.CreateCallCount);
    }

    [Fact]
    public async Task HandleAsync_WhenProviderRejectsSecureConfiguration_ReturnsControlledNonOutageErrorAndPreservesBinding()
    {
        var adapter = new CapturingPaymentProviderAdapter
        {
            InitiationFailure = new ProviderPaymentInitiationException(
                "PROVIDER_CONFIGURATION_REJECTED",
                "safe provider message",
                ProviderPaymentInitiationFailureClassification.SecurityOrConfiguration)
        };
        var repository = new InMemoryProviderSessionRepository();
        var handler = new InitiateProviderPaymentHandler(
            NullLogger<InitiateProviderPaymentHandler>.Instance,
            new FakePaymentProviderRegistry(adapter),
            repository);

        var exception = await Assert.ThrowsAsync<ProviderSessionInitiationPendingException>(
            () => handler.HandleAsync(DefaultRequest(), CancellationToken.None));

        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_REJECTED", exception.ErrorCode);
        Assert.Equal(
            ProviderPaymentInitiationFailureClassification.SecurityOrConfiguration,
            exception.FailureClassification);
        Assert.False(exception.Retryable);
        Assert.Equal("DISPATCHING", exception.Status);
        Assert.DoesNotContain("provider message", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(repository.Records);
        Assert.Equal("DISPATCHING", repository.Records[0].DispatchState);
        Assert.Equal(0, repository.CompleteCallCount);
    }

    [Theory]
    [MemberData(nameof(InvalidPayMongoNoOrderEvidenceResponses))]
    public async Task HandleAsync_WhenPayMongoNoOrderEvidenceIsInvalid_PersistsNoVerifiedRejection(
        string responseJson,
        string expectedDiagnosticCode)
    {
        var transport = new StaticPayMongoResponseHandler(responseJson);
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
            new PayMongoClient(new HttpClient(transport), options),
            options);
        var registry = Substitute.For<IPaymentProviderRegistry>();
        registry.GetRequired("PAYMONGO", "PAYMONGO_CHECKOUT_SESSION").Returns(adapter);
        var repository = new InMemoryProviderSessionRepository();
        var handler = new InitiateProviderPaymentHandler(
            NullLogger<InitiateProviderPaymentHandler>.Instance,
            registry,
            repository);

        var exception = await Assert.ThrowsAsync<ProviderSessionInitiationPendingException>(
            () => handler.HandleAsync(DefaultRequest(), CancellationToken.None));

        Assert.Equal(
            ProviderPaymentInitiationFailureClassification.SecurityOrConfiguration,
            exception.FailureClassification);
        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_REJECTED", exception.ErrorCode);
        Assert.Equal(1, transport.CallCount);
        var persisted = Assert.Single(repository.Records);
        Assert.Equal("DISPATCHING", persisted.DispatchState);
        Assert.NotEqual("FAILED", persisted.SessionStatus);
        Assert.DoesNotContain(
            "VERIFIED_CREATE_REJECTED_NO_ORDER",
            persisted.ResponsePayloadJson,
            StringComparison.Ordinal);
        Assert.Contains(expectedDiagnosticCode, persisted.ResponsePayloadJson, StringComparison.Ordinal);
        if (string.Equals(expectedDiagnosticCode, "PAYMONGO_ERROR_ENVELOPE_VALID", StringComparison.Ordinal))
        {
            Assert.Contains("synthetic_unsupported_auth", persisted.ResponsePayloadJson, StringComparison.Ordinal);
        }
        Assert.Contains("SECURITY_OR_CONFIGURATION", persisted.ResponsePayloadJson, StringComparison.Ordinal);
        Assert.DoesNotContain("provider detail", persisted.ResponsePayloadJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Authorization", persisted.ResponsePayloadJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Basic", persisted.ResponsePayloadJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sk_test_review_fixture_credential", persisted.ResponsePayloadJson, StringComparison.Ordinal);
        Assert.DoesNotContain("cs_nested_review_fixture", persisted.ResponsePayloadJson, StringComparison.Ordinal);
        Assert.DoesNotContain("pi_nested_review_fixture", persisted.ResponsePayloadJson, StringComparison.Ordinal);
        Assert.Equal(1, repository.DiagnosticOnlyCallCount);
        Assert.Equal(0, repository.RejectedAfterDispatchCallCount);
        Assert.Equal(0, repository.FailedBeforeDispatchCallCount);
        Assert.Equal(0, repository.CompleteCallCount);
    }

    [Fact]
    public async Task HandleAsync_WhenAdapterSuppliesCredentialLikeDiagnostics_DoesNotLogOrPersistThem()
    {
        const string credentialLikeToken = "sk_test_review_fixture_credential";
        const string bearerCredential = "provider-bearer-credential";
        const string basicCredential = "provider-basic-credential";
        var adapter = new CapturingPaymentProviderAdapter
        {
            InitiationFailure = new ProviderPaymentInitiationException(
                credentialLikeToken,
                $"A provider rejected the request with {credentialLikeToken}.",
                ProviderPaymentInitiationFailureClassification.SecurityOrConfiguration,
                providerDiagnosticCode: credentialLikeToken,
                providerFailureStage: credentialLikeToken,
                providerHttpStatusCode: (int)HttpStatusCode.Unauthorized,
                providerReasonCode: credentialLikeToken,
                providerOperation: credentialLikeToken,
                hasCompleteErrorEnvelope: false,
                hasContradictoryProviderOrderEvidence: false,
                providerMessage: $"Authorization\t :\r\nBearer\t{bearerCredential}",
                providerErrorCode: credentialLikeToken,
                providerErrorMessage: $"Basic\r\n{basicCredential}",
                providerSignatureState: "INVALID",
                providerTextVerification: "UNVERIFIED")
        };
        var repository = new InMemoryProviderSessionRepository();
        var logger = new CapturingLogger<InitiateProviderPaymentHandler>();
        var handler = new InitiateProviderPaymentHandler(
            logger,
            new FakePaymentProviderRegistry(adapter),
            repository);

        var exception = await Assert.ThrowsAsync<ProviderSessionInitiationPendingException>(
            () => handler.HandleAsync(DefaultRequest(), CancellationToken.None));

        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_REJECTED", exception.ErrorCode);
        Assert.Equal(
            ProviderPaymentInitiationFailureClassification.SecurityOrConfiguration,
            exception.FailureClassification);
        var persisted = Assert.Single(repository.Records);
        Assert.DoesNotContain(credentialLikeToken, persisted.ResponsePayloadJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            logger.Messages,
            message => message.Contains(credentialLikeToken, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(bearerCredential, persisted.ResponsePayloadJson, StringComparison.Ordinal);
        Assert.DoesNotContain(basicCredential, persisted.ResponsePayloadJson, StringComparison.Ordinal);
        Assert.DoesNotContain(
            logger.Messages,
            message => message.Contains(bearerCredential, StringComparison.Ordinal));
        Assert.DoesNotContain(
            logger.Messages,
            message => message.Contains(basicCredential, StringComparison.Ordinal));
        Assert.Contains("REDACTED", persisted.ResponsePayloadJson, StringComparison.Ordinal);
        Assert.Equal(1, repository.DiagnosticOnlyCallCount);
        Assert.Equal(0, repository.RejectedAfterDispatchCallCount);
        Assert.Equal(0, repository.CompleteCallCount);
    }

    [Fact]
    public async Task HandleAsync_WhenAubReturnsSignedBusinessRejection_PersistsVerifiedSanitizedDiagnostics()
    {
        using var fixture = new AubQrphTestFixture();
        var providerResponse = fixture.SignProviderFields(new Dictionary<string, string?>
        {
            ["status"] = "0",
            ["message"] = "Communication accepted",
            ["result_code"] = "ORDER_AUTHORIZATION_MISSING",
            ["err_code"] = "PARENT_NOT_AUTHORIZED",
            ["err_msg"] = "Parent merchant do not have order authorisation",
            ["mch_id"] = fixture.Options.MerchantId,
            ["out_trade_no"] = "EP_ORDER_0001"
        });
        var providerSignature = fixture.Codec.Parse(providerResponse).Fields["sign"];
        var transport = new CapturingHandler((_, _) => CapturingHandler.Xml(providerResponse));
        var adapter = new AubQrphPaymentAdapter(
            fixture.CreateClient(transport),
            Options.Create(fixture.Options),
            fixture.Codec,
            fixture.SignatureService);
        var registry = Substitute.For<IPaymentProviderRegistry>();
        registry.GetRequired("AUB", fixture.Options.ProviderProductCode).Returns(adapter);
        var repository = new InMemoryProviderSessionRepository();
        var handler = new InitiateProviderPaymentHandler(
            NullLogger<InitiateProviderPaymentHandler>.Instance,
            registry,
            repository);
        var correlationId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var request = DefaultRequest() with
        {
            ProviderCode = "AUB",
            ProviderProduct = fixture.Options.ProviderProductCode,
            AmountMinor = 5000,
            Metadata = new Dictionary<string, string>
            {
                ["payment_attempt_id"] = StablePaymentAttemptId.ToString("D"),
                ["correlation_id"] = correlationId.ToString("D"),
                [AubQrphPaymentAdapter.MerchantOrderReferenceMetadataKey] = "EP_ORDER_0001",
                [AubQrphPaymentAdapter.MerchantProfileCodeMetadataKey] = fixture.Options.MerchantProfile,
                [AubQrphPaymentAdapter.MerchantIdMetadataKey] = fixture.Options.MerchantId,
                [AubQrphPaymentAdapter.ProviderEnvironmentMetadataKey] = fixture.Options.Environment
            }
        };

        var exception = await Assert.ThrowsAsync<ProviderSessionInitiationPendingException>(() =>
            handler.HandleAsync(request, CancellationToken.None));

        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_REJECTED", exception.ErrorCode);
        Assert.Equal(
            ProviderPaymentInitiationFailureClassification.SecurityOrConfiguration,
            exception.FailureClassification);
        Assert.Equal(1, transport.CallCount);
        var persisted = Assert.Single(repository.Records);
        using var document = JsonDocument.Parse(persisted.ResponsePayloadJson);
        var evidence = document.RootElement;
        Assert.Equal("AUB_QRPH_BUSINESS_REJECTED", evidence.GetProperty("provider_diagnostic_code").GetString());
        Assert.Equal(AubQrphClient.CreateService, evidence.GetProperty("provider_operation").GetString());
        Assert.Equal("CREATE_RESPONSE_VALIDATION", evidence.GetProperty("provider_failure_stage").GetString());
        Assert.Equal("ORDER_AUTHORIZATION_MISSING", evidence.GetProperty("provider_result_code").GetString());
        Assert.Equal("PARENT_NOT_AUTHORIZED", evidence.GetProperty("provider_error_code").GetString());
        Assert.Equal("Parent merchant do not have order authorisation", evidence.GetProperty("provider_error_message").GetString());
        Assert.Equal("VERIFIED", evidence.GetProperty("provider_signature_state").GetString());
        Assert.Equal("VERIFIED", evidence.GetProperty("provider_text_verification").GetString());
        Assert.Equal(correlationId, evidence.GetProperty("correlation_id").GetGuid());
        Assert.DoesNotContain(providerSignature, persisted.ResponsePayloadJson, StringComparison.Ordinal);
        Assert.Equal("DISPATCHING", persisted.DispatchState);
        Assert.Equal(1, repository.DiagnosticOnlyCallCount);
        Assert.Equal(0, repository.RejectedAfterDispatchCallCount);
        Assert.Equal(0, repository.FailedBeforeDispatchCallCount);
        Assert.Equal(0, repository.CompleteCallCount);
    }

    [Fact]
    public async Task HandleAsync_WhenStrongerEvidenceWinsDiagnosticRace_DoesNotOverwriteIt()
    {
        var transport = new StaticPayMongoResponseHandler(
            """{ "errors": [ { "code": "synthetic_unsupported_auth" } ] }""");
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
            new PayMongoClient(new HttpClient(transport), options),
            options);
        var registry = Substitute.For<IPaymentProviderRegistry>();
        registry.GetRequired("PAYMONGO", "PAYMONGO_CHECKOUT_SESSION").Returns(adapter);
        var repository = new InMemoryProviderSessionRepository
        {
            AdvanceToPaidBeforeDiagnosticOnlyWrite = true
        };
        var handler = new InitiateProviderPaymentHandler(
            NullLogger<InitiateProviderPaymentHandler>.Instance,
            registry,
            repository);

        var exception = await Assert.ThrowsAsync<ProviderSessionInitiationPendingException>(
            () => handler.HandleAsync(DefaultRequest(), CancellationToken.None));

        Assert.Equal(
            ProviderPaymentInitiationFailureClassification.SecurityOrConfiguration,
            exception.FailureClassification);
        var persisted = Assert.Single(repository.Records);
        Assert.Equal("PAID", persisted.SessionStatus);
        Assert.Equal("DISPATCH_CONFIRMED", persisted.DispatchState);
        Assert.Equal("pi_concurrent_verified", persisted.ProviderReference);
        Assert.Contains("verified_provider_outcome", persisted.ResponsePayloadJson, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic_unsupported_auth", persisted.ResponsePayloadJson, StringComparison.Ordinal);
        Assert.Equal(0, repository.DiagnosticOnlyCallCount);
        Assert.Equal(0, repository.RejectedAfterDispatchCallCount);
    }

    [Fact]
    public async Task HandleAsync_WhenProviderIsConclusivelyUnavailableBeforeDispatch_PersistsNotDispatchedFailure()
    {
        var adapter = new CapturingPaymentProviderAdapter
        {
            InitiationFailure = new ProviderPaymentInitiationException(
                "PROVIDER_NAME_RESOLUTION_FAILED",
                "safe provider message",
                ProviderPaymentInitiationFailureClassification.ConclusivePreDispatchUnavailable)
        };
        var repository = new InMemoryProviderSessionRepository();
        var handler = new InitiateProviderPaymentHandler(
            NullLogger<InitiateProviderPaymentHandler>.Instance,
            new FakePaymentProviderRegistry(adapter),
            repository);

        var exception = await Assert.ThrowsAsync<ProviderSessionInitiationPendingException>(
            () => handler.HandleAsync(DefaultRequest(), CancellationToken.None));

        Assert.Equal(ProviderPaymentInitiationFailureClassification.ConclusivePreDispatchUnavailable, exception.FailureClassification);
        Assert.Equal("FAILED", exception.Status);
        var persisted = Assert.Single(repository.Records);
        Assert.Equal("FAILED", persisted.SessionStatus);
        Assert.Equal("NOT_DISPATCHED", persisted.DispatchState);
        Assert.Contains("CONCLUSIVE_PRE_DISPATCH_UNAVAILABLE", persisted.ResponsePayloadJson, StringComparison.Ordinal);
        Assert.Equal(1, repository.FailedBeforeDispatchCallCount);
        Assert.Equal(0, repository.CompleteCallCount);
    }

    [Fact]
    public async Task HandleAsync_WhenProviderConfirmsCreateRejectedWithoutOrder_PersistsDispatchedFailure()
    {
        var adapter = new CapturingPaymentProviderAdapter
        {
            InitiationFailure = new ProviderPaymentInitiationException(
                "PAYMONGO_CREATE_REJECTED_NO_ORDER",
                "safe provider message",
                ProviderPaymentInitiationFailureClassification.VerifiedCreateRejectedNoOrder,
                "PAYMONGO_ERROR_ENVELOPE_VALID",
                "CREATE_HTTP_RESPONSE",
                (int)HttpStatusCode.Unauthorized,
                "api_key_not_found",
                "CREATE",
                hasCompleteErrorEnvelope: true,
                hasContradictoryProviderOrderEvidence: false)
        };
        var repository = new InMemoryProviderSessionRepository();
        var handler = new InitiateProviderPaymentHandler(
            NullLogger<InitiateProviderPaymentHandler>.Instance,
            new FakePaymentProviderRegistry(adapter),
            repository);

        var exception = await Assert.ThrowsAsync<ProviderSessionInitiationPendingException>(
            () => handler.HandleAsync(DefaultRequest(), CancellationToken.None));

        Assert.Equal(
            ProviderPaymentInitiationFailureClassification.VerifiedCreateRejectedNoOrder,
            exception.FailureClassification);
        Assert.Equal("PAYMENT_PROVIDER_CREATE_REJECTED_NO_ORDER", exception.ErrorCode);
        Assert.Equal("FAILED", exception.Status);
        var persisted = Assert.Single(repository.Records);
        Assert.Equal("FAILED", persisted.SessionStatus);
        Assert.Equal("DISPATCH_CONFIRMED", persisted.DispatchState);
        Assert.Contains("VERIFIED_CREATE_REJECTED_NO_ORDER", persisted.ResponsePayloadJson, StringComparison.Ordinal);
        Assert.Contains("api_key_not_found", persisted.ResponsePayloadJson, StringComparison.Ordinal);
        Assert.Contains("CREATE_HTTP_RESPONSE", persisted.ResponsePayloadJson, StringComparison.Ordinal);
        Assert.Equal(1, repository.RejectedAfterDispatchCallCount);
        Assert.Equal(0, repository.FailedBeforeDispatchCallCount);
        Assert.Equal(0, repository.CompleteCallCount);

        var replay = await Assert.ThrowsAsync<ProviderSessionInitiationPendingException>(
            () => handler.HandleAsync(DefaultRequest(), CancellationToken.None));

        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_NOT_REUSABLE", replay.ErrorCode);
        Assert.Equal(1, adapter.CreateCallCount);
        Assert.Equal(1, repository.RejectedAfterDispatchCallCount);
    }

    /// <summary>
    /// Verifies a crash-window reservation without provider handoff fails closed without calling the provider.
    /// </summary>
    [Fact]
    public async Task HandleAsync_WhenIncompleteReservationExists_ReturnsPendingWithoutProviderCall()
    {
        var adapter = new CapturingPaymentProviderAdapter();
        var registry = new FakePaymentProviderRegistry(adapter);
        var repository = new InMemoryProviderSessionRepository();
        repository.Seed(new ProviderSessionRecord(
            Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd"),
            StablePaymentAttemptId,
            "PAYMONGO",
            "PAYMONGO_CHECKOUT_SESSION",
            string.Empty,
            null,
            "CREATED",
            null,
            null,
            null,
            "webpay-test-idempotency",
            Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
            "{}",
            "{}",
            DateTimeOffset.UtcNow,
            15000,
            "PHP"));
        var handler = new InitiateProviderPaymentHandler(
            NullLogger<InitiateProviderPaymentHandler>.Instance,
            registry,
            repository);

        var exception = await Assert.ThrowsAsync<ProviderSessionInitiationPendingException>(
            () => handler.HandleAsync(DefaultRequest(), CancellationToken.None));

        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_IN_PROGRESS", exception.ErrorCode);
        Assert.Equal(StablePaymentAttemptId, exception.PaymentAttemptId);
        Assert.Equal(0, adapter.CreateCallCount);
        Assert.Equal(0, repository.CompleteCallCount);
    }

    /// <summary>
    /// Verifies stale incomplete reservations require reconciliation instead of a blind provider retry.
    /// </summary>
    [Fact]
    public async Task HandleAsync_WhenStaleIncompleteReservationExists_ReturnsReconciliationWithoutProviderCall()
    {
        var adapter = new CapturingPaymentProviderAdapter();
        var registry = new FakePaymentProviderRegistry(adapter);
        var repository = new InMemoryProviderSessionRepository();
        repository.Seed(new ProviderSessionRecord(
            Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee"),
            StablePaymentAttemptId,
            "PAYMONGO",
            "PAYMONGO_CHECKOUT_SESSION",
            string.Empty,
            null,
            "CREATED",
            null,
            null,
            null,
            "webpay-test-idempotency",
            Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
            "{}",
            "{}",
            DateTimeOffset.UtcNow.AddMinutes(-10),
            15000,
            "PHP"));
        var handler = new InitiateProviderPaymentHandler(
            NullLogger<InitiateProviderPaymentHandler>.Instance,
            registry,
            repository);

        var exception = await Assert.ThrowsAsync<ProviderSessionInitiationPendingException>(
            () => handler.HandleAsync(DefaultRequest(), CancellationToken.None));

        Assert.Equal("PAYMENT_PROVIDER_HANDOFF_RECONCILIATION_REQUIRED", exception.ErrorCode);
        Assert.Equal(StablePaymentAttemptId, exception.PaymentAttemptId);
        Assert.Equal(0, adapter.CreateCallCount);
        Assert.Equal(0, repository.CompleteCallCount);
    }

    private static InitiateProviderPaymentRequest DefaultRequest()
    {
        return new InitiateProviderPaymentRequest(
            StablePaymentAttemptId,
            "PAYMONGO",
            "PAYMONGO_CHECKOUT_SESSION",
            "QRPH",
            15000,
            "PHP",
            "ExitPass parking payment",
            "webpay-test-idempotency",
            "https://example.test/success",
            "https://example.test/failure",
            "https://example.test/cancel",
            "https://example.test/webhook",
            new Dictionary<string, string>
            {
                ["payment_attempt_id"] = StablePaymentAttemptId.ToString(),
                ["correlation_id"] = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"
            });
    }

    private static string SignedPaidQueryResponse(AubQrphTestFixture fixture) =>
        fixture.SignProviderFields(new Dictionary<string, string?>
        {
            ["status"] = "0",
            ["result_code"] = "0",
            ["mch_id"] = fixture.Options.MerchantId,
            ["trade_type"] = AubQrphClient.CreateService,
            ["invoice_id"] = "1234567890123456",
            ["out_trade_no"] = "EP_ORDER_0001",
            ["transaction_id"] = "EP_ORDER_0001",
            ["total_fee"] = "5000",
            ["fee_type"] = "PHP",
            ["time_end"] = "20261202204530"
        });

    private static ProviderSessionRecord ExistingProviderSession(
        string providerSessionId,
        string checkoutUrl,
        string sessionStatus)
    {
        return new ProviderSessionRecord(
            Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc"),
            StablePaymentAttemptId,
            "PAYMONGO",
            "PAYMONGO_CHECKOUT_SESSION",
            providerSessionId,
            "pi_test_existing",
            sessionStatus,
            checkoutUrl,
            null,
            DateTimeOffset.UtcNow.AddMinutes(30),
            "webpay-test-idempotency",
            Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
            "{}",
            "{}",
            DateTimeOffset.UtcNow,
            15000,
            "PHP");
    }

    private static ProviderSessionRecord ReservedProviderSession(ProviderSessionInitiationReservation reservation)
    {
        return new ProviderSessionRecord(
            reservation.ProviderSessionRecordId,
            reservation.PaymentAttemptId,
            "PAYMONGO",
            reservation.ProviderProduct,
            string.Empty,
            null,
            "CREATED",
            null,
            null,
            null,
            reservation.IdempotencyKey,
            reservation.CorrelationId,
            reservation.RequestPayloadJson,
            "{}",
            reservation.CreatedAtUtc,
            reservation.AmountMinorUnits,
            reservation.CurrencyCode);
    }

    public static IEnumerable<object[]> InvalidPayMongoNoOrderEvidenceResponses()
    {
        yield return new object[]
        {
            """{ "errors": [ { "code": "synthetic_unsupported_auth" } ] }""",
            "PAYMONGO_ERROR_ENVELOPE_VALID"
        };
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
            """{ "errors": [ { "code": "api_key_not_found\r\nAuthorization=Basic credential" } ] }""",
            "PAYMONGO_INVALID_ERROR_ENVELOPE"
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

    private sealed class FakePaymentProviderRegistry : IPaymentProviderRegistry
    {
        public FakePaymentProviderRegistry(CapturingPaymentProviderAdapter adapter)
        {
            Adapter = adapter;
        }

        public CapturingPaymentProviderAdapter Adapter { get; }

        public IPaymentProviderAdapter GetRequired(string providerCode, string providerProduct)
        {
            Assert.Equal("PAYMONGO", providerCode);
            Assert.Equal("PAYMONGO_CHECKOUT_SESSION", providerProduct);
            return Adapter;
        }
    }

    private sealed class CapturingPaymentProviderAdapter : IPaymentProviderAdapter
    {
        private int _createCallCount;

        public string ProviderCode => "PAYMONGO";

        public string ProviderProduct => "PAYMONGO_CHECKOUT_SESSION";

        public int CreateCallCount => _createCallCount;

        public ProviderPaymentInitiationException? InitiationFailure { get; init; }

        public async Task<CreateProviderPaymentSessionResult> CreatePaymentSessionAsync(
            CreateProviderPaymentSessionCommand command,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _createCallCount);
            await Task.Delay(50, cancellationToken);
            if (InitiationFailure is not null)
            {
                throw InitiationFailure;
            }

            return new CreateProviderPaymentSessionResult(
                "cs_test_created_001",
                "pi_test_created_001",
                "PENDING",
                new ProviderHandoffDto(
                    ProviderHandoffType.Redirect,
                    "https://checkout.paymongo.test/created",
                    "GET",
                    null,
                    null,
                    null,
                    DateTimeOffset.UtcNow.AddMinutes(30)),
                DateTimeOffset.UtcNow.AddMinutes(30),
                "{\"data\":{\"id\":\"cs_test_created_001\"}}");
        }

        public Task<ProviderWebhookVerificationResult> VerifyWebhookAsync(
            ProviderWebhookRequest request,
            CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class InMemoryProviderSessionRepository : IProviderSessionRepository
    {
        private readonly object _gate = new();
        private readonly List<ProviderSessionRecord> _records = new();

        public int AddCallCount { get; private set; }

        public int CompleteCallCount { get; private set; }

        public int AcquiredReservationCount { get; private set; }

        public int ExistingReservationCount { get; private set; }

        public int FailedBeforeDispatchCallCount { get; private set; }

        public int RejectedAfterDispatchCallCount { get; private set; }

        public int DiagnosticOnlyCallCount { get; private set; }

        public bool AdvanceToPaidBeforeDiagnosticOnlyWrite { get; init; }

        public IReadOnlyList<ProviderSessionRecord> Records
        {
            get
            {
                lock (_gate)
                {
                    return _records.ToArray();
                }
            }
        }

        public void Seed(ProviderSessionRecord record)
        {
            lock (_gate)
            {
                _records.Add(record);
            }
        }

        public Task<ProviderSessionInitiationReservationResult> TryReserveInitiationAsync(
            ProviderSessionInitiationReservation reservation,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                var existing = _records.LastOrDefault(record => record.PaymentAttemptId == reservation.PaymentAttemptId);
                if (existing is not null)
                {
                    ExistingReservationCount++;
                    return Task.FromResult(new ProviderSessionInitiationReservationResult(
                        ProviderSessionInitiationReservationOutcome.Existing,
                        existing));
                }

                var reserved = ReservedProviderSession(reservation);
                _records.Add(reserved);
                AcquiredReservationCount++;
                return Task.FromResult(new ProviderSessionInitiationReservationResult(
                    ProviderSessionInitiationReservationOutcome.Acquired,
                    reserved));
            }
        }

        public Task CompleteInitiationAsync(
            Guid providerSessionRecordId,
            ProviderSessionRecord record,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                var index = _records.FindIndex(candidate => candidate.ProviderSessionRecordId == providerSessionRecordId);
                if (index < 0)
                {
                    throw new InvalidOperationException("Reservation not found.");
                }

                CompleteCallCount++;
                _records[index] = record with { ProviderSessionRecordId = providerSessionRecordId };
            }

            return Task.CompletedTask;
        }

        public Task MarkInitiationDispatchStartedAsync(
            Guid providerSessionRecordId,
            Guid paymentAttemptId,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                var index = _records.FindIndex(record =>
                    record.ProviderSessionRecordId == providerSessionRecordId &&
                    record.PaymentAttemptId == paymentAttemptId);
                if (index < 0)
                {
                    throw new InvalidOperationException("Reservation not found.");
                }

                _records[index] = _records[index] with { DispatchState = "DISPATCHING" };
            }

            return Task.CompletedTask;
        }

        public Task MarkInitiationFailedBeforeDispatchAsync(
            Guid providerSessionRecordId,
            Guid paymentAttemptId,
            string failureEvidenceCode,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                var index = _records.FindIndex(record =>
                    record.ProviderSessionRecordId == providerSessionRecordId &&
                    record.PaymentAttemptId == paymentAttemptId);
                if (index < 0)
                {
                    throw new InvalidOperationException("Reservation not found.");
                }

                FailedBeforeDispatchCallCount++;
                _records[index] = _records[index] with
                {
                    SessionStatus = "FAILED",
                    DispatchState = "NOT_DISPATCHED",
                    ResponsePayloadJson =
                        $"{{\"failure_classification\":\"CONCLUSIVE_PRE_DISPATCH_UNAVAILABLE\",\"failure_evidence_code\":\"{failureEvidenceCode}\"}}"
                };
            }

            return Task.CompletedTask;
        }

        public Task MarkInitiationRejectedAfterDispatchAsync(
            Guid providerSessionRecordId,
            Guid paymentAttemptId,
            ProviderPaymentInitiationDiagnosticEvidence evidence,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                var index = _records.FindIndex(record =>
                    record.ProviderSessionRecordId == providerSessionRecordId &&
                    record.PaymentAttemptId == paymentAttemptId);
                if (index < 0)
                {
                    throw new InvalidOperationException("Reservation not found.");
                }

                RejectedAfterDispatchCallCount++;
                _records[index] = _records[index] with
                {
                    SessionStatus = "FAILED",
                    DispatchState = "DISPATCH_CONFIRMED",
                    ResponsePayloadJson = DiagnosticJson(providerSessionRecordId, paymentAttemptId, evidence)
                };
            }

            return Task.CompletedTask;
        }

        public Task<bool> TryRecordInitiationFailureDiagnosticsAsync(
            Guid providerSessionRecordId,
            Guid paymentAttemptId,
            ProviderPaymentInitiationDiagnosticEvidence evidence,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                var index = _records.FindIndex(record =>
                    record.ProviderSessionRecordId == providerSessionRecordId &&
                    record.PaymentAttemptId == paymentAttemptId);
                if (index >= 0 && AdvanceToPaidBeforeDiagnosticOnlyWrite)
                {
                    AdvanceToPaid(index);
                }

                if (index < 0 ||
                    !string.Equals(_records[index].SessionStatus, "CREATED", StringComparison.Ordinal) ||
                    !string.Equals(_records[index].DispatchState, "DISPATCHING", StringComparison.Ordinal) ||
                    !string.Equals(_records[index].ResponsePayloadJson, "{}", StringComparison.Ordinal))
                {
                    return Task.FromResult(false);
                }

                DiagnosticOnlyCallCount++;
                _records[index] = _records[index] with
                {
                    ResponsePayloadJson = DiagnosticJson(providerSessionRecordId, paymentAttemptId, evidence)
                };
                return Task.FromResult(true);
            }
        }

        private void AdvanceToPaid(int index)
        {
            _records[index] = _records[index] with
            {
                SessionStatus = "PAID",
                DispatchState = "DISPATCH_CONFIRMED",
                ProviderReference = "pi_concurrent_verified",
                ResponsePayloadJson = "{\"outcome\":\"verified_provider_outcome\"}"
            };
        }

        private static string DiagnosticJson(
            Guid providerSessionRecordId,
            Guid paymentAttemptId,
            ProviderPaymentInitiationDiagnosticEvidence evidence) =>
            JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["failure_classification"] = evidence.Classification ==
                    ProviderPaymentInitiationFailureClassification.VerifiedCreateRejectedNoOrder
                        ? "VERIFIED_CREATE_REJECTED_NO_ORDER"
                        : "SECURITY_OR_CONFIGURATION",
                ["failure_evidence_code"] = evidence.FailureEvidenceCode,
                ["provider_http_status"] = evidence.HttpStatusCode,
                ["provider_diagnostic_code"] = evidence.InternalDiagnosticCode,
                ["provider_reason_code"] = evidence.ProviderReasonCode,
                ["provider_operation"] = evidence.ProviderOperation,
                ["provider_failure_stage"] = evidence.FailureStage,
                ["error_envelope_complete"] = evidence.HasCompleteErrorEnvelope,
                ["contradictory_order_evidence"] = evidence.HasContradictoryProviderOrderEvidence,
                ["provider_session_record_id"] = providerSessionRecordId,
                ["payment_attempt_id"] = paymentAttemptId,
                ["correlation_id"] = evidence.CorrelationId,
                ["provider_status"] = evidence.ProviderStatus,
                ["provider_message"] = evidence.ProviderMessage,
                ["provider_result_code"] = evidence.ProviderResultCode,
                ["provider_error_code"] = evidence.ProviderErrorCode,
                ["provider_error_message"] = evidence.ProviderErrorMessage,
                ["provider_signature_state"] = evidence.ProviderSignatureState,
                ["provider_text_verification"] = evidence.ProviderTextVerification,
                ["observed_at_utc"] = evidence.ObservedAtUtc
            });

        public Task AddAsync(ProviderSessionRecord record, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                AddCallCount++;
                _records.Add(record);
            }

            return Task.CompletedTask;
        }

        public Task<ProviderSessionRecord?> FindByProviderSessionIdAsync(
            string providerCode,
            string providerSessionId,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                return Task.FromResult(_records.FirstOrDefault(record =>
                    string.Equals(record.ProviderCode, providerCode, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(record.ProviderSessionId, providerSessionId, StringComparison.Ordinal)));
            }
        }

        public Task<ProviderSessionRecord?> FindLatestActiveByParkingSessionIdAsync(
            Guid parkingSessionId,
            CancellationToken cancellationToken)
        {
            return Task.FromResult<ProviderSessionRecord?>(null);
        }

        public Task<ProviderSessionRecord?> FindLatestByPaymentAttemptIdAsync(
            Guid paymentAttemptId,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                return Task.FromResult(_records.LastOrDefault(record => record.PaymentAttemptId == paymentAttemptId));
            }
        }

        public Task MarkWebhookOutcomeAsync(
            string providerCode,
            string providerSessionId,
            string? providerReference,
            string sessionStatus,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                var index = _records.FindIndex(record =>
                    string.Equals(record.ProviderCode, providerCode, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(record.ProviderSessionId, providerSessionId, StringComparison.Ordinal));
                if (index < 0)
                {
                    throw new InvalidOperationException("Provider session not found.");
                }

                _records[index] = _records[index] with
                {
                    ProviderReference = providerReference,
                    SessionStatus = sessionStatus
                };
            }

            return Task.CompletedTask;
        }
    }

    private sealed class StaticPayMongoResponseHandler : HttpMessageHandler
    {
        private readonly string _responseJson;

        public StaticPayMongoResponseHandler(string responseJson) => _responseJson = responseJson;

        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent(_responseJson)
            });
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    private sealed class SequencedAubHandler : HttpMessageHandler
    {
        private readonly Queue<string> _responses;

        public SequencedAubHandler(params string[] responses) => _responses = new Queue<string>(responses);

        public List<string> RequestBodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestBodies.Add(request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken));
            return CapturingHandler.Xml(_responses.Dequeue());
        }
    }

    private sealed class FailOnceOutcomeReporter : ICentralPmsPaymentOutcomeReporter
    {
        public int Attempts { get; private set; }

        public Task ReportVerifiedOutcomeAsync(
            VerifiedPaymentOutcomeReport report,
            CancellationToken cancellationToken)
        {
            Attempts++;
            return Attempts == 1
                ? Task.FromException(new HttpRequestException("synthetic Central PMS outage"))
                : Task.CompletedTask;
        }
    }
}
