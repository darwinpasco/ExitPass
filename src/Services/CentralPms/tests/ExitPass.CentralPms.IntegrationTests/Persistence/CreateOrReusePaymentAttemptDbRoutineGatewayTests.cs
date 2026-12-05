using ExitPass.CentralPms.Application.Abstractions.Persistence;
using ExitPass.CentralPms.Infrastructure.Persistence.Routines;
using ExitPass.CentralPms.IntegrationTests.Api;
using ExitPass.CentralPms.IntegrationTests.Shared;
using FluentAssertions;
using Npgsql;
using Xunit;

namespace ExitPass.CentralPms.IntegrationTests.Persistence;

/// <summary>
/// Verifies the create-or-reuse payment-attempt DB routine gateway against a seeded ExitPass v1.2 database.
///
/// BRD:
/// - 9.9 Payment Initiation
/// - 10.7.4 One Active Payment Attempt Per Session
///
/// SDD:
/// - 6.3 Initiate Payment Attempt
/// - 9.6 Integrity Constraints and Concurrency Rules
///
/// Invariants Enforced:
/// - First call creates a payment attempt.
/// - Same idempotency key reuses the authoritative payment attempt.
/// - Different idempotency key is rejected while an active attempt exists for the same session.
/// </summary>
[Collection(OperatorConsoleManualFixtureCollection.Name)]
public sealed class CreateOrReusePaymentAttemptDbRoutineGatewayTests
{
    /// <summary>
    /// Verifies that Central's canonical AUB QRPh identity is bound to the configured AUB QRPh rail.
    /// </summary>
    [Fact]
    public async Task CreateOrReusePaymentAttemptAsync_binds_canonical_aub_qrph_to_aub_rail()
    {
        var context = PaymentTestContext.Create(
            nameof(CreateOrReusePaymentAttemptAsync_binds_canonical_aub_qrph_to_aub_rail));

        await PaymentTestDataHelper.ResetAndSeedAsync(
            GetConnectionString(),
            context,
            "Seed data for canonical AUB QRPh rail binding tests");

        try
        {
            const string mixedCaseProviderCode = " aUb_qRpH ";
            var idempotencyKey = $"itest-idem-aub-{Guid.NewGuid():N}";
            var gateway = CreateGateway();
            var result = await gateway.CreateOrReusePaymentAttemptAsync(
                new CreateOrReusePaymentAttemptDbRequest
                {
                    ParkingSessionId = context.ParkingSessionId,
                    TariffSnapshotId = context.TariffSnapshotId,
                    PaymentProviderCode = mixedCaseProviderCode,
                    IdempotencyKey = idempotencyKey,
                    RequestedBy = "integration-test",
                    CorrelationId = context.CorrelationId,
                    RequestedAt = DateTimeOffset.UtcNow
                },
                CancellationToken.None);

            result.OutcomeCode.Should().Be("CREATED");
            result.PaymentProviderCode.Should().Be(mixedCaseProviderCode);

            var replay = await gateway.CreateOrReusePaymentAttemptAsync(
                new CreateOrReusePaymentAttemptDbRequest
                {
                    ParkingSessionId = context.ParkingSessionId,
                    TariffSnapshotId = context.TariffSnapshotId,
                    PaymentProviderCode = "AUB_QRPH",
                    IdempotencyKey = idempotencyKey,
                    RequestedBy = "integration-test",
                    CorrelationId = context.CorrelationId,
                    RequestedAt = DateTimeOffset.UtcNow.AddSeconds(1)
                },
                CancellationToken.None);

            replay.OutcomeCode.Should().Be("REUSED_BY_IDEMPOTENCY_KEY");
            replay.WasReused.Should().BeTrue();
            replay.PaymentAttemptId.Should().Be(result.PaymentAttemptId);
            replay.PaymentProviderCode.Should().Be("AUB_QRPH");

            var persisted = await PaymentRoutineTestHelper.GetPaymentAttemptAsync(
                GetConnectionString(),
                result.PaymentAttemptId);

            persisted.Should().NotBeNull();
            persisted!.PaymentProviderCode.Should().Be("AUB_QRPH");
            (await PaymentRoutineTestHelper.CountPaymentAttemptsForParkingSessionAsync(
                GetConnectionString(),
                context.ParkingSessionId)).Should().Be(1);
        }
        finally
        {
            await PaymentTestDataHelper.CleanupAsync(GetConnectionString(), context);
        }
    }

