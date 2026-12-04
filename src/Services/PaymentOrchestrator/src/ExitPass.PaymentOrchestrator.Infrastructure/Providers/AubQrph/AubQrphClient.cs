using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace ExitPass.PaymentOrchestrator.Infrastructure.Providers.AubQrph;

/// <summary>
/// Thin XML client for AUB merchant-presented QR creation and inquiry.
/// </summary>
/// <remarks>
/// BRD v1.2 Reference: Sections 9.9, 9.10, 9.13, and 12.
/// SDD v1.2 Reference: Sections 10.5.1, 10.5.3, and 10.7.
/// Authority Boundary: Protocol success is not payment finality; every provider response is countersignature-verified.
/// </remarks>
public sealed class AubQrphClient
{
    public const string CreateService = "pay.instapay.native.v2";
    public const string QueryService = "pay.instapay.query";
    public const string MerchantOrderQueryService = "unified.trade.query";
    public const string SignType = "RSA_1_256";

    private const int MaximumResponseBytes = 524_288;
    private static readonly TimeSpan ManilaOffset = TimeSpan.FromHours(8);

    private readonly HttpClient _httpClient;
    private readonly AubQrphOptions _options;
    private readonly AubQrphRsaSignatureService _signatureService;
    private readonly AubQrphXmlCodec _xmlCodec;

