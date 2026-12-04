using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Providers;
using ExitPass.PaymentOrchestrator.Contracts.Payments;
using ExitPass.PaymentOrchestrator.Contracts.Providers;
using ExitPass.PaymentOrchestrator.Contracts.Routing;
using Microsoft.Extensions.Options;

namespace ExitPass.PaymentOrchestrator.Infrastructure.Providers.AubQrph;

/// <summary>
/// Isolates AUB merchant-presented QR behavior behind the Payment Orchestrator provider boundary.
/// </summary>
/// <remarks>
/// BRD v1.2 Reference: Sections 9.9, 9.10, 9.13, and 12.
/// SDD v1.2 Reference: Sections 4.2.7, 10.5.1, 10.5.2, 10.5.3, and 10.7.
/// Authority Boundary: The adapter authenticates provider evidence but does not create Central PMS payment finality.
/// </remarks>
public sealed class AubQrphPaymentAdapter : IPaymentProviderAdapter, IProviderStatusQueryAdapter
{
    public const string MerchantOrderReferenceMetadataKey = "merchant_order_reference";

    public const string MerchantProfileCodeMetadataKey = "merchant_profile_code";

    public const string MerchantIdMetadataKey = "merchant_id";

    public const string ProviderEnvironmentMetadataKey = "provider_environment";

    private readonly AubQrphClient _client;
    private readonly AubQrphOptions _options;
    private readonly AubQrphXmlCodec _xmlCodec;
    private readonly AubQrphRsaSignatureService _signatureService;
    private readonly TimeProvider _timeProvider;

