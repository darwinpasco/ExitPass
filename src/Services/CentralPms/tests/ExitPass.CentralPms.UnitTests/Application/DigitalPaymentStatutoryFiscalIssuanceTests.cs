using System.Text.Json;
using ExitPass.CentralPms.Application.FiscalIssuance;
using ExitPass.CentralPms.Application.Payments;
using ExitPass.CentralPms.Application.PaymentAttempts;
using ExitPass.CentralPms.Application.StatutoryDiscounts;
using ExitPass.CentralPms.Application.TerminalCashPayments;
using ExitPass.CentralPms.Domain.FiscalIssuance;
using NSubstitute;
using Xunit;

namespace ExitPass.CentralPms.UnitTests.Application;

public sealed class DigitalPaymentStatutoryFiscalIssuanceTests
{
    private static readonly Guid VatTaxTypeId = Guid.Parse("328dcb64-584a-5f59-a304-2e5189a2aa83");
    private static readonly Guid VatableTaxClassificationId = Guid.Parse("ab180f41-e181-5579-b9f1-5ae7a840a946");
    private static readonly Guid ConfirmationId = Guid.Parse("76000000-0000-4000-8000-000000000001");
    private static readonly Guid AttemptId = Guid.Parse("76000000-0000-4000-8000-000000000002");
    private static readonly Guid SessionId = Guid.Parse("76000000-0000-4000-8000-000000000003");
    private static readonly Guid OriginalTariffId = Guid.Parse("76000000-0000-4000-8000-000000000004");
    private static readonly Guid AppliedTariffId = Guid.Parse("76000000-0000-4000-8000-000000000005");
    private static readonly Guid SiteAId = Guid.Parse("76000000-0000-4000-8000-000000000006");
    private static readonly Guid SiteAGroupId = Guid.Parse("76000000-0000-4000-8000-000000000007");
    private static readonly Guid PosAId = Guid.Parse("76000000-0000-4000-8000-000000000008");
    private static readonly Guid DecisionId = Guid.Parse("76000000-0000-4000-8000-000000000009");
    private static readonly Guid ApplicationCommandId = Guid.Parse("76000000-0000-4000-8000-000000000010");
    private static readonly Guid ValidationId = Guid.Parse("76000000-0000-4000-8000-000000000011");
    private static readonly Guid PolicyId = Guid.Parse("76000000-0000-4000-8000-000000000012");
    private static readonly Guid FiscalReferenceId = Guid.Parse("76000000-0000-4000-8000-000000000013");
    private static readonly Guid WebPayChannelTerminalId = Guid.Parse("76000000-0000-4000-8000-000000000016");
    private const string WebPayTerminalIdentifier = "PITX-L3-WEBPAY-01";

