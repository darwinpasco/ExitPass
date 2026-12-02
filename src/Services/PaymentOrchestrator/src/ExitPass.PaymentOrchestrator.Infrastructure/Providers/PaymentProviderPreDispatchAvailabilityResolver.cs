using ExitPass.PaymentOrchestrator.Application.Abstractions.Providers;
using ExitPass.PaymentOrchestrator.Contracts.Providers;
using ExitPass.PaymentOrchestrator.Contracts.Routing;
using ExitPass.PaymentOrchestrator.Infrastructure.Providers.AubQrph;
using ExitPass.PaymentOrchestrator.Infrastructure.Providers.PayMongo;
using Microsoft.Extensions.Options;

namespace ExitPass.PaymentOrchestrator.Infrastructure.Providers;

/// <summary>
/// Resolves explicit provider configuration states that conclusively prevent dispatching a new WebPay order.
/// </summary>
/// <remarks>
/// BRD v1.2 Reference: Section 12 - Payment Orchestration.
/// SDD v1.2 Reference: Section 4.2.7 - Payment Orchestrator.
/// Authority Boundary: Network errors and timeouts are deliberately excluded because they may occur after dispatch.
/// </remarks>
public sealed class PaymentProviderPreDispatchAvailabilityResolver : IProviderPreDispatchAvailabilityResolver
{
    private readonly PayMongoOptions _payMongo;
    private readonly AubQrphOptions _aubQrph;

    /// <summary>
    /// Initializes the resolver from the externally supplied provider configuration.
    /// </summary>
    public PaymentProviderPreDispatchAvailabilityResolver(
        IOptions<PayMongoOptions> payMongo,
        IOptions<AubQrphOptions> aubQrph)
    {
        _payMongo = payMongo?.Value ?? throw new ArgumentNullException(nameof(payMongo));
        _aubQrph = aubQrph?.Value ?? throw new ArgumentNullException(nameof(aubQrph));
    }

    /// <inheritdoc />
    public ProviderPreDispatchAvailability Resolve(string providerCode, string paymentMethod)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(paymentMethod);

        var provider = providerCode.Trim().ToUpperInvariant();
        var method = paymentMethod.Trim().ToUpperInvariant();
        return provider switch
        {
            ProviderCode.PayMongo => ResolvePayMongo(method),
            ProviderCode.Aub => ResolveAub(method),
            _ => ProviderPreDispatchAvailability.Unavailable("PROVIDER_ADAPTER_NOT_REGISTERED")
        };
    }

    private ProviderPreDispatchAvailability ResolvePayMongo(string paymentMethod)
    {
        if (!_payMongo.Enabled)
        {
            return ProviderPreDispatchAvailability.Unavailable("PAYMONGO_DISABLED");
        }

        var providerMethod = paymentMethod switch
        {
            PaymentMethodCode.QrPh => "qrph",
            PaymentMethodCode.GCash => "gcash",
            PaymentMethodCode.Maya => "paymaya",
            PaymentMethodCode.Card => "card",
            _ => null
        };
        if (providerMethod is null || !_payMongo.AllowedPaymentMethodTypes.Any(
                configured => string.Equals(configured?.Trim(), providerMethod, StringComparison.OrdinalIgnoreCase)))
        {
            return ProviderPreDispatchAvailability.Unavailable("PAYMONGO_PAYMENT_METHOD_DISABLED");
        }

        return ProviderPreDispatchAvailability.Available();
    }

    private ProviderPreDispatchAvailability ResolveAub(string paymentMethod)
    {
        if (!_aubQrph.Enabled)
        {
            return ProviderPreDispatchAvailability.Unavailable("AUB_QRPH_DISABLED");
        }

        return string.Equals(paymentMethod, PaymentMethodCode.QrPh, StringComparison.Ordinal)
            ? ProviderPreDispatchAvailability.Available()
            : ProviderPreDispatchAvailability.Unavailable("AUB_PAYMENT_METHOD_NOT_SUPPORTED");
    }
}
