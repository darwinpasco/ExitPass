using System.Threading;
using System.Threading.Tasks;

namespace ExitPass.PaymentOrchestrator.Application.Abstractions.Persistence;

/// <summary>
/// Persists immutable provider callback evidence for deduplication, audit, and traceability.
///
/// BRD:
/// - 9.10 Payment Processing and Confirmation
/// - 14 Audit, Logging, and Reporting
///
/// SDD:
/// - 10.5.2 Payment Provider Webhook
///
/// Invariants Enforced:
/// - Duplicate provider callbacks must be detected deterministically.
/// - Raw provider callback evidence must be persisted outside core payment truth.
/// </summary>
public interface IProviderWebhookEventRepository
{
    /// <summary>
    /// Checks whether a callback with the given provider event identifier already exists.
    /// </summary>
    /// <param name="providerCode">The provider code.</param>
    /// <param name="providerEventId">The provider callback/event identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><c>true</c> if the callback already exists; otherwise <c>false</c>.</returns>
    Task<bool> ExistsByProviderEventIdAsync(
        string providerCode,
        string providerEventId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Persists a provider callback evidence record.
    /// </summary>
    /// <param name="record">The callback evidence record.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    Task AddAsync(
        ProviderWebhookEventRecord record,
        CancellationToken cancellationToken);
}

/// <summary>
/// Compares a repeated provider event identifier with the immutable evidence that was
/// previously persisted for that identifier. Providers that reuse an event identifier
/// with different order, session, outcome, or payload evidence must be rejected.
/// </summary>
public interface IProviderWebhookDuplicateEvidenceVerifier
{
    Task<bool> MatchesPersistedEvidenceAsync(
        ProviderWebhookEventRecord record,
        CancellationToken cancellationToken);
}

/// <summary>
/// Atomically persists verified callback evidence and the corresponding provider-session
/// outcome. Production repositories implement this boundary so a committed callback can
/// never be separated from its monotonic provider-session transition.
/// </summary>
public interface IProviderWebhookOutcomeCommitter
{
    Task<ProviderWebhookOutcomeCommitResult> CommitVerifiedOutcomeAsync(
        ProviderWebhookEventRecord record,
        string sessionStatus,
        CancellationToken cancellationToken);
}

/// <summary>
/// Describes whether a verified provider outcome created new durable evidence or exactly
/// matched evidence that was already committed.
/// </summary>
public enum ProviderWebhookOutcomeCommitResult
{
    Persisted = 1,
    IdenticalDuplicate = 2
}
