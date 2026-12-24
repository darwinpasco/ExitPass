namespace ExitPass.CentralPms.Application.ManagementPlatform;

/// <summary>
/// Defines the Management Platform authority and transport contract for the read-only PITX submission report.
/// </summary>
/// <remarks>
/// ExitPass v1.3 owner-authorized feature extension: PITX Submission Report. No confirmed BRD or SDD
/// section governs this extension, so this source intentionally does not invent a section reference.
///
/// Authority boundary: Central PMS authorizes the human and Site scope. The PITX middleware remains
/// authoritative for its retained submission evidence and is accessed only through its bounded reader.
/// </remarks>
public static class ManagementPitxSubmissionReportingValues
{
    public const string ContractVersion = "management-platform-pitx-submission-report:v1";
    public const string ReportId = "pitx-submissions";
    public const string Policy = "ManagementPlatformPitxSubmissionReportRead";
    public const string Permission = "pitx-submission-report.view";

    public const string InvalidRequest = "PITX_SUBMISSION_REPORT_REQUEST_INVALID";
    public const string PermissionOrScopeDenied = "PITX_SUBMISSION_REPORT_PERMISSION_OR_SCOPE_DENIED";
    public const string SiteNotFoundOrDenied = "PITX_SUBMISSION_REPORT_SITE_NOT_FOUND_OR_DENIED";
    public const string EntryNotFoundOrDenied = "PITX_SUBMISSION_REPORT_ENTRY_NOT_FOUND_OR_DENIED";
    public const string SourceUnavailable = "PITX_SUBMISSION_REPORT_SOURCE_UNAVAILABLE";
    public const string FeatureDisabled = "PITX_SUBMISSION_REPORT_DISABLED";

    public static readonly IReadOnlySet<string> SupportedStates = new HashSet<string>(StringComparer.Ordinal)
    {
        "Pending", "Ready", "Submitting", "Acknowledged", "AwaitingFinalStatus", "RetryPending",
        "Accepted", "Rejected", "Unknown", "Held", "Excluded"
    };
}

public sealed class ManagementPitxSubmissionReportingOptions
{
    public const string SectionName = "ManagementPlatform:PitxSubmissionReporting";

    public bool Enabled { get; set; }
    public string EnvironmentName { get; set; } = string.Empty;
    public Guid ServiceIdentityId { get; set; }
    public string SecretMountRoot { get; set; } = string.Empty;
    public int TimeoutSeconds { get; set; } = 10;
    public int ObservationStaleAfterSeconds { get; set; } = 300;
    public List<ManagementPitxSubmissionReportingEndpointOptions> Endpoints { get; set; } = [];
}

