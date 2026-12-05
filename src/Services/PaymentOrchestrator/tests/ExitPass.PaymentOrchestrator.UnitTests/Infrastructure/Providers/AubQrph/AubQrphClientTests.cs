using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using ExitPass.PaymentOrchestrator.Infrastructure.Providers.AubQrph;
using Xunit;

namespace ExitPass.PaymentOrchestrator.UnitTests.Infrastructure.Providers.AubQrph;

public sealed class AubQrphClientTests
{
    [Fact]
    public async Task CreateAsync_WithAuthenticatedResponse_MapsQrPayloadAndSignsCanonicalRequest()
    {
        using var fixture = new AubQrphTestFixture();
        var responseFields = new Dictionary<string, string?>
        {
            ["status"] = "0",
            ["result_code"] = "0",
            ["sign_type"] = AubQrphClient.SignType,
            ["nonce_str"] = "ProviderNonce001",
            ["version"] = "2.0",
            ["charset"] = "UTF-8",
            ["mch_id"] = fixture.Options.MerchantId,
            ["out_trade_no"] = "EP_ORDER_0001",
            ["invoiceId"] = "1234567890123456",
            ["code_url"] = "000201010212qr-payload",
            ["code_img_url"] = "https://aub.test/qr/123",
            ["expiration_date"] = "20261202210000",
            ["future_signed_field"] = "KeepMe"
        };
        var handler = new CapturingHandler((_, _) => CapturingHandler.Xml(fixture.SignProviderFields(responseFields)));
        var client = fixture.CreateClient(handler);

        var result = await client.CreateAsync(
            new AubQrphCreateRequest(
                "EP_ORDER_0001",
                "ExitPass parking payment",
                5000,
                "0f72002a-78c0-4d7e-b7c1-926c44665f3a",
                new DateTimeOffset(2026, 12, 2, 13, 0, 0, TimeSpan.Zero),
                "NonceCase001"),
            CancellationToken.None);

        Assert.Equal("1234567890123456", result.InvoiceId);
        Assert.Equal("000201010212qr-payload", result.QrPayload);
        Assert.Equal("https://aub.test/qr/123", result.QrImageUrl);
        Assert.Equal("KeepMe", result.Fields["future_signed_field"]);
        Assert.Equal(fixture.Options.GatewayUrl, handler.LastRequestUri?.ToString());

        var requestFields = fixture.Codec.Parse(handler.LastRequestBody!).Fields;
        Assert.Equal(AubQrphClient.CreateService, requestFields["service"]);
        Assert.Equal(AubQrphClient.SignType, requestFields["sign_type"]);
        Assert.Equal(fixture.Options.NotificationUrl, requestFields["notify_url"]);
        Assert.Equal("20261202210000", requestFields["expiration_date"]);
        Assert.True(VerifyMerchantSignature(fixture, requestFields));
    }

    [Fact]
    public async Task CreateAsync_WhenDocumentedResponseOmitsMerchantOrder_UsesPersistedRequestOrder()
    {
        using var fixture = new AubQrphTestFixture();
        var responseFields = new Dictionary<string, string?>
        {
            ["status"] = "0",
            ["result_code"] = "0",
            ["mch_id"] = fixture.Options.MerchantId,
            ["invoiceId"] = "1234567890123456",
            ["code_url"] = "000201010212qr-payload",
            ["code_img_url"] = "https://aub.test/qr/123",
            ["expiration_date"] = "20261202210000"
        };
        var handler = new CapturingHandler((_, _) => CapturingHandler.Xml(fixture.SignProviderFields(responseFields)));

        var result = await fixture.CreateClient(handler).CreateAsync(
            new AubQrphCreateRequest(
                "EP_ORDER_0001",
                "ExitPass parking payment",
                5000,
                Guid.NewGuid().ToString("D"),
                new DateTimeOffset(2026, 12, 2, 13, 0, 0, TimeSpan.Zero)),
            CancellationToken.None);

        Assert.Equal("EP_ORDER_0001", result.OutTradeNo);
    }