    [Theory]
    [InlineData(10_000, 8_929, 1_071)]
    [InlineData(35_000, 31_250, 3_750)]
    [InlineData(2500, 2232, 268)]
    [InlineData(3000, 2679, 321)]
    [InlineData(4000, 3571, 429)]
    [InlineData(14, 13, 1)]
    public async Task OrdinaryDigitalPayment_MapsVatInclusiveFiscalFacts(
        long grossAmountMinorUnits,
        long expectedVatableSalesMinorUnits,
        long expectedVatAmountMinorUnits)
    {
        var fixture = CreateFixture(Context() with
        {
            AmountMinorUnits = grossAmountMinorUnits,
            AppliedStatutoryFiscalContext = null
        });

        await fixture.Sut.IssueOrReadAsync(Command(), CancellationToken.None);

        var request = new PosServerFiscalDocumentRequestMapper().Map(fixture.CapturedMapping!);
        Assert.Equal(grossAmountMinorUnits, request.PayableBasis.PayableAmountMinorUnits);
        Assert.Equal(grossAmountMinorUnits, Assert.Single(request.Tenders).AmountMinorUnits);
        Assert.Null(Assert.Single(fixture.CapturedMapping!.Tenders).TenderTypeCodeId);
        Assert.Equal("GCASH", Assert.Single(fixture.CapturedMapping.Tenders).TenderContext["payment_method"]);
        Assert.Equal(grossAmountMinorUnits, Assert.Single(request.Totals).AmountMinorUnits);
        Assert.Empty(request.PayableBasis.DiscountReferences);
        Assert.Empty(request.DiscountPrivilegeDetails);
        Assert.Null(request.AppliedStatutoryFiscalFacts);
        Assert.Equal("Juan Dela Cruz", request.InvoiceCustomerInformation?.CustomerName);
        Assert.Null(request.InvoiceCustomerInformation?.StatutoryIdNumber);
        Assert.Equal("DIGITAL-TICKET-001", request.ReferenceContext["ticket_number"]);
        Assert.Equal("TEST 1001", request.ReferenceContext["plate_number"]);
        Assert.Equal("PITX Level 3", request.ReferenceContext["branch_site"]);
        Assert.Equal("2026-08-24T00:36:00.0000000+00:00", request.ReferenceContext["entry_time"]);
        Assert.Equal("1 hour 24 minutes", request.ReferenceContext["parking_duration"]);
        Assert.Equal("GCASH", request.ReferenceContext["payment_method"]);
        Assert.Equal(WebPayChannelTerminalId, request.ChannelTerminalId);
        Assert.Equal(WebPayTerminalIdentifier, request.RuntimeTerminalRef);

        var line = Assert.Single(request.DocumentLines);
        Assert.Equal(1m, line.Quantity);
        Assert.Equal(grossAmountMinorUnits, line.UnitAmountMinorUnits);
        Assert.Equal(expectedVatableSalesMinorUnits, line.GrossAmountMinorUnits);
        Assert.Equal(0, line.DiscountAmountMinorUnits);
        Assert.Equal(expectedVatAmountMinorUnits, line.TaxAmountMinorUnits);
        Assert.Equal(grossAmountMinorUnits, line.NetAmountMinorUnits);
        Assert.Equal(
            line.GrossAmountMinorUnits - line.DiscountAmountMinorUnits + line.TaxAmountMinorUnits,
            line.NetAmountMinorUnits);

        var tax = Assert.Single(request.TaxDetails);
        Assert.Equal(VatTaxTypeId, tax.TaxTypeCodeId);
        Assert.Equal(VatableTaxClassificationId, tax.TaxClassificationCodeId);
        Assert.Equal(expectedVatableSalesMinorUnits, tax.TaxableAmountMinorUnits);
        Assert.Equal(expectedVatAmountMinorUnits, tax.TaxAmountMinorUnits);
        Assert.Equal("PHP", tax.CurrencyCode);
        Assert.Equal(1, tax.LineSequence);
        Assert.Equal(12m, tax.TaxRate);
        Assert.Equal("VAT_INCLUSIVE_NO_EXEMPTION", tax.TaxContext["basis"]);
        Assert.Equal(grossAmountMinorUnits, tax.TaxableAmountMinorUnits + tax.TaxAmountMinorUnits);
        Assert.Equal(line.TaxAmountMinorUnits, tax.TaxAmountMinorUnits);
    }

    [Theory]
    [InlineData(5000, 4464, 536)]
    [InlineData(35000, 31250, 3750)]
    public async Task ParkingFeeUnit_ChangesOnlyTheUnitInputAndPreservesFiscalEconomics(
        long parkingFee, long vatableSales, long vat)
    {
        var fixture = CreateFixture(Context() with
        {
            AmountMinorUnits = parkingFee,
            AppliedStatutoryFiscalContext = null
        });

        await fixture.Sut.IssueOrReadAsync(Command(), CancellationToken.None);

        var request = new PosServerFiscalDocumentRequestMapper().Map(fixture.CapturedMapping!);
        var line = Assert.Single(request.DocumentLines);
        Assert.Equal(1m, line.Quantity);
        Assert.Equal(parkingFee, line.UnitAmountMinorUnits);
        Assert.Equal(vatableSales, line.GrossAmountMinorUnits);
        Assert.Equal(0, line.DiscountAmountMinorUnits);
        Assert.Equal(vat, line.TaxAmountMinorUnits);
        Assert.Equal(parkingFee, line.NetAmountMinorUnits);
        var tax = Assert.Single(request.TaxDetails);
        Assert.Equal(vatableSales, tax.TaxableAmountMinorUnits);
        Assert.Equal(vat, tax.TaxAmountMinorUnits);
        Assert.Equal(VatableTaxClassificationId, tax.TaxClassificationCodeId);
        Assert.Equal(parkingFee, request.PayableBasis.PayableAmountMinorUnits);
        Assert.Equal(parkingFee, Assert.Single(request.Totals).AmountMinorUnits);
        Assert.Equal(parkingFee, Assert.Single(request.Tenders).AmountMinorUnits);
        Assert.Empty(request.DiscountPrivilegeDetails);
        Assert.Null(request.AppliedStatutoryFiscalFacts);
    }

