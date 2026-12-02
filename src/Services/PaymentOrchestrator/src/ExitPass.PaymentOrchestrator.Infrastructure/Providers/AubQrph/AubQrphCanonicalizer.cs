namespace ExitPass.PaymentOrchestrator.Infrastructure.Providers.AubQrph;

/// <summary>
/// Builds the exact AUB RSA_1_256 canonical parameter string.
/// </summary>
/// <remarks>
/// BRD v1.2 Reference: Section 12 - Payment Orchestration.
/// SDD v1.2 Reference: Section 10.5.1 - Initiate Provider Payment and Section 10.5.2 - Payment Provider Webhook.
/// Authority Boundary: Provider authentication is performed by Payment Orchestrator before evidence crosses into Central PMS.
/// </remarks>
public static class AubQrphCanonicalizer
{
    /// <summary>
    /// Sorts all non-empty fields except <c>sign</c> by ordinal ASCII field name and joins their original values.
    /// </summary>
    /// <param name="fields">The complete provider parameter set.</param>
    /// <returns>The canonical parameter string to sign or verify.</returns>
    public static string Canonicalize(IEnumerable<KeyValuePair<string, string?>> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);

        return string.Join(
            "&",
            fields
                .Where(pair =>
                    !string.Equals(pair.Key, "sign", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrEmpty(pair.Value))
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => $"{pair.Key}={pair.Value}"));
    }
}