    /// <summary>
    /// Verifies that a missing AUB QRPh rail fails closed instead of silently selecting the primary PayMongo rail.
    /// </summary>
    [Fact]
    public async Task CreateOrReusePaymentAttemptRoutine_when_aub_rail_is_unavailable_does_not_fall_back_to_primary()
    {
        var context = PaymentTestContext.Create(
            nameof(CreateOrReusePaymentAttemptRoutine_when_aub_rail_is_unavailable_does_not_fall_back_to_primary));

        await PaymentTestDataHelper.ResetAndSeedAsync(
            GetConnectionString(),
            context,
            "Seed data for missing AUB QRPh rail tests");

        try
        {
            await using var connection = new NpgsqlConnection(GetConnectionString());
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();

            await using (var disableAub = new NpgsqlCommand(
                "UPDATE payments.payment_rails SET rail_status = 'DRAFT' WHERE provider_code = 'AUB' AND rail_type = 'QRPH';",
                connection,
                transaction))
            {
                (await disableAub.ExecuteNonQueryAsync()).Should().BeGreaterThan(0);
            }

            await using var command = new NpgsqlCommand(
                """
                SELECT payment_attempt_id, outcome_code, failure_code
                FROM core.create_or_reuse_payment_attempt(
                    @parking_session_id,
                    @tariff_snapshot_id,
                    'AUB_QRPH',
                    @idempotency_key,
                    'integration-test',
                    @correlation_id,
                    @requested_at);
                """,
                connection,
                transaction);
            command.Parameters.AddWithValue("parking_session_id", context.ParkingSessionId);
            command.Parameters.AddWithValue("tariff_snapshot_id", context.TariffSnapshotId);
            command.Parameters.AddWithValue("idempotency_key", $"itest-idem-aub-missing-{Guid.NewGuid():N}");
            command.Parameters.AddWithValue("correlation_id", context.CorrelationId);
            command.Parameters.AddWithValue("requested_at", DateTimeOffset.UtcNow);

            await using (var reader = await command.ExecuteReaderAsync())
            {
                (await reader.ReadAsync()).Should().BeTrue();
                reader.IsDBNull(reader.GetOrdinal("payment_attempt_id")).Should().BeTrue();
                reader.GetString(reader.GetOrdinal("outcome_code")).Should().Be("PAYMENT_RAIL_NOT_FOUND");
                reader.GetString(reader.GetOrdinal("failure_code")).Should().Be("PAYMENT_RAIL_NOT_FOUND");
            }

            await using (var countAttempts = new NpgsqlCommand(
                "SELECT count(*) FROM core.payment_attempts WHERE parking_session_id = @parking_session_id;",
                connection,
                transaction))
            {
                countAttempts.Parameters.AddWithValue("parking_session_id", context.ParkingSessionId);
                Convert.ToInt32(await countAttempts.ExecuteScalarAsync()).Should().Be(0);
            }

            await transaction.RollbackAsync();
        }
        finally
        {
            await PaymentTestDataHelper.CleanupAsync(GetConnectionString(), context);
        }
    }