public sealed class ManagementPitxSubmissionReportingEndpointOptions
{
    public Guid SiteId { get; set; }
    public string BaseUrl { get; set; } = string.Empty;
    public string ApiKeyFile { get; set; } = string.Empty;
    public Guid SourceInstanceId { get; set; }
    public Guid SitePosServerId { get; set; }
    public Guid FiscalIdentityId { get; set; }
    public Guid StreamId { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string ConfigurationRevision { get; set; } = string.Empty;
}

public sealed record ManagementPitxSubmissionActor(Guid UserId, Guid HumanSessionId);

public sealed record ManagementPitxSubmissionSite(
    Guid SiteId,
    string DisplayName,
    Guid SiteGroupId,
    string SiteGroupDisplayName);

public enum ManagementPitxSubmissionAuthorizationStatus
{
    Resolved,
    Denied,
    SourceUnavailable
}

public sealed record ManagementPitxSubmissionAuthorizationResult(
    ManagementPitxSubmissionAuthorizationStatus Status,
    IReadOnlyList<ManagementPitxSubmissionSite> Sites);

public sealed record ManagementPitxSubmissionQuery(
    Guid SiteId,
    DateOnly? FromBusinessDate,
    DateOnly? ThroughBusinessDate,
    string? InvoiceNumber,
    Guid? TerminalId,
    string? State,
    string? Search,
    int Page,
    int PageSize,
    Guid CorrelationId,
    Guid? DeliveryId = null,
    int HistoryOffset = 0,
    int HistoryLimit = 100);

public sealed record ManagementPitxSubmissionRequestedFilters(
    DateOnly? FromBusinessDate,
    DateOnly? ThroughBusinessDate,
    string? InvoiceNumber,
    Guid? TerminalId,
    string? State,
    string? Search);

public sealed record ManagementPitxSubmissionReport(
    string ContractVersion,
    string ReportId,
    string Environment,
    ManagementPitxSubmissionSite Site,
    ManagementPitxSubmissionRequestedFilters RequestedFilters,
    DateTimeOffset GeneratedAtUtc,
    DateTimeOffset CutoffUtc,
    ManagementPitxSubmissionMonitoring Monitoring,
    IReadOnlyList<ManagementPitxSubmissionCoverage> Coverage,
    ManagementPitxSubmissionSummary Summary,
    int Page,
    int PageSize,
    bool HasMore,
    IReadOnlyList<ManagementPitxSubmissionRow> Rows,
    ManagementPitxSubmissionHistory? History,
    string Limitation,
    Guid CorrelationId);

public sealed record ManagementPitxSubmissionMonitoring(
    string Availability,
    string? ProcessState,
    DateTimeOffset? ObservedAtUtc,
    bool Stale,
    string? SourceState,
    string? OutboundState);

public sealed record ManagementPitxSubmissionCoverage(
    Guid StreamId,
    Guid SourceInstanceId,
    Guid SitePosServerId,
    Guid FiscalIdentityId,
    string Currency,
    long? AcquiredSequence,
    long? HighWater,
    long? CompletedThrough,
    DateTimeOffset? ObservedAtUtc,
    string State,
    bool Stale,
    bool RetainedContiguous,
    bool CurrentBoundedCoverage,
    string Limitation);

public sealed record ManagementPitxSubmissionSummary(
    long TotalMatchingRecords,
    IReadOnlyDictionary<string, long> PrimaryStates,
    long RecordsWithReceipt,
    long RecordsWithFinalAcceptance);

public sealed record ManagementPitxSubmissionAmount(
    string Name,
    string Amount,
    string Currency,
    int MinorUnitScale,
    long AmountMinorUnits,
    string? MappingVersion,
    Guid? SourceTotalId);

/// <summary>
/// A retained source amount in source minor units. This is deliberately separate from the
/// submitted PITX decimal-value contract and does not infer a provider gross/net meaning.
/// </summary>
public sealed record ManagementPitxSubmissionSourceAmount(
    string Name,
    long AmountMinorUnits,
    string Currency);

public sealed record ManagementPitxSubmissionChannelFact(
    string? Value,
    string State,
    string Provenance,
    string? Reason);

public sealed record ManagementPitxSubmissionSourceScope(
    Guid SourceInstanceId,
    Guid SitePosServerId,
    Guid FiscalIdentityId,
    string CurrencyCode);

public sealed record ManagementPitxSubmissionSourceBinding(
    string StoreId,
    Guid EventId,
    Guid? DeliveryId,
    Guid StreamId,
    long SourceSequence,
    Guid DocumentId,
    ManagementPitxSubmissionSourceScope Source,
    string NormalizationFingerprint);

public sealed record ManagementPitxSubmissionTaxFact(
    Guid TypeId,
    Guid ClassificationId,
    string? Classification,
    decimal? Rate,
    long BasisMinorUnits,
    long AmountMinorUnits,
    string Currency);

public sealed record ManagementPitxSubmissionTotalFact(
    Guid TypeId,
    string? TypeKey,
    long AmountMinorUnits,
    string Currency);

public sealed record ManagementPitxSubmissionCanonicalFinancial(
    IReadOnlyList<ManagementPitxSubmissionSourceAmount> Amounts,
    IReadOnlyList<ManagementPitxSubmissionTaxFact> Taxes,
    IReadOnlyList<ManagementPitxSubmissionTotalFact> Totals,
    string? EntitlementType,
    string? BenefitClassification,
    string? VatTreatment,
    string? UnavailableReason);

public sealed record ManagementPitxSubmissionIssuedInvoice(
    string InvoiceNumber,
    DateOnly? BusinessDate,
    DateTimeOffset? IssuedAtUtc,
    string TimestampProvenance,
    IReadOnlyList<ManagementPitxSubmissionSourceAmount> Amounts,
    string EvidenceReference,
    string EvidenceSha256);

public sealed record ManagementPitxSubmissionSourceEvidence(
    ManagementPitxSubmissionSourceBinding Binding,
    DateTimeOffset RecordedAtUtc,
    string EvidenceReference,
    string EvidenceSha256,
    ManagementPitxSubmissionChannelFact? CompletionChannel,
    ManagementPitxSubmissionChannelFact? RequestOrigin,
    ManagementPitxSubmissionIssuedInvoice? IssuedInvoice);

public sealed record ManagementPitxSubmissionSourceFacts(
    ManagementPitxSubmissionSourceBinding? Binding,
    ManagementPitxSubmissionCanonicalFinancial? CanonicalFinancial,
    ManagementPitxSubmissionChannelFact CompletionChannel,
    ManagementPitxSubmissionChannelFact RequestOrigin,
    string? LegacyStatutorySourcePaymentChannel,
    string SupplementState,
    string? SupplementReason,
    ManagementPitxSubmissionSourceEvidence? Supplement);

public sealed record ManagementPitxSubmissionFinancialComparison(
    string Name,
    string State,
    string LeftView,
    string RightView,
    long? LeftMinorUnits,
    long? RightMinorUnits,
    string? Currency,
    string? Reason);

public sealed record ManagementPitxSubmissionRow(
    Guid EventId,
    Guid? DeliveryId,
    Guid StreamId,
    long SourceSequence,
    string Operation,
    string? SourceEventReference,
    Guid? DocumentId,
    string? InvoiceNumber,
    DateOnly? BusinessDate,
    DateTimeOffset? FiscalNumberAssignedAtUtc,
    DateTimeOffset? SourceEffectiveAtUtc,
    string InvoiceTimestampProvenance,
    Guid? TerminalId,
    string Currency,
    string? SourcePaymentChannel,
    ManagementPitxSubmissionAmount? SourcePayable,
    string? SourcePayableUnavailableReason,
    string State,
    string? LedgerState,
    string AcquisitionState,
    string SourceEligibility,
    bool HasReceipt,
    string? ReceiptReference,
    bool HasFinalAcceptance,
    string? FinalEvidenceReference,
    string? EvidenceUnavailableReason,
    IReadOnlyList<ManagementPitxSubmissionAmount> SubmittedValues,
    long SubmissionAttempts,
    long ObservationAttempts,
    DateTimeOffset? LastSubmittedAtUtc,
    DateTimeOffset? AcknowledgedAtUtc,
    DateTimeOffset? LastObservedAtUtc,
    DateTimeOffset? AcceptedAtUtc,
    IReadOnlyList<string> Blockers,
    IReadOnlyList<string> Exceptions,
    ManagementPitxSubmissionSourceFacts? SourceFacts = null,
    IReadOnlyList<ManagementPitxSubmissionFinancialComparison>? FinancialComparisons = null);

public sealed record ManagementPitxSubmissionHistory(
    Guid EventId,
    Guid? DeliveryId,
    int Offset,
    int Limit,
    bool HasMoreAttempts,
    bool HasMoreControls,
    IReadOnlyList<ManagementPitxSubmissionAttempt> Attempts,
    IReadOnlyList<ManagementPitxSubmissionControl> Controls,
    ManagementPitxSubmissionEvidenceDetails? EvidenceDetails,
    ManagementPitxSubmissionSourceFacts? SourceFacts = null,
    IReadOnlyList<ManagementPitxSubmissionFinancialComparison>? FinancialComparisons = null);

public sealed record ManagementPitxSubmissionAttempt(
    string AttemptId,
    string DeliveryId,
    string Operation,
    long Ordinal,
    string CorrelationId,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    string Outcome,
    string? AcknowledgmentReference,
    string? ExternalStatus,
    string? SafeError);

public sealed record ManagementPitxSubmissionControl(
    string ChangeId,
    string Kind,
    string ConfigurationRevision,
    DateTimeOffset AtUtc,
    string Reason,
    string ApprovalReference,
    string Applicability,
    string? PriorState,
    string? ProposedState,
    string? EvidenceReference);

public sealed record ManagementPitxSubmissionEvidenceDetails(
    string? SubmittedTransactionId,
    ManagementPitxSubmissionTimestamp? SubmittedTimestamp,
    ManagementPitxSubmissionChecksum? SubmittedChecksum,
    ManagementPitxSubmissionProviderFacts? Receipt,
    ManagementPitxSubmissionProviderFacts? Final,
    ManagementPitxSubmissionChecksum? SubmittedEnvelopeChecksum);

public sealed record ManagementPitxSubmissionTimestamp(string Value, string Basis, string? TimeZone);
public sealed record ManagementPitxSubmissionChecksum(string Algorithm, string Value, string Basis);
public sealed record ManagementPitxSubmissionProviderFacts(
    string? TransactionId,
    string? StatusCode,
    string? RegistrationReference,
    DateOnly? BusinessDate,
    ManagementPitxSubmissionAmount? Amount,
    DateTimeOffset? ObservedAtUtc,
    string EvidenceReference,
    string? RuleVersion,
    string? ValidationStatus,
    string? JobStatus,
    bool? IsVoided,
    bool IsVoidedPresent,
    int? HttpStatus,
    bool? Success);

public enum ManagementPitxSubmissionReportingOutcome
{
    Success,
    FeatureDisabled,
    InvalidRequest,
    PermissionOrScopeDenied,
    NotFound,
    SourceUnavailable
}

public sealed record ManagementPitxSubmissionReportingResult<T>(
    ManagementPitxSubmissionReportingOutcome Outcome,
    Guid CorrelationId,
    T? Value,
    string? ErrorCode,
    string? ErrorMessage,
    bool Retryable)
{
    public static ManagementPitxSubmissionReportingResult<T> Succeeded(T value, Guid correlationId) =>
        new(ManagementPitxSubmissionReportingOutcome.Success, correlationId, value, null, null, false);

    public static ManagementPitxSubmissionReportingResult<T> Failed(
        ManagementPitxSubmissionReportingOutcome outcome,
        Guid correlationId,
        string errorCode,
        string errorMessage,
        bool retryable = false) =>
        new(outcome, correlationId, default, errorCode, errorMessage, retryable);
}

public sealed record ManagementPitxSubmissionSourceRequest(
    Guid SourceInstanceId,
    Guid SitePosServerId,
    Guid FiscalIdentityId,
    Guid StreamId,
    string Currency,
    string ConfigurationRevision,
    DateOnly? FromBusinessDate,
    DateOnly? ThroughBusinessDate,
    string? InvoiceNumber,
    Guid? TerminalId,
    string? State,
    string? Search,
    Guid? DeliveryId,
    int Limit,
    int Offset,
    int HistoryLimit,
    int HistoryOffset,
    int ObservationStaleAfterSeconds);

public enum ManagementPitxSubmissionSourceAvailability
{
    Available,
    Unavailable,
    Forbidden,
    InvalidRequest,
    NotFound
}

public sealed record ManagementPitxSubmissionSourceResult(
    ManagementPitxSubmissionSourceAvailability Availability,
    string Code,
    DateTimeOffset GeneratedAtUtc,
    ManagementPitxSubmissionSourceData? Data);

public sealed record ManagementPitxSubmissionSourceData(
    DateTimeOffset CutoffUtc,
    ManagementPitxSubmissionMonitoring Monitoring,
    IReadOnlyList<ManagementPitxSubmissionCoverage> Coverage,
    ManagementPitxSubmissionSummary Summary,
    int Offset,
    int Limit,
    bool HasMore,
    IReadOnlyList<ManagementPitxSubmissionRow> Rows,
    ManagementPitxSubmissionHistory? History,
    string Limitation);

public sealed record ManagementPitxSubmissionAuditRecord(
    string EventType,
    string Result,
    string ReasonCode,
    Guid ActorUserId,
    Guid HumanSessionId,
    Guid? SiteId,
    Guid? DeliveryId,
    Guid CorrelationId,
    DateTimeOffset OccurredAt);

public interface IManagementPitxSubmissionAuthorizationRepository
{
    Task<ManagementPitxSubmissionAuthorizationResult> ResolveSitesAsync(
        ManagementPitxSubmissionActor actor,
        string permission,
        CancellationToken cancellationToken);

    Task RecordAuditAsync(ManagementPitxSubmissionAuditRecord record, CancellationToken cancellationToken);
}

public interface IManagementPitxSubmissionSource
{
    Task<ManagementPitxSubmissionSourceResult> ReadAsync(
        Guid siteId,
        ManagementPitxSubmissionSourceRequest request,
        Guid correlationId,
        CancellationToken cancellationToken);
}

public interface IManagementPitxSubmissionReportingService
{
    Task<ManagementPitxSubmissionReportingResult<IReadOnlyList<ManagementPitxSubmissionSite>>> ListSitesAsync(
        ManagementPitxSubmissionActor actor,
        Guid correlationId,
        CancellationToken cancellationToken);

    Task<ManagementPitxSubmissionReportingResult<ManagementPitxSubmissionReport>> ReadAsync(
        ManagementPitxSubmissionActor actor,
        ManagementPitxSubmissionQuery query,
        CancellationToken cancellationToken);
}

public sealed class ManagementPitxSubmissionSourceUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException);
