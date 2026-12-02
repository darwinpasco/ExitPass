using ExitPass.PaymentOrchestrator.Contracts.Routing;
using ExitPass.PaymentOrchestrator.Infrastructure.Providers;
using ExitPass.PaymentOrchestrator.Infrastructure.Providers.AubQrph;
using ExitPass.PaymentOrchestrator.Infrastructure.Providers.PayMongo;
using Microsoft.Extensions.Options;
using Xunit;

namespace ExitPass.PaymentOrchestrator.UnitTests.Infrastructure.Providers;

public sealed class PaymentProviderPreDispatchAvailabilityResolverTests
{
    [Fact]
    public void Resolve_WhenPayMongoIsExplicitlyDisabled_ReturnsConclusiveUnavailable()
    {
        var sut = Create(payMongoEnabled: false, aubEnabled: true);

        var result = sut.Resolve("PAYMONGO", PaymentMethodCode.QrPh);

        Assert.False(result.IsAvailable);
        Assert.Equal("PAYMONGO_DISABLED", result.EvidenceCode);
    }

    [Fact]
    public void Resolve_WhenQrphIsNotEnabledForPayMongo_ReturnsConclusiveUnavailable()
    {
        var sut = Create(payMongoEnabled: true, aubEnabled: true, payMongoMethods: ["gcash"]);

        var result = sut.Resolve("PAYMONGO", PaymentMethodCode.QrPh);

        Assert.False(result.IsAvailable);
        Assert.Equal("PAYMONGO_PAYMENT_METHOD_DISABLED", result.EvidenceCode);
    }

    [Fact]
    public void Resolve_WhenAubIsExplicitlyDisabled_ReturnsConclusiveUnavailable()
    {
        var sut = Create(payMongoEnabled: true, aubEnabled: false);

        var result = sut.Resolve("AUB", PaymentMethodCode.QrPh);

        Assert.False(result.IsAvailable);
        Assert.Equal("AUB_QRPH_DISABLED", result.EvidenceCode);
    }

    [Theory]
    [InlineData("PAYMONGO")]
    [InlineData("AUB")]
    public void Resolve_WhenProviderIsConfiguredForQrph_ReturnsAvailable(string provider)
    {
        var sut = Create(payMongoEnabled: true, aubEnabled: true);

        var result = sut.Resolve(provider, PaymentMethodCode.QrPh);

        Assert.True(result.IsAvailable);
        Assert.Equal("PROVIDER_CONFIGURED", result.EvidenceCode);
    }

    private static PaymentProviderPreDispatchAvailabilityResolver Create(
        bool payMongoEnabled,
        bool aubEnabled,
        string[]? payMongoMethods = null) =>
        new(
            Options.Create(new PayMongoOptions
            {
                Enabled = payMongoEnabled,
                AllowedPaymentMethodTypes = payMongoMethods ?? ["qrph"]
            }),
            Options.Create(new AubQrphOptions { Enabled = aubEnabled }));
}
