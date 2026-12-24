using ExitPass.CentralPms.Application.FiscalIssuance;
using ExitPass.CentralPms.Application.Payments;
using ExitPass.CentralPms.Application.StatutoryDiscounts;
using ExitPass.CentralPms.Domain.FiscalIssuance;
using NSubstitute;
using Xunit;

namespace ExitPass.CentralPms.UnitTests.Application;

public sealed class ZeroPayableStatutoryFiscalIssuanceServiceTests
{
    private const string SeniorPolicyCode = "PH_PARANAQUE_SENIOR_FREE_PARKING";
    private const string PwdPolicyCode = "PH_PARANAQUE_PWD_FREE_PARKING";
    private static readonly Guid SessionId = Guid.Parse("a1000000-0000-4000-8000-000000000001");
    private static readonly Guid DecisionId = Guid.Parse("a1000000-0000-4000-8000-000000000002");
    private static readonly Guid ApplicationId = Guid.Parse("a1000000-0000-4000-8000-000000000003");
    private static readonly Guid ValidationId = Guid.Parse("a1000000-0000-4000-8000-000000000004");
    private static readonly Guid PolicyId = Guid.Parse("a1000000-0000-4000-8000-000000000005");
    private static readonly Guid OriginalTariffId = Guid.Parse("a1000000-0000-4000-8000-000000000006");
    private static readonly Guid AppliedTariffId = Guid.Parse("a1000000-0000-4000-8000-000000000007");
    private static readonly Guid SiteId = Guid.Parse("a1000000-0000-4000-8000-000000000008");
    private static readonly Guid SiteGroupId = Guid.Parse("a1000000-0000-4000-8000-000000000009");
    private static readonly Guid SitePosServerId = Guid.Parse("a1000000-0000-4000-8000-00000000000a");
    private static readonly Guid WebPayChannelTerminalId = Guid.Parse("a1000000-0000-4000-8000-000000000020");
    private static readonly Guid AptChannelTerminalId = Guid.Parse("a1000000-0000-4000-8000-000000000021");
    private static readonly Guid FiscalReferenceId = Guid.Parse("a1000000-0000-4000-8000-00000000000b");
    private static readonly Guid CentralPmsServiceIdentityId = Guid.Parse("8063c159-dae6-57af-9f1f-e0a07d519fb2");
    private static readonly DateTimeOffset AppliedAt = DateTimeOffset.Parse("2026-09-09T08:00:00Z");

