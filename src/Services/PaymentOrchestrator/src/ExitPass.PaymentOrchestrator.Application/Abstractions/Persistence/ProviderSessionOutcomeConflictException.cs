namespace ExitPass.PaymentOrchestrator.Application.Abstractions.Persistence;

/// <summary>
/// Indicates that verified provider evidence conflicts with an already persisted
/// terminal provider-session outcome or transaction reference.
/// </summary>
public sealed class ProviderSessionOutcomeConflictException : Exception
{
    public ProviderSessionOutcomeConflictException(string providerSessionRef)
        : base($"Provider session '{providerSessionRef}' already has conflicting terminal evidence.")
    {
        ProviderSessionRef = providerSessionRef;
    }

    public string ProviderSessionRef { get; }
}
