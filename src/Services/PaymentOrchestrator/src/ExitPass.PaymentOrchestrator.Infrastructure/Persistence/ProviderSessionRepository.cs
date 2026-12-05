using System.Text;
using System.Text.Json;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Persistence;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Providers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace ExitPass.PaymentOrchestrator.Infrastructure.Persistence;

/// <summary>
/// Persists provider session evidence records created by the Payment Orchestrator.
///
/// BRD:
/// - 14 Audit, Logging, and Reporting
///
/// SDD:
/// - 9.2 Payments Domain
///
/// Invariants Enforced:
/// - Provider execution evidence must be persisted outside core payment truth.
/// </summary>
public sealed class ProviderSessionRepository : IProviderSessionRepository
{
    private const string ServiceIdentityCode = "payment-orchestrator";
    private const string DuplicateUniqueConstraintSqlState = "23505";
    private const int MaxEvidencePayloadBytes = 65_536;

    private readonly string _connectionString;
    private readonly ILogger<ProviderSessionRepository> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ProviderSessionRepository"/> class.
    /// </summary>
    /// <param name="configuration">The application configuration.</param>
    /// <param name="logger">The structured logger.</param>
    public ProviderSessionRepository(
        IConfiguration configuration,
        ILogger<ProviderSessionRepository> logger)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        _connectionString = configuration.GetConnectionString("MainDatabase")
            ?? throw new InvalidOperationException("Connection string 'MainDatabase' is required.");

        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<ProviderSessionInitiationReservationResult> TryReserveInitiationAsync(
        ProviderSessionInitiationReservation reservation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        var requestPayloadJson = ValidateEvidenceJson(
            reservation.RequestPayloadJson,
            nameof(reservation.RequestPayloadJson));

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        var paymentRailId = await ResolvePaymentRailIdAsync(
            connection,
            reservation.ProviderProduct,
            cancellationToken);
        var serviceIdentityId = await ResolvePaymentOrchestratorServiceIdentityIdAsync(
            connection,
            cancellationToken);

        const string sql = """
            insert into payments.provider_sessions
            (
                provider_session_id,
                payment_attempt_id,
                parking_session_id,
                payment_rail_id,
                provider_session_ref,
                provider_transaction_ref,
                idempotency_key,
                session_status,
                currency_code,
                amount,
                checkout_url,
                qr_payload,
                qr_image_url,
                expires_at,
                provider_created_at,
                provider_expires_at,
                raw_provider_metadata_ref,
                request_payload_json,
                response_payload_json,
                merchant_profile_code,
                provider_environment,
                merchant_order_reference,
                routing_policy_id,
                fallback_provider_code,
                dispatch_state,
                correlation_id,
                created_by_service_identity_id,
                updated_by_service_identity_id
            )
            values
            (
                @provider_session_id,
                @payment_attempt_id,
                @parking_session_id,
                @payment_rail_id,
                null,
                null,
                @idempotency_key,
                'CREATED',
                @currency_code,
                @amount,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                @request_payload_json,
                '{}'::jsonb,
                @merchant_profile_code,
                @provider_environment,
                @merchant_order_reference,
                @routing_policy_id,
                @fallback_provider_code,
                'NOT_DISPATCHED',
                @correlation_id,
                @created_by_service_identity_id,
                @updated_by_service_identity_id
            );
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("provider_session_id", reservation.ProviderSessionRecordId);
        command.Parameters.AddWithValue("payment_attempt_id", reservation.PaymentAttemptId);
        command.Parameters.AddWithValue("parking_session_id", (object?)reservation.ParkingSessionId ?? DBNull.Value);
        command.Parameters.AddWithValue("payment_rail_id", paymentRailId);
        command.Parameters.AddWithValue("idempotency_key", reservation.IdempotencyKey);
        command.Parameters.AddWithValue("currency_code", reservation.CurrencyCode);
        command.Parameters.AddWithValue("amount", reservation.AmountMinorUnits);
        command.Parameters.AddWithValue("request_payload_json", NpgsqlDbType.Jsonb, requestPayloadJson);
        command.Parameters.AddWithValue("merchant_profile_code", (object?)reservation.MerchantProfileCode ?? DBNull.Value);
        command.Parameters.AddWithValue("provider_environment", (object?)reservation.ProviderEnvironment ?? DBNull.Value);
        command.Parameters.AddWithValue("merchant_order_reference", (object?)reservation.MerchantOrderReference ?? DBNull.Value);
        command.Parameters.AddWithValue("routing_policy_id", (object?)reservation.RoutingPolicyId ?? DBNull.Value);
        command.Parameters.AddWithValue("fallback_provider_code", (object?)reservation.FallbackProviderCode ?? DBNull.Value);
        command.Parameters.AddWithValue("correlation_id", (object?)reservation.CorrelationId ?? DBNull.Value);
        command.Parameters.AddWithValue("created_by_service_identity_id", serviceIdentityId);
        command.Parameters.AddWithValue("updated_by_service_identity_id", serviceIdentityId);

        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);

            var reserved = new ProviderSessionRecord(
                reservation.ProviderSessionRecordId,
                reservation.PaymentAttemptId,
                string.Empty,
                reservation.ProviderProduct,
                string.Empty,
                null,
                "CREATED",
                null,
                null,
                null,
                reservation.IdempotencyKey,
                reservation.CorrelationId,
                requestPayloadJson,
                "{}",
                reservation.CreatedAtUtc,
                reservation.AmountMinorUnits,
                reservation.CurrencyCode,
                reservation.MerchantProfileCode,
                reservation.ProviderEnvironment,
                reservation.MerchantOrderReference,
                reservation.RoutingPolicyId,
                reservation.FallbackProviderCode,
                "NOT_DISPATCHED",
                QrImageUrl: null,
                ParkingSessionId: reservation.ParkingSessionId);

            _logger.LogInformation(
                "Reserved provider session initiation. PaymentAttemptId {PaymentAttemptId}, ProviderProduct {ProviderProduct}",
                reservation.PaymentAttemptId,
                reservation.ProviderProduct);

            return new ProviderSessionInitiationReservationResult(
                ProviderSessionInitiationReservationOutcome.Acquired,
                reserved);
        }
        catch (PostgresException exception) when (exception.SqlState == DuplicateUniqueConstraintSqlState)
        {
            var existing = await FindLatestByPaymentAttemptIdAsync(
                reservation.PaymentAttemptId,
                cancellationToken);

            if (existing is not null)
            {
                _logger.LogInformation(
                    "Provider session initiation already exists. PaymentAttemptId {PaymentAttemptId}, ProviderProduct {ProviderProduct}, ProviderSessionStatus {ProviderSessionStatus}",
                    reservation.PaymentAttemptId,
                    existing.ProviderProduct,
                    existing.SessionStatus);

                return new ProviderSessionInitiationReservationResult(
                    ProviderSessionInitiationReservationOutcome.Existing,
                    existing);
            }

            throw;
        }
    }

    /// <inheritdoc />
    public async Task MarkInitiationDispatchStartedAsync(
        Guid providerSessionRecordId,
        Guid paymentAttemptId,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        const string sql = """
            update payments.provider_sessions
            set dispatch_state = 'DISPATCHING',
                updated_at = now(),
                row_version = row_version + 1
            where provider_session_id = @provider_session_id
              and payment_attempt_id = @payment_attempt_id
              and provider_session_ref is null
              and dispatch_state = 'NOT_DISPATCHED';
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("provider_session_id", providerSessionRecordId);
        command.Parameters.AddWithValue("payment_attempt_id", paymentAttemptId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException(
                "Provider session dispatch could not be marked safely before the provider request.");
        }
    }

