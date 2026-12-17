using ExitPass.CentralPms.Application.ManagementPlatform;
using Npgsql;
using NpgsqlTypes;

namespace ExitPass.CentralPms.Infrastructure.ManagementPlatform;

/// <summary>
/// Resolves the dedicated PITX report permission against the current Management Platform human session and Site grants.
/// </summary>
/// <remarks>
/// ExitPass v1.3 owner-authorized feature extension: PITX Submission Report. No confirmed BRD or SDD
/// section governs this extension, so this source intentionally does not invent a section reference.
///
/// Authority boundary: SYSTEM_ADMINISTRATOR is accepted only through an effective GLOBAL grant. An
/// OPERATIONS_SUPERVISOR is accepted only through an effective SITE grant. No client-supplied
/// role, permission, or scope header participates in this resolution.
/// </remarks>
public sealed class PostgresManagementPitxSubmissionAuthorizationRepository
    : IManagementPitxSubmissionAuthorizationRepository
{
    private readonly string _connectionString;

    public PostgresManagementPitxSubmissionAuthorizationRepository(string connectionString)
    {
        _connectionString = !string.IsNullOrWhiteSpace(connectionString)
            ? connectionString
            : throw new ArgumentException("Connection string is required.", nameof(connectionString));
    }

    public async Task<ManagementPitxSubmissionAuthorizationResult> ResolveSitesAsync(
        ManagementPitxSubmissionActor actor,
        string permission,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(permission, ManagementPitxSubmissionReportingValues.Permission, StringComparison.Ordinal))
        {
            return new ManagementPitxSubmissionAuthorizationResult(ManagementPitxSubmissionAuthorizationStatus.Denied, []);
        }

        const string sql = """
            WITH valid_actor AS (
                SELECT 1
                FROM identity.human_sessions session
                JOIN identity.users user_record ON user_record.user_id = session.user_id
                WHERE session.human_session_id = @human_session_id
                  AND session.user_id = @actor_user_id
                  AND session.session_audience = 'MANAGEMENT_PLATFORM'
                  AND session.session_status = 'ACTIVE'
                  AND session.idle_expires_at > now()
                  AND session.absolute_expires_at > now()
                  AND session.authorization_epoch_snapshot = user_record.authorization_epoch
                  AND session.credential_version_snapshot = user_record.credential_version
                  AND user_record.user_status = 'ACTIVE'
                  AND user_record.effective_from <= now()
                  AND (user_record.effective_to IS NULL OR user_record.effective_to > now())
            ), permitted_roles AS (
                SELECT role_assignment.user_role_id, role_record.role_code
                FROM valid_actor
                JOIN identity.user_roles role_assignment ON role_assignment.user_id = @actor_user_id
                JOIN identity.roles role_record ON role_record.role_id = role_assignment.role_id
                JOIN identity.role_permissions role_permission ON role_permission.role_id = role_record.role_id
                JOIN identity.permissions permission_record ON permission_record.permission_id = role_permission.permission_id
                WHERE role_assignment.assignment_status = 'ACTIVE'
                  AND role_assignment.effective_from <= now()
                  AND (role_assignment.effective_to IS NULL OR role_assignment.effective_to > now())
                  AND role_assignment.revoked_at IS NULL
                  AND role_record.role_status = 'ACTIVE'
                  AND role_record.effective_from <= now()
                  AND (role_record.effective_to IS NULL OR role_record.effective_to > now())
                  AND role_record.role_code IN ('SYSTEM_ADMINISTRATOR', 'OPERATIONS_SUPERVISOR')
                  AND role_permission.binding_status = 'ACTIVE'
                  AND role_permission.effective_from <= now()
                  AND (role_permission.effective_to IS NULL OR role_permission.effective_to > now())
                  AND role_permission.revoked_at IS NULL
                  AND permission_record.permission_status = 'ACTIVE'
                  AND permission_record.permission_code = @permission_code
            ), grants AS (
                SELECT permitted.role_code,
                       scope_grant.scope_type::text AS scope_type,
                       scope_grant.site_id,
                       scope_grant.site_group_id
                FROM permitted_roles permitted
                JOIN identity.user_role_scope_grants scope_grant
                  ON scope_grant.user_role_id = permitted.user_role_id
                WHERE scope_grant.grant_status = 'ACTIVE'
                  AND scope_grant.effective_from <= now()
                  AND (scope_grant.effective_to IS NULL OR scope_grant.effective_to > now())
                  AND scope_grant.revoked_at IS NULL
            ), authorized_sites AS (
                SELECT DISTINCT site.site_id, site.site_name, site.site_code,
                       site_group.site_group_id, site_group.site_group_name, site_group.site_group_code
                FROM sites.sites site
                JOIN sites.site_groups site_group ON site_group.site_group_id = site.site_group_id
                JOIN grants grant_record ON
                    (grant_record.role_code = 'SYSTEM_ADMINISTRATOR' AND grant_record.scope_type = 'GLOBAL')
                    OR
                    (grant_record.role_code = 'OPERATIONS_SUPERVISOR'
                     AND grant_record.scope_type = 'SITE'
                     AND grant_record.site_id = site.site_id)
                WHERE site.site_status = 'ACTIVE'
                  AND site.effective_from <= now()
                  AND (site.effective_to IS NULL OR site.effective_to > now())
                  AND site_group.site_group_status = 'ACTIVE'
                  AND site_group.effective_from <= now()
                  AND (site_group.effective_to IS NULL OR site_group.effective_to > now())
            )
            SELECT site_id,
                   COALESCE(NULLIF(site_name, ''), NULLIF(site_code, ''), site_id::text),
                   site_group_id,
                   COALESCE(NULLIF(site_group_name, ''), NULLIF(site_group_code, ''), site_group_id::text)
            FROM authorized_sites
            ORDER BY site_name, site_code, site_id;
            """;

        try
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("human_session_id", actor.HumanSessionId);
            command.Parameters.AddWithValue("actor_user_id", actor.UserId);
            command.Parameters.AddWithValue("permission_code", permission);

            var sites = new List<ManagementPitxSubmissionSite>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                sites.Add(new ManagementPitxSubmissionSite(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetGuid(2),
                    reader.GetString(3)));
            }

            return sites.Count == 0
                ? new ManagementPitxSubmissionAuthorizationResult(ManagementPitxSubmissionAuthorizationStatus.Denied, [])
                : new ManagementPitxSubmissionAuthorizationResult(ManagementPitxSubmissionAuthorizationStatus.Resolved, sites);
        }
        catch (NpgsqlException)
        {
            return new ManagementPitxSubmissionAuthorizationResult(ManagementPitxSubmissionAuthorizationStatus.SourceUnavailable, []);
        }
    }

    public async Task RecordAuditAsync(ManagementPitxSubmissionAuditRecord record, CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO audit.audit_events (
                audit_event_id,
                event_type,
                event_category,
                event_result,
                event_reason_code,
                target_entity_type,
                target_entity_id,
                related_entity_type,
                related_entity_id,
                source_schema,
                source_service_name,
                source_channel,
                actor_user_id,
                summary,
                details_ref,
                occurred_at,
                recorded_at,
                correlation_id,
                created_at)
            VALUES (
                gen_random_uuid(),
                @event_type,
                'SECURITY_RELEVANT',
                @event_result::audit.audit_event_result_enum,
                @reason_code,
                @target_entity_type,
                @target_id,
                @related_entity_type,
                @related_id,
                'reporting',
                'central-pms',
                'MANAGEMENT_PLATFORM',
                @actor_user_id,
                @summary,
                @details_ref,
                @occurred_at,
                now(),
                @correlation_id,
                now());
            """;

        try
        {
            var entities = ResolveAuditEntityReferences(record);
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("event_type", record.EventType);
            command.Parameters.AddWithValue("event_result", record.Result);
            command.Parameters.AddWithValue("reason_code", record.ReasonCode);
            command.Parameters.AddWithValue("target_entity_type", entities.TargetEntityType);
            command.Parameters.Add("target_id", NpgsqlDbType.Uuid).Value =
                (object?)entities.TargetEntityId ?? DBNull.Value;
            command.Parameters.AddWithValue("related_entity_type", entities.RelatedEntityType);
            command.Parameters.Add("related_id", NpgsqlDbType.Uuid).Value = entities.RelatedEntityId;
            command.Parameters.AddWithValue("actor_user_id", record.ActorUserId);
            command.Parameters.AddWithValue("summary", $"PITX submission report read; result {record.Result}; reason {record.ReasonCode}.");
            command.Parameters.Add("details_ref", NpgsqlDbType.Varchar).Value =
                (object?)entities.DetailsReference ?? DBNull.Value;
            command.Parameters.AddWithValue("occurred_at", record.OccurredAt);
            command.Parameters.AddWithValue("correlation_id", record.CorrelationId);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (NpgsqlException ex)
        {
            throw new ManagementPitxSubmissionSourceUnavailableException("The PITX report audit source is unavailable.", ex);
        }
    }

    private static AuditEntityReferences ResolveAuditEntityReferences(ManagementPitxSubmissionAuditRecord record)
    {
        if (record.SiteId.HasValue)
        {
            return new AuditEntityReferences(
                "Site",
                record.SiteId,
                "HumanSession",
                record.HumanSessionId,
                BuildDeliveryReference(record.DeliveryId));
        }

        return new AuditEntityReferences(
            "PitxSubmissionReport",
            null,
            "HumanSession",
            record.HumanSessionId,
            BuildDeliveryReference(record.DeliveryId));
    }

    private static string? BuildDeliveryReference(Guid? deliveryId) =>
        deliveryId.HasValue ? $"pitx-submission-delivery:{deliveryId.Value:D}" : null;

    private sealed record AuditEntityReferences(
        string TargetEntityType,
        Guid? TargetEntityId,
        string RelatedEntityType,
        Guid RelatedEntityId,
        string? DetailsReference);
}
