using ExitPass.PaymentOrchestrator.Application.Abstractions.Persistence;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Providers;
using ExitPass.PaymentOrchestrator.Contracts.Providers;
using ExitPass.PaymentOrchestrator.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace ExitPass.PaymentOrchestrator.IntegrationTests.Persistence;

/// <summary>
/// Contract tests for provider session persistence SQL against the locked v1.2 database DDL
/// plus the authorized v1.3 WebPay AUB QRPh additive patch.
/// </summary>
public sealed class ProviderSessionRepositorySqlContractTests
{
    private static string ConnectionString =>
        Environment.GetEnvironmentVariable("EXITPASS_TEST_MAIN_DB")
        ?? Environment.GetEnvironmentVariable("EXITPASS_INTEGRATION_DB")
        ?? Environment.GetEnvironmentVariable("EXITPASS_TEST_DB_CONNECTION_STRING")
        ?? Environment.GetEnvironmentVariable("ConnectionStrings__MainDatabase")
        ?? throw new InvalidOperationException("Payment Orchestrator persistence tests require a main database connection string.");

    /// <summary>
    /// Verifies provider session persistence resolves payment rails by the v1.2 rail_code column.
    /// </summary>
    [Fact]
    public async Task ProviderSessionRepository_ResolvesPaymentRailByV12RailCode()
    {
        var repositorySource = await File.ReadAllTextAsync(ResolveRepoPath(Path.Combine(
            "src",
            "Services",
            "PaymentOrchestrator",
            "src",
            "ExitPass.PaymentOrchestrator.Infrastructure",
            "Persistence",
            "ProviderSessionRepository.cs")));
        var ddl = await File.ReadAllTextAsync(ResolveRepoPath("ExitPass_Full_Database_Creation_DDL_v1.2.sql"));
        var aubQrphPatch = await File.ReadAllTextAsync(ResolveRepoPath(Path.Combine(
            "infra",
            "db",
            "patches",
            "ExitPass_WebPayAubQrphProviderFallback_v1.3.sql")));
        var payMongoRailPatch = await File.ReadAllTextAsync(ResolveRepoPath(Path.Combine(
            "infra",
            "db",
            "patches",
            "ExitPass_PayMongoPaymentRailReferenceData_v1.2.sql")));

        Assert.Contains("rail_code varchar(64) NOT NULL", ddl, StringComparison.Ordinal);
        Assert.DoesNotContain("payment_rail_code", ExtractPaymentRailsDdl(ddl), StringComparison.Ordinal);

        var providerSessionsDdl = ExtractProviderSessionsDdl(ddl);
        Assert.Contains("provider_session_ref varchar(128)", providerSessionsDdl, StringComparison.Ordinal);
        Assert.DoesNotContain("provider_payment_ref", providerSessionsDdl, StringComparison.Ordinal);

        Assert.Contains("where rail_code = @rail_code", repositorySource, StringComparison.Ordinal);
        Assert.Contains("command.Parameters.AddWithValue(\"rail_code\", paymentRailCode)", repositorySource, StringComparison.Ordinal);
        Assert.DoesNotContain("payment_rail_code", repositorySource, StringComparison.Ordinal);
        Assert.Contains("provider_session_ref", repositorySource, StringComparison.Ordinal);
        Assert.DoesNotContain("provider_payment_ref", repositorySource, StringComparison.Ordinal);
        AssertInsertColumnsExistInProviderSessionsSchema(repositorySource, providerSessionsDdl, aubQrphPatch);

        Assert.Contains("UPDATE payments.payment_rails", payMongoRailPatch, StringComparison.Ordinal);
        Assert.DoesNotContain("SET\r\n    payment_rail_id", payMongoRailPatch, StringComparison.Ordinal);
        Assert.DoesNotContain("SET\n    payment_rail_id", payMongoRailPatch, StringComparison.Ordinal);
        Assert.Contains("INSERT INTO payments.payment_rails", payMongoRailPatch, StringComparison.Ordinal);
        Assert.Contains("payment_rail_id", payMongoRailPatch, StringComparison.Ordinal);
        Assert.Contains("rail_code", payMongoRailPatch, StringComparison.Ordinal);
        Assert.Contains("rail_name", payMongoRailPatch, StringComparison.Ordinal);
        Assert.Contains("provider_code", payMongoRailPatch, StringComparison.Ordinal);
        Assert.Contains("rail_type", payMongoRailPatch, StringComparison.Ordinal);
        Assert.Contains("supported_currency_code", payMongoRailPatch, StringComparison.Ordinal);
        Assert.Contains("rail_status", payMongoRailPatch, StringComparison.Ordinal);
        Assert.Contains("is_primary", payMongoRailPatch, StringComparison.Ordinal);
        Assert.Contains("is_fallback", payMongoRailPatch, StringComparison.Ordinal);
        Assert.Contains("effective_from", payMongoRailPatch, StringComparison.Ordinal);
        Assert.Contains("effective_to", payMongoRailPatch, StringComparison.Ordinal);
        Assert.Contains("created_at", payMongoRailPatch, StringComparison.Ordinal);
        Assert.Contains("updated_at", payMongoRailPatch, StringComparison.Ordinal);
        Assert.Contains("row_version", payMongoRailPatch, StringComparison.Ordinal);
        Assert.Contains("WHERE rail_code = 'PAYMONGO_CHECKOUT_SESSION'", payMongoRailPatch, StringComparison.Ordinal);
        Assert.Contains("'PAYMONGO_CHECKOUT_SESSION'", payMongoRailPatch, StringComparison.Ordinal);
        Assert.Contains("'PayMongo Checkout Session'", payMongoRailPatch, StringComparison.Ordinal);
        Assert.Contains("'PAYMONGO'", payMongoRailPatch, StringComparison.Ordinal);
        Assert.Contains("'HOSTED_CHECKOUT'", payMongoRailPatch, StringComparison.Ordinal);
        Assert.Contains("'ACTIVE'", payMongoRailPatch, StringComparison.Ordinal);
        Assert.Contains("WHERE NOT EXISTS", payMongoRailPatch, StringComparison.Ordinal);
        Assert.DoesNotContain("ON CONFLICT", payMongoRailPatch, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Verifies missing payment rails continue to produce a deterministic repository error.
    /// </summary>
    [Fact]
    public async Task ProviderSessionRepository_MissingRailErrorNamesRailCode()
    {
        var repositorySource = await File.ReadAllTextAsync(ResolveRepoPath(Path.Combine(
            "src",
            "Services",
            "PaymentOrchestrator",
            "src",
            "ExitPass.PaymentOrchestrator.Infrastructure",
            "Persistence",
            "ProviderSessionRepository.cs")));

        Assert.Contains("No active payment rail found for rail_code", repositorySource, StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies provider callback persistence retains the exact bounded body and headers,
    /// rather than only hashes that cannot support later signature re-verification.
    /// </summary>
    [Fact]
    public async Task ProviderWebhookEventRepository_RetainsExactCallbackEvidence()
    {
        var repositorySource = await File.ReadAllTextAsync(ResolveRepoPath(Path.Combine(
            "src",
            "Services",
            "PaymentOrchestrator",
            "src",
            "ExitPass.PaymentOrchestrator.Infrastructure",
            "Persistence",
            "ProviderWebhookEventRepository.cs")));
        var aubQrphPatch = await File.ReadAllTextAsync(ResolveRepoPath(Path.Combine(
            "infra",
            "db",
            "patches",
            "ExitPass_WebPayAubQrphProviderFallback_v1.3.sql")));

        Assert.Contains("ADD COLUMN IF NOT EXISTS payload_body text", aubQrphPatch, StringComparison.Ordinal);
        Assert.Contains("ADD COLUMN IF NOT EXISTS headers_json jsonb", aubQrphPatch, StringComparison.Ordinal);
        Assert.Contains("@payload_body", repositorySource, StringComparison.Ordinal);
        Assert.Contains("@headers_json", repositorySource, StringComparison.Ordinal);
        Assert.Contains("record.RawBodyJson", repositorySource, StringComparison.Ordinal);
        Assert.Contains("record.RawHeadersJson", repositorySource, StringComparison.Ordinal);
        Assert.DoesNotContain("AddWithValue(\"payload_storage_ref\", DBNull.Value)", repositorySource, StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies PayMongo hosted checkout provider sessions persist against the v1.2 provider_sessions table.
    /// </summary>
    [Fact]
    public async Task ProviderSessionRepository_AddAsync_PersistsPayMongoHostedCheckoutSessionAgainstV12Schema()
    {
        await ApplySqlFileAsync(Path.Combine("infra", "db", "seed", "ExitPass_Reference_Data_v1.2.sql"));
        await ApplySqlFileAsync(Path.Combine("infra", "db", "patches", "ExitPass_PayMongoPaymentRailReferenceData_v1.2.sql"));
        await ApplySqlFileAsync(Path.Combine("infra", "db", "patches", "ExitPass_PaymentProviderRoutingPolicy_v1.2.sql"));
        await ApplySqlFileAsync(Path.Combine("infra", "db", "patches", "ExitPass_WebPayAubQrphProviderFallback_v1.3.sql"));

        var serviceIdentityId = await QueryGuidAsync(
            "select service_identity_id from identity.service_identities where service_identity_code = 'payment-orchestrator';");
        var vendorSystemId = await QueryGuidAsync(
            "select vendor_system_id from integration.vendor_systems where vendor_code = 'MOCK_VENDOR_PMS' and environment_code = 'DEV';");
        var siteGroupId = await QueryGuidAsync(
            "select site_group_id from sites.site_groups where site_group_code = 'DEV_PROPERTY';");
        var siteId = await QueryGuidAsync(
            """
            select s.site_id
            from sites.sites s
            join sites.site_groups sg on sg.site_group_id = s.site_group_id
            where sg.site_group_code = 'DEV_PROPERTY'
              and s.site_code = 'DEV_PARKING';
            """);
        var parkingSessionId = Guid.NewGuid();
        var tariffSnapshotId = Guid.NewGuid();
        var paymentAttemptId = Guid.NewGuid();
        var providerSessionRecordId = Guid.NewGuid();
        var correlationId = Guid.NewGuid();
        var idempotencyKey = $"provider-session-{Guid.NewGuid():N}";

        await InsertPaymentAttemptFixtureAsync(
            parkingSessionId,
            tariffSnapshotId,
            paymentAttemptId,
            vendorSystemId,
            siteGroupId,
            siteId,
            serviceIdentityId);

        try
        {
            var repository = new ProviderSessionRepository(
                CreateConfiguration(),
                NullLogger<ProviderSessionRepository>.Instance);

            var record = new ProviderSessionRecord(
                providerSessionRecordId,
                paymentAttemptId,
                "PAYMONGO",
                "PAYMONGO_CHECKOUT_SESSION",
                "cs_test_checkout_123",
                "pi_test_123",
                "PENDING_PROVIDER",
                "https://checkout.paymongo.test/session/cs_test_checkout_123",
                null,
                DateTimeOffset.UtcNow.AddMinutes(30),
                idempotencyKey,
                correlationId,
                "{\"AmountMinor\":12500,\"Currency\":\"PHP\"}",
                "{\"data\":{\"id\":\"cs_test_checkout_123\"}}",
                DateTimeOffset.UtcNow);

            await repository.AddAsync(record, CancellationToken.None);

            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """
                select
                    ps.provider_session_ref,
                    ps.provider_transaction_ref,
                    ps.idempotency_key,
                    ps.session_status,
                    ps.currency_code,
                    ps.amount,
                    ps.checkout_url,
                    ps.correlation_id,
                    pr.rail_code
                from payments.provider_sessions ps
                join payments.payment_rails pr on pr.payment_rail_id = ps.payment_rail_id
                where ps.provider_session_id = @provider_session_id;
                """,
                connection);
            command.Parameters.AddWithValue("provider_session_id", providerSessionRecordId);

            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("cs_test_checkout_123", reader.GetString(reader.GetOrdinal("provider_session_ref")));
            Assert.Equal("pi_test_123", reader.GetString(reader.GetOrdinal("provider_transaction_ref")));
            Assert.Equal(idempotencyKey, reader.GetString(reader.GetOrdinal("idempotency_key")));
            Assert.Equal("PENDING", reader.GetString(reader.GetOrdinal("session_status")));
            Assert.Equal("PHP", reader.GetString(reader.GetOrdinal("currency_code")));
            Assert.Equal(12500m, reader.GetDecimal(reader.GetOrdinal("amount")));
            Assert.Equal("https://checkout.paymongo.test/session/cs_test_checkout_123", reader.GetString(reader.GetOrdinal("checkout_url")));
            Assert.Equal(correlationId, reader.GetGuid(reader.GetOrdinal("correlation_id")));
            Assert.Equal("PAYMONGO_CHECKOUT_SESSION", reader.GetString(reader.GetOrdinal("rail_code")));
        }
        finally
        {
            await DeletePaymentAttemptFixtureAsync(providerSessionRecordId, paymentAttemptId, tariffSnapshotId, parkingSessionId);
        }
    }

    /// <summary>
    /// Verifies webhook read and update operations locate the provider session by its
    /// persisted rail instead of selecting an unrelated active rail for the provider.
    /// </summary>
    [Fact]
    public async Task ProviderSessionRepository_WebhookLookup_WhenProviderHasMultipleActiveRails_UsesPersistedSessionRail()
    {
        await ApplySqlFileAsync(Path.Combine("infra", "db", "seed", "ExitPass_Reference_Data_v1.2.sql"));
        await ApplySqlFileAsync(Path.Combine("infra", "db", "patches", "ExitPass_PayMongoPaymentRailReferenceData_v1.2.sql"));
        await ApplySqlFileAsync(Path.Combine("infra", "db", "patches", "ExitPass_PaymentProviderRoutingPolicy_v1.2.sql"));
        await ApplySqlFileAsync(Path.Combine("infra", "db", "patches", "ExitPass_WebPayAubQrphProviderFallback_v1.3.sql"));

        var serviceIdentityId = await QueryGuidAsync(
            "select service_identity_id from identity.service_identities where service_identity_code = 'payment-orchestrator';");
        var vendorSystemId = await QueryGuidAsync(
            "select vendor_system_id from integration.vendor_systems where vendor_code = 'MOCK_VENDOR_PMS' and environment_code = 'DEV';");
        var siteGroupId = await QueryGuidAsync(
            "select site_group_id from sites.site_groups where site_group_code = 'DEV_PROPERTY';");
        var siteId = await QueryGuidAsync(
            """
            select s.site_id
            from sites.sites s
            join sites.site_groups sg on sg.site_group_id = s.site_group_id
            where sg.site_group_code = 'DEV_PROPERTY'
              and s.site_code = 'DEV_PARKING';
            """);
        var parkingSessionId = Guid.NewGuid();
        var tariffSnapshotId = Guid.NewGuid();
        var paymentAttemptId = Guid.NewGuid();
        var providerSessionRecordId = Guid.NewGuid();
        var competingRailId = Guid.NewGuid();
        var providerSessionRef = $"cs_multi_rail_{Guid.NewGuid():N}";

        await InsertPaymentAttemptFixtureAsync(
            parkingSessionId,
            tariffSnapshotId,
            paymentAttemptId,
            vendorSystemId,
            siteGroupId,
            siteId,
            serviceIdentityId);

        try
        {
            var repository = new ProviderSessionRepository(
                CreateConfiguration(),
                NullLogger<ProviderSessionRepository>.Instance);

            await repository.AddAsync(
                new ProviderSessionRecord(
                    providerSessionRecordId,
                    paymentAttemptId,
                    "PAYMONGO",
                    "PAYMONGO_CHECKOUT_SESSION",
                    providerSessionRef,
                    providerSessionRef,
                    "PENDING_PROVIDER",
                    $"https://checkout.paymongo.test/session/{providerSessionRef}",
                    null,
                    DateTimeOffset.UtcNow.AddMinutes(30),
                    $"multi-rail-{Guid.NewGuid():N}",
                    Guid.NewGuid(),
                    "{\"AmountMinor\":12500,\"Currency\":\"PHP\"}",
                    $"{{\"data\":{{\"id\":\"{providerSessionRef}\"}}}}",
                    DateTimeOffset.UtcNow,
                    12500,
                    "PHP"),
                CancellationToken.None);

            await InsertCompetingProviderRailAsync(competingRailId, serviceIdentityId);

            var persisted = await repository.FindByProviderSessionIdAsync(
                "PAYMONGO",
                providerSessionRef,
                CancellationToken.None);

            Assert.NotNull(persisted);
            Assert.Equal(providerSessionRecordId, persisted!.ProviderSessionRecordId);
            Assert.Equal(paymentAttemptId, persisted.PaymentAttemptId);
            Assert.Equal("PAYMONGO", persisted.ProviderCode);
            Assert.Equal("PAYMONGO_CHECKOUT_SESSION", persisted.ProviderProduct);
            Assert.Equal(providerSessionRef, persisted.ProviderSessionId);

            var wrongProvider = await repository.FindByProviderSessionIdAsync(
                "AUB",
                providerSessionRef,
                CancellationToken.None);

            Assert.Null(wrongProvider);

            await repository.MarkWebhookOutcomeAsync(
                "PAYMONGO",
                providerSessionRef,
                "pay_multi_rail_001",
                "SUCCEEDED",
                CancellationToken.None);

            var updated = await repository.FindByProviderSessionIdAsync(
                "PAYMONGO",
                providerSessionRef,
                CancellationToken.None);
            Assert.NotNull(updated);
            Assert.Equal("PAID", updated!.SessionStatus);
            Assert.Equal("pay_multi_rail_001", updated.ProviderReference);
        }
        finally
        {
            await DeletePaymentAttemptFixtureAsync(providerSessionRecordId, paymentAttemptId, tariffSnapshotId, parkingSessionId);
            await DeleteProviderRailAsync(competingRailId);
        }
    }

    /// <summary>
    /// Verifies provider initiation reservation persists before provider execution and can be completed in place.
    /// </summary>
    [Fact]
    public async Task ProviderSessionRepository_ReserveAndCompleteInitiation_UpdatesOneProviderSessionRow()
    {
        await ApplySqlFileAsync(Path.Combine("infra", "db", "seed", "ExitPass_Reference_Data_v1.2.sql"));
        await ApplySqlFileAsync(Path.Combine("infra", "db", "patches", "ExitPass_PayMongoPaymentRailReferenceData_v1.2.sql"));
        await ApplySqlFileAsync(Path.Combine("infra", "db", "patches", "ExitPass_PaymentProviderRoutingPolicy_v1.2.sql"));
        await ApplySqlFileAsync(Path.Combine("infra", "db", "patches", "ExitPass_WebPayAubQrphProviderFallback_v1.3.sql"));

        var serviceIdentityId = await QueryGuidAsync(
            "select service_identity_id from identity.service_identities where service_identity_code = 'payment-orchestrator';");
        var vendorSystemId = await QueryGuidAsync(
            "select vendor_system_id from integration.vendor_systems where vendor_code = 'MOCK_VENDOR_PMS' and environment_code = 'DEV';");
        var siteGroupId = await QueryGuidAsync(
            "select site_group_id from sites.site_groups where site_group_code = 'DEV_PROPERTY';");
        var siteId = await QueryGuidAsync(
            """
            select s.site_id
            from sites.sites s
            join sites.site_groups sg on sg.site_group_id = s.site_group_id
            where sg.site_group_code = 'DEV_PROPERTY'
              and s.site_code = 'DEV_PARKING';
            """);
        var parkingSessionId = Guid.NewGuid();
        var tariffSnapshotId = Guid.NewGuid();
        var paymentAttemptId = Guid.NewGuid();
        var providerSessionRecordId = Guid.NewGuid();
        var correlationId = Guid.NewGuid();

        await InsertPaymentAttemptFixtureAsync(
            parkingSessionId,
            tariffSnapshotId,
            paymentAttemptId,
            vendorSystemId,
            siteGroupId,
            siteId,
            serviceIdentityId);

        try
        {
            var repository = new ProviderSessionRepository(
                CreateConfiguration(),
                NullLogger<ProviderSessionRepository>.Instance);

            var reservation = await repository.TryReserveInitiationAsync(
                new ProviderSessionInitiationReservation(
                    providerSessionRecordId,
                    paymentAttemptId,
                    "PAYMONGO_CHECKOUT_SESSION",
                    "provider-initiation-idempotency",
                    correlationId,
                    "{\"AmountMinor\":12500,\"Currency\":\"PHP\"}",
                    12500,
                    "PHP",
                    DateTimeOffset.UtcNow),
                CancellationToken.None);

            Assert.Equal(ProviderSessionInitiationReservationOutcome.Acquired, reservation.Outcome);
            Assert.Equal(providerSessionRecordId, reservation.ProviderSession.ProviderSessionRecordId);
            Assert.Equal(string.Empty, reservation.ProviderSession.ProviderSessionId);
            Assert.Equal("CREATED", reservation.ProviderSession.SessionStatus);

            await repository.MarkInitiationDispatchStartedAsync(
                providerSessionRecordId,
                paymentAttemptId,
                CancellationToken.None);

            await repository.CompleteInitiationAsync(
                providerSessionRecordId,
                new ProviderSessionRecord(
                    providerSessionRecordId,
                    paymentAttemptId,
                    "PAYMONGO",
                    "PAYMONGO_CHECKOUT_SESSION",
                    "cs_test_reserved_001",
                    "pi_test_reserved_001",
                    "PENDING_PROVIDER",
                    "https://checkout.paymongo.test/session/cs_test_reserved_001",
                    null,
                    DateTimeOffset.UtcNow.AddMinutes(30),
                    "provider-initiation-idempotency",
                    correlationId,
                    "{\"AmountMinor\":12500,\"Currency\":\"PHP\"}",
                    "{\"status\":\"0\",\"sign\":\"public-signature\",\"provider_extension\":\"retained\",\"data\":{\"id\":\"cs_test_reserved_001\"}}",
                    DateTimeOffset.UtcNow,
                    12500,
                    "PHP"),
                CancellationToken.None);

            var persisted = await repository.FindLatestByPaymentAttemptIdAsync(paymentAttemptId, CancellationToken.None);

            Assert.NotNull(persisted);
            Assert.Equal(providerSessionRecordId, persisted!.ProviderSessionRecordId);
            Assert.Equal("cs_test_reserved_001", persisted.ProviderSessionId);
            Assert.Equal("https://checkout.paymongo.test/session/cs_test_reserved_001", persisted.RedirectUrl);
            Assert.Equal("PENDING", persisted.SessionStatus);
            using (var requestEvidence = JsonDocument.Parse(persisted.RequestPayloadJson))
            {
                Assert.Equal(12500, requestEvidence.RootElement.GetProperty("AmountMinor").GetInt64());
                Assert.Equal("PHP", requestEvidence.RootElement.GetProperty("Currency").GetString());
            }
            using (var responseEvidence = JsonDocument.Parse(persisted.ResponsePayloadJson))
            {
                Assert.Equal("public-signature", responseEvidence.RootElement.GetProperty("sign").GetString());
                Assert.Equal("retained", responseEvidence.RootElement.GetProperty("provider_extension").GetString());
                Assert.Equal(
                    "cs_test_reserved_001",
                    responseEvidence.RootElement.GetProperty("data").GetProperty("id").GetString());
            }
            Assert.Equal(1, await CountProviderSessionsAsync(paymentAttemptId));
        }
        finally
        {
            await DeletePaymentAttemptFixtureAsync(providerSessionRecordId, paymentAttemptId, tariffSnapshotId, parkingSessionId);
        }
    }

    /// <summary>
    /// Verifies two independent repository instances converge on one durable provider-initiation owner.
    /// </summary>
    [Fact]
    public async Task ProviderSessionRepository_TryReserveInitiationAsync_WhenTwoInstancesRace_CreatesOneDurableOwner()
    {
        await ApplySqlFileAsync(Path.Combine("infra", "db", "seed", "ExitPass_Reference_Data_v1.2.sql"));
        await ApplySqlFileAsync(Path.Combine("infra", "db", "patches", "ExitPass_PayMongoPaymentRailReferenceData_v1.2.sql"));
        await ApplySqlFileAsync(Path.Combine("infra", "db", "patches", "ExitPass_PaymentProviderRoutingPolicy_v1.2.sql"));
        await ApplySqlFileAsync(Path.Combine("infra", "db", "patches", "ExitPass_WebPayAubQrphProviderFallback_v1.3.sql"));

        var serviceIdentityId = await QueryGuidAsync(
            "select service_identity_id from identity.service_identities where service_identity_code = 'payment-orchestrator';");
        var vendorSystemId = await QueryGuidAsync(
            "select vendor_system_id from integration.vendor_systems where vendor_code = 'MOCK_VENDOR_PMS' and environment_code = 'DEV';");
        var siteGroupId = await QueryGuidAsync(
            "select site_group_id from sites.site_groups where site_group_code = 'DEV_PROPERTY';");
        var siteId = await QueryGuidAsync(
            """
            select s.site_id
            from sites.sites s
            join sites.site_groups sg on sg.site_group_id = s.site_group_id
            where sg.site_group_code = 'DEV_PROPERTY'
              and s.site_code = 'DEV_PARKING';
            """);
        var parkingSessionId = Guid.NewGuid();
        var tariffSnapshotId = Guid.NewGuid();
        var paymentAttemptId = Guid.NewGuid();
        var firstProviderSessionRecordId = Guid.NewGuid();
        var secondProviderSessionRecordId = Guid.NewGuid();

        await InsertPaymentAttemptFixtureAsync(
            parkingSessionId,
            tariffSnapshotId,
            paymentAttemptId,
            vendorSystemId,
            siteGroupId,
            siteId,
            serviceIdentityId);

        try
        {
            var firstRepository = new ProviderSessionRepository(
                CreateConfiguration(),
                NullLogger<ProviderSessionRepository>.Instance);
            var secondRepository = new ProviderSessionRepository(
                CreateConfiguration(),
                NullLogger<ProviderSessionRepository>.Instance);

            var first = firstRepository.TryReserveInitiationAsync(
                CreateReservation(firstProviderSessionRecordId, paymentAttemptId),
                CancellationToken.None);
            var second = secondRepository.TryReserveInitiationAsync(
                CreateReservation(secondProviderSessionRecordId, paymentAttemptId),
                CancellationToken.None);

            var results = await Task.WhenAll(first, second);

            Assert.Single(results, result => result.Outcome == ProviderSessionInitiationReservationOutcome.Acquired);
            Assert.Single(results, result => result.Outcome == ProviderSessionInitiationReservationOutcome.Existing);
            Assert.Equal(1, await CountProviderSessionsAsync(paymentAttemptId));
            Assert.All(results, result =>
            {
                Assert.Equal(paymentAttemptId, result.ProviderSession.PaymentAttemptId);
                Assert.Equal("CREATED", result.ProviderSession.SessionStatus);
                Assert.Equal(string.Empty, result.ProviderSession.ProviderSessionId);
            });
        }
        finally
        {
            await DeletePaymentAttemptFixtureAsync(firstProviderSessionRecordId, paymentAttemptId, tariffSnapshotId, parkingSessionId);
            await DeleteProviderSessionAsync(secondProviderSessionRecordId);
        }
    }

    private static void AssertInsertColumnsExistInProviderSessionsSchema(
        string repositorySource,
        string providerSessionsDdl,
        string aubQrphPatch)
    {
        var match = Regex.Match(
            repositorySource,
            @"insert into payments\.provider_sessions\s*\((?<columns>.*?)\)\s*values",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        Assert.True(match.Success, "ProviderSessionRepository provider_sessions insert column list was not found.");

        var columnList = match.Groups["columns"].Value;
        var insertColumns = columnList
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(column => column.Trim())
            .ToArray();

        foreach (var column in insertColumns)
        {
            var inBaseline = providerSessionsDdl.Contains($"{column} ", StringComparison.Ordinal);
            var inV13Patch = aubQrphPatch.Contains($"ADD COLUMN IF NOT EXISTS {column} ", StringComparison.Ordinal);
            Assert.True(
                inBaseline || inV13Patch,
                $"Provider session column '{column}' was absent from both the locked v1.2 table and the authorized v1.3 patch.");
        }
    }

    private static string ExtractPaymentRailsDdl(string ddl)
    {
        var start = ddl.IndexOf("CREATE TABLE IF NOT EXISTS payments.payment_rails", StringComparison.Ordinal);
        Assert.True(start >= 0, "payments.payment_rails DDL was not found.");

        var end = ddl.IndexOf("-- ------------------------------------------------------------\r\n-- payments.provider_sessions", start, StringComparison.Ordinal);
        if (end < 0)
        {
            end = ddl.IndexOf("-- ------------------------------------------------------------\n-- payments.provider_sessions", start, StringComparison.Ordinal);
        }

        Assert.True(end > start, "payments.payment_rails DDL end marker was not found.");
        return ddl[start..end];
    }

    private static string ExtractProviderSessionsDdl(string ddl)
    {
        var start = ddl.IndexOf("CREATE TABLE IF NOT EXISTS payments.provider_sessions", StringComparison.Ordinal);
        Assert.True(start >= 0, "payments.provider_sessions DDL was not found.");

        var end = ddl.IndexOf("-- ------------------------------------------------------------\r\n-- payments.provider_callbacks", start, StringComparison.Ordinal);
        if (end < 0)
        {
            end = ddl.IndexOf("-- ------------------------------------------------------------\n-- payments.provider_callbacks", start, StringComparison.Ordinal);
        }

        Assert.True(end > start, "payments.provider_sessions DDL end marker was not found.");
        return ddl[start..end];
    }

    private static IConfiguration CreateConfiguration()
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:MainDatabase"] = ConnectionString
            })
            .Build();
    }

    private static async Task ApplySqlFileAsync(string relativePath)
    {
        var sql = await File.ReadAllTextAsync(ResolveRepoPath(relativePath));

        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<Guid> QueryGuidAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        var scalar = await command.ExecuteScalarAsync();
        Assert.IsType<Guid>(scalar);
        return (Guid)scalar;
    }

    private static ProviderSessionInitiationReservation CreateReservation(
        Guid providerSessionRecordId,
        Guid paymentAttemptId)
    {
        return new ProviderSessionInitiationReservation(
            providerSessionRecordId,
            paymentAttemptId,
            "PAYMONGO_CHECKOUT_SESSION",
            "provider-initiation-idempotency",
            Guid.NewGuid(),
            "{\"AmountMinor\":12500,\"Currency\":\"PHP\"}",
            12500,
            "PHP",
            DateTimeOffset.UtcNow);
    }

    private static async Task<int> CountProviderSessionsAsync(Guid paymentAttemptId)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "select count(*) from payments.provider_sessions where payment_attempt_id = @payment_attempt_id;",
            connection);
        command.Parameters.AddWithValue("payment_attempt_id", paymentAttemptId);
        var scalar = await command.ExecuteScalarAsync();
        return Convert.ToInt32(scalar);
    }

    private static async Task DeleteProviderSessionAsync(Guid providerSessionRecordId)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "delete from payments.provider_sessions where provider_session_id = @provider_session_id;",
            connection);
        command.Parameters.AddWithValue("provider_session_id", providerSessionRecordId);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task InsertCompetingProviderRailAsync(Guid paymentRailId, Guid serviceIdentityId)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            insert into payments.payment_rails (
                payment_rail_id, rail_code, rail_name, provider_code, rail_type,
                supported_currency_code, rail_status, is_primary, is_fallback,
                effective_from, created_by_service_identity_id, updated_by_service_identity_id)
            values (
                @payment_rail_id, @rail_code, 'PayMongo competing active rail', 'PAYMONGO',
                'HOSTED_CHECKOUT', 'PHP', 'ACTIVE', true, false,
                now() + interval '1 day', @service_identity_id, @service_identity_id);
            """,
            connection);
        command.Parameters.AddWithValue("payment_rail_id", paymentRailId);
        command.Parameters.AddWithValue("rail_code", $"PAYMONGO_COMPETING_{paymentRailId:N}");
        command.Parameters.AddWithValue("service_identity_id", serviceIdentityId);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task DeleteProviderRailAsync(Guid paymentRailId)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "delete from payments.payment_rails where payment_rail_id = @payment_rail_id;",
            connection);
        command.Parameters.AddWithValue("payment_rail_id", paymentRailId);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Verifies diagnostic-only persistence leaves the pending business state unchanged and
    /// fails closed after either prior diagnostics or stronger verified provider evidence.
    /// </summary>
    [Fact]
    public async Task ProviderSessionRepository_DiagnosticOnlyWrite_PreservesStateAndCannotOverwriteStrongerEvidence()
    {
        await ApplySqlFileAsync(Path.Combine("infra", "db", "seed", "ExitPass_Reference_Data_v1.2.sql"));
        await ApplySqlFileAsync(Path.Combine("infra", "db", "patches", "ExitPass_PayMongoPaymentRailReferenceData_v1.2.sql"));
        await ApplySqlFileAsync(Path.Combine("infra", "db", "patches", "ExitPass_PaymentProviderRoutingPolicy_v1.2.sql"));
        await ApplySqlFileAsync(Path.Combine("infra", "db", "patches", "ExitPass_WebPayAubQrphProviderFallback_v1.3.sql"));

        var serviceIdentityId = await QueryGuidAsync(
            "select service_identity_id from identity.service_identities where service_identity_code = 'payment-orchestrator';");
        var vendorSystemId = await QueryGuidAsync(
            "select vendor_system_id from integration.vendor_systems where vendor_code = 'MOCK_VENDOR_PMS' and environment_code = 'DEV';");
        var siteGroupId = await QueryGuidAsync(
            "select site_group_id from sites.site_groups where site_group_code = 'DEV_PROPERTY';");
        var siteId = await QueryGuidAsync(
            """
            select s.site_id
            from sites.sites s
            join sites.site_groups sg on sg.site_group_id = s.site_group_id
            where sg.site_group_code = 'DEV_PROPERTY'
              and s.site_code = 'DEV_PARKING';
            """);
        var parkingSessionId = Guid.NewGuid();
        var tariffSnapshotId = Guid.NewGuid();
        var paymentAttemptId = Guid.NewGuid();
        var providerSessionRecordId = Guid.NewGuid();
        var correlationId = Guid.NewGuid();
        var observedAt = DateTimeOffset.Parse("2026-12-04T00:36:59.652Z");

        await InsertPaymentAttemptFixtureAsync(
            parkingSessionId,
            tariffSnapshotId,
            paymentAttemptId,
            vendorSystemId,
            siteGroupId,
            siteId,
            serviceIdentityId);

        try
        {
            var repository = new ProviderSessionRepository(
                CreateConfiguration(),
                NullLogger<ProviderSessionRepository>.Instance);
            await repository.TryReserveInitiationAsync(
                new ProviderSessionInitiationReservation(
                    providerSessionRecordId,
                    paymentAttemptId,
                    "PAYMONGO_CHECKOUT_SESSION",
                    "diagnostic-only-idempotency",
                    correlationId,
                    "{\"AmountMinor\":5000,\"Currency\":\"PHP\"}",
                    5000,
                    "PHP",
                    observedAt,
                    ParkingSessionId: parkingSessionId),
                CancellationToken.None);
            await repository.MarkInitiationDispatchStartedAsync(
                providerSessionRecordId,
                paymentAttemptId,
                CancellationToken.None);

            var evidence = new ProviderPaymentInitiationDiagnosticEvidence(
                "PAYMONGO_REQUEST_REJECTED",
                ProviderPaymentInitiationFailureClassification.SecurityOrConfiguration,
                401,
                "PAYMONGO_ERROR_ENVELOPE_VALID",
                "synthetic_unsupported_auth",
                "CREATE",
                "CREATE_HTTP_RESPONSE",
                HasCompleteErrorEnvelope: true,
                HasContradictoryProviderOrderEvidence: false,
                ObservedAtUtc: observedAt,
                CorrelationId: correlationId,
                ProviderStatus: "0",
                ProviderMessage: "Communication accepted",
                ProviderResultCode: "ORDER_AUTHORIZATION_MISSING",
                ProviderErrorCode: "PARENT_NOT_AUTHORIZED",
                ProviderErrorMessage: "Parent merchant do not have order authorisation",
                ProviderSignatureState: "VERIFIED",
                ProviderTextVerification: "VERIFIED");

            Assert.True(await repository.TryRecordInitiationFailureDiagnosticsAsync(
                providerSessionRecordId,
                paymentAttemptId,
                evidence,
                CancellationToken.None));

            var persisted = await repository.FindLatestByPaymentAttemptIdAsync(
                paymentAttemptId,
                CancellationToken.None);
            Assert.NotNull(persisted);
            Assert.Equal("CREATED", persisted!.SessionStatus);
            Assert.Equal("DISPATCHING", persisted.DispatchState);
            var originalDiagnostics = persisted.ResponsePayloadJson;
            using (var document = JsonDocument.Parse(originalDiagnostics))
            {
                var root = document.RootElement;
                Assert.Equal("SECURITY_OR_CONFIGURATION", root.GetProperty("failure_classification").GetString());
                Assert.Equal(401, root.GetProperty("provider_http_status").GetInt32());
                Assert.Equal("PAYMONGO_ERROR_ENVELOPE_VALID", root.GetProperty("provider_diagnostic_code").GetString());
                Assert.Equal("synthetic_unsupported_auth", root.GetProperty("provider_reason_code").GetString());
                Assert.Equal("CREATE", root.GetProperty("provider_operation").GetString());
                Assert.True(root.GetProperty("error_envelope_complete").GetBoolean());
                Assert.False(root.GetProperty("contradictory_order_evidence").GetBoolean());
                Assert.Equal(providerSessionRecordId, root.GetProperty("provider_session_record_id").GetGuid());
                Assert.Equal(paymentAttemptId, root.GetProperty("payment_attempt_id").GetGuid());
                Assert.Equal(correlationId, root.GetProperty("correlation_id").GetGuid());
                Assert.Equal("0", root.GetProperty("provider_status").GetString());
                Assert.Equal("Communication accepted", root.GetProperty("provider_message").GetString());
                Assert.Equal("ORDER_AUTHORIZATION_MISSING", root.GetProperty("provider_result_code").GetString());
                Assert.Equal("PARENT_NOT_AUTHORIZED", root.GetProperty("provider_error_code").GetString());
                Assert.Equal("Parent merchant do not have order authorisation", root.GetProperty("provider_error_message").GetString());
                Assert.Equal("VERIFIED", root.GetProperty("provider_signature_state").GetString());
                Assert.Equal("VERIFIED", root.GetProperty("provider_text_verification").GetString());
                Assert.Equal(observedAt, root.GetProperty("observed_at_utc").GetDateTimeOffset());
            }

            Assert.False(await repository.TryRecordInitiationFailureDiagnosticsAsync(
                providerSessionRecordId,
                paymentAttemptId,
                evidence,
                CancellationToken.None));

            await repository.MarkVerifiedOutcomeByRecordIdAsync(
                providerSessionRecordId,
                "pay_test_stronger_evidence",
                "PAID",
                CancellationToken.None);
            Assert.False(await repository.TryRecordInitiationFailureDiagnosticsAsync(
                providerSessionRecordId,
                paymentAttemptId,
                evidence with { ProviderReasonCode = "different_diagnostic" },
                CancellationToken.None));

            var afterStrongerEvidence = await repository.FindLatestByPaymentAttemptIdAsync(
                paymentAttemptId,
                CancellationToken.None);
            Assert.NotNull(afterStrongerEvidence);
            Assert.Equal("PAID", afterStrongerEvidence!.SessionStatus);
            Assert.Equal("pay_test_stronger_evidence", afterStrongerEvidence.ProviderReference);
            Assert.Equal(originalDiagnostics, afterStrongerEvidence.ResponsePayloadJson);
        }
        finally
        {
            await DeletePaymentAttemptFixtureAsync(providerSessionRecordId, paymentAttemptId, tariffSnapshotId, parkingSessionId);
        }
    }

    /// <summary>
    /// Verifies a verified failed PayMongo attempt remains as audit evidence while one AUB
    /// session acquires collectible ownership on a distinct governed replacement attempt.
    /// </summary>
    [Fact]
    public async Task ProviderSessionRepository_VerifiedPayMongoRejection_PreservesPrimaryAndAllowsAubOnReplacementAttempt()
    {
        await ApplySqlFileAsync(Path.Combine("infra", "db", "seed", "ExitPass_Reference_Data_v1.2.sql"));
        await ApplySqlFileAsync(Path.Combine("infra", "db", "patches", "ExitPass_PayMongoPaymentRailReferenceData_v1.2.sql"));
        await ApplySqlFileAsync(Path.Combine("infra", "db", "patches", "ExitPass_PaymentProviderRoutingPolicy_v1.2.sql"));
        await ApplySqlFileAsync(Path.Combine("infra", "db", "patches", "ExitPass_WebPayAubQrphProviderFallback_v1.3.sql"));

        var serviceIdentityId = await QueryGuidAsync(
            "select service_identity_id from identity.service_identities where service_identity_code = 'payment-orchestrator';");
        var vendorSystemId = await QueryGuidAsync(
            "select vendor_system_id from integration.vendor_systems where vendor_code = 'MOCK_VENDOR_PMS' and environment_code = 'DEV';");
        var siteGroupId = await QueryGuidAsync(
            "select site_group_id from sites.site_groups where site_group_code = 'DEV_PROPERTY';");
        var siteId = await QueryGuidAsync(
            """
            select s.site_id
            from sites.sites s
            join sites.site_groups sg on sg.site_group_id = s.site_group_id
            where sg.site_group_code = 'DEV_PROPERTY'
              and s.site_code = 'DEV_PARKING';
            """);
        var parkingSessionId = Guid.NewGuid();
        var primaryTariffSnapshotId = Guid.NewGuid();
        var replacementTariffSnapshotId = Guid.NewGuid();
        var primaryPaymentAttemptId = Guid.NewGuid();
        var replacementPaymentAttemptId = Guid.NewGuid();
        var payMongoSessionRecordId = Guid.NewGuid();
        var aubSessionRecordId = Guid.NewGuid();
        var observedAt = DateTimeOffset.Parse("2026-12-04T00:36:59.652Z");

        try
        {
            await InsertPaymentAttemptFixtureAsync(
                parkingSessionId,
                primaryTariffSnapshotId,
                primaryPaymentAttemptId,
                vendorSystemId,
                siteGroupId,
                siteId,
                serviceIdentityId);
            await FailPrimaryAndInsertReplacementPaymentAttemptFixtureAsync(
                parkingSessionId,
                primaryPaymentAttemptId,
                replacementTariffSnapshotId,
                replacementPaymentAttemptId,
                vendorSystemId,
                serviceIdentityId);

            var repository = new ProviderSessionRepository(
                CreateConfiguration(),
                NullLogger<ProviderSessionRepository>.Instance);
            var primary = await repository.TryReserveInitiationAsync(
                new ProviderSessionInitiationReservation(
                    payMongoSessionRecordId,
                    primaryPaymentAttemptId,
                    "PAYMONGO_CHECKOUT_SESSION",
                    "failed-primary-paymongo",
                    Guid.NewGuid(),
                    "{\"AmountMinor\":5000,\"Currency\":\"PHP\"}",
                    5000,
                    "PHP",
                    observedAt,
                    FallbackProviderCode: "AUB",
                    ParkingSessionId: parkingSessionId),
                CancellationToken.None);
            Assert.Equal(ProviderSessionInitiationReservationOutcome.Acquired, primary.Outcome);
            await repository.MarkInitiationDispatchStartedAsync(
                payMongoSessionRecordId,
                primaryPaymentAttemptId,
                CancellationToken.None);
            await repository.MarkInitiationRejectedAfterDispatchAsync(
                payMongoSessionRecordId,
                primaryPaymentAttemptId,
                new ProviderPaymentInitiationDiagnosticEvidence(
                    "PAYMONGO_CREATE_REJECTED_NO_ORDER",
                    ProviderPaymentInitiationFailureClassification.VerifiedCreateRejectedNoOrder,
                    401,
                    "PAYMONGO_ERROR_ENVELOPE_VALID",
                    "api_key_not_found",
                    "CREATE",
                    "CREATE_HTTP_RESPONSE",
                    HasCompleteErrorEnvelope: true,
                    HasContradictoryProviderOrderEvidence: false,
                    ObservedAtUtc: observedAt),
                CancellationToken.None);

            var secondary = await repository.TryReserveInitiationAsync(
                new ProviderSessionInitiationReservation(
                    aubSessionRecordId,
                    replacementPaymentAttemptId,
                    ProviderProductCode.AubQrPh,
                    "replacement-attempt-aub",
                    Guid.NewGuid(),
                    "{\"AmountMinor\":5000,\"Currency\":\"PHP\"}",
                    5000,
                    "PHP",
                    observedAt.AddSeconds(1),
                    MerchantProfileCode: "AUB_DEV",
                    ProviderEnvironment: "TEST",
                    MerchantOrderReference: $"EP{replacementPaymentAttemptId:N}",
                    FallbackProviderCode: null,
                    ParkingSessionId: parkingSessionId),
                CancellationToken.None);

            Assert.Equal(ProviderSessionInitiationReservationOutcome.Acquired, secondary.Outcome);
            Assert.Equal(replacementPaymentAttemptId, secondary.ProviderSession.PaymentAttemptId);
            Assert.Equal(ProviderProductCode.AubQrPh, secondary.ProviderSession.ProviderProduct);
            Assert.Equal(1, await CountProviderSessionsAsync(primaryPaymentAttemptId));
            Assert.Equal(1, await CountProviderSessionsAsync(replacementPaymentAttemptId));
            var persistedPrimary = await repository.FindLatestByPaymentAttemptIdAsync(
                primaryPaymentAttemptId,
                CancellationToken.None);
            Assert.NotNull(persistedPrimary);
            Assert.Equal(payMongoSessionRecordId, persistedPrimary!.ProviderSessionRecordId);
            Assert.Equal("FAILED", persistedPrimary.SessionStatus);
            Assert.Equal("DISPATCH_CONFIRMED", persistedPrimary.DispatchState);
            var latest = await repository.FindLatestByPaymentAttemptIdAsync(
                replacementPaymentAttemptId,
                CancellationToken.None);
            Assert.NotNull(latest);
            Assert.Equal(aubSessionRecordId, latest!.ProviderSessionRecordId);
            Assert.Equal("CREATED", latest.SessionStatus);
        }
        finally
        {
            await DeleteReplacementPaymentAttemptFixtureAsync(
                payMongoSessionRecordId,
                aubSessionRecordId,
                primaryPaymentAttemptId,
                replacementPaymentAttemptId,
                primaryTariffSnapshotId,
                replacementTariffSnapshotId,
                parkingSessionId);
        }
    }

    private static async Task FailPrimaryAndInsertReplacementPaymentAttemptFixtureAsync(
        Guid parkingSessionId,
        Guid primaryPaymentAttemptId,
        Guid replacementTariffSnapshotId,
        Guid replacementPaymentAttemptId,
        Guid vendorSystemId,
        Guid serviceIdentityId)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            update core.payment_attempts
            set attempt_status = 'FAILED'
            where payment_attempt_id = @primary_payment_attempt_id;

            update core.tariff_snapshots as snapshot
            set snapshot_status = 'CONSUMED',
                consumed_at = coalesce(snapshot.consumed_at, now()),
                updated_at = now(),
                row_version = snapshot.row_version + 1
            from core.payment_attempts as attempt
            where attempt.payment_attempt_id = @primary_payment_attempt_id
              and snapshot.tariff_snapshot_id = attempt.tariff_snapshot_id;

            insert into core.tariff_snapshots (
                tariff_snapshot_id,
                parking_session_id,
                vendor_system_id,
                currency_code,
                gross_amount,
                statutory_discount_amount,
                coupon_discount_amount,
                net_amount,
                snapshot_status,
                calculated_at,
                expires_at,
                created_by_service_identity_id
            )
            values (
                @replacement_tariff_snapshot_id,
                @parking_session_id,
                @vendor_system_id,
                'PHP',
                12500,
                0,
                0,
                12500,
                'ACTIVE',
                now(),
                now() + interval '30 minutes',
                @service_identity_id
            );

            insert into core.payment_attempts (
                payment_attempt_id,
                parking_session_id,
                tariff_snapshot_id,
                idempotency_key,
                currency_code,
                amount,
                attempt_status,
                requested_at,
                expires_at,
                created_by_service_identity_id
            )
            values (
                @replacement_payment_attempt_id,
                @parking_session_id,
                @replacement_tariff_snapshot_id,
                @replacement_idempotency_key,
                'PHP',
                12500,
                'REQUESTED',
                now(),
                now() + interval '30 minutes',
                @service_identity_id
            );
            """,
            connection);
        command.Parameters.AddWithValue("parking_session_id", parkingSessionId);
        command.Parameters.AddWithValue("primary_payment_attempt_id", primaryPaymentAttemptId);
        command.Parameters.AddWithValue("replacement_tariff_snapshot_id", replacementTariffSnapshotId);
        command.Parameters.AddWithValue("replacement_payment_attempt_id", replacementPaymentAttemptId);
        command.Parameters.AddWithValue("replacement_idempotency_key", $"replacement-payment-attempt-{replacementPaymentAttemptId:N}");
        command.Parameters.AddWithValue("vendor_system_id", vendorSystemId);
        command.Parameters.AddWithValue("service_identity_id", serviceIdentityId);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task InsertPaymentAttemptFixtureAsync(
        Guid parkingSessionId,
        Guid tariffSnapshotId,
        Guid paymentAttemptId,
        Guid vendorSystemId,
        Guid siteGroupId,
        Guid siteId,
        Guid serviceIdentityId)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            insert into core.parking_sessions (
                parking_session_id,
                site_group_id,
                site_id,
                vendor_system_id,
                vendor_session_ref,
                session_status,
                created_by_service_identity_id
            )
            values (
                @parking_session_id,
                @site_group_id,
                @site_id,
                @vendor_system_id,
                @vendor_session_ref,
                'ACTIVE',
                @service_identity_id
            );

            insert into core.tariff_snapshots (
                tariff_snapshot_id,
                parking_session_id,
                vendor_system_id,
                currency_code,
                gross_amount,
                statutory_discount_amount,
                coupon_discount_amount,
                net_amount,
                snapshot_status,
                calculated_at,
                expires_at,
                created_by_service_identity_id
            )
            values (
                @tariff_snapshot_id,
                @parking_session_id,
                @vendor_system_id,
                'PHP',
                12500,
                0,
                0,
                12500,
                'ACTIVE',
                now(),
                now() + interval '30 minutes',
                @service_identity_id
            );

            insert into core.payment_attempts (
                payment_attempt_id,
                parking_session_id,
                tariff_snapshot_id,
                idempotency_key,
                currency_code,
                amount,
                attempt_status,
                requested_at,
                expires_at,
                created_by_service_identity_id
            )
            values (
                @payment_attempt_id,
                @parking_session_id,
                @tariff_snapshot_id,
                @payment_attempt_idempotency_key,
                'PHP',
                12500,
                'PENDING_PROVIDER',
                now(),
                now() + interval '30 minutes',
                @service_identity_id
            );
            """,
            connection);

        command.Parameters.AddWithValue("parking_session_id", parkingSessionId);
        command.Parameters.AddWithValue("site_group_id", siteGroupId);
        command.Parameters.AddWithValue("site_id", siteId);
        command.Parameters.AddWithValue("vendor_system_id", vendorSystemId);
        command.Parameters.AddWithValue("vendor_session_ref", $"session-{Guid.NewGuid():N}");
        command.Parameters.AddWithValue("service_identity_id", serviceIdentityId);
        command.Parameters.AddWithValue("tariff_snapshot_id", tariffSnapshotId);
        command.Parameters.AddWithValue("payment_attempt_id", paymentAttemptId);
        command.Parameters.AddWithValue("payment_attempt_idempotency_key", $"payment-attempt-{Guid.NewGuid():N}");
        await command.ExecuteNonQueryAsync();
    }

    private static async Task DeletePaymentAttemptFixtureAsync(
        Guid providerSessionRecordId,
        Guid paymentAttemptId,
        Guid tariffSnapshotId,
        Guid parkingSessionId)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            delete from payments.provider_sessions
            where provider_session_id = @provider_session_id
               or payment_attempt_id = @payment_attempt_id;
            delete from core.payment_attempts where payment_attempt_id = @payment_attempt_id;
            delete from core.tariff_snapshots where tariff_snapshot_id = @tariff_snapshot_id;
            delete from core.parking_sessions where parking_session_id = @parking_session_id;
            """,
            connection);
        command.Parameters.AddWithValue("provider_session_id", providerSessionRecordId);
        command.Parameters.AddWithValue("payment_attempt_id", paymentAttemptId);
        command.Parameters.AddWithValue("tariff_snapshot_id", tariffSnapshotId);
        command.Parameters.AddWithValue("parking_session_id", parkingSessionId);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task DeleteReplacementPaymentAttemptFixtureAsync(
        Guid primaryProviderSessionRecordId,
        Guid replacementProviderSessionRecordId,
        Guid primaryPaymentAttemptId,
        Guid replacementPaymentAttemptId,
        Guid primaryTariffSnapshotId,
        Guid replacementTariffSnapshotId,
        Guid parkingSessionId)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            delete from payments.provider_sessions
            where provider_session_id in (@primary_provider_session_id, @replacement_provider_session_id)
               or payment_attempt_id in (@primary_payment_attempt_id, @replacement_payment_attempt_id);
            delete from core.payment_attempts
            where payment_attempt_id in (@primary_payment_attempt_id, @replacement_payment_attempt_id);
            delete from core.tariff_snapshots
            where tariff_snapshot_id in (@primary_tariff_snapshot_id, @replacement_tariff_snapshot_id);
            delete from core.parking_sessions where parking_session_id = @parking_session_id;
            """,
            connection);
        command.Parameters.AddWithValue("primary_provider_session_id", primaryProviderSessionRecordId);
        command.Parameters.AddWithValue("replacement_provider_session_id", replacementProviderSessionRecordId);
        command.Parameters.AddWithValue("primary_payment_attempt_id", primaryPaymentAttemptId);
        command.Parameters.AddWithValue("replacement_payment_attempt_id", replacementPaymentAttemptId);
        command.Parameters.AddWithValue("primary_tariff_snapshot_id", primaryTariffSnapshotId);
        command.Parameters.AddWithValue("replacement_tariff_snapshot_id", replacementTariffSnapshotId);
        command.Parameters.AddWithValue("parking_session_id", parkingSessionId);
        await command.ExecuteNonQueryAsync();
    }

    private static string ResolveRepoPath(string relativePath)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);

        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new FileNotFoundException($"Could not locate repository path '{relativePath}'.");
    }
}