    public AubQrphPaymentAdapter(
        AubQrphClient client,
        IOptions<AubQrphOptions> options,
        AubQrphXmlCodec xmlCodec,
        AubQrphRsaSignatureService signatureService,
        TimeProvider? timeProvider = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _xmlCodec = xmlCodec ?? throw new ArgumentNullException(nameof(xmlCodec));
        _signatureService = signatureService ?? throw new ArgumentNullException(nameof(signatureService));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string ProviderCode => ExitPass.PaymentOrchestrator.Contracts.Providers.ProviderCode.Aub;

    public string ProviderProduct => _options.ProviderProductCode;

    public async Task<CreateProviderPaymentSessionResult> CreatePaymentSessionAsync(
        CreateProviderPaymentSessionCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        try
        {
            if (!string.Equals(command.PaymentMethod, PaymentMethodCode.QrPh, StringComparison.OrdinalIgnoreCase))
            {
                throw new AubQrphProtocolException("AUB_QRPH_UNSUPPORTED_PAYMENT_METHOD", "AUB QRPh supports only the QRPH payment method.");
            }

            if (!string.Equals(command.Currency, "PHP", StringComparison.OrdinalIgnoreCase))
            {
                throw new AubQrphProtocolException("AUB_QRPH_UNSUPPORTED_CURRENCY", "AUB QRPh requires PHP currency.");
            }

            var merchantOrderReference = ResolveMerchantOrderReference(command);
            RequireMetadataMatch(command.Metadata, MerchantProfileCodeMetadataKey, _options.MerchantProfile);
            RequireMetadataMatch(command.Metadata, MerchantIdMetadataKey, _options.MerchantId);
            RequireMetadataMatch(command.Metadata, ProviderEnvironmentMetadataKey, _options.Environment);
            var response = await _client.CreateAsync(
                new AubQrphCreateRequest(
                    merchantOrderReference,
                    command.Description,
                    command.AmountMinor,
                    command.PaymentAttemptId.ToString("D"),
                    _timeProvider.GetUtcNow().AddMinutes(_options.QrExpiryMinutes)),
                cancellationToken);

            var handoff = new ProviderHandoffDto(
                Type: ProviderHandoffType.QrDisplay,
                RedirectUrl: null,
                HttpMethod: null,
                FormFields: null,
                QrPayload: response.QrPayload,
                QrImageBase64: null,
                ExpiresAtUtc: response.ExpiresAtUtc,
                QrImageUrl: response.QrImageUrl);

            return new CreateProviderPaymentSessionResult(
                response.InvoiceId,
                response.TransactionId,
                "PENDING_PROVIDER",
                handoff,
                response.ExpiresAtUtc,
                JsonSerializer.Serialize(response.Fields));
        }
        catch (AubQrphProtocolException exception)
        {
            var diagnostic = exception.Diagnostic;
            throw new ProviderPaymentInitiationException(
                "AUB_QRPH_INITIATION_FAILED",
                SafeInitiationFailureMessage(exception.Classification),
                MapInitiationFailureClassification(exception.Classification),
                providerDiagnosticCode: exception.Code,
                providerFailureStage: diagnostic?.FailureStage ?? "CREATE",
                providerHttpStatusCode: diagnostic?.HttpStatusCode,
                providerOperation: diagnostic?.Operation ?? AubQrphClient.CreateService,
                observedAtUtc: diagnostic?.ObservedAtUtc,
                providerStatus: diagnostic?.Status,
                providerMessage: diagnostic?.Message,
                providerResultCode: diagnostic?.ResultCode,
                providerErrorCode: diagnostic?.ErrorCode,
                providerErrorMessage: diagnostic?.ErrorMessage,
                providerSignatureState: diagnostic is null ? null : ToEvidenceSignatureState(diagnostic.SignatureState),
                providerTextVerification: diagnostic?.ProviderTextVerification);
        }
    }

    public async Task<ProviderStatusQueryResult> QueryProviderSessionStatusAsync(
        ProviderStatusQueryCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (string.IsNullOrWhiteSpace(command.MerchantOrderReference))
        {
            return StatusFailure(command, "AUB_QRPH_STATUS_MISSING_ORDER", "AUB QRPh persisted merchant order reference is required.", retryable: false);
        }

        AubQrphStatusEvidence response;
        try
        {
            if (string.IsNullOrWhiteSpace(command.ProviderSessionId))
            {
                var generic = await _client.QueryByMerchantOrderAsync(
                    new AubQrphMerchantOrderQueryRequest(
                        command.MerchantOrderReference,
                        command.ProviderReference),
                    cancellationToken);
                response = new AubQrphStatusEvidence(
                    ProviderSessionId: string.Empty,
                    generic.OutTradeNo,
                    generic.TransactionId,
                    generic.SourceStatus,
                    generic.PaymentCompleted,
                    generic.TotalFee,
                    generic.Currency,
                    generic.CompletedAtUtc);
            }
            else
            {
                var specific = await _client.QueryAsync(
                    new AubQrphQueryRequest(
                        command.ProviderSessionId,
                        command.MerchantOrderReference,
                        command.ProviderReference),
                    cancellationToken);
                response = new AubQrphStatusEvidence(
                    specific.InvoiceId,
                    specific.OutTradeNo,
                    specific.TransactionId,
                    specific.PaymentCompleted ? "SUCCESS" : "PENDING",
                    specific.PaymentCompleted,
                    specific.TotalFee,
                    specific.Currency,
                    specific.CompletedAtUtc);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return StatusFailure(command, "AUB_QRPH_STATUS_TIMEOUT", "AUB QRPh inquiry timed out.", retryable: true);
        }
        catch (AubQrphProtocolException ex)
        {
            return StatusFailure(
                command,
                ex.Code,
                ex.Message,
                retryable: ex.Classification == AubQrphFailureClassification.DispatchUncertain,
                diagnostics: CreateSafeDiagnostics(ex.Diagnostic));
        }

        if (response.PaymentCompleted &&
            command.ExpectedAmountMinor is not null &&
            response.TotalFee != command.ExpectedAmountMinor)
        {
            return StatusFailure(command, "AUB_QRPH_STATUS_AMOUNT_MISMATCH", "AUB QRPh amount did not match the expected amount.", retryable: false);
        }

        if (response.PaymentCompleted &&
            !string.IsNullOrWhiteSpace(command.ExpectedCurrencyCode) &&
            !string.Equals(command.ExpectedCurrencyCode, response.Currency, StringComparison.OrdinalIgnoreCase))
        {
            return StatusFailure(command, "AUB_QRPH_STATUS_CURRENCY_MISMATCH", "AUB QRPh currency did not match the expected currency.", retryable: false);
        }

        var paid = response.PaymentCompleted;
        if (paid && string.IsNullOrWhiteSpace(response.TransactionId))
        {
            return StatusFailure(command, "AUB_QRPH_STATUS_MISSING_TRANSACTION", "AUB QRPh paid evidence did not include a transaction identifier.", retryable: false);
        }

        return new ProviderStatusQueryResult(
            ProviderCode,
            ProviderProduct,
            response.ProviderSessionId,
            response.TransactionId,
            response.SourceStatus,
            paid ? CanonicalPaymentOutcomeStatus.Succeeded : CanonicalPaymentOutcomeStatus.PendingProvider,
            IsTerminal: paid,
            IsSuccess: paid,
            Retryable: !paid,
            ReportableToCentralPms: paid,
            response.TotalFee,
            response.Currency,
            response.CompletedAtUtc,
            command.CorrelationId,
            null,
            null,
            CreateSafeDiagnostics(response));
    }

    public Task<ProviderWebhookVerificationResult> VerifyWebhookAsync(
        ProviderWebhookRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!_options.Enabled)
        {
            return Task.FromResult(Rejected("AUB_QRPH_DISABLED"));
        }

        if (string.IsNullOrWhiteSpace(request.RawBody))
        {
            return Task.FromResult(Rejected("AUB_QRPH_NOTIFICATION_EMPTY"));
        }

        try
        {
            var fields = _xmlCodec.Parse(request.RawBody).Fields;
            if (!fields.TryGetValue("sign", out var signature) ||
                !_signatureService.Verify(fields.Select(pair =>
                    new KeyValuePair<string, string?>(pair.Key, pair.Value)), signature))
            {
                return Task.FromResult(Rejected("AUB_QRPH_NOTIFICATION_INVALID_SIGNATURE"));
            }

            if ((fields.TryGetValue("sign_type", out var signType) &&
                 !string.Equals(signType, AubQrphClient.SignType, StringComparison.Ordinal)) ||
                string.IsNullOrWhiteSpace(Required(fields, "nonce_str")) ||
                (fields.TryGetValue("version", out var version) &&
                 !string.Equals(version, "2.0", StringComparison.Ordinal)) ||
                (fields.TryGetValue("charset", out var charset) &&
                 !string.Equals(charset, "UTF-8", StringComparison.Ordinal)))
            {
                return Task.FromResult(Rejected("AUB_QRPH_NOTIFICATION_PROTOCOL_IDENTITY_MISMATCH"));
            }

            if (!Matches(fields, "mch_id", _options.MerchantId)) return Task.FromResult(Rejected("AUB_QRPH_NOTIFICATION_MERCHANT_MISMATCH"));
            if (!Matches(fields, "status", "0") || !Matches(fields, "result_code", "0")) return Task.FromResult(Rejected("AUB_QRPH_NOTIFICATION_PROTOCOL_REJECTED"));
            if (!Matches(fields, "trade_type", AubQrphClient.CreateService)) return Task.FromResult(Rejected("AUB_QRPH_NOTIFICATION_PRODUCT_MISMATCH"));

            var invoiceId = Required(fields, "invoice_id");
            var transactionId = Required(fields, "transaction_id");
            var outTradeNo = Required(fields, "out_trade_no");
            if (!IsValidMerchantOrderReference(outTradeNo))
            {
                return Task.FromResult(Rejected("AUB_QRPH_NOTIFICATION_INVALID_ORDER"));
            }

            var attach = fields.TryGetValue("attach", out var suppliedAttach)
                ? suppliedAttach
                : null;
            var amount = ParseRequiredAmount(fields, "total_fee");
            var currency = Required(fields, "fee_type");
            if (!string.Equals(currency, "PHP", StringComparison.Ordinal))
            {
                return Task.FromResult(Rejected("AUB_QRPH_NOTIFICATION_INVALID_CURRENCY"));
            }

            var paymentAttemptId = Guid.Empty;
            if (!string.IsNullOrWhiteSpace(attach) &&
                (!Guid.TryParse(attach, out paymentAttemptId) || paymentAttemptId == Guid.Empty))
            {
                return Task.FromResult(Rejected("AUB_QRPH_NOTIFICATION_INVALID_ATTEMPT"));
            }

            var payResult = Required(fields, "pay_result");
            if (!int.TryParse(payResult, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedPayResult) || parsedPayResult < 0)
            {
                return Task.FromResult(Rejected("AUB_QRPH_NOTIFICATION_INVALID_PAYMENT_RESULT"));
            }

            var paid = parsedPayResult == 0;
            var occurredAtUtc = ParseRequiredProviderTime(fields);
            var attributes = fields
                .Where(pair => !string.Equals(pair.Key, "sign", StringComparison.Ordinal))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            // Preserve AUB's raw communication status while exposing the canonical provider
            // outcome consumed by the provider-neutral Central PMS reporting boundary.
            attributes["provider_status"] = paid ? "SUCCESS" : "FAILED";
            attributes["merchant_profile"] = _options.MerchantProfile;
            attributes["provider_environment"] = _options.Environment;
            attributes["provider_order_reference"] = outTradeNo;
            attributes["failure_classification"] = paid
                ? "NONE"
                : "PAYMENT_FAILED_ORDER_COLLECTIBILITY_UNRESOLVED";

            return Task.FromResult(new ProviderWebhookVerificationResult(
                IsAuthentic: true,
                EventId: BuildNotificationEventId(fields),
                EventType: "aub.qrph.notification",
                PaymentAttemptId: paymentAttemptId,
                ProviderReference: transactionId,
                ProviderSessionId: invoiceId,
                CanonicalStatus: paid ? CanonicalPaymentOutcomeStatus.Succeeded : CanonicalPaymentOutcomeStatus.PendingProvider,
                OccurredAtUtc: occurredAtUtc,
                AmountMinor: amount,
                Currency: currency,
                IsTerminal: paid,
                IsSuccess: paid,
                RawAttributes: attributes));
        }
        catch (AubQrphProtocolException ex)
        {
            return Task.FromResult(Rejected(ex.Code));
        }
        catch (FormatException)
        {
            return Task.FromResult(Rejected("AUB_QRPH_NOTIFICATION_INVALID_FIELD"));
        }
    }

    private static string ResolveMerchantOrderReference(CreateProviderPaymentSessionCommand command)
    {
        if (command.Metadata.TryGetValue(MerchantOrderReferenceMetadataKey, out var persisted) &&
            !string.IsNullOrWhiteSpace(persisted))
        {
            return persisted;
        }

        throw new AubQrphProtocolException(
            "AUB_QRPH_MERCHANT_ORDER_NOT_RESERVED",
            "AUB QRPh merchant order reference must be durably reserved before provider dispatch.");
    }

    private static void RequireMetadataMatch(
        IReadOnlyDictionary<string, string> metadata,
        string key,
        string configuredValue)
    {
        if (!metadata.TryGetValue(key, out var persistedValue) ||
            string.IsNullOrWhiteSpace(persistedValue))
        {
            throw new AubQrphProtocolException(
                "AUB_QRPH_PERSISTED_BINDING_MISSING",
                $"AUB QRPh persisted binding '{key}' is required before provider dispatch.");
        }

        if (!string.Equals(persistedValue, configuredValue, StringComparison.Ordinal))
        {
            throw new AubQrphProtocolException(
                "AUB_QRPH_PERSISTED_BINDING_MISMATCH",
                $"AUB QRPh persisted binding '{key}' does not match the configured provider profile.");
        }
    }

    private static ProviderPaymentInitiationFailureClassification MapInitiationFailureClassification(
        AubQrphFailureClassification classification) => classification switch
        {
            AubQrphFailureClassification.ConclusivePreDispatchUnavailable =>
                ProviderPaymentInitiationFailureClassification.ConclusivePreDispatchUnavailable,
            AubQrphFailureClassification.DispatchUncertain =>
                ProviderPaymentInitiationFailureClassification.DispatchUncertain,
            AubQrphFailureClassification.VerifiedTerminalNonCollectible =>
                ProviderPaymentInitiationFailureClassification.VerifiedTerminalNonCollectible,
            _ => ProviderPaymentInitiationFailureClassification.SecurityOrConfiguration
        };

    private static string SafeInitiationFailureMessage(AubQrphFailureClassification classification) =>
        classification switch
        {
            AubQrphFailureClassification.DispatchUncertain =>
                "The AUB QRPh create result is uncertain and must be reconciled before another provider order is created.",
            AubQrphFailureClassification.ConclusivePreDispatchUnavailable =>
                "AUB QRPh was unavailable before a provider order could be dispatched.",
            AubQrphFailureClassification.VerifiedTerminalNonCollectible =>
                "AUB QRPh verified that the provider order cannot collect payment.",
            _ => "AUB QRPh rejected the create request or its configuration could not be verified."
        };

    private static string ToEvidenceSignatureState(AubQrphSignatureState state) => state switch
    {
        AubQrphSignatureState.NotEvaluated => "NOT_EVALUATED",
        AubQrphSignatureState.Missing => "MISSING",
        AubQrphSignatureState.Invalid => "INVALID",
        AubQrphSignatureState.Verified => "VERIFIED",
        _ => "NOT_EVALUATED"
    };

    private ProviderStatusQueryResult StatusFailure(
        ProviderStatusQueryCommand command,
        string code,
        string message,
        bool retryable,
        IReadOnlyDictionary<string, string>? diagnostics = null) => new(
            ProviderCode,
            ProviderProduct,
            command.ProviderSessionId?.Trim() ?? string.Empty,
            command.ProviderReference,
            null,
            CanonicalPaymentOutcomeStatus.PendingProvider,
            IsTerminal: false,
            IsSuccess: false,
            Retryable: retryable,
            ReportableToCentralPms: false,
            AmountMinor: null,
            CurrencyCode: null,
            ProviderObservedAtUtc: null,
            command.CorrelationId,
            code,
            message,
            diagnostics ?? new Dictionary<string, string>());

    private static IReadOnlyDictionary<string, string> CreateSafeDiagnostics(AubQrphResponseDiagnostic? diagnostic)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (diagnostic is null)
        {
            return result;
        }

        Add(result, "provider_http_status", diagnostic.HttpStatusCode?.ToString(CultureInfo.InvariantCulture));
        Add(result, "provider_operation", diagnostic.Operation);
        Add(result, "provider_failure_stage", diagnostic.FailureStage);
        Add(result, "provider_status", diagnostic.Status);
        Add(result, "provider_message", diagnostic.Message);
        Add(result, "provider_result_code", diagnostic.ResultCode);
        Add(result, "provider_error_code", diagnostic.ErrorCode);
        Add(result, "provider_error_message", diagnostic.ErrorMessage);
        Add(result, "provider_signature_state", ToEvidenceSignatureState(diagnostic.SignatureState));
        Add(result, "provider_text_verification", diagnostic.ProviderTextVerification);
        Add(result, "provider_diagnostic_code", diagnostic.InternalDiagnosticCode);
        Add(result, "observed_at_utc", diagnostic.ObservedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        return result;
    }

    private static void Add(IDictionary<string, string> diagnostics, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            diagnostics[name] = value;
        }
    }

