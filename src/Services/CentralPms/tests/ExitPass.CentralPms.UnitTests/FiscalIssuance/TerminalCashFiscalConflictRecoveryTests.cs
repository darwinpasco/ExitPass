using ExitPass.CentralPms.Application.FiscalIssuance;
using ExitPass.CentralPms.Application.Payments;
using ExitPass.CentralPms.Application.TerminalCashPayments;
using ExitPass.CentralPms.Application.VendorPaymentAcknowledgments;
using ExitPass.CentralPms.Domain.FiscalIssuance;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace ExitPass.CentralPms.UnitTests.FiscalIssuance;

public sealed class TerminalCashFiscalConflictRecoveryTests
{
    private static readonly Guid TenderId = Guid.Parse("31000000-0000-4000-8000-000000000001");
    private static readonly Guid AttemptId = Guid.Parse("31000000-0000-4000-8000-000000000002");
    private static readonly Guid ConfirmationId = Guid.Parse("31000000-0000-4000-8000-000000000003");
    private static readonly Guid SessionId = Guid.Parse("31000000-0000-4000-8000-000000000004");
    private static readonly Guid TariffId = Guid.Parse("31000000-0000-4000-8000-000000000005");
    private static readonly Guid SiteId = Guid.Parse("31000000-0000-4000-8000-000000000006");
    private static readonly Guid SiteGroupId = Guid.Parse("31000000-0000-4000-8000-000000000007");
    private static readonly Guid PosId = Guid.Parse("31000000-0000-4000-8000-000000000008");
    private static readonly Guid ReferenceId = Guid.Parse("31000000-0000-4000-8000-000000000009");
    private static readonly Guid TransactionCorrelation = Guid.Parse("31000000-0000-4000-8000-000000000010");
    private static readonly Guid FiscalCorrelation = Guid.Parse("31000000-0000-4000-8000-000000000011");
    private static readonly Guid ActorId = Guid.Parse("31000000-0000-4000-8000-000000000012");
    private static readonly Guid DocumentId = Guid.Parse("31000000-0000-4000-8000-000000000013");
    private static readonly Guid WebPayChannelTerminalId = Guid.Parse("31000000-0000-4000-8000-000000000014");
    private static readonly Guid AptChannelTerminalId = Guid.Parse("31000000-0000-4000-8000-000000000015");
    private static readonly Guid CashCustodySessionId = Guid.Parse("31000000-0000-4000-8000-000000000016");
    private const string PosRef = "site-pos-server-recovery";
    private const string WebPayTerminalIdentifier = "PITX-L3-WEBPAY-01";
    private const string AptTerminalIdentifier = "terminal-01";
    private const string SemanticHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string CorrectedSemanticHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const long AmountMinorUnits = 4_500;

