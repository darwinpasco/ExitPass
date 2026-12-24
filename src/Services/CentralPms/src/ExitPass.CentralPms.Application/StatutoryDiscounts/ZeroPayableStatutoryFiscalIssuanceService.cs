using ExitPass.CentralPms.Application.FiscalIssuance;
using ExitPass.CentralPms.Application.FiscalReporting;
using ExitPass.CentralPms.Application.Payments;
using ExitPass.CentralPms.Domain.FiscalIssuance;

namespace ExitPass.CentralPms.Application.StatutoryDiscounts;

public interface IZeroPayableStatutoryFiscalIssuanceService
{
    Task<ZeroPayableStatutoryFiscalIssuanceResult?> ReadAsync(
        Guid statutoryDiscountPayableBasisApplicationCommandId,
        CancellationToken cancellationToken);

    Task<ZeroPayableStatutoryFiscalIssuanceResult> IssueOrReadAsync(
        ZeroPayableStatutoryFiscalIssuanceCommand command,
        CancellationToken cancellationToken);
}

public sealed class ZeroPayableStatutoryFiscalIssuanceService : IZeroPayableStatutoryFiscalIssuanceService
{
    private const string FiscalDocumentTypeCodeKey = "sales_invoice";
    private readonly IFiscalIssuanceReferenceRepository _references;
    private readonly IFiscalIssuanceOrchestrationService _orchestration;
    private readonly IFiscalIssuancePosServerLiveIntegrationService _posServer;
    private readonly IStatutoryBeneficiaryIdentityRepository _beneficiaryIdentities;
    private readonly FiscalIssuancePosServerIntegrationOptions _options;
    private readonly Guid _centralPmsServiceIdentityId;
    private readonly IFiscalBusinessDateAdmissionGate? _fiscalAdmissionGate;

    public ZeroPayableStatutoryFiscalIssuanceService(
        IFiscalIssuanceReferenceRepository references,
        IFiscalIssuanceOrchestrationService orchestration,
        IFiscalIssuancePosServerLiveIntegrationService posServer,
        IStatutoryBeneficiaryIdentityRepository beneficiaryIdentities,
        FiscalIssuancePosServerIntegrationOptions options,
        Guid centralPmsServiceIdentityId,
        IFiscalBusinessDateAdmissionGate? fiscalAdmissionGate = null)
    {
        if (centralPmsServiceIdentityId == Guid.Empty)
        {
            throw new ArgumentException("Central PMS service identity is required.", nameof(centralPmsServiceIdentityId));
        }

        _references = references;
        _orchestration = orchestration;
        _posServer = posServer;
        _beneficiaryIdentities = beneficiaryIdentities;
        _options = options;
        _centralPmsServiceIdentityId = centralPmsServiceIdentityId;
        _fiscalAdmissionGate = fiscalAdmissionGate;
    }

    public async Task<ZeroPayableStatutoryFiscalIssuanceResult?> ReadAsync(
        Guid statutoryDiscountPayableBasisApplicationCommandId,
        CancellationToken cancellationToken)
    {
        if (statutoryDiscountPayableBasisApplicationCommandId == Guid.Empty)
        {
            throw new ArgumentException("Statutory payable-basis application command id is required.", nameof(statutoryDiscountPayableBasisApplicationCommandId));
        }

        var reference = await _references.FindByStatutoryApplicationCommandIdAsync(
            statutoryDiscountPayableBasisApplicationCommandId,
            cancellationToken).ConfigureAwait(false);
        return reference is null ? null : ToResult(reference, false, reference.LatestErrorCode);
    }

