namespace ExitPass.PaymentOrchestrator.Application.Abstractions.Persistence;

/// <summary>
/// Indicates that a provider reused an event identifier with evidence that differs from
/// the immutable callback evidence already stored for that identifier.
/// </summary>
public sealed class ProviderWebhookEvidenceConflictException : Exception
{
    public ProviderWebhookEvidenceConflictException(string providerEventId)
        : base($"Provider event '{providerEventId}' conflicts with persisted callback evidence.")
    {
        ProviderEventId = providerEventId;
    }

    public string ProviderEventId { get; }
}