    /// <summary>
    /// Verifies that an environment-suffixed legacy rail is not selected by the canonical AUB_QRPH request.
    /// </summary>
    [Fact]
    public async Task CreateOrReusePaymentAttemptRoutine_when_only_legacy_aub_rail_exists_returns_payment_rail_not_found()
    {
        var context = PaymentTestContext.Create(
            nameof(CreateOrReusePaymentAttemptRoutine_when_only_legacy_aub_rail_exists_returns_payment_rail_not_found));

        await PaymentTestDataHelper.ResetAndSeedAsync(
            GetConnectionString(),
            context,
            "Seed data for legacy AUB QRPh rail rejection tests");

        try
        {
            await using var connection = new NpgsqlConnection(GetConnectionString());
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();

            await using (var renameAub = new NpgsqlCommand(
                "UPDATE payments.payment_rails SET rail_code = 'AUB_QRPH_DEV' WHERE rail_code = 'AUB_QRPH';",
                connection,
                transaction))
            {
                (await renameAub.ExecuteNonQueryAsync()).Should().Be(1);
            }

            await using var command = new NpgsqlCommand(
                """
                SELECT payment_attempt_id, outcome_code, failure_code
                FROM core.create_or_reuse_payment_attempt(
                    @parking_session_id,
                    @tariff_snapshot_id,
                    'AUB_QRPH',
                    @idempotency_key,
                    'integration-test',
                    @correlation_id,
                    @requested_at);
                """,
                connection,
                transaction);
            command.Parameters.AddWithValue("parking_session_id", context.ParkingSessionId);
            command.Parameters.AddWithValue("tariff_snapshot_id", context.TariffSnapshotId);
            command.Parameters.AddWithValue("idempotency_key", $"itest-idem-aub-legacy-{Guid.NewGuid():N}");
            command.Parameters.AddWithValue("correlation_id", context.CorrelationId);
            command.Parameters.AddWithValue("requested_at", DateTimeOffset.UtcNow);

            await using (var reader = await command.ExecuteReaderAsync())
            {
                (await reader.ReadAsync()).Should().BeTrue();
                reader.IsDBNull(reader.GetOrdinal("payment_attempt_id")).Should().BeTrue();
                reader.GetString(reader.GetOrdinal("outcome_code")).Should().Be("PAYMENT_RAIL_NOT_FOUND");
                reader.GetString(reader.GetOrdinal("failure_code")).Should().Be("PAYMENT_RAIL_NOT_FOUND");
            }

            await transaction.RollbackAsync();
        }
        finally
        {
            await PaymentTestDataHelper.CleanupAsync(GetConnectionString(), context);
        }
    }

    /// <summary>
    /// Verifies BRD 9.9 and SDD 6.3 creation through the v1.2 DB routine gateway.
    /// </summary>
    [Fact]
    public async Task CreateOrReusePaymentAttemptAsync_returns_created_on_first_call()
    {
        var context = PaymentTestContext.Create(
            nameof(CreateOrReusePaymentAttemptAsync_returns_created_on_first_call));

        await PaymentTestDataHelper.ResetAndSeedAsync(
            GetConnectionString(),
            context,
            "Seed data for create-or-reuse DB routine gateway tests");

        try
        {
        var gateway = CreateGateway();

        var result = await gateway.CreateOrReusePaymentAttemptAsync(
            new CreateOrReusePaymentAttemptDbRequest
            {
                ParkingSessionId = context.ParkingSessionId,
                TariffSnapshotId = context.TariffSnapshotId,
                PaymentProviderCode = "GCASH",
                IdempotencyKey = $"itest-idem-{Guid.NewGuid():N}",
                RequestedBy = "integration-test",
                CorrelationId = context.CorrelationId,
                RequestedAt = DateTimeOffset.UtcNow
            },
            CancellationToken.None);

        result.OutcomeCode.Should().Be("CREATED");
        result.WasReused.Should().BeFalse();
        result.AttemptStatus.Should().Be("REQUESTED");
        result.PaymentAttemptId.Should().NotBe(Guid.Empty);
        }
        finally
        {
            await PaymentTestDataHelper.CleanupAsync(GetConnectionString(), context);
        }
    }