    public async Task<ZeroPayableStatutoryFiscalIssuanceResult> IssueOrReadAsync(
        ZeroPayableStatutoryFiscalIssuanceCommand command,
        CancellationToken cancellationToken)
    {
        Validate(command);
        var finality = command.Finality;
        var authority = command.CompletionAuthority;
        var upstreamReference = $"ZERO_PAYABLE_STATUTORY_FINALITY:{finality.StatutoryDiscountPayableBasisApplicationCommandId:D}";

        var existing = await _references.FindByStatutoryApplicationCommandIdAsync(
            finality.StatutoryDiscountPayableBasisApplicationCommandId,
            cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            EnsureExistingMatches(existing, command, upstreamReference);
            if (IsFiscalPrerequisiteSatisfied(existing) || !CanRetry(existing))
            {
                return ToResult(existing, false, existing.LatestErrorCode);
            }
        }

        await using var fiscalAdmission = _fiscalAdmissionGate is null
            ? null
            : await _fiscalAdmissionGate.AcquireOpenAsync(
                finality.SiteId,
                finality.CorrelationId,
                "zero-payable-statutory-finality",
                cancellationToken).ConfigureAwait(false);

        var beneficiaryIdentity = await ReadBeneficiaryIdentityAsync(finality, cancellationToken)
            .ConfigureAwait(false);
        var endpoint = ResolveEndpoint(finality.SiteId);
        var reference = existing ?? await _orchestration.PreparePendingAsync(
            new PrepareFiscalIssuanceCommand(
                PaymentConfirmationId: null,
                PaymentAttemptId: null,
                ParkingSessionId: finality.ParkingSessionId,
                TariffSnapshotId: finality.AppliedTariffSnapshotId,
                SiteId: finality.SiteId,
                SitePosServerId: endpoint.SitePosServerId,
                SitePosServerRef: endpoint.SitePosServerRef,
                FiscalDocumentTypeCodeId: endpoint.FiscalDocumentTypeCodeId,
                FiscalDocumentTypeCodeKey: FiscalDocumentTypeCodeKey,
                PayableBasisRef: finality.AppliedTariffSnapshotId.ToString("D"),
                UpstreamFinalityReference: upstreamReference,
                CorrelationId: finality.CorrelationId,
                ServiceIdentityId: _centralPmsServiceIdentityId,
                CompletionBasis: FiscalCompletionBasisCodes.ZeroPayableStatutoryFinality,
                CompletionAuthorityReferenceId: authority.DurableSourceReferenceId,
                StatutoryDiscountDecisionCommandId: finality.StatutoryDiscountDecisionCommandId,
                StatutoryDiscountPayableBasisApplicationCommandId: finality.StatutoryDiscountPayableBasisApplicationCommandId,
                StatutoryDiscountValidationId: finality.StatutoryDiscountValidationId,
                AppliedPolicyReferenceId: finality.AppliedPolicyReferenceId,
                DefaultInvoiceCustomerName: beneficiaryIdentity is { IsFinal: true } &&
                    !string.IsNullOrWhiteSpace(beneficiaryIdentity.BeneficiaryFullName)
                        ? beneficiaryIdentity.BeneficiaryFullName.Trim()
                        : null),
            cancellationToken).ConfigureAwait(false);

        if (existing is not null && reference.InvoiceCustomerInformationSnapshot is null)
        {
            throw new InvalidOperationException(
                "FISCAL_INVOICE_CUSTOMER_INFORMATION_SNAPSHOT_REQUIRED");
        }

        var channelTerminal = string.Equals(
            command.CashierAttribution.CompletionChannel,
            StatutoryDiscountSourceChannels.WebPay,
            StringComparison.Ordinal)
                ? endpoint.ResolveWebPayTerminal()
                : endpoint.ResolveChannelTerminal(command.CashierAttribution.TerminalIdentifier);

        var issue = await _posServer.TryIssueFiscalDocumentViaPosServerAsync(
            reference.FiscalIssuanceReferenceId,
            BuildMapping(reference, command, upstreamReference, channelTerminal, beneficiaryIdentity),
            new PosServerCreateResultRecordingContext(
                upstreamReference,
                reference.SitePosServerId,
                reference.FiscalDocumentTypeCodeId,
                finality.CorrelationId,
                DateTimeOffset.UtcNow,
                _centralPmsServiceIdentityId),
            cancellationToken).ConfigureAwait(false);

        var resolved = issue.FiscalIssuanceReference ?? reference;
        return ToResult(
            resolved,
            issue.MappedRequest is not null && issue.PosServerResult is not null,
            issue.PosServerResult?.Succeeded == false ? issue.PosServerResult.Code : resolved.LatestErrorCode);
    }

