namespace ExitPass.CentralPms.Application.ManagementPlatform;

/// <summary>
/// Authorizes and projects the bounded PITX submission report for Management Platform users.
/// </summary>
/// <remarks>
/// ExitPass v1.3 owner-authorized feature extension: PITX Submission Report. No confirmed BRD or SDD
/// section governs this extension, so this source intentionally does not invent a section reference.
///
/// Authority boundary: this service authorizes the human and Site before the PITX source is called. It never
/// submits, observes, retries, grants, or mutates a middleware delivery.
/// </remarks>
public sealed class ManagementPitxSubmissionReportingService : IManagementPitxSubmissionReportingService
{
    private readonly IManagementPitxSubmissionAuthorizationRepository _authorization;
    private readonly IManagementPitxSubmissionSource _source;
    private readonly ManagementPitxSubmissionReportingOptions _options;
    private readonly TimeProvider _timeProvider;

    public ManagementPitxSubmissionReportingService(
        IManagementPitxSubmissionAuthorizationRepository authorization,
        IManagementPitxSubmissionSource source,
        ManagementPitxSubmissionReportingOptions options,
        TimeProvider timeProvider)
    {
        _authorization = authorization;
        _source = source;
        _options = options;
        _timeProvider = timeProvider;
    }

    public async Task<ManagementPitxSubmissionReportingResult<IReadOnlyList<ManagementPitxSubmissionSite>>> ListSitesAsync(
        ManagementPitxSubmissionActor actor,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
        {
            return ManagementPitxSubmissionReportingResult<IReadOnlyList<ManagementPitxSubmissionSite>>.Failed(
                ManagementPitxSubmissionReportingOutcome.FeatureDisabled,
                correlationId,
                ManagementPitxSubmissionReportingValues.FeatureDisabled,
                "PITX submission reporting is not enabled in this environment.");
        }

        var authorization = await _authorization.ResolveSitesAsync(
            actor,
            ManagementPitxSubmissionReportingValues.Permission,
            cancellationToken).ConfigureAwait(false);

        if (authorization.Status != ManagementPitxSubmissionAuthorizationStatus.Resolved || authorization.Sites.Count == 0)
        {
            var sourceUnavailable = authorization.Status == ManagementPitxSubmissionAuthorizationStatus.SourceUnavailable;
            await AuditAsync(
                "PITX_SUBMISSION_REPORT_SITES_READ",
                sourceUnavailable ? "FAILED" : "DENIED",
                sourceUnavailable ? "AUTHORIZATION_SOURCE_UNAVAILABLE" : "PERMISSION_OR_SCOPE_DENIED",
                actor,
                null,
                null,
                correlationId,
                cancellationToken).ConfigureAwait(false);
            return authorization.Status == ManagementPitxSubmissionAuthorizationStatus.SourceUnavailable
                ? Unavailable<IReadOnlyList<ManagementPitxSubmissionSite>>(correlationId)
                : Forbidden<IReadOnlyList<ManagementPitxSubmissionSite>>(correlationId);
        }

        await AuditAsync("PITX_SUBMISSION_REPORT_SITES_READ", "SUCCESS", "AUTHORIZED_SITES_RETURNED", actor, null, null, correlationId, cancellationToken).ConfigureAwait(false);
        return ManagementPitxSubmissionReportingResult<IReadOnlyList<ManagementPitxSubmissionSite>>.Succeeded(
            authorization.Sites.OrderBy(site => site.DisplayName, StringComparer.Ordinal).ToArray(),
            correlationId);
    }

