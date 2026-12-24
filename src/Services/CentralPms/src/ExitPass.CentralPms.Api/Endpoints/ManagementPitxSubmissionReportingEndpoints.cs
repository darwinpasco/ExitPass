using System.Diagnostics;
using ExitPass.CentralPms.Api.Security;
using ExitPass.CentralPms.Application.ManagementPlatform;
using ExitPass.CentralPms.Application.Security;
using ExitPass.CentralPms.Contracts.Common;
using ExitPass.CentralPms.Contracts.ManagementPlatform;

namespace ExitPass.CentralPms.Api.Endpoints;

/// <summary>
/// Maps the human-authorized, read-only PITX submission report.
/// </summary>
/// <remarks>
/// ExitPass v1.3 owner-authorized feature extension: PITX Submission Report. No confirmed BRD or SDD
/// section governs this extension, so this source intentionally does not invent a section reference.
/// </remarks>
public static class ManagementPitxSubmissionReportingEndpoints
{
    private static readonly ActivitySource ActivitySource = new("ExitPass.CentralPms.Api.ManagementPitxSubmissionReporting");

    public static IEndpointRouteBuilder MapManagementPitxSubmissionReportingEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/v1/management-platform/reports/pitx-submissions")
            .WithTags("ManagementPlatform", "PitxSubmissionReporting");

        group.MapGet("/sites", ListSitesAsync)
            .WithName("ListManagementPitxSubmissionReportSites")
            .WithMetadata(new ReconciliationPolicyMetadata(ManagementPitxSubmissionReportingValues.Policy))
            .Produces<ManagementPitxSubmissionSitesResponse>(StatusCodes.Status200OK)
            .Produces<ErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ErrorResponse>(StatusCodes.Status503ServiceUnavailable);

        group.MapGet("", ListAsync)
            .WithName("ListManagementPitxSubmissions")
            .WithMetadata(new ReconciliationPolicyMetadata(ManagementPitxSubmissionReportingValues.Policy))
            .Produces<ManagementPitxSubmissionReportResponse>(StatusCodes.Status200OK)
            .Produces<ErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<ErrorResponse>(StatusCodes.Status503ServiceUnavailable);

        group.MapGet("/{deliveryId:guid}", DetailAsync)
            .WithName("GetManagementPitxSubmissionDetail")
            .WithMetadata(new ReconciliationPolicyMetadata(ManagementPitxSubmissionReportingValues.Policy))
            .Produces<ManagementPitxSubmissionReportResponse>(StatusCodes.Status200OK)
            .Produces<ErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<ErrorResponse>(StatusCodes.Status503ServiceUnavailable);