    [Fact]
    public async Task OrdinaryDigitalPayment_CapturedEmptyCustomerInformation_RemainsValid()
    {
        var context = Context() with
        {
            AppliedStatutoryFiscalContext = null,
            InvoiceCustomerInformation = new InvoiceCustomerInformation(
                "Stale PaymentAttempt Name",
                "Stale Address",
                "000",
                "Stale Style",
                null)
        };
        var capturedEmpty = Reference(context) with
        {
            InvoiceCustomerInformationSnapshot = new FiscalInvoiceCustomerInformationSnapshot(
                null,
                null,
                null,
                null,
                null,
                DateTimeOffset.Parse("2026-08-24T01:59:00Z"))
        };
        var fixture = CreateFixture(context, capturedEmpty);

        await fixture.Sut.IssueOrReadAsync(Command(), CancellationToken.None);

        Assert.NotNull(fixture.CapturedMapping);
        Assert.Null(fixture.CapturedMapping.InvoiceCustomerInformation);
    }

    [Fact]
    public async Task ApprovedPositiveAdjustment_MapsAuthoritativeWebPayFactsAndExactFiscalEconomics()
    {
        var fixture = CreateFixture(Context());

        await fixture.Sut.IssueOrReadAsync(Command(), CancellationToken.None);

        var request = new PosServerFiscalDocumentRequestMapper().Map(fixture.CapturedMapping!);
        Assert.Null(request.BusinessDayDate);
        Assert.Equal(SiteAId, request.SiteId);
        Assert.Equal(10000, request.PayableBasis.PayableAmountMinorUnits);
        Assert.Equal(10000, Assert.Single(request.Tenders).AmountMinorUnits);
        Assert.Equal(WebPayChannelTerminalId, request.ChannelTerminalId);
        Assert.Equal(WebPayTerminalIdentifier, request.RuntimeTerminalRef);
        Assert.Null(Assert.Single(fixture.CapturedMapping!.Tenders).TenderTypeCodeId);
        Assert.Equal("GCASH", Assert.Single(fixture.CapturedMapping.Tenders).TenderContext["payment_method"]);
        Assert.Equal(10000, Assert.Single(request.Totals).AmountMinorUnits);

        var line = Assert.Single(request.DocumentLines);
        Assert.Equal(1m, line.Quantity);
        Assert.Equal(Context().AppliedStatutoryFiscalContext!.OriginalAmountMinorUnits, line.UnitAmountMinorUnits);
        Assert.Equal(11161, line.GrossAmountMinorUnits);
        Assert.Equal(2232, line.DiscountAmountMinorUnits);
        Assert.Equal(1071, line.TaxAmountMinorUnits);
        Assert.Equal(10000, line.NetAmountMinorUnits);

        var tax = Assert.Single(request.TaxDetails);
        Assert.Equal(8929, tax.TaxableAmountMinorUnits);
        Assert.Equal(1071, tax.TaxAmountMinorUnits);
        Assert.Equal("VAT_INCLUSIVE_NO_EXEMPTION", tax.TaxContext["basis"]);

        var privilege = Assert.Single(request.DiscountPrivilegeDetails);
        Assert.Equal(2232, privilege.DiscountAmountMinorUnits);
        Assert.Equal(0, privilege.VatPrivilegeAmountMinorUnits);
        Assert.Null(privilege.BeneficiaryRef);
        Assert.Null(privilege.EvidenceRef);

        var facts = Assert.IsType<PosServerAppliedStatutoryFiscalFactsRequest>(request.AppliedStatutoryFiscalFacts);
        Assert.Equal(DecisionId, facts.StatutoryDiscountDecisionCommandId);
        Assert.Equal(ApplicationCommandId, facts.StatutoryPayableBasisApplicationCommandId);
        Assert.Equal(ValidationId, facts.StatutoryValidationId);
        Assert.Equal(SiteAId, facts.SiteId);
        Assert.Equal(SiteAGroupId, facts.SiteGroupId);
        Assert.Equal("SENIOR_CITIZEN", facts.EntitlementType);
        Assert.Equal("STATUTORY_DISCOUNT_ONLY", facts.BenefitClassification);
        Assert.Equal("LOCAL_ORDINANCE", facts.PolicyReference.ResolutionBasis);
        Assert.Equal(PolicyId, facts.PolicyReference.AppliedPolicyReferenceId);
        Assert.Equal("WEBPAY", facts.SourcePaymentChannel);
        Assert.Equal(1071, facts.VatAmountMinorUnits);
        Assert.Equal("VAT_INCLUSIVE_NO_EXEMPTION", facts.VatTreatment);
        Assert.Equal(10000, facts.FinalPayableAmountMinorUnits);
        Assert.Equal("Juan Dela Cruz", request.InvoiceCustomerInformation?.CustomerName);
        Assert.Equal("OSCA-12345", request.InvoiceCustomerInformation?.StatutoryIdNumber);
    }