    [Theory]
    [InlineData(null, "20261202210000", "AUB_QRPH_MISSING_FIELD")]
    [InlineData("https://aub.test/qr/123", "not-a-timestamp", "AUB_QRPH_INVALID_EXPIRATION")]
    public async Task CreateAsync_WhenRequiredQrEvidenceIsMissingOrInvalid_ClassifiesDispatchAsUncertain(
        string? qrImageUrl,
        string expiration,
        string expectedCode)
    {
        using var fixture = new AubQrphTestFixture();
        var responseFields = new Dictionary<string, string?>
        {
            ["status"] = "0",
            ["result_code"] = "0",
            ["mch_id"] = fixture.Options.MerchantId,
            ["invoiceId"] = "1234567890123456",
            ["code_url"] = "000201010212qr-payload",
            ["code_img_url"] = qrImageUrl,
            ["expiration_date"] = expiration
        };
        var handler = new CapturingHandler((_, _) => CapturingHandler.Xml(fixture.SignProviderFields(responseFields)));

        var exception = await Assert.ThrowsAsync<AubQrphProtocolException>(() => fixture.CreateClient(handler).CreateAsync(
            new AubQrphCreateRequest(
                "EP_ORDER_0001",
                "ExitPass parking payment",
                5000,
                Guid.NewGuid().ToString("D"),
                DateTimeOffset.UtcNow.AddMinutes(15)),
            CancellationToken.None));

        Assert.Equal(expectedCode, exception.Code);
        Assert.Equal(AubQrphFailureClassification.DispatchUncertain, exception.Classification);
    }

    [Fact]
    public async Task CreateAsync_WithInvalidCountersignature_RejectsResponse()
    {
        using var fixture = new AubQrphTestFixture();
        var fields = new Dictionary<string, string?>
        {
            ["status"] = "0",
            ["result_code"] = "0",
            ["mch_id"] = fixture.Options.MerchantId,
            ["invoiceId"] = "1234567890123456",
            ["code_url"] = "payload",
            ["message"] = "Provider claimed success",
            ["err_msg"] = "This text is not authoritative",
            ["sign"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(256))
        };
        var handler = new CapturingHandler((_, _) => CapturingHandler.Xml(fixture.Codec.Serialize(fields)));

        var exception = await Assert.ThrowsAsync<AubQrphProtocolException>(() => fixture.CreateClient(handler).CreateAsync(
            new AubQrphCreateRequest("EP_ORDER_0001", "Parking", 5000, Guid.NewGuid().ToString(), DateTimeOffset.UtcNow.AddMinutes(15)),
            CancellationToken.None));

        Assert.Equal("AUB_QRPH_INVALID_SIGNATURE", exception.Code);
        Assert.Equal(AubQrphFailureClassification.SecurityOrConfiguration, exception.Classification);
        var diagnostic = Assert.IsType<AubQrphResponseDiagnostic>(exception.Diagnostic);
        Assert.Equal(AubQrphSignatureState.Invalid, diagnostic.SignatureState);
        Assert.Equal("UNVERIFIED", diagnostic.ProviderTextVerification);
        Assert.Equal("0", diagnostic.Status);
        Assert.Equal("0", diagnostic.ResultCode);
        Assert.Equal("Provider claimed success", diagnostic.Message);
        Assert.Equal("This text is not authoritative", diagnostic.ErrorMessage);
    }

    [Fact]
    public async Task CreateAsync_WhenTransportFailsAfterDispatchStarts_ClassifiesResultAsUncertain()
    {
        using var fixture = new AubQrphTestFixture();
        var handler = new ThrowingHandler(new HttpRequestException("synthetic transport failure"));

        var exception = await Assert.ThrowsAsync<AubQrphProtocolException>(() => fixture.CreateClient(handler).CreateAsync(
            new AubQrphCreateRequest("EP_ORDER_0001", "Parking", 5000, Guid.NewGuid().ToString(), DateTimeOffset.UtcNow.AddMinutes(15)),
            CancellationToken.None));

        Assert.Equal("AUB_QRPH_DISPATCH_TRANSPORT_FAILURE", exception.Code);
        Assert.Equal(AubQrphFailureClassification.DispatchUncertain, exception.Classification);
    }

    [Fact]
    public async Task CreateAsync_WhenNameResolutionFails_ClassifiesConclusiveNonDispatch()
    {
        using var fixture = new AubQrphTestFixture();
        var handler = new ThrowingHandler(new HttpRequestException(
            HttpRequestError.NameResolutionError,
            "synthetic name resolution failure"));

        var exception = await Assert.ThrowsAsync<AubQrphProtocolException>(() => fixture.CreateClient(handler).CreateAsync(
            new AubQrphCreateRequest("EP_ORDER_0001", "Parking", 5000, Guid.NewGuid().ToString(), DateTimeOffset.UtcNow.AddMinutes(15)),
            CancellationToken.None));

        Assert.Equal("AUB_QRPH_NAME_RESOLUTION_FAILED", exception.Code);
        Assert.Equal(AubQrphFailureClassification.ConclusivePreDispatchUnavailable, exception.Classification);
    }