    [Fact]
    public async Task IssueOrReadAsync_MapsCanonicalNonPaymentFiscalFacts()
    {
        var references = Substitute.For<IFiscalIssuanceReferenceRepository>();
        var orchestration = Substitute.For<IFiscalIssuanceOrchestrationService>();
        var posServer = Substitute.For<IFiscalIssuancePosServerLiveIntegrationService>();
        PrepareFiscalIssuanceCommand? prepared = null;
        CentralPmsFiscalDocumentMappingContext? mapped = null;
        PosServerCreateResultRecordingContext? recording = null;
        references.FindByStatutoryApplicationCommandIdAsync(ApplicationId, Arg.Any<CancellationToken>())
            .Returns((FiscalIssuanceReferenceRecord?)null);
        orchestration.PreparePendingAsync(
                Arg.Do<PrepareFiscalIssuanceCommand>(value => prepared = value),
                Arg.Any<CancellationToken>())
            .Returns(Reference(FiscalIssuanceIntegrationState.PendingFiscalIssuance));
        posServer.TryIssueFiscalDocumentViaPosServerAsync(
                FiscalReferenceId,
                Arg.Do<CentralPmsFiscalDocumentMappingContext>(value => mapped = value),
                Arg.Do<PosServerCreateResultRecordingContext>(value => recording = value),
                Arg.Any<CancellationToken>())
            .Returns(FiscalIssuancePosServerLiveIntegrationResult.ConfigurationInvalid(["test_stop_after_mapping"]));
        var sut = CreateService(references, orchestration, posServer);

        var result = await sut.IssueOrReadAsync(Command(), CancellationToken.None);

        Assert.NotNull(prepared);
        Assert.Null(prepared.PaymentAttemptId);
        Assert.Null(prepared.PaymentConfirmationId);
        Assert.Equal(CentralPmsServiceIdentityId, prepared.ServiceIdentityId);
        Assert.NotNull(recording);
        Assert.Equal(CentralPmsServiceIdentityId, recording.ServiceIdentityId);
        Assert.Equal(FiscalCompletionBasisCodes.ZeroPayableStatutoryFinality, prepared.CompletionBasis);
        Assert.Equal(ApplicationId, prepared.CompletionAuthorityReferenceId);
        Assert.Equal(ApplicationId, prepared.StatutoryDiscountPayableBasisApplicationCommandId);
        Assert.NotNull(mapped);
        Assert.Equal(FiscalCompletionBasisCodes.ZeroPayableStatutoryFinality, mapped.CompletionBasis);
        Assert.Equal(ApplicationId.ToString("D"), mapped.CompletionAuthorityRef);
        Assert.Null(mapped.CentralPmsPaymentAttemptRef);
        Assert.Null(mapped.CentralPmsPaymentConfirmationRef);
        Assert.Null(mapped.PaymentFinalityRef);
        Assert.Empty(mapped.Tenders);
        Assert.Equal(0, mapped.PayableBasis.PayableAmountMinorUnits);
        var line = Assert.Single(mapped.DocumentLines);
        Assert.Equal(2679, line.UnitAmountMinorUnits);
        Assert.Equal(2679, line.GrossAmountMinorUnits);
        Assert.Equal(2679, line.DiscountAmountMinorUnits);
        Assert.Equal(0, line.TaxAmountMinorUnits);
        Assert.Equal(0, line.NetAmountMinorUnits);
        var tax = Assert.Single(mapped.TaxDetails);
        Assert.Equal(0, tax.TaxableAmountMinorUnits);
        Assert.Equal(0, tax.TaxAmountMinorUnits);
        Assert.Equal("VAT_INCLUSIVE_NO_EXEMPTION", tax.TaxContext["basis"]);
        var privilege = Assert.Single(mapped.DiscountPrivilegeDetails);
        Assert.Equal(2679, privilege.DiscountAmountMinorUnits);
        Assert.Equal(0, privilege.VatPrivilegeAmountMinorUnits);
        Assert.Equal(0, mapped.AppliedStatutoryFiscalFacts!.VatAmountMinorUnits);
        Assert.Equal("VAT_INCLUSIVE_NO_EXEMPTION", mapped.AppliedStatutoryFiscalFacts.VatTreatment);
        Assert.Equal(2679, mapped.AppliedStatutoryFiscalFacts.NonPercentageBenefitAmountMinorUnits);
        Assert.Equal(PolicyId, mapped.AppliedStatutoryFiscalFacts.PolicyReference.AppliedPolicyReferenceId);
        Assert.Equal(PolicyId, mapped.AppliedStatutoryFiscalFacts.PolicyReference.PolicyVersionId);
        Assert.Equal(SeniorPolicyCode, mapped.AppliedStatutoryFiscalFacts.PolicyReference.PolicyCode);
        Assert.Null(mapped.AppliedStatutoryFiscalFacts.PolicyReference.OrdinanceReference);
        Assert.Equal(0, Assert.Single(mapped.Totals).AmountMinorUnits);
        Assert.NotNull(mapped.InvoiceCustomerInformation);
        Assert.Equal("Juan Dela Cruz", mapped.InvoiceCustomerInformation.CustomerName);
        Assert.Equal("100 Sample Street", mapped.InvoiceCustomerInformation.Address);
        Assert.Equal("123-456-789", mapped.InvoiceCustomerInformation.Tin);
        Assert.Equal("Sample Trading", mapped.InvoiceCustomerInformation.BusinessStyle);
        Assert.Equal("12345678", mapped.InvoiceCustomerInformation.StatutoryIdNumber);
        Assert.Equal("ZERO-TICKET-001", mapped.ReferenceContext["ticket_number"]);
        Assert.Equal("ZERO 1001", mapped.ReferenceContext["plate_number"]);
        Assert.Equal("PITX Level 3", mapped.ReferenceContext["branch_site"]);
        Assert.Equal("00:37:00", mapped.ReferenceContext["parking_duration"]);
        Assert.Equal("System", mapped.ReferenceContext["cashier_display_name"]);
        Assert.Equal(WebPayChannelTerminalId, mapped.ChannelTerminalId);
        Assert.Equal("PITX-L3-WEBPAY-01", mapped.TerminalIdentifier);
        Assert.False(result.FiscalPrerequisiteSatisfied);
    }

