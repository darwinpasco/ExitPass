using System.Security.Cryptography;
using System.Text;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Persistence;

namespace ExitPass.PaymentOrchestrator.Infrastructure.Persistence;

/// <summary>
/// The immutable subset of callback evidence used to distinguish an exact provider replay
/// from reuse of an event identifier with altered evidence.
/// </summary>
public sealed record ProviderWebhookPersistedEvidence(
    string ProviderCode,
    string ProviderEventId,
    string ProviderEventType,
    string ProviderReference,
    string ProviderSessionId,
    Guid PaymentAttemptId,
    string HeadersSha256,
    string PayloadSha256,
    bool IsAuthentic)
{
    /// <summary>
    /// Creates the persisted-evidence projection represented by an incoming record.
    /// </summary>
    public static ProviderWebhookPersistedEvidence FromRecord(ProviderWebhookEventRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        return new ProviderWebhookPersistedEvidence(
            record.ProviderCode,
            record.ProviderEventId,
            record.ProviderEventType,
            record.ProviderReference,
            record.ProviderSessionId,
            record.PaymentAttemptId,
            ComputeSha256(record.RawHeadersJson),
            ComputeSha256(record.RawBodyJson),
            record.IsAuthentic);
    }

    private static string ComputeSha256(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes);
    }
}

/// <summary>
/// The provider-session state to commit with verified callback evidence.
/// </summary>
public sealed record ProviderSessionOutcomeTransition(
    string SessionStatus,
    string? ProviderReference,
    bool IsNoOp);

/// <summary>
/// Pure fail-closed rules shared by the PostgreSQL transaction and focused tests.
/// </summary>
public static class ProviderWebhookOutcomeRules
{
    /// <summary>
    /// Requires equality for every immutable callback-evidence field retained by PostgreSQL.
    /// Receipt timestamps and generated record identifiers are intentionally excluded because
    /// a provider retry is received at a different time under a different local identifier.
    /// </summary>
    public static bool IsExactDuplicateEvidence(
        ProviderWebhookEventRecord incoming,
        ProviderWebhookPersistedEvidence persisted)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(persisted);

        var expected = ProviderWebhookPersistedEvidence.FromRecord(incoming);
        return string.Equals(expected.ProviderCode, persisted.ProviderCode, StringComparison.Ordinal) &&
               string.Equals(expected.ProviderEventId, persisted.ProviderEventId, StringComparison.Ordinal) &&
               string.Equals(expected.ProviderEventType, persisted.ProviderEventType, StringComparison.Ordinal) &&
               string.Equals(expected.ProviderReference, persisted.ProviderReference, StringComparison.Ordinal) &&
               string.Equals(expected.ProviderSessionId, persisted.ProviderSessionId, StringComparison.Ordinal) &&
               expected.PaymentAttemptId == persisted.PaymentAttemptId &&
               string.Equals(expected.HeadersSha256, persisted.HeadersSha256, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(expected.PayloadSha256, persisted.PayloadSha256, StringComparison.OrdinalIgnoreCase) &&
               expected.IsAuthentic == persisted.IsAuthentic;
    }

    /// <summary>
    /// Resolves a monotonic session transition and rejects terminal regression or reference
    /// replacement, except for the one-time replacement of a provisional merchant order ref.
    /// </summary>
    public static ProviderSessionOutcomeTransition ResolveSessionTransition(
        string currentStatus,
        string? currentProviderReference,
        string incomingStatus,
        string? incomingProviderReference,
        string providerSessionRef)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerSessionRef);

        var normalizedCurrentStatus = NormalizePersistedStatus(currentStatus);
        var normalizedIncomingStatus = NormalizeIncomingStatus(incomingStatus);
        var currentReference = NormalizeReference(currentProviderReference);
        var incomingReference = NormalizeReference(incomingProviderReference);

        if (IsTerminal(normalizedCurrentStatus) &&
            !string.Equals(normalizedCurrentStatus, normalizedIncomingStatus, StringComparison.Ordinal))
        {
            throw new ProviderSessionOutcomeConflictException(providerSessionRef);
        }

        string? resolvedReference;
        if (currentReference is null || incomingReference is null ||
            string.Equals(currentReference, incomingReference, StringComparison.Ordinal))
        {
            resolvedReference = incomingReference ?? currentReference;
        }
        else if (!IsTerminal(normalizedCurrentStatus) && IsMerchantOrderReference(currentReference))
        {
            // AUB create can only return the merchant order reference initially. A later
            // verified provider response may bind the actual provider transaction id once.
            resolvedReference = incomingReference;
        }
        else
        {
            throw new ProviderSessionOutcomeConflictException(providerSessionRef);
        }

        var isNoOp =
            string.Equals(normalizedCurrentStatus, normalizedIncomingStatus, StringComparison.Ordinal) &&
            string.Equals(currentReference, resolvedReference, StringComparison.Ordinal);

        return new ProviderSessionOutcomeTransition(
            normalizedIncomingStatus,
            resolvedReference,
            isNoOp);
    }

    private static string NormalizePersistedStatus(string status) =>
        status?.Trim().ToUpperInvariant() switch
        {
            "CREATED" => "CREATED",
            "ACTIVE" => "ACTIVE",
            "PENDING" => "PENDING",
            "PAID" => "PAID",
            "FAILED" => "FAILED",
            "EXPIRED" => "EXPIRED",
            "CANCELLED" => "CANCELLED",
            "UNKNOWN" => "UNKNOWN",
            _ => throw new ArgumentException("Persisted provider session status is not supported.", nameof(status))
        };

    private static string NormalizeIncomingStatus(string status) =>
        status?.Trim().ToUpperInvariant() switch
        {
            "CREATED" => "CREATED",
            "ACTIVE" => "ACTIVE",
            "HANDOFF_READY" or "PENDING_PROVIDER" or "PENDINGPROVIDER" or
                "AWAITING_CUSTOMER_ACTION" or "AWAITINGCUSTOMERACTION" or "PENDING" => "PENDING",
            "SUCCESS" or "SUCCEEDED" or "PAID" or "CONFIRMED" => "PAID",
            "FAILED" => "FAILED",
            "EXPIRED" => "EXPIRED",
            "CANCELLED" => "CANCELLED",
            _ => throw new ArgumentException("Incoming provider session outcome status is not supported.", nameof(status))
        };

    private static bool IsTerminal(string status) =>
        status is "PAID" or "FAILED" or "EXPIRED" or "CANCELLED";

    private static string? NormalizeReference(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    private static bool IsMerchantOrderReference(string value)
    {
        if (value.Length is < 5 or > 32 || !value.StartsWith("EP", StringComparison.Ordinal))
        {
            return false;
        }

        for (var index = 2; index < value.Length; index++)
        {
            if (!char.IsAsciiLetterOrDigit(value[index]) && value[index] != '_')
            {
                return false;
            }
        }

        return true;
    }
}