    [Fact]
    public async Task QueryAsync_WhenNameResolutionFails_RemainsRetryableReconciliationEvidence()
    {
        using var fixture = new AubQrphTestFixture();
        var handler = new ThrowingHandler(new HttpRequestException(
            HttpRequestError.NameResolutionError,
            "synthetic inquiry name resolution failure"));

        var exception = await Assert.ThrowsAsync<AubQrphProtocolException>(() => fixture.CreateClient(handler).QueryAsync(
            new AubQrphQueryRequest("1234567890123456", "EP_ORDER_0001", "AUB-TXN-1"),
            CancellationToken.None));

        Assert.Equal("AUB_QRPH_INQUIRY_NAME_RESOLUTION_FAILED", exception.Code);
        Assert.Equal(AubQrphFailureClassification.DispatchUncertain, exception.Classification);
    }

    [Fact]
    public async Task CreateAsync_WhenGatewayRejectsAuthentication_DoesNotClassifyAsProviderOutage()
    {
        using var fixture = new AubQrphTestFixture();
        var handler = new CapturingHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var exception = await Assert.ThrowsAsync<AubQrphProtocolException>(() => fixture.CreateClient(handler).CreateAsync(
            new AubQrphCreateRequest("EP_ORDER_0001", "Parking", 5000, Guid.NewGuid().ToString(), DateTimeOffset.UtcNow.AddMinutes(15)),
            CancellationToken.None));

        Assert.Equal("AUB_QRPH_HTTP_CONFIGURATION_REJECTED", exception.Code);
        Assert.Equal(AubQrphFailureClassification.SecurityOrConfiguration, exception.Classification);
    }

    [Fact]
    public async Task CreateAsync_WhenHttpErrorContainsUnsignedBody_RetainsBoundedUnverifiedDiagnostics()
    {
        using var fixture = new AubQrphTestFixture();
        var body = fixture.Codec.Serialize(new Dictionary<string, string?>
        {
            ["status"] = "1",
            ["message"] = "Parent merchant do not have order authorisation",
            ["result_code"] = "ORDER_AUTHORIZATION_MISSING",
            ["err_code"] = "PARENT_NOT_AUTHORIZED",
            ["err_msg"] = "Contact ops@example.test for merchant 102560004800"
        });
        var handler = new CapturingHandler((_, _) =>
            CapturingHandler.Xml(body, HttpStatusCode.Unauthorized));

        var exception = await Assert.ThrowsAsync<AubQrphProtocolException>(() =>
            fixture.CreateClient(handler).CreateAsync(
                new AubQrphCreateRequest(
                    "EP_ORDER_0001",
                    "Parking",
                    5000,
                    Guid.NewGuid().ToString("D"),
                    DateTimeOffset.UtcNow.AddMinutes(15)),
                CancellationToken.None));

        Assert.Equal("AUB_QRPH_HTTP_CONFIGURATION_REJECTED", exception.Code);
        var diagnostic = Assert.IsType<AubQrphResponseDiagnostic>(exception.Diagnostic);
        Assert.Equal(401, diagnostic.HttpStatusCode);
        Assert.Equal(AubQrphClient.CreateService, diagnostic.Operation);
        Assert.Equal(AubQrphSignatureState.Missing, diagnostic.SignatureState);
        Assert.Equal("UNVERIFIED", diagnostic.ProviderTextVerification);
        Assert.Equal("1", diagnostic.Status);
        Assert.Equal("ORDER_AUTHORIZATION_MISSING", diagnostic.ResultCode);
        Assert.Equal("PARENT_NOT_AUTHORIZED", diagnostic.ErrorCode);
        Assert.Equal("Parent merchant do not have order authorisation", diagnostic.Message);
        Assert.Equal("Contact REDACTED for merchant REDACTED", diagnostic.ErrorMessage);
    }