        return app;
    }

    private static async Task<IResult> ListSitesAsync(
        HttpRequest request,
        IIdentityAdministrationActorAccessor actorAccessor,
        IManagementPitxSubmissionReportingService service,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        using var activity = StartActivity("HTTP ListManagementPitxSubmissionReportSites", request);
        var correlationId = ResolveCorrelationId(request);
        var actor = ResolveActor(actorAccessor);
        if (actor is null)
        {
            return HumanSessionRequired(correlationId);
        }

        try
        {
            var result = await service.ListSitesAsync(actor, correlationId, cancellationToken).ConfigureAwait(false);
            if (result.Outcome == ManagementPitxSubmissionReportingOutcome.Success && result.Value is not null)
            {
                activity?.SetStatus(ActivityStatusCode.Ok);
                return Results.Ok(new ManagementPitxSubmissionSitesResponse(
                    ManagementPitxSubmissionReportingValues.ContractVersion,
                    result.Value.Select(ToContract).ToArray(),
                    correlationId));
            }

            return ToError(result);
        }
        catch (Exception ex)
        {
            return Unexpected(ex, activity, loggerFactory, correlationId);
        }
    }

    private static Task<IResult> ListAsync(
        HttpRequest request,
        IIdentityAdministrationActorAccessor actorAccessor,
        IManagementPitxSubmissionReportingService service,
        ILoggerFactory loggerFactory,
        Guid? siteReference,
        DateOnly? fromBusinessDate,
        DateOnly? throughBusinessDate,
        string? invoiceNumber,
        Guid? terminalId,
        string? status,
        string? search,
        int page = 1,
        int pageSize = 50,
        CancellationToken cancellationToken = default) =>
        ReadAsync(
            request,
            actorAccessor,
            service,
            loggerFactory,
            siteReference,
            fromBusinessDate,
            throughBusinessDate,
            invoiceNumber,
            terminalId,
            status,
            search,
            page,
            pageSize,
            null,
            0,
            100,
            cancellationToken);

    private static Task<IResult> DetailAsync(
        HttpRequest request,
        IIdentityAdministrationActorAccessor actorAccessor,
        IManagementPitxSubmissionReportingService service,
        ILoggerFactory loggerFactory,
        Guid deliveryId,
        Guid? siteReference,
        int historyOffset = 0,
        int historyLimit = 100,
        CancellationToken cancellationToken = default) =>
        ReadAsync(
            request,
            actorAccessor,
            service,
            loggerFactory,
            siteReference,
            null,
            null,
            null,
            null,
            null,
            null,
            1,
            1,
            deliveryId,
            historyOffset,
            historyLimit,
            cancellationToken);

    private static async Task<IResult> ReadAsync(
        HttpRequest request,
        IIdentityAdministrationActorAccessor actorAccessor,
        IManagementPitxSubmissionReportingService service,
        ILoggerFactory loggerFactory,
        Guid? siteReference,
        DateOnly? fromBusinessDate,
        DateOnly? throughBusinessDate,
        string? invoiceNumber,
        Guid? terminalId,
        string? status,
        string? search,
        int page,
        int pageSize,
        Guid? deliveryId,
        int historyOffset,
        int historyLimit,
        CancellationToken cancellationToken)
    {
        using var activity = StartActivity("HTTP ReadManagementPitxSubmissionReport", request);
        var correlationId = ResolveCorrelationId(request);
        var actor = ResolveActor(actorAccessor);
        if (actor is null)
        {
            return HumanSessionRequired(correlationId);
        }

        if (!siteReference.HasValue || siteReference.Value == Guid.Empty)
        {
            return SafeError(
                StatusCodes.Status400BadRequest,
                ManagementPitxSubmissionReportingValues.InvalidRequest,
                "An explicit authorized Site is required.",
                correlationId,
                false);
        }

        try
        {
            var result = await service.ReadAsync(
                actor,
                new ManagementPitxSubmissionQuery(
                    siteReference.Value,
                    fromBusinessDate,
                    throughBusinessDate,
                    invoiceNumber,
                    terminalId,
                    status,
                    search,
                    page,
                    pageSize,
                    correlationId,
                    deliveryId,
                    historyOffset,
                    historyLimit),
                cancellationToken).ConfigureAwait(false);
            if (result.Outcome == ManagementPitxSubmissionReportingOutcome.Success && result.Value is not null)
            {
                activity?.SetTag("pitx.submission.site_id", result.Value.Site.SiteId);
                activity?.SetTag("pitx.submission.stale", result.Value.Monitoring.Stale);
                activity?.SetTag("pitx.submission.detail", deliveryId.HasValue);
                activity?.SetStatus(ActivityStatusCode.Ok);
                return Results.Ok(ToContract(result.Value));
            }

            return ToError(result);
        }
        catch (Exception ex)
        {
            return Unexpected(ex, activity, loggerFactory, correlationId);
        }
    }

    private static ManagementPitxSubmissionReportResponse ToContract(ManagementPitxSubmissionReport report) =>
        new(
            report.ContractVersion,
            report.ReportId,
            report.Environment,
            ToContract(report.Site),
            new ManagementPitxSubmissionRequestedFiltersDto(
                report.RequestedFilters.FromBusinessDate,
                report.RequestedFilters.ThroughBusinessDate,
                report.RequestedFilters.InvoiceNumber,
                report.RequestedFilters.TerminalId,
                report.RequestedFilters.State,
                report.RequestedFilters.Search),
            report.GeneratedAtUtc,
            report.CutoffUtc,
            new ManagementPitxSubmissionMonitoringDto(
                report.Monitoring.Availability,
                report.Monitoring.ProcessState,
                report.Monitoring.ObservedAtUtc,
                report.Monitoring.Stale,
                report.Monitoring.SourceState,
                report.Monitoring.OutboundState),
            report.Coverage.Select(coverage => new ManagementPitxSubmissionCoverageDto(
                coverage.StreamId,
                coverage.SourceInstanceId,
                coverage.SitePosServerId,
                coverage.FiscalIdentityId,
                coverage.Currency,
                coverage.AcquiredSequence,
                coverage.HighWater,
                coverage.CompletedThrough,
                coverage.ObservedAtUtc,
                coverage.State,
                coverage.Stale,
                coverage.RetainedContiguous,
                coverage.CurrentBoundedCoverage,
                coverage.Limitation)).ToArray(),
            new ManagementPitxSubmissionSummaryDto(
                report.Summary.TotalMatchingRecords,
                report.Summary.PrimaryStates,
                report.Summary.RecordsWithReceipt,
                report.Summary.RecordsWithFinalAcceptance),
            report.Page,
            report.PageSize,
            report.HasMore,
            report.Rows.Select(ToContract).ToArray(),
            report.History is null ? null : ToContract(report.History),
            report.Limitation,
            report.CorrelationId);

    private static ManagementPitxSubmissionSiteDto ToContract(ManagementPitxSubmissionSite site) =>
        new(site.SiteId, site.DisplayName, site.SiteGroupId, site.SiteGroupDisplayName);

    private static ManagementPitxSubmissionRowDto ToContract(ManagementPitxSubmissionRow row) =>
        new(
            row.EventId,
            row.DeliveryId,
            row.StreamId,
            row.SourceSequence,
            row.Operation,
            row.SourceEventReference,
            row.DocumentId,
            row.InvoiceNumber,
            row.BusinessDate,
            row.FiscalNumberAssignedAtUtc,
            row.SourceEffectiveAtUtc,
            row.InvoiceTimestampProvenance,
            row.TerminalId,
            row.Currency,
            row.SourcePaymentChannel,
            ToContract(row.SourcePayable),
            row.SourcePayableUnavailableReason,
            row.State,
            row.LedgerState,
            row.AcquisitionState,
            row.SourceEligibility,
            row.HasReceipt,
            row.ReceiptReference,
            row.HasFinalAcceptance,
            row.FinalEvidenceReference,
            row.EvidenceUnavailableReason,
            row.SubmittedValues.Select(amount => ToContract(amount)!).ToArray(),
            row.SubmissionAttempts,
            row.ObservationAttempts,
            row.LastSubmittedAtUtc,
            row.AcknowledgedAtUtc,
            row.LastObservedAtUtc,
            row.AcceptedAtUtc,
            row.Blockers,
            row.Exceptions,
            ToContract(row.SourceFacts),
            (row.FinancialComparisons ?? []).Select(ToContract).ToArray());

    private static ManagementPitxSubmissionAmountDto? ToContract(ManagementPitxSubmissionAmount? amount) =>
        amount is null
            ? null
            : new ManagementPitxSubmissionAmountDto(
                amount.Name,
                amount.Amount,
                amount.Currency,
                amount.MinorUnitScale,
                amount.AmountMinorUnits,
                amount.MappingVersion,
                amount.SourceTotalId);

    private static ManagementPitxSubmissionSourceFactsDto? ToContract(ManagementPitxSubmissionSourceFacts? facts) =>
        facts is null
            ? null
            : new ManagementPitxSubmissionSourceFactsDto(
                ToContract(facts.Binding),
                ToContract(facts.CanonicalFinancial),
                ToContract(facts.CompletionChannel),
                ToContract(facts.RequestOrigin),
                facts.LegacyStatutorySourcePaymentChannel,
                facts.SupplementState,
                facts.SupplementReason,
                ToContract(facts.Supplement));

    private static ManagementPitxSubmissionChannelFactDto ToContract(ManagementPitxSubmissionChannelFact fact) =>
        new(fact.Value, fact.State, fact.Provenance, fact.Reason);

    private static ManagementPitxSubmissionSourceBindingDto? ToContract(ManagementPitxSubmissionSourceBinding? binding) =>
        binding is null
            ? null
            : new ManagementPitxSubmissionSourceBindingDto(
                binding.StoreId,
                binding.EventId,
                binding.DeliveryId,
                binding.StreamId,
                binding.SourceSequence,
                binding.DocumentId,
                new ManagementPitxSubmissionSourceScopeDto(
                    binding.Source.SourceInstanceId,
                    binding.Source.SitePosServerId,
                    binding.Source.FiscalIdentityId,
                    binding.Source.CurrencyCode),
                binding.NormalizationFingerprint);

    private static ManagementPitxSubmissionCanonicalFinancialDto? ToContract(
        ManagementPitxSubmissionCanonicalFinancial? financial) =>
        financial is null
            ? null
            : new ManagementPitxSubmissionCanonicalFinancialDto(
                financial.Amounts.Select(ToContract).ToArray(),
                financial.Taxes.Select(tax => new ManagementPitxSubmissionTaxFactDto(
                    tax.TypeId,
                    tax.ClassificationId,
                    tax.Classification,
                    tax.Rate,
                    tax.BasisMinorUnits,
                    tax.AmountMinorUnits,
                    tax.Currency)).ToArray(),
                financial.Totals.Select(total => new ManagementPitxSubmissionTotalFactDto(
                    total.TypeId,
                    total.TypeKey,
                    total.AmountMinorUnits,
                    total.Currency)).ToArray(),
                financial.EntitlementType,
                financial.BenefitClassification,
                financial.VatTreatment,
                financial.UnavailableReason);

    private static ManagementPitxSubmissionSourceAmountDto ToContract(ManagementPitxSubmissionSourceAmount amount) =>
        new(amount.Name, amount.AmountMinorUnits, amount.Currency);

    private static ManagementPitxSubmissionSourceEvidenceDto? ToContract(ManagementPitxSubmissionSourceEvidence? evidence) =>
        evidence is null
            ? null
            : new ManagementPitxSubmissionSourceEvidenceDto(
                ToContract(evidence.Binding)!,
                evidence.RecordedAtUtc,
                evidence.EvidenceReference,
                evidence.EvidenceSha256,
                evidence.CompletionChannel is null ? null : ToContract(evidence.CompletionChannel),
                evidence.RequestOrigin is null ? null : ToContract(evidence.RequestOrigin),
                evidence.IssuedInvoice is null ? null : new ManagementPitxSubmissionIssuedInvoiceDto(
                    evidence.IssuedInvoice.InvoiceNumber,
                    evidence.IssuedInvoice.BusinessDate,
                    evidence.IssuedInvoice.IssuedAtUtc,
                    evidence.IssuedInvoice.TimestampProvenance,
                    evidence.IssuedInvoice.Amounts.Select(ToContract).ToArray(),
                    evidence.IssuedInvoice.EvidenceReference,
                    evidence.IssuedInvoice.EvidenceSha256));

    private static ManagementPitxSubmissionFinancialComparisonDto ToContract(
        ManagementPitxSubmissionFinancialComparison comparison) =>
        new(
            comparison.Name,
            comparison.State,
            comparison.LeftView,
            comparison.RightView,
            comparison.LeftMinorUnits,
            comparison.RightMinorUnits,
            comparison.Currency,
            comparison.Reason);

    private static ManagementPitxSubmissionHistoryDto ToContract(ManagementPitxSubmissionHistory history) =>
        new(
            history.EventId,
            history.DeliveryId,
            history.Offset,
            history.Limit,
            history.HasMoreAttempts,
            history.HasMoreControls,
            history.Attempts.Select(attempt => new ManagementPitxSubmissionAttemptDto(
                attempt.AttemptId,
                attempt.DeliveryId,
                attempt.Operation,
                attempt.Ordinal,
                attempt.CorrelationId,
                attempt.StartedAtUtc,
                attempt.CompletedAtUtc,
                attempt.Outcome,
                attempt.AcknowledgmentReference,
                attempt.ExternalStatus,
                attempt.SafeError)).ToArray(),
            history.Controls.Select(control => new ManagementPitxSubmissionControlDto(
                control.ChangeId,
                control.Kind,
                control.ConfigurationRevision,
                control.AtUtc,
                control.Reason,
                control.ApprovalReference,
                control.Applicability,
                control.PriorState,
                control.ProposedState,
                control.EvidenceReference)).ToArray(),
            history.EvidenceDetails is null ? null : ToContract(history.EvidenceDetails),
            ToContract(history.SourceFacts),
            (history.FinancialComparisons ?? []).Select(ToContract).ToArray());

    private static ManagementPitxSubmissionEvidenceDetailsDto ToContract(ManagementPitxSubmissionEvidenceDetails details) =>
        new(
            details.SubmittedTransactionId,
            details.SubmittedTimestamp is null ? null : new ManagementPitxSubmissionTimestampDto(details.SubmittedTimestamp.Value, details.SubmittedTimestamp.Basis, details.SubmittedTimestamp.TimeZone),
            details.SubmittedChecksum is null ? null : new ManagementPitxSubmissionChecksumDto(details.SubmittedChecksum.Algorithm, details.SubmittedChecksum.Value, details.SubmittedChecksum.Basis),
            ToContract(details.Receipt),
            ToContract(details.Final),
            details.SubmittedEnvelopeChecksum is null ? null : new ManagementPitxSubmissionChecksumDto(details.SubmittedEnvelopeChecksum.Algorithm, details.SubmittedEnvelopeChecksum.Value, details.SubmittedEnvelopeChecksum.Basis));

    private static ManagementPitxSubmissionProviderFactsDto? ToContract(ManagementPitxSubmissionProviderFacts? facts) =>
        facts is null
            ? null
            : new ManagementPitxSubmissionProviderFactsDto(
                facts.TransactionId,
                facts.StatusCode,
                facts.RegistrationReference,
                facts.BusinessDate,
                ToContract(facts.Amount),
                facts.ObservedAtUtc,
                facts.EvidenceReference,
                facts.RuleVersion,
                facts.ValidationStatus,
                facts.JobStatus,
                facts.IsVoided,
                facts.IsVoidedPresent,
                facts.HttpStatus,
                facts.Success);

    private static ManagementPitxSubmissionActor? ResolveActor(IIdentityAdministrationActorAccessor accessor) =>
        accessor.Current is { } actor
            ? new ManagementPitxSubmissionActor(actor.UserId, actor.HumanSessionId)
            : null;

    private static Guid ResolveCorrelationId(HttpRequest request) =>
        request.Headers.TryGetValue("X-Correlation-Id", out var value) &&
        Guid.TryParse(value.ToString(), out var correlationId) &&
        correlationId != Guid.Empty
            ? correlationId
            : Guid.NewGuid();

    private static Activity? StartActivity(string name, HttpRequest request)
    {
        var activity = ActivitySource.StartActivity(name, ActivityKind.Server);
        activity?.SetTag("url.path", request.Path.Value);
        activity?.SetTag("http.request.method", request.Method);
        return activity;
    }

    private static IResult HumanSessionRequired(Guid correlationId) =>
        SafeError(
            StatusCodes.Status401Unauthorized,
            "HUMAN_SESSION_REQUIRED",
            "An authenticated Management Platform human session is required.",
            correlationId,
            false);

    private static IResult ToError<T>(ManagementPitxSubmissionReportingResult<T> result)
    {
        var status = result.Outcome switch
        {
            ManagementPitxSubmissionReportingOutcome.FeatureDisabled => StatusCodes.Status503ServiceUnavailable,
            ManagementPitxSubmissionReportingOutcome.InvalidRequest => StatusCodes.Status400BadRequest,
            ManagementPitxSubmissionReportingOutcome.PermissionOrScopeDenied => StatusCodes.Status403Forbidden,
            ManagementPitxSubmissionReportingOutcome.NotFound => StatusCodes.Status404NotFound,
            ManagementPitxSubmissionReportingOutcome.SourceUnavailable => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status500InternalServerError
        };
        return SafeError(
            status,
            result.ErrorCode ?? ManagementPitxSubmissionReportingValues.SourceUnavailable,
            result.ErrorMessage ?? "The PITX submission report is unavailable.",
            result.CorrelationId,
            result.Retryable);
    }

    private static IResult Unexpected(
        Exception exception,
        Activity? activity,
        ILoggerFactory loggerFactory,
        Guid correlationId)
    {
        activity?.SetStatus(ActivityStatusCode.Error, "Unexpected PITX submission report failure.");
        activity?.AddException(exception);
        loggerFactory.CreateLogger("ExitPass.CentralPms.Api.ManagementPitxSubmissionReportingEndpoints")
            .LogError(exception, "Unexpected PITX submission report failure. CorrelationId: {CorrelationId}", correlationId);
        return SafeError(
            StatusCodes.Status500InternalServerError,
            "PITX_SUBMISSION_REPORT_UNEXPECTED_FAILURE",
            "The PITX submission report failed unexpectedly.",
            correlationId,
            false);
    }

    private static IResult SafeError(
        int statusCode,
        string errorCode,
        string message,
        Guid correlationId,
        bool retryable) =>
        Results.Json(
            new ErrorResponse
            {
                ErrorCode = errorCode,
                Message = message,
                CorrelationId = correlationId,
                Retryable = retryable,
                RecoveryClassification = errorCode
            },
            statusCode: statusCode);
}
