namespace ExitPass.CentralPms.Contracts.ManagementPlatform;

/// <summary>
/// Public Management Platform contract for authorized PITX submission-report Sites.
/// </summary>
public sealed record ManagementPitxSubmissionSitesResponse(
    string ContractVersion,
    IReadOnlyList<ManagementPitxSubmissionSiteDto> Sites,
    Guid CorrelationId);

public sealed record ManagementPitxSubmissionSiteDto(
    Guid SiteId,
    string DisplayName,
    Guid SiteGroupId,
    string SiteGroupDisplayName);

/// <summary>
/// Public read-only report response projected from bounded PITX retained evidence.
/// </summary>
public sealed record ManagementPitxSubmissionReportResponse(
    string ContractVersion,
    string ReportId,
    string Environment,
    ManagementPitxSubmissionSiteDto Site,
    ManagementPitxSubmissionRequestedFiltersDto RequestedFilters,
    DateTimeOffset GeneratedAtUtc,
    DateTimeOffset CutoffUtc,
    ManagementPitxSubmissionMonitoringDto Monitoring,
    IReadOnlyList<ManagementPitxSubmissionCoverageDto> Coverage,
    ManagementPitxSubmissionSummaryDto Summary,
    int Page,
    int PageSize,
    bool HasMore,
    IReadOnlyList<ManagementPitxSubmissionRowDto> Rows,
    ManagementPitxSubmissionHistoryDto? History,
    string Limitation,
    Guid CorrelationId);

public sealed record ManagementPitxSubmissionRequestedFiltersDto(
    DateOnly? FromBusinessDate,
    DateOnly? ThroughBusinessDate,
    string? InvoiceNumber,
    Guid? TerminalId,
    string? State,
    string? Search);

public sealed record ManagementPitxSubmissionMonitoringDto(
    string Availability,
    string? ProcessState,
    DateTimeOffset? ObservedAtUtc,
    bool Stale,
    string? SourceState,
    string? OutboundState);