    [Fact]
    public async Task CreateAsync_WhenHttpErrorBodyReadThrows_RetainsAuthoritativeHttpFailureWithoutProviderFields()
    {
        using var fixture = new AubQrphTestFixture();
        var handler = new CapturingHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new ThrowingReadHttpContent()
        });

        var exception = await Assert.ThrowsAsync<AubQrphProtocolException>(() =>
            fixture.CreateClient(handler).CreateAsync(
                new AubQrphCreateRequest(
                    "EP_ORDER_0001",
                    "Parking",
                    5000,
                    Guid.NewGuid().ToString("D"),
                    DateTimeOffset.UtcNow.AddMinutes(15)),
                CancellationToken.None));

        Assert.Equal("AUB_QRPH_HTTP_CONFIGURATION_REJECTED", exception.Code);
        Assert.Equal(AubQrphFailureClassification.SecurityOrConfiguration, exception.Classification);
        var diagnostic = Assert.IsType<AubQrphResponseDiagnostic>(exception.Diagnostic);
        Assert.Equal(401, diagnostic.HttpStatusCode);
        Assert.Equal(AubQrphClient.CreateService, diagnostic.Operation);
        Assert.Equal("CREATE_HTTP_RESPONSE", diagnostic.FailureStage);
        Assert.Equal("AUB_QRPH_HTTP_CONFIGURATION_REJECTED", diagnostic.InternalDiagnosticCode);
        Assert.Equal(AubQrphSignatureState.NotEvaluated, diagnostic.SignatureState);
        Assert.Equal("UNVERIFIED", diagnostic.ProviderTextVerification);
        Assert.Null(diagnostic.Status);
        Assert.Null(diagnostic.Message);
        Assert.Null(diagnostic.ResultCode);
        Assert.Null(diagnostic.ErrorCode);
        Assert.Null(diagnostic.ErrorMessage);
    }

    [Fact]
    public async Task CreateAsync_WhenHttp200ErrorIsUnsigned_RetainsTextAsUnverifiedAndRejectsSignature()
    {
        using var fixture = new AubQrphTestFixture();
        var body = fixture.Codec.Serialize(new Dictionary<string, string?>
        {
            ["status"] = "1",
            ["message"] = "Request rejected",
            ["result_code"] = "ORDER_AUTHORIZATION_MISSING",
            ["err_code"] = "PARENT_NOT_AUTHORIZED",
            ["err_msg"] = "Order permission is disabled"
        });
        var handler = new CapturingHandler((_, _) => CapturingHandler.Xml(body));

        var exception = await Assert.ThrowsAsync<AubQrphProtocolException>(() =>
            fixture.CreateClient(handler).CreateAsync(
                new AubQrphCreateRequest(
                    "EP_ORDER_0001",
                    "Parking",
                    5000,
                    Guid.NewGuid().ToString("D"),
                    DateTimeOffset.UtcNow.AddMinutes(15)),
                CancellationToken.None));

        Assert.Equal("AUB_QRPH_INVALID_SIGNATURE", exception.Code);
        var diagnostic = Assert.IsType<AubQrphResponseDiagnostic>(exception.Diagnostic);
        Assert.Equal(AubQrphSignatureState.Missing, diagnostic.SignatureState);
        Assert.Equal("UNVERIFIED", diagnostic.ProviderTextVerification);
        Assert.Equal("Request rejected", diagnostic.Message);
        Assert.Equal("ORDER_AUTHORIZATION_MISSING", diagnostic.ResultCode);
    }

    [Fact]
    public async Task CreateAsync_WhenProviderTextContainsWhitespaceObfuscatedAuthentication_RedactsDiagnosticText()
    {
        using var fixture = new AubQrphTestFixture();
        const string bearerCredential = "provider-bearer-credential";
        const string basicCredential = "provider-basic-credential";
        var body = fixture.Codec.Serialize(new Dictionary<string, string?>
        {
            ["status"] = "1",
            ["message"] = $"Authorization\t :\r\nBearer\t{bearerCredential}",
            ["result_code"] = "ORDER_AUTHORIZATION_MISSING",
            ["err_code"] = "PARENT_NOT_AUTHORIZED",
            ["err_msg"] = $"Basic\r\n{basicCredential}"
        });
        var handler = new CapturingHandler((_, _) => CapturingHandler.Xml(body));

        var exception = await Assert.ThrowsAsync<AubQrphProtocolException>(() =>
            fixture.CreateClient(handler).CreateAsync(
                new AubQrphCreateRequest(
                    "EP_ORDER_0001",
                    "Parking",
                    5000,
                    Guid.NewGuid().ToString("D"),
                    DateTimeOffset.UtcNow.AddMinutes(15)),
                CancellationToken.None));

        var diagnostic = Assert.IsType<AubQrphResponseDiagnostic>(exception.Diagnostic);
        Assert.Equal(AubQrphSignatureState.Missing, diagnostic.SignatureState);
        Assert.Equal("UNVERIFIED", diagnostic.ProviderTextVerification);
        Assert.Equal("REDACTED", diagnostic.Message);
        Assert.Equal("REDACTED", diagnostic.ErrorMessage);
        Assert.DoesNotContain(bearerCredential, diagnostic.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(basicCredential, diagnostic.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateAsync_WhenPlatformKeyFingerprintRejectsParsedResponse_RetainsUnverifiedSafeFields()
    {
        using var fixture = new AubQrphTestFixture();
        var body = fixture.SignProviderFields(new Dictionary<string, string?>
        {
            ["status"] = "1",
            ["message"] = "Merchant order is not authorized",
            ["result_code"] = "ORDER_AUTHORIZATION_MISSING",
            ["err_code"] = "PARENT_NOT_AUTHORIZED",
            ["err_msg"] = "Order permission is disabled"
        });
        using var replacementPlatformKey = RSA.Create(2048);
        File.WriteAllText(
            fixture.PlatformKeyPath,
            Convert.ToBase64String(replacementPlatformKey.ExportSubjectPublicKeyInfo()));
        var handler = new CapturingHandler((_, _) => CapturingHandler.Xml(body));
        var earliestObservation = DateTimeOffset.UtcNow;

        var exception = await Assert.ThrowsAsync<AubQrphProtocolException>(() =>
            fixture.CreateClient(handler).CreateAsync(
                new AubQrphCreateRequest(
                    "EP_ORDER_0001",
                    "Parking",
                    5000,
                    Guid.NewGuid().ToString("D"),
                    DateTimeOffset.UtcNow.AddMinutes(15)),
                CancellationToken.None));
        var latestObservation = DateTimeOffset.UtcNow;

        Assert.Equal("AUB_QRPH_PLATFORM_KEY_FINGERPRINT_MISMATCH", exception.Code);
        var diagnostic = Assert.IsType<AubQrphResponseDiagnostic>(exception.Diagnostic);
        Assert.Equal(AubQrphSignatureState.NotEvaluated, diagnostic.SignatureState);
        Assert.Equal("UNVERIFIED", diagnostic.ProviderTextVerification);
        Assert.Equal("1", diagnostic.Status);
        Assert.Equal("Merchant order is not authorized", diagnostic.Message);
        Assert.Equal("ORDER_AUTHORIZATION_MISSING", diagnostic.ResultCode);
        Assert.Equal("PARENT_NOT_AUTHORIZED", diagnostic.ErrorCode);
        Assert.Equal("CREATE_RESPONSE_SIGNATURE", diagnostic.FailureStage);
        Assert.InRange(diagnostic.ObservedAtUtc, earliestObservation, latestObservation);
    }

    [Fact]
    public async Task CreateAsync_WhenHttpErrorPlatformKeyCannotBeValidated_RetainsFieldsButHttpFailureRemainsAuthoritative()
    {
        using var fixture = new AubQrphTestFixture();
        var body = fixture.SignProviderFields(new Dictionary<string, string?>
        {
            ["status"] = "1",
            ["message"] = "Merchant order is not authorized",
            ["result_code"] = "ORDER_AUTHORIZATION_MISSING",
            ["err_code"] = "PARENT_NOT_AUTHORIZED",
            ["err_msg"] = "Order permission is disabled"
        });
        using var replacementPlatformKey = RSA.Create(2048);
        File.WriteAllText(
            fixture.PlatformKeyPath,
            Convert.ToBase64String(replacementPlatformKey.ExportSubjectPublicKeyInfo()));
        var handler = new CapturingHandler((_, _) =>
            CapturingHandler.Xml(body, HttpStatusCode.Unauthorized));

        var exception = await Assert.ThrowsAsync<AubQrphProtocolException>(() =>
            fixture.CreateClient(handler).CreateAsync(
                new AubQrphCreateRequest(
                    "EP_ORDER_0001",
                    "Parking",
                    5000,
                    Guid.NewGuid().ToString("D"),
                    DateTimeOffset.UtcNow.AddMinutes(15)),
                CancellationToken.None));

        Assert.Equal("AUB_QRPH_HTTP_CONFIGURATION_REJECTED", exception.Code);
        var diagnostic = Assert.IsType<AubQrphResponseDiagnostic>(exception.Diagnostic);
        Assert.Equal(401, diagnostic.HttpStatusCode);
        Assert.Equal(AubQrphSignatureState.NotEvaluated, diagnostic.SignatureState);
        Assert.Equal("UNVERIFIED", diagnostic.ProviderTextVerification);
        Assert.Equal("1", diagnostic.Status);
        Assert.Equal("Merchant order is not authorized", diagnostic.Message);
        Assert.Equal("ORDER_AUTHORIZATION_MISSING", diagnostic.ResultCode);
        Assert.Equal("PARENT_NOT_AUTHORIZED", diagnostic.ErrorCode);
        Assert.Equal("AUB_QRPH_HTTP_CONFIGURATION_REJECTED", diagnostic.InternalDiagnosticCode);
    }

    [Theory]
    [InlineData(null, "AUB_QRPH_MISSING_FIELD")]
    [InlineData("MD5", "AUB_QRPH_PROTOCOL_IDENTITY_MISMATCH")]
    public async Task CreateAsync_WhenSignedResponseSignTypeIsMissingOrWrong_RejectsProtocolIdentity(
        string? signType,
        string expectedCode)
    {
        using var fixture = new AubQrphTestFixture();
        var fields = new Dictionary<string, string?>
        {
            ["version"] = "2.0",
            ["charset"] = "UTF-8",
            ["nonce_str"] = "ProviderNonce001",
            ["status"] = "0",
            ["result_code"] = "0",
            ["mch_id"] = fixture.Options.MerchantId,
            ["invoiceId"] = "1234567890123456",
            ["code_url"] = "payload",
            ["code_img_url"] = "https://aub.test/qr/123",
            ["expiration_date"] = "20261202210000"
        };
        if (signType is not null) fields["sign_type"] = signType;
        var handler = new CapturingHandler((_, _) =>
            CapturingHandler.Xml(fixture.SignProviderFields(fields, includeProtocolIdentity: false)));

        var exception = await Assert.ThrowsAsync<AubQrphProtocolException>(() =>
            fixture.CreateClient(handler).CreateAsync(
                new AubQrphCreateRequest(
                    "EP_ORDER_0001",
                    "Parking",
                    5000,
                    Guid.NewGuid().ToString("D"),
                    DateTimeOffset.UtcNow.AddMinutes(15)),
                CancellationToken.None));

        Assert.Equal(expectedCode, exception.Code);
    }

    [Fact]
    public async Task QueryAsync_WithMerchantOrderAmountOrCurrencyMismatch_RejectsVerifiedEvidence()
    {
        using var fixture = new AubQrphTestFixture();
        var responseFields = new Dictionary<string, string?>
        {
            ["status"] = "0",
            ["result_code"] = "0",
            ["mch_id"] = fixture.Options.MerchantId,
            ["trade_type"] = AubQrphClient.CreateService,
            ["invoice_id"] = "1234567890123456",
            ["out_trade_no"] = "OTHER_ORDER",
            ["transaction_id"] = "AUB-TXN-1",
            ["total_fee"] = "5001",
            ["fee_type"] = "USD"
        };
        var handler = new CapturingHandler((_, _) => CapturingHandler.Xml(fixture.SignProviderFields(responseFields)));
        var client = fixture.CreateClient(handler);

        var exception = await Assert.ThrowsAsync<AubQrphProtocolException>(() => client.QueryAsync(
            new AubQrphQueryRequest("1234567890123456", "EP_ORDER_0001", null, "NonceQuery001"),
            CancellationToken.None));

        Assert.Equal("AUB_QRPH_ORDER_MISMATCH", exception.Code);
        var diagnostic = Assert.IsType<AubQrphResponseDiagnostic>(exception.Diagnostic);
        Assert.Equal(AubQrphSignatureState.Verified, diagnostic.SignatureState);
        Assert.Equal("VERIFIED", diagnostic.ProviderTextVerification);
        Assert.Equal(AubQrphClient.QueryService, diagnostic.Operation);
        Assert.Equal("INQUIRY_RESPONSE_VALIDATION", diagnostic.FailureStage);
    }

    [Fact]
    public async Task QueryAsync_WithAuthenticatedResponse_MapsPaymentEvidenceWithoutInferringFinality()
    {
        using var fixture = new AubQrphTestFixture();
        var responseFields = new Dictionary<string, string?>
        {
            ["status"] = "0",
            ["result_code"] = "0",
            ["mch_id"] = fixture.Options.MerchantId,
            ["trade_type"] = AubQrphClient.CreateService,
            ["invoice_id"] = "1234567890123456",
            ["out_trade_no"] = "EP_ORDER_0001",
            ["transaction_id"] = "AUB-TXN-1",
            ["total_fee"] = "5000",
            ["fee_type"] = "PHP",
            ["time_end"] = "20261202204530"
        };
        var handler = new CapturingHandler((_, _) => CapturingHandler.Xml(fixture.SignProviderFields(responseFields)));

        var result = await fixture.CreateClient(handler).QueryAsync(
            new AubQrphQueryRequest("1234567890123456", "EP_ORDER_0001", null, "NonceQuery001"),
            CancellationToken.None);

        Assert.True(result.PaymentCompleted);
        Assert.Equal(5000, result.TotalFee);
        Assert.Equal("PHP", result.Currency);
        var request = fixture.Codec.Parse(handler.LastRequestBody!).Fields;
        Assert.Equal(AubQrphClient.QueryService, request["service"]);
        Assert.True(VerifyMerchantSignature(fixture, request));
    }

    [Fact]
    public async Task QueryAsync_WhenOptionalFeeTypeIsAbsent_UsesPersistedPhpProductCurrency()
    {
        using var fixture = new AubQrphTestFixture();
        var responseFields = new Dictionary<string, string?>
        {
            ["status"] = "0",
            ["result_code"] = "0",
            ["mch_id"] = fixture.Options.MerchantId,
            ["trade_type"] = AubQrphClient.CreateService,
            ["invoice_id"] = "1234567890123456",
            ["out_trade_no"] = "EP_ORDER_0001",
            ["transaction_id"] = "AUB-TXN-1",
            ["total_fee"] = "5000",
            ["time_end"] = "20261202204530"
        };
        var handler = new CapturingHandler((_, _) =>
            CapturingHandler.Xml(fixture.SignProviderFields(responseFields)));

        var result = await fixture.CreateClient(handler).QueryAsync(
            new AubQrphQueryRequest("1234567890123456", "EP_ORDER_0001", "AUB-TXN-1"),
            CancellationToken.None);

        Assert.True(result.PaymentCompleted);
        Assert.Equal("PHP", result.Currency);
    }

    [Fact]
    public async Task QueryByMerchantOrderAsync_WithSignedSuccessfulTrade_MapsPaidEvidenceWithoutInventingInvoice()
    {
        using var fixture = new AubQrphTestFixture();
        var responseFields = new Dictionary<string, string?>
        {
            ["status"] = "0",
            ["result_code"] = "0",
            ["sign_type"] = AubQrphClient.SignType,
            ["nonce_str"] = "ProviderNonce001",
            ["version"] = "2.0",
            ["charset"] = "UTF-8",
            ["mch_id"] = fixture.Options.MerchantId,
            ["trade_type"] = AubQrphClient.CreateService,
            ["trade_state"] = "SUCCESS",
            ["out_trade_no"] = "EP_ORDER_0001",
            ["transaction_id"] = "AUB-TXN-1",
            ["total_fee"] = "5000",
            ["fee_type"] = "PHP",
            ["time_end"] = "20261202204530"
        };
        var handler = new CapturingHandler((_, _) =>
            CapturingHandler.Xml(fixture.SignProviderFields(responseFields, includeProtocolIdentity: false)));

        var result = await fixture.CreateClient(handler).QueryByMerchantOrderAsync(
            new AubQrphMerchantOrderQueryRequest("EP_ORDER_0001", Nonce: "NonceGeneric001"),
            CancellationToken.None);

        Assert.True(result.PaymentCompleted);
        Assert.Equal("AUB-TXN-1", result.TransactionId);
        Assert.Equal(5000, result.TotalFee);
        Assert.Equal("PHP", result.Currency);
        var request = fixture.Codec.Parse(handler.LastRequestBody!).Fields;
        Assert.Equal(AubQrphClient.MerchantOrderQueryService, request["service"]);
        Assert.DoesNotContain("invoice_id", request.Keys);
    }

    [Theory]
    [InlineData("version")]
    [InlineData("charset")]
    public async Task QueryByMerchantOrderAsync_WhenRequiredProtocolIdentityIsMissing_RejectsResponse(
        string missingField)
    {
        using var fixture = new AubQrphTestFixture();
        var responseFields = new Dictionary<string, string?>
        {
            ["status"] = "0",
            ["result_code"] = "0",
            ["sign_type"] = AubQrphClient.SignType,
            ["nonce_str"] = "ProviderNonce001",
            ["version"] = "2.0",
            ["charset"] = "UTF-8",
            ["mch_id"] = fixture.Options.MerchantId,
            ["trade_type"] = AubQrphClient.CreateService,
            ["trade_state"] = "SUCCESS",
            ["out_trade_no"] = "EP_ORDER_0001",
            ["transaction_id"] = "AUB-TXN-1",
            ["total_fee"] = "5000",
            ["time_end"] = "20261202204530"
        };
        responseFields.Remove(missingField);
        var handler = new CapturingHandler((_, _) =>
            CapturingHandler.Xml(fixture.SignProviderFields(responseFields, includeProtocolIdentity: false)));

        var exception = await Assert.ThrowsAsync<AubQrphProtocolException>(() =>
            fixture.CreateClient(handler).QueryByMerchantOrderAsync(
                new AubQrphMerchantOrderQueryRequest("EP_ORDER_0001"),
                CancellationToken.None));

        Assert.Equal("AUB_QRPH_MISSING_FIELD", exception.Code);
    }

    [Fact]
    public async Task QueryByMerchantOrderAsync_WhenOptionalFeeTypeIsAbsent_UsesQrphCurrency()
    {
        using var fixture = new AubQrphTestFixture();
        var responseFields = new Dictionary<string, string?>
        {
            ["status"] = "0",
            ["result_code"] = "0",
            ["mch_id"] = fixture.Options.MerchantId,
            ["trade_type"] = AubQrphClient.CreateService,
            ["trade_state"] = "SUCCESS",
            ["out_trade_no"] = "EP_ORDER_0001",
            ["transaction_id"] = "AUB-TXN-1",
            ["total_fee"] = "5000",
            ["time_end"] = "20261202204530"
        };
        var handler = new CapturingHandler((_, _) =>
            CapturingHandler.Xml(fixture.SignProviderFields(responseFields)));

        var result = await fixture.CreateClient(handler).QueryByMerchantOrderAsync(
            new AubQrphMerchantOrderQueryRequest("EP_ORDER_0001"),
            CancellationToken.None);

        Assert.True(result.PaymentCompleted);
        Assert.Equal("PHP", result.Currency);
    }

    [Fact]
    public async Task QueryByMerchantOrderAsync_WhenSignedFeeTypeIsNotPhp_RejectsCurrencyMismatch()
    {
        using var fixture = new AubQrphTestFixture();
        var responseFields = new Dictionary<string, string?>
        {
            ["status"] = "0",
            ["result_code"] = "0",
            ["mch_id"] = fixture.Options.MerchantId,
            ["trade_type"] = AubQrphClient.CreateService,
            ["trade_state"] = "SUCCESS",
            ["out_trade_no"] = "EP_ORDER_0001",
            ["transaction_id"] = "AUB-TXN-1",
            ["total_fee"] = "5000",
            ["fee_type"] = "USD",
            ["time_end"] = "20261202204530"
        };
        var handler = new CapturingHandler((_, _) =>
            CapturingHandler.Xml(fixture.SignProviderFields(responseFields)));

        var exception = await Assert.ThrowsAsync<AubQrphProtocolException>(() =>
            fixture.CreateClient(handler).QueryByMerchantOrderAsync(
                new AubQrphMerchantOrderQueryRequest("EP_ORDER_0001"),
                CancellationToken.None));

        Assert.Equal("AUB_QRPH_STATUS_CURRENCY_MISMATCH", exception.Code);
    }

    [Fact]
    public async Task QueryByMerchantOrderAsync_WhenSignedPaidEvidenceHasWrongTradeType_RejectsProductMismatch()
    {
        using var fixture = new AubQrphTestFixture();
        var responseFields = new Dictionary<string, string?>
        {
            ["status"] = "0",
            ["result_code"] = "0",
            ["mch_id"] = fixture.Options.MerchantId,
            ["trade_type"] = "pay.card.cashier",
            ["trade_state"] = "SUCCESS",
            ["out_trade_no"] = "EP_ORDER_0001",
            ["transaction_id"] = "AUB-TXN-1",
            ["total_fee"] = "5000",
            ["fee_type"] = "PHP",
            ["time_end"] = "20261202204530"
        };
        var handler = new CapturingHandler((_, _) =>
            CapturingHandler.Xml(fixture.SignProviderFields(responseFields)));

        var exception = await Assert.ThrowsAsync<AubQrphProtocolException>(() =>
            fixture.CreateClient(handler).QueryByMerchantOrderAsync(
                new AubQrphMerchantOrderQueryRequest("EP_ORDER_0001"),
                CancellationToken.None));

        Assert.Equal("AUB_QRPH_PRODUCT_MISMATCH", exception.Code);
    }

    [Fact]
    public async Task QueryByMerchantOrderAsync_WhenSignedResultLacksSuccessfulTradeState_RemainsReconciliationRequired()
    {
        using var fixture = new AubQrphTestFixture();
        var responseFields = new Dictionary<string, string?>
        {
            ["status"] = "0",
            ["result_code"] = "0",
            ["mch_id"] = fixture.Options.MerchantId,
            ["out_trade_no"] = "EP_ORDER_0001",
            ["transaction_id"] = "AUB-TXN-1",
            ["total_fee"] = "5000",
            ["fee_type"] = "PHP",
            ["time_end"] = "20261202204530"
        };
        var handler = new CapturingHandler((_, _) =>
            CapturingHandler.Xml(fixture.SignProviderFields(responseFields)));

        var result = await fixture.CreateClient(handler).QueryByMerchantOrderAsync(
            new AubQrphMerchantOrderQueryRequest("EP_ORDER_0001"),
            CancellationToken.None);

        Assert.False(result.PaymentCompleted);
        Assert.Equal("RECONCILIATION_REQUIRED", result.SourceStatus);
        Assert.Null(result.TransactionId);
    }

    private static bool VerifyMerchantSignature(
        AubQrphTestFixture fixture,
        IReadOnlyDictionary<string, string> fields)
    {
        var canonical = AubQrphCanonicalizer.Canonicalize(fields.Select(pair =>
            new KeyValuePair<string, string?>(pair.Key, pair.Value)));
        return fixture.MerchantKey.VerifyData(
            Encoding.UTF8.GetBytes(canonical),
            Convert.FromBase64String(fields["sign"]),
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        private readonly Exception _exception;

        public ThrowingHandler(Exception exception) => _exception = exception;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromException<HttpResponseMessage>(_exception);
    }

    private sealed class ThrowingReadHttpContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.FromException(new HttpRequestException("synthetic response-body read failure"));

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromException<Stream>(new HttpRequestException("synthetic response-body read failure"));

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            Task.FromException<Stream>(new HttpRequestException("synthetic response-body read failure"));

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
