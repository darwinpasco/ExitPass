namespace ExitPass.PaymentOrchestrator.Application.Abstractions.Providers;

/// <summary>
/// Resolves only deterministic provider availability facts that are known before a create request is dispatched.
/// </summary>
/// <remarks>
/// BRD v1.2 Reference: Section 12 - Payment Orchestration.
/// SDD v1.2 Reference: Section 4.2.7 - Payment Orchestrator.
/// Authority Boundary: Ambiguous transport failures are not availability evidence and must remain bound to the
/// original provider order for reconciliation.
/// </remarks>
public interface IProviderPreDispatchAvailabilityResolver
{
    /// <summary>
    /// Resolves whether the provider is conclusively unavailable before dispatch for the requested payment method.
    /// </summary>
    ProviderPreDispatchAvailability Resolve(string providerCode, string paymentMethod);
}

/// <summary>
/// Represents a provider availability fact established without dispatching a provider request.
/// </summary>
public sealed record ProviderPreDispatchAvailability(
    bool IsAvailable,
    string EvidenceCode)
{
    /// <summary>
    /// Creates an available result.
    /// </summary>
    public static ProviderPreDispatchAvailability Available() =>
        new(true, "PROVIDER_CONFIGURED");

    /// <summary>
    /// Creates a conclusively unavailable result with a non-secret evidence code.
    /// </summary>
    public static ProviderPreDispatchAvailability Unavailable(string evidenceCode) =>
        new(false, evidenceCode);
}
