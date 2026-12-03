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
