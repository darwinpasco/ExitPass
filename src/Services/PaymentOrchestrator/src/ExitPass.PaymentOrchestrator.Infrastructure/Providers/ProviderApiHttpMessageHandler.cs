namespace ExitPass.PaymentOrchestrator.Infrastructure.Providers;

/// <summary>
/// Provider API transport that preserves the first-hop dispatch boundary.
/// </summary>
/// <remarks>
/// A redirect response proves that the original provider endpoint received and
/// answered the request. Following it could turn a later DNS failure into an
/// apparent first-hop name-resolution failure and incorrectly authorize a
/// second provider order. Provider adapters therefore inspect redirects as
/// responses and keep their original order bound for reconciliation.
/// </remarks>
public sealed class ProviderApiHttpMessageHandler : HttpClientHandler
{
    public ProviderApiHttpMessageHandler()
    {
        AllowAutoRedirect = false;
    }
}