    private static IReadOnlyDictionary<string, string> CreateSafeDiagnostics(AubQrphStatusEvidence response)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(response.ProviderSessionId)) result["invoice_id"] = response.ProviderSessionId;
        if (!string.IsNullOrWhiteSpace(response.OutTradeNo)) result["out_trade_no"] = response.OutTradeNo;
        if (!string.IsNullOrWhiteSpace(response.TransactionId)) result["transaction_id"] = response.TransactionId;
        return result;
    }

    private static ProviderWebhookVerificationResult Rejected(string code) => new(
        false,
        code,
        string.Empty,
        Guid.Empty,
        string.Empty,
        string.Empty,
        CanonicalPaymentOutcomeStatus.PendingProvider,
        DateTimeOffset.UnixEpoch,
        0,
        "PHP",
        false,
        false,
        new Dictionary<string, string>(StringComparer.Ordinal) { ["rejection_code"] = code });

    private static bool Matches(IReadOnlyDictionary<string, string> fields, string name, string expected) =>
        fields.TryGetValue(name, out var value) && string.Equals(value, expected, StringComparison.Ordinal);

    private static string BuildNotificationEventId(IReadOnlyDictionary<string, string> fields)
    {
        var canonical = AubQrphCanonicalizer.Canonicalize(
            fields.Select(pair => new KeyValuePair<string, string?>(pair.Key, pair.Value)));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static string Required(IReadOnlyDictionary<string, string> fields, string name)
    {
        if (!fields.TryGetValue(name, out var value) || string.IsNullOrWhiteSpace(value))
        {
            throw new AubQrphProtocolException("AUB_QRPH_NOTIFICATION_MISSING_FIELD", $"AUB QRPh notification field '{name}' is required.");
        }

        return value;
    }

    private static long ParseRequiredAmount(IReadOnlyDictionary<string, string> fields, string name)
    {
        var value = Required(fields, name);
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
        {
            throw new AubQrphProtocolException("AUB_QRPH_NOTIFICATION_INVALID_AMOUNT", "AUB QRPh notification amount is invalid.");
        }

        return amount;
    }

    private static bool IsValidMerchantOrderReference(string value) =>
        value.Length is >= 5 and <= 32 &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');

    private static DateTimeOffset ParseRequiredProviderTime(IReadOnlyDictionary<string, string> fields)
    {
        var value = Required(fields, "time_end");
        if (!DateTime.TryParseExact(value, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            throw new AubQrphProtocolException(
                "AUB_QRPH_NOTIFICATION_INVALID_TIME_END",
                "AUB QRPh notification time_end is invalid.");
        }

        return new DateTimeOffset(DateTime.SpecifyKind(parsed, DateTimeKind.Unspecified), TimeSpan.FromHours(8)).ToUniversalTime();
    }

    private sealed record AubQrphStatusEvidence(
        string ProviderSessionId,
        string? OutTradeNo,
        string? TransactionId,
        string SourceStatus,
        bool PaymentCompleted,
        long? TotalFee,
        string? Currency,
        DateTimeOffset? CompletedAtUtc);
}