    private async Task<StatutoryBeneficiaryIdentityRecord?> ReadBeneficiaryIdentityAsync(
        StatutoryDiscountZeroPayableFinality finality,
        CancellationToken cancellationToken)
    {
        if (finality.EntitlementType is not ("SENIOR_CITIZEN" or "PWD"))
        {
            return null;
        }

        var identity = await _beneficiaryIdentities.GetAsync(
            finality.StatutoryDiscountDecisionCommandId,
            cancellationToken).ConfigureAwait(false);
        if (identity is null)
        {
            return null;
        }

        if (!identity.IsFinal ||
            identity.StatutoryDiscountDecisionCommandId != finality.StatutoryDiscountDecisionCommandId ||
            identity.SiteId != finality.SiteId ||
            !string.Equals(identity.EntitlementType, finality.EntitlementType, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(StatutoryBeneficiaryIdentityNormalizer.IdentityRequiredClassification);
        }

        return identity;
    }

    private SitePosServerEndpointOptions ResolveEndpoint(Guid siteId)
    {
        var matches = _options.Endpoints.Where(candidate => candidate.SiteId == siteId).ToArray();
        if (matches.Length != 1)
        {
            throw new InvalidOperationException(matches.Length == 0
                ? "site_pos_server_site_binding_not_found"
                : "site_pos_server_site_binding_ambiguous");
        }

        var endpoint = matches[0];
        if (!endpoint.Enabled || endpoint.SitePosServerId == Guid.Empty ||
            string.IsNullOrWhiteSpace(endpoint.SitePosServerRef) ||
            !string.Equals(endpoint.Environment, _options.RuntimeEnvironment, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("site_pos_server_site_binding_inactive");
        }

        return endpoint;
    }

    private static CentralPmsFiscalDocumentMappingContext BuildMapping(
        FiscalIssuanceReferenceRecord reference,
        ZeroPayableStatutoryFiscalIssuanceCommand command,
        string upstreamReference,
        ChannelTerminalIdentity channelTerminal,
        StatutoryBeneficiaryIdentityRecord? beneficiaryIdentity)
    {
        var finality = command.Finality;
        var vatExclusiveBasis = command.VatExclusiveBasisAmountMinorUnits;
        var currency = finality.Currency.Trim().ToUpperInvariant();
        var applicationRef = finality.StatutoryDiscountPayableBasisApplicationCommandId.ToString("D");
        var validationRef = finality.StatutoryDiscountValidationId.ToString("D");
        var appliedTariffRef = finality.AppliedTariffSnapshotId.ToString("D");
        var originalTariffRef = finality.OriginalTariffSnapshotId.ToString("D");
        var parkingVat = ParkingVatInclusiveFiscalTreatment.Calculate(
            finality.OriginalAmountMinorUnits,
            vatExclusiveBasis,
            vatExclusiveBasis,
            finality.FinalPayableAmountMinorUnits);

        var statutoryContext = new Dictionary<string, string>
        {
            ["completionBasis"] = FiscalCompletionBasisCodes.ZeroPayableStatutoryFinality,
            ["statutoryDiscountDecisionCommandId"] = finality.StatutoryDiscountDecisionCommandId.ToString("D"),
            ["statutoryDiscountPayableBasisApplicationCommandId"] = applicationRef,
            ["statutoryDiscountValidationId"] = validationRef,
            ["originalTariffSnapshotId"] = originalTariffRef,
            ["appliedTariffSnapshotId"] = appliedTariffRef,
            ["entitlementType"] = finality.EntitlementType
        };
        var referenceContext = new Dictionary<string, string>(statutoryContext)
        {
            ["site_id"] = finality.SiteId.ToString("D"),
            ["site_group_id"] = finality.SiteGroupId.ToString("D"),
            ["fiscal_issuance_reference_id"] = reference.FiscalIssuanceReferenceId.ToString("D"),
            ["monetaryPaymentReceived"] = "false"
        };
        referenceContext["completion_channel"] = command.CashierAttribution.CompletionChannel;
        referenceContext["request_origin"] = finality.SourceChannel;
        referenceContext["cashier_display_name"] = command.CashierAttribution.CashierDisplayName.Trim();
        if (command.CashierAttribution.CashierUserId is { } cashierUserId)
            referenceContext["cashier_user_id"] = cashierUserId.ToString("D");
        AddDisplayFact(referenceContext, "ticket_number", finality.TicketNumber);
        AddDisplayFact(referenceContext, "plate_number", finality.PlateNumber);
        AddDisplayFact(referenceContext, "branch_site", finality.SiteName);
        AddDisplayFact(referenceContext, "entry_time", finality.EntryTime?.ToString("O"));
        AddDisplayFact(referenceContext, "payment_time", finality.AppliedAt.ToString("O"));
        AddDisplayFact(referenceContext, "parking_duration", FormatDuration(finality.EntryTime, finality.AppliedAt));

        return new CentralPmsFiscalDocumentMappingContext(
            SitePosServerId: reference.SitePosServerId,
            SitePosServerRef: reference.SitePosServerRef,
            FiscalDocumentTypeCodeId: reference.FiscalDocumentTypeCodeId,
            FiscalDocumentTypeCodeKey: reference.FiscalDocumentTypeCodeKey,
            FiscalDocumentStatusCodeId: null,
            BusinessDayDate: null,
            CentralPmsParkingSessionRef: finality.ParkingSessionId.ToString("D"),
            CentralPmsPaymentAttemptRef: null,
            CentralPmsPaymentConfirmationRef: null,
            PayableBasis: new CentralPmsPayableBasisContext(
                appliedTariffRef,
                upstreamReference,
                currency,
                0,
                [new CentralPmsFiscalDiscountReferenceContext(
                    validationRef,
                    "approved",
                    true,
                    statutoryContext)
                {
                    StatutoryDiscountDecisionCommandRef = finality.StatutoryDiscountDecisionCommandId.ToString("D"),
                    EntitlementType = finality.EntitlementType,
                    AppliedPolicyReferenceRef = finality.AppliedPolicyReferenceId.ToString("D"),
                    OriginalTariffSnapshotRef = originalTariffRef,
                    AppliedTariffSnapshotRef = appliedTariffRef,
                    OriginalAmountMinorUnits = finality.OriginalAmountMinorUnits,
                    VatExclusiveBasisAmountMinorUnits = vatExclusiveBasis,
                    VatTreatment = ParkingVatInclusiveFiscalTreatment.VatTreatment,
                    DiscountAmountMinorUnits = vatExclusiveBasis,
                    FinalPayableAmountMinorUnits = 0,
                    DecisionTimestamp = finality.DecidedAt,
                    SourceChannel = finality.SourceChannel
                }],
                statutoryContext),
            DocumentLines: [new CentralPmsFiscalDocumentLineContext(
                1,
                null,
                "Parking fee - statutory full-fee exemption",
                1m,
                vatExclusiveBasis,
                vatExclusiveBasis,
                vatExclusiveBasis,
                0,
                0,
                currency,
                null,
                appliedTariffRef,
                statutoryContext)],
            Tenders: [],
            TaxDetails: [new CentralPmsFiscalTaxDetailContext(
                null,
                null,
                parkingVat.TaxableAmountMinorUnits,
                parkingVat.VatAmountMinorUnits,
                currency,
                1,
                12m,
                new Dictionary<string, string> { ["basis"] = ParkingVatInclusiveFiscalTreatment.VatTreatment })],
            DiscountPrivilegeDetails: [new CentralPmsFiscalDiscountPrivilegeDetailContext(
                null,
                vatExclusiveBasis,
                vatExclusiveBasis,
                0,
                currency,
                1,
                null,
                null,
                validationRef,
                statutoryContext)],
            Totals: [new CentralPmsFiscalTotalContext(
                null,
                0,
                currency,
                new Dictionary<string, string> { ["kind"] = "final_statutory_payable" })],
            ReferenceContext: referenceContext,
            PaymentFinalityRef: null,
            VendorAckRef: null,
            AppliedStatutoryFiscalFacts: new CentralPmsAppliedStatutoryFiscalFactsContext(
                finality.StatutoryDiscountDecisionCommandId,
                command.StatutoryRequestReference,
                finality.StatutoryDiscountPayableBasisApplicationCommandId,
                finality.StatutoryDiscountValidationId,
                finality.ParkingSessionId,
                finality.SiteId,
                finality.SiteGroupId,
                finality.EntitlementType,
                "FREE_PARKING",
                new CentralPmsAppliedStatutoryPolicyReferenceContext(
                    NormalizePolicyResolutionBasis(command.PolicyResolutionBasis),
                    AppliedPolicyReferenceId: finality.AppliedPolicyReferenceId,
                    PolicyCode: finality.PolicyCode,
                    PolicyVersionId: finality.PolicyVersionId,
                    OrdinanceReference: finality.OrdinanceReference),
                finality.OriginalTariffSnapshotId,
                finality.AppliedTariffSnapshotId,
                finality.OriginalAmountMinorUnits,
                vatExclusiveBasis,
                parkingVat.VatAmountMinorUnits,
                ParkingVatInclusiveFiscalTreatment.VatTreatment,
                vatExclusiveBasis,
                0,
                currency,
                finality.AppliedAt,
                command.CashierAttribution.CompletionChannel,
                NonPercentageBenefitAmountMinorUnits: vatExclusiveBasis,
                BeneficiaryIdentity: MapBeneficiary(beneficiaryIdentity)),
            SiteId: finality.SiteId,
            ChannelTerminalId: channelTerminal.ChannelTerminalId,
            TerminalIdentifier: channelTerminal.TerminalIdentifier,
            CompletionBasis: FiscalCompletionBasisCodes.ZeroPayableStatutoryFinality,
            CompletionAuthorityRef: applicationRef,
            InvoiceCustomerInformation: HasNoInvoiceCustomerInformation(
                reference.InvoiceCustomerInformationSnapshot,
                command.StatutoryIdNumber)
                ? null
                : new CentralPmsInvoiceCustomerInformationContext(
                    CustomerName: reference.InvoiceCustomerInformationSnapshot?.CustomerName,
                    Address: reference.InvoiceCustomerInformationSnapshot?.Address,
                    Tin: reference.InvoiceCustomerInformationSnapshot?.Tin,
                    BusinessStyle: reference.InvoiceCustomerInformationSnapshot?.BusinessStyle,
                    StatutoryIdNumber: string.IsNullOrWhiteSpace(command.StatutoryIdNumber)
                        ? null
                        : command.StatutoryIdNumber.Trim()));
    }

    private static CentralPmsStatutoryBeneficiaryIdentityContext? MapBeneficiary(
        StatutoryBeneficiaryIdentityRecord? identity) => identity is not { IsFinal: true } ? null : new(
            identity.BeneficiaryFullName,
            identity.StatutoryIdType,
            identity.StatutoryIdNumber,
            identity.BeneficiaryTin,
            identity.CapturedByActorRef.ToString("D"),
            identity.CapturedByChannel,
            identity.CapturedAt,
            identity.LastUpdatedByActorRef.ToString("D"),
            identity.LastUpdatedByChannel,
            identity.LastUpdatedAt,
            identity.ReviewedByActorRef!.Value.ToString("D"),
            identity.ReviewedAt!.Value,
            identity.ApprovalDecisionReference!,
            identity.CorrelationReference.ToString("D"));

    private static void AddDisplayFact(IDictionary<string, string> context, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) context[key] = value.Trim();
    }

    private static string? FormatDuration(DateTimeOffset? entryTime, DateTimeOffset completedAt)
    {
        if (!entryTime.HasValue || completedAt < entryTime.Value) return null;
        var duration = completedAt - entryTime.Value;
        var totalHours = (long)Math.Floor(duration.TotalHours);
        return $"{totalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}";
    }

    private static bool HasNoInvoiceCustomerInformation(
        FiscalInvoiceCustomerInformationSnapshot? snapshot,
        string? statutoryIdNumber) =>
        string.IsNullOrWhiteSpace(snapshot?.CustomerName) &&
        string.IsNullOrWhiteSpace(snapshot?.Address) &&
        string.IsNullOrWhiteSpace(snapshot?.Tin) &&
        string.IsNullOrWhiteSpace(snapshot?.BusinessStyle) &&
        string.IsNullOrWhiteSpace(statutoryIdNumber);

    private static void Validate(ZeroPayableStatutoryFiscalIssuanceCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(command.Finality);
        ArgumentNullException.ThrowIfNull(command.CompletionAuthority);
        var finality = command.Finality;
        var authority = command.CompletionAuthority;

        if (finality.FinalityState != StatutoryDiscountFinalityStates.ZeroPayableStatutoryFinality ||
            authority.CompletionBasis != CompletionBasisCodes.ZeroPayableStatutoryFinality ||
            authority.DurableSourceReferenceId != finality.StatutoryDiscountPayableBasisApplicationCommandId ||
            authority.ParkingSessionId != finality.ParkingSessionId ||
            authority.TariffSnapshotId != finality.AppliedTariffSnapshotId ||
            authority.SiteId != finality.SiteId || authority.SiteGroupId != finality.SiteGroupId ||
            authority.FinalPayableAmountMinorUnits != 0 || finality.FinalPayableAmountMinorUnits != 0 ||
            finality.OriginalAmountMinorUnits <= 0 ||
            finality.StatutoryWaiverAmountMinorUnits != finality.OriginalAmountMinorUnits ||
            command.VatExclusiveBasisAmountMinorUnits < 0 || finality.VatAmountMinorUnits < 0 ||
            command.VatExclusiveBasisAmountMinorUnits + finality.VatAmountMinorUnits != finality.OriginalAmountMinorUnits ||
            command.Cashier is null ||
            !command.Cashier.IsValid() ||
            string.IsNullOrWhiteSpace(command.VatTreatment) ||
            string.IsNullOrWhiteSpace(command.PolicyResolutionBasis) ||
            finality.PolicyVersionId == Guid.Empty ||
            string.IsNullOrWhiteSpace(finality.PolicyCode) ||
            NormalizePolicyResolutionBasis(command.PolicyResolutionBasis) != "LOCAL_ORDINANCE" ||
            command.StatutoryRequestReference == Guid.Empty ||
            authority.PaymentAttemptId is not null || authority.PaymentConfirmationId is not null)
        {
            throw new InvalidOperationException("ZERO_PAYABLE_STATUTORY_FISCAL_CONTEXT_INVALID");
        }
    }

    private static string NormalizePolicyResolutionBasis(string value) =>
        value.Trim().ToUpperInvariant() switch
        {
            "LOCAL_ORDINANCE" => "LOCAL_ORDINANCE",
            "LOCAL_ORDINANCE_APPLIED" => "LOCAL_ORDINANCE",
            _ => "INTERNAL_POLICY_REFERENCE"
        };

    private static void EnsureExistingMatches(
        FiscalIssuanceReferenceRecord reference,
        ZeroPayableStatutoryFiscalIssuanceCommand command,
        string upstreamReference)
    {
        var finality = command.Finality;
        if (reference.CompletionBasis != FiscalCompletionBasisCodes.ZeroPayableStatutoryFinality ||
            reference.CompletionAuthorityReferenceId != finality.StatutoryDiscountPayableBasisApplicationCommandId ||
            reference.StatutoryDiscountDecisionCommandId != finality.StatutoryDiscountDecisionCommandId ||
            reference.StatutoryDiscountPayableBasisApplicationCommandId != finality.StatutoryDiscountPayableBasisApplicationCommandId ||
            reference.StatutoryDiscountValidationId != finality.StatutoryDiscountValidationId ||
            reference.AppliedPolicyReferenceId != finality.AppliedPolicyReferenceId ||
            reference.ParkingSessionId != finality.ParkingSessionId ||
            reference.TariffSnapshotId != finality.AppliedTariffSnapshotId ||
            reference.SiteId != finality.SiteId ||
            reference.PaymentAttemptId is not null || reference.PaymentConfirmationId is not null ||
            !string.Equals(reference.UpstreamFinalityReference, upstreamReference, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("ZERO_PAYABLE_STATUTORY_FISCAL_REFERENCE_CONFLICT");
        }
    }

    private static bool IsFiscalPrerequisiteSatisfied(FiscalIssuanceReferenceRecord reference) =>
        reference.CompletionBasis == FiscalCompletionBasisCodes.ZeroPayableStatutoryFinality &&
        FiscalIssuanceOrchestrationService.IsNormalExitAuthorizationGatingReady(reference) &&
        !string.IsNullOrWhiteSpace(reference.ElectronicJournalEventReference);

    private static bool CanRetry(FiscalIssuanceReferenceRecord reference) =>
        reference.FiscalIssuanceState is FiscalIssuanceIntegrationState.PendingFiscalIssuance or
            FiscalIssuanceIntegrationState.FiscalIssuanceRequested or
            FiscalIssuanceIntegrationState.FiscalIssuanceUnknown ||
        reference.FiscalIssuanceState == FiscalIssuanceIntegrationState.FiscalIssuanceFailedService &&
            reference.LatestErrorPosture == FiscalIssuanceErrorPosture.RetryAfterServiceRecovery ||
        reference.FiscalIssuanceState == FiscalIssuanceIntegrationState.FiscalIssuanceFailedConfiguration &&
            reference.LatestErrorPosture == FiscalIssuanceErrorPosture.RetryAfterConfigurationCorrection;

    private static ZeroPayableStatutoryFiscalIssuanceResult ToResult(
        FiscalIssuanceReferenceRecord reference,
        bool posServerCallAttempted,
        string? safeErrorCode) =>
        new(
            reference.FiscalIssuanceReferenceId,
            IsFiscalPrerequisiteSatisfied(reference),
            posServerCallAttempted,
            reference.FiscalIssuanceState,
            reference.PosServerFiscalDocumentId,
            reference.FiscalDocumentNumber,
            reference.ElectronicJournalEventReference,
            reference.CompletionBasis,
            reference.CompletionAuthorityReferenceId,
            safeErrorCode);
}

public sealed record ZeroPayableStatutoryFiscalIssuanceCommand(
    StatutoryDiscountZeroPayableFinality Finality,
    CompletionAuthority CompletionAuthority,
    Guid StatutoryRequestReference,
    long VatExclusiveBasisAmountMinorUnits,
    string VatTreatment,
    string PolicyResolutionBasis,
    string? StatutoryIdNumber = null,
    ZeroPayableFiscalCashierAttribution? Cashier = null)
{
    public ZeroPayableFiscalCashierAttribution CashierAttribution =>
        Cashier ?? throw new InvalidOperationException("ZERO_PAYABLE_FISCAL_CASHIER_ATTRIBUTION_REQUIRED");
}

public sealed record ZeroPayableFiscalCashierAttribution(
    string CompletionChannel,
    Guid? CashierUserId,
    string CashierDisplayName,
    string? TerminalIdentifier = null)
{
    public static ZeroPayableFiscalCashierAttribution WebPay() =>
        new(StatutoryDiscountSourceChannels.WebPay, null, "System");

    public static ZeroPayableFiscalCashierAttribution Apt(Guid userId, string displayName, string terminalIdentifier) =>
        new(StatutoryDiscountSourceChannels.AssistedPaymentTerminal, userId, displayName, terminalIdentifier.Trim());

    public bool IsValid()
    {
        if (string.Equals(CompletionChannel, StatutoryDiscountSourceChannels.WebPay, StringComparison.Ordinal))
            return CashierUserId is null && string.Equals(CashierDisplayName, "System", StringComparison.Ordinal);

        return string.Equals(CompletionChannel, StatutoryDiscountSourceChannels.AssistedPaymentTerminal, StringComparison.Ordinal) &&
               CashierUserId is { } userId && userId != Guid.Empty &&
               !string.IsNullOrWhiteSpace(CashierDisplayName) &&
               !string.IsNullOrWhiteSpace(TerminalIdentifier);
    }
}

public sealed record ZeroPayableStatutoryFiscalIssuanceResult(
    Guid FiscalIssuanceReferenceId,
    bool FiscalPrerequisiteSatisfied,
    bool PosServerCallAttempted,
    FiscalIssuanceIntegrationState FiscalIssuanceState,
    Guid? PosServerFiscalDocumentId,
    string? FiscalDocumentNumber,
    string? ElectronicJournalEventReference,
    string CompletionBasis,
    Guid? CompletionAuthorityReferenceId,
    string? SafeErrorCode);