    [Theory]
    [InlineData("SENIOR_CITIZEN", "SENIOR_CITIZEN_ID", "000-000-000-000")]
    [InlineData("PWD", "PWD_ID", null)]
    public async Task IssueOrReadAsync_MapsFinalizedBeneficiaryIdentity(
        string entitlementType,
        string statutoryIdType,
        string? beneficiaryTin)
    {
        var beneficiaryName = new string(
            'A',
            StatutoryBeneficiaryIdentityNormalizer.BeneficiaryFullNameMaximumLength);
        var references = Substitute.For<IFiscalIssuanceReferenceRepository>();
        var orchestration = Substitute.For<IFiscalIssuanceOrchestrationService>();
        var posServer = Substitute.For<IFiscalIssuancePosServerLiveIntegrationService>();
        var beneficiaryIdentities = Substitute.For<IStatutoryBeneficiaryIdentityRepository>();
        CentralPmsFiscalDocumentMappingContext? mapped = null;
        PrepareFiscalIssuanceCommand? prepared = null;
        references.FindByStatutoryApplicationCommandIdAsync(ApplicationId, Arg.Any<CancellationToken>())
            .Returns((FiscalIssuanceReferenceRecord?)null);
        beneficiaryIdentities.GetAsync(DecisionId, Arg.Any<CancellationToken>())
            .Returns(Identity(entitlementType, statutoryIdType, beneficiaryTin, beneficiaryName));
        orchestration.PreparePendingAsync(
                Arg.Do<PrepareFiscalIssuanceCommand>(value => prepared = value),
                Arg.Any<CancellationToken>())
            .Returns(Reference(FiscalIssuanceIntegrationState.PendingFiscalIssuance));
        posServer.TryIssueFiscalDocumentViaPosServerAsync(
                FiscalReferenceId,
                Arg.Do<CentralPmsFiscalDocumentMappingContext>(value => mapped = value),
                Arg.Any<PosServerCreateResultRecordingContext>(),
                Arg.Any<CancellationToken>())
            .Returns(FiscalIssuancePosServerLiveIntegrationResult.ConfigurationInvalid(["test_stop_after_mapping"]));
        var command = Command() with
        {
            Finality = Finality() with
            {
                EntitlementType = entitlementType,
                PolicyCode = entitlementType == "PWD" ? PwdPolicyCode : SeniorPolicyCode,
                OrdinanceReference = entitlementType == "PWD" ? "City Ordinance No. 48" : null
            }
        };

        await CreateService(references, orchestration, posServer, beneficiaryIdentities)
            .IssueOrReadAsync(command, CancellationToken.None);

        var beneficiary = Assert.IsType<CentralPmsStatutoryBeneficiaryIdentityContext>(
            mapped?.AppliedStatutoryFiscalFacts?.BeneficiaryIdentity);
        Assert.Equal(beneficiaryName, beneficiary.BeneficiaryFullName);
        Assert.Equal(statutoryIdType, beneficiary.StatutoryIdType);
        Assert.Equal("TEST-0001", beneficiary.StatutoryIdNumber);
        Assert.Equal(beneficiaryTin, beneficiary.BeneficiaryTin);
        var policy = Assert.IsType<CentralPmsAppliedStatutoryPolicyReferenceContext>(
            mapped?.AppliedStatutoryFiscalFacts?.PolicyReference);
        Assert.Equal(PolicyId, policy.PolicyVersionId);
        Assert.Equal(entitlementType == "PWD" ? PwdPolicyCode : SeniorPolicyCode, policy.PolicyCode);
        Assert.Equal(entitlementType == "PWD" ? "City Ordinance No. 48" : null, policy.OrdinanceReference);
        Assert.Equal(beneficiaryName, prepared?.DefaultInvoiceCustomerName);
        Assert.Equal("Juan Dela Cruz", mapped?.InvoiceCustomerInformation?.CustomerName);
    }

    [Fact]
    public async Task IssueOrReadAsync_MissingFrozenPolicyCode_FailsBeforeFiscalPreparation()
    {
        var references = Substitute.For<IFiscalIssuanceReferenceRepository>();
        var orchestration = Substitute.For<IFiscalIssuanceOrchestrationService>();
        var posServer = Substitute.For<IFiscalIssuancePosServerLiveIntegrationService>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateService(references, orchestration, posServer).IssueOrReadAsync(
                Command() with { Finality = Finality() with { PolicyCode = " " } },
                CancellationToken.None));