    [Theory]
    [InlineData("SENIOR_CITIZEN")]
    [InlineData("PWD")]
    public async Task ApprovedAdjustment_ForwardsFinalizedBeneficiaryAsCustomerNameDefault(string entitlementType)
    {
        var beneficiaryName = new string(
            'A',
            StatutoryBeneficiaryIdentityNormalizer.BeneficiaryFullNameMaximumLength);
        var context = Context() with
        {
            AppliedStatutoryFiscalContext = Statutory() with
            {
                EntitlementType = entitlementType,
                BeneficiaryIdentity = BeneficiaryIdentity(entitlementType, beneficiaryName)
            }
        };
        var prepared = Reference(context) with
        {
            InvoiceCustomerInformationSnapshot = new FiscalInvoiceCustomerInformationSnapshot(
                beneficiaryName,
                null,
                null,
                null,
                null,
                DateTimeOffset.Parse("2026-08-24T01:59:00Z"))
        };
        var fixture = CreateFixture(context, prepared);

        await fixture.Sut.IssueOrReadAsync(Command(), CancellationToken.None);

        await fixture.Orchestration.Received(1).PreparePendingAsync(
            Arg.Is<PrepareFiscalIssuanceCommand>(command =>
                command.DefaultInvoiceCustomerName == beneficiaryName),
            Arg.Any<CancellationToken>());
        Assert.Equal(beneficiaryName, fixture.CapturedMapping?.InvoiceCustomerInformation?.CustomerName);
    }