    public AubQrphClient(
        HttpClient httpClient,
        IOptions<AubQrphOptions> options,
        AubQrphRsaSignatureService signatureService,
        AubQrphXmlCodec xmlCodec)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _signatureService = signatureService ?? throw new ArgumentNullException(nameof(signatureService));
        _xmlCodec = xmlCodec ?? throw new ArgumentNullException(nameof(xmlCodec));
    }

    /// <summary>
    /// Creates a signed AUB QRPh order and returns only countersignature-verified response fields.
    /// </summary>
    public async Task<AubQrphCreateResponse> CreateAsync(
        AubQrphCreateRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateOptions();
        ValidateOutTradeNo(request.OutTradeNo);
        if (request.TotalFee <= 0) throw new ArgumentOutOfRangeException(nameof(request), "AUB QRPh total fee must be positive.");
        if (string.IsNullOrWhiteSpace(request.Body)) throw new ArgumentException("AUB QRPh body is required.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.Attach)) throw new ArgumentException("AUB QRPh attach correlation is required.", nameof(request));

        var fields = CreateCommonFields(CreateService, request.Nonce);
        fields["out_trade_no"] = request.OutTradeNo;
        fields["body"] = request.Body;
        fields["total_fee"] = request.TotalFee.ToString(CultureInfo.InvariantCulture);
        fields["mch_create_ip"] = _options.MerchantCreateIp;
        fields["notify_url"] = _options.NotificationUrl;
        fields["attach"] = request.Attach;
        fields["expiration_date"] = FormatManilaTimestamp(request.ExpirationUtc);

        var signedResponse = await SendSignedAsync(fields, isCreateOperation: true, cancellationToken);
        var responseFields = signedResponse.Fields;
        try
        {
            RequireResponseIdentity(responseFields);
            RequireProtocolSuccess(responseFields);
            RequireMerchant(responseFields);
            var invoiceId = RequireOne(
                responseFields,
                AubQrphFailureClassification.DispatchUncertain,
                "invoiceId",
                "invoice_id");
            var qrPayload = RequireOne(
                responseFields,
                AubQrphFailureClassification.DispatchUncertain,
                "code_url");
            var qrImageUrl = RequireOne(
                responseFields,
                AubQrphFailureClassification.DispatchUncertain,
                "code_img_url");
            var expirationText = RequireOne(
                responseFields,
                AubQrphFailureClassification.DispatchUncertain,
                "expiration_date");
            var expirationUtc = ParseManilaTimestamp(expirationText);
            if (expirationUtc is null)
            {
                throw new AubQrphProtocolException(
                    "AUB_QRPH_INVALID_EXPIRATION",
                    "AUB QRPh create response contained an invalid expiration timestamp.",
                    AubQrphFailureClassification.DispatchUncertain);
            }
            var outTradeNo = GetOptional(responseFields, "out_trade_no") ?? request.OutTradeNo;
            if (!string.Equals(outTradeNo, request.OutTradeNo, StringComparison.Ordinal))
            {
                throw new AubQrphProtocolException("AUB_QRPH_ORDER_MISMATCH", "AUB QRPh create response order did not match the request.");
            }

            return new AubQrphCreateResponse(
                invoiceId,
                outTradeNo,
                GetOptional(responseFields, "transaction_id"),
                qrPayload,
                qrImageUrl,
                expirationUtc,
                responseFields);
        }
        catch (AubQrphProtocolException exception) when (exception.Diagnostic is null)
        {
            throw exception.WithDiagnostic(signedResponse.Diagnostic with
            {
                FailureStage = "CREATE_RESPONSE_VALIDATION"
            });
        }
    }

    /// <summary>
    /// Queries an existing AUB QRPh order by its known invoice identity and optional merchant/provider references.
    /// </summary>
    public async Task<AubQrphQueryResponse> QueryAsync(
        AubQrphQueryRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateOptions();
        if (string.IsNullOrWhiteSpace(request.InvoiceId))
        {
            throw new ArgumentException("AUB QRPh invoice id is required for the verified query contract.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.OutTradeNo) && string.IsNullOrWhiteSpace(request.TransactionId))
        {
            throw new ArgumentException("AUB QRPh inquiry requires the merchant order or provider transaction reference in addition to invoice id.", nameof(request));
        }

        var fields = CreateCommonFields(QueryService, request.Nonce);
        fields["invoice_id"] = request.InvoiceId;
        if (!string.IsNullOrWhiteSpace(request.OutTradeNo)) fields["out_trade_no"] = request.OutTradeNo;
        if (!string.IsNullOrWhiteSpace(request.TransactionId)) fields["transaction_id"] = request.TransactionId;

        var signedResponse = await SendSignedAsync(fields, isCreateOperation: false, cancellationToken);
        var responseFields = signedResponse.Fields;
        try
        {
            RequireResponseIdentity(responseFields);
            RequireProtocolSuccess(responseFields);
            RequireMerchant(responseFields);
            if (!string.Equals(RequireOne(responseFields, "trade_type"), CreateService, StringComparison.Ordinal))
            {
                throw new AubQrphProtocolException("AUB_QRPH_PRODUCT_MISMATCH", "AUB QRPh query response product did not match the requested product.");
            }

            var invoiceId = RequireOne(responseFields, "invoice_id", "invoiceId");
            if (!string.Equals(invoiceId, request.InvoiceId, StringComparison.Ordinal))
            {
                throw new AubQrphProtocolException("AUB_QRPH_INVOICE_MISMATCH", "AUB QRPh query response invoice did not match the request.");
            }

            var outTradeNo = GetOptional(responseFields, "out_trade_no");
            if (!string.IsNullOrWhiteSpace(request.OutTradeNo) &&
                !string.Equals(outTradeNo, request.OutTradeNo, StringComparison.Ordinal))
            {
                throw new AubQrphProtocolException("AUB_QRPH_ORDER_MISMATCH", "AUB QRPh query response order did not match the expected order.");
            }

            var transactionId = RequireOne(responseFields, "transaction_id");
            if (!string.IsNullOrWhiteSpace(request.TransactionId) &&
                !string.Equals(transactionId, request.TransactionId, StringComparison.Ordinal))
            {
                throw new AubQrphProtocolException("AUB_QRPH_TRANSACTION_MISMATCH", "AUB QRPh query response transaction did not match the expected transaction.");
            }

            var totalFee = ParseInt64(RequireOne(responseFields, "total_fee"));
            var completedAt = ParseManilaTimestamp(RequireOne(responseFields, "time_end"));
            if (totalFee is null || completedAt is null)
            {
                throw new AubQrphProtocolException("AUB_QRPH_INVALID_PAYMENT_EVIDENCE", "AUB QRPh query response did not contain valid payment evidence.");
            }

            // AUB documents fee_type as optional for the specific Instapay inquiry as well.
            // This integration is explicitly PHP-only; omission therefore uses the persisted
            // product currency, while any explicit non-PHP value remains a hard mismatch.
            var currency = GetOptional(responseFields, "fee_type") ?? "PHP";
            if (!string.Equals(currency, "PHP", StringComparison.Ordinal))
            {
                throw new AubQrphProtocolException(
                    "AUB_QRPH_STATUS_CURRENCY_MISMATCH",
                    "AUB QRPh query currency did not match the configured QRPh currency.");
            }

            return new AubQrphQueryResponse(
                invoiceId,
                outTradeNo,
                transactionId,
                PaymentCompleted: true,
                totalFee,
                currency,
                completedAt,
                responseFields);
        }
        catch (AubQrphProtocolException exception) when (exception.Diagnostic is null)
        {
            throw exception.WithDiagnostic(signedResponse.Diagnostic with
            {
                FailureStage = "INQUIRY_RESPONSE_VALIDATION"
            });
        }
    }

    /// <summary>
    /// Uses AUB's documented generic merchant-order inquiry to reconcile a create whose
    /// response was lost before an invoice id/QR handoff could be persisted. This operation
    /// can prove a paid outcome, but cannot reconstruct the missing QR handoff.
    /// </summary>
    public async Task<AubQrphMerchantOrderQueryResponse> QueryByMerchantOrderAsync(
        AubQrphMerchantOrderQueryRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateOptions();
        ValidateOutTradeNo(request.OutTradeNo);

        var fields = CreateCommonFields(MerchantOrderQueryService, request.Nonce);
        fields["out_trade_no"] = request.OutTradeNo;
        if (!string.IsNullOrWhiteSpace(request.TransactionId))
        {
            fields["transaction_id"] = request.TransactionId;
        }

        var signedResponse = await SendSignedAsync(fields, isCreateOperation: false, cancellationToken);
        var responseFields = signedResponse.Fields;
        try
        {
            RequireResponseIdentity(responseFields);
            var communicationStatus = RequireOne(responseFields, "status");
            if (!string.Equals(communicationStatus, "0", StringComparison.Ordinal))
            {
                throw new AubQrphProtocolException(
                    "AUB_QRPH_RECONCILIATION_COMMUNICATION_FAILED",
                    "AUB merchant-order inquiry did not establish a provider result.",
                    AubQrphFailureClassification.DispatchUncertain);
            }

            RequireMerchant(responseFields);
            var resultCode = RequireOne(responseFields, "result_code");
            if (!string.Equals(resultCode, "0", StringComparison.Ordinal))
            {
                return new AubQrphMerchantOrderQueryResponse(
                    request.OutTradeNo,
                    TransactionId: null,
                    SourceStatus: $"RESULT_{resultCode}",
                    PaymentCompleted: false,
                    TotalFee: null,
                    Currency: null,
                    CompletedAtUtc: null,
                    responseFields);
            }

            // The generic-query table omits invoice_id and cannot recover the QR handoff. The
            // accompanying contract conditions payment fields on trade_state=SUCCESS, so absent
            // or non-success trade_state remains reconciliation-required rather than finality.
            var tradeState = GetOptional(responseFields, "trade_state");
            if (!string.Equals(tradeState, "SUCCESS", StringComparison.Ordinal))
            {
                return new AubQrphMerchantOrderQueryResponse(
                    request.OutTradeNo,
                    TransactionId: null,
                    SourceStatus: tradeState ?? "RECONCILIATION_REQUIRED",
                    PaymentCompleted: false,
                    TotalFee: null,
                    Currency: null,
                    CompletedAtUtc: null,
                    responseFields);
            }

            if (!string.Equals(RequireOne(responseFields, "trade_type"), CreateService, StringComparison.Ordinal))
            {
                throw new AubQrphProtocolException(
                    "AUB_QRPH_PRODUCT_MISMATCH",
                    "AUB merchant-order inquiry paid evidence did not match the QRPh product.");
            }

            var outTradeNo = RequireOne(responseFields, "out_trade_no");
            if (!string.Equals(outTradeNo, request.OutTradeNo, StringComparison.Ordinal))
            {
                throw new AubQrphProtocolException(
                    "AUB_QRPH_ORDER_MISMATCH",
                    "AUB merchant-order inquiry response did not match the persisted order.");
            }

            var transactionId = RequireOne(responseFields, "transaction_id");
            if (!string.IsNullOrWhiteSpace(request.TransactionId) &&
                !string.Equals(transactionId, request.TransactionId, StringComparison.Ordinal))
            {
                throw new AubQrphProtocolException(
                    "AUB_QRPH_TRANSACTION_MISMATCH",
                    "AUB merchant-order inquiry transaction did not match the expected transaction.");
            }

            var totalFee = ParseInt64(RequireOne(responseFields, "total_fee"));
            // AUB documents fee_type as optional on the generic-query response. QRPh for
            // this integration is PHP-only, so an omitted signed field uses the product's
            // configured currency instead of turning otherwise valid paid evidence into an
            // unrecoverable protocol failure.
            var currency = GetOptional(responseFields, "fee_type") ?? "PHP";
            if (!string.Equals(currency, "PHP", StringComparison.Ordinal))
            {
                throw new AubQrphProtocolException(
                    "AUB_QRPH_STATUS_CURRENCY_MISMATCH",
                    "AUB merchant-order inquiry currency did not match the configured QRPh currency.");
            }
            var completedAt = ParseManilaTimestamp(RequireOne(responseFields, "time_end"));
            if (totalFee is null || totalFee <= 0 || completedAt is null)
            {
                throw new AubQrphProtocolException(
                    "AUB_QRPH_INVALID_PAYMENT_EVIDENCE",
                    "AUB merchant-order inquiry did not contain valid signed payment evidence.");
            }

            return new AubQrphMerchantOrderQueryResponse(
                outTradeNo,
                transactionId,
                tradeState!,
                PaymentCompleted: true,
                totalFee,
                currency,
                completedAt,
                responseFields);
        }
        catch (AubQrphProtocolException exception) when (exception.Diagnostic is null)
        {
            throw exception.WithDiagnostic(signedResponse.Diagnostic with
            {
                FailureStage = "INQUIRY_RESPONSE_VALIDATION"
            });
        }
    }

    private Dictionary<string, string?> CreateCommonFields(string service, string? nonce) => new(StringComparer.Ordinal)
    {
        ["service"] = service,
        ["version"] = "2.0",
        ["charset"] = "UTF-8",
        ["sign_type"] = SignType,
        ["mch_id"] = _options.MerchantId,
        ["nonce_str"] = string.IsNullOrWhiteSpace(nonce) ? GenerateNonce() : nonce
    };

    private async Task<AubQrphSignedResponse> SendSignedAsync(
        Dictionary<string, string?> fields,
        bool isCreateOperation,
        CancellationToken cancellationToken)
    {
        var operation = fields.TryGetValue("service", out var configuredService)
            ? configuredService
            : isCreateOperation ? CreateService : QueryService;
        var stagePrefix = isCreateOperation ? "CREATE" : "INQUIRY";
        fields["sign"] = _signatureService.Sign(fields);
        var xml = _xmlCodec.Serialize(fields);

        using var request = new HttpRequestMessage(HttpMethod.Post, _options.GatewayUrl);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xml"));
        request.Content = new StringContent(xml, Encoding.UTF8, "application/xml");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            var observedAtUtc = DateTimeOffset.UtcNow;
            throw new AubQrphProtocolException(
                "AUB_QRPH_DISPATCH_TIMEOUT",
                "AUB QRPh dispatch result is uncertain after a transport timeout.",
                AubQrphFailureClassification.DispatchUncertain,
                AubQrphResponseDiagnostic.Create(
                    null,
                    operation,
                    $"{stagePrefix}_TRANSPORT",
                    AubQrphSignatureState.NotEvaluated,
                    internalDiagnosticCode: "AUB_QRPH_DISPATCH_TIMEOUT",
                    observedAtUtc: observedAtUtc));
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.NameResolutionError)
        {
            var observedAtUtc = DateTimeOffset.UtcNow;
            throw new AubQrphProtocolException(
                isCreateOperation
                    ? "AUB_QRPH_NAME_RESOLUTION_FAILED"
                    : "AUB_QRPH_INQUIRY_NAME_RESOLUTION_FAILED",
                isCreateOperation
                    ? "AUB QRPh was unavailable before a provider order could be dispatched."
                    : "AUB QRPh inquiry could not reach the provider and remains eligible for reconciliation retry.",
                isCreateOperation
                    ? AubQrphFailureClassification.ConclusivePreDispatchUnavailable
                    : AubQrphFailureClassification.DispatchUncertain,
                AubQrphResponseDiagnostic.Create(
                    null,
                    operation,
                    $"{stagePrefix}_PRE_DISPATCH",
                    AubQrphSignatureState.NotEvaluated,
                    internalDiagnosticCode: isCreateOperation
                        ? "AUB_QRPH_NAME_RESOLUTION_FAILED"
                        : "AUB_QRPH_INQUIRY_NAME_RESOLUTION_FAILED",
                    observedAtUtc: observedAtUtc));
        }
        catch (HttpRequestException)
        {
            var observedAtUtc = DateTimeOffset.UtcNow;
            throw new AubQrphProtocolException(
                "AUB_QRPH_DISPATCH_TRANSPORT_FAILURE",
                "AUB QRPh dispatch result is uncertain after a transport failure.",
                AubQrphFailureClassification.DispatchUncertain,
                AubQrphResponseDiagnostic.Create(
                    null,
                    operation,
                    $"{stagePrefix}_TRANSPORT",
                    AubQrphSignatureState.NotEvaluated,
                    internalDiagnosticCode: "AUB_QRPH_DISPATCH_TRANSPORT_FAILURE",
                    observedAtUtc: observedAtUtc));
        }

        var responseObservedAtUtc = DateTimeOffset.UtcNow;
        using (response)
        {

            if (!response.IsSuccessStatusCode)
            {
                var classification = ClassifyHttpFailure(response.StatusCode);
                var diagnostic = await CaptureHttpErrorDiagnosticAsync(
                    response,
                    operation,
                    $"{stagePrefix}_HTTP_RESPONSE",
                    responseObservedAtUtc,
                    timeout.Token,
                    cancellationToken);
                var code = classification == AubQrphFailureClassification.SecurityOrConfiguration
                    ? "AUB_QRPH_HTTP_CONFIGURATION_REJECTED"
                    : "AUB_QRPH_DISPATCH_HTTP_FAILURE";
                throw new AubQrphProtocolException(
                    code,
                    classification == AubQrphFailureClassification.SecurityOrConfiguration
                        ? "AUB QRPh gateway rejected the request because of an authentication, endpoint, or request-configuration error."
                        : "AUB QRPh dispatch result is uncertain after an unsuccessful gateway response.",
                    classification,
                    diagnostic with { InternalDiagnosticCode = code });
            }

            string responseXml;
            try
            {
                responseXml = await ReadBoundedAsync(response.Content, timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new AubQrphProtocolException(
                    "AUB_QRPH_RESPONSE_TIMEOUT",
                    "AUB QRPh dispatch result is uncertain because the response body timed out.",
                    AubQrphFailureClassification.DispatchUncertain,
                    AubQrphResponseDiagnostic.Create(
                        (int)response.StatusCode,
                        operation,
                        $"{stagePrefix}_RESPONSE_BODY",
                        AubQrphSignatureState.NotEvaluated,
                        internalDiagnosticCode: "AUB_QRPH_RESPONSE_TIMEOUT",
                        observedAtUtc: responseObservedAtUtc));
            }
            catch (IOException)
            {
                throw new AubQrphProtocolException(
                    "AUB_QRPH_RESPONSE_READ_FAILURE",
                    "AUB QRPh dispatch result is uncertain because the response body could not be read.",
                    AubQrphFailureClassification.DispatchUncertain,
                    AubQrphResponseDiagnostic.Create(
                        (int)response.StatusCode,
                        operation,
                        $"{stagePrefix}_RESPONSE_BODY",
                        AubQrphSignatureState.NotEvaluated,
                        internalDiagnosticCode: "AUB_QRPH_RESPONSE_READ_FAILURE",
                        observedAtUtc: responseObservedAtUtc));
            }
            catch (AubQrphProtocolException exception) when (exception.Diagnostic is null)
            {
                throw exception.WithDiagnostic(AubQrphResponseDiagnostic.Create(
                    (int)response.StatusCode,
                    operation,
                    $"{stagePrefix}_RESPONSE_BODY",
                    AubQrphSignatureState.NotEvaluated,
                    internalDiagnosticCode: exception.Code,
                    observedAtUtc: responseObservedAtUtc));
            }

            AubQrphXmlMessage message;
            try
            {
                message = _xmlCodec.Parse(responseXml);
            }
            catch (AubQrphProtocolException ex)
            {
                throw new AubQrphProtocolException(
                    ex.Code,
                    "AUB QRPh dispatch result is uncertain because the provider response was malformed.",
                    AubQrphFailureClassification.DispatchUncertain,
                    AubQrphResponseDiagnostic.Create(
                        (int)response.StatusCode,
                        operation,
                        $"{stagePrefix}_RESPONSE_PARSE",
                        AubQrphSignatureState.NotEvaluated,
                        internalDiagnosticCode: ex.Code,
                        observedAtUtc: responseObservedAtUtc));
            }
            if (!message.Fields.TryGetValue("sign", out var signature) || string.IsNullOrWhiteSpace(signature))
            {
                throw new AubQrphProtocolException(
                    "AUB_QRPH_INVALID_SIGNATURE",
                    "AUB QRPh response signature verification failed.",
                    AubQrphFailureClassification.SecurityOrConfiguration,
                    AubQrphResponseDiagnostic.Create(
                        (int)response.StatusCode,
                        operation,
                        $"{stagePrefix}_RESPONSE_SIGNATURE",
                        AubQrphSignatureState.Missing,
                        message.Fields,
                        "AUB_QRPH_INVALID_SIGNATURE",
                        responseObservedAtUtc));
            }

            bool signatureVerified;
            try
            {
                signatureVerified = _signatureService.Verify(message.Fields.Select(pair =>
                    new KeyValuePair<string, string?>(pair.Key, pair.Value)), signature);
            }
            catch (AubQrphProtocolException exception) when (exception.Diagnostic is null)
            {
                throw exception.WithDiagnostic(AubQrphResponseDiagnostic.Create(
                    (int)response.StatusCode,
                    operation,
                    $"{stagePrefix}_RESPONSE_SIGNATURE",
                    AubQrphSignatureState.NotEvaluated,
                    message.Fields,
                    exception.Code,
                    responseObservedAtUtc));
            }
            if (!signatureVerified)
            {
                throw new AubQrphProtocolException(
                    "AUB_QRPH_INVALID_SIGNATURE",
                    "AUB QRPh response signature verification failed.",
                    AubQrphFailureClassification.SecurityOrConfiguration,
                    AubQrphResponseDiagnostic.Create(
                        (int)response.StatusCode,
                        operation,
                        $"{stagePrefix}_RESPONSE_SIGNATURE",
                        AubQrphSignatureState.Invalid,
                        message.Fields,
                        "AUB_QRPH_INVALID_SIGNATURE",
                        responseObservedAtUtc));
            }

            return new AubQrphSignedResponse(
                message.Fields,
                AubQrphResponseDiagnostic.Create(
                    (int)response.StatusCode,
                    operation,
                    $"{stagePrefix}_RESPONSE_VALIDATION",
                    AubQrphSignatureState.Verified,
                    message.Fields,
                    observedAtUtc: responseObservedAtUtc));
        }
    }

    private async Task<AubQrphResponseDiagnostic> CaptureHttpErrorDiagnosticAsync(
        HttpResponseMessage response,
        string? operation,
        string failureStage,
        DateTimeOffset observedAtUtc,
        CancellationToken bodyCancellationToken,
        CancellationToken callerCancellationToken)
    {
        IReadOnlyDictionary<string, string>? fields = null;
        var signatureState = AubQrphSignatureState.NotEvaluated;
        try
        {
            var responseXml = await ReadBoundedAsync(response.Content, bodyCancellationToken);
            fields = _xmlCodec.Parse(responseXml).Fields;
            if (!fields.TryGetValue("sign", out var signature) || string.IsNullOrWhiteSpace(signature))
            {
                signatureState = AubQrphSignatureState.Missing;
            }
            else
            {
                try
                {
                    signatureState = _signatureService.Verify(fields.Select(pair =>
                        new KeyValuePair<string, string?>(pair.Key, pair.Value)), signature)
                        ? AubQrphSignatureState.Verified
                        : AubQrphSignatureState.Invalid;
                }
                catch (AubQrphProtocolException)
                {
                    signatureState = AubQrphSignatureState.NotEvaluated;
                }
            }
        }
        catch (Exception exception) when (
            (exception is AubQrphProtocolException or HttpRequestException or IOException) ||
            (exception is OperationCanceledException && !callerCancellationToken.IsCancellationRequested))
        {
            // HTTP status remains authoritative for transport classification. A missing,
            // unreadable, oversized, malformed, or unverifiable body contributes no text.
            fields = null;
            signatureState = AubQrphSignatureState.NotEvaluated;
        }

        return AubQrphResponseDiagnostic.Create(
            (int)response.StatusCode,
            operation,
            failureStage,
            signatureState,
            fields,
            observedAtUtc: observedAtUtc);
    }

    private static async Task<string> ReadBoundedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > MaximumResponseBytes)
        {
            throw new AubQrphProtocolException(
                "AUB_QRPH_RESPONSE_TOO_LARGE",
                "AUB QRPh dispatch result is uncertain because the response exceeded the allowed size.",
                AubQrphFailureClassification.DispatchUncertain);
        }

        await using var input = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await input.ReadAsync(chunk.AsMemory(0, chunk.Length), cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaximumResponseBytes)
            {
                throw new AubQrphProtocolException(
                    "AUB_QRPH_RESPONSE_TOO_LARGE",
                    "AUB QRPh dispatch result is uncertain because the response exceeded the allowed size.",
                    AubQrphFailureClassification.DispatchUncertain);
            }

            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private void ValidateOptions()
    {
        if (!_options.Enabled)
        {
            throw new AubQrphProtocolException(
                "AUB_QRPH_DISABLED",
                "AUB QRPh is not enabled for this Payment Orchestrator environment.",
                AubQrphFailureClassification.SecurityOrConfiguration);
        }

        var errors = _options.Validate();
        if (errors.Count > 0)
        {
            throw new AubQrphProtocolException("AUB_QRPH_INVALID_CONFIGURATION", $"AUB QRPh configuration is invalid: {string.Join(" ", errors)}");
        }
    }

    private void RequireMerchant(IReadOnlyDictionary<string, string> fields)
    {
        var merchantId = RequireOne(fields, "mch_id");
        if (!string.Equals(merchantId, _options.MerchantId, StringComparison.Ordinal))
        {
            throw new AubQrphProtocolException("AUB_QRPH_MERCHANT_MISMATCH", "AUB QRPh response merchant did not match the configured merchant.");
        }
    }

    private static void RequireResponseIdentity(
        IReadOnlyDictionary<string, string> fields,
        bool requireVersionAndCharset = true)
    {
        var versionMatches = requireVersionAndCharset
            ? string.Equals(RequireOne(fields, "version"), "2.0", StringComparison.Ordinal)
            : GetOptional(fields, "version") is not { } version ||
              string.Equals(version, "2.0", StringComparison.Ordinal);
        var charsetMatches = requireVersionAndCharset
            ? string.Equals(RequireOne(fields, "charset"), "UTF-8", StringComparison.Ordinal)
            : GetOptional(fields, "charset") is not { } charset ||
              string.Equals(charset, "UTF-8", StringComparison.Ordinal);
        if (!versionMatches ||
            !charsetMatches ||
            !string.Equals(RequireOne(fields, "sign_type"), SignType, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(RequireOne(fields, "nonce_str")))
        {
            throw new AubQrphProtocolException(
                "AUB_QRPH_PROTOCOL_IDENTITY_MISMATCH",
                "AUB QRPh response protocol identity did not match RSA_1_256 version 2.0.");
        }
    }

    private static void RequireProtocolSuccess(IReadOnlyDictionary<string, string> fields)
    {
        var status = RequireOne(fields, "status");
        if (!string.Equals(status, "0", StringComparison.Ordinal))
        {
            throw new AubQrphProtocolException("AUB_QRPH_COMMUNICATION_FAILED", "AUB QRPh communication status was unsuccessful.");
        }

        var resultCode = RequireOne(fields, "result_code");
        if (!string.Equals(resultCode, "0", StringComparison.Ordinal))
        {
            throw new AubQrphProtocolException("AUB_QRPH_BUSINESS_REJECTED", "AUB QRPh business result was unsuccessful.");
        }
    }

    private static string RequireOne(IReadOnlyDictionary<string, string> fields, params string[] names)
        => RequireOne(fields, AubQrphFailureClassification.SecurityOrConfiguration, names);

    private static string RequireOne(
        IReadOnlyDictionary<string, string> fields,
        AubQrphFailureClassification classification,
        params string[] names)
    {
        foreach (var name in names)
        {
            if (fields.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)) return value;
        }

        throw new AubQrphProtocolException(
            "AUB_QRPH_MISSING_FIELD",
            $"AUB QRPh response did not include required field '{names[0]}'.",
            classification);
    }

    private static string? GetOptional(IReadOnlyDictionary<string, string> fields, string name) =>
        fields.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static long? ParseInt64(string? value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    private static DateTimeOffset? ParseManilaTimestamp(string? value)
    {
        if (!DateTime.TryParseExact(
                value,
                "yyyyMMddHHmmss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var parsed))
        {
            return null;
        }

        return new DateTimeOffset(DateTime.SpecifyKind(parsed, DateTimeKind.Unspecified), ManilaOffset).ToUniversalTime();
    }

    private static string FormatManilaTimestamp(DateTimeOffset value) =>
        value.ToOffset(ManilaOffset).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);

    private static string GenerateNonce() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    private static AubQrphFailureClassification ClassifyHttpFailure(HttpStatusCode statusCode)
    {
        var numeric = (int)statusCode;
        return numeric is >= 400 and < 500 &&
               statusCode is not HttpStatusCode.RequestTimeout &&
               numeric != 429
            ? AubQrphFailureClassification.SecurityOrConfiguration
            : AubQrphFailureClassification.DispatchUncertain;
    }

    private sealed record AubQrphSignedResponse(
        IReadOnlyDictionary<string, string> Fields,
        AubQrphResponseDiagnostic Diagnostic);

    private static void ValidateOutTradeNo(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length is < 5 or > 32 ||
            value.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '_'))
        {
            throw new ArgumentException("AUB QRPh merchant order reference must contain 5 to 32 ASCII letters, digits, or underscores.", nameof(value));
        }
    }
}
