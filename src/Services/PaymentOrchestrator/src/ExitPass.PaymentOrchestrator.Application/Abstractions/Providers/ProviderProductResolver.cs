using ExitPass.PaymentOrchestrator.Contracts.Providers;
using ExitPass.PaymentOrchestrator.Contracts.Routing;

namespace ExitPass.PaymentOrchestrator.Application.Abstractions.Providers;

/// <summary>
/// Resolves provider product codes for currently supported WebPay providers.
/// </summary>
public sealed class ProviderProductResolver : IProviderProductResolver
{
    /// <inheritdoc />
    public string ResolveProviderProduct(string providerCode, string paymentMethod)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(paymentMethod);

        return providerCode.Trim().ToUpperInvariant() switch
        {
            ProviderCode.PayMongo => ProviderProductCode.PayMongoCheckoutSession,
            ProviderCode.Aub when string.Equals(
                paymentMethod.Trim(),
                PaymentMethodCode.QrPh,
                StringComparison.OrdinalIgnoreCase) => ProviderProductCode.AubQrPh,
            _ => throw new InvalidOperationException(
                $"No provider product is configured for provider '{providerCode}'.")
        };
    }
}