    [Fact]
    public async Task ApprovedAdjustment_RequestContainsNoRawEvidenceOrBeneficiaryData()
    {
        var fixture = CreateFixture(Context());

        await fixture.Sut.IssueOrReadAsync(Command(), CancellationToken.None);

        var json = JsonSerializer.Serialize(new PosServerFiscalDocumentRequestMapper().Map(fixture.CapturedMapping!));
        Assert.DoesNotContain("image", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ocr", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("reviewer", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("evidenceUrl", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FiscalMapping_UsesFiscalReferenceSnapshotInsteadOfPaymentAttemptSnapshot()
    {
        var fixture = CreateFixture(Context() with
        {
            InvoiceCustomerInformation = new InvoiceCustomerInformation(
                "Stale PaymentAttempt Name",
                "Stale Address",
                "000-000-000",
                "Stale Style",
                null)
        });

        await fixture.Sut.IssueOrReadAsync(Command(), CancellationToken.None);

        var customer = new PosServerFiscalDocumentRequestMapper()
            .Map(fixture.CapturedMapping!)
            .InvoiceCustomerInformation;
        Assert.NotNull(customer);
        Assert.Equal("Juan Dela Cruz", customer.CustomerName);
        Assert.Equal("100 Sample Street", customer.Address);
        Assert.Equal("123-456-789", customer.Tin);
        Assert.Equal("Sample Trading", customer.BusinessStyle);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SiteSpecificRoute_IsTakenOnlyFromPersistedContext(bool siteA)
    {
        var siteId = siteA ? SiteAId : Guid.Parse("76000000-0000-4000-8000-000000000020");
        var siteGroupId = siteA ? SiteAGroupId : Guid.Parse("76000000-0000-4000-8000-000000000021");
        var posId = siteA ? PosAId : Guid.Parse("76000000-0000-4000-8000-000000000022");
        var posRef = siteA ? "IST-POS-A" : "IST-POS-B";
        var context = Context() with
        {
            SiteId = siteId,
            SiteGroupId = siteGroupId,
            SitePosServerId = posId,
            SitePosServerRef = posRef,
            AppliedStatutoryFiscalContext = Statutory() with { SiteId = siteId, SiteGroupId = siteGroupId }
        };
        var fixture = CreateFixture(context);

        await fixture.Sut.IssueOrReadAsync(Command(), CancellationToken.None);

        Assert.Equal(posId, fixture.CapturedMapping!.SitePosServerId);
        Assert.Equal(posRef, fixture.CapturedMapping.SitePosServerRef);
    }

    [Fact]
    public async Task CrossSiteDecision_FailsBeforePosContact()
    {
        var context = Context() with
        {
            AppliedStatutoryFiscalContext = Statutory() with { SiteId = Guid.NewGuid() }
        };
        var fixture = CreateFixture(context);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Sut.IssueOrReadAsync(Command(), CancellationToken.None));

        Assert.Equal("STATUTORY_FISCAL_ROUTING_CONTEXT_MISMATCH", error.Message);
        await fixture.PosServer.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task MismatchedConfirmedAmount_FailsBeforePosContact()
    {
        var fixture = CreateFixture(Context() with { AmountMinorUnits = 8930 });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Sut.IssueOrReadAsync(Command(), CancellationToken.None));

        Assert.Equal("STATUTORY_FISCAL_AMOUNT_OR_CHANNEL_MISMATCH", error.Message);
        await fixture.PosServer.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task CrossSessionDecision_FailsBeforePosContact()
    {
        var fixture = CreateFixture(Context() with
        {
            AppliedStatutoryFiscalContext = Statutory() with { ParkingSessionId = Guid.NewGuid() }
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Sut.IssueOrReadAsync(Command(), CancellationToken.None));

        Assert.Equal("STATUTORY_FISCAL_ROUTING_CONTEXT_MISMATCH", error.Message);
        await fixture.PosServer.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task NonWebPayStatutorySource_FailsBeforePosContact()
    {
        var fixture = CreateFixture(Context() with
        {
            AppliedStatutoryFiscalContext = Statutory() with { SourceChannel = "OPERATOR_CONSOLE" }
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Sut.IssueOrReadAsync(Command(), CancellationToken.None));

        Assert.Equal("STATUTORY_FISCAL_AMOUNT_OR_CHANNEL_MISMATCH", error.Message);
        await fixture.PosServer.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task UnsupportedEntitlement_FailsBeforePosContact()
    {
        var fixture = CreateFixture(Context() with
        {
            AppliedStatutoryFiscalContext = Statutory() with { EntitlementType = "UNSUPPORTED" }
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Sut.IssueOrReadAsync(Command(), CancellationToken.None));

        Assert.Equal("STATUTORY_FISCAL_ENTITLEMENT_UNSUPPORTED", error.Message);
        await fixture.PosServer.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task MissingPolicyReference_FailsBeforePosContact()
    {
        var fixture = CreateFixture(Context() with
        {
            AppliedStatutoryFiscalContext = Statutory() with { AppliedPolicyReferenceId = null }
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Sut.IssueOrReadAsync(Command(), CancellationToken.None));

        Assert.Equal("STATUTORY_FISCAL_REQUIRED_FACTS_UNAVAILABLE", error.Message);
        await fixture.PosServer.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task ZeroPayableStatutoryContext_IsNotTreatedAsDigitalPayment()
    {
        var zero = Statutory() with
        {
            VatExclusiveBasisAmountMinorUnits = 0,
            VatAmountMinorUnits = 12500,
            StatutoryDiscountAmountMinorUnits = 0,
            FinalPayableAmountMinorUnits = 0
        };
        var fixture = CreateFixture(Context() with { AmountMinorUnits = 0, AppliedStatutoryFiscalContext = zero });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Sut.IssueOrReadAsync(Command(), CancellationToken.None));

        Assert.Equal("STATUTORY_FISCAL_ARITHMETIC_INVALID", error.Message);
        await fixture.PosServer.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task CompletedFiscalEvidence_ReturnsWithoutReapplyingAdjustmentOrCallingPos()
    {
        var contextReader = Substitute.For<IDigitalPaymentFiscalContextReader>();
        var references = Substitute.For<IFiscalIssuanceReferenceRepository>();
        var orchestration = Substitute.For<IFiscalIssuanceOrchestrationService>();
        var posServer = Substitute.For<IFiscalIssuancePosServerLiveIntegrationService>();
        references.FindByPaymentConfirmationIdAsync(ConfirmationId, Arg.Any<CancellationToken>())
            .Returns(Reference(Context()) with
            {
                PosServerFiscalDocumentId = Guid.NewGuid(),
                FiscalIdentityId = Guid.NewGuid(),
                FiscalSequencePolicyId = Guid.NewGuid(),
                FiscalSequenceValue = 7,
                FiscalDocumentNumber = "SI-A-000007",
                FiscalIssuanceEvidenceStatus = FiscalIssuanceEvidenceStatus.FiscalDocumentNumberAssigned,
                FiscalNumberAssignmentState = FiscalNumberAssignmentState.Assigned,
                FiscalIssuanceState = FiscalIssuanceIntegrationState.FiscalIssuanceRecorded
            });
        var sut = new DigitalPaymentFiscalIssuanceService(contextReader, references, orchestration, posServer);

        var result = await sut.IssueOrReadAsync(Command(), CancellationToken.None);

        Assert.True(result.ReadyForExitAuthorization);
        await contextReader.DidNotReceiveWithAnyArgs().ReadAsync(default, default, default, default);
        await posServer.DidNotReceiveWithAnyArgs().TryIssueFiscalDocumentViaPosServerAsync(default, default!, default!, default);
    }

    private static Fixture CreateFixture(
        DigitalPaymentFiscalContext context,
        FiscalIssuanceReferenceRecord? preparedReference = null)
    {
        var contextReader = Substitute.For<IDigitalPaymentFiscalContextReader>();
        var references = Substitute.For<IFiscalIssuanceReferenceRepository>();
        var orchestration = Substitute.For<IFiscalIssuanceOrchestrationService>();
        var posServer = Substitute.For<IFiscalIssuancePosServerLiveIntegrationService>();
        var reference = preparedReference ?? Reference(context);
        contextReader.ReadAsync(AttemptId, ConfirmationId, SessionId, Arg.Any<CancellationToken>()).Returns(context);
        references.FindByPaymentConfirmationIdAsync(ConfirmationId, Arg.Any<CancellationToken>()).Returns((FiscalIssuanceReferenceRecord?)null);
        orchestration.PreparePendingAsync(Arg.Any<PrepareFiscalIssuanceCommand>(), Arg.Any<CancellationToken>()).Returns(reference);
        CentralPmsFiscalDocumentMappingContext? captured = null;
        posServer.TryIssueFiscalDocumentViaPosServerAsync(
                FiscalReferenceId,
                Arg.Do<CentralPmsFiscalDocumentMappingContext>(value => captured = value),
                Arg.Any<PosServerCreateResultRecordingContext>(),
                Arg.Any<CancellationToken>())
            .Returns(FiscalIssuancePosServerLiveIntegrationResult.ConfigurationInvalid(["test_stop_after_mapping"]));
        var sut = new DigitalPaymentFiscalIssuanceService(contextReader, references, orchestration, posServer);
        return new Fixture(sut, orchestration, posServer, () => captured);
    }

    private static DigitalPaymentFiscalIssuanceCommand Command() =>
        new(AttemptId, ConfirmationId, SessionId, "IST-PROVIDER-STATUTORY", Guid.NewGuid(), null);

    private static DigitalPaymentFiscalContext Context() =>
        new(
            SiteAId,
            SiteAGroupId,
            AppliedTariffId,
            10000,
            "PHP",
            DateTimeOffset.Parse("2026-08-24T02:00:00Z"),
            PosAId,
            "IST-POS-A",
            Statutory(),
            new InvoiceCustomerInformation(
                "Juan Dela Cruz",
                "100 Sample Street",
                "123-456-789",
                "Sample Trading",
                "OSCA-12345"),
            "DIGITAL-TICKET-001",
            "TEST 1001",
            "PITX Level 3",
            DateTimeOffset.Parse("2026-08-24T00:36:00Z"),
            "GCASH",
            WebPayChannelTerminalId,
            WebPayTerminalIdentifier);

    private static TerminalCashStatutoryFiscalLinkageContext Statutory() =>
        new(
            DecisionId,
            ApplicationCommandId,
            ValidationId,
            Guid.Parse("76000000-0000-4000-8000-000000000014"),
            SessionId,
            SiteAId,
            SiteAGroupId,
            OriginalTariffId,
            AppliedTariffId,
            PolicyId,
            "LOCAL_ORDINANCE",
            "SENIOR_CITIZEN",
            "WEBPAY",
            12500,
            11161,
            1339,
            "VAT_EXCLUSIVE",
            2232,
            10000,
            "PHP",
            DateTimeOffset.Parse("2026-08-24T01:30:00Z"),
            DateTimeOffset.Parse("2026-08-24T01:45:00Z"),
            "OSCA-12345");

    private static StatutoryBeneficiaryIdentityRecord BeneficiaryIdentity(
        string entitlementType,
        string beneficiaryFullName = "Approved Beneficiary")
    {
        var actor = Guid.Parse("76000000-0000-4000-8000-000000000017");
        return new StatutoryBeneficiaryIdentityRecord(
            DecisionId,
            SiteAId,
            entitlementType,
            beneficiaryFullName,
            entitlementType == "PWD" ? "PWD_ID" : "SENIOR_CITIZEN_ID",
            "OSCA-12345",
            null,
            actor,
            StatutoryBeneficiaryIdentityCaptureChannels.OperatorConsole,
            DateTimeOffset.Parse("2026-08-24T01:20:00Z"),
            actor,
            StatutoryBeneficiaryIdentityCaptureChannels.OperatorConsole,
            DateTimeOffset.Parse("2026-08-24T01:25:00Z"),
            actor,
            DateTimeOffset.Parse("2026-08-24T01:30:00Z"),
            "APPROVE",
            Guid.Parse("76000000-0000-4000-8000-000000000018"),
            true);
    }

    private static FiscalIssuanceReferenceRecord Reference(DigitalPaymentFiscalContext context) =>
        new(
            FiscalIssuanceReferenceId: FiscalReferenceId,
            PaymentConfirmationId: ConfirmationId,
            PaymentAttemptId: AttemptId,
            ParkingSessionId: SessionId,
            TariffSnapshotId: AppliedTariffId,
            SiteId: context.SiteId,
            SitePosServerId: context.SitePosServerId,
            SitePosServerRef: context.SitePosServerRef,
            PayableBasisRef: AppliedTariffId.ToString("D"),
            UpstreamFinalityReference: $"PAYMENT_CONFIRMATION:{ConfirmationId:D}",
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
            FiscalIssuanceState: FiscalIssuanceIntegrationState.PendingFiscalIssuance,
            LatestExceptionReason: null,
            LatestErrorCode: null,
            LatestErrorPosture: null,
            CorrelationId: Guid.NewGuid(),
            PosServerResponseTimestamp: null,
            FirstRecordedAt: DateTimeOffset.Parse("2026-08-24T02:00:00Z"),
            LastUpdatedAt: DateTimeOffset.Parse("2026-08-24T02:00:00Z"),
            RecordedByServiceIdentityId: null,
            FiscalDocumentTypeCodeId: Guid.Parse("76000000-0000-4000-8000-000000000015"),
            FiscalDocumentTypeCodeKey: "sales_invoice",
            InvoiceCustomerInformationSnapshot: new FiscalInvoiceCustomerInformationSnapshot(
                "Juan Dela Cruz",
                "100 Sample Street",
                "123-456-789",
                "Sample Trading",
                3,
                DateTimeOffset.Parse("2026-08-24T01:59:00Z")));

    private sealed record Fixture(
        DigitalPaymentFiscalIssuanceService Sut,
        IFiscalIssuanceOrchestrationService Orchestration,
        IFiscalIssuancePosServerLiveIntegrationService PosServer,
        Func<CentralPmsFiscalDocumentMappingContext?> Capture)
    {
        public CentralPmsFiscalDocumentMappingContext? CapturedMapping => Capture();
    }
}