    public async Task<ManagementPitxSubmissionReportingResult<ManagementPitxSubmissionReport>> ReadAsync(
        ManagementPitxSubmissionActor actor,
        ManagementPitxSubmissionQuery query,
        CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
        {
            return ManagementPitxSubmissionReportingResult<ManagementPitxSubmissionReport>.Failed(
                ManagementPitxSubmissionReportingOutcome.FeatureDisabled,
                query.CorrelationId,
                ManagementPitxSubmissionReportingValues.FeatureDisabled,
                "PITX submission reporting is not enabled in this environment.");
        }

        var normalized = Normalize(query);
        if (normalized is null)
        {
            return ManagementPitxSubmissionReportingResult<ManagementPitxSubmissionReport>.Failed(
                ManagementPitxSubmissionReportingOutcome.InvalidRequest,
                query.CorrelationId,
                ManagementPitxSubmissionReportingValues.InvalidRequest,
                "The PITX submission report filters are invalid.");
        }

        var authorization = await _authorization.ResolveSitesAsync(
            actor,
            ManagementPitxSubmissionReportingValues.Permission,
            cancellationToken).ConfigureAwait(false);
        if (authorization.Status == ManagementPitxSubmissionAuthorizationStatus.SourceUnavailable)
        {
            await AuditAsync("PITX_SUBMISSION_REPORT_READ", "FAILED", "AUTHORIZATION_SOURCE_UNAVAILABLE", actor, normalized.SiteId, normalized.DeliveryId, normalized.CorrelationId, cancellationToken).ConfigureAwait(false);
            return Unavailable<ManagementPitxSubmissionReport>(normalized.CorrelationId);
        }

        if (authorization.Status != ManagementPitxSubmissionAuthorizationStatus.Resolved)
        {
            await AuditAsync("PITX_SUBMISSION_REPORT_READ", "DENIED", "PERMISSION_OR_SCOPE_DENIED", actor, normalized.SiteId, normalized.DeliveryId, normalized.CorrelationId, cancellationToken).ConfigureAwait(false);
            return Forbidden<ManagementPitxSubmissionReport>(normalized.CorrelationId);
        }

        var site = authorization.Sites.SingleOrDefault(candidate => candidate.SiteId == normalized.SiteId);
        if (site is null)
        {
            await AuditAsync("PITX_SUBMISSION_REPORT_READ", "DENIED", "SITE_SCOPE_CONCEALED", actor, normalized.SiteId, normalized.DeliveryId, normalized.CorrelationId, cancellationToken).ConfigureAwait(false);
            return NotFound<ManagementPitxSubmissionReport>(normalized.CorrelationId, normalized.DeliveryId.HasValue);
        }

        var endpoint = _options.Endpoints.SingleOrDefault(candidate => candidate.SiteId == site.SiteId);
        if (endpoint is null)
        {
            await AuditAsync("PITX_SUBMISSION_REPORT_READ", "FAILED", "SITE_SOURCE_NOT_CONFIGURED", actor, site.SiteId, normalized.DeliveryId, normalized.CorrelationId, cancellationToken).ConfigureAwait(false);
            return Unavailable<ManagementPitxSubmissionReport>(normalized.CorrelationId);
        }

        var offset = checked((normalized.Page - 1) * normalized.PageSize);
        var sourceRequest = new ManagementPitxSubmissionSourceRequest(
            endpoint.SourceInstanceId,
            endpoint.SitePosServerId,
            endpoint.FiscalIdentityId,
            endpoint.StreamId,
            endpoint.Currency.Trim().ToUpperInvariant(),
            endpoint.ConfigurationRevision.Trim(),
            normalized.FromBusinessDate,
            normalized.ThroughBusinessDate,
            normalized.InvoiceNumber,
            normalized.TerminalId,
            normalized.State,
            normalized.Search,
            normalized.DeliveryId,
            normalized.DeliveryId.HasValue ? 1 : normalized.PageSize,
            normalized.DeliveryId.HasValue ? 0 : offset,
            normalized.HistoryLimit,
            normalized.HistoryOffset,
            _options.ObservationStaleAfterSeconds);

        ManagementPitxSubmissionSourceResult sourceResult;
        try
        {
            sourceResult = await _source.ReadAsync(
                site.SiteId,
                sourceRequest,
                normalized.CorrelationId,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ManagementPitxSubmissionSourceUnavailableException)
        {
            await AuditAsync("PITX_SUBMISSION_REPORT_READ", "FAILED", "SOURCE_UNAVAILABLE", actor, site.SiteId, normalized.DeliveryId, normalized.CorrelationId, cancellationToken).ConfigureAwait(false);
            return Unavailable<ManagementPitxSubmissionReport>(normalized.CorrelationId);
        }

        if (sourceResult.Availability == ManagementPitxSubmissionSourceAvailability.NotFound)
        {
            await AuditAsync("PITX_SUBMISSION_REPORT_READ", "DENIED", "ENTRY_NOT_FOUND_OR_DENIED", actor, site.SiteId, normalized.DeliveryId, normalized.CorrelationId, cancellationToken).ConfigureAwait(false);
            return NotFound<ManagementPitxSubmissionReport>(normalized.CorrelationId, normalized.DeliveryId.HasValue);
        }

        if (sourceResult.Availability != ManagementPitxSubmissionSourceAvailability.Available ||
            sourceResult.Data is null ||
            !SourceBindingMatches(sourceResult.Data, sourceRequest, sourceResult.GeneratedAtUtc))
        {
            await AuditAsync("PITX_SUBMISSION_REPORT_READ", "FAILED", "SOURCE_RESPONSE_UNAVAILABLE_OR_INVALID", actor, site.SiteId, normalized.DeliveryId, normalized.CorrelationId, cancellationToken).ConfigureAwait(false);
            return Unavailable<ManagementPitxSubmissionReport>(normalized.CorrelationId);
        }

        if (normalized.DeliveryId.HasValue &&
            (sourceResult.Data.Rows.Count != 1 ||
             sourceResult.Data.Rows[0].DeliveryId != normalized.DeliveryId ||
             sourceResult.Data.History is not { } history ||
             history.EventId != sourceResult.Data.Rows[0].EventId ||
             history.DeliveryId != normalized.DeliveryId ||
             history.Offset != normalized.HistoryOffset ||
             history.Limit != normalized.HistoryLimit ||
             history.Attempts.Any(attempt => !string.Equals(
                 attempt.DeliveryId,
                 normalized.DeliveryId.Value.ToString("D"),
                 StringComparison.OrdinalIgnoreCase))))
        {
            await AuditAsync("PITX_SUBMISSION_REPORT_READ", "DENIED", "DETAIL_BINDING_MISMATCH", actor, site.SiteId, normalized.DeliveryId, normalized.CorrelationId, cancellationToken).ConfigureAwait(false);
            return NotFound<ManagementPitxSubmissionReport>(normalized.CorrelationId, true);
        }

        var report = new ManagementPitxSubmissionReport(
            ManagementPitxSubmissionReportingValues.ContractVersion,
            ManagementPitxSubmissionReportingValues.ReportId,
            _options.EnvironmentName.Trim(),
            site,
            new ManagementPitxSubmissionRequestedFilters(
                normalized.FromBusinessDate,
                normalized.ThroughBusinessDate,
                normalized.InvoiceNumber,
                normalized.TerminalId,
                normalized.State,
                normalized.Search),
            sourceResult.GeneratedAtUtc,
            sourceResult.Data.CutoffUtc,
            sourceResult.Data.Monitoring,
            sourceResult.Data.Coverage,
            sourceResult.Data.Summary,
            normalized.DeliveryId.HasValue ? 1 : normalized.Page,
            sourceResult.Data.Limit,
            sourceResult.Data.HasMore,
            sourceResult.Data.Rows,
            sourceResult.Data.History,
            sourceResult.Data.Limitation,
            normalized.CorrelationId);

        await AuditAsync(
            "PITX_SUBMISSION_REPORT_READ",
            "SUCCESS",
            sourceResult.Data.Monitoring.Stale ? "STALE_REPORT_RETURNED" : "REPORT_RETURNED",
            actor,
            site.SiteId,
            normalized.DeliveryId,
            normalized.CorrelationId,
            cancellationToken).ConfigureAwait(false);
        return ManagementPitxSubmissionReportingResult<ManagementPitxSubmissionReport>.Succeeded(report, normalized.CorrelationId);
    }

    private static ManagementPitxSubmissionQuery? Normalize(ManagementPitxSubmissionQuery query)
    {
        if (query.SiteId == Guid.Empty || query.CorrelationId == Guid.Empty ||
            query.Page is < 1 or > 1_000_000 || query.PageSize is < 1 or > 100 ||
            query.HistoryOffset < 0 || query.HistoryLimit is < 1 or > 200 ||
            (query.DeliveryId.HasValue && query.DeliveryId.Value == Guid.Empty) ||
            (query.FromBusinessDate.HasValue && query.ThroughBusinessDate.HasValue && query.FromBusinessDate > query.ThroughBusinessDate))
        {
            return null;
        }

        var invoice = NormalizeText(query.InvoiceNumber, 200);
        var search = NormalizeText(query.Search, 80);
        if ((query.InvoiceNumber is not null && invoice is null) || (query.Search is not null && search is null))
        {
            return null;
        }

        string? state = null;
        if (!string.IsNullOrWhiteSpace(query.State))
        {
            state = ManagementPitxSubmissionReportingValues.SupportedStates
                .SingleOrDefault(candidate => string.Equals(candidate, query.State.Trim(), StringComparison.OrdinalIgnoreCase));
            if (state is null)
            {
                return null;
            }
        }

        try
        {
            _ = checked((query.Page - 1) * query.PageSize);
        }
        catch (OverflowException)
        {
            return null;
        }

        return query with { InvoiceNumber = invoice, Search = search, State = state };
    }

    private static string? NormalizeText(string? value, int maximumLength)
    {
        if (value is null)
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.Length is 0 || trimmed.Length > maximumLength || trimmed.Any(char.IsControl))
        {
            return null;
        }

        return trimmed;
    }