    /// <summary>
    /// Verifies BRD 10.7.4 and SDD 9.6 idempotent replay through the authoritative v1.2 routine.
    /// </summary>
    [Fact]
    public async Task CreateOrReusePaymentAttemptAsync_returns_reused_on_same_idempotency_key()
    {
        var context = PaymentTestContext.Create(
            nameof(CreateOrReusePaymentAttemptAsync_returns_reused_on_same_idempotency_key));

        await PaymentTestDataHelper.ResetAndSeedAsync(
            GetConnectionString(),
            context,
            "Seed data for create-or-reuse DB routine gateway tests");

        try
        {
        var gateway = CreateGateway();
        var idempotencyKey = $"itest-idem-{Guid.NewGuid():N}";

        var first = await gateway.CreateOrReusePaymentAttemptAsync(
            new CreateOrReusePaymentAttemptDbRequest
            {
                ParkingSessionId = context.ParkingSessionId,
                TariffSnapshotId = context.TariffSnapshotId,
                PaymentProviderCode = "GCASH",
                IdempotencyKey = idempotencyKey,
                RequestedBy = "integration-test",
                CorrelationId = context.CorrelationId,
                RequestedAt = DateTimeOffset.UtcNow
            },
            CancellationToken.None);

        var second = await gateway.CreateOrReusePaymentAttemptAsync(
            new CreateOrReusePaymentAttemptDbRequest
            {
                ParkingSessionId = context.ParkingSessionId,
                TariffSnapshotId = context.TariffSnapshotId,
                PaymentProviderCode = "GCASH",
                IdempotencyKey = idempotencyKey,
                RequestedBy = "integration-test",
                CorrelationId = context.CorrelationId,
                RequestedAt = DateTimeOffset.UtcNow
            },
            CancellationToken.None);

        first.OutcomeCode.Should().Be("CREATED");
        second.OutcomeCode.Should().Be("REUSED_BY_IDEMPOTENCY_KEY");
        second.WasReused.Should().BeTrue();
        second.PaymentAttemptId.Should().Be(first.PaymentAttemptId);
        }
        finally
        {
            await PaymentTestDataHelper.CleanupAsync(GetConnectionString(), context);
        }
    }

    /// <summary>
    /// Verifies BRD 10.7.4 and SDD 9.6 active-attempt rejection for competing idempotency keys.
    /// </summary>
    [Fact]
    public async Task CreateOrReusePaymentAttemptAsync_returns_active_attempt_exists_on_different_idempotency_key()
    {
        var context = PaymentTestContext.Create(
            nameof(CreateOrReusePaymentAttemptAsync_returns_active_attempt_exists_on_different_idempotency_key));

        await PaymentTestDataHelper.ResetAndSeedAsync(
            GetConnectionString(),
            context,
            "Seed data for create-or-reuse DB routine gateway tests");

        try
        {
        var gateway = CreateGateway();

        var first = await gateway.CreateOrReusePaymentAttemptAsync(
            new CreateOrReusePaymentAttemptDbRequest
            {
                ParkingSessionId = context.ParkingSessionId,
                TariffSnapshotId = context.TariffSnapshotId,
                PaymentProviderCode = "GCASH",
                IdempotencyKey = $"itest-idem-{Guid.NewGuid():N}",
                RequestedBy = "integration-test",
                CorrelationId = context.CorrelationId,
                RequestedAt = DateTimeOffset.UtcNow
            },
            CancellationToken.None);

        var second = await gateway.CreateOrReusePaymentAttemptAsync(
            new CreateOrReusePaymentAttemptDbRequest
            {
                ParkingSessionId = context.ParkingSessionId,
                TariffSnapshotId = context.TariffSnapshotId,
                PaymentProviderCode = "GCASH",
                IdempotencyKey = $"itest-idem-{Guid.NewGuid():N}",
                RequestedBy = "integration-test",
                CorrelationId = context.CorrelationId,
                RequestedAt = DateTimeOffset.UtcNow
            },
            CancellationToken.None);

        first.OutcomeCode.Should().Be("CREATED");
        second.OutcomeCode.Should().Be("ACTIVE_ATTEMPT_EXISTS");
        second.FailureCode.Should().BeNull();
        }
        finally
        {
            await PaymentTestDataHelper.CleanupAsync(GetConnectionString(), context);
        }
    }

    private static IPaymentAttemptDbRoutineGateway CreateGateway()
    {
        return new PaymentAttemptDbRoutineGateway(GetConnectionString());
    }

    private static string GetConnectionString()
    {
        return CentralPmsIntegrationTestConfiguration.RequireDatabaseConnectionString();
    }
}
