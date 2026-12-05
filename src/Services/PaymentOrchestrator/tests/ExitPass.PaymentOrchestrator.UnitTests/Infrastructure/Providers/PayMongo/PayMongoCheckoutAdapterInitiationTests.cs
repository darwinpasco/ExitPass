using ExitPass.PaymentOrchestrator.Application.Abstractions.Providers;
using System.Net;
using ExitPass.PaymentOrchestrator.Infrastructure.Providers.PayMongo;
using Microsoft.Extensions.Options;
using Xunit;

namespace ExitPass.PaymentOrchestrator.UnitTests.Infrastructure.Providers.PayMongo;

public sealed class PayMongoCheckoutAdapterInitiationTests
{
    [Fact]
    public async Task CreatePaymentSessionAsync_WhenNameResolutionFails_ClassifiesConclusiveNonDispatch()
    {
        var adapter = CreateAdapter(new ThrowingHandler(new HttpRequestException(
            HttpRequestError.NameResolutionError,
            "synthetic name resolution failure")));

        var exception = await Assert.ThrowsAsync<ProviderPaymentInitiationException>(() =>
            adapter.CreatePaymentSessionAsync(CreateCommand(), CancellationToken.None));

        Assert.Equal(ProviderPaymentInitiationFailureClassification.ConclusivePreDispatchUnavailable, exception.Classification);
        Assert.Equal("PAYMONGO_NAME_RESOLUTION_FAILED", exception.ErrorCode);
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_WhenTransportOutcomeIsUnknown_ClassifiesDispatchUncertain()
    {
        var adapter = CreateAdapter(new ThrowingHandler(new HttpRequestException("synthetic connection loss")));

        var exception = await Assert.ThrowsAsync<ProviderPaymentInitiationException>(() =>
            adapter.CreatePaymentSessionAsync(CreateCommand(), CancellationToken.None));

        Assert.Equal(ProviderPaymentInitiationFailureClassification.DispatchUncertain, exception.Classification);
        Assert.Equal("PAYMONGO_DISPATCH_TRANSPORT_FAILURE", exception.ErrorCode);
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_WhenFirstHopReturnsRedirect_RemainsDispatchUncertain()
    {
        var redirect = new HttpResponseMessage(HttpStatusCode.Redirect)
        {
            Headers = { Location = new Uri("https://redirect-target.invalid/provider") }
        };
        var adapter = CreateAdapter(new RespondingHandler(redirect));

        var exception = await Assert.ThrowsAsync<ProviderPaymentInitiationException>(() =>
            adapter.CreatePaymentSessionAsync(CreateCommand(), CancellationToken.None));

        Assert.Equal(ProviderPaymentInitiationFailureClassification.DispatchUncertain, exception.Classification);
        Assert.Equal("PAYMONGO_DISPATCH_REDIRECT_REJECTED", exception.ErrorCode);
    }

    [Theory]
    [InlineData("api_key_not_found")]
    [InlineData("account_not_activated")]
    [InlineData("api_key_required")]
    [InlineData("authentication_invalid")]
    [InlineData("secret_key_required")]
    public async Task CreatePaymentSessionAsync_WhenProviderDocumentsNoOrderRejection_ClassifiesVerifiedRejection(
        string reasonCode)
    {
        var adapter = CreateAdapter(new RespondingHandler(ErrorResponse(
            HttpStatusCode.Unauthorized,
            reasonCode)));

        var exception = await Assert.ThrowsAsync<ProviderPaymentInitiationException>(() =>
            adapter.CreatePaymentSessionAsync(CreateCommand(), CancellationToken.None));

        Assert.Equal(
            ProviderPaymentInitiationFailureClassification.VerifiedCreateRejectedNoOrder,
            exception.Classification);
        Assert.Equal("PAYMONGO_CREATE_REJECTED_NO_ORDER", exception.ErrorCode);
        Assert.Equal("PAYMONGO_ERROR_ENVELOPE_VALID", exception.ProviderDiagnosticCode);
        Assert.Equal(reasonCode, exception.ProviderReasonCode);
        Assert.Equal("CREATE_HTTP_RESPONSE", exception.ProviderFailureStage);
        Assert.Equal((int)HttpStatusCode.Unauthorized, exception.ProviderHttpStatusCode);
        Assert.Equal("CREATE", exception.ProviderOperation);
        Assert.True(exception.HasCompleteErrorEnvelope);
        Assert.False(exception.HasContradictoryProviderOrderEvidence);
    }

    [Theory]
    [InlineData("unrecognized_auth_error")]
    public async Task CreatePaymentSessionAsync_WhenUnauthorizedReasonDoesNotProveNoOrder_RemainsConfigurationFailure(
        string reasonCode)
    {
        var adapter = CreateAdapter(new RespondingHandler(ErrorResponse(
            HttpStatusCode.Unauthorized,
            reasonCode)));

        var exception = await Assert.ThrowsAsync<ProviderPaymentInitiationException>(() =>
            adapter.CreatePaymentSessionAsync(CreateCommand(), CancellationToken.None));

        Assert.Equal(
            ProviderPaymentInitiationFailureClassification.SecurityOrConfiguration,
            exception.Classification);
        Assert.Equal("PAYMONGO_REQUEST_REJECTED", exception.ErrorCode);
        Assert.Equal("PAYMONGO_ERROR_ENVELOPE_VALID", exception.ProviderDiagnosticCode);
        Assert.Equal(reasonCode, exception.ProviderReasonCode);
        Assert.Equal("CREATE_HTTP_RESPONSE", exception.ProviderFailureStage);
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_WhenAllowedReasonHasDifferentHttpStatus_RemainsConfigurationFailure()
    {
        var adapter = CreateAdapter(new RespondingHandler(ErrorResponse(
            HttpStatusCode.BadRequest,
            "api_key_not_found")));

        var exception = await Assert.ThrowsAsync<ProviderPaymentInitiationException>(() =>
            adapter.CreatePaymentSessionAsync(CreateCommand(), CancellationToken.None));

        Assert.Equal(
            ProviderPaymentInitiationFailureClassification.SecurityOrConfiguration,
            exception.Classification);
        Assert.Equal("PAYMONGO_ERROR_ENVELOPE_VALID", exception.ProviderDiagnosticCode);
        Assert.Equal("api_key_not_found", exception.ProviderReasonCode);
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_WhenUnauthorizedResponseHasConflictingCodes_RemainsConfigurationFailure()
    {
        var response = new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("""
                {
                  "errors": [
                    { "code": "api_key_not_found" },
                    { "code": "authentication_invalid" }
                  ]
                }
                """)
        };
        var adapter = CreateAdapter(new RespondingHandler(response));

        var exception = await Assert.ThrowsAsync<ProviderPaymentInitiationException>(() =>
            adapter.CreatePaymentSessionAsync(CreateCommand(), CancellationToken.None));

        Assert.Equal(
            ProviderPaymentInitiationFailureClassification.SecurityOrConfiguration,
            exception.Classification);
        Assert.Equal("PAYMONGO_MULTIPLE_ERROR_CODES", exception.ProviderDiagnosticCode);
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_WhenOneErrorMemberIsMalformed_RefusesVerifiedRejection()
    {
        var adapter = CreateAdapter(new RespondingHandler(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("""
                { "errors": [ { "code": "api_key_not_found" }, {} ] }
                """)
        }));

        var exception = await Assert.ThrowsAsync<ProviderPaymentInitiationException>(() =>
            adapter.CreatePaymentSessionAsync(CreateCommand(), CancellationToken.None));

        Assert.Equal(
            ProviderPaymentInitiationFailureClassification.SecurityOrConfiguration,
            exception.Classification);
        Assert.Equal("PAYMONGO_REQUEST_REJECTED", exception.ErrorCode);
        Assert.Equal("PAYMONGO_INVALID_ERROR_ENVELOPE", exception.ProviderDiagnosticCode);
        Assert.Null(exception.ProviderReasonCode);
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_WhenErrorCarriesCheckoutEvidence_RefusesVerifiedRejection()
    {
        var adapter = CreateAdapter(new RespondingHandler(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("""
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
                """)
        }));

        var exception = await Assert.ThrowsAsync<ProviderPaymentInitiationException>(() =>
            adapter.CreatePaymentSessionAsync(CreateCommand(), CancellationToken.None));

        Assert.Equal(
            ProviderPaymentInitiationFailureClassification.SecurityOrConfiguration,
            exception.Classification);
        Assert.Equal("PAYMONGO_REQUEST_REJECTED", exception.ErrorCode);
        Assert.Equal("PAYMONGO_CONTRADICTORY_ORDER_EVIDENCE", exception.ProviderDiagnosticCode);
        Assert.Equal("api_key_not_found", exception.ProviderReasonCode);
        Assert.True(exception.HasContradictoryProviderOrderEvidence);
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_WhenNestedErrorCarriesCheckoutEvidence_RefusesVerifiedRejection()
    {
        var adapter = CreateAdapter(new RespondingHandler(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("""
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
                """)
        }));

        var exception = await Assert.ThrowsAsync<ProviderPaymentInitiationException>(() =>
            adapter.CreatePaymentSessionAsync(CreateCommand(), CancellationToken.None));

        Assert.Equal(
            ProviderPaymentInitiationFailureClassification.SecurityOrConfiguration,
            exception.Classification);
        Assert.Equal("PAYMONGO_REQUEST_REJECTED", exception.ErrorCode);
        Assert.Equal("PAYMONGO_CONTRADICTORY_ORDER_EVIDENCE", exception.ProviderDiagnosticCode);
        Assert.Equal("api_key_not_found", exception.ProviderReasonCode);
        Assert.True(exception.HasCompleteErrorEnvelope);
        Assert.True(exception.HasContradictoryProviderOrderEvidence);
        Assert.DoesNotContain("cs_nested_review_fixture", exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("pi_nested_review_fixture", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_WhenReasonCodeIsUnsafe_DoesNotExposeIt()
    {
        const string unsafeCode = "api_key_not_found/credential-like-value";
        var adapter = CreateAdapter(new RespondingHandler(ErrorResponse(
            HttpStatusCode.Unauthorized,
            unsafeCode)));

        var exception = await Assert.ThrowsAsync<ProviderPaymentInitiationException>(() =>
            adapter.CreatePaymentSessionAsync(CreateCommand(), CancellationToken.None));

        Assert.Equal(
            ProviderPaymentInitiationFailureClassification.SecurityOrConfiguration,
            exception.Classification);
        Assert.Equal("PAYMONGO_INVALID_ERROR_ENVELOPE", exception.ProviderDiagnosticCode);
        Assert.Null(exception.ProviderReasonCode);
        Assert.DoesNotContain("credential-like-value", exception.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("sk_live_review_fixture")]
    [InlineData("sk_test_review_fixture")]
    [InlineData("pk_live_review_fixture")]
    [InlineData("pk_test_review_fixture")]
    [InlineData("whsec_review_fixture")]
    [InlineData("bearer_review_fixture")]
    [InlineData("basic_review_fixture")]
    public async Task CreatePaymentSessionAsync_WhenReasonCodeLooksLikeCredential_DoesNotExposeIt(
        string credentialLikeCode)
    {
        var adapter = CreateAdapter(new RespondingHandler(ErrorResponse(
            HttpStatusCode.Unauthorized,
            credentialLikeCode)));

        var exception = await Assert.ThrowsAsync<ProviderPaymentInitiationException>(() =>
            adapter.CreatePaymentSessionAsync(CreateCommand(), CancellationToken.None));

        Assert.Equal(
            ProviderPaymentInitiationFailureClassification.SecurityOrConfiguration,
            exception.Classification);
        Assert.Equal("PAYMONGO_INVALID_ERROR_ENVELOPE", exception.ProviderDiagnosticCode);
        Assert.Null(exception.ProviderReasonCode);
        Assert.DoesNotContain(credentialLikeCode, exception.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private static PayMongoCheckoutAdapter CreateAdapter(HttpMessageHandler handler)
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
        return new PayMongoCheckoutAdapter(
            new PayMongoClient(new HttpClient(handler), options),
            options);
    }

    private static CreateProviderPaymentSessionCommand CreateCommand() => new(
        Guid.Parse("df0b6210-d30e-404d-9d43-d70b2134601e"),
        "QRPH",
        10000,
        "PHP",
        "ExitPass parking payment",
        "webpay-idempotency",
        "https://webpay.test/success",
        "/failed",
        "https://webpay.test/cancelled",
        "/webhook",
        new Dictionary<string, string>(),
        "ExitPass Parking Fee");

    private static HttpResponseMessage ErrorResponse(HttpStatusCode statusCode, string reasonCode) =>
        new(statusCode)
        {
            Content = new StringContent($$"""
                {
                  "errors": [
                    {
                      "code": "{{reasonCode}}",
                      "detail": "provider detail must not be exposed"
                    }
                  ]
                }
                """)
        };

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        private readonly Exception _exception;

        public ThrowingHandler(Exception exception) => _exception = exception;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromException<HttpResponseMessage>(_exception);
    }

    private sealed class RespondingHandler : HttpMessageHandler
    {
        private readonly HttpResponseMessage _response;

        public RespondingHandler(HttpResponseMessage response) => _response = response;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(_response);
    }
}