    private static bool SourceBindingMatches(
        ManagementPitxSubmissionSourceData data,
        ManagementPitxSubmissionSourceRequest request,
        DateTimeOffset generatedAtUtc)
    {
        if (data.Offset != request.Offset || data.Limit != request.Limit ||
            data.CutoffUtc == default || generatedAtUtc == default || data.CutoffUtc > generatedAtUtc ||
            data.Summary.TotalMatchingRecords < 0 ||
            data.Summary.RecordsWithReceipt < 0 ||
            data.Summary.RecordsWithFinalAcceptance < 0 ||
            data.Summary.RecordsWithReceipt > data.Summary.TotalMatchingRecords ||
            data.Summary.RecordsWithFinalAcceptance > data.Summary.TotalMatchingRecords ||
            data.Summary.PrimaryStates.Count != ManagementPitxSubmissionReportingValues.SupportedStates.Count ||
            ManagementPitxSubmissionReportingValues.SupportedStates.Any(state => !data.Summary.PrimaryStates.ContainsKey(state)) ||
            data.Summary.PrimaryStates.Any(entry =>
                !ManagementPitxSubmissionReportingValues.SupportedStates.Contains(entry.Key) || entry.Value < 0) ||
            !PrimaryStatesReconcile(data.Summary.PrimaryStates.Values, data.Summary.TotalMatchingRecords) ||
            data.Rows.Count > request.Limit ||
            data.Rows.Count > data.Summary.TotalMatchingRecords ||
            data.Offset > data.Summary.TotalMatchingRecords - data.Rows.Count ||
            data.Rows.Any(row =>
                row.StreamId != request.StreamId ||
                !string.Equals(row.Currency, request.Currency, StringComparison.Ordinal) ||
                !ManagementPitxSubmissionReportingValues.SupportedStates.Contains(row.State) ||
                request.FromBusinessDate.HasValue && (!row.BusinessDate.HasValue || row.BusinessDate < request.FromBusinessDate) ||
                request.ThroughBusinessDate.HasValue && (!row.BusinessDate.HasValue || row.BusinessDate > request.ThroughBusinessDate) ||
                request.InvoiceNumber is not null && !string.Equals(row.InvoiceNumber, request.InvoiceNumber, StringComparison.Ordinal) ||
                request.TerminalId.HasValue && row.TerminalId != request.TerminalId ||
                request.State is not null && !string.Equals(row.State, request.State, StringComparison.Ordinal)) ||
            request.DeliveryId.HasValue != (data.History is not null))
        {
            return false;
        }

        return data.Coverage.Count > 0 && data.Coverage.All(coverage =>
            coverage.StreamId == request.StreamId &&
            coverage.SourceInstanceId == request.SourceInstanceId &&
            coverage.SitePosServerId == request.SitePosServerId &&
            coverage.FiscalIdentityId == request.FiscalIdentityId &&
            string.Equals(coverage.Currency, request.Currency, StringComparison.Ordinal));
    }

