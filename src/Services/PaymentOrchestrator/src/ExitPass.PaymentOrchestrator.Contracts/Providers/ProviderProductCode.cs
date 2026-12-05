namespace ExitPass.PaymentOrchestrator.Contracts.Providers;

/// <summary>
/// Defines supported provider product codes for the current Payment Orchestrator slice.
///
/// BRD:
/// - 12 Payment Orchestration
///
/// SDD:
/// - 10.5.1 Initiate Provider Payment
///
/// Invariants Enforced:
/// - Provider behavior must be selected by explicit product code.
/// </summary>
public static class ProviderProductCode
{
    private const string LegacyAubQrPhDevelopment = "AUB_QRPH_DEV";

    /// <summary>
    /// PayMongo Checkout Session product code.
    /// </summary>
    public const string PayMongoCheckoutSession = "PAYMONGO_CHECKOUT_SESSION";

    /// <summary>
    /// PayMongo QR Ph product code.
    /// </summary>
    public const string PayMongoQrPh = "PAYMONGO_QRPH";

    /// <summary>
    /// AUB Card Cashier product code.
    /// </summary>
    public const string AubCardCashier = "AUB_CARD_CASHIER";

    /// <summary>
    /// AUB merchant-presented QRPh product and canonical payment-rail code for every environment.
    /// </summary>
    public const string AubQrPh = "AUB_QRPH";

    /// <summary>
    /// Determines whether a persisted product value identifies the canonical AUB QRPh
    /// product or the supported legacy development value. The legacy value is accepted
    /// only when recovering an existing binding; new provider registrations and requests
    /// must use <see cref="AubQrPh"/>.
    /// </summary>
    public static bool IsPersistedAubQrPh(string? value) =>
        string.Equals(value, AubQrPh, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, LegacyAubQrPhDevelopment, StringComparison.OrdinalIgnoreCase);

}