    /// <inheritdoc />
    public async Task MarkInitiationFailedBeforeDispatchAsync(
        Guid providerSessionRecordId,
        Guid paymentAttemptId,
        string failureEvidenceCode,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(failureEvidenceCode);
        var responsePayloadJson = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["failure_classification"] = "CONCLUSIVE_PRE_DISPATCH_UNAVAILABLE",
            ["failure_evidence_code"] = failureEvidenceCode.Trim()
        });

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var serviceIdentityId = await ResolvePaymentOrchestratorServiceIdentityIdAsync(
            connection,
            cancellationToken);

        const string sql = """
            update payments.provider_sessions
            set session_status = 'FAILED',
                dispatch_state = 'NOT_DISPATCHED',
                response_payload_json = @response_payload_json,
                updated_at = now(),
                row_version = row_version + 1,
                updated_by_service_identity_id = @updated_by_service_identity_id
            where provider_session_id = @provider_session_id
              and payment_attempt_id = @payment_attempt_id
              and provider_session_ref is null
              and dispatch_state = 'DISPATCHING';
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("provider_session_id", providerSessionRecordId);
        command.Parameters.AddWithValue("payment_attempt_id", paymentAttemptId);
        command.Parameters.AddWithValue("response_payload_json", NpgsqlDbType.Jsonb, responsePayloadJson);
        command.Parameters.AddWithValue("updated_by_service_identity_id", serviceIdentityId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException(
                "Provider session could not be marked as conclusively not dispatched.");
        }
    }

    /// <inheritdoc />
    public async Task MarkInitiationRejectedAfterDispatchAsync(
        Guid providerSessionRecordId,
        Guid paymentAttemptId,
        ProviderPaymentInitiationDiagnosticEvidence evidence,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (evidence.Classification != ProviderPaymentInitiationFailureClassification.VerifiedCreateRejectedNoOrder)
        {
            throw new ArgumentException("Verified rejection evidence has an invalid classification.", nameof(evidence));
        }

        var responsePayloadJson = BuildInitiationFailureEvidenceJson(
            providerSessionRecordId,
            paymentAttemptId,
            evidence);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var serviceIdentityId = await ResolvePaymentOrchestratorServiceIdentityIdAsync(
            connection,
            cancellationToken);

        const string sql = """
            update payments.provider_sessions
            set session_status = 'FAILED',
                dispatch_state = 'DISPATCH_CONFIRMED',
                response_payload_json = @response_payload_json,
                updated_at = now(),
                row_version = row_version + 1,
                updated_by_service_identity_id = @updated_by_service_identity_id
            where provider_session_id = @provider_session_id
              and payment_attempt_id = @payment_attempt_id
              and provider_session_ref is null
              and session_status = 'CREATED'
              and dispatch_state = 'DISPATCHING';
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("provider_session_id", providerSessionRecordId);
        command.Parameters.AddWithValue("payment_attempt_id", paymentAttemptId);
        command.Parameters.AddWithValue("response_payload_json", NpgsqlDbType.Jsonb, responsePayloadJson);
        command.Parameters.AddWithValue("updated_by_service_identity_id", serviceIdentityId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException(
                "Provider session could not be marked as a verified create rejection after dispatch.");
        }
    }

    /// <inheritdoc />
    public async Task<bool> TryRecordInitiationFailureDiagnosticsAsync(
        Guid providerSessionRecordId,
        Guid paymentAttemptId,
        ProviderPaymentInitiationDiagnosticEvidence evidence,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        var responsePayloadJson = BuildInitiationFailureEvidenceJson(
            providerSessionRecordId,
            paymentAttemptId,
            evidence);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var serviceIdentityId = await ResolvePaymentOrchestratorServiceIdentityIdAsync(
            connection,
            cancellationToken);

        const string sql = """
            update payments.provider_sessions
            set response_payload_json = @response_payload_json,
                updated_at = now(),
                row_version = row_version + 1,
                updated_by_service_identity_id = @updated_by_service_identity_id
            where provider_session_id = @provider_session_id
              and payment_attempt_id = @payment_attempt_id
              and provider_session_ref is null
              and session_status = 'CREATED'
              and dispatch_state = 'DISPATCHING'
              and response_payload_json = '{}'::jsonb;
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("provider_session_id", providerSessionRecordId);
        command.Parameters.AddWithValue("payment_attempt_id", paymentAttemptId);
        command.Parameters.AddWithValue("response_payload_json", NpgsqlDbType.Jsonb, responsePayloadJson);
        command.Parameters.AddWithValue("updated_by_service_identity_id", serviceIdentityId);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <inheritdoc />
    public async Task CompleteInitiationAsync(
        Guid providerSessionRecordId,
        ProviderSessionRecord record,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        var requestPayloadJson = ValidateEvidenceJson(record.RequestPayloadJson, nameof(record.RequestPayloadJson));
        var responsePayloadJson = ValidateEvidenceJson(record.ResponsePayloadJson, nameof(record.ResponsePayloadJson));

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        var serviceIdentityId = await ResolvePaymentOrchestratorServiceIdentityIdAsync(
            connection,
            cancellationToken);

        const string sql = """
            update payments.provider_sessions
            set
                provider_session_ref = @provider_session_ref,
                provider_transaction_ref = @provider_transaction_ref,
                session_status = cast(@session_status as payments.provider_session_status_enum),
                checkout_url = @checkout_url,
                qr_payload = @qr_payload,
                qr_image_url = @qr_image_url,
                expires_at = @expires_at,
                provider_expires_at = @provider_expires_at,
                request_payload_json = @request_payload_json,
                response_payload_json = @response_payload_json,
                dispatch_state = 'DISPATCH_CONFIRMED',
                updated_at = now(),
                row_version = row_version + 1,
                updated_by_service_identity_id = @updated_by_service_identity_id
            where provider_session_id = @provider_session_id
              and payment_attempt_id = @payment_attempt_id
              and provider_session_ref is null
              and dispatch_state = 'DISPATCHING';
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("provider_session_id", providerSessionRecordId);
        command.Parameters.AddWithValue("payment_attempt_id", record.PaymentAttemptId);
        command.Parameters.AddWithValue("provider_session_ref", record.ProviderSessionId);
        command.Parameters.AddWithValue("provider_transaction_ref", (object?)record.ProviderReference ?? DBNull.Value);
        command.Parameters.AddWithValue("session_status", NormalizeProviderSessionStatus(record.SessionStatus));
        command.Parameters.AddWithValue("checkout_url", (object?)record.RedirectUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("qr_payload", (object?)record.QrPayload ?? DBNull.Value);
        command.Parameters.AddWithValue("qr_image_url", (object?)record.QrImageUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("expires_at", (object?)record.ExpiresAtUtc ?? DBNull.Value);
        command.Parameters.AddWithValue("provider_expires_at", (object?)record.ExpiresAtUtc ?? DBNull.Value);
        command.Parameters.AddWithValue("request_payload_json", NpgsqlDbType.Jsonb, requestPayloadJson);
        command.Parameters.AddWithValue("response_payload_json", NpgsqlDbType.Jsonb, responsePayloadJson);
        command.Parameters.AddWithValue("updated_by_service_identity_id", serviceIdentityId);

        var rows = await command.ExecuteNonQueryAsync(cancellationToken);
        if (rows == 0)
        {
            throw new InvalidOperationException("Provider session initiation reservation could not be completed.");
        }

        _logger.LogInformation(
            "Completed provider session initiation reservation. PaymentAttemptId {PaymentAttemptId}, ProviderProduct {ProviderProduct}, ProviderSessionRef {ProviderSessionRef}",
            record.PaymentAttemptId,
            record.ProviderProduct,
            record.ProviderSessionId);
    }

    /// <inheritdoc />
    public async Task AddAsync(
        ProviderSessionRecord record,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        var requestPayloadJson = ValidateEvidenceJson(record.RequestPayloadJson, nameof(record.RequestPayloadJson));
        var responsePayloadJson = ValidateEvidenceJson(record.ResponsePayloadJson, nameof(record.ResponsePayloadJson));

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        var paymentRailId = await ResolvePaymentRailIdAsync(
            connection,
            record.ProviderProduct,
            cancellationToken);
        var serviceIdentityId = await ResolvePaymentOrchestratorServiceIdentityIdAsync(
            connection,
            cancellationToken);

        const string sql = """
            insert into payments.provider_sessions
            (
                provider_session_id,
                payment_attempt_id,
                parking_session_id,
                payment_rail_id,
                provider_session_ref,
                provider_transaction_ref,
                idempotency_key,
                session_status,
                currency_code,
                amount,
                checkout_url,
                qr_payload,
                qr_image_url,
                expires_at,
                provider_created_at,
                provider_expires_at,
                raw_provider_metadata_ref,
                request_payload_json,
                response_payload_json,
                merchant_profile_code,
                provider_environment,
                merchant_order_reference,
                routing_policy_id,
                fallback_provider_code,
                dispatch_state,
                correlation_id,
                created_by_service_identity_id,
                updated_by_service_identity_id
            )
            values
            (
                @provider_session_id,
                @payment_attempt_id,
                @parking_session_id,
                @payment_rail_id,
                @provider_session_ref,
                @provider_transaction_ref,
                @idempotency_key,
                cast(@session_status as payments.provider_session_status_enum),
                @currency_code,
                @amount,
                @checkout_url,
                @qr_payload,
                @qr_image_url,
                @expires_at,
                @provider_created_at,
                @provider_expires_at,
                @raw_provider_metadata_ref,
                @request_payload_json,
                @response_payload_json,
                @merchant_profile_code,
                @provider_environment,
                @merchant_order_reference,
                @routing_policy_id,
                @fallback_provider_code,
                @dispatch_state,
                @correlation_id,
                @created_by_service_identity_id,
                @updated_by_service_identity_id
            );
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("provider_session_id", record.ProviderSessionRecordId);
        command.Parameters.AddWithValue("payment_attempt_id", record.PaymentAttemptId);
        command.Parameters.AddWithValue("parking_session_id", (object?)record.ParkingSessionId ?? DBNull.Value);
        command.Parameters.AddWithValue("payment_rail_id", paymentRailId);
        command.Parameters.AddWithValue("provider_session_ref", record.ProviderSessionId);
        command.Parameters.AddWithValue("provider_transaction_ref", (object?)record.ProviderReference ?? DBNull.Value);
        command.Parameters.AddWithValue("idempotency_key", record.IdempotencyKey);
        command.Parameters.AddWithValue("session_status", NormalizeProviderSessionStatus(record.SessionStatus));
        command.Parameters.AddWithValue("currency_code", ExtractCurrencyCode(record));
        command.Parameters.AddWithValue("amount", ExtractAmountRequested(record));
        command.Parameters.AddWithValue("checkout_url", (object?)record.RedirectUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("qr_payload", (object?)record.QrPayload ?? DBNull.Value);
        command.Parameters.AddWithValue("qr_image_url", (object?)record.QrImageUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("expires_at", (object?)record.ExpiresAtUtc ?? DBNull.Value);
        command.Parameters.AddWithValue("provider_created_at", DBNull.Value);
        command.Parameters.AddWithValue("provider_expires_at", (object?)record.ExpiresAtUtc ?? DBNull.Value);
        command.Parameters.AddWithValue("raw_provider_metadata_ref", DBNull.Value);
        command.Parameters.AddWithValue("request_payload_json", NpgsqlDbType.Jsonb, requestPayloadJson);
        command.Parameters.AddWithValue("response_payload_json", NpgsqlDbType.Jsonb, responsePayloadJson);
        command.Parameters.AddWithValue("merchant_profile_code", (object?)record.MerchantProfileCode ?? DBNull.Value);
        command.Parameters.AddWithValue("provider_environment", (object?)record.ProviderEnvironment ?? DBNull.Value);
        command.Parameters.AddWithValue("merchant_order_reference", (object?)record.MerchantOrderReference ?? DBNull.Value);
        command.Parameters.AddWithValue("routing_policy_id", (object?)record.RoutingPolicyId ?? DBNull.Value);
        command.Parameters.AddWithValue("fallback_provider_code", (object?)record.FallbackProviderCode ?? DBNull.Value);
        command.Parameters.AddWithValue("dispatch_state", record.DispatchState);
        command.Parameters.AddWithValue("correlation_id", (object?)record.CorrelationId ?? DBNull.Value);
        command.Parameters.AddWithValue("created_by_service_identity_id", serviceIdentityId);
        command.Parameters.AddWithValue("updated_by_service_identity_id", serviceIdentityId);

        await command.ExecuteNonQueryAsync(cancellationToken);

        _logger.LogInformation(
            "Persisted provider session evidence. PaymentAttemptId {PaymentAttemptId}, ProviderProduct {ProviderProduct}, ProviderSessionRef {ProviderSessionRef}",
            record.PaymentAttemptId,
            record.ProviderProduct,
            record.ProviderSessionId);
    }

    /// <inheritdoc />
    public async Task<ProviderSessionRecord?> FindByProviderSessionIdAsync(
        string providerCode,
        string providerSessionId,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        var providerSessionRecordId = await ResolveProviderSessionRecordIdAsync(
            connection,
            providerCode,
            providerSessionId,
            cancellationToken);

        if (providerSessionRecordId is null)
        {
            return null;
        }

        const string sql = """
            select
                ps.provider_session_id,
                ps.payment_attempt_id,
                ps.parking_session_id,
                ps.provider_session_ref,
                ps.provider_transaction_ref,
                ps.idempotency_key,
                ps.session_status,
                ps.currency_code,
                ps.amount,
                ps.checkout_url,
                ps.qr_payload,
                ps.qr_image_url,
                ps.expires_at,
                ps.provider_expires_at,
                ps.correlation_id,
                ps.created_at,
                ps.merchant_profile_code,
                ps.provider_environment,
                ps.merchant_order_reference,
                ps.routing_policy_id,
                ps.fallback_provider_code,
                ps.dispatch_state,
                ps.request_payload_json,
                ps.response_payload_json,
                pr.provider_code,
                pr.rail_code
            from payments.provider_sessions ps
            join payments.payment_rails pr on pr.payment_rail_id = ps.payment_rail_id
            where ps.provider_session_id = @provider_session_id;
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("provider_session_id", providerSessionRecordId.Value);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var persistedProviderCode = reader.GetString(reader.GetOrdinal("provider_code"));
        if (!string.Equals(persistedProviderCode, providerCode.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return ReadProviderSessionRecord(
            reader,
            persistedProviderCode,
            reader.GetString(reader.GetOrdinal("rail_code")));
    }

    /// <inheritdoc />
    public async Task<ProviderSessionRecord?> FindByMerchantOrderReferenceAsync(
        string providerCode,
        string merchantOrderReference,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(merchantOrderReference);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        const string sql = """
            select
                ps.provider_session_id,
                ps.payment_attempt_id,
                ps.parking_session_id,
                ps.provider_session_ref,
                ps.provider_transaction_ref,
                ps.idempotency_key,
                ps.session_status,
                ps.currency_code,
                ps.amount,
                ps.checkout_url,
                ps.qr_payload,
                ps.qr_image_url,
                ps.expires_at,
                ps.provider_expires_at,
                ps.correlation_id,
                ps.created_at,
                ps.merchant_profile_code,
                ps.provider_environment,
                ps.merchant_order_reference,
                ps.routing_policy_id,
                ps.fallback_provider_code,
                ps.dispatch_state,
                ps.request_payload_json,
                ps.response_payload_json,
                pr.provider_code,
                pr.rail_code
            from payments.provider_sessions ps
            join payments.payment_rails pr on pr.payment_rail_id = ps.payment_rail_id
            where upper(pr.provider_code) = upper(@provider_code)
              and ps.merchant_order_reference = @merchant_order_reference
            order by ps.created_at desc
            limit 2;
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("provider_code", providerCode.Trim());
        command.Parameters.AddWithValue("merchant_order_reference", merchantOrderReference.Trim());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var record = ReadProviderSessionRecord(
            reader,
            reader.GetString(reader.GetOrdinal("provider_code")),
            reader.GetString(reader.GetOrdinal("rail_code")));
        if (await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException(
                "Multiple provider sessions matched one merchant order reference; notification binding is ambiguous.");
        }

        return record;
    }

    /// <inheritdoc />
    public async Task<ProviderSessionRecord?> FindLatestActiveByParkingSessionIdAsync(
        Guid parkingSessionId,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        const string sql = """
            select
                ps.provider_session_id,
                ps.payment_attempt_id,
                ps.parking_session_id,
                ps.provider_session_ref,
                ps.provider_transaction_ref,
                ps.idempotency_key,
                ps.session_status,
                ps.currency_code,
                ps.amount,
                ps.checkout_url,
                ps.qr_payload,
                ps.qr_image_url,
                ps.expires_at,
                ps.provider_expires_at,
                ps.correlation_id,
                ps.created_at,
                ps.merchant_profile_code,
                ps.provider_environment,
                ps.merchant_order_reference,
                ps.routing_policy_id,
                ps.fallback_provider_code,
                ps.dispatch_state,
                ps.request_payload_json,
                ps.response_payload_json,
                pr.provider_code,
                pr.rail_code
            from payments.provider_sessions ps
            join core.payment_attempts pa on pa.payment_attempt_id = ps.payment_attempt_id
            join payments.payment_rails pr on pr.payment_rail_id = ps.payment_rail_id
            where pa.parking_session_id = @parking_session_id
              and (ps.checkout_url is not null or ps.qr_payload is not null)
              and ps.session_status in ('CREATED', 'ACTIVE', 'PENDING', 'PAID')
            order by ps.created_at desc
            limit 1;
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("parking_session_id", parkingSessionId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return ReadProviderSessionRecord(
            reader,
            reader.GetString(reader.GetOrdinal("provider_code")),
            reader.GetString(reader.GetOrdinal("rail_code")));
    }

    /// <inheritdoc />
    public async Task<ProviderSessionRecord?> FindLatestByParkingSessionIdAsync(
        Guid parkingSessionId,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        const string sql = """
            select
                ps.provider_session_id,
                ps.payment_attempt_id,
                ps.parking_session_id,
                ps.provider_session_ref,
                ps.provider_transaction_ref,
                ps.idempotency_key,
                ps.session_status,
                ps.currency_code,
                ps.amount,
                ps.checkout_url,
                ps.qr_payload,
                ps.qr_image_url,
                ps.expires_at,
                ps.provider_expires_at,
                ps.correlation_id,
                ps.created_at,
                ps.merchant_profile_code,
                ps.provider_environment,
                ps.merchant_order_reference,
                ps.routing_policy_id,
                ps.fallback_provider_code,
                ps.dispatch_state,
                ps.request_payload_json,
                ps.response_payload_json,
                pr.provider_code,
                pr.rail_code
            from payments.provider_sessions ps
            join core.payment_attempts pa on pa.payment_attempt_id = ps.payment_attempt_id
            join payments.payment_rails pr on pr.payment_rail_id = ps.payment_rail_id
            where pa.parking_session_id = @parking_session_id
            order by ps.created_at desc
            limit 1;
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("parking_session_id", parkingSessionId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadProviderSessionRecord(
                reader,
                reader.GetString(reader.GetOrdinal("provider_code")),
                reader.GetString(reader.GetOrdinal("rail_code")))
            : null;
    }

    /// <inheritdoc />
    public async Task<ProviderSessionRecord?> FindLatestByPaymentAttemptIdAsync(
        Guid paymentAttemptId,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        const string sql = """
            select
                ps.provider_session_id,
                ps.payment_attempt_id,
                ps.parking_session_id,
                ps.provider_session_ref,
                ps.provider_transaction_ref,
                ps.idempotency_key,
                ps.session_status,
                ps.currency_code,
                ps.amount,
                ps.checkout_url,
                ps.qr_payload,
                ps.qr_image_url,
                ps.expires_at,
                ps.provider_expires_at,
                ps.correlation_id,
                ps.created_at,
                ps.merchant_profile_code,
                ps.provider_environment,
                ps.merchant_order_reference,
                ps.routing_policy_id,
                ps.fallback_provider_code,
                ps.dispatch_state,
                ps.request_payload_json,
                ps.response_payload_json,
                pr.provider_code,
                pr.rail_code
            from payments.provider_sessions ps
            join payments.payment_rails pr on pr.payment_rail_id = ps.payment_rail_id
            where ps.payment_attempt_id = @payment_attempt_id
            order by ps.created_at desc
            limit 1;
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("payment_attempt_id", paymentAttemptId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return ReadProviderSessionRecord(
            reader,
            reader.GetString(reader.GetOrdinal("provider_code")),
            reader.GetString(reader.GetOrdinal("rail_code")));
    }

    /// <inheritdoc />
    public async Task MarkWebhookOutcomeAsync(
        string providerCode,
        string providerSessionId,
        string? providerReference,
        string sessionStatus,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerSessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionStatus);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        var providerSessionRecordId = await ResolveProviderSessionRecordIdAsync(
            connection,
            providerCode,
            providerSessionId,
            cancellationToken);

        if (providerSessionRecordId is null)
        {
            throw new UnknownProviderSessionException(providerSessionId);
        }

        await UpdateVerifiedOutcomeAsync(
            connection,
            providerSessionRecordId.Value,
            providerReference,
            sessionStatus,
            cancellationToken);

        _logger.LogInformation(
            "Updated provider session evidence from a verified provider outcome. ProviderCode {ProviderCode}, ProviderSessionRef {ProviderSessionRef}, SessionStatus {SessionStatus}",
            providerCode,
            providerSessionId,
            sessionStatus);
    }

    /// <inheritdoc />
    public async Task MarkVerifiedOutcomeByRecordIdAsync(
        Guid providerSessionRecordId,
        string? providerReference,
        string sessionStatus,
        CancellationToken cancellationToken)
    {
        if (providerSessionRecordId == Guid.Empty)
        {
            throw new ArgumentException("Provider session record id is required.", nameof(providerSessionRecordId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(sessionStatus);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await UpdateVerifiedOutcomeAsync(
            connection,
            providerSessionRecordId,
            providerReference,
            sessionStatus,
            cancellationToken);

        _logger.LogInformation(
            "Updated provider session evidence from verified record-scoped provider evidence. ProviderSessionRecordId {ProviderSessionRecordId}, SessionStatus {SessionStatus}",
            providerSessionRecordId,
            sessionStatus);
    }

    private static async Task UpdateVerifiedOutcomeAsync(
        NpgsqlConnection connection,
        Guid providerSessionRecordId,
        string? providerReference,
        string sessionStatus,
        CancellationToken cancellationToken)
    {
        var serviceIdentityId = await ResolvePaymentOrchestratorServiceIdentityIdAsync(
            connection,
            cancellationToken);

        var normalizedStatus = NormalizeProviderSessionStatus(sessionStatus);
        if (string.Equals(normalizedStatus, "UNKNOWN", StringComparison.Ordinal))
        {
            throw new ArgumentException("Provider session outcome status is not supported.", nameof(sessionStatus));
        }

        const string sql = """
            update payments.provider_sessions
            set
                provider_transaction_ref = coalesce(nullif(@provider_transaction_ref, ''), provider_transaction_ref),
                session_status = cast(@session_status as payments.provider_session_status_enum),
                updated_at = now(),
                row_version = row_version + 1,
                updated_by_service_identity_id = @updated_by_service_identity_id
            where provider_session_id = @provider_session_id
              and (
                    session_status not in ('PAID', 'FAILED', 'EXPIRED', 'CANCELLED')
                    or session_status = cast(@session_status as payments.provider_session_status_enum)
                  )
              and (
                    session_status not in ('PAID', 'FAILED', 'EXPIRED', 'CANCELLED')
                    or provider_transaction_ref is null
                    or nullif(@provider_transaction_ref, '') is null
                    or provider_transaction_ref = @provider_transaction_ref
                  );
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("provider_transaction_ref", (object?)providerReference ?? string.Empty);
        command.Parameters.AddWithValue("session_status", normalizedStatus);
        command.Parameters.AddWithValue("updated_by_service_identity_id", serviceIdentityId);
        command.Parameters.AddWithValue("provider_session_id", providerSessionRecordId);

        var rows = await command.ExecuteNonQueryAsync(cancellationToken);
        if (rows == 0)
        {
            throw new ProviderSessionOutcomeConflictException(providerSessionRecordId.ToString("D"));
        }
    }

    private static string NormalizeProviderSessionStatus(string status)
    {
        return status.ToUpperInvariant() switch
        {
            "CREATED" => "CREATED",
            "ACTIVE" => "ACTIVE",
            "HANDOFF_READY" => "PENDING",
            "PENDING_PROVIDER" => "PENDING",
            "PENDING" => "PENDING",
            "SUCCEEDED" => "PAID",
            "PAID" => "PAID",
            "FAILED" => "FAILED",
            "EXPIRED" => "EXPIRED",
            "CANCELLED" => "CANCELLED",
            _ => "UNKNOWN"
        };
    }

    private static decimal ExtractAmountRequested(ProviderSessionRecord record)
    {
        using var document = JsonDocument.Parse(record.RequestPayloadJson);
        if (document.RootElement.TryGetProperty("AmountMinor", out var amountMinorProperty) &&
            amountMinorProperty.TryGetInt64(out var amountMinor))
        {
            return amountMinor;
        }

        return 0m;
    }

    private static string ExtractCurrencyCode(ProviderSessionRecord record)
    {
        using var document = JsonDocument.Parse(record.RequestPayloadJson);
        if (document.RootElement.TryGetProperty("Currency", out var currencyProperty))
        {
            var currency = currencyProperty.GetString();
            if (!string.IsNullOrWhiteSpace(currency))
            {
                return currency;
            }
        }

        return "PHP";
    }

    private static async Task<Guid> ResolvePaymentOrchestratorServiceIdentityIdAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        const string sql = """
            select service_identity_id
            from identity.service_identities
            where service_identity_code = @service_identity_code
              and identity_status = 'ACTIVE'
            limit 1;
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("service_identity_code", ServiceIdentityCode);

        var scalar = await command.ExecuteScalarAsync(cancellationToken);

        if (scalar is Guid serviceIdentityId)
        {
            return serviceIdentityId;
        }

        throw new InvalidOperationException(
            $"No active service identity found for service_identity_code '{ServiceIdentityCode}'.");
    }

    private static ProviderSessionRecord ReadProviderSessionRecord(
        NpgsqlDataReader reader,
        string providerCode,
        string providerProduct = "")
    {
        return new ProviderSessionRecord(
            ProviderSessionRecordId: reader.GetGuid(reader.GetOrdinal("provider_session_id")),
            PaymentAttemptId: reader.GetGuid(reader.GetOrdinal("payment_attempt_id")),
            ProviderCode: providerCode,
            ProviderProduct: providerProduct,
            ProviderSessionId: reader.IsDBNull(reader.GetOrdinal("provider_session_ref"))
                ? string.Empty
                : reader.GetString(reader.GetOrdinal("provider_session_ref")),
            ProviderReference: reader.IsDBNull(reader.GetOrdinal("provider_transaction_ref"))
                ? null
                : reader.GetString(reader.GetOrdinal("provider_transaction_ref")),
            SessionStatus: reader.GetString(reader.GetOrdinal("session_status")),
            RedirectUrl: reader.IsDBNull(reader.GetOrdinal("checkout_url"))
                ? null
                : reader.GetString(reader.GetOrdinal("checkout_url")),
            QrPayload: reader.IsDBNull(reader.GetOrdinal("qr_payload"))
                ? null
                : reader.GetString(reader.GetOrdinal("qr_payload")),
            ExpiresAtUtc: reader.IsDBNull(reader.GetOrdinal("expires_at"))
                ? null
                : reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("expires_at")),
            IdempotencyKey: reader.GetString(reader.GetOrdinal("idempotency_key")),
            CorrelationId: reader.IsDBNull(reader.GetOrdinal("correlation_id"))
                ? null
                : reader.GetGuid(reader.GetOrdinal("correlation_id")),
            RequestPayloadJson: reader.GetString(reader.GetOrdinal("request_payload_json")),
            ResponsePayloadJson: reader.GetString(reader.GetOrdinal("response_payload_json")),
            CreatedAtUtc: reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("created_at")),
            AmountMinorUnits: ReadAmountMinorUnits(reader),
            CurrencyCode: reader.IsDBNull(reader.GetOrdinal("currency_code"))
                ? null
                : reader.GetString(reader.GetOrdinal("currency_code")),
            MerchantProfileCode: ReadNullableString(reader, "merchant_profile_code"),
            ProviderEnvironment: ReadNullableString(reader, "provider_environment"),
            MerchantOrderReference: ReadNullableString(reader, "merchant_order_reference"),
            RoutingPolicyId: reader.IsDBNull(reader.GetOrdinal("routing_policy_id"))
                ? null
                : reader.GetGuid(reader.GetOrdinal("routing_policy_id")),
            FallbackProviderCode: ReadNullableString(reader, "fallback_provider_code"),
            DispatchState: reader.GetString(reader.GetOrdinal("dispatch_state")),
            QrImageUrl: ReadNullableString(reader, "qr_image_url"),
            ParkingSessionId: reader.IsDBNull(reader.GetOrdinal("parking_session_id"))
                ? null
                : reader.GetGuid(reader.GetOrdinal("parking_session_id")));
    }

    private static string? ReadNullableString(NpgsqlDataReader reader, string name) =>
        reader.IsDBNull(reader.GetOrdinal(name)) ? null : reader.GetString(reader.GetOrdinal(name));

    private static string ValidateEvidenceJson(string json, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ArgumentException("Provider evidence JSON is required.", parameterName);
        }

        if (Encoding.UTF8.GetByteCount(json) > MaxEvidencePayloadBytes)
        {
            throw new ArgumentException(
                $"Provider evidence JSON exceeds the {MaxEvidencePayloadBytes}-byte persistence limit.",
                parameterName);
        }

        try
        {
            using var _ = JsonDocument.Parse(json);
        }
        catch (JsonException exception)
        {
            throw new ArgumentException("Provider evidence must be valid JSON.", parameterName, exception);
        }

        return json;
    }

    private static string BuildInitiationFailureEvidenceJson(
        Guid providerSessionRecordId,
        Guid paymentAttemptId,
        ProviderPaymentInitiationDiagnosticEvidence evidence)
    {
        var failureEvidenceCode = RequireSafeToken(
            evidence.FailureEvidenceCode,
            96,
            nameof(evidence.FailureEvidenceCode));
        var internalDiagnosticCode = OptionalSafeToken(evidence.InternalDiagnosticCode, 96);
        var providerReasonCode = OptionalSafeToken(evidence.ProviderReasonCode, 64);
        var providerOperation = OptionalSafeToken(evidence.ProviderOperation, 32);
        var failureStage = OptionalSafeToken(evidence.FailureStage, 64);
        var providerStatus = OptionalSafeToken(evidence.ProviderStatus, 64);
        var providerMessage = ProviderDiagnosticTextSafety.OptionalSafeText(evidence.ProviderMessage, 256);
        var providerResultCode = OptionalSafeToken(evidence.ProviderResultCode, 96);
        var providerErrorCode = OptionalSafeToken(evidence.ProviderErrorCode, 96);
        var providerErrorMessage = ProviderDiagnosticTextSafety.OptionalSafeText(evidence.ProviderErrorMessage, 256);
        var providerSignatureState = OptionalSafeToken(evidence.ProviderSignatureState, 32);
        var providerTextVerification = OptionalSafeToken(evidence.ProviderTextVerification, 32);

        var payload = new Dictionary<string, object?>
        {
            ["failure_classification"] = ToEvidenceClassification(evidence.Classification),
            ["failure_evidence_code"] = failureEvidenceCode,
            ["provider_http_status"] = evidence.HttpStatusCode,
            ["provider_diagnostic_code"] = internalDiagnosticCode,
            ["provider_reason_code"] = providerReasonCode,
            ["provider_operation"] = providerOperation,
            ["provider_failure_stage"] = failureStage,
            ["error_envelope_complete"] = evidence.HasCompleteErrorEnvelope,
            ["contradictory_order_evidence"] = evidence.HasContradictoryProviderOrderEvidence,
            ["provider_session_record_id"] = providerSessionRecordId,
            ["payment_attempt_id"] = paymentAttemptId,
            ["correlation_id"] = evidence.CorrelationId,
            ["provider_status"] = providerStatus,
            ["provider_message"] = providerMessage,
            ["provider_result_code"] = providerResultCode,
            ["provider_error_code"] = providerErrorCode,
            ["provider_error_message"] = providerErrorMessage,
            ["provider_signature_state"] = providerSignatureState,
            ["provider_text_verification"] = providerTextVerification,
            ["observed_at_utc"] = evidence.ObservedAtUtc.ToUniversalTime()
        };

        return JsonSerializer.Serialize(payload);
    }

    private static string ToEvidenceClassification(ProviderPaymentInitiationFailureClassification classification) =>
        classification switch
        {
            ProviderPaymentInitiationFailureClassification.ConclusivePreDispatchUnavailable =>
                "CONCLUSIVE_PRE_DISPATCH_UNAVAILABLE",
            ProviderPaymentInitiationFailureClassification.DispatchUncertain => "DISPATCH_UNCERTAIN",
            ProviderPaymentInitiationFailureClassification.SecurityOrConfiguration =>
                "SECURITY_OR_CONFIGURATION",
            ProviderPaymentInitiationFailureClassification.VerifiedTerminalNonCollectible =>
                "VERIFIED_TERMINAL_NON_COLLECTIBLE",
            ProviderPaymentInitiationFailureClassification.VerifiedCreateRejectedNoOrder =>
                "VERIFIED_CREATE_REJECTED_NO_ORDER",
            _ => throw new ArgumentOutOfRangeException(nameof(classification), classification, null)
        };

    private static string RequireSafeToken(string value, int maximumLength, string parameterName)
    {
        var safe = OptionalSafeToken(value, maximumLength);
        return safe ?? throw new ArgumentException("Provider diagnostic token is invalid.", parameterName);
    }

    private static string? OptionalSafeToken(string? value, int maximumLength)
        => ProviderDiagnosticTokenSafety.OptionalSafeToken(value, maximumLength);

    private static long? ReadAmountMinorUnits(NpgsqlDataReader reader)
    {
        if (reader.IsDBNull(reader.GetOrdinal("amount")))
        {
            return null;
        }

        var amount = reader.GetDecimal(reader.GetOrdinal("amount"));
        return decimal.Truncate(amount) == amount
            ? decimal.ToInt64(amount)
            : null;
    }

    private static async Task<Guid> ResolvePaymentRailIdAsync(
        NpgsqlConnection connection,
        string paymentRailCode,
        CancellationToken cancellationToken)
    {
        const string sql = """
            select payment_rail_id
            from payments.payment_rails
            where rail_code = @rail_code
              and rail_status = 'ACTIVE'
            limit 1;
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("rail_code", paymentRailCode);

        var scalar = await command.ExecuteScalarAsync(cancellationToken);

        if (scalar is Guid paymentRailId)
        {
            return paymentRailId;
        }

        throw new InvalidOperationException(
            $"No active payment rail found for rail_code '{paymentRailCode}'.");
    }

    private static async Task<Guid?> ResolveProviderSessionRecordIdAsync(
        NpgsqlConnection connection,
        string providerCode,
        string providerSessionId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            select ps.provider_session_id
            from payments.provider_sessions ps
            join payments.payment_rails pr on pr.payment_rail_id = ps.payment_rail_id
            where pr.provider_code = @provider_code
              and ps.provider_session_ref = @provider_session_ref
            order by ps.created_at desc
            limit 2;
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("provider_code", providerCode);
        command.Parameters.AddWithValue("provider_session_ref", providerSessionId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var providerSessionRecordId = reader.GetGuid(0);

        if (await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException(
                "Provider session reference is ambiguous for the authenticated provider.");
        }

        return providerSessionRecordId;
    }
}