public sealed record ManagementPitxSubmissionCoverageDto(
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

public sealed record ManagementPitxSubmissionSummaryDto(
    long TotalMatchingRecords,
    IReadOnlyDictionary<string, long> PrimaryStates,
    long RecordsWithReceipt,
    long RecordsWithFinalAcceptance);

public sealed record ManagementPitxSubmissionAmountDto(
    string Name,
    string Amount,
    string Currency,
    int MinorUnitScale,
    long AmountMinorUnits,
    string? MappingVersion,
    Guid? SourceTotalId);

public sealed record ManagementPitxSubmissionSourceAmountDto(
    string Name,
    long AmountMinorUnits,
    string Currency);

public sealed record ManagementPitxSubmissionChannelFactDto(
    string? Value,
    string State,
    string Provenance,
    string? Reason);

public sealed record ManagementPitxSubmissionSourceScopeDto(
    Guid SourceInstanceId,
    Guid SitePosServerId,
    Guid FiscalIdentityId,
    string CurrencyCode);

public sealed record ManagementPitxSubmissionSourceBindingDto(
    string StoreId,
    Guid EventId,
    Guid? DeliveryId,
    Guid StreamId,
    long SourceSequence,
    Guid DocumentId,
    ManagementPitxSubmissionSourceScopeDto Source,
    string NormalizationFingerprint);

public sealed record ManagementPitxSubmissionTaxFactDto(
    Guid TypeId,
    Guid ClassificationId,
    string? Classification,
    decimal? Rate,
    long BasisMinorUnits,
    long AmountMinorUnits,
    string Currency);

public sealed record ManagementPitxSubmissionTotalFactDto(
    Guid TypeId,
    string? TypeKey,
    long AmountMinorUnits,
    string Currency);

public sealed record ManagementPitxSubmissionCanonicalFinancialDto(
    IReadOnlyList<ManagementPitxSubmissionSourceAmountDto> Amounts,
    IReadOnlyList<ManagementPitxSubmissionTaxFactDto> Taxes,
    IReadOnlyList<ManagementPitxSubmissionTotalFactDto> Totals,
    string? EntitlementType,
    string? BenefitClassification,
    string? VatTreatment,
    string? UnavailableReason);

public sealed record ManagementPitxSubmissionIssuedInvoiceDto(
    string InvoiceNumber,
    DateOnly? BusinessDate,
    DateTimeOffset? IssuedAtUtc,
    string TimestampProvenance,
    IReadOnlyList<ManagementPitxSubmissionSourceAmountDto> Amounts,
    string EvidenceReference,
    string EvidenceSha256);

public sealed record ManagementPitxSubmissionSourceEvidenceDto(
    ManagementPitxSubmissionSourceBindingDto Binding,
    DateTimeOffset RecordedAtUtc,
    string EvidenceReference,
    string EvidenceSha256,
    ManagementPitxSubmissionChannelFactDto? CompletionChannel,
    ManagementPitxSubmissionChannelFactDto? RequestOrigin,
    ManagementPitxSubmissionIssuedInvoiceDto? IssuedInvoice);

public sealed record ManagementPitxSubmissionSourceFactsDto(
    ManagementPitxSubmissionSourceBindingDto? Binding,
    ManagementPitxSubmissionCanonicalFinancialDto? CanonicalFinancial,
    ManagementPitxSubmissionChannelFactDto CompletionChannel,
    ManagementPitxSubmissionChannelFactDto RequestOrigin,
    string? LegacyStatutorySourcePaymentChannel,
    string SupplementState,
    string? SupplementReason,
    ManagementPitxSubmissionSourceEvidenceDto? Supplement);

public sealed record ManagementPitxSubmissionFinancialComparisonDto(
    string Name,
    string State,
    string LeftView,
    string RightView,
    long? LeftMinorUnits,
    long? RightMinorUnits,
    string? Currency,
    string? Reason);

public sealed record ManagementPitxSubmissionRowDto(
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
    ManagementPitxSubmissionAmountDto? SourcePayable,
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
    IReadOnlyList<ManagementPitxSubmissionAmountDto> SubmittedValues,
    long SubmissionAttempts,
    long ObservationAttempts,
    DateTimeOffset? LastSubmittedAtUtc,
    DateTimeOffset? AcknowledgedAtUtc,
    DateTimeOffset? LastObservedAtUtc,
    DateTimeOffset? AcceptedAtUtc,
    IReadOnlyList<string> Blockers,
    IReadOnlyList<string> Exceptions,
    ManagementPitxSubmissionSourceFactsDto? SourceFacts = null,
    IReadOnlyList<ManagementPitxSubmissionFinancialComparisonDto>? FinancialComparisons = null);

public sealed record ManagementPitxSubmissionHistoryDto(
    Guid EventId,
    Guid? DeliveryId,
    int Offset,
    int Limit,
    bool HasMoreAttempts,
    bool HasMoreControls,
    IReadOnlyList<ManagementPitxSubmissionAttemptDto> Attempts,
    IReadOnlyList<ManagementPitxSubmissionControlDto> Controls,
    ManagementPitxSubmissionEvidenceDetailsDto? EvidenceDetails,
    ManagementPitxSubmissionSourceFactsDto? SourceFacts = null,
    IReadOnlyList<ManagementPitxSubmissionFinancialComparisonDto>? FinancialComparisons = null);

public sealed record ManagementPitxSubmissionAttemptDto(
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

public sealed record ManagementPitxSubmissionControlDto(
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

public sealed record ManagementPitxSubmissionEvidenceDetailsDto(
    string? SubmittedTransactionId,
    ManagementPitxSubmissionTimestampDto? SubmittedTimestamp,
    ManagementPitxSubmissionChecksumDto? SubmittedChecksum,
    ManagementPitxSubmissionProviderFactsDto? Receipt,
    ManagementPitxSubmissionProviderFactsDto? Final,
    ManagementPitxSubmissionChecksumDto? SubmittedEnvelopeChecksum);

public sealed record ManagementPitxSubmissionTimestampDto(string Value, string Basis, string? TimeZone);
public sealed record ManagementPitxSubmissionChecksumDto(string Algorithm, string Value, string Basis);
public sealed record ManagementPitxSubmissionProviderFactsDto(
    string? TransactionId,
    string? StatusCode,
    string? RegistrationReference,
    DateOnly? BusinessDate,
    ManagementPitxSubmissionAmountDto? Amount,
    DateTimeOffset? ObservedAtUtc,
    string EvidenceReference,
    string? RuleVersion,
    string? ValidationStatus,
    string? JobStatus,
    bool? IsVoided,
    bool IsVoidedPresent,
    int? HttpStatus,
    bool? Success);