        Assert.Equal("ZERO_PAYABLE_STATUTORY_FISCAL_CONTEXT_INVALID", error.Message);
        await orchestration.DidNotReceiveWithAnyArgs().PreparePendingAsync(default!, default);
        await posServer.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(
            default,
            default!,
            default!,
            default);
    }

    [Fact]
    public async Task IssueOrReadAsync_MissingBeneficiaryIdentity_PreservesZeroPayableFiscalIssuance()
    {
        var references = Substitute.For<IFiscalIssuanceReferenceRepository>();
        var orchestration = Substitute.For<IFiscalIssuanceOrchestrationService>();
        var posServer = Substitute.For<IFiscalIssuancePosServerLiveIntegrationService>();
        var beneficiaryIdentities = Substitute.For<IStatutoryBeneficiaryIdentityRepository>();
        CentralPmsFiscalDocumentMappingContext? mapped = null;
        references.FindByStatutoryApplicationCommandIdAsync(ApplicationId, Arg.Any<CancellationToken>())
            .Returns((FiscalIssuanceReferenceRecord?)null);
        beneficiaryIdentities.GetAsync(DecisionId, Arg.Any<CancellationToken>())
            .Returns((StatutoryBeneficiaryIdentityRecord?)null);
        orchestration.PreparePendingAsync(Arg.Any<PrepareFiscalIssuanceCommand>(), Arg.Any<CancellationToken>())
            .Returns(Reference(FiscalIssuanceIntegrationState.PendingFiscalIssuance));
        posServer.TryIssueFiscalDocumentViaPosServerAsync(
                FiscalReferenceId,
                Arg.Do<CentralPmsFiscalDocumentMappingContext>(value => mapped = value),
                Arg.Any<PosServerCreateResultRecordingContext>(),
                Arg.Any<CancellationToken>())
            .Returns(FiscalIssuancePosServerLiveIntegrationResult.ConfigurationInvalid(["test_stop_after_mapping"]));

        await CreateService(references, orchestration, posServer, beneficiaryIdentities)
            .IssueOrReadAsync(Command(), CancellationToken.None);

        Assert.Null(mapped?.AppliedStatutoryFiscalFacts?.BeneficiaryIdentity);
        await orchestration.Received(1).PreparePendingAsync(
            Arg.Any<PrepareFiscalIssuanceCommand>(),
            Arg.Any<CancellationToken>());
        await posServer.Received(1).TryIssueFiscalDocumentViaPosServerAsync(
            FiscalReferenceId,
            Arg.Any<CentralPmsFiscalDocumentMappingContext>(),
            Arg.Any<PosServerCreateResultRecordingContext>(),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("UNFINALIZED")]
    [InlineData("WRONG_DECISION")]
    [InlineData("WRONG_SITE")]
    [InlineData("WRONG_ENTITLEMENT")]
    public async Task IssueOrReadAsync_InvalidBeneficiaryIdentity_FailsBeforeFiscalPreparation(
        string mismatch)
    {
        var references = Substitute.For<IFiscalIssuanceReferenceRepository>();
        var orchestration = Substitute.For<IFiscalIssuanceOrchestrationService>();
        var posServer = Substitute.For<IFiscalIssuancePosServerLiveIntegrationService>();
        var beneficiaryIdentities = Substitute.For<IStatutoryBeneficiaryIdentityRepository>();
        references.FindByStatutoryApplicationCommandIdAsync(ApplicationId, Arg.Any<CancellationToken>())
            .Returns((FiscalIssuanceReferenceRecord?)null);
        var identity = Identity("SENIOR_CITIZEN", "SENIOR_CITIZEN_ID", null) with
            {
                IsFinal = mismatch != "UNFINALIZED",
                StatutoryDiscountDecisionCommandId = mismatch == "WRONG_DECISION" ? Guid.NewGuid() : DecisionId,
                SiteId = mismatch == "WRONG_SITE" ? Guid.NewGuid() : SiteId,
                EntitlementType = mismatch == "WRONG_ENTITLEMENT" ? "PWD" : "SENIOR_CITIZEN"
            };
        beneficiaryIdentities.GetAsync(DecisionId, Arg.Any<CancellationToken>())
            .Returns(identity);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateService(references, orchestration, posServer, beneficiaryIdentities)
                .IssueOrReadAsync(Command(), CancellationToken.None));

        Assert.Equal(StatutoryBeneficiaryIdentityNormalizer.IdentityRequiredClassification, error.Message);
        Assert.DoesNotContain("Synthetic Beneficiary", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("TEST-0001", error.ToString(), StringComparison.Ordinal);
        await orchestration.DidNotReceiveWithAnyArgs().PreparePendingAsync(default!, default);
        await posServer.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(
            default,
            default!,
            default!,
            default);
    }

    [Fact]
    public async Task IssueOrReadAsync_WhenFiscalDocumentAlreadyRecorded_DoesNotReloadIdentityOrReissue()
    {
        var references = Substitute.For<IFiscalIssuanceReferenceRepository>();
        var orchestration = Substitute.For<IFiscalIssuanceOrchestrationService>();
        var posServer = Substitute.For<IFiscalIssuancePosServerLiveIntegrationService>();
        var beneficiaryIdentities = Substitute.For<IStatutoryBeneficiaryIdentityRepository>();
        references.FindByStatutoryApplicationCommandIdAsync(ApplicationId, Arg.Any<CancellationToken>())
            .Returns(Reference(FiscalIssuanceIntegrationState.FiscalIssuanceRecorded, completed: true));

        var result = await CreateService(references, orchestration, posServer, beneficiaryIdentities)
            .IssueOrReadAsync(Command(), CancellationToken.None);

        Assert.True(result.FiscalPrerequisiteSatisfied);
        Assert.Equal("SI-00000007", result.FiscalDocumentNumber);
        await beneficiaryIdentities.DidNotReceiveWithAnyArgs().GetAsync(default, default);
        await orchestration.DidNotReceiveWithAnyArgs().PreparePendingAsync(default!, default);
        await posServer.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(
            default,
            default!,
            default!,
            default);
    }

    [Fact]
    public async Task IssueOrReadAsync_CapturedEmptyCustomerInformation_PreservesStatutoryIdWithoutPaymentArtifacts()
    {
        var references = Substitute.For<IFiscalIssuanceReferenceRepository>();
        var orchestration = Substitute.For<IFiscalIssuanceOrchestrationService>();
        var posServer = Substitute.For<IFiscalIssuancePosServerLiveIntegrationService>();
        CentralPmsFiscalDocumentMappingContext? mapped = null;
        PrepareFiscalIssuanceCommand? prepared = null;
        references.FindByStatutoryApplicationCommandIdAsync(ApplicationId, Arg.Any<CancellationToken>())
            .Returns((FiscalIssuanceReferenceRecord?)null);
        orchestration.PreparePendingAsync(
                Arg.Do<PrepareFiscalIssuanceCommand>(value => prepared = value),
                Arg.Any<CancellationToken>())
            .Returns(Reference(FiscalIssuanceIntegrationState.PendingFiscalIssuance) with
            {
                InvoiceCustomerInformationSnapshot = new FiscalInvoiceCustomerInformationSnapshot(
                    null, null, null, null, null, AppliedAt)
            });
        posServer.TryIssueFiscalDocumentViaPosServerAsync(
                FiscalReferenceId,
                Arg.Do<CentralPmsFiscalDocumentMappingContext>(value => mapped = value),
                Arg.Any<PosServerCreateResultRecordingContext>(),
                Arg.Any<CancellationToken>())
            .Returns(FiscalIssuancePosServerLiveIntegrationResult.ConfigurationInvalid(["test_stop_after_mapping"]));

        await CreateService(references, orchestration, posServer)
            .IssueOrReadAsync(Command(), CancellationToken.None);

        Assert.NotNull(prepared);
        Assert.Null(prepared.PaymentAttemptId);
        Assert.Null(prepared.PaymentConfirmationId);
        Assert.NotNull(mapped?.InvoiceCustomerInformation);
        Assert.Null(mapped.InvoiceCustomerInformation.CustomerName);
        Assert.Null(mapped.InvoiceCustomerInformation.Address);
        Assert.Null(mapped.InvoiceCustomerInformation.Tin);
        Assert.Null(mapped.InvoiceCustomerInformation.BusinessStyle);
        Assert.Equal("12345678", mapped.InvoiceCustomerInformation.StatutoryIdNumber);
    }

    [Theory]
    [InlineData(StatutoryDiscountSourceChannels.OperatorConsole)]
    [InlineData(StatutoryDiscountSourceChannels.WebPay)]
    public async Task IssueOrReadAsync_AptZeroPayableUsesCompletionCashierRegardlessOfRequestOrigin(
        string requestSourceChannel)
    {
        var references = Substitute.For<IFiscalIssuanceReferenceRepository>();
        var orchestration = Substitute.For<IFiscalIssuanceOrchestrationService>();
        var posServer = Substitute.For<IFiscalIssuancePosServerLiveIntegrationService>();
        CentralPmsFiscalDocumentMappingContext? mapped = null;
        references.FindByStatutoryApplicationCommandIdAsync(ApplicationId, Arg.Any<CancellationToken>())
            .Returns((FiscalIssuanceReferenceRecord?)null);
        orchestration.PreparePendingAsync(
                Arg.Any<PrepareFiscalIssuanceCommand>(),
                Arg.Any<CancellationToken>())
            .Returns(Reference(FiscalIssuanceIntegrationState.PendingFiscalIssuance));
        posServer.TryIssueFiscalDocumentViaPosServerAsync(
                FiscalReferenceId,
                Arg.Do<CentralPmsFiscalDocumentMappingContext>(value => mapped = value),
                Arg.Any<PosServerCreateResultRecordingContext>(),
                Arg.Any<CancellationToken>())
            .Returns(FiscalIssuancePosServerLiveIntegrationResult.ConfigurationInvalid(["test_stop_after_mapping"]));
        var cashierId = Guid.NewGuid();
        var aptFinality = Finality() with
        {
            SourceChannel = requestSourceChannel
        };

        await CreateService(references, orchestration, posServer)
            .IssueOrReadAsync(Command() with
            {
                Finality = aptFinality,
                Cashier = ZeroPayableFiscalCashierAttribution.Apt(
                    cashierId,
                    "Mara Del Carmen",
                    "apt-pitx-level-3-01")
            }, CancellationToken.None);

        Assert.NotNull(mapped);
        Assert.Equal("ASSISTED_PAYMENT_TERMINAL", mapped.ReferenceContext["completion_channel"]);
        Assert.Equal(requestSourceChannel, mapped.ReferenceContext["request_origin"]);
        Assert.Equal(
            StatutoryDiscountSourceChannels.AssistedPaymentTerminal,
            mapped.AppliedStatutoryFiscalFacts!.SourcePaymentChannel);
        Assert.Equal(cashierId.ToString("D"), mapped.ReferenceContext["cashier_user_id"]);
        Assert.Equal("Mara Del Carmen", mapped.ReferenceContext["cashier_display_name"]);
        Assert.Equal(AptChannelTerminalId, mapped.ChannelTerminalId);
        Assert.Equal("apt-pitx-level-3-01", mapped.TerminalIdentifier);
        Assert.DoesNotContain(mapped.ReferenceContext.Keys, key => key.Contains("reviewer", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task IssueOrReadAsync_WebPayZeroPayableUsesSystem()
    {
        var references = Substitute.For<IFiscalIssuanceReferenceRepository>();
        var orchestration = Substitute.For<IFiscalIssuanceOrchestrationService>();
        var posServer = Substitute.For<IFiscalIssuancePosServerLiveIntegrationService>();
        CentralPmsFiscalDocumentMappingContext? mapped = null;
        references.FindByStatutoryApplicationCommandIdAsync(ApplicationId, Arg.Any<CancellationToken>())
            .Returns((FiscalIssuanceReferenceRecord?)null);
        orchestration.PreparePendingAsync(
                Arg.Any<PrepareFiscalIssuanceCommand>(),
                Arg.Any<CancellationToken>())
            .Returns(Reference(FiscalIssuanceIntegrationState.PendingFiscalIssuance));
        posServer.TryIssueFiscalDocumentViaPosServerAsync(
                FiscalReferenceId,
                Arg.Do<CentralPmsFiscalDocumentMappingContext>(value => mapped = value),
                Arg.Any<PosServerCreateResultRecordingContext>(),
                Arg.Any<CancellationToken>())
            .Returns(FiscalIssuancePosServerLiveIntegrationResult.ConfigurationInvalid(["test_stop_after_mapping"]));
        await CreateService(references, orchestration, posServer)
            .IssueOrReadAsync(Command(), CancellationToken.None);

        Assert.NotNull(mapped);
        Assert.Equal("WEBPAY", mapped.ReferenceContext["completion_channel"]);
        Assert.Equal(StatutoryDiscountSourceChannels.WebPay, mapped.ReferenceContext["request_origin"]);
        Assert.Equal(
            StatutoryDiscountSourceChannels.WebPay,
            mapped.AppliedStatutoryFiscalFacts!.SourcePaymentChannel);
        Assert.False(mapped.ReferenceContext.ContainsKey("cashier_user_id"));
        Assert.Equal("System", mapped.ReferenceContext["cashier_display_name"]);
        Assert.Equal(WebPayChannelTerminalId, mapped.ChannelTerminalId);
        Assert.Equal("PITX-L3-WEBPAY-01", mapped.TerminalIdentifier);
        Assert.DoesNotContain(mapped.ReferenceContext.Keys, key => key.Contains("reviewer", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task IssueOrReadAsync_AptZeroPayableWithoutCompletionCashierFailsBeforePersistence()
    {
        var references = Substitute.For<IFiscalIssuanceReferenceRepository>();
        var orchestration = Substitute.For<IFiscalIssuanceOrchestrationService>();
        var posServer = Substitute.For<IFiscalIssuancePosServerLiveIntegrationService>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateService(references, orchestration, posServer)
                .IssueOrReadAsync(Command() with { Cashier = null }, CancellationToken.None));

        Assert.Equal("ZERO_PAYABLE_STATUTORY_FISCAL_CONTEXT_INVALID", error.Message);
        await orchestration.DidNotReceiveWithAnyArgs().PreparePendingAsync(default!, default);
    }

    [Fact]
    public async Task ReadAsync_WhenFiscalDocumentAndEjAreRecorded_ReturnsSatisfiedWithoutNewIssuance()
    {
        var references = Substitute.For<IFiscalIssuanceReferenceRepository>();
        var orchestration = Substitute.For<IFiscalIssuanceOrchestrationService>();
        var posServer = Substitute.For<IFiscalIssuancePosServerLiveIntegrationService>();
        references.FindByStatutoryApplicationCommandIdAsync(ApplicationId, Arg.Any<CancellationToken>())
            .Returns(Reference(FiscalIssuanceIntegrationState.FiscalIssuanceRecorded, completed: true));
        var sut = CreateService(references, orchestration, posServer);

        var result = await sut.ReadAsync(ApplicationId, CancellationToken.None);

        Assert.NotNull(result);
        Assert.True(result.FiscalPrerequisiteSatisfied);
        Assert.Equal("EJ:a1000000-0000-4000-8000-00000000000c", result.ElectronicJournalEventReference);
        Assert.Equal(FiscalCompletionBasisCodes.ZeroPayableStatutoryFinality, result.CompletionBasis);
        await posServer.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task IssueOrReadAsync_LegacyReferenceWithoutPersistedCustomerSnapshot_FailsBeforePosContact()
    {
        var references = Substitute.For<IFiscalIssuanceReferenceRepository>();
        var orchestration = Substitute.For<IFiscalIssuanceOrchestrationService>();
        var posServer = Substitute.For<IFiscalIssuancePosServerLiveIntegrationService>();
        references.FindByStatutoryApplicationCommandIdAsync(ApplicationId, Arg.Any<CancellationToken>())
            .Returns(Reference(FiscalIssuanceIntegrationState.PendingFiscalIssuance) with
            {
                InvoiceCustomerInformationSnapshot = null
            });
        var sut = CreateService(references, orchestration, posServer);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.IssueOrReadAsync(Command(), CancellationToken.None));

        Assert.Equal("FISCAL_INVOICE_CUSTOMER_INFORMATION_SNAPSHOT_REQUIRED", error.Message);
        await posServer.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(
            default,
            default!,
            default!,
            default);
    }

    [Fact]
    public async Task IssueOrReadAsync_WhenExistingAncestryConflicts_FailsClosed()
    {
        var references = Substitute.For<IFiscalIssuanceReferenceRepository>();
        var orchestration = Substitute.For<IFiscalIssuanceOrchestrationService>();
        var posServer = Substitute.For<IFiscalIssuancePosServerLiveIntegrationService>();
        references.FindByStatutoryApplicationCommandIdAsync(ApplicationId, Arg.Any<CancellationToken>())
            .Returns(Reference(FiscalIssuanceIntegrationState.PendingFiscalIssuance) with
            {
                StatutoryDiscountValidationId = Guid.NewGuid()
            });
        var sut = CreateService(references, orchestration, posServer);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.IssueOrReadAsync(Command(), CancellationToken.None));

        Assert.Equal("ZERO_PAYABLE_STATUTORY_FISCAL_REFERENCE_CONFLICT", error.Message);
        await posServer.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task IssueOrReadAsync_WhenCanonicalAmountsDoNotReconcile_FailsBeforePersistence()
    {
        var references = Substitute.For<IFiscalIssuanceReferenceRepository>();
        var orchestration = Substitute.For<IFiscalIssuanceOrchestrationService>();
        var posServer = Substitute.For<IFiscalIssuancePosServerLiveIntegrationService>();
        var sut = CreateService(references, orchestration, posServer);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.IssueOrReadAsync(Command() with { VatExclusiveBasisAmountMinorUnits = 2678 }, CancellationToken.None));

        Assert.Equal("ZERO_PAYABLE_STATUTORY_FISCAL_CONTEXT_INVALID", error.Message);
        await orchestration.DidNotReceiveWithAnyArgs().PreparePendingAsync(default!, default);
        await posServer.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(default, default!, default!, default);
    }

    private static ZeroPayableStatutoryFiscalIssuanceService CreateService(
        IFiscalIssuanceReferenceRepository references,
        IFiscalIssuanceOrchestrationService orchestration,
        IFiscalIssuancePosServerLiveIntegrationService posServer,
        IStatutoryBeneficiaryIdentityRepository? beneficiaryIdentities = null)
    {
        if (beneficiaryIdentities is null)
        {
            beneficiaryIdentities = Substitute.For<IStatutoryBeneficiaryIdentityRepository>();
            beneficiaryIdentities.GetAsync(DecisionId, Arg.Any<CancellationToken>())
                .Returns(Identity("SENIOR_CITIZEN", "SENIOR_CITIZEN_ID", "000-000-000-000"));
        }

        return new(
            references,
            orchestration,
            posServer,
            beneficiaryIdentities,
            Options(),
            CentralPmsServiceIdentityId);
    }

    private static StatutoryBeneficiaryIdentityRecord Identity(
        string entitlementType,
        string statutoryIdType,
        string? beneficiaryTin,
        string beneficiaryFullName = "Synthetic Beneficiary")
    {
        var actorId = Guid.Parse("a1000000-0000-4000-8000-000000000022");
        return new(
            DecisionId,
            SiteId,
            entitlementType,
            beneficiaryFullName,
            statutoryIdType,
            "TEST-0001",
            beneficiaryTin,
            actorId,
            StatutoryBeneficiaryIdentityCaptureChannels.OperatorConsole,
            AppliedAt.AddMinutes(-2),
            actorId,
            StatutoryBeneficiaryIdentityCaptureChannels.OperatorConsole,
            AppliedAt.AddMinutes(-1),
            actorId,
            AppliedAt,
            "APPROVE",
            Guid.Parse("a1000000-0000-4000-8000-000000000023"),
            true);
    }

    private static ZeroPayableStatutoryFiscalIssuanceCommand Command() =>
        new(
            Finality(),
            Authority(),
            Guid.Parse("a1000000-0000-4000-8000-00000000000d"),
            2679,
            "VAT_EXCLUSIVE",
            "LOCAL_ORDINANCE_APPLIED",
            "12345678",
            ZeroPayableFiscalCashierAttribution.WebPay());

    private static StatutoryDiscountZeroPayableFinality Finality() =>
        new(
            SessionId,
            DecisionId,
            ApplicationId,
            ValidationId,
            PolicyId,
            OriginalTariffId,
            AppliedTariffId,
            SiteId,
            SiteGroupId,
            "SENIOR_CITIZEN",
            "FULL_FEE_EXEMPTION",
            3000,
            3000,
            321,
            0,
            "PHP",
            "WEBPAY",
            AppliedAt.AddMinutes(-1),
            AppliedAt,
            Guid.Parse("a1000000-0000-4000-8000-00000000000e"))
        {
            PolicyVersionId = PolicyId,
            PolicyCode = SeniorPolicyCode,
            TicketNumber = "ZERO-TICKET-001",
            PlateNumber = "ZERO 1001",
            SiteName = "PITX Level 3",
            EntryTime = AppliedAt.AddMinutes(-37)
        };

    private static CompletionAuthority Authority() =>
        new(
            SessionId,
            AppliedTariffId,
            SiteId,
            SiteGroupId,
            CompletionBasisCodes.ZeroPayableStatutoryFinality,
            ApplicationId,
            AppliedAt,
            Guid.Parse("a1000000-0000-4000-8000-00000000000e"),
            0,
            "PHP",
            StatutoryDiscountDecisionCommandId: DecisionId,
            StatutoryDiscountPayableBasisApplicationCommandId: ApplicationId,
            StatutoryDiscountValidationId: ValidationId,
            AppliedPolicyReferenceId: PolicyId);

    private static FiscalIssuanceReferenceRecord Reference(
        FiscalIssuanceIntegrationState state,
        bool completed = false) =>
        new(
            FiscalIssuanceReferenceId: FiscalReferenceId,
            PaymentConfirmationId: null,
            PaymentAttemptId: null,
            ParkingSessionId: SessionId,
            TariffSnapshotId: AppliedTariffId,
            SiteId: SiteId,
            SitePosServerId: SitePosServerId,
            SitePosServerRef: "PITX-POS",
            PayableBasisRef: AppliedTariffId.ToString("D"),
            UpstreamFinalityReference: $"ZERO_PAYABLE_STATUTORY_FINALITY:{ApplicationId:D}",
            PosServerFiscalDocumentId: completed ? Guid.Parse("a1000000-0000-4000-8000-00000000000f") : null,
            FiscalIdentityId: completed ? Guid.Parse("a1000000-0000-4000-8000-000000000010") : null,
            FiscalSequencePolicyId: completed ? Guid.Parse("a1000000-0000-4000-8000-000000000011") : null,
            FiscalSequenceValue: completed ? 7 : null,
            FiscalDocumentNumber: completed ? "SI-00000007" : null,
            FiscalSeries: completed ? "SI" : null,
            FiscalNumberPrefixText: completed ? "SI-" : null,
            FiscalNumberSuffixText: null,
            FiscalNumberAssignedAt: completed ? AppliedAt.AddSeconds(1) : null,
            FiscalNumberAssignedByRef: completed ? "pos-server" : null,
            FiscalDocumentStatusCodeId: completed ? Guid.Parse("a1000000-0000-4000-8000-000000000012") : null,
            ResultClassification: completed ? FiscalIssuanceResultClassification.NewlyCreated : null,
            FiscalIssuanceEvidenceStatus: completed ? FiscalIssuanceEvidenceStatus.FiscalDocumentNumberAssigned : null,
            FiscalNumberAssignmentState: completed ? FiscalNumberAssignmentState.Assigned : FiscalNumberAssignmentState.NotAssigned,
            FiscalIssuanceState: state,
            LatestExceptionReason: null,
            LatestErrorCode: null,
            LatestErrorPosture: null,
            CorrelationId: Guid.Parse("a1000000-0000-4000-8000-00000000000e"),
            PosServerResponseTimestamp: completed ? AppliedAt.AddSeconds(1) : null,
            FirstRecordedAt: AppliedAt,
            LastUpdatedAt: AppliedAt,
            RecordedByServiceIdentityId: null,
            FiscalDocumentTypeCodeId: Guid.Parse("a1000000-0000-4000-8000-000000000013"),
            FiscalDocumentTypeCodeKey: "sales_invoice",
            CompletionBasis: FiscalCompletionBasisCodes.ZeroPayableStatutoryFinality,
            CompletionAuthorityReferenceId: ApplicationId,
            StatutoryDiscountDecisionCommandId: DecisionId,
            StatutoryDiscountPayableBasisApplicationCommandId: ApplicationId,
            StatutoryDiscountValidationId: ValidationId,
            AppliedPolicyReferenceId: PolicyId,
            ElectronicJournalEventReference: completed ? "EJ:a1000000-0000-4000-8000-00000000000c" : null,
            InvoiceCustomerInformationSnapshot: new FiscalInvoiceCustomerInformationSnapshot(
                "Juan Dela Cruz",
                "100 Sample Street",
                "123-456-789",
                "Sample Trading",
                3,
                AppliedAt));

    private static FiscalIssuancePosServerIntegrationOptions Options() =>
        new()
        {
            RuntimeEnvironment = "Development",
            Endpoints =
            [
                new SitePosServerEndpointOptions
                {
                    SiteId = SiteId,
                    SitePosServerId = SitePosServerId,
                    SitePosServerRef = "PITX-POS",
                    BaseUrl = "http://pos-server/",
                    ApiKeyFile = "unused-in-unit-test",
                    Environment = "Development",
                    Enabled = true,
                    FiscalDocumentTypeCodeId = Guid.Parse("a1000000-0000-4000-8000-000000000013"),
                    WebPayTerminalIdentifier = "PITX-L3-WEBPAY-01",
                    ChannelTerminals =
                    [
                        new ChannelTerminalIdentityOptions
                        {
                            ChannelTerminalId = WebPayChannelTerminalId,
                            TerminalIdentifier = "PITX-L3-WEBPAY-01"
                        },
                        new ChannelTerminalIdentityOptions
                        {
                            ChannelTerminalId = AptChannelTerminalId,
                            TerminalIdentifier = "apt-pitx-level-3-01"
                        }
                    ]
                }
            ]
        };
}
