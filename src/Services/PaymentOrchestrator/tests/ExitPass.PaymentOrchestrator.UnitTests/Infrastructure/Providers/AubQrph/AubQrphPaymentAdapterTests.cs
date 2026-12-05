using ExitPass.PaymentOrchestrator.Application.Abstractions.Providers;
using ExitPass.PaymentOrchestrator.Contracts.Payments;
using ExitPass.PaymentOrchestrator.Infrastructure.Providers.AubQrph;
using Microsoft.Extensions.Options;
using Xunit;

namespace ExitPass.PaymentOrchestrator.UnitTests.Infrastructure.Providers.AubQrph;

public sealed class AubQrphPaymentAdapterTests
{
    private static readonly Guid PaymentAttemptId = Guid.Parse("0f72002a-78c0-4d7e-b7c1-926c44665f3a");

    [Fact]
    public void ProviderProduct_WhenConfigurationContainsLegacyOverride_RemainsCanonicalAndValidationRejectsOverride()
    {
        using var fixture = new AubQrphTestFixture();
        var staleOptions = new AubQrphOptions
        {
            Enabled = fixture.Options.Enabled,
            GatewayUrl = fixture.Options.GatewayUrl,
            MerchantId = fixture.Options.MerchantId,
            MerchantProfile = fixture.Options.MerchantProfile,
            Environment = fixture.Options.Environment,
            SigningPrivateKeyPath = fixture.Options.SigningPrivateKeyPath,
            SigningPublicKeySpkiSha256 = fixture.Options.SigningPublicKeySpkiSha256,
            PlatformVerificationKeyPath = fixture.Options.PlatformVerificationKeyPath,
            PlatformVerificationKeySpkiSha256 = fixture.Options.PlatformVerificationKeySpkiSha256,
            NotificationUrl = fixture.Options.NotificationUrl,
            MerchantCreateIp = fixture.Options.MerchantCreateIp,
            ProviderProductCode = "AUB_QRPH_DEV",
            TimeoutSeconds = fixture.Options.TimeoutSeconds,
            QrExpiryMinutes = fixture.Options.QrExpiryMinutes
        };
        var adapter = new AubQrphPaymentAdapter(
            fixture.CreateClient(new CapturingHandler((_, _) => CapturingHandler.Xml(string.Empty))),
            Options.Create(staleOptions),
            fixture.Codec,
            fixture.SignatureService);

        Assert.Equal("AUB_QRPH", adapter.ProviderProduct);
        Assert.Contains("ProviderProductCode must be AUB_QRPH.", staleOptions.Validate());
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_WithQrPh_MapsExplicitQrHandoff()
    {
        using var fixture = new AubQrphTestFixture();
        var response = SignedCreateResponse(fixture);
        var adapter = CreateAdapter(fixture, (_, _) => CapturingHandler.Xml(response));

        var result = await adapter.CreatePaymentSessionAsync(CreateCommand(), CancellationToken.None);

        Assert.Equal("AUB_QRPH", adapter.ProviderProduct);
        Assert.Equal("1234567890123456", result.ProviderSessionId);
        Assert.Null(result.ProviderReference);
        Assert.Equal("PENDING_PROVIDER", result.SessionStatus);
        Assert.Equal(ProviderHandoffType.QrDisplay, result.Handoff.Type);
        Assert.Equal("000201010212qr-payload", result.Handoff.QrPayload);
        Assert.Equal("https://aub.test/qr/123", result.Handoff.QrImageUrl);
        Assert.Null(result.Handoff.RedirectUrl);
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_WithoutDurablyReservedMerchantOrder_RefusesBeforeDispatch()
    {
        using var fixture = new AubQrphTestFixture();
        var transport = new CapturingHandler((_, _) => CapturingHandler.Xml(SignedCreateResponse(fixture)));
        var adapter = new AubQrphPaymentAdapter(
            fixture.CreateClient(transport),
            Options.Create(fixture.Options),
            fixture.Codec,
            fixture.SignatureService);
        var command = CreateCommand() with { Metadata = new Dictionary<string, string>() };

        var exception = await Assert.ThrowsAsync<ProviderPaymentInitiationException>(() =>
            adapter.CreatePaymentSessionAsync(command, CancellationToken.None));

        Assert.Equal("AUB_QRPH_INITIATION_FAILED", exception.ErrorCode);
        Assert.Equal(ProviderPaymentInitiationFailureClassification.SecurityOrConfiguration, exception.Classification);
        Assert.Equal("AUB_QRPH_MERCHANT_ORDER_NOT_RESERVED", exception.ProviderDiagnosticCode);
        Assert.Equal("CREATE", exception.ProviderFailureStage);
        Assert.DoesNotContain("merchant_order_reference", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, transport.CallCount);
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_WithMismatchedPersistedMerchantProfile_RefusesBeforeDispatch()
    {
        using var fixture = new AubQrphTestFixture();
        var transport = new CapturingHandler((_, _) => CapturingHandler.Xml(SignedCreateResponse(fixture)));
        var adapter = new AubQrphPaymentAdapter(
            fixture.CreateClient(transport),
            Options.Create(fixture.Options),
            fixture.Codec,
            fixture.SignatureService);
        var metadata = new Dictionary<string, string>(CreateCommand().Metadata)
        {
            [AubQrphPaymentAdapter.MerchantProfileCodeMetadataKey] = "OTHER_PROFILE"
        };
        var command = CreateCommand() with { Metadata = metadata };

        var exception = await Assert.ThrowsAsync<ProviderPaymentInitiationException>(() =>
            adapter.CreatePaymentSessionAsync(command, CancellationToken.None));

        Assert.Equal("AUB_QRPH_INITIATION_FAILED", exception.ErrorCode);
        Assert.Equal(ProviderPaymentInitiationFailureClassification.SecurityOrConfiguration, exception.Classification);
        Assert.Equal(0, transport.CallCount);
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_WithMismatchedPersistedMerchantId_RefusesBeforeDispatch()
    {
        using var fixture = new AubQrphTestFixture();
        var transport = new CapturingHandler((_, _) => CapturingHandler.Xml(SignedCreateResponse(fixture)));
        var adapter = new AubQrphPaymentAdapter(
            fixture.CreateClient(transport),
            Options.Create(fixture.Options),
            fixture.Codec,
            fixture.SignatureService);
        var metadata = new Dictionary<string, string>(CreateCommand().Metadata)
        {
            [AubQrphPaymentAdapter.MerchantIdMetadataKey] = "OTHER-MERCHANT"
        };

        var exception = await Assert.ThrowsAsync<ProviderPaymentInitiationException>(() =>
            adapter.CreatePaymentSessionAsync(CreateCommand() with { Metadata = metadata }, CancellationToken.None));

        Assert.Equal(ProviderPaymentInitiationFailureClassification.SecurityOrConfiguration, exception.Classification);
        Assert.Equal(0, transport.CallCount);
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_WhenTransportResponseIsLost_TranslatesDispatchUncertainWithoutRawDetail()
    {
        using var fixture = new AubQrphTestFixture();
        const string sensitiveTransportDetail = "private-key-path-or-provider-payload";
        var adapter = CreateAdapter(
            fixture,
            (_, _) => throw new HttpRequestException(sensitiveTransportDetail));

        var exception = await Assert.ThrowsAsync<ProviderPaymentInitiationException>(() =>
            adapter.CreatePaymentSessionAsync(CreateCommand(), CancellationToken.None));

        Assert.Equal(ProviderPaymentInitiationFailureClassification.DispatchUncertain, exception.Classification);
        Assert.Equal("AUB_QRPH_INITIATION_FAILED", exception.ErrorCode);
        Assert.DoesNotContain(sensitiveTransportDetail, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_WhenFirstHopReturnsRedirect_RemainsDispatchUncertain()
    {
        using var fixture = new AubQrphTestFixture();
        var adapter = CreateAdapter(
            fixture,
            (_, _) =>
            {
                var response = CapturingHandler.Xml(string.Empty, System.Net.HttpStatusCode.Redirect);
                response.Headers.Location = new Uri("https://redirect-target.invalid/provider");
                return response;
            });

        var exception = await Assert.ThrowsAsync<ProviderPaymentInitiationException>(() =>
            adapter.CreatePaymentSessionAsync(CreateCommand(), CancellationToken.None));

        Assert.Equal(ProviderPaymentInitiationFailureClassification.DispatchUncertain, exception.Classification);
        Assert.Equal("AUB_QRPH_INITIATION_FAILED", exception.ErrorCode);
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_WhenSignedBusinessResponseIsRejected_PreservesSafeInternalDiagnostic()
    {
        using var fixture = new AubQrphTestFixture();
        var response = fixture.SignProviderFields(new Dictionary<string, string?>
        {
            ["status"] = "0",
            ["result_code"] = "ORDER_AUTHORIZATION_MISSING",
            ["message"] = "Communication accepted",
            ["err_code"] = "PARENT_NOT_AUTHORIZED",
            ["err_msg"] = "Parent merchant do not have order authorisation",
            ["mch_id"] = fixture.Options.MerchantId,
            ["out_trade_no"] = "EP_ORDER_0001"
        });
        var adapter = CreateAdapter(fixture, (_, _) => CapturingHandler.Xml(response));

        var exception = await Assert.ThrowsAsync<ProviderPaymentInitiationException>(() =>
            adapter.CreatePaymentSessionAsync(CreateCommand(), CancellationToken.None));

        Assert.Equal("AUB_QRPH_INITIATION_FAILED", exception.ErrorCode);
        Assert.Equal(ProviderPaymentInitiationFailureClassification.SecurityOrConfiguration, exception.Classification);
        Assert.Equal("AUB_QRPH_BUSINESS_REJECTED", exception.ProviderDiagnosticCode);
        Assert.Equal("CREATE_RESPONSE_VALIDATION", exception.ProviderFailureStage);
        Assert.Equal(200, exception.ProviderHttpStatusCode);
        Assert.Equal(AubQrphClient.CreateService, exception.ProviderOperation);
        Assert.Equal("0", exception.ProviderStatus);
        Assert.Equal("Communication accepted", exception.ProviderMessage);
        Assert.Equal("ORDER_AUTHORIZATION_MISSING", exception.ProviderResultCode);
        Assert.Equal("PARENT_NOT_AUTHORIZED", exception.ProviderErrorCode);
        Assert.Equal("Parent merchant do not have order authorisation", exception.ProviderErrorMessage);
        Assert.Equal("VERIFIED", exception.ProviderSignatureState);
        Assert.Equal("VERIFIED", exception.ProviderTextVerification);
        Assert.DoesNotContain("ORDER_AUTHORIZATION_MISSING", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(5001, "PHP", "AUB_QRPH_STATUS_AMOUNT_MISMATCH")]
    [InlineData(5000, "USD", "AUB_QRPH_STATUS_CURRENCY_MISMATCH")]
    public async Task QueryProviderSessionStatusAsync_WithMismatchedEvidence_FailsClosed(
        long providerAmount,
        string providerCurrency,
        string expectedCode)
    {
        using var fixture = new AubQrphTestFixture();
        var response = SignedQueryResponse(fixture, providerAmount, providerCurrency);
        var adapter = CreateAdapter(fixture, (_, _) => CapturingHandler.Xml(response));

        var result = await adapter.QueryProviderSessionStatusAsync(
            new ProviderStatusQueryCommand(
                "1234567890123456",
                null,
                5000,
                "PHP",
                Guid.NewGuid(),
                "EP_ORDER_0001"),
            CancellationToken.None);

        Assert.False(result.ReportableToCentralPms);
        Assert.False(result.IsSuccess);
        Assert.Equal(expectedCode, result.ErrorCode);
    }

    [Fact]
    public async Task QueryProviderSessionStatusAsync_WithVerifiedPaidEvidence_IsReportableButNotFinality()
    {
        using var fixture = new AubQrphTestFixture();
        var response = SignedQueryResponse(fixture, 5000, "PHP");
        var adapter = CreateAdapter(fixture, (_, _) => CapturingHandler.Xml(response));

        var result = await adapter.QueryProviderSessionStatusAsync(
            new ProviderStatusQueryCommand("1234567890123456", null, 5000, "PHP", Guid.NewGuid(), "EP_ORDER_0001"),
            CancellationToken.None);

        Assert.True(result.ReportableToCentralPms);
        Assert.True(result.IsSuccess);
        Assert.Equal(CanonicalPaymentOutcomeStatus.Succeeded, result.NormalizedStatus);
        Assert.Equal("AUB-TXN-1", result.ProviderReference);
    }

    [Fact]
    public async Task QueryProviderSessionStatusAsync_WhenNameResolutionFails_RemainsRetryable()
    {
        using var fixture = new AubQrphTestFixture();
        var adapter = CreateAdapter(
            fixture,
            (_, _) => throw new HttpRequestException(
                HttpRequestError.NameResolutionError,
                "synthetic inquiry name resolution failure"));

        var result = await adapter.QueryProviderSessionStatusAsync(
            new ProviderStatusQueryCommand(
                "1234567890123456",
                "AUB-TXN-1",
                5000,
                "PHP",
                Guid.NewGuid(),
                "EP_ORDER_0001"),
            CancellationToken.None);

        Assert.False(result.ReportableToCentralPms);
        Assert.True(result.Retryable);
        Assert.Equal("AUB_QRPH_INQUIRY_NAME_RESOLUTION_FAILED", result.ErrorCode);
    }

    [Fact]
    public async Task QueryProviderSessionStatusAsync_WhenSignedCommunicationIsRejected_CarriesVerifiedSafeDiagnostics()
    {
        using var fixture = new AubQrphTestFixture();
        var response = fixture.SignProviderFields(new Dictionary<string, string?>
        {
            ["status"] = "1",
            ["message"] = "Inquiry is not authorized",
            ["result_code"] = "ORDER_AUTHORIZATION_MISSING",
            ["err_code"] = "PARENT_NOT_AUTHORIZED",
            ["err_msg"] = "Parent merchant do not have order authorisation",
            ["mch_id"] = fixture.Options.MerchantId
        });
        var adapter = CreateAdapter(fixture, (_, _) => CapturingHandler.Xml(response));

        var result = await adapter.QueryProviderSessionStatusAsync(
            new ProviderStatusQueryCommand(
                "1234567890123456",
                null,
                5000,
                "PHP",
                Guid.NewGuid(),
                "EP_ORDER_0001"),
            CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.False(result.ReportableToCentralPms);
        Assert.Equal("AUB_QRPH_COMMUNICATION_FAILED", result.ErrorCode);
        Assert.Equal("VERIFIED", result.Diagnostics["provider_signature_state"]);
        Assert.Equal("VERIFIED", result.Diagnostics["provider_text_verification"]);
        Assert.Equal("Inquiry is not authorized", result.Diagnostics["provider_message"]);
        Assert.Equal("ORDER_AUTHORIZATION_MISSING", result.Diagnostics["provider_result_code"]);
    }

    [Fact]
    public async Task QueryProviderSessionStatusAsync_WithLostCreateReservation_UsesMerchantOrderQuery()
    {
        using var fixture = new AubQrphTestFixture();
        var fields = new Dictionary<string, string?>
        {
            ["status"] = "0",
            ["result_code"] = "0",
            ["mch_id"] = fixture.Options.MerchantId,
            ["trade_type"] = AubQrphClient.CreateService,
            ["trade_state"] = "SUCCESS",
            ["out_trade_no"] = "EP_ORDER_0001",
            ["transaction_id"] = "AUB-TXN-1",
            ["total_fee"] = "5000",
            ["fee_type"] = "PHP",
            ["time_end"] = "20261202204530"
        };
        var transport = new CapturingHandler((_, _) =>
            CapturingHandler.Xml(fixture.SignProviderFields(fields)));
        var adapter = new AubQrphPaymentAdapter(
            fixture.CreateClient(transport),
            Options.Create(fixture.Options),
            fixture.Codec,
            fixture.SignatureService);

        var result = await adapter.QueryProviderSessionStatusAsync(
            new ProviderStatusQueryCommand(string.Empty, null, 5000, "PHP", Guid.NewGuid(), "EP_ORDER_0001"),
            CancellationToken.None);

        Assert.True(result.ReportableToCentralPms);
        Assert.True(result.IsSuccess);
        Assert.Equal(string.Empty, result.ProviderSessionId);
        Assert.Equal("AUB-TXN-1", result.ProviderReference);
        Assert.Equal(AubQrphClient.MerchantOrderQueryService, fixture.Codec.Parse(transport.LastRequestBody!).Fields["service"]);
    }

    [Fact]
    public async Task VerifyWebhookAsync_WithInvalidSignatureOrMerchant_FailsClosed()
    {
        using var fixture = new AubQrphTestFixture();
        var adapter = CreateAdapter(fixture, (_, _) => CapturingHandler.Xml(string.Empty));
        var fields = NotificationFields(fixture);
        fields["mch_id"] = "OTHER-MERCHANT";

        var merchantMismatch = await adapter.VerifyWebhookAsync(
            new ProviderWebhookRequest(new Dictionary<string, string>(), fixture.SignProviderFields(fields)),
            CancellationToken.None);
        Assert.False(merchantMismatch.IsAuthentic);
        Assert.Equal("AUB_QRPH_NOTIFICATION_MERCHANT_MISMATCH", merchantMismatch.EventId);

        fields = NotificationFields(fixture);
        fields["sign"] = Convert.ToBase64String(new byte[256]);
        var invalidSignature = await adapter.VerifyWebhookAsync(
            new ProviderWebhookRequest(new Dictionary<string, string>(), fixture.Codec.Serialize(fields)),
            CancellationToken.None);
        Assert.False(invalidSignature.IsAuthentic);
        Assert.Equal("AUB_QRPH_NOTIFICATION_INVALID_SIGNATURE", invalidSignature.EventId);
    }

    [Fact]
    public async Task VerifyWebhookAsync_WithAuthenticatedPaidNotification_MapsVerifiedEvidence()
    {
        using var fixture = new AubQrphTestFixture();
        var adapter = CreateAdapter(fixture, (_, _) => CapturingHandler.Xml(string.Empty));

        var result = await adapter.VerifyWebhookAsync(
            new ProviderWebhookRequest(
                new Dictionary<string, string>(),
                fixture.SignProviderFields(NotificationFields(fixture))),
            CancellationToken.None);

        Assert.True(result.IsAuthentic);
        Assert.True(result.IsSuccess);
        Assert.Equal(PaymentAttemptId, result.PaymentAttemptId);
        Assert.Equal("1234567890123456", result.ProviderSessionId);
        Assert.Equal("AUB-TXN-1", result.ProviderReference);
        Assert.Equal(5000, result.AmountMinor);
        Assert.Equal("EP_ORDER_0001", result.RawAttributes["provider_order_reference"]);
        Assert.Equal("0", result.RawAttributes["status"]);
        Assert.Equal("SUCCESS", result.RawAttributes["provider_status"]);
        Assert.Equal(DateTimeOffset.Parse("2026-12-02T12:45:30Z"), result.OccurredAtUtc);
        Assert.DoesNotContain("sign", result.RawAttributes.Keys);
    }

    [Theory]
    [InlineData(null, "AUB_QRPH_NOTIFICATION_MISSING_FIELD")]
    [InlineData("not-a-time", "AUB_QRPH_NOTIFICATION_INVALID_TIME_END")]
    public async Task VerifyWebhookAsync_WithMissingOrInvalidSignedTimeEnd_RejectsEvidence(
        string? timeEnd,
        string expectedCode)
    {
        using var fixture = new AubQrphTestFixture();
        var adapter = CreateAdapter(fixture, (_, _) => CapturingHandler.Xml(string.Empty));
        var fields = NotificationFields(fixture);
        if (timeEnd is null) fields.Remove("time_end"); else fields["time_end"] = timeEnd;

        var result = await adapter.VerifyWebhookAsync(
            new ProviderWebhookRequest(new Dictionary<string, string>(), fixture.SignProviderFields(fields)),
            CancellationToken.None);

        Assert.False(result.IsAuthentic);
        Assert.Equal(expectedCode, result.EventId);
    }

    [Fact]
    public async Task VerifyWebhookAsync_WithWrongSignedSignType_RejectsProtocolIdentity()
    {
        using var fixture = new AubQrphTestFixture();
        var adapter = CreateAdapter(fixture, (_, _) => CapturingHandler.Xml(string.Empty));
        var fields = NotificationFields(fixture);
        fields["sign_type"] = "MD5";

        var result = await adapter.VerifyWebhookAsync(
            new ProviderWebhookRequest(new Dictionary<string, string>(), fixture.SignProviderFields(fields)),
            CancellationToken.None);

        Assert.False(result.IsAuthentic);
        Assert.Equal("AUB_QRPH_NOTIFICATION_PROTOCOL_IDENTITY_MISMATCH", result.EventId);
    }

    [Fact]
    public async Task VerifyWebhookAsync_WhenOptionalSignTypeAndAttachAreAbsent_PreservesSignedOrderForDurableBinding()
    {
        using var fixture = new AubQrphTestFixture();
        var adapter = CreateAdapter(fixture, (_, _) => CapturingHandler.Xml(string.Empty));
        var fields = NotificationFields(fixture);
        fields.Remove("attach");
        fields["version"] = "2.0";
        fields["charset"] = "UTF-8";
        fields["nonce_str"] = "ProviderNonce001";

        var result = await adapter.VerifyWebhookAsync(
            new ProviderWebhookRequest(
                new Dictionary<string, string>(),
                fixture.SignProviderFields(fields, includeProtocolIdentity: false)),
            CancellationToken.None);

        Assert.True(result.IsAuthentic);
        Assert.Equal(Guid.Empty, result.PaymentAttemptId);
        Assert.Equal("EP_ORDER_0001", result.RawAttributes["provider_order_reference"]);
        Assert.False(result.RawAttributes.ContainsKey("attach"));
    }

    [Fact]
    public async Task VerifyWebhookAsync_WithAuthenticatedNonzeroPaymentResult_RemainsReconciliationOwned()
    {
        using var fixture = new AubQrphTestFixture();
        var adapter = CreateAdapter(fixture, (_, _) => CapturingHandler.Xml(string.Empty));
        var fields = NotificationFields(fixture);
        fields["pay_result"] = "1";

        var result = await adapter.VerifyWebhookAsync(
            new ProviderWebhookRequest(new Dictionary<string, string>(), fixture.SignProviderFields(fields)),
            CancellationToken.None);

        Assert.True(result.IsAuthentic);
        Assert.False(result.IsTerminal);
        Assert.False(result.IsSuccess);
        Assert.Equal(CanonicalPaymentOutcomeStatus.PendingProvider, result.CanonicalStatus);
        Assert.Equal(
            "PAYMENT_FAILED_ORDER_COLLECTIBILITY_UNRESOLVED",
            result.RawAttributes["failure_classification"]);
    }

    [Fact]
    public async Task VerifyWebhookAsync_SignedFailureFollowedBySignedSuccess_PreservesLateSuccessEvidence()
    {
        using var fixture = new AubQrphTestFixture();
        var adapter = CreateAdapter(fixture, (_, _) => CapturingHandler.Xml(string.Empty));
        var failedFields = NotificationFields(fixture);
        failedFields["pay_result"] = "1";
        var succeededFields = NotificationFields(fixture);
        succeededFields["pay_result"] = "0";
        succeededFields["time_end"] = "20261202204630";

        var failed = await adapter.VerifyWebhookAsync(
            new ProviderWebhookRequest(new Dictionary<string, string>(), fixture.SignProviderFields(failedFields)),
            CancellationToken.None);
        var succeeded = await adapter.VerifyWebhookAsync(
            new ProviderWebhookRequest(new Dictionary<string, string>(), fixture.SignProviderFields(succeededFields)),
            CancellationToken.None);

        Assert.True(failed.IsAuthentic);
        Assert.False(failed.IsTerminal);
        Assert.True(succeeded.IsAuthentic);
        Assert.True(succeeded.IsTerminal);
        Assert.True(succeeded.IsSuccess);
        Assert.NotEqual(failed.EventId, succeeded.EventId);
    }

    [Theory]
    [InlineData("out_trade_no", "bad order", "AUB_QRPH_NOTIFICATION_INVALID_ORDER")]
    [InlineData("total_fee", "0", "AUB_QRPH_NOTIFICATION_INVALID_AMOUNT")]
    [InlineData("fee_type", "USD", "AUB_QRPH_NOTIFICATION_INVALID_CURRENCY")]
    public async Task VerifyWebhookAsync_WithInvalidOrderAmountOrCurrency_RejectsSignedEvidence(
        string field,
        string value,
        string expectedCode)
    {
        using var fixture = new AubQrphTestFixture();
        var adapter = CreateAdapter(fixture, (_, _) => CapturingHandler.Xml(string.Empty));
        var fields = NotificationFields(fixture);
        fields[field] = value;

        var result = await adapter.VerifyWebhookAsync(
            new ProviderWebhookRequest(new Dictionary<string, string>(), fixture.SignProviderFields(fields)),
            CancellationToken.None);

        Assert.False(result.IsAuthentic);
        Assert.Equal(expectedCode, result.EventId);
    }

    private static AubQrphPaymentAdapter CreateAdapter(
        AubQrphTestFixture fixture,
        Func<HttpRequestMessage, string, HttpResponseMessage> response) => new(
            fixture.CreateClient(new CapturingHandler(response)),
            Options.Create(fixture.Options),
            fixture.Codec,
            fixture.SignatureService);

    private static CreateProviderPaymentSessionCommand CreateCommand() => new(
        PaymentAttemptId,
        "QRPH",
        5000,
        "PHP",
        "ExitPass parking payment",
        "idempotency-001",
        "https://webpay.test/success",
        "https://webpay.test/failure",
        "https://webpay.test/cancel",
        "https://webpay.test/v1/provider/aub/qrph/notifications",
        new Dictionary<string, string>
        {
            [AubQrphPaymentAdapter.MerchantOrderReferenceMetadataKey] = "EP_ORDER_0001",
            [AubQrphPaymentAdapter.MerchantProfileCodeMetadataKey] = "AUB_DEV",
            [AubQrphPaymentAdapter.MerchantIdMetadataKey] = "102560004800",
            [AubQrphPaymentAdapter.ProviderEnvironmentMetadataKey] = "TEST"
        });

    private static string SignedCreateResponse(AubQrphTestFixture fixture)
    {
        var fields = new Dictionary<string, string?>
        {
            ["status"] = "0",
            ["result_code"] = "0",
            ["mch_id"] = fixture.Options.MerchantId,
            ["out_trade_no"] = "EP_ORDER_0001",
            ["invoiceId"] = "1234567890123456",
            ["code_url"] = "000201010212qr-payload",
            ["code_img_url"] = "https://aub.test/qr/123",
            ["expiration_date"] = "20261202210000"
        };
        return fixture.SignProviderFields(fields);
    }

    private static string SignedQueryResponse(AubQrphTestFixture fixture, long amount, string currency)
    {
        var fields = new Dictionary<string, string?>
        {
            ["status"] = "0",
            ["result_code"] = "0",
            ["mch_id"] = fixture.Options.MerchantId,
            ["trade_type"] = AubQrphClient.CreateService,
            ["invoice_id"] = "1234567890123456",
            ["out_trade_no"] = "EP_ORDER_0001",
            ["transaction_id"] = "AUB-TXN-1",
            ["total_fee"] = amount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["fee_type"] = currency,
            ["time_end"] = "20261202204530"
        };
        return fixture.SignProviderFields(fields);
    }

    internal static Dictionary<string, string?> NotificationFields(AubQrphTestFixture fixture) => new()
    {
        ["status"] = "0",
        ["result_code"] = "0",
        ["mch_id"] = fixture.Options.MerchantId,
        ["trade_type"] = AubQrphClient.CreateService,
        ["invoice_id"] = "1234567890123456",
        ["transaction_id"] = "AUB-TXN-1",
        ["out_trade_no"] = "EP_ORDER_0001",
        ["attach"] = PaymentAttemptId.ToString("D"),
        ["pay_result"] = "0",
        ["total_fee"] = "5000",
        ["fee_type"] = "PHP",
        ["time_end"] = "20261202204530"
    };
}