    [Fact]
    public async Task Recover_WhenOnlyReportingPeriodConflictRemains_ReusesReferenceAndExecutesOnce()
    {
        var fixture = CreateFixture();

        var result = await fixture.Service.RecoverConfigurationFailureAsync(Command(), default);

        Assert.True(result.RecoveryExecuted);
        Assert.False(result.IdempotentReadback);
        Assert.Equal(ReferenceId, result.FiscalIssuance.FiscalIssuanceReferenceId);
        Assert.Equal(DocumentId, result.FiscalIssuance.PosFiscalDocumentId);
        Assert.Equal(FiscalIssuanceIntegrationState.FiscalIssuanceRecorded, result.FiscalIssuance.FiscalIssuanceState);
        await fixture.PosIntegration.Received(1).TryIssueFiscalDocumentViaPosServerAsync(
            ReferenceId,
            Arg.Is<CentralPmsFiscalDocumentMappingContext>(value =>
                value.SiteId == SiteId &&
                value.SitePosServerId == PosId &&
                value.ReferenceContext["ticket_number"] == "CASH-TICKET-001" &&
                value.ReferenceContext["plate_number"] == "CASH 1001" &&
                value.ReferenceContext["branch_site"] == "PITX Level 3" &&
                value.ReferenceContext["entry_time"] == "2026-09-28T04:15:59.0000000+00:00" &&
                value.ReferenceContext["payment_time"] == "2026-09-28T06:31:29.0000000+00:00" &&
                value.ReferenceContext["parking_duration"] == "02:15:30" &&
                value.ReferenceContext["payment_method"] == "CASH" &&
                value.ReferenceContext["completion_channel"] == "ASSISTED_PAYMENT_TERMINAL" &&
                !value.ReferenceContext.ContainsKey("request_origin") &&
                value.ReferenceContext["cashier_display_name"] == "Juan Dela Cruz" &&
                value.ReferenceContext["tendered_amount_minor_units"] == "4500" &&
                value.ReferenceContext["change_amount_minor_units"] == "0"),
            Arg.Is<PosServerCreateResultRecordingContext>(value =>
                value.CorrelationId == FiscalCorrelation && value.ServiceIdentityId == ActorId),
            Arg.Any<CancellationToken>());
        fixture.HashCalculator.Received(1).Calculate(
            Arg.Is<PosServerFiscalDocumentCreateRequest>(value =>
                value.SiteId == SiteId &&
                value.SitePosServerId == PosId));
        await fixture.AuditRepository.Received(2).RecordAsync(
            Arg.Is<FiscalExceptionControlledRetryExecutionAttemptWrite>(value =>
                value.FiscalIssuanceReferenceId == ReferenceId &&
                value.SemanticRequestHashValue == SemanticHash &&
                value.UpstreamFinalityReference == UpstreamReference() &&
                value.SafeSummary.Contains("approval=authorized-test-approval", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RecoverBusinessDate_WhenOriginalUtcDateWasClosed_UsesPosDateAndPreservesOriginalHash()
    {
        var fixture = CreateFixture(
            BusinessDateFailureReference(),
            businessDateCorrection: true);

        var result = await fixture.Service.RecoverBusinessDateFailureAsync(BusinessDateCommand(), default);

        Assert.True(result.RecoveryExecuted);
        Assert.Equal(FiscalIssuanceIntegrationState.FiscalIssuanceRecorded, result.FiscalIssuance.FiscalIssuanceState);
        await fixture.PosClient.Received(1).CreateFiscalDocumentAsync(
            Arg.Is<PosServerFiscalDocumentCreateRequest>(request =>
                request.BusinessDayDate == new DateOnly(2026, 10, 21) &&
                request.UpstreamFinalityRef == UpstreamReference()),
            Arg.Any<CancellationToken>());
        await fixture.PosIntegration.DidNotReceiveWithAnyArgs()
            .TryIssueFiscalDocumentViaPosServerAsync(default, default!, default!, default);
        await fixture.AuditRepository.Received().RecordAsync(
            Arg.Is<FiscalExceptionControlledRetryExecutionAttemptWrite>(attempt =>
                attempt.SemanticRequestHashValue == CorrectedSemanticHash &&
                attempt.UpstreamFinalityReference == UpstreamReference()),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RecoverBusinessDate_WhenPosAlreadyHasIdempotencyEvidence_FailsClosed()
    {
        var resolution = BusinessDateResolution() with
        {
            IdempotencyRecordExists = true,
            ExistingSemanticRequestHash = SemanticHash
        };
        var fixture = CreateFixture(
            BusinessDateFailureReference(),
            businessDateCorrection: true,
            businessDateResolution: resolution);

        var rejection = await Assert.ThrowsAsync<TerminalCashFiscalIssuanceRejectedException>(
            () => fixture.Service.RecoverBusinessDateFailureAsync(BusinessDateCommand(), default));

        Assert.Equal("TERMINAL_CASH_FISCAL_BUSINESS_DATE_RECOVERY_PREFLIGHT_FAILED", rejection.ErrorCode);
        await fixture.PosClient.DidNotReceiveWithAnyArgs().CreateFiscalDocumentAsync(default!, default);
    }

    [Fact]
    public async Task Recover_WhenAssignmentMismatchRemains_ReusesSameGovernedObligation()
    {
        const string code = "fiscal_reporting_period_assignment_mismatch";
        var reference = Reference() with
        {
            LatestErrorCode = code,
            LatestExceptionReason = FiscalIssuanceExceptionReason.FiscalReportingPeriodAssignmentMismatch,
            LatestErrorPosture = FiscalIssuanceErrorPosture.RetryAfterConfigurationCorrection
        };
        var fixture = CreateFixture(reference);

        var result = await fixture.Service.RecoverConfigurationFailureAsync(
            Command() with { ReasonCode = code },
            default);

        Assert.True(result.RecoveryExecuted);
        Assert.Equal(ReferenceId, result.FiscalIssuance.FiscalIssuanceReferenceId);
        await fixture.PosIntegration.Received(1).TryIssueFiscalDocumentViaPosServerAsync(
            ReferenceId,
            Arg.Any<CentralPmsFiscalDocumentMappingContext>(),
            Arg.Any<PosServerCreateResultRecordingContext>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Recover_WhenSalesInvoiceHeaderProfileConfigurationWasCorrected_IsEligibleWithoutRewritingHistoricalError()
    {
        const string code = "sales_invoice_header_profile_not_found";
        var reference = Reference() with
        {
            FiscalIssuanceState = FiscalIssuanceIntegrationState.FiscalIssuanceFailedConfiguration,
            LatestErrorCode = code,
            LatestErrorPosture = FiscalIssuanceErrorPosture.RetryAfterConfigurationCorrection
        };
        var fixture = CreateFixture(reference);

        var result = await fixture.Service.RecoverConfigurationFailureAsync(
            Command() with
            {
                ReasonCode = code,
                SafeJustification = "The governed Sales Invoice header profile configuration is now ready."
            },
            default);

        Assert.True(result.RecoveryExecuted);
        Assert.Equal(code, reference.LatestErrorCode);
        await fixture.PosIntegration.Received(1).TryIssueFiscalDocumentViaPosServerAsync(
            ReferenceId,
            Arg.Is<CentralPmsFiscalDocumentMappingContext>(value => value.SiteId == SiteId),
            Arg.Any<PosServerCreateResultRecordingContext>(),
            Arg.Any<CancellationToken>());
        await fixture.AuditRepository.Received(2).RecordAsync(
            Arg.Is<FiscalExceptionControlledRetryExecutionAttemptWrite>(value =>
                value.SafeSummary.Contains($"reason={code}", StringComparison.Ordinal) &&
                value.SafeSummary.Contains("approval=authorized-test-approval", StringComparison.Ordinal) &&
                value.SemanticRequestHashValue == SemanticHash &&
                value.UpstreamFinalityReference == UpstreamReference() &&
                value.ServiceIdentityId == ActorId &&
                value.CorrelationId == FiscalCorrelation),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("arbitrary_failed_configuration")]
    [InlineData("fiscal_reporting_period_closed")]
    [InlineData("fiscal_reporting_period_ambiguous")]
    public async Task Recover_WhenConfigurationErrorIsNotExplicitlyApproved_IsRejected(string errorCode)
    {
        var reference = Reference() with
        {
            FiscalIssuanceState = FiscalIssuanceIntegrationState.FiscalIssuanceFailedConfiguration,
            LatestErrorCode = errorCode,
            LatestErrorPosture = FiscalIssuanceErrorPosture.RetryAfterConfigurationCorrection
        };
        var fixture = CreateFixture(reference);

        var error = await Assert.ThrowsAsync<TerminalCashFiscalIssuanceRejectedException>(() =>
            fixture.Service.RecoverConfigurationFailureAsync(
                Command() with { ReasonCode = errorCode },
                default));

        Assert.Equal("TERMINAL_CASH_FISCAL_RECOVERY_REASON_NOT_APPROVED", error.ErrorCode);
        await fixture.PosIntegration.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(
            default, null!, null!, default);
    }

    [Fact]
    public async Task Recover_WhenSalesInvoiceHeaderProfileErrorIsNotRetryableConfigurationPosture_IsRejected()
    {
        const string code = "sales_invoice_header_profile_not_found";
        var fixture = CreateFixture(Reference() with
        {
            FiscalIssuanceState = FiscalIssuanceIntegrationState.FiscalIssuanceFailedConfiguration,
            LatestErrorCode = code,
            LatestErrorPosture = FiscalIssuanceErrorPosture.DoNotRetryWithoutRequestChange
        });

        var error = await Assert.ThrowsAsync<TerminalCashFiscalIssuanceRejectedException>(() =>
            fixture.Service.RecoverConfigurationFailureAsync(
                Command() with { ReasonCode = code },
                default));

        Assert.Equal("TERMINAL_CASH_FISCAL_RECOVERY_REASON_NOT_APPROVED", error.ErrorCode);
    }

    [Theory]
    [InlineData("fiscal_document_idempotency_conflict")]
    [InlineData("semantic_request_hash_mismatch")]
    [InlineData("amount_mismatch")]
    [InlineData("currency_mismatch")]
    [InlineData("fiscal_reference_mismatch")]
    public async Task Recover_WhenConflictIsSemantic_RemainsTerminal(string errorCode)
    {
        var fixture = CreateFixture(Reference() with { LatestErrorCode = errorCode });

        var error = await Assert.ThrowsAsync<TerminalCashFiscalIssuanceRejectedException>(() =>
            fixture.Service.RecoverConfigurationFailureAsync(
                Command() with { ReasonCode = errorCode },
                default));

        Assert.Equal("TERMINAL_CASH_FISCAL_RECOVERY_REASON_NOT_APPROVED", error.ErrorCode);
        await fixture.PosIntegration.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(
            default, null!, null!, default);
    }

    [Fact]
    public async Task Recover_WhenReportingPeriodStillUnavailable_RemainsRecoverableWithoutFiscalEvidence()
    {
        var stillBlocked = Reference() with
        {
            FiscalIssuanceState = FiscalIssuanceIntegrationState.FiscalIssuanceFailedConfiguration,
            LatestErrorPosture = FiscalIssuanceErrorPosture.RetryAfterConfigurationCorrection
        };
        var posResult = FailedReportingPeriodResult();
        var fixture = CreateFixture(posResultReference: stillBlocked, posResult: posResult);

        var result = await fixture.Service.RecoverConfigurationFailureAsync(Command(), default);

        Assert.True(result.RecoveryExecuted);
        Assert.Equal(FiscalIssuanceIntegrationState.FiscalIssuanceFailedConfiguration, result.FiscalIssuance.FiscalIssuanceState);
        Assert.Equal("fiscal_reporting_period_unavailable", result.FiscalIssuance.SafeErrorCode);
        await fixture.ExitAuthorization.DidNotReceiveWithAnyArgs().ExecuteAsync(null!, default);
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("amount")]
    [InlineData("currency")]
    [InlineData("confirmation")]
    [InlineData("delivery-hash")]
    [InlineData("delivery-key")]
    [InlineData("correlation")]
    [InlineData("reason")]
    public async Task Recover_WhenExpectedDurableFactDiffers_FailsClosedBeforePos(string mismatch)
    {
        var fixture = CreateFixture();
        var command = Command();
        command = mismatch switch
        {
            "hash" => command with { ExpectedFiscalSemanticRequestHash = new string('b', 64) },
            "amount" => command with { ExpectedAmountMinorUnits = AmountMinorUnits + 1 },
            "currency" => command with { ExpectedCurrency = "USD" },
            "confirmation" => command with { ExpectedPaymentConfirmationId = Guid.NewGuid() },
            "delivery-hash" => command with { ExpectedDeliveryRequestHash = new string('c', 64) },
            "delivery-key" => command with { DeliveryIdempotencyKey = "different-key" },
            "correlation" => command with { RecoveryCorrelationId = Guid.NewGuid() },
            "reason" => command with { ReasonCode = "different_conflict" },
            _ => command
        };

        var error = await Assert.ThrowsAsync<TerminalCashFiscalIssuanceRejectedException>(() =>
            fixture.Service.RecoverConfigurationFailureAsync(command, default));
        Assert.Equal(
            mismatch == "hash"
                ? "TERMINAL_CASH_FISCAL_RECOVERY_SEMANTIC_HASH_MISMATCH"
                : mismatch == "delivery-hash"
                    ? "TERMINAL_CASH_FISCAL_RECOVERY_DELIVERY_HASH_MISMATCH"
                    : mismatch == "delivery-key"
                        ? "TERMINAL_CASH_FISCAL_RECOVERY_IDEMPOTENCY_KEY_MISMATCH"
                        : mismatch == "reason"
                            ? "TERMINAL_CASH_FISCAL_RECOVERY_REASON_NOT_APPROVED"
                            : "TERMINAL_CASH_FISCAL_RECOVERY_ANCESTRY_MISMATCH",
            error.ErrorCode);
        await fixture.PosIntegration.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(
            default, null!, null!, default);
    }

    [Theory]
    [InlineData("site", "SITE_POS_SERVER_SITE_MISMATCH")]
    [InlineData("pos", "TERMINAL_CASH_FISCAL_RECOVERY_POS_BINDING_MISMATCH")]
    public async Task Recover_WhenSiteOrPosBindingDiffers_FailsClosedBeforePos(
        string mismatch,
        string expectedErrorCode)
    {
        var resolution = mismatch == "site"
            ? SitePosServerBindingResolution.Failed(SitePosServerBindingResolutionCodes.SiteMismatch)
            : SitePosServerBindingResolution.Success(new SitePosServerEndpointOptions
            {
                SiteId = SiteId,
                SitePosServerId = Guid.Parse("31000000-0000-4000-8000-000000000099"),
                SitePosServerRef = PosRef,
                Environment = "Test",
                Enabled = true
            });
        var fixture = CreateFixture(bindingResolution: resolution);

        var error = await Assert.ThrowsAsync<TerminalCashFiscalIssuanceRejectedException>(() =>
            fixture.Service.RecoverConfigurationFailureAsync(Command(), default));

        Assert.Equal(expectedErrorCode, error.ErrorCode);
        await fixture.PosIntegration.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(
            default, null!, null!, default);
    }

    [Fact]
    public async Task Recover_WhenExitAuthorizationAlreadyExists_DeniesPosSubmission()
    {
        var fixture = CreateFixture(exitAuthorizationCount: 1);

        var error = await Assert.ThrowsAsync<TerminalCashFiscalIssuanceRejectedException>(() =>
            fixture.Service.RecoverConfigurationFailureAsync(Command(), default));

        Assert.Equal("TERMINAL_CASH_FISCAL_RECOVERY_EXIT_ALREADY_AUTHORIZED", error.ErrorCode);
        await fixture.PosIntegration.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(
            default, null!, null!, default);
    }

    [Fact]
    public async Task Recover_WhenReferenceContainsUnexpectedFiscalEvidence_DeniesPosSubmission()
    {
        var fixture = CreateFixture(Reference() with { PosServerFiscalDocumentId = Guid.NewGuid() });

        var error = await Assert.ThrowsAsync<TerminalCashFiscalIssuanceRejectedException>(() =>
            fixture.Service.RecoverConfigurationFailureAsync(Command(), default));

        Assert.Equal("TERMINAL_CASH_FISCAL_RECOVERY_EXISTING_EVIDENCE_AMBIGUOUS", error.ErrorCode);
        await fixture.PosIntegration.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(
            default, null!, null!, default);
    }

    [Fact]
    public async Task Recover_WhenAlreadyCompleted_PerformsIdempotentReadbackWithoutPosSubmission()
    {
        var completed = RecordedReference(FiscalIssuanceResultClassification.IdempotentReplay);
        var fixture = CreateFixture(completed);

        var result = await fixture.Service.RecoverConfigurationFailureAsync(Command(), default);

        Assert.False(result.RecoveryExecuted);
        Assert.True(result.IdempotentReadback);
        Assert.Equal(DocumentId, result.FiscalIssuance.PosFiscalDocumentId);
        await fixture.PosIntegration.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(
            default, null!, null!, default);
    }

    [Fact]
    public async Task Recover_WhenConcurrentLeaseIsHeld_DeniesSecondEffectiveRetry()
    {
        var fixture = CreateFixture(lockAvailable: false);

        var error = await Assert.ThrowsAsync<TerminalCashFiscalIssuanceRejectedException>(() =>
            fixture.Service.RecoverConfigurationFailureAsync(Command(), default));

        Assert.Equal("TERMINAL_CASH_FISCAL_RECOVERY_IN_PROGRESS", error.ErrorCode);
        await fixture.PosIntegration.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(
            default, null!, null!, default);
    }

    [Fact]
    public async Task RecoverService_WhenPersistenceWriteFailedAndServiceRecovered_ExecutesGovernedRetry()
    {
        var fixture = CreateFixture(ServiceFailureReference());

        var result = await fixture.Service.RecoverServiceFailureAsync(ServiceCommand(), default);

        Assert.True(result.RecoveryExecuted);
        Assert.Equal("EXECUTED", result.RecoveryStatus);
        Assert.Equal(FiscalIssuanceIntegrationState.FiscalIssuanceRecorded, result.FiscalIssuance.FiscalIssuanceState);
        await fixture.ExitAuthorization.Received(1).ExecuteAsync(
            Arg.Is<IssueExitAuthorizationCommand>(value =>
                value.PaymentAttemptId == AttemptId && value.ParkingSessionId == SessionId),
            Arg.Any<CancellationToken>());
        await fixture.VendorAcknowledgment.Received(1).ProcessAsync(
            Arg.Is<VendorPaymentAcknowledgmentWorkflowCommand>(value =>
                value.PaymentAttemptId == AttemptId && value.PaymentConfirmationId == ConfirmationId),
            Arg.Any<CancellationToken>());
        await fixture.TerminalPayments.DidNotReceiveWithAnyArgs().CreateOrReadAsync(null!, default);
        await fixture.TerminalPayments.Received(1).GetByTerminalCashTenderIdAsync(
            TenderId,
            Arg.Any<CancellationToken>());
        Received.InOrder(() =>
        {
            fixture.AuditRepository.RecordAsync(
                Arg.Is<FiscalExceptionControlledRetryExecutionAttemptWrite>(value =>
                    value.ExecutionStatus == FiscalExceptionControlledRetryExecutionStatus.DryRunReady &&
                    value.SafeSummary.Contains("terminal_cash_service_failure_recovery", StringComparison.Ordinal) &&
                    value.SafeSummary.Contains("result=terminal_cash_service_failure_recovery_authorized", StringComparison.Ordinal)),
                Arg.Any<CancellationToken>());
            fixture.PosIntegration.TryIssueFiscalDocumentViaPosServerAsync(
                ReferenceId,
                Arg.Any<CentralPmsFiscalDocumentMappingContext>(),
                Arg.Any<PosServerCreateResultRecordingContext>(),
                Arg.Any<CancellationToken>());
            fixture.AuditRepository.RecordAsync(
                Arg.Is<FiscalExceptionControlledRetryExecutionAttemptWrite>(value =>
                    value.ExecutionStatus == FiscalExceptionControlledRetryExecutionStatus.Executed),
                Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task RecoverService_WhenConfigurationFailureIsPresented_RejectsWrongEndpoint()
    {
        var fixture = CreateFixture(Reference());

        var error = await Assert.ThrowsAsync<TerminalCashFiscalIssuanceRejectedException>(() =>
            fixture.Service.RecoverServiceFailureAsync(Command(), default));

        Assert.Equal("TERMINAL_CASH_FISCAL_SERVICE_RECOVERY_REASON_NOT_APPROVED", error.ErrorCode);
    }

    [Fact]
    public async Task RecoverConfiguration_WhenServiceFailureIsPresented_RejectsWrongEndpoint()
    {
        var fixture = CreateFixture(ServiceFailureReference());

        var error = await Assert.ThrowsAsync<TerminalCashFiscalIssuanceRejectedException>(() =>
            fixture.Service.RecoverConfigurationFailureAsync(ServiceCommand(), default));

        Assert.Equal("TERMINAL_CASH_FISCAL_RECOVERY_REASON_NOT_APPROVED", error.ErrorCode);
    }

    [Theory]
    [InlineData("unknown_service_failure", FiscalIssuanceIntegrationState.FiscalIssuanceFailedService, (int)FiscalIssuanceErrorPosture.RetryAfterServiceRecovery)]
    [InlineData("fiscal_reporting_period_unavailable", FiscalIssuanceIntegrationState.FiscalIssuanceFailedService, (int)FiscalIssuanceErrorPosture.RetryAfterServiceRecovery)]
    [InlineData(null, FiscalIssuanceIntegrationState.FiscalIssuanceFailedService, (int)FiscalIssuanceErrorPosture.RetryAfterServiceRecovery)]
    [InlineData("", FiscalIssuanceIntegrationState.FiscalIssuanceFailedService, (int)FiscalIssuanceErrorPosture.RetryAfterServiceRecovery)]
    [InlineData("persistence_write_failed", FiscalIssuanceIntegrationState.FiscalIssuanceFailedConfiguration, (int)FiscalIssuanceErrorPosture.RetryAfterServiceRecovery)]
    [InlineData("persistence_write_failed", FiscalIssuanceIntegrationState.FiscalIssuanceFailedService, 999)]
    [InlineData("persistence_write_failed", FiscalIssuanceIntegrationState.FiscalIssuanceFailedService, (int)FiscalIssuanceErrorPosture.DoNotRetryWithoutRequestChange)]
    [InlineData("persistence_write_failed", FiscalIssuanceIntegrationState.FiscalIssuanceFailedService, (int)FiscalIssuanceErrorPosture.RetryAfterConfigurationCorrection)]
    public async Task RecoverService_WhenEligibilityPolicyDoesNotExactlyMatch_FailsClosed(
        string? errorCode,
        FiscalIssuanceIntegrationState state,
        int postureValue)
    {
        var reference = ServiceFailureReference() with
        {
            LatestErrorCode = errorCode,
            FiscalIssuanceState = state,
            LatestErrorPosture = (FiscalIssuanceErrorPosture)postureValue
        };
        var fixture = CreateFixture(reference);
        var command = ServiceCommand() with
        {
            ReasonCode = string.IsNullOrEmpty(errorCode) ? "persistence_write_failed" : errorCode
        };

        var error = await Assert.ThrowsAsync<TerminalCashFiscalIssuanceRejectedException>(() =>
            fixture.Service.RecoverServiceFailureAsync(command, default));

        Assert.Equal("TERMINAL_CASH_FISCAL_SERVICE_RECOVERY_REASON_NOT_APPROVED", error.ErrorCode);
        await fixture.PosIntegration.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(
            default, null!, null!, default);
    }

    [Theory]
    [InlineData("attempt")]
    [InlineData("confirmation")]
    [InlineData("session")]
    [InlineData("tariff")]
    [InlineData("amount")]
    [InlineData("currency")]
    [InlineData("delivery-hash")]
    [InlineData("semantic-hash")]
    [InlineData("upstream")]
    [InlineData("transaction-correlation")]
    [InlineData("fiscal-correlation")]
    public async Task RecoverService_WhenImmutableExpectedFactDiffers_FailsClosed(string mismatch)
    {
        var fixture = CreateFixture(ServiceFailureReference());
        var command = ServiceCommand();
        command = mismatch switch
        {
            "attempt" => command with { ExpectedPaymentAttemptId = Guid.NewGuid() },
            "confirmation" => command with { ExpectedPaymentConfirmationId = Guid.NewGuid() },
            "session" => command with { ExpectedParkingSessionId = Guid.NewGuid() },
            "tariff" => command with { ExpectedTariffSnapshotId = Guid.NewGuid() },
            "amount" => command with { ExpectedAmountMinorUnits = AmountMinorUnits + 1 },
            "currency" => command with { ExpectedCurrency = "USD" },
            "delivery-hash" => command with { ExpectedDeliveryRequestHash = new string('b', 64) },
            "semantic-hash" => command with { ExpectedFiscalSemanticRequestHash = new string('c', 64) },
            "upstream" => command with { ExpectedUpstreamFinalityReference = "different-finality" },
            "transaction-correlation" => command with { ExpectedTransactionCorrelationId = Guid.NewGuid() },
            "fiscal-correlation" => command with { ExpectedFiscalCorrelationId = Guid.NewGuid() },
            _ => command
        };

        await Assert.ThrowsAsync<TerminalCashFiscalIssuanceRejectedException>(() =>
            fixture.Service.RecoverServiceFailureAsync(command, default));
        await fixture.PosIntegration.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(
            default, null!, null!, default);
    }

    [Theory]
    [InlineData("PENDING", "RECORDED")]
    [InlineData("CONFIRMED", "PENDING")]
    public async Task RecoverService_WhenPaymentFinalityIsNotConfirmedAndRecorded_FailsClosed(
        string attemptStatus,
        string confirmationStatus)
    {
        var facts = RecoveryFacts() with
        {
            PaymentAttemptStatus = attemptStatus,
            PaymentConfirmationStatus = confirmationStatus
        };
        var fixture = CreateFixture(ServiceFailureReference(), guardFacts: facts);

        var error = await Assert.ThrowsAsync<TerminalCashFiscalIssuanceRejectedException>(() =>
            fixture.Service.RecoverServiceFailureAsync(ServiceCommand(), default));

        Assert.Equal("TERMINAL_CASH_FISCAL_RECOVERY_PAYMENT_FACTS_MISMATCH", error.ErrorCode);
    }

    [Fact]
    public async Task RecoverService_WhenFiscalEvidenceIsPartial_FailsClosed()
    {
        var fixture = CreateFixture(ServiceFailureReference() with { FiscalSequenceValue = 11 });

        var error = await Assert.ThrowsAsync<TerminalCashFiscalIssuanceRejectedException>(() =>
            fixture.Service.RecoverServiceFailureAsync(ServiceCommand(), default));

        Assert.Equal("TERMINAL_CASH_FISCAL_RECOVERY_EXISTING_EVIDENCE_AMBIGUOUS", error.ErrorCode);
    }

    [Fact]
    public async Task RecoverService_WhenFiscalEvidenceIsComplete_ReturnsGovernedReadback()
    {
        var fixture = CreateFixture(RecordedReference(FiscalIssuanceResultClassification.NewlyCreated));

        var result = await fixture.Service.RecoverServiceFailureAsync(ServiceCommand(), default);

        Assert.True(result.IdempotentReadback);
        Assert.False(result.RecoveryExecuted);
        Assert.Equal("ALREADY_COMPLETED", result.RecoveryStatus);
        await fixture.PosIntegration.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(
            default, null!, null!, default);
    }

    [Fact]
    public async Task RecoverService_WhenPosReturnsIdempotentReplay_RecordsReplayMatched()
    {
        var replay = SuccessfulPosResult() with
        {
            ResultClassification = FiscalIssuanceResultClassification.IdempotentReplay
        };
        var fixture = CreateFixture(
            ServiceFailureReference(),
            posResultReference: RecordedReference(FiscalIssuanceResultClassification.IdempotentReplay),
            posResult: replay);

        var result = await fixture.Service.RecoverServiceFailureAsync(ServiceCommand(), default);

        Assert.Equal("REPLAY_MATCHED", result.RecoveryStatus);
        Assert.True(result.IdempotentReadback);
        await fixture.AuditRepository.Received(1).RecordAsync(
            Arg.Is<FiscalExceptionControlledRetryExecutionAttemptWrite>(value =>
                value.ExecutionStatus == FiscalExceptionControlledRetryExecutionStatus.ReplayMatched),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RecoverService_WhenPosConflicts_RecordsConflictWithoutExitAuthorization()
    {
        var pos = FailedPosResult(PosServerFiscalDocumentOutcome.Conflict, "semantic_request_hash_mismatch");
        var fixture = CreateFixture(ServiceFailureReference(), posResultReference: ServiceFailureReference(), posResult: pos);

        var result = await fixture.Service.RecoverServiceFailureAsync(ServiceCommand(), default);

        Assert.Equal("CONFLICT", result.RecoveryStatus);
        await fixture.ExitAuthorization.DidNotReceiveWithAnyArgs().ExecuteAsync(null!, default);
    }

    [Fact]
    public async Task RecoverService_WhenPosRetryFails_RecordsFailedAndPreservesPaymentFinality()
    {
        var pos = FailedPosResult(PosServerFiscalDocumentOutcome.FailedService, "persistence_write_failed");
        var fixture = CreateFixture(ServiceFailureReference(), posResultReference: ServiceFailureReference(), posResult: pos);

        var result = await fixture.Service.RecoverServiceFailureAsync(ServiceCommand(), default);

        Assert.Equal("FAILED", result.RecoveryStatus);
        Assert.Equal(AttemptId, result.FiscalIssuance.PaymentAttemptId);
        Assert.Equal(ConfirmationId, result.FiscalIssuance.PaymentConfirmationId);
        await fixture.ExitAuthorization.DidNotReceiveWithAnyArgs().ExecuteAsync(null!, default);
    }

    [Fact]
    public async Task RecoverService_WhenRecoveryLockIsHeld_DoesNotExecute()
    {
        var fixture = CreateFixture(ServiceFailureReference(), lockAvailable: false);

        var error = await Assert.ThrowsAsync<TerminalCashFiscalIssuanceRejectedException>(() =>
            fixture.Service.RecoverServiceFailureAsync(ServiceCommand(), default));

        Assert.Equal("TERMINAL_CASH_FISCAL_RECOVERY_IN_PROGRESS", error.ErrorCode);
    }

    [Theory]
    [InlineData("site", "SITE_POS_SERVER_SITE_MISMATCH")]
    [InlineData("pos", "TERMINAL_CASH_FISCAL_RECOVERY_POS_BINDING_MISMATCH")]
    public async Task RecoverService_WhenSiteOrPosBindingDiffers_FailsClosedBeforePos(
        string mismatch,
        string expectedErrorCode)
    {
        var resolution = mismatch == "site"
            ? SitePosServerBindingResolution.Failed(SitePosServerBindingResolutionCodes.SiteMismatch)
            : SitePosServerBindingResolution.Success(new SitePosServerEndpointOptions
            {
                SiteId = SiteId,
                SitePosServerId = Guid.Parse("31000000-0000-4000-8000-000000000099"),
                SitePosServerRef = PosRef,
                Environment = "Test",
                Enabled = true
            });
        var fixture = CreateFixture(ServiceFailureReference(), bindingResolution: resolution);

        var error = await Assert.ThrowsAsync<TerminalCashFiscalIssuanceRejectedException>(() =>
            fixture.Service.RecoverServiceFailureAsync(ServiceCommand(), default));

        Assert.Equal(expectedErrorCode, error.ErrorCode);
        await fixture.PosIntegration.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(
            default, null!, null!, default);
    }

    private static Fixture CreateFixture(
        FiscalIssuanceReferenceRecord? reference = null,
        int exitAuthorizationCount = 0,
        bool lockAvailable = true,
        FiscalIssuanceReferenceRecord? posResultReference = null,
        PosServerFiscalDocumentCreateResult? posResult = null,
        SitePosServerBindingResolution? bindingResolution = null,
        TerminalCashFiscalConflictRecoveryFacts? guardFacts = null,
        bool businessDateCorrection = false,
        PosServerFiscalBusinessDateResolutionResult? businessDateResolution = null)
    {
        reference ??= Reference();
        posResult ??= SuccessfulPosResult();
        posResultReference ??= RecordedReference(posResult.ResultClassification ?? FiscalIssuanceResultClassification.NewlyCreated);
        var cashPayment = businessDateCorrection ? BusinessDateCashPayment() : CashPayment();

        var terminalPayments = Substitute.For<ITerminalCashPaymentService>();
        terminalPayments.GetByTerminalCashTenderIdAsync(TenderId, Arg.Any<CancellationToken>())
            .Returns(cashPayment);
        var references = Substitute.For<IFiscalIssuanceReferenceRepository>();
        references.FindByFiscalIssuanceReferenceIdAsync(ReferenceId, Arg.Any<CancellationToken>())
            .Returns(reference);
        var posIntegration = Substitute.For<IFiscalIssuancePosServerLiveIntegrationService>();
        posIntegration.TryIssueFiscalDocumentViaPosServerAsync(
                ReferenceId,
                Arg.Any<CentralPmsFiscalDocumentMappingContext>(),
                Arg.Any<PosServerCreateResultRecordingContext>(),
                Arg.Any<CancellationToken>())
            .Returns(FiscalIssuancePosServerLiveIntegrationResult.Applied(
                MappedRequest(), posResult, posResultReference));
        var statutory = Substitute.For<ITerminalCashStatutoryFiscalLinkageReader>();
        statutory.ReadByAppliedTariffSnapshotAsync(cashPayment, Arg.Any<CancellationToken>())
            .Returns(TerminalCashStatutoryFiscalLinkageResult.NotApplicable());
        var binding = Substitute.For<ISitePosServerBindingResolver>();
        var options = Options();
        binding.Resolve(Arg.Any<SitePosServerBindingRequest>())
            .Returns(bindingResolution ?? SitePosServerBindingResolution.Success(options.Endpoints.Single()));
        var exitAuthorization = Substitute.For<IIssueExitAuthorizationUseCase>();
        exitAuthorization.ExecuteAsync(Arg.Any<IssueExitAuthorizationCommand>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.Arg<IssueExitAuthorizationCommand>();
                var now = DateTimeOffset.UtcNow;
                return new IssueExitAuthorizationResult(
                    ExitAuthorizationId: Guid.NewGuid(),
                    ParkingSessionId: request.ParkingSessionId,
                    TariffSnapshotId: TariffId,
                    CompletionBasis: CompletionBasisCodes.PaymentFinality,
                    CompletionAuthorityReferenceId: ConfirmationId,
                    PaymentAttemptId: request.PaymentAttemptId,
                    PaymentConfirmationId: ConfirmationId,
                    AuthorizationToken: "token",
                    AuthorizationStatus: "ISSUED",
                    IssuedAt: now,
                    ExpirationTimestamp: now.AddMinutes(15));
            });
        var hashCalculator = Substitute.For<IFiscalSemanticRequestHashCalculator>();
        hashCalculator.Calculate(Arg.Any<PosServerFiscalDocumentCreateRequest>())
            .Returns(call => businessDateCorrection &&
                call.Arg<PosServerFiscalDocumentCreateRequest>().BusinessDayDate == new DateOnly(2026, 10, 21)
                    ? HashResult(CorrectedSemanticHash)
                    : HashResult());
        var auditRepository = Substitute.For<IFiscalExceptionControlledRetryExecutionAuditRepository>();
        auditRepository.RecordAsync(
                Arg.Any<FiscalExceptionControlledRetryExecutionAttemptWrite>(),
                Arg.Any<CancellationToken>())
            .Returns(call => AuditRecord(call.Arg<FiscalExceptionControlledRetryExecutionAttemptWrite>()));
        var guard = Substitute.For<ITerminalCashFiscalConflictRecoveryGuardRepository>();
        guard.ReadAsync(AttemptId, ConfirmationId, Arg.Any<CancellationToken>())
            .Returns(guardFacts ?? RecoveryFacts(exitAuthorizationCount));
        var recoveryLock = Substitute.For<ITerminalCashFiscalConflictRecoveryLock>();
        recoveryLock.TryAcquireAsync(ReferenceId, Arg.Any<CancellationToken>())
            .Returns(lockAvailable ? new NoopLease() : null);

        var vendorAcknowledgment = Substitute.For<IVendorPaymentAcknowledgmentWorkflow>();
        var posClient = Substitute.For<IPosServerFiscalDocumentClient>();
        posClient.ResolveFiscalBusinessDateAsync(
                Arg.Any<PosServerFiscalBusinessDateResolutionRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(businessDateResolution ?? BusinessDateResolution());
        posClient.CreateFiscalDocumentAsync(
                Arg.Any<PosServerFiscalDocumentCreateRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(posResult);
        var orchestration = Substitute.For<IFiscalIssuanceOrchestrationService>();
        orchestration.MarkRequestedAsync(
                ReferenceId,
                Arg.Any<FiscalIssuanceTransitionContext>(),
                Arg.Any<CancellationToken>())
            .Returns(reference);
        orchestration.ApplyPosServerCreateResultAsync(
                ReferenceId,
                Arg.Any<PosServerFiscalDocumentCreateResult>(),
                Arg.Any<PosServerCreateResultRecordingContext>(),
                Arg.Any<CancellationToken>())
            .Returns(posResultReference);
        orchestration.ApplyPosServerFailureResultAsync(
                ReferenceId,
                Arg.Any<PosServerFiscalDocumentCreateResult>(),
                Arg.Any<PosServerCreateResultRecordingContext>(),
                Arg.Any<CancellationToken>())
            .Returns(reference);
        var service = new TerminalCashFiscalIssuanceService(
            terminalPayments,
            references,
            orchestration,
            posIntegration,
            statutory,
            binding,
            exitAuthorization,
            NullLogger<TerminalCashFiscalIssuanceService>.Instance,
            options,
            new PosServerFiscalDocumentRequestMapper(),
            hashCalculator,
            posClient,
            auditRepository,
            guard,
            recoveryLock,
            vendorAcknowledgment);
        return new Fixture(
            service, posIntegration, auditRepository, exitAuthorization, hashCalculator,
            vendorAcknowledgment, terminalPayments, posClient);
    }

    private static TerminalCashFiscalConflictRecoveryCommand Command() =>
        new(
            TenderId,
            ReferenceId,
            AttemptId,
            ConfirmationId,
            SessionId,
            TariffId,
            AmountMinorUnits,
            "PHP",
            "44136fa355b3678a1146ad16f7e8649e94fb4fc21fe77e8310c060f61caaff8a",
            SemanticHash,
            UpstreamReference(),
            $"terminal-cash-fiscal-{TenderId:N}",
            TransactionCorrelation,
            FiscalCorrelation,
            FiscalCorrelation,
            ActorId,
            "authorized-test-approval",
            "fiscal_reporting_period_unavailable",
            "The governed reporting period is now ready.");

    private static TerminalCashFiscalConflictRecoveryCommand ServiceCommand() =>
        Command() with
        {
            ReasonCode = "persistence_write_failed",
            SafeJustification = "The governed POS persistence service is now ready."
        };

    private static TerminalCashFiscalConflictRecoveryCommand BusinessDateCommand() =>
        Command() with
        {
            ReasonCode = "fiscal_reporting_period_closed",
            SafeJustification = "The original UTC calendar date was rejected and POS resolved the fiscal event date."
        };

    private static TerminalCashPaymentReadback CashPayment() =>
        new(
            Guid.NewGuid(), TenderId, AttemptId, CashCustodySessionId, SessionId, TariffId, AptTerminalIdentifier,
            SiteId, SiteGroupId, PosId.ToString("D"), Guid.NewGuid().ToString("D"), "shift-01", "PHP",
            AmountMinorUnits, AmountMinorUnits, 0, "CONFIRMED", ConfirmationId, "CREATED",
            "terminal-cash-payment:test", "terminal-cash-payment:sha256:v1",
            DateTimeOffset.Parse("2026-09-28T06:32:29Z"),
            DateTimeOffset.Parse("2026-09-28T18:31:29Z"),
            DateTimeOffset.Parse("2026-09-28T19:31:29Z"),
            TransactionCorrelation,
            "NOT_STARTED_IN_THIS_SLICE",
            "CASH-TICKET-001",
            "CASH 1001",
            "PITX Level 3",
            DateTimeOffset.Parse("2026-09-28T04:15:59Z"))
        {
            CashReceivedAt = DateTimeOffset.Parse("2026-09-28T06:31:29Z"),
            CashierDisplayName = "Juan Dela Cruz"
        };

    private static TerminalCashPaymentReadback BusinessDateCashPayment() =>
        CashPayment() with
        {
            ConfirmedAt = DateTimeOffset.Parse("2026-10-20T23:43:18Z")
        };

    private static FiscalIssuanceReferenceRecord Reference() =>
        new(
            FiscalIssuanceReferenceId: ReferenceId,
            PaymentConfirmationId: ConfirmationId,
            PaymentAttemptId: AttemptId,
            ParkingSessionId: SessionId,
            TariffSnapshotId: TariffId,
            SiteId: SiteId,
            SitePosServerId: PosId,
            SitePosServerRef: PosRef,
            PayableBasisRef: TariffId.ToString("D"),
            UpstreamFinalityReference: UpstreamReference(),
            PosServerFiscalDocumentId: null,
            FiscalIdentityId: null,
            FiscalSequencePolicyId: null,
            FiscalSequenceValue: null,
            FiscalDocumentNumber: null,
            FiscalSeries: null,
            FiscalNumberPrefixText: null,
            FiscalNumberSuffixText: null,
            FiscalNumberAssignedAt: null,
            FiscalNumberAssignedByRef: null,
            FiscalDocumentStatusCodeId: null,
            ResultClassification: null,
            FiscalIssuanceEvidenceStatus: null,
            FiscalNumberAssignmentState: FiscalNumberAssignmentState.NotAssigned,
            FiscalIssuanceState: FiscalIssuanceIntegrationState.FiscalIssuanceConflict,
            LatestExceptionReason: FiscalIssuanceExceptionReason.FiscalDocumentIdempotencyConflict,
            LatestErrorCode: "fiscal_reporting_period_unavailable",
            LatestErrorPosture: FiscalIssuanceErrorPosture.DoNotRetryWithoutRequestChange,
            CorrelationId: FiscalCorrelation,
            PosServerResponseTimestamp: null,
            FirstRecordedAt: DateTimeOffset.UtcNow.AddMinutes(-3),
            LastUpdatedAt: DateTimeOffset.UtcNow.AddMinutes(-2),
            RecordedByServiceIdentityId: ActorId,
            FiscalDocumentTypeCodeId: Options().Endpoints.Single().FiscalDocumentTypeCodeId,
            FiscalDocumentTypeCodeKey: "sales_invoice",
            SemanticRequestHashStatus: FiscalSemanticRequestHashSourceStatus.Available,
            SemanticRequestHashValue: SemanticHash,
            SemanticRequestHashAlgorithm: FiscalSemanticRequestHashCalculator.CurrentHashAlgorithm,
            SemanticRequestHashSourceVersion: FiscalSemanticRequestHashCalculator.CurrentHashSourceVersion,
            SemanticRequestHashSourceFactCount: 12,
            SemanticRequestHashSafeSummary: "semantic_request_hash_source_available",
            SemanticRequestHashRecordedAt: DateTimeOffset.UtcNow.AddMinutes(-2),
            CompletionBasis: FiscalCompletionBasisCodes.PaymentFinality,
            CompletionAuthorityReferenceId: ConfirmationId);

    private static FiscalIssuanceReferenceRecord ServiceFailureReference() =>
        Reference() with
        {
            FiscalIssuanceState = FiscalIssuanceIntegrationState.FiscalIssuanceFailedService,
            LatestExceptionReason = FiscalIssuanceExceptionReason.PersistenceWriteFailed,
            LatestErrorCode = "persistence_write_failed",
            LatestErrorPosture = FiscalIssuanceErrorPosture.RetryAfterServiceRecovery
        };

    private static FiscalIssuanceReferenceRecord BusinessDateFailureReference() =>
        Reference() with
        {
            FiscalIssuanceState = FiscalIssuanceIntegrationState.FiscalIssuanceFailedConfiguration,
            LatestExceptionReason = FiscalIssuanceExceptionReason.FiscalReportingPeriodClosed,
            LatestErrorCode = "fiscal_reporting_period_closed",
            LatestErrorPosture = FiscalIssuanceErrorPosture.RetryAfterConfigurationCorrection
        };

    private static TerminalCashFiscalConflictRecoveryFacts RecoveryFacts(int exitAuthorizationCount = 0) =>
        new(
            AttemptId, ConfirmationId, SessionId, TariffId, "CONFIRMED", "RECORDED",
            "PHP", AmountMinorUnits, "PHP", AmountMinorUnits, exitAuthorizationCount,
            TerminalCashCommandCount: 1,
            TerminalCashTenderId: TenderId,
            CashCustodySessionId: CashCustodySessionId);

    private static PosServerFiscalBusinessDateResolutionResult BusinessDateResolution() =>
        new(
            true,
            200,
            "fiscal_business_date_resolved",
            "resolved",
            new DateOnly(2026, 10, 21),
            DateTimeOffset.Parse("2026-10-20T23:00:00Z"),
            DateTimeOffset.Parse("2026-10-21T23:00:00Z"),
            "Asia/Manila",
            new TimeOnly(7, 0),
            false,
            null,
            null);

    private static FiscalIssuanceReferenceRecord RecordedReference(FiscalIssuanceResultClassification classification) =>
        Reference() with
        {
            PosServerFiscalDocumentId = DocumentId,
            FiscalIdentityId = Guid.NewGuid(),
            FiscalSequencePolicyId = Guid.NewGuid(),
            FiscalSequenceValue = 5,
            FiscalDocumentNumber = "SI-000005",
            FiscalSeries = "SI",
            FiscalNumberPrefixText = "SI-",
            FiscalNumberAssignedAt = DateTimeOffset.UtcNow,
            FiscalNumberAssignedByRef = "pos-server",
            FiscalDocumentStatusCodeId = Options().Endpoints.Single().FiscalDocumentStatusCodeId,
            ResultClassification = classification,
            FiscalIssuanceEvidenceStatus = FiscalIssuanceEvidenceStatus.FiscalDocumentNumberAssigned,
            FiscalNumberAssignmentState = FiscalNumberAssignmentState.Assigned,
            FiscalIssuanceState = classification == FiscalIssuanceResultClassification.IdempotentReplay
                ? FiscalIssuanceIntegrationState.FiscalIssuanceReplayed
                : FiscalIssuanceIntegrationState.FiscalIssuanceRecorded,
            LatestExceptionReason = null,
            LatestErrorCode = null,
            LatestErrorPosture = null
        };

    private static PosServerFiscalDocumentCreateResult SuccessfulPosResult() =>
        new(
            PosServerFiscalDocumentOutcome.Accepted, true, 202, "accepted", "created", DocumentId,
            FiscalIssuanceResultClassification.NewlyCreated,
            FiscalIssuanceEvidenceStatus.FiscalDocumentNumberAssigned,
            FiscalNumberAssignmentState.Assigned, Guid.NewGuid(),
            Options().Endpoints.Single().FiscalDocumentStatusCodeId, Guid.NewGuid(), 5, "SI-000005", "SI", "SI-", null,
            DateTimeOffset.UtcNow, "pos-server", null);

    private static PosServerFiscalDocumentCreateResult FailedReportingPeriodResult() =>
        new(
            PosServerFiscalDocumentOutcome.FailedConfiguration, false, 409,
            "fiscal_reporting_period_unavailable", "not ready", null, null, null,
            FiscalNumberAssignmentState.NotAssigned, null, null, null, null, null, null, null, null, null, null,
            FiscalIssuanceErrorPosture.RetryAfterConfigurationCorrection);

    private static PosServerFiscalDocumentCreateResult FailedPosResult(
        PosServerFiscalDocumentOutcome outcome,
        string code) =>
        new(
            outcome, false, 503, code, "retry failed", null, null, null,
            FiscalNumberAssignmentState.NotAssigned, null, null, null, null, null, null, null, null, null, null,
            FiscalIssuanceErrorPosture.RetryAfterServiceRecovery);

    private static PosServerFiscalDocumentCreateRequest MappedRequest() =>
        new PosServerFiscalDocumentRequestMapper().Map(new CentralPmsFiscalDocumentMappingContext(
            PosId, PosRef, Options().Endpoints.Single().FiscalDocumentTypeCodeId, "sales_invoice",
            Options().Endpoints.Single().FiscalDocumentStatusCodeId, DateOnly.FromDateTime(DateTime.UtcNow),
            SessionId.ToString("D"), AttemptId.ToString("D"), ConfirmationId.ToString("D"),
            new CentralPmsPayableBasisContext(TariffId.ToString("D"), UpstreamReference(), "PHP", AmountMinorUnits, [], new Dictionary<string, string>()),
            [new CentralPmsFiscalDocumentLineContext(1, Options().Endpoints.Single().FiscalLineTypeCodeId, "Parking", 1, AmountMinorUnits, AmountMinorUnits, 0, 0, AmountMinorUnits, "PHP", null, TariffId.ToString("D"), new Dictionary<string, string>())],
            [new CentralPmsFiscalTenderContext(Options().Endpoints.Single().FiscalTenderTypeCodeId, AmountMinorUnits, "PHP", AttemptId.ToString("D"), ConfirmationId.ToString("D"), UpstreamReference(), "CASH", new Dictionary<string, string>())],
            [], [],
            [new CentralPmsFiscalTotalContext(Options().Endpoints.Single().FiscalTotalTypeCodeId, AmountMinorUnits, "PHP", new Dictionary<string, string>())],
            new Dictionary<string, string>(), UpstreamReference(), null,
            AppliedStatutoryFiscalFacts: null,
            SiteId: SiteId,
            ChannelTerminalId: AptChannelTerminalId,
            TerminalIdentifier: AptTerminalIdentifier));

    private static FiscalSemanticRequestHashResult HashResult(string hash = SemanticHash) =>
        new(
            FiscalSemanticRequestHashSourceStatus.Available,
            hash,
            FiscalSemanticRequestHashCalculator.CurrentHashAlgorithm,
            FiscalSemanticRequestHashCalculator.CurrentHashSourceVersion,
            12,
            "semantic_request_hash_source_available",
            null);

    private static FiscalIssuancePosServerIntegrationOptions Options()
    {
        var values = Enumerable.Range(20, 8)
            .Select(value => Guid.Parse($"31000000-0000-4000-8000-{value:D12}"))
            .ToArray();
        return new FiscalIssuancePosServerIntegrationOptions
        {
            EnablePosServerFiscalIssuanceLiveCall = true,
            EnableLiveFiscalIssuanceFromPaymentFlow = true,
            RuntimeEnvironment = "Test",
            Endpoints =
            [
                new SitePosServerEndpointOptions
                {
                    SiteId = SiteId,
                    SitePosServerId = PosId,
                    SitePosServerRef = PosRef,
                    BaseUrl = "http://pos-server.test/",
                    ApiKeyFile = "test-pos-key",
                    Environment = "Test",
                    Enabled = true,
                    WebPayTerminalIdentifier = WebPayTerminalIdentifier,
                    ChannelTerminals =
                    [
                        new ChannelTerminalIdentityOptions
                        {
                            ChannelTerminalId = WebPayChannelTerminalId,
                            TerminalIdentifier = WebPayTerminalIdentifier
                        },
                        new ChannelTerminalIdentityOptions
                        {
                            ChannelTerminalId = AptChannelTerminalId,
                            TerminalIdentifier = AptTerminalIdentifier
                        }
                    ],
                    FiscalDocumentTypeCodeId = values[0],
                    FiscalDocumentStatusCodeId = values[1],
                    FiscalLineTypeCodeId = values[2],
                    FiscalTenderTypeCodeId = values[3],
                    FiscalTenderTypeCodeIds = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["cash"] = values[3]
                    },
                    FiscalTaxTypeCodeId = values[4],
                    FiscalTaxClassificationCodeId = values[5],
                    FiscalDiscountPrivilegeTypeCodeId = values[6],
                    FiscalTotalTypeCodeId = values[7]
                }
            ]
        };
    }

    private static FiscalExceptionControlledRetryExecutionAttemptRecord AuditRecord(
        FiscalExceptionControlledRetryExecutionAttemptWrite value) =>
        new(
            Guid.NewGuid(), value.FiscalIssuanceReferenceId, value.RetryCommandPreparationAttemptId,
            value.RetrySchedulePreparationAttemptId, value.ReadbackClassificationBasis,
            value.SemanticRequestHashValue, value.SemanticRequestHashAlgorithm,
            value.SemanticRequestHashSourceVersion, value.UpstreamFinalityReference,
            value.ExecutionStatus, value.BlockReasonCode, value.PosServerOutcome,
            value.PosServerResultClassification, value.PosServerFiscalDocumentId,
            value.FiscalDocumentNumber, value.FiscalIdentityId, value.FiscalSequencePolicyId,
            value.FiscalSequenceValue, value.FiscalSeries, value.FiscalNumberPrefixText,
            value.FiscalNumberSuffixText, value.FiscalNumberAssignedAt, value.FiscalNumberAssignedByRef,
            value.AttemptedAt, value.CompletedAt, value.ServiceIdentityId, value.CorrelationId,
            value.SafeSummary, DateTimeOffset.UtcNow);

    private static string UpstreamReference() =>
        $"terminal-cash-payment-confirmation:{ConfirmationId:D}:sales_invoice";

    private sealed record Fixture(
        TerminalCashFiscalIssuanceService Service,
        IFiscalIssuancePosServerLiveIntegrationService PosIntegration,
        IFiscalExceptionControlledRetryExecutionAuditRepository AuditRepository,
        IIssueExitAuthorizationUseCase ExitAuthorization,
        IFiscalSemanticRequestHashCalculator HashCalculator,
        IVendorPaymentAcknowledgmentWorkflow VendorAcknowledgment,
        ITerminalCashPaymentService TerminalPayments,
        IPosServerFiscalDocumentClient PosClient);

    private sealed class NoopLease : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