    private static bool PrimaryStatesReconcile(IEnumerable<long> values, long expected)
    {
        try
        {
            long total = 0;
            foreach (var value in values)
            {
                total = checked(total + value);
            }

            return total == expected;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private Task AuditAsync(
        string eventType,
        string result,
        string reasonCode,
        ManagementPitxSubmissionActor actor,
        Guid? siteId,
        Guid? deliveryId,
        Guid correlationId,
        CancellationToken cancellationToken) =>
        _authorization.RecordAuditAsync(
            new ManagementPitxSubmissionAuditRecord(
                eventType,
                result,
                reasonCode,
                actor.UserId,
                actor.HumanSessionId,
                siteId,
                deliveryId,
                correlationId,
                _timeProvider.GetUtcNow()),
            cancellationToken);

    private static ManagementPitxSubmissionReportingResult<T> Forbidden<T>(Guid correlationId) =>
        ManagementPitxSubmissionReportingResult<T>.Failed(
            ManagementPitxSubmissionReportingOutcome.PermissionOrScopeDenied,
            correlationId,
            ManagementPitxSubmissionReportingValues.PermissionOrScopeDenied,
            "You do not have permission to view the PITX submission report.");

    private static ManagementPitxSubmissionReportingResult<T> NotFound<T>(Guid correlationId, bool detail) =>
        ManagementPitxSubmissionReportingResult<T>.Failed(
            ManagementPitxSubmissionReportingOutcome.NotFound,
            correlationId,
            detail ? ManagementPitxSubmissionReportingValues.EntryNotFoundOrDenied : ManagementPitxSubmissionReportingValues.SiteNotFoundOrDenied,
            "The requested resource is unavailable.");

    private static ManagementPitxSubmissionReportingResult<T> Unavailable<T>(Guid correlationId) =>
        ManagementPitxSubmissionReportingResult<T>.Failed(
            ManagementPitxSubmissionReportingOutcome.SourceUnavailable,
            correlationId,
            ManagementPitxSubmissionReportingValues.SourceUnavailable,
            "The PITX submission reporting source is temporarily unavailable.",
            true);
}
