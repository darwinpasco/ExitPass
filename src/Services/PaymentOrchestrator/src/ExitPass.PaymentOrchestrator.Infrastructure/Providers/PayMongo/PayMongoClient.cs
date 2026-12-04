using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Providers;
using ExitPass.PaymentOrchestrator.Contracts.Routing;
using Microsoft.Extensions.Options;

namespace ExitPass.PaymentOrchestrator.Infrastructure.Providers.PayMongo;

/// <summary>
/// Thin HTTP client for PayMongo provider operations used by the MVP Checkout Session slice.
///
/// BRD:
/// - 12 Payment Orchestration
///
/// SDD:
/// - 10.5.1 Initiate Provider Payment
///
/// Invariants Enforced:
/// - Raw provider HTTP concerns must stay in infrastructure.
/// - Provider credentials must not be hardcoded in application logic.
/// - Provider configuration must be sourced from the bound PayMongo provider options.
/// </summary>
public sealed class PayMongoClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;
    private readonly PayMongoOptions _options;

    /// <summary>
    /// Initializes a new instance of the <see cref="PayMongoClient"/> class.
    /// </summary>
    /// <param name="httpClient">The HTTP client.</param>
    /// <param name="options">The bound PayMongo provider options.</param>
    /// <exception cref="ArgumentNullException">Thrown when a dependency is null.</exception>
    public PayMongoClient(HttpClient httpClient, IOptions<PayMongoOptions> options)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>
    /// Creates a PayMongo Checkout Session.
    /// </summary>
    /// <param name="command">The provider session creation command.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The normalized PayMongo Checkout Session response.</returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when required PayMongo configuration is missing or the provider returns an invalid response.
    /// </exception>
    public async Task<PayMongoCheckoutSessionResponse> CreateCheckoutSessionAsync(
        CreateProviderPaymentSessionCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        var validationErrors = _options.Validate();
        if (validationErrors.Count > 0)
        {
            throw new InvalidOperationException(
                $"PayMongo configuration is invalid: {string.Join(" ", validationErrors)}");
        }

        var requestPayload = BuildCheckoutSessionRequest(command);
        var requestJson = JsonSerializer.Serialize(requestPayload, JsonOptions);

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"{_options.BaseUrl.TrimEnd('/')}/v1/checkout_sessions");

        request.Headers.Authorization = BuildBasicAuthorizationHeader(_options.SecretKey);
        request.Headers.TryAddWithoutValidation("Idempotency-Key", command.IdempotencyKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = new StringContent(requestJson, Encoding.UTF8, "application/json");

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var responseJson = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new PayMongoProviderApiException(
                response.StatusCode,
                AnalyzeProviderFailureResponse(responseJson));
        }

        using var document = JsonDocument.Parse(responseJson);
        var root = document.RootElement;

        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("PayMongo response did not contain a valid data object.");
        }

        if (!data.TryGetProperty("attributes", out var attributes) || attributes.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("PayMongo response did not contain a valid attributes object.");
        }

        var checkoutSessionId = data.TryGetProperty("id", out var idProperty) && idProperty.ValueKind == JsonValueKind.String
            ? idProperty.GetString()
            : null;

        var checkoutUrl = attributes.TryGetProperty("checkout_url", out var checkoutUrlProperty) && checkoutUrlProperty.ValueKind == JsonValueKind.String
            ? checkoutUrlProperty.GetString()
            : null;

        if (string.IsNullOrWhiteSpace(checkoutSessionId))
        {
            throw new InvalidOperationException("PayMongo response did not contain a checkout session id.");
        }

        if (string.IsNullOrWhiteSpace(checkoutUrl))
        {
            throw new InvalidOperationException("PayMongo response did not contain a checkout URL.");
        }

        DateTimeOffset? expiresAtUtc = null;
        if (attributes.TryGetProperty("checkout_url_expires_at", out var expiresProperty) &&
            expiresProperty.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(expiresProperty.GetString(), out var parsedExpiry))
        {
            expiresAtUtc = parsedExpiry.ToUniversalTime();
        }

        return new PayMongoCheckoutSessionResponse(
            checkoutSessionId,
            checkoutUrl,
            expiresAtUtc,
            responseJson);
    }

    /// <summary>
    /// Retrieves a PayMongo Checkout Session status by provider session reference.
    /// </summary>
    /// <param name="providerSessionReference">The PayMongo Checkout Session identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The normalized PayMongo Checkout Session status response.</returns>
    /// <exception cref="ArgumentException">Thrown when the provider session reference is blank.</exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when required PayMongo configuration is missing or the provider returns an invalid response.
    /// </exception>
    public async Task<PayMongoCheckoutSessionStatusResponse> RetrieveCheckoutSessionStatusAsync(
        string providerSessionReference,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(providerSessionReference))
        {
            throw new ArgumentException("Provider session reference is required.", nameof(providerSessionReference));
        }

        var validationErrors = _options.Validate();
        if (validationErrors.Count > 0)
        {
            throw new InvalidOperationException(
                $"PayMongo configuration is invalid: {string.Join(" ", validationErrors)}");
        }

        var trimmedReference = providerSessionReference.Trim();

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{_options.BaseUrl.TrimEnd('/')}/v1/checkout_sessions/{Uri.EscapeDataString(trimmedReference)}");

        request.Headers.Authorization = BuildBasicAuthorizationHeader(_options.SecretKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var responseJson = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new PayMongoProviderApiException(
                response.StatusCode,
                AnalyzeProviderFailureResponse(responseJson));
        }

        return ParseCheckoutSessionStatusResponse(responseJson);
    }

    /// <summary>
    /// Builds the PayMongo checkout session request payload.
    /// </summary>
    /// <param name="command">The normalized provider session creation command.</param>
    /// <returns>The PayMongo request payload object.</returns>
    private PayMongoCheckoutSessionRequest BuildCheckoutSessionRequest(CreateProviderPaymentSessionCommand command)
    {
        var customerDisplayName = string.IsNullOrWhiteSpace(command.CustomerDisplayName)
            ? "ExitPass Parking Fee"
            : command.CustomerDisplayName.Trim();
        var referenceNumber = BuildCustomerReferenceNumber(command);
        var selectedPaymentMethod = ResolveSelectedPaymentMethod(command.PaymentMethod);

        return new PayMongoCheckoutSessionRequest(
            new PayMongoCheckoutSessionData(
                new PayMongoCheckoutSessionAttributes(
                    null,
                    command.CancelUrl,
                    command.Description,
                    new[] { selectedPaymentMethod },
                    new[]
                    {
                        new PayMongoCheckoutSessionLineItem(
                            command.Currency,
                            command.AmountMinor,
                            customerDisplayName,
                            1)
                    },
                    command.Metadata,
                    referenceNumber,
                    false,
                    true,
                    true,
                    command.SuccessUrl)));
    }

    private string ResolveSelectedPaymentMethod(string paymentMethod)
    {
        var canonicalPaymentMethod = paymentMethod?.Trim().ToUpperInvariant();
        var providerPaymentMethod = canonicalPaymentMethod switch
        {
            PaymentMethodCode.QrPh => "qrph",
            PaymentMethodCode.GCash => "gcash",
            PaymentMethodCode.Maya => "paymaya",
            PaymentMethodCode.Card => "card",
            _ => throw new InvalidOperationException(
                $"PayMongo does not support the selected ExitPass payment method '{canonicalPaymentMethod ?? "<missing>"}'.")
        };

        if (!_options.AllowedPaymentMethodTypes.Any(
                configured => string.Equals(
                    configured?.Trim(),
                    providerPaymentMethod,
                    StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                $"PayMongo payment method '{providerPaymentMethod}' is not enabled by AllowedPaymentMethodTypes.");
        }

        return providerPaymentMethod;
    }

    private static string BuildCustomerReferenceNumber(CreateProviderPaymentSessionCommand command)
    {
        if (command.Metadata.TryGetValue("ticket_reference", out var ticketReference) &&
            !string.IsNullOrWhiteSpace(ticketReference))
        {
            return ticketReference.Trim();
        }

        return $"EP-{command.PaymentAttemptId:N}"[..15].ToUpperInvariant();
    }

    private static PayMongoCheckoutSessionStatusResponse ParseCheckoutSessionStatusResponse(string responseJson)
    {
        using var document = JsonDocument.Parse(responseJson);
        var root = document.RootElement;

        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("PayMongo status response did not contain a valid data object.");
        }

        var checkoutSessionId = data.TryGetProperty("id", out var idProperty) && idProperty.ValueKind == JsonValueKind.String
            ? idProperty.GetString()
            : null;

        if (string.IsNullOrWhiteSpace(checkoutSessionId))
        {
            throw new InvalidOperationException("PayMongo status response did not contain a checkout session id.");
        }

        if (!data.TryGetProperty("attributes", out var attributes) || attributes.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("PayMongo status response did not contain a valid attributes object.");
        }

        var checkoutStatus = GetOptionalString(attributes, "status");
        var checkoutPaymentStatus = GetOptionalString(attributes, "payment_status");
        var paymentEvidence = ReadPaymentStatusEvidence(attributes);
        var authoritativePayment = ResolveAuthoritativePayment(
            paymentEvidence,
            checkoutStatus,
            checkoutPaymentStatus);

        var sourceStatus = authoritativePayment?.Status ??
            checkoutStatus ??
            checkoutPaymentStatus;
        var providerReference = authoritativePayment?.PaymentId ??
            GetOptionalString(attributes, "payment_id") ??
            GetOptionalString(attributes, "provider_reference");
        var amountMinor = authoritativePayment?.AmountMinor ??
            GetOptionalInt64(attributes, "amount");
        var currencyCode = authoritativePayment?.CurrencyCode ??
            GetOptionalString(attributes, "currency");
        var observedAtUtc = authoritativePayment?.ObservedAtUtc ??
            GetOptionalDateTimeOffset(attributes, "paid_at") ??
            GetOptionalDateTimeOffset(attributes, "completed_at") ??
            GetOptionalDateTimeOffset(attributes, "updated_at") ??
            GetOptionalDateTimeOffset(attributes, "created_at");

        return new PayMongoCheckoutSessionStatusResponse(
            checkoutSessionId,
            providerReference,
            sourceStatus,
            amountMinor,
            currencyCode,
            observedAtUtc,
            responseJson);
    }

    private static string? GetOptionalString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var property) &&
            property.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(property.GetString())
                ? property.GetString()
                : null;
    }

    private static long? GetOptionalInt64(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var property) &&
            property.ValueKind == JsonValueKind.Number &&
            property.TryGetInt64(out var parsed)
                ? parsed
                : null;
    }

    private static DateTimeOffset? GetOptionalDateTimeOffset(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property))
        {
            return null;
        }

        if (property.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(property.GetString(), out var parsedString))
        {
            return parsedString.ToUniversalTime();
        }

        if (property.ValueKind == JsonValueKind.Number &&
            property.TryGetInt64(out var unixSeconds))
        {
            return DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
        }

        return null;
    }

    private static IReadOnlyList<PayMongoPaymentStatusEvidence> ReadPaymentStatusEvidence(
        JsonElement checkoutAttributes)
    {
        if (!checkoutAttributes.TryGetProperty("payments", out var payments))
        {
            return Array.Empty<PayMongoPaymentStatusEvidence>();
        }

        if (payments.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("PayMongo status response payments must be an array.");
        }

        var evidence = new List<PayMongoPaymentStatusEvidence>();
        foreach (var payment in payments.EnumerateArray())
        {
            if (payment.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException("PayMongo status response contained a malformed payment object.");
            }

            var paymentId = GetOptionalString(payment, "id");
            if (string.IsNullOrWhiteSpace(paymentId))
            {
                throw new InvalidOperationException("PayMongo status response payment did not contain an id.");
            }

            if (!payment.TryGetProperty("attributes", out var paymentAttributes) ||
                paymentAttributes.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException("PayMongo status response payment did not contain valid attributes.");
            }

            var status = GetOptionalString(paymentAttributes, "status");
            if (string.IsNullOrWhiteSpace(status))
            {
                throw new InvalidOperationException("PayMongo status response payment did not contain a status.");
            }

            evidence.Add(new PayMongoPaymentStatusEvidence(
                paymentId,
                status,
                GetOptionalInt64(paymentAttributes, "amount"),
                GetOptionalString(paymentAttributes, "currency"),
                GetOptionalDateTimeOffset(paymentAttributes, "paid_at") ??
                    GetOptionalDateTimeOffset(paymentAttributes, "updated_at") ??
                    GetOptionalDateTimeOffset(paymentAttributes, "created_at")));
        }

        return evidence;
    }

    private static PayMongoPaymentStatusEvidence? ResolveAuthoritativePayment(
        IReadOnlyList<PayMongoPaymentStatusEvidence> paymentEvidence,
        string? checkoutStatus,
        string? checkoutPaymentStatus)
    {
        var successfulPayments = paymentEvidence
            .Where(payment => GetPaymentStatusCategory(payment.Status) == PaymentStatusCategory.Succeeded)
            .ToArray();

        if (successfulPayments.Length > 1)
        {
            throw new InvalidOperationException("PayMongo status response contained multiple successful payments.");
        }

        if (successfulPayments.Length == 1)
        {
            var successfulPayment = successfulPayments[0];
            if (paymentEvidence.Any(payment =>
                    !string.Equals(payment.PaymentId, successfulPayment.PaymentId, StringComparison.Ordinal) &&
                    IsTerminalPaymentStatus(payment.Status)))
            {
                throw new InvalidOperationException(
                    "PayMongo status response contained contradictory terminal payments.");
            }

            if (successfulPayment.AmountMinor is null ||
                string.IsNullOrWhiteSpace(successfulPayment.CurrencyCode))
            {
                throw new InvalidOperationException(
                    "PayMongo successful payment evidence did not contain amount and currency.");
            }

            EnsureNoTerminalStatusConflict(
                successfulPayment.Status,
                checkoutStatus,
                checkoutPaymentStatus);
            return successfulPayment;
        }

        var terminalPayments = paymentEvidence
            .Where(payment => IsTerminalPaymentStatus(payment.Status))
            .ToArray();
        if (terminalPayments.Length > 1)
        {
            throw new InvalidOperationException("PayMongo status response contained ambiguous terminal payments.");
        }

        if (terminalPayments.Length == 1)
        {
            EnsureNoTerminalStatusConflict(
                terminalPayments[0].Status,
                checkoutStatus,
                checkoutPaymentStatus);
            return terminalPayments[0];
        }

        if (paymentEvidence.Count == 1)
        {
            EnsureNoTerminalStatusConflict(
                paymentEvidence[0].Status,
                checkoutStatus,
                checkoutPaymentStatus);
            return paymentEvidence[0];
        }

        if (paymentEvidence.Count > 1 &&
            HasTerminalStatus(checkoutStatus, checkoutPaymentStatus))
        {
            throw new InvalidOperationException(
                "PayMongo checkout terminal status conflicted with nonterminal payment evidence.");
        }

        return null;
    }

    private static void EnsureNoTerminalStatusConflict(
        string paymentStatus,
        params string?[] checkoutStatuses)
    {
        var paymentCategory = GetPaymentStatusCategory(paymentStatus);
        foreach (var checkoutStatus in checkoutStatuses)
        {
            if (string.IsNullOrWhiteSpace(checkoutStatus))
            {
                continue;
            }

            var checkoutCategory = GetPaymentStatusCategory(checkoutStatus);
            if (IsTerminalCategory(checkoutCategory) && checkoutCategory != paymentCategory)
            {
                throw new InvalidOperationException(
                    "PayMongo checkout and payment contained contradictory terminal statuses.");
            }
        }
    }

    private static bool HasTerminalStatus(params string?[] statuses) =>
        statuses.Any(status =>
            !string.IsNullOrWhiteSpace(status) &&
            IsTerminalCategory(GetPaymentStatusCategory(status)));

    private static bool IsTerminalPaymentStatus(string status) =>
        IsTerminalCategory(GetPaymentStatusCategory(status));

    private static bool IsTerminalCategory(PaymentStatusCategory category) =>
        category is PaymentStatusCategory.Succeeded or
            PaymentStatusCategory.Failed or
            PaymentStatusCategory.Expired or
            PaymentStatusCategory.Cancelled;

    private static PaymentStatusCategory GetPaymentStatusCategory(string status) =>
        status.Trim().ToLowerInvariant() switch
        {
            "paid" or "succeeded" or "success" => PaymentStatusCategory.Succeeded,
            "failed" or "declined" => PaymentStatusCategory.Failed,
            "expired" => PaymentStatusCategory.Expired,
            "cancelled" or "canceled" => PaymentStatusCategory.Cancelled,
            "pending" or "awaiting_payment" or "processing" or "active" or "unpaid" =>
                PaymentStatusCategory.Pending,
            _ => PaymentStatusCategory.Unknown
        };

    private sealed record PayMongoPaymentStatusEvidence(
        string PaymentId,
        string Status,
        long? AmountMinor,
        string? CurrencyCode,
        DateTimeOffset? ObservedAtUtc);

    private enum PaymentStatusCategory
    {
        Unknown,
        Pending,
        Succeeded,
        Failed,
        Expired,
        Cancelled
    }

    /// <summary>
    /// Builds the HTTP Basic authorization header required by PayMongo.
    /// </summary>
    /// <param name="secretKey">The PayMongo secret key.</param>
    /// <returns>The Basic authorization header.</returns>
    private static AuthenticationHeaderValue BuildBasicAuthorizationHeader(string secretKey)
    {
        var raw = $"{secretKey}:";
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
        return new AuthenticationHeaderValue("Basic", encoded);
    }

    private static PayMongoProviderFailureEvidence AnalyzeProviderFailureResponse(string responseJson)
    {
        if (string.IsNullOrWhiteSpace(responseJson))
        {
            return new PayMongoProviderFailureEvidence(
                "PAYMONGO_HTTP_ERROR",
                null,
                HasCompleteErrorEnvelope: false,
                HasContradictoryProviderOrderEvidence: false);
        }

        try
        {
            using var document = JsonDocument.Parse(responseJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return InvalidErrorEnvelope(hasContradictoryProviderOrderEvidence: false);
            }

            var hasContradictoryProviderOrderEvidence =
                ContainsContradictoryProviderOrderEvidence(root);
            if (!root.TryGetProperty("errors", out var errors) ||
                errors.ValueKind != JsonValueKind.Array ||
                errors.GetArrayLength() == 0)
            {
                return InvalidErrorEnvelope(hasContradictoryProviderOrderEvidence);
            }

            var reasonCodes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var error in errors.EnumerateArray())
            {
                if (error.ValueKind != JsonValueKind.Object ||
                    !error.TryGetProperty("code", out var code) ||
                    code.ValueKind != JsonValueKind.String ||
                    !TryValidateProviderReasonCode(code.GetString(), out var validatedCode))
                {
                    return InvalidErrorEnvelope(hasContradictoryProviderOrderEvidence);
                }

                reasonCodes.Add(validatedCode);
            }

            if (reasonCodes.Count != 1)
            {
                return new PayMongoProviderFailureEvidence(
                    "PAYMONGO_MULTIPLE_ERROR_CODES",
                    null,
                    HasCompleteErrorEnvelope: true,
                    hasContradictoryProviderOrderEvidence);
            }

            var validatedProviderReasonCode = reasonCodes.Single();
            return new PayMongoProviderFailureEvidence(
                hasContradictoryProviderOrderEvidence
                    ? "PAYMONGO_CONTRADICTORY_ORDER_EVIDENCE"
                    : "PAYMONGO_ERROR_ENVELOPE_VALID",
                validatedProviderReasonCode,
                HasCompleteErrorEnvelope: true,
                hasContradictoryProviderOrderEvidence);
        }
        catch (JsonException)
        {
            return new PayMongoProviderFailureEvidence(
                "PAYMONGO_INVALID_ERROR_RESPONSE",
                null,
                HasCompleteErrorEnvelope: false,
                HasContradictoryProviderOrderEvidence: false);
        }
    }

    private static PayMongoProviderFailureEvidence InvalidErrorEnvelope(
        bool hasContradictoryProviderOrderEvidence) =>
        new(
            "PAYMONGO_INVALID_ERROR_ENVELOPE",
            null,
            HasCompleteErrorEnvelope: false,
            hasContradictoryProviderOrderEvidence);

    private static bool TryValidateProviderReasonCode(string? value, out string validated)
    {
        validated = ProviderDiagnosticTokenSafety.OptionalSafeToken(
                        value,
                        maximumLength: 64,
                        lowercaseOnly: true) ??
                    string.Empty;
        return validated.Length > 0;
    }

    private static bool ContainsContradictoryProviderOrderEvidence(JsonElement root) =>
        ContainsContradictoryProviderOrderEvidence(root, insideErrorEnvelope: false);

    private static bool ContainsContradictoryProviderOrderEvidence(
        JsonElement element,
        bool insideErrorEnvelope)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (ContainsContradictoryProviderOrderEvidence(item, insideErrorEnvelope))
                {
                    return true;
                }
            }

            return false;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (insideErrorEnvelope && IsProviderOrderResource(element))
        {
            return true;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (!insideErrorEnvelope &&
                property.NameEquals("data") &&
                HasMeaningfulProviderValue(property.Value))
            {
                return true;
            }

            if (IsProviderOrderEvidenceProperty(property.Name) &&
                HasMeaningfulProviderValue(property.Value))
            {
                return true;
            }

            if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array &&
                ContainsContradictoryProviderOrderEvidence(
                    property.Value,
                    insideErrorEnvelope || property.NameEquals("errors")))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsProviderOrderResource(JsonElement element)
    {
        if (!element.TryGetProperty("id", out var id) ||
            !HasMeaningfulProviderValue(id) ||
            !element.TryGetProperty("type", out var type) ||
            type.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        return type.GetString() is
            "checkout_session" or
            "payment" or
            "payment_intent" or
            "order" or
            "payment_order";
    }

    private static bool IsProviderOrderEvidenceProperty(string propertyName) =>
        propertyName is
            "checkout" or
            "checkout_session" or
            "checkout_session_id" or
            "checkout_url" or
            "order" or
            "order_id" or
            "order_reference" or
            "payment" or
            "payment_intent" or
            "payment_intent_id" or
            "payment_id" or
            "payments" or
            "provider_reference" or
            "redirect_url" or
            "handoff";

    private static bool HasMeaningfulProviderValue(JsonElement value) =>
        value.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => false,
            JsonValueKind.String => !string.IsNullOrWhiteSpace(value.GetString()),
            JsonValueKind.Array => value.GetArrayLength() > 0,
            JsonValueKind.Object => value.EnumerateObject().Any(),
            _ => true
        };

    private sealed record PayMongoCheckoutSessionRequest(
        [property: JsonPropertyName("data")] PayMongoCheckoutSessionData Data);

    private sealed record PayMongoCheckoutSessionData(
        [property: JsonPropertyName("attributes")] PayMongoCheckoutSessionAttributes Attributes);

    private sealed record PayMongoCheckoutSessionAttributes(
        [property: JsonPropertyName("billing")] object? Billing,
        [property: JsonPropertyName("cancel_url")] string CancelUrl,
        [property: JsonPropertyName("description")] string Description,
        [property: JsonPropertyName("payment_method_types")] IReadOnlyList<string> PaymentMethodTypes,
        [property: JsonPropertyName("line_items")] IReadOnlyList<PayMongoCheckoutSessionLineItem> LineItems,
        [property: JsonPropertyName("metadata")] IReadOnlyDictionary<string, string> Metadata,
        [property: JsonPropertyName("reference_number")] string ReferenceNumber,
        [property: JsonPropertyName("send_email_receipt")] bool SendEmailReceipt,
        [property: JsonPropertyName("show_description")] bool ShowDescription,
        [property: JsonPropertyName("show_line_items")] bool ShowLineItems,
        [property: JsonPropertyName("success_url")] string SuccessUrl);

    private sealed record PayMongoCheckoutSessionLineItem(
        [property: JsonPropertyName("currency")] string Currency,
        [property: JsonPropertyName("amount")] long Amount,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("quantity")] int Quantity);
}
