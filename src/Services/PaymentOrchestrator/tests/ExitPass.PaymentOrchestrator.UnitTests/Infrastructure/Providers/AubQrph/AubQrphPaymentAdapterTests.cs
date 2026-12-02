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
    public async Task CreatePaymentSessionAsync_WithQrPh_MapsExplicitQrHandoff()
    {
        using var fixture = new AubQrphTestFixture();
        var response = SignedCreateResponse(fixture);
        var adapter = CreateAdapter(fixture, (_, _) => CapturingHandler.Xml(response));

        var result = await adapter.CreatePaymentSessionAsync(CreateCommand(), CancellationToken.None);

        Assert.Equal("AUB_QRPH_DEV", adapter.ProviderProduct);
        Assert.Equal("1234567890123456", result.ProviderSessionId);
        Assert.Equal("EP_ORDER_0001", result.ProviderReference);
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

        var exception = await Assert.ThrowsAsync<AubQrphProtocolException>(() =>
            adapter.CreatePaymentSessionAsync(command, CancellationToken.None));

        Assert.Equal("AUB_QRPH_MERCHANT_ORDER_NOT_RESERVED", exception.Code);
        Assert.Equal(AubQrphFailureClassification.SecurityOrConfiguration, exception.Classification);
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

        var exception = await Assert.ThrowsAsync<AubQrphProtocolException>(() =>
            adapter.CreatePaymentSessionAsync(command, CancellationToken.None));

        Assert.Equal("AUB_QRPH_PERSISTED_BINDING_MISMATCH", exception.Code);
        Assert.Equal(0, transport.CallCount);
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
                "EP_ORDER_0001",
                5000,
                "PHP",
                Guid.NewGuid()),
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
            new ProviderStatusQueryCommand("1234567890123456", "EP_ORDER_0001", 5000, "PHP", Guid.NewGuid()),
            CancellationToken.None);

        Assert.True(result.ReportableToCentralPms);
        Assert.True(result.IsSuccess);
        Assert.Equal(CanonicalPaymentOutcomeStatus.Succeeded, result.NormalizedStatus);
        Assert.Equal("AUB-TXN-1", result.ProviderReference);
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
        Assert.DoesNotContain("sign", result.RawAttributes.Keys);
    }

    [Fact]
    public async Task VerifyWebhookAsync_WithAuthenticatedNonzeroPaymentResult_MapsVerifiedTerminalNoncollectibleEvidence()
    {
        using var fixture = new AubQrphTestFixture();
        var adapter = CreateAdapter(fixture, (_, _) => CapturingHandler.Xml(string.Empty));
        var fields = NotificationFields(fixture);
        fields["pay_result"] = "1";

        var result = await adapter.VerifyWebhookAsync(
            new ProviderWebhookRequest(new Dictionary<string, string>(), fixture.SignProviderFields(fields)),
            CancellationToken.None);

        Assert.True(result.IsAuthentic);
        Assert.True(result.IsTerminal);
        Assert.False(result.IsSuccess);
        Assert.Equal(CanonicalPaymentOutcomeStatus.Failed, result.CanonicalStatus);
        Assert.Equal(
            AubQrphFailureClassification.VerifiedTerminalNonCollectible.ToString(),
            result.RawAttributes["failure_classification"]);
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
