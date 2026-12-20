using ExitPass.CentralPms.Application.ManagementPlatform;
using ExitPass.CentralPms.Infrastructure.ManagementPlatform;
using ExitPass.CentralPms.IntegrationTests.Shared;
using FluentAssertions;
using Npgsql;
using Xunit;

namespace ExitPass.CentralPms.IntegrationTests.ManagementPlatform;

public sealed class PostgresManagementPitxSubmissionAuthorizationRepositoryIntegrationTests
{
    [Fact]
    public async Task RecordAuditAsync_WritesCanonicalEntityAndContextFields()
    {
        var connectionString = CentralPmsIntegrationTestConfiguration.RequireDatabaseConnectionString();
        var actorUserId = Guid.NewGuid();
        var humanSessionId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        var deliveryId = Guid.NewGuid();
        var correlationId = Guid.NewGuid();
        var occurredAt = DateTimeOffset.Parse("2026-12-18T00:00:00Z");

        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """
                INSERT INTO identity.users (
                    user_id, username, display_name, user_type, user_status, effective_from)
                VALUES (
                    @user_id, @username, 'PITX report audit fixture',
                    'INTERNAL_ADMIN', 'ACTIVE', now());
                """,
                connection);
            command.Parameters.AddWithValue("user_id", actorUserId);
            command.Parameters.AddWithValue("username", $"pitx-report-audit-{actorUserId:N}");
            await command.ExecuteNonQueryAsync();
        }

        try
        {
            var repository = new PostgresManagementPitxSubmissionAuthorizationRepository(connectionString);
            await repository.RecordAuditAsync(
                new ManagementPitxSubmissionAuditRecord(
                    "PITX_SUBMISSION_REPORT_READ",
                    "SUCCESS",
                    "REPORT_RETURNED",
                    actorUserId,
                    humanSessionId,
                    siteId,
                    deliveryId,
                    correlationId,
                    occurredAt),
                CancellationToken.None);

            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """
                SELECT event_type, event_result::text, event_reason_code,
                       target_entity_type, target_entity_id,
                       related_entity_type, related_entity_id,
                       actor_user_id, summary, details_ref,
                       occurred_at, correlation_id
                FROM audit.audit_events
                WHERE correlation_id = @correlation_id;
                """,
                connection);
            command.Parameters.AddWithValue("correlation_id", correlationId);
            await using var reader = await command.ExecuteReaderAsync();

            (await reader.ReadAsync()).Should().BeTrue();
            reader.GetString(0).Should().Be("PITX_SUBMISSION_REPORT_READ");
            reader.GetString(1).Should().Be("SUCCESS");
            reader.GetString(2).Should().Be("REPORT_RETURNED");
            reader.GetString(3).Should().Be("Site");
            reader.GetGuid(4).Should().Be(siteId);
            reader.GetString(5).Should().Be("HumanSession");
            reader.GetGuid(6).Should().Be(humanSessionId);
            reader.GetGuid(7).Should().Be(actorUserId);
            reader.GetString(8).Should().Be("PITX submission report read; result SUCCESS; reason REPORT_RETURNED.");
            reader.GetString(9).Should().Be($"pitx-submission-delivery:{deliveryId:D}");
            reader.GetFieldValue<DateTimeOffset>(10).Should().Be(occurredAt);
            reader.GetGuid(11).Should().Be(correlationId);
            (await reader.ReadAsync()).Should().BeFalse();
        }
        finally
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """
                DELETE FROM audit.audit_events WHERE correlation_id = @correlation_id;
                DELETE FROM identity.users WHERE user_id = @user_id;
                """,
                connection);
            command.Parameters.AddWithValue("correlation_id", correlationId);
            command.Parameters.AddWithValue("user_id", actorUserId);
            await command.ExecuteNonQueryAsync();
        }
    }
}
