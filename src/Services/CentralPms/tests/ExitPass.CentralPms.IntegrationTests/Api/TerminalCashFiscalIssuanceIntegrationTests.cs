using System.Net;
using System.Net.Http.Json;
using System.Globalization;
using ExitPass.CentralPms.Api.Endpoints;
using ExitPass.CentralPms.Api.Security;
using ExitPass.CentralPms.Application.FiscalIssuance;
using ExitPass.CentralPms.Application.Payments;
using ExitPass.CentralPms.Application.StatutoryDiscounts;
using ExitPass.CentralPms.Application.TerminalCashPayments;
using ExitPass.CentralPms.Application.VendorParking;
using ExitPass.CentralPms.Application.VendorPaymentAcknowledgments;
using ExitPass.CentralPms.Contracts.Common;
using ExitPass.CentralPms.Contracts.TerminalCashPayments;
using ExitPass.CentralPms.Domain.FiscalIssuance;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace ExitPass.CentralPms.IntegrationTests.Api;

/// <summary>
/// Focused coverage for terminal cash-payment fiscal issuance trigger and readback.
/// </summary>
public sealed class TerminalCashFiscalIssuanceIntegrationTests
{
    private static readonly Guid TerminalCashTenderId = Guid.Parse("21000000-0000-4000-8000-000000000001");
    private static readonly Guid PaymentAttemptId = Guid.Parse("21000000-0000-4000-8000-000000000002");
    private static readonly Guid PaymentConfirmationId = Guid.Parse("21000000-0000-4000-8000-000000000003");
    private static readonly Guid ParkingSessionId = Guid.Parse("21000000-0000-4000-8000-000000000004");
    private static readonly Guid TariffSnapshotId = Guid.Parse("21000000-0000-4000-8000-000000000005");
    private static readonly Guid FiscalIssuanceReferenceId = Guid.Parse("21000000-0000-4000-8000-000000000006");
    private static readonly Guid PosFiscalDocumentId = Guid.Parse("21000000-0000-4000-8000-000000000007");
    private static readonly Guid SitePosServerId = Guid.Parse("21000000-0000-4000-8000-000000000015");
    private const string SitePosServerRef = "DEV-POS-SERVER-ATC-001";
    private static readonly Guid CashierUserId = Guid.Parse("21000000-0000-4000-8000-000000000008");
    private static readonly Guid FiscalDocumentTypeCodeId = Guid.Parse("21000000-0000-4000-8000-000000000017");
    private static readonly Guid ChannelTerminalId = Guid.Parse("21000000-0000-4000-8000-000000000018");
    private static readonly Guid StatutoryDecisionCommandId = Guid.Parse("21000000-0000-4000-8000-000000000030");
    private static readonly Guid StatutoryApplicationCommandId = Guid.Parse("21000000-0000-4000-8000-000000000031");
    private static readonly Guid StatutoryValidationId = Guid.Parse("21000000-0000-4000-8000-000000000032");
    private static readonly Guid StatutoryApplicationId = Guid.Parse("21000000-0000-4000-8000-000000000033");
    private static readonly Guid OriginalTariffSnapshotId = Guid.Parse("21000000-0000-4000-8000-000000000034");
    private static readonly Guid AppliedPolicyReferenceId = Guid.Parse("21000000-0000-4000-8000-000000000035");
    private static readonly DateTimeOffset EntryTime = DateTimeOffset.Parse("2026-09-28T04:15:59Z", CultureInfo.InvariantCulture);
    private static readonly DateTimeOffset CashReceivedAt = DateTimeOffset.Parse("2026-09-28T06:31:29Z", CultureInfo.InvariantCulture);

    [Fact]
    public async Task TerminalCashFiscalIssuance_ConfirmedCashPayment_TriggersExistingFiscalIssuancePath()
    {
        var repo = new InMemoryFiscalReferenceRepository();
        var posIntegration = new FakePosServerIntegration(repo, FiscalIssuancePosServerLiveIntegrationStatus.Applied);
        var exitAuthorization = new FakeIssueExitAuthorizationUseCase();
        var acknowledgment = new FakeVendorPaymentAcknowledgmentWorkflow();
        var service = CreateService(
            CashPayment(),
            repo,
            posIntegration,
            exitAuthorization: exitAuthorization,
            acknowledgment: acknowledgment);

        var result = await service.IssueOrReadAsync(Command(), CancellationToken.None);

        Assert.Equal(TerminalCashTenderId, result.TerminalCashTenderId);
        Assert.Equal(PaymentAttemptId, result.PaymentAttemptId);
        Assert.Equal(PaymentConfirmationId, result.PaymentConfirmationId);
        Assert.Equal(FiscalIssuanceIntegrationState.FiscalIssuanceRecorded, result.FiscalIssuanceState);
        Assert.Equal(FiscalIssuanceResultClassification.NewlyCreated, result.ResultClassification);
        Assert.Equal(PosFiscalDocumentId, result.PosFiscalDocumentId);
        Assert.True(result.PosServerCallAttempted);
        Assert.True(result.ExitAuthorizationIssued);
        Assert.False(result.GateBehaviorTriggered);
        Assert.Equal(1, repo.CreateCount);
        Assert.Equal(1, posIntegration.IssueCallCount);
        Assert.NotNull(posIntegration.LastFiscalContext);
        Assert.Equal("CASH", posIntegration.LastFiscalContext!.Tenders.Single().ProviderRef);
        Assert.Empty(posIntegration.LastFiscalContext.PayableBasis.DiscountReferences);
        Assert.Empty(posIntegration.LastFiscalContext.DiscountPrivilegeDetails);
        Assert.Equal("PITX Level 3", posIntegration.LastFiscalContext.ReferenceContext["branch_site"]);
        Assert.Equal("1474119573105", posIntegration.LastFiscalContext.ReferenceContext["ticket_number"]);
        Assert.Equal("ABC1105", posIntegration.LastFiscalContext.ReferenceContext["plate_number"]);
        Assert.Equal(EntryTime.ToString("O", CultureInfo.InvariantCulture), posIntegration.LastFiscalContext.ReferenceContext["entry_time"]);
        Assert.Equal(CashReceivedAt.ToString("O", CultureInfo.InvariantCulture), posIntegration.LastFiscalContext.ReferenceContext["payment_time"]);
        Assert.Equal("02:15:30", posIntegration.LastFiscalContext.ReferenceContext["parking_duration"]);
        Assert.Equal("10000", posIntegration.LastFiscalContext.ReferenceContext["tendered_amount_minor_units"]);
        Assert.Equal("0", posIntegration.LastFiscalContext.ReferenceContext["change_amount_minor_units"]);
        Assert.Equal(1, exitAuthorization.CallCount);
        Assert.Equal(1, acknowledgment.CallCount);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_UsesPosAuthoritativeBusinessDateForOriginalConfirmationTime()
    {
        var confirmationTime = DateTimeOffset.Parse("2026-10-20T23:43:18Z");
        var cashPayment = CashPayment(confirmedAt: confirmationTime);
        var repo = new InMemoryFiscalReferenceRepository();
        var posIntegration = new FakePosServerIntegration(repo, FiscalIssuancePosServerLiveIntegrationStatus.Applied);
        var posClient = new FakeBusinessDatePosClient(
            new PosServerFiscalBusinessDateResolutionResult(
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
                null));
        var service = CreateService(cashPayment, repo, posIntegration, posServerClient: posClient);

        await service.IssueOrReadAsync(Command(), CancellationToken.None);

        Assert.Equal(new DateOnly(2026, 10, 21), posIntegration.LastFiscalContext?.BusinessDayDate);
        Assert.Equal(confirmationTime, posClient.LastRequest?.FiscalEventAt);
        Assert.Equal(
            $"terminal-cash-payment-confirmation:{PaymentConfirmationId:D}:sales_invoice",
            posClient.LastRequest?.UpstreamFinalityReference);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_AcceptsOpenManualPeriodWithoutEndTimestamp()
    {
        var confirmationTime = DateTimeOffset.Parse("2026-11-06T05:43:43Z");
        var cashPayment = CashPayment(confirmedAt: confirmationTime);
        var repo = new InMemoryFiscalReferenceRepository();
        var posIntegration = new FakePosServerIntegration(repo, FiscalIssuancePosServerLiveIntegrationStatus.Applied);
        var posClient = new FakeBusinessDatePosClient(
            new PosServerFiscalBusinessDateResolutionResult(
                true,
                200,
                "fiscal_business_date_resolved",
                "resolved",
                new DateOnly(2026, 11, 6),
                DateTimeOffset.Parse("2026-11-06T04:32:07Z"),
                null,
                "Asia/Manila",
                new TimeOnly(7, 0),
                false,
                null,
                null));
        var service = CreateService(cashPayment, repo, posIntegration, posServerClient: posClient);

        await service.IssueOrReadAsync(Command(), CancellationToken.None);

        Assert.Equal(new DateOnly(2026, 11, 6), posIntegration.LastFiscalContext?.BusinessDayDate);
        Assert.Equal(1, posIntegration.IssueCallCount);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_CashWithChange_MapsDurableTenderFacts()
    {
        var repo = new InMemoryFiscalReferenceRepository();
        var posIntegration = new FakePosServerIntegration(repo, FiscalIssuancePosServerLiveIntegrationStatus.Applied);
        var service = CreateService(
            CashPayment(
                amountDueMinorUnits: 5_000,
                amountTenderedMinorUnits: 10_000,
                changeDueMinorUnits: 5_000),
            repo,
            posIntegration);

        await service.IssueOrReadAsync(Command(), CancellationToken.None);

        Assert.Equal("10000", posIntegration.LastFiscalContext!.ReferenceContext["tendered_amount_minor_units"]);
        Assert.Equal("5000", posIntegration.LastFiscalContext.ReferenceContext["change_amount_minor_units"]);
        var context = posIntegration.LastFiscalContext;
        var request = new PosServerFiscalDocumentRequestMapper().Map(context);
        var line = Assert.Single(request.DocumentLines);
        Assert.Equal(1m, line.Quantity);
        Assert.Equal(5_000, line.UnitAmountMinorUnits);
        Assert.Equal(4_464, line.GrossAmountMinorUnits);
        Assert.Equal(0, line.DiscountAmountMinorUnits);
        Assert.Equal(536, line.TaxAmountMinorUnits);
        Assert.Equal(5_000, line.NetAmountMinorUnits);
        Assert.Equal(5_000, context.PayableBasis.PayableAmountMinorUnits);
        Assert.Equal(5_000, Assert.Single(context.Tenders).AmountMinorUnits);
        Assert.Equal(5_000, Assert.Single(request.Totals).AmountMinorUnits);
        var tax = Assert.Single(request.TaxDetails);
        Assert.Equal(4_464, tax.TaxableAmountMinorUnits);
        Assert.Equal(536, tax.TaxAmountMinorUnits);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_MapsFrozenInvoiceCustomerInformationSnapshot()
    {
        var repo = new InMemoryFiscalReferenceRepository(InvoiceCustomerInformation());
        var posIntegration = new FakePosServerIntegration(repo, FiscalIssuancePosServerLiveIntegrationStatus.Applied);
        var service = CreateService(CashPayment(), repo, posIntegration);

        await service.IssueOrReadAsync(Command(), CancellationToken.None);

        var customer = posIntegration.LastFiscalContext!.InvoiceCustomerInformation;
        Assert.NotNull(customer);
        Assert.Equal("Darwin Pasco", customer.CustomerName);
        Assert.Equal("123 Dona Juana Townhomes, Pasig City", customer.Address);
        Assert.Equal("171459612", customer.Tin);
        Assert.Equal("Pro Parking Inc", customer.BusinessStyle);
        Assert.Null(customer.StatutoryIdNumber);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_WithoutCustomerInformation_PreservesEmptyCustomerBehavior()
    {
        var repo = new InMemoryFiscalReferenceRepository();
        var posIntegration = new FakePosServerIntegration(repo, FiscalIssuancePosServerLiveIntegrationStatus.Applied);
        var service = CreateService(CashPayment(), repo, posIntegration);

        await service.IssueOrReadAsync(Command(), CancellationToken.None);

        Assert.Null(posIntegration.LastFiscalContext!.InvoiceCustomerInformation);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_AppliedStatutoryPayment_MapsSnapshotAndApprovedStatutoryId()
    {
        var repo = new InMemoryFiscalReferenceRepository(InvoiceCustomerInformation());
        var posIntegration = new FakePosServerIntegration(repo, FiscalIssuancePosServerLiveIntegrationStatus.Applied);
        var service = CreateService(
            CashPayment(amountDueMinorUnits: 10_000),
            repo,
            posIntegration,
            new FakeStatutoryFiscalLinkageReader(TerminalCashStatutoryFiscalLinkageResult.Complete(StatutoryContext())));

        await service.IssueOrReadAsync(Command(), CancellationToken.None);

        var customer = posIntegration.LastFiscalContext!.InvoiceCustomerInformation;
        Assert.NotNull(customer);
        Assert.Equal("Darwin Pasco", customer.CustomerName);
        Assert.Equal("123 Dona Juana Townhomes, Pasig City", customer.Address);
        Assert.Equal("171459612", customer.Tin);
        Assert.Equal("Pro Parking Inc", customer.BusinessStyle);
        Assert.Equal("SC-1234", customer.StatutoryIdNumber);
    }

    [Theory]
    [InlineData("SENIOR_CITIZEN", "SENIOR_CITIZEN_ID")]
    [InlineData("PWD", "PWD_ID")]
    public async Task TerminalCashFiscalIssuance_FinalizedBeneficiaryIdentity_IsMappedToPosRequest(
        string entitlementType,
        string expectedStatutoryIdType)
    {
        var beneficiaryName = new string(
            'A',
            StatutoryBeneficiaryIdentityNormalizer.BeneficiaryFullNameMaximumLength);
        var repo = new InMemoryFiscalReferenceRepository();
        var posIntegration = new FakePosServerIntegration(repo, FiscalIssuancePosServerLiveIntegrationStatus.Applied);
        var service = CreateService(
            CashPayment(amountDueMinorUnits: 10_000),
            repo,
            posIntegration,
            new FakeStatutoryFiscalLinkageReader(TerminalCashStatutoryFiscalLinkageResult.Complete(
                StatutoryContext(
                    entitlementType,
                    includeBeneficiaryIdentity: true,
                    beneficiaryFullName: beneficiaryName))));

        await service.IssueOrReadAsync(Command(), CancellationToken.None);

        var request = new PosServerFiscalDocumentRequestMapper().Map(posIntegration.LastFiscalContext!);
        Assert.NotNull(request.AppliedStatutoryFiscalFacts?.BeneficiaryIdentity);
        var beneficiary = request.AppliedStatutoryFiscalFacts!.BeneficiaryIdentity!;
        Assert.Equal(beneficiaryName, beneficiary.BeneficiaryFullName);
        Assert.Equal(expectedStatutoryIdType, beneficiary.StatutoryIdType);
        Assert.Equal("TEST-0001", beneficiary.StatutoryIdNumber);
        Assert.Equal("000-000-000-000", beneficiary.BeneficiaryTin);
        Assert.Equal(beneficiaryName, request.InvoiceCustomerInformation?.CustomerName);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_RecoveryMapping_ReusesFrozenCustomerSnapshot()
    {
        var repo = new InMemoryFiscalReferenceRepository(InvoiceCustomerInformation());
        var posIntegration = new FakePosServerIntegration(repo, FiscalIssuancePosServerLiveIntegrationStatus.Disabled);
        var service = CreateService(CashPayment(), repo, posIntegration);

        var pending = await service.IssueOrReadAsync(Command(), CancellationToken.None);
        repo.CustomerInformationForNewReferences = new FiscalInvoiceCustomerInformationSnapshot(
            "Changed Customer",
            "Changed Address",
            "000000000",
            "Changed Business",
            2,
            DateTimeOffset.UtcNow);
        var frozenReference = await repo.FindByFiscalIssuanceReferenceIdAsync(
            pending.FiscalIssuanceReferenceId,
            CancellationToken.None);
        var recoveryContext = InvokeBuildFiscalContext(CashPayment(), frozenReference!);

        Assert.Equal(FiscalIssuanceIntegrationState.PendingFiscalIssuance, pending.FiscalIssuanceState);
        Assert.Equal(1, repo.CreateCount);
        Assert.Equal(1, posIntegration.IssueCallCount);
        var customer = recoveryContext.InvoiceCustomerInformation;
        Assert.NotNull(customer);
        Assert.Equal("Darwin Pasco", customer.CustomerName);
        Assert.Equal("123 Dona Juana Townhomes, Pasig City", customer.Address);
        Assert.Equal("171459612", customer.Tin);
        Assert.Equal("Pro Parking Inc", customer.BusinessStyle);
    }

    [Theory]
    [InlineData(5_000, 4_464, 536)]
    [InlineData(10_000, 8_929, 1_071)]
    [InlineData(35_000, 31_250, 3_750)]
    public async Task TerminalCashFiscalIssuance_OrdinaryPayment_MapsDigitalEquivalentVatInclusiveFacts(
        long grossAmountMinorUnits,
        long expectedVatableSalesMinorUnits,
        long expectedVatAmountMinorUnits)
    {
        var repo = new InMemoryFiscalReferenceRepository();
        var posIntegration = new FakePosServerIntegration(repo, FiscalIssuancePosServerLiveIntegrationStatus.Applied);
        var service = CreateService(
            CashPayment(amountDueMinorUnits: grossAmountMinorUnits),
            repo,
            posIntegration);

        await service.IssueOrReadAsync(Command(), CancellationToken.None);

        var request = new PosServerFiscalDocumentRequestMapper().Map(posIntegration.LastFiscalContext!);
        var line = Assert.Single(request.DocumentLines);
        Assert.Equal(1m, line.Quantity);
        Assert.Equal(grossAmountMinorUnits, line.UnitAmountMinorUnits);
        Assert.Equal(expectedVatableSalesMinorUnits, line.GrossAmountMinorUnits);
        Assert.Equal(0, line.DiscountAmountMinorUnits);
        Assert.Equal(expectedVatAmountMinorUnits, line.TaxAmountMinorUnits);
        Assert.Equal(grossAmountMinorUnits, line.NetAmountMinorUnits);

        var tax = Assert.Single(request.TaxDetails);
        Assert.Equal(expectedVatableSalesMinorUnits, tax.TaxableAmountMinorUnits);
        Assert.Equal(expectedVatAmountMinorUnits, tax.TaxAmountMinorUnits);
        Assert.Equal(12m, tax.TaxRate);
        Assert.Equal("VAT_INCLUSIVE_NO_EXEMPTION", tax.TaxContext["basis"]);
        Assert.Equal(grossAmountMinorUnits, tax.TaxableAmountMinorUnits + tax.TaxAmountMinorUnits);
        Assert.Equal(grossAmountMinorUnits, posIntegration.LastFiscalContext!.PayableBasis.PayableAmountMinorUnits);
        Assert.Equal(grossAmountMinorUnits, Assert.Single(posIntegration.LastFiscalContext.Tenders).AmountMinorUnits);
        Assert.Equal(grossAmountMinorUnits, Assert.Single(request.Totals).AmountMinorUnits);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_NegativeOrdinaryAmount_IsRejectedBeforePosServerCall()
    {
        var repo = new InMemoryFiscalReferenceRepository();
        var posIntegration = new FakePosServerIntegration(repo, FiscalIssuancePosServerLiveIntegrationStatus.Applied);
        var service = CreateService(CashPayment(amountDueMinorUnits: -1), repo, posIntegration);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => service.IssueOrReadAsync(Command(), CancellationToken.None));

        Assert.Equal(0, posIntegration.IssueCallCount);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_RecordedFiscalEvidence_ContinuesToExitAuthorization()
    {
        var exitAuthorization = new FakeIssueExitAuthorizationUseCase();
        var acknowledgment = new FakeVendorPaymentAcknowledgmentWorkflow();
        var service = CreateService(
            CashPayment(),
            exitAuthorization: exitAuthorization,
            acknowledgment: acknowledgment);

        var result = await service.IssueOrReadAsync(Command(), CancellationToken.None);

        Assert.True(result.ExitAuthorizationIssued);
        Assert.Equal(1, exitAuthorization.CallCount);
        Assert.Equal(1, acknowledgment.CallCount);
        Assert.Equal(ParkingSessionId, exitAuthorization.LastCommand!.ParkingSessionId);
        Assert.Equal(PaymentAttemptId, exitAuthorization.LastCommand.PaymentAttemptId);
        Assert.Equal(CashierUserId, exitAuthorization.LastCommand.RequestedByUserId);
        Assert.Equal(PaymentConfirmationId, acknowledgment.LastCommand!.PaymentConfirmationId);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_ContinuityBasis_ContinuesToAuthorizationAndAcknowledgment()
    {
        var repo = new InMemoryFiscalReferenceRepository();
        var posIntegration = new FakePosServerIntegration(repo, FiscalIssuancePosServerLiveIntegrationStatus.Applied);
        var exitAuthorization = new FakeIssueExitAuthorizationUseCase();
        var acknowledgment = new FakeVendorPaymentAcknowledgmentWorkflow();
        var provenance = new AlwaysContinuityTariffProvenanceReader();
        var service = CreateService(
            CashPayment(),
            repo,
            posIntegration,
            exitAuthorization: exitAuthorization,
            acknowledgment: acknowledgment,
            continuityTariffProvenance: provenance);

        var result = await service.IssueOrReadAsync(Command(), CancellationToken.None);

        Assert.Equal(FiscalIssuanceIntegrationState.FiscalIssuanceRecorded, result.FiscalIssuanceState);
        Assert.Equal(PosFiscalDocumentId, result.PosFiscalDocumentId);
        Assert.True(result.ExitAuthorizationIssued);
        Assert.Equal("ISSUED", result.ExitHandlingStatus);
        Assert.Equal(1, posIntegration.IssueCallCount);
        Assert.Equal(1, exitAuthorization.CallCount);
        Assert.Equal(1, acknowledgment.CallCount);
        var request = new PosServerFiscalDocumentRequestMapper().Map(posIntegration.LastFiscalContext!);
        var line = Assert.Single(request.DocumentLines);
        Assert.Equal(8_929, line.GrossAmountMinorUnits);
        Assert.Equal(1_071, line.TaxAmountMinorUnits);
        Assert.Equal(10_000, line.NetAmountMinorUnits);
        var tax = Assert.Single(request.TaxDetails);
        Assert.Equal(8_929, tax.TaxableAmountMinorUnits);
        Assert.Equal(1_071, tax.TaxAmountMinorUnits);
        Assert.Equal(10_000, tax.TaxableAmountMinorUnits + tax.TaxAmountMinorUnits);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_ConfirmedCashPayment_UsesConfiguredSitePosRoutingIdentity()
    {
        var repo = new InMemoryFiscalReferenceRepository();
        var posIntegration = new FakePosServerIntegration(repo, FiscalIssuancePosServerLiveIntegrationStatus.Applied);
        var options = new FiscalIssuancePosServerIntegrationOptions
        {
            RuntimeEnvironment = "IntegrationTest",
            Endpoints =
            [
                new SitePosServerEndpointOptions
                {
                    SiteId = CashPayment().SiteId,
                    SitePosServerId = SitePosServerId,
                    SitePosServerRef = SitePosServerRef,
                    FiscalDocumentTypeCodeId = FiscalDocumentTypeCodeId,
                    ChannelTerminals =
                    [
                        new ChannelTerminalIdentityOptions
                        {
                            ChannelTerminalId = ChannelTerminalId,
                            TerminalIdentifier = "terminal-001"
                        }
                    ],
                    Environment = "IntegrationTest",
                    Enabled = true
                }
            ]
        };
        var service = CreateService(CashPayment(), repo, posIntegration, posServerOptions: options);

        await service.IssueOrReadAsync(Command(), CancellationToken.None);

        Assert.NotNull(posIntegration.LastFiscalContext);
        var fiscalContext = posIntegration.LastFiscalContext!;
        Assert.Equal(CashPayment().SiteId, fiscalContext.SiteId);
        Assert.Equal(SitePosServerId, fiscalContext.SitePosServerId);
        Assert.Equal(SitePosServerRef, fiscalContext.SitePosServerRef);

        var request = new PosServerFiscalDocumentRequestMapper().Map(fiscalContext);
        Assert.Equal(CashPayment().SiteId, request.SiteId);
        Assert.Equal(SitePosServerId, request.SitePosServerId);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_EndpointReferenceIsNotTreatedAsCanonicalPosUuid()
    {
        var repo = new InMemoryFiscalReferenceRepository();
        var posIntegration = new FakePosServerIntegration(repo, FiscalIssuancePosServerLiveIntegrationStatus.Applied);
        var service = CreateService(
            CashPayment(posServerId: SitePosServerRef),
            repo,
            posIntegration);

        var exception = await Assert.ThrowsAsync<TerminalCashFiscalIssuanceRejectedException>(
            () => service.IssueOrReadAsync(Command(), CancellationToken.None));

        Assert.Equal("SITE_POS_SERVER_ID_INVALID", exception.ErrorCode);
        Assert.Equal(0, repo.CreateCount);
        Assert.Equal(0, posIntegration.IssueCallCount);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_WrongCanonicalPosIdentity_FailsBeforeFiscalPreparation()
    {
        var repo = new InMemoryFiscalReferenceRepository();
        var posIntegration = new FakePosServerIntegration(repo, FiscalIssuancePosServerLiveIntegrationStatus.Applied);
        var service = CreateService(
            CashPayment(posServerId: Guid.NewGuid().ToString("D")),
            repo,
            posIntegration);

        var exception = await Assert.ThrowsAsync<TerminalCashFiscalIssuanceRejectedException>(
            () => service.IssueOrReadAsync(Command(), CancellationToken.None));

        Assert.Equal("SITE_POS_SERVER_IDENTITY_MISMATCH", exception.ErrorCode);
        Assert.Equal(0, repo.CreateCount);
        Assert.Equal(0, posIntegration.IssueCallCount);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_UsesCanonicalSiteBindingResolver()
    {
        var bindingResolver = new TrackingSitePosServerBindingResolver(
            SitePosServerBindingResolution.Success(new SitePosServerEndpointOptions
            {
                SiteId = CashPayment().SiteId,
                SitePosServerId = SitePosServerId,
                SitePosServerRef = SitePosServerRef,
                FiscalDocumentTypeCodeId = FiscalDocumentTypeCodeId,
                ChannelTerminals =
                [
                    new ChannelTerminalIdentityOptions
                    {
                        ChannelTerminalId = ChannelTerminalId,
                        TerminalIdentifier = "terminal-001"
                    }
                ],
                Environment = "IntegrationTest",
                Enabled = true
            }));
        var service = CreateService(CashPayment(), bindingResolver: bindingResolver);

        await service.IssueOrReadAsync(Command(), CancellationToken.None);

        Assert.Equal(1, bindingResolver.CallCount);
        Assert.Equal(CashPayment().SiteId, bindingResolver.LastRequest!.SiteId);
        Assert.Equal(SitePosServerId, bindingResolver.LastRequest.ExpectedSitePosServerId);
        Assert.Null(bindingResolver.LastRequest.ExpectedSitePosServerRef);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_AppliedStatutoryPayment_PopulatesPosServerDiscountReferencesAndPrivilegeDetails()
    {
        var repo = new InMemoryFiscalReferenceRepository();
        var posIntegration = new FakePosServerIntegration(repo, FiscalIssuancePosServerLiveIntegrationStatus.Applied);
        var service = CreateService(
            CashPayment(amountDueMinorUnits: 10_000),
            repo,
            posIntegration,
            new FakeStatutoryFiscalLinkageReader(TerminalCashStatutoryFiscalLinkageResult.Complete(StatutoryContext())));

        await service.IssueOrReadAsync(Command(), CancellationToken.None);

        var fiscalContext = posIntegration.LastFiscalContext!;
        Assert.Equal(10_000, fiscalContext.PayableBasis.PayableAmountMinorUnits);
        Assert.Equal(10_000, fiscalContext.Tenders.Single().AmountMinorUnits);
        Assert.Equal(10_000, fiscalContext.Totals.Single().AmountMinorUnits);
        var line = Assert.Single(fiscalContext.DocumentLines);
        Assert.Equal(1m, line.Quantity);
        Assert.Equal(12_500, line.UnitAmountMinorUnits);
        Assert.Equal(11_161, line.GrossAmountMinorUnits);
        Assert.Equal(2_232, line.DiscountAmountMinorUnits);
        Assert.Equal(1_071, line.TaxAmountMinorUnits);
        Assert.Equal(10_000, line.NetAmountMinorUnits);
        var tax = Assert.Single(fiscalContext.TaxDetails);
        Assert.Equal(8_929, tax.TaxableAmountMinorUnits);
        Assert.Equal(1_071, tax.TaxAmountMinorUnits);
        Assert.Equal("VAT_INCLUSIVE_NO_EXEMPTION", tax.TaxContext["basis"]);
        var discountReference = Assert.Single(fiscalContext.PayableBasis.DiscountReferences);
        Assert.Equal(StatutoryValidationId.ToString("D"), discountReference.DiscountValidationRef);
        Assert.Equal("approved", discountReference.Status);
        Assert.True(discountReference.AppliesStatutoryDiscountTreatment);
        Assert.Equal(StatutoryDecisionCommandId.ToString("D"), discountReference.StatutoryDiscountDecisionCommandRef);
        Assert.Equal("SENIOR_CITIZEN", discountReference.EntitlementType);
        Assert.Equal(OriginalTariffSnapshotId.ToString("D"), discountReference.OriginalTariffSnapshotRef);
        Assert.Equal(TariffSnapshotId.ToString("D"), discountReference.AppliedTariffSnapshotRef);
        Assert.Equal(12_500, discountReference.OriginalAmountMinorUnits);
        Assert.Equal(11_161, discountReference.VatExclusiveBasisAmountMinorUnits);
        Assert.Equal(2_232, discountReference.DiscountAmountMinorUnits);
        Assert.Equal(10_000, discountReference.FinalPayableAmountMinorUnits);

        var statutoryFacts = fiscalContext.AppliedStatutoryFiscalFacts;
        Assert.NotNull(statutoryFacts);
        Assert.Equal(StatutoryDecisionCommandId, statutoryFacts!.StatutoryDiscountDecisionCommandId);
        Assert.Equal(StatutoryValidationId, statutoryFacts.StatutoryRequestReference);
        Assert.Equal(StatutoryApplicationCommandId, statutoryFacts.StatutoryPayableBasisApplicationCommandId);
        Assert.Equal(StatutoryValidationId, statutoryFacts.StatutoryValidationId);
        Assert.Equal(ParkingSessionId, statutoryFacts.ParkingSessionId);
        Assert.Equal("SENIOR_CITIZEN", statutoryFacts.EntitlementType);
        Assert.Equal("STATUTORY_DISCOUNT_ONLY", statutoryFacts.BenefitClassification);
        Assert.Equal(OriginalTariffSnapshotId, statutoryFacts.OriginalTariffSnapshotId);
        Assert.Equal(TariffSnapshotId, statutoryFacts.AppliedTariffSnapshotId);
        Assert.Equal(12_500, statutoryFacts.OriginalAmountMinorUnits);
        Assert.Equal(11_161, statutoryFacts.VatExclusiveBasisAmountMinorUnits);
        Assert.Equal(1_071, statutoryFacts.VatAmountMinorUnits);
        Assert.Equal("VAT_INCLUSIVE_NO_EXEMPTION", statutoryFacts.VatTreatment);
        Assert.Equal(2_232, statutoryFacts.StatutoryDiscountAmountMinorUnits);
        Assert.Equal(10_000, statutoryFacts.FinalPayableAmountMinorUnits);
        Assert.Equal("ASSISTED_PAYMENT_TERMINAL", statutoryFacts.SourcePaymentChannel);
        Assert.Equal(TerminalCashTenderId, statutoryFacts.TerminalCashTenderId);

        var privilege = Assert.Single(fiscalContext.DiscountPrivilegeDetails);
        Assert.Null(privilege.DiscountPrivilegeTypeCodeId);
        Assert.Equal(11_161, privilege.BasisAmountMinorUnits);
        Assert.Equal(2_232, privilege.DiscountAmountMinorUnits);
        Assert.Equal(0, privilege.VatPrivilegeAmountMinorUnits);
        Assert.Equal("PHP", privilege.CurrencyCode);
        Assert.Null(privilege.BeneficiaryRef);
        Assert.Null(privilege.EvidenceRef);
        Assert.Equal(StatutoryValidationId.ToString("D"), privilege.ApprovalRef);
        Assert.Contains("statutoryDiscountDecisionCommandId", fiscalContext.ReferenceContext.Keys);
        Assert.DoesNotContain("reviewer", Serialize(fiscalContext), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("raw_id", Serialize(fiscalContext), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SC-***-1234", Serialize(fiscalContext), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_InvalidStatutoryLinkage_BlocksBeforeFiscalReferenceAndPosServerCall()
    {
        var repo = new InMemoryFiscalReferenceRepository();
        var posIntegration = new FakePosServerIntegration(repo, FiscalIssuancePosServerLiveIntegrationStatus.Applied);
        var service = CreateService(
            CashPayment(amountDueMinorUnits: 10_000),
            repo,
            posIntegration,
            new FakeStatutoryFiscalLinkageReader(
                TerminalCashStatutoryFiscalLinkageResult.TerminallyInconsistent("STATUTORY_FISCAL_LINKAGE_MISSING")));

        var ex = await Assert.ThrowsAsync<TerminalCashFiscalIssuanceRejectedException>(
            () => service.IssueOrReadAsync(Command(), CancellationToken.None));

        Assert.Equal("STATUTORY_FISCAL_LINKAGE_MISSING", ex.ErrorCode);
        Assert.Equal(0, repo.CreateCount);
        Assert.Equal(0, posIntegration.IssueCallCount);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_IncompleteAuthoritativeParkingContext_FailsBeforeFiscalPreparation()
    {
        var repo = new InMemoryFiscalReferenceRepository();
        var posIntegration = new FakePosServerIntegration(repo, FiscalIssuancePosServerLiveIntegrationStatus.Applied);
        var service = CreateService(
            CashPayment() with { TicketNumber = null },
            repo,
            posIntegration);

        var ex = await Assert.ThrowsAsync<TerminalCashFiscalIssuanceRejectedException>(
            () => service.IssueOrReadAsync(Command(), CancellationToken.None));

        Assert.Equal("TERMINAL_CASH_FISCAL_CONTEXT_INCOMPLETE", ex.ErrorCode);
        Assert.Equal(0, repo.CreateCount);
        Assert.Equal(0, posIntegration.IssueCallCount);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_UnconfirmedCashPayment_IsRejectedWithoutPaymentOrchestratorEvidence()
    {
        var service = CreateService(CashPayment(canonicalPaymentStatus: "PENDING"));

        var ex = await Assert.ThrowsAsync<TerminalCashFiscalIssuanceRejectedException>(
            () => service.IssueOrReadAsync(Command(), CancellationToken.None));

        Assert.Equal("TERMINAL_CASH_PAYMENT_NOT_CONFIRMED", ex.ErrorCode);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_MissingTerminalCashPayment_ReturnsNotFoundRejection()
    {
        var service = CreateService(cashPayment: null);

        var ex = await Assert.ThrowsAsync<TerminalCashFiscalIssuanceRejectedException>(
            () => service.IssueOrReadAsync(Command(), CancellationToken.None));

        Assert.True(ex.IsNotFound);
        Assert.Equal("TERMINAL_CASH_PAYMENT_NOT_FOUND", ex.ErrorCode);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_SameRequest_ReturnsExistingResultAndDoesNotCreateSecondPosDocument()
    {
        var repo = new InMemoryFiscalReferenceRepository();
        var posIntegration = new FakePosServerIntegration(repo, FiscalIssuancePosServerLiveIntegrationStatus.Applied);
        var service = CreateService(CashPayment(), repo, posIntegration);

        var first = await service.IssueOrReadAsync(Command(), CancellationToken.None);
        var second = await service.IssueOrReadAsync(Command(idempotencyKey: "terminal-cash-fiscal-second"), CancellationToken.None);

        Assert.Equal(first.FiscalIssuanceReferenceId, second.FiscalIssuanceReferenceId);
        Assert.Equal(first.PosFiscalDocumentId, second.PosFiscalDocumentId);
        Assert.Equal(1, repo.CreateCount);
        Assert.Equal(1, posIntegration.IssueCallCount);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_PosServerUnavailable_PreservesDurablePendingReference()
    {
        var repo = new InMemoryFiscalReferenceRepository();
        var posIntegration = new FakePosServerIntegration(repo, FiscalIssuancePosServerLiveIntegrationStatus.Disabled);
        var exitAuthorization = new FakeIssueExitAuthorizationUseCase();
        var acknowledgment = new FakeVendorPaymentAcknowledgmentWorkflow();
        var service = CreateService(
            CashPayment(),
            repo,
            posIntegration,
            exitAuthorization: exitAuthorization,
            acknowledgment: acknowledgment);

        var result = await service.IssueOrReadAsync(Command(), CancellationToken.None);

        Assert.Equal(FiscalIssuanceIntegrationState.PendingFiscalIssuance, result.FiscalIssuanceState);
        Assert.Equal("pos_server_fiscal_issuance_live_call_disabled", result.SafeErrorCode);
        Assert.False(result.PosServerCallAttempted);
        Assert.Equal(1, repo.CreateCount);
        Assert.Equal(0, exitAuthorization.CallCount);
        Assert.Equal(0, acknowledgment.CallCount);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_AcknowledgmentFailure_DoesNotRollbackIssuedAuthorization()
    {
        var exitAuthorization = new FakeIssueExitAuthorizationUseCase();
        var acknowledgment = new FakeVendorPaymentAcknowledgmentWorkflow(throwOnProcess: true);
        var service = CreateService(
            CashPayment(),
            exitAuthorization: exitAuthorization,
            acknowledgment: acknowledgment);

        var result = await service.IssueOrReadAsync(Command(), CancellationToken.None);

        Assert.True(result.ExitAuthorizationIssued);
        Assert.Equal(1, exitAuthorization.CallCount);
        Assert.Equal(1, acknowledgment.CallCount);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_Readback_ReturnsDurableReferenceAfterNewServiceScope()
    {
        var repo = new InMemoryFiscalReferenceRepository();
        var firstService = CreateService(
            CashPayment(),
            repo,
            new FakePosServerIntegration(repo, FiscalIssuancePosServerLiveIntegrationStatus.Applied));
        var issued = await firstService.IssueOrReadAsync(Command(), CancellationToken.None);

        var secondService = CreateService(
            CashPayment() with { ExitAuthorizationIssued = true },
            repo,
            new FakePosServerIntegration(repo, FiscalIssuancePosServerLiveIntegrationStatus.Applied));
        var readback = await secondService.GetByTerminalCashTenderIdAsync(
            TerminalCashTenderId,
            Guid.NewGuid(),
            CancellationToken.None);

        Assert.NotNull(readback);
        Assert.Equal(issued.FiscalIssuanceReferenceId, readback!.FiscalIssuanceReferenceId);
        Assert.Equal(FiscalIssuanceIntegrationState.FiscalIssuanceRecorded, readback.FiscalIssuanceState);
        Assert.True(readback.ExitAuthorizationIssued);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_ReadbackWithoutIssuedAuthorization_RemainsFailClosed()
    {
        var repo = new InMemoryFiscalReferenceRepository();
        var service = CreateService(
            CashPayment(),
            repo,
            new FakePosServerIntegration(repo, FiscalIssuancePosServerLiveIntegrationStatus.Applied));
        await service.IssueOrReadAsync(Command(), CancellationToken.None);

        var readbackService = CreateService(
            CashPayment() with { ExitAuthorizationIssued = false },
            repo,
            new FakePosServerIntegration(repo, FiscalIssuancePosServerLiveIntegrationStatus.Applied));
        var readback = await readbackService.GetByTerminalCashTenderIdAsync(
            TerminalCashTenderId,
            Guid.NewGuid(),
            CancellationToken.None);

        Assert.NotNull(readback);
        Assert.False(readback!.ExitAuthorizationIssued);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_ReadbackBeforeIssuance_ReturnsNull()
    {
        var service = CreateService(CashPayment());

        var readback = await service.GetByTerminalCashTenderIdAsync(
            TerminalCashTenderId,
            Guid.NewGuid(),
            CancellationToken.None);

        Assert.Null(readback);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_EndpointReadbackBeforeIssuance_ReturnsNotFound()
    {
        var fake = new FakeTerminalCashFiscalIssuanceService(readback: null);
        using var factory = CreateFactory(fake);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            $"/v1/terminal-cash-payments/references/{TerminalCashTenderId}/fiscal-issuance");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorResponse>();
        Assert.Equal("TERMINAL_CASH_FISCAL_ISSUANCE_NOT_FOUND", error!.ErrorCode);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_EndpointIssue_ReturnsFiscalReferenceAndDoesNotIssueExitOrGate()
    {
        var fake = new FakeTerminalCashFiscalIssuanceService(Result());
        using var factory = CreateFactory(fake);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/v1/terminal-cash-payments/references/{TerminalCashTenderId}/fiscal-issuance")
        {
            Content = JsonContent.Create(new TerminalCashFiscalIssuanceRequest())
        };
        request.Headers.Add("Idempotency-Key", "terminal-cash-fiscal-key");
        request.Headers.Add("X-Correlation-Id", Guid.NewGuid().ToString("D"));

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<TerminalCashFiscalIssuanceResponse>();
        Assert.Equal(FiscalIssuanceReferenceId, body!.FiscalIssuanceReferenceId);
        Assert.Equal("FISCAL_ISSUANCE_RECORDED", body.FiscalIssuanceState);
        Assert.False(body.ExitAuthorizationIssued);
        Assert.False(body.GateBehaviorTriggered);
        Assert.Equal(1, fake.IssueCallCount);
    }

    [Fact]
    public async Task TerminalCashFiscalIssuance_EndpointConflict_MapsSafeConflict()
    {
        var fake = new FakeTerminalCashFiscalIssuanceService(
            new TerminalCashFiscalIssuanceRejectedException(
                "TERMINAL_CASH_FISCAL_SEMANTIC_CONFLICT",
                "Terminal cash payment is already linked to a conflicting fiscal issuance request."));
        using var factory = CreateFactory(fake);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/v1/terminal-cash-payments/references/{TerminalCashTenderId}/fiscal-issuance")
        {
            Content = JsonContent.Create(new TerminalCashFiscalIssuanceRequest())
        };
        request.Headers.Add("Idempotency-Key", "terminal-cash-fiscal-key");
        request.Headers.Add("X-Correlation-Id", Guid.NewGuid().ToString("D"));

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorResponse>();
        Assert.Equal("TERMINAL_CASH_FISCAL_SEMANTIC_CONFLICT", error!.ErrorCode);
    }

    [Fact]
    public async Task TerminalCashFiscalRecovery_CanonicalAndLegacyRoutes_CallSameGuardedServiceMethod()
    {
        var fake = new FakeTerminalCashFiscalIssuanceService(
            recoveryResult: new TerminalCashFiscalConflictRecoveryResult(
                Guid.Parse("21000000-0000-4000-8000-000000000020"),
                "EXECUTED",
                RecoveryExecuted: true,
                IdempotentReadback: false,
                Result()));
        using var factory = CreateFactory(fake);
        using var client = factory.CreateClient();

        using var canonical = await SendRecoveryAsync(client, "configuration-failure");
        using var legacy = await SendRecoveryAsync(client, "reporting-period-conflict");

        Assert.Equal(HttpStatusCode.OK, canonical.StatusCode);
        Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
        Assert.Equal(2, fake.RecoveryCommands.Count);
        Assert.All(fake.RecoveryCommands, command =>
        {
            Assert.Equal(TerminalCashTenderId, command.TerminalCashTenderId);
            Assert.Equal("sales_invoice_header_profile_not_found", command.ReasonCode);
        });
    }

    [Fact]
    public async Task TerminalCashFiscalRecovery_ServiceRoute_CallsOnlyServiceRecoveryMethod()
    {
        var fake = new FakeTerminalCashFiscalIssuanceService(
            recoveryResult: new TerminalCashFiscalConflictRecoveryResult(
                Guid.NewGuid(), "EXECUTED", true, false, Result()));
        using var factory = CreateFactory(fake);
        using var client = factory.CreateClient();

        using var response = await SendRecoveryAsync(
            client,
            "service-failure",
            reasonCode: "persistence_write_failed");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(fake.RecoveryCommands);
        Assert.Single(fake.ServiceRecoveryCommands);
        Assert.Equal("persistence_write_failed", fake.ServiceRecoveryCommands[0].ReasonCode);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task TerminalCashFiscalRecovery_ServiceRoute_RequiresBothGovernanceHeaders(
        bool includeIdempotencyKey,
        bool includeCorrelationId)
    {
        var fake = new FakeTerminalCashFiscalIssuanceService(
            recoveryResult: new TerminalCashFiscalConflictRecoveryResult(
                Guid.NewGuid(), "EXECUTED", true, false, Result()));
        using var factory = CreateFactory(fake);
        using var client = factory.CreateClient();

        using var response = await SendRecoveryAsync(
            client,
            "service-failure",
            reasonCode: "persistence_write_failed",
            includeIdempotencyKey,
            includeCorrelationId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(fake.ServiceRecoveryCommands);
    }

    [Fact]
    public void TerminalCashFiscalRecovery_ServiceRoute_RequiresInternalServiceMtlsMetadata()
    {
        const string route =
            "/internal/v1/terminal-cash-fiscal-recovery/{terminalCashTenderId:guid}/service-failure";
        using var factory = new CustomWebApplicationFactory();

        var endpoint = factory.Services.GetRequiredService<EndpointDataSource>()
            .Endpoints
            .OfType<RouteEndpoint>()
            .Single(value => value.RoutePattern.RawText == route);

        Assert.NotNull(endpoint.Metadata.GetMetadata<InternalServiceEndpointMetadata>());
        Assert.Contains(HttpMethod.Post.Method, endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods);
    }

    private static ITerminalCashFiscalIssuanceService CreateService(
        TerminalCashPaymentReadback? cashPayment,
        InMemoryFiscalReferenceRepository? repo = null,
        FakePosServerIntegration? posIntegration = null,
        ITerminalCashStatutoryFiscalLinkageReader? statutoryFiscalLinkageReader = null,
        FiscalIssuancePosServerIntegrationOptions? posServerOptions = null,
        IIssueExitAuthorizationUseCase? exitAuthorization = null,
        IVendorPaymentAcknowledgmentWorkflow? acknowledgment = null,
        ISitePosServerBindingResolver? bindingResolver = null,
        IContinuityTariffProvenanceReader? continuityTariffProvenance = null,
        IPosServerFiscalDocumentClient? posServerClient = null)
    {
        repo ??= new InMemoryFiscalReferenceRepository();
        posServerOptions ??= new FiscalIssuancePosServerIntegrationOptions
        {
            RuntimeEnvironment = "IntegrationTest",
            Endpoints = cashPayment is null
                ? []
                :
                [
                    new SitePosServerEndpointOptions
                    {
                        SiteId = cashPayment.SiteId,
                        SitePosServerId = SitePosServerId,
                        SitePosServerRef = SitePosServerRef,
                        FiscalDocumentTypeCodeId = FiscalDocumentTypeCodeId,
                        ChannelTerminals =
                        [
                            new ChannelTerminalIdentityOptions
                            {
                                ChannelTerminalId = ChannelTerminalId,
                                TerminalIdentifier = "terminal-001"
                            }
                        ],
                        Environment = "IntegrationTest",
                        Enabled = true
                    }
                ]
        };
        return new TerminalCashFiscalIssuanceService(
            new FakeTerminalCashPaymentService(cashPayment),
            repo,
            new FiscalIssuanceOrchestrationService(repo),
            posIntegration ?? new FakePosServerIntegration(repo, FiscalIssuancePosServerLiveIntegrationStatus.Applied),
            statutoryFiscalLinkageReader ?? new FakeStatutoryFiscalLinkageReader(
                TerminalCashStatutoryFiscalLinkageResult.NotApplicable()),
            bindingResolver ?? new ConfiguredSitePosServerBindingResolver(posServerOptions),
            exitAuthorization ?? new FakeIssueExitAuthorizationUseCase(),
            NullLogger<TerminalCashFiscalIssuanceService>.Instance,
            posServerOptions,
            new PosServerFiscalDocumentRequestMapper(),
            new FiscalSemanticRequestHashCalculator(),
            posServerClient ?? new FakeBusinessDatePosClient(cashPayment),
            new FakeRecoveryAuditRepository(),
            new FakeRecoveryGuardRepository(),
            new FakeRecoveryLock(),
            acknowledgment ?? new FakeVendorPaymentAcknowledgmentWorkflow(),
            continuityTariffProvenance);
    }

    private static CustomWebApplicationFactory CreateFactory(ITerminalCashFiscalIssuanceService service) =>
        new CustomWebApplicationFactory()
            .WithServiceOverrides(services =>
            {
                services.RemoveAll<ITerminalCashFiscalIssuanceService>();
                services.AddSingleton(service);
            });

    private static Task<HttpResponseMessage> SendRecoveryAsync(
        HttpClient client,
        string routeSuffix,
        string reasonCode = "sales_invoice_header_profile_not_found",
        bool includeIdempotencyKey = true,
        bool includeCorrelationId = true)
    {
        var fiscalCorrelationId = Guid.Parse("21000000-0000-4000-8000-000000000098");
        var body = new InternalTerminalCashFiscalRecoveryRequest(
            FiscalIssuanceReferenceId,
            PaymentAttemptId,
            PaymentConfirmationId,
            ParkingSessionId,
            TariffSnapshotId,
            ExpectedAmountMinorUnits: 10_000,
            ExpectedCurrency: "PHP",
            ExpectedDeliveryRequestHash: "44136fa355b3678a1146ad16f7e8649e94fb4fc21fe77e8310c060f61caaff8a",
            ExpectedFiscalSemanticRequestHash: new string('a', 64),
            ExpectedUpstreamFinalityReference:
                $"terminal-cash-payment-confirmation:{PaymentConfirmationId:D}:sales_invoice",
            ExpectedTransactionCorrelationId: Guid.Parse("21000000-0000-4000-8000-000000000014"),
            ExpectedFiscalCorrelationId: fiscalCorrelationId,
            ActorServiceIdentityId: Guid.Parse("21000000-0000-4000-8000-000000000097"),
            ApprovalReference: "authorized-test-approval",
            ReasonCode: reasonCode,
            SafeJustification: "The governed Sales Invoice profile configuration is now ready.");
        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/internal/v1/terminal-cash-fiscal-recovery/{TerminalCashTenderId:D}/{routeSuffix}")
        {
            Content = JsonContent.Create(body)
        };
        if (includeIdempotencyKey)
        {
            request.Headers.Add("Idempotency-Key", $"terminal-cash-fiscal-{TerminalCashTenderId:N}");
        }

        if (includeCorrelationId)
        {
            request.Headers.Add("X-Correlation-Id", fiscalCorrelationId.ToString("D"));
        }
        return client.SendAsync(request);
    }

    private static TerminalCashFiscalIssuanceCommand Command(string idempotencyKey = "terminal-cash-fiscal-key") =>
        new(TerminalCashTenderId, idempotencyKey, Guid.Parse("21000000-0000-4000-8000-000000000099"));

    private static TerminalCashPaymentReadback CashPayment(
        string canonicalPaymentStatus = "CONFIRMED",
        long amountDueMinorUnits = 10_000,
        long? amountTenderedMinorUnits = null,
        long? changeDueMinorUnits = null,
        string? posServerId = null,
        DateTimeOffset? confirmedAt = null) =>
        new(
            TerminalCashPaymentCommandId: Guid.Parse("21000000-0000-4000-8000-000000000010"),
            TerminalCashTenderId: TerminalCashTenderId,
            PaymentAttemptId: PaymentAttemptId,
            CashCustodySessionId: Guid.Parse("21000000-0000-4000-8000-000000000011"),
            ParkingSessionId: ParkingSessionId,
            TariffSnapshotId: TariffSnapshotId,
            TerminalId: "terminal-001",
            SiteId: Guid.Parse("21000000-0000-4000-8000-000000000012"),
            SiteGroupId: Guid.Parse("21000000-0000-4000-8000-000000000013"),
            PosServerId: posServerId ?? SitePosServerId.ToString("D"),
            CashierId: CashierUserId.ToString("D"),
            CashierShiftId: "shift-001",
            Currency: "PHP",
            AmountDueMinorUnits: amountDueMinorUnits,
            AmountTenderedMinorUnits: amountTenderedMinorUnits ?? amountDueMinorUnits,
            ChangeDueMinorUnits: changeDueMinorUnits ?? 0,
            CanonicalPaymentStatus: canonicalPaymentStatus,
            PaymentConfirmationId: PaymentConfirmationId,
            ResultClassification: "CREATED",
            IdempotencyScope: "terminal-cash-payment:test",
            SemanticHashSourceVersion: "terminal-cash-payment:sha256:v1",
            CreatedAt: DateTimeOffset.UtcNow.AddMinutes(-2),
            ConfirmedAt: confirmedAt ?? DateTimeOffset.UtcNow.AddMinutes(-1),
            LastUpdatedAt: DateTimeOffset.UtcNow,
            CorrelationId: Guid.Parse("21000000-0000-4000-8000-000000000014"),
            FiscalStatus: "NOT_STARTED_IN_THIS_SLICE")
        {
            CashReceivedAt = CashReceivedAt,
            SiteName = "PITX Level 3",
            TicketNumber = "1474119573105",
            PlateNumber = "ABC1105",
            EntryTime = EntryTime,
            CashierDisplayName = "Juan Dela Cruz"
        };

    private sealed class FakeBusinessDatePosClient : IPosServerFiscalDocumentClient
    {
        private readonly PosServerFiscalBusinessDateResolutionResult? _configured;
        private readonly TerminalCashPaymentReadback? _cashPayment;

        public FakeBusinessDatePosClient(TerminalCashPaymentReadback? cashPayment)
        {
            _cashPayment = cashPayment;
        }

        public FakeBusinessDatePosClient(PosServerFiscalBusinessDateResolutionResult configured)
        {
            _configured = configured;
        }

        public PosServerFiscalBusinessDateResolutionRequest? LastRequest { get; private set; }

        public Task<PosServerFiscalBusinessDateResolutionResult> ResolveFiscalBusinessDateAsync(
            PosServerFiscalBusinessDateResolutionRequest request,
            CancellationToken cancellationToken)
        {
            LastRequest = request;
            if (_configured is not null)
            {
                return Task.FromResult(_configured);
            }

            var eventAt = _cashPayment?.ConfirmedAt ?? request.FiscalEventAt;
            var date = DateOnly.FromDateTime(eventAt.UtcDateTime);
            var start = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            return Task.FromResult(new PosServerFiscalBusinessDateResolutionResult(
                true,
                200,
                "fiscal_business_date_resolved",
                "resolved",
                date,
                start,
                start.AddDays(1),
                "UTC",
                TimeOnly.MinValue,
                false,
                null,
                null));
        }

        public Task<PosServerFiscalDocumentCreateResult> CreateFiscalDocumentAsync(
            PosServerFiscalDocumentCreateRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PosServerFiscalDocumentReadResult> GetFiscalDocumentAsync(
            Guid fiscalDocumentId,
            PosServerRoutingContext routingContext,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PosServerFiscalDocumentPresentationReadResult> GetFiscalDocumentPresentationAsync(
            Guid fiscalDocumentId,
            Guid? correlationId,
            PosServerRoutingContext routingContext,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PosServerFiscalDocumentVoidResult> VoidFiscalDocumentAsync(
            Guid fiscalDocumentId,
            PosServerFiscalDocumentVoidRequest request,
            PosServerRoutingContext routingContext,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static TerminalCashStatutoryFiscalLinkageContext StatutoryContext(
        string entitlementType = "SENIOR_CITIZEN",
        bool includeBeneficiaryIdentity = false,
        string beneficiaryFullName = "Synthetic Beneficiary") =>
        new(
            StatutoryDecisionCommandId,
            StatutoryApplicationCommandId,
            StatutoryValidationId,
            StatutoryApplicationId,
            ParkingSessionId,
            Guid.Parse("21000000-0000-4000-8000-000000000012"),
            Guid.Parse("21000000-0000-4000-8000-000000000013"),
            OriginalTariffSnapshotId,
            TariffSnapshotId,
            AppliedPolicyReferenceId,
            "LOCAL_ORDINANCE",
            entitlementType,
            "ASSISTED_PAYMENT_TERMINAL",
            OriginalAmountMinorUnits: 12_500,
            VatExclusiveBasisAmountMinorUnits: 11_161,
            VatAmountMinorUnits: 1_339,
            VatTreatment: "VAT_EXCLUSIVE",
            StatutoryDiscountAmountMinorUnits: 2_232,
            FinalPayableAmountMinorUnits: 10_000,
            Currency: "PHP",
            DecisionTimestamp: DateTimeOffset.Parse("2026-07-28T01:20:00Z"),
            AppliedAt: DateTimeOffset.Parse("2026-07-28T01:21:00Z"),
            IdControlReference: "SC-1234",
            BeneficiaryIdentity: includeBeneficiaryIdentity
                ? FinalizedBeneficiaryIdentity(entitlementType, beneficiaryFullName)
                : null);

    private static StatutoryBeneficiaryIdentityRecord FinalizedBeneficiaryIdentity(
        string entitlementType,
        string beneficiaryFullName)
    {
        var capturedAt = DateTimeOffset.Parse("2026-07-28T01:18:00Z");
        return new StatutoryBeneficiaryIdentityRecord(
            StatutoryDecisionCommandId,
            CashPayment().SiteId,
            entitlementType,
            beneficiaryFullName,
            entitlementType == "PWD" ? "PWD_ID" : "SENIOR_CITIZEN_ID",
            "TEST-0001",
            BeneficiaryTin: "000-000-000-000",
            CapturedByActorRef: CashierUserId,
            CapturedByChannel: StatutoryBeneficiaryIdentityCaptureChannels.OperatorConsole,
            CapturedAt: capturedAt,
            LastUpdatedByActorRef: CashierUserId,
            LastUpdatedByChannel: StatutoryBeneficiaryIdentityCaptureChannels.OperatorConsole,
            LastUpdatedAt: capturedAt,
            ReviewedByActorRef: CashierUserId,
            ReviewedAt: capturedAt.AddMinutes(1),
            ApprovalDecisionReference: "APPROVE",
            CorrelationReference: Guid.Parse("21000000-0000-4000-8000-000000000014"),
            IsFinal: true);
    }

    private static FiscalInvoiceCustomerInformationSnapshot InvoiceCustomerInformation() =>
        new(
            "Darwin Pasco",
            "123 Dona Juana Townhomes, Pasig City",
            "171459612",
            "Pro Parking Inc",
            1,
            DateTimeOffset.Parse("2026-09-28T06:30:00Z", CultureInfo.InvariantCulture));

    private static CentralPmsFiscalDocumentMappingContext InvokeBuildFiscalContext(
        TerminalCashPaymentReadback cashPayment,
        FiscalIssuanceReferenceRecord reference)
    {
        var method = typeof(TerminalCashFiscalIssuanceService).GetMethod(
            "BuildFiscalContext",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(method);
        return Assert.IsType<CentralPmsFiscalDocumentMappingContext>(
            method.Invoke(null,
            [
                cashPayment,
                reference,
                null,
                new ChannelTerminalIdentity(ChannelTerminalId, cashPayment.TerminalId),
                DateOnly.FromDateTime(cashPayment.ConfirmedAt.UtcDateTime)
            ]));
    }

    private static string Serialize(object value) =>
        System.Text.Json.JsonSerializer.Serialize(value);

    private static TerminalCashFiscalIssuanceResult Result() =>
        new(
            TerminalCashTenderId,
            PaymentAttemptId,
            PaymentConfirmationId,
            FiscalIssuanceReferenceId,
            FiscalIssuanceIntegrationState.FiscalIssuanceRecorded,
            FiscalIssuanceResultClassification.NewlyCreated,
            PosFiscalDocumentId: PosFiscalDocumentId,
            FiscalDocumentNumber: "SI-000001",
            FiscalNumberAssignedAt: DateTimeOffset.UtcNow,
            SemanticHashSourceVersion: FiscalSemanticRequestHashCalculator.CurrentHashSourceVersion,
            CreatedAt: DateTimeOffset.UtcNow.AddMinutes(-1),
            UpdatedAt: DateTimeOffset.UtcNow,
            CorrelationId: Guid.NewGuid(),
            SafeErrorCode: null,
            SafeErrorPosture: null,
            PosServerCallAttempted: true,
            ExitAuthorizationIssued: false,
            GateBehaviorTriggered: false);

    private sealed class FakeTerminalCashPaymentService : ITerminalCashPaymentService
    {
        private readonly TerminalCashPaymentReadback? _cashPayment;

        public FakeTerminalCashPaymentService(TerminalCashPaymentReadback? cashPayment)
        {
            _cashPayment = cashPayment;
        }

        public Task<TerminalCashPaymentResult> CreateOrReadAsync(
            TerminalCashPaymentCommand command,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Terminal cash payment creation is not used by fiscal issuance tests.");

        public Task<TerminalCashPaymentReadback?> GetByTerminalCashTenderIdAsync(
            Guid terminalCashTenderId,
            CancellationToken cancellationToken) =>
            Task.FromResult(_cashPayment?.TerminalCashTenderId == terminalCashTenderId ? _cashPayment : null);
    }

    private sealed class FakeStatutoryFiscalLinkageReader : ITerminalCashStatutoryFiscalLinkageReader
    {
        private readonly TerminalCashStatutoryFiscalLinkageResult _result;

        public FakeStatutoryFiscalLinkageReader(TerminalCashStatutoryFiscalLinkageResult result)
        {
            _result = result;
        }

        public Task<TerminalCashStatutoryFiscalLinkageResult> ReadByAppliedTariffSnapshotAsync(
            TerminalCashPaymentReadback cashPayment,
            CancellationToken cancellationToken) =>
            Task.FromResult(_result);
    }

    private sealed class FakeIssueExitAuthorizationUseCase : IIssueExitAuthorizationUseCase
    {
        public int CallCount { get; private set; }

        public IssueExitAuthorizationCommand? LastCommand { get; private set; }

        public Task<IssueExitAuthorizationResult> ExecuteAsync(
            IssueExitAuthorizationCommand command,
            CancellationToken cancellationToken)
        {
            CallCount++;
            LastCommand = command;
            var issuedAt = DateTimeOffset.UtcNow;
            var authority = command.CompletionAuthority;
            return Task.FromResult(new IssueExitAuthorizationResult(
                ExitAuthorizationId: Guid.Parse("21000000-0000-4000-8000-000000000023"),
                ParkingSessionId: command.ParkingSessionId,
                TariffSnapshotId: authority?.TariffSnapshotId ?? Guid.NewGuid(),
                CompletionBasis: command.CompletionBasis,
                CompletionAuthorityReferenceId: authority?.DurableSourceReferenceId ??
                    command.PaymentAttemptId ?? Guid.NewGuid(),
                PaymentAttemptId: command.PaymentAttemptId,
                PaymentConfirmationId: authority?.PaymentConfirmationId,
                AuthorizationToken: "test-authorization-token",
                AuthorizationStatus: "ISSUED",
                IssuedAt: issuedAt,
                ExpirationTimestamp: issuedAt.AddMinutes(15)));
        }
    }

    private sealed class AlwaysContinuityTariffProvenanceReader : IContinuityTariffProvenanceReader
    {
        public Task<bool> IsContinuityTariffAsync(
            Guid parkingSessionId,
            Guid? tariffSnapshotId,
            Guid? paymentAttemptId,
            CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class FakeVendorPaymentAcknowledgmentWorkflow : IVendorPaymentAcknowledgmentWorkflow
    {
        private readonly bool _throwOnProcess;

        public FakeVendorPaymentAcknowledgmentWorkflow(bool throwOnProcess = false)
        {
            _throwOnProcess = throwOnProcess;
        }

        public int CallCount { get; private set; }

        public VendorPaymentAcknowledgmentWorkflowCommand? LastCommand { get; private set; }

        public Task ProcessAsync(
            VendorPaymentAcknowledgmentWorkflowCommand command,
            CancellationToken cancellationToken)
        {
            CallCount++;
            LastCommand = command;
            if (_throwOnProcess)
            {
                throw new InvalidOperationException("Simulated acknowledgment outage.");
            }

            return Task.CompletedTask;
        }
    }

    private sealed class FakePosServerIntegration : IFiscalIssuancePosServerLiveIntegrationService
    {
        private readonly InMemoryFiscalReferenceRepository _repo;
        private readonly FiscalIssuancePosServerLiveIntegrationStatus _status;

        public FakePosServerIntegration(
            InMemoryFiscalReferenceRepository repo,
            FiscalIssuancePosServerLiveIntegrationStatus status)
        {
            _repo = repo;
            _status = status;
        }

        public int IssueCallCount { get; private set; }

        public CentralPmsFiscalDocumentMappingContext? LastFiscalContext { get; private set; }

        public Task<FiscalIssuancePosServerLiveIntegrationResult> TryIssueFiscalDocumentViaPosServerAsync(
            Guid fiscalIssuanceReferenceId,
            CentralPmsFiscalDocumentMappingContext fiscalContext,
            PosServerCreateResultRecordingContext recordingContext,
            CancellationToken cancellationToken)
        {
            IssueCallCount++;
            LastFiscalContext = fiscalContext;

            if (_status == FiscalIssuancePosServerLiveIntegrationStatus.Disabled)
            {
                return Task.FromResult(FiscalIssuancePosServerLiveIntegrationResult.Disabled());
            }

            var result = new PosServerFiscalDocumentCreateResult(
                PosServerFiscalDocumentOutcome.Accepted,
                Succeeded: true,
                HttpStatusCode: 201,
                Code: "fiscal_document_created",
                Message: "Fiscal document created.",
                FiscalDocumentId: PosFiscalDocumentId,
                ResultClassification: FiscalIssuanceResultClassification.NewlyCreated,
                FiscalIssuanceEvidenceStatus: FiscalIssuanceEvidenceStatus.FiscalDocumentNumberAssigned,
                FiscalNumberAssignmentState: FiscalNumberAssignmentState.Assigned,
                FiscalIdentityId: Guid.Parse("21000000-0000-4000-8000-000000000020"),
                FiscalDocumentStatusCodeId: Guid.Parse("21000000-0000-4000-8000-000000000021"),
                FiscalSequencePolicyId: Guid.Parse("21000000-0000-4000-8000-000000000022"),
                FiscalSequenceValue: 1,
                FiscalDocumentNumber: "SI-000001",
                FiscalSeries: "SI",
                FiscalNumberPrefixText: "SI-",
                FiscalNumberSuffixText: null,
                FiscalNumberAssignedAt: DateTimeOffset.UtcNow,
                FiscalNumberAssignedByRef: "pos-server",
                ErrorPosture: null);
            var reference = _repo.MarkRecorded(fiscalIssuanceReferenceId, recordingContext, result);
            return Task.FromResult(FiscalIssuancePosServerLiveIntegrationResult.Applied(
                new PosServerFiscalDocumentRequestMapper().Map(fiscalContext),
                result,
                reference));
        }

        public Task<FiscalIssuancePosServerDiagnosticResult> RunPosServerFiscalIssuanceDiagnosticAsync(
            Guid fiscalIssuanceReferenceId,
            CentralPmsFiscalDocumentMappingContext fiscalContext,
            PosServerCreateResultRecordingContext recordingContext,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Diagnostics are not used by terminal cash fiscal issuance tests.");
    }

    private sealed class FakeTerminalCashFiscalIssuanceService : ITerminalCashFiscalIssuanceService
    {
        private readonly TerminalCashFiscalIssuanceResult? _result;
        private readonly TerminalCashFiscalIssuanceRejectedException? _rejection;
        private readonly TerminalCashFiscalIssuanceResult? _readback;
        private readonly TerminalCashFiscalConflictRecoveryResult? _recoveryResult;

        public FakeTerminalCashFiscalIssuanceService(
            TerminalCashFiscalIssuanceResult? result = null,
            TerminalCashFiscalIssuanceResult? readback = null,
            TerminalCashFiscalConflictRecoveryResult? recoveryResult = null)
        {
            _result = result;
            _readback = readback ?? result;
            _recoveryResult = recoveryResult;
        }

        public FakeTerminalCashFiscalIssuanceService(TerminalCashFiscalIssuanceRejectedException rejection)
        {
            _rejection = rejection;
        }

        public int IssueCallCount { get; private set; }

        public List<TerminalCashFiscalConflictRecoveryCommand> RecoveryCommands { get; } = [];

        public List<TerminalCashFiscalConflictRecoveryCommand> ServiceRecoveryCommands { get; } = [];

        public List<TerminalCashFiscalConflictRecoveryCommand> BusinessDateRecoveryCommands { get; } = [];

        public Task<TerminalCashFiscalIssuanceResult> IssueOrReadAsync(
            TerminalCashFiscalIssuanceCommand command,
            CancellationToken cancellationToken)
        {
            IssueCallCount++;
            if (_rejection is not null)
            {
                throw _rejection;
            }

            return Task.FromResult(_result!);
        }

        public Task<TerminalCashFiscalIssuanceResult?> GetByTerminalCashTenderIdAsync(
            Guid terminalCashTenderId,
            Guid? correlationId,
            CancellationToken cancellationToken) =>
            Task.FromResult(_readback);

        public Task<TerminalCashFiscalConflictRecoveryResult> RecoverConfigurationFailureAsync(
            TerminalCashFiscalConflictRecoveryCommand command,
            CancellationToken cancellationToken)
        {
            RecoveryCommands.Add(command);
            return Task.FromResult(_recoveryResult ?? throw new NotSupportedException(
                "Recovery result was not configured for this endpoint test."));
        }

        public Task<TerminalCashFiscalConflictRecoveryResult> RecoverServiceFailureAsync(
            TerminalCashFiscalConflictRecoveryCommand command,
            CancellationToken cancellationToken)
        {
            ServiceRecoveryCommands.Add(command);
            return Task.FromResult(_recoveryResult ?? throw new NotSupportedException(
                "Recovery result was not configured for this endpoint test."));
        }

        public Task<TerminalCashFiscalConflictRecoveryResult> RecoverBusinessDateFailureAsync(
            TerminalCashFiscalConflictRecoveryCommand command,
            CancellationToken cancellationToken)
        {
            BusinessDateRecoveryCommands.Add(command);
            return Task.FromResult(_recoveryResult ?? throw new NotSupportedException(
                "Recovery result was not configured for this endpoint test."));
        }
    }

    private sealed class TrackingSitePosServerBindingResolver : ISitePosServerBindingResolver
    {
        private readonly SitePosServerBindingResolution _resolution;

        public TrackingSitePosServerBindingResolver(SitePosServerBindingResolution resolution)
        {
            _resolution = resolution;
        }

        public int CallCount { get; private set; }

        public SitePosServerBindingRequest? LastRequest { get; private set; }

        public SitePosServerBindingResolution Resolve(SitePosServerBindingRequest request)
        {
            CallCount++;
            LastRequest = request;
            return _resolution;
        }
    }

    private sealed class FakeRecoveryAuditRepository : IFiscalExceptionControlledRetryExecutionAuditRepository
    {
        public Task<FiscalExceptionControlledRetryExecutionAttemptRecord> RecordAsync(
            FiscalExceptionControlledRetryExecutionAttemptWrite attempt,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Recovery auditing is not used by ordinary issuance tests.");
    }

    private sealed class FakeRecoveryGuardRepository : ITerminalCashFiscalConflictRecoveryGuardRepository
    {
        public Task<TerminalCashFiscalConflictRecoveryFacts?> ReadAsync(
            Guid paymentAttemptId,
            Guid paymentConfirmationId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Recovery guards are not used by ordinary issuance tests.");
    }

    private sealed class FakeRecoveryLock : ITerminalCashFiscalConflictRecoveryLock
    {
        public Task<IAsyncDisposable?> TryAcquireAsync(
            Guid fiscalIssuanceReferenceId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Recovery locking is not used by ordinary issuance tests.");
    }

    private sealed class InMemoryFiscalReferenceRepository(
        FiscalInvoiceCustomerInformationSnapshot? customerInformationForNewReferences = null)
        : IFiscalIssuanceReferenceRepository
    {
        private readonly List<FiscalIssuanceReferenceRecord> _records = [];

        public int CreateCount { get; private set; }

        public FiscalInvoiceCustomerInformationSnapshot? CustomerInformationForNewReferences { get; set; } =
            customerInformationForNewReferences;

        public Task<FiscalIssuanceReferenceRecord> CreateAsync(
            CreateFiscalIssuanceReferenceRequest request,
            CancellationToken cancellationToken)
        {
            CreateCount++;
            var now = DateTimeOffset.UtcNow;
            var record = new FiscalIssuanceReferenceRecord(
                FiscalIssuanceReferenceId,
                request.PaymentConfirmationId,
                request.PaymentAttemptId,
                request.ParkingSessionId,
                request.TariffSnapshotId,
                request.SiteId,
                request.SitePosServerId,
                request.SitePosServerRef,
                request.PayableBasisRef,
                request.UpstreamFinalityReference,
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
                FiscalNumberAssignmentState.NotAssigned,
                FiscalIssuanceIntegrationState.PendingFiscalIssuance,
                LatestExceptionReason: null,
                LatestErrorCode: null,
                LatestErrorPosture: null,
                request.CorrelationId,
                PosServerResponseTimestamp: null,
                FirstRecordedAt: now,
                LastUpdatedAt: now,
                RecordedByServiceIdentityId: null,
                request.FiscalDocumentTypeCodeId,
                request.FiscalDocumentTypeCodeKey)
            {
                InvoiceCustomerInformationSnapshot = CustomerInformationForNewReferences
                    ?? CreateBeneficiaryCustomerSnapshot(request.DefaultInvoiceCustomerName, now)
            };
            _records.Add(record);
            return Task.FromResult(record);
        }

        private static FiscalInvoiceCustomerInformationSnapshot? CreateBeneficiaryCustomerSnapshot(
            string? customerName,
            DateTimeOffset capturedAt) => string.IsNullOrWhiteSpace(customerName)
                ? null
                : new FiscalInvoiceCustomerInformationSnapshot(
                    customerName.Trim(),
                    null,
                    null,
                    null,
                    null,
                    capturedAt);

        public FiscalIssuanceReferenceRecord MarkRecorded(
            Guid fiscalIssuanceReferenceId,
            PosServerCreateResultRecordingContext context,
            PosServerFiscalDocumentCreateResult result)
        {
            var index = _records.FindIndex(record => record.FiscalIssuanceReferenceId == fiscalIssuanceReferenceId);
            var current = _records[index];
            var updated = current with
            {
                PosServerFiscalDocumentId = result.FiscalDocumentId,
                FiscalIdentityId = result.FiscalIdentityId,
                FiscalSequencePolicyId = result.FiscalSequencePolicyId,
                FiscalSequenceValue = result.FiscalSequenceValue,
                FiscalDocumentNumber = result.FiscalDocumentNumber,
                FiscalSeries = result.FiscalSeries,
                FiscalNumberPrefixText = result.FiscalNumberPrefixText,
                FiscalNumberSuffixText = result.FiscalNumberSuffixText,
                FiscalNumberAssignedAt = result.FiscalNumberAssignedAt,
                FiscalNumberAssignedByRef = result.FiscalNumberAssignedByRef,
                FiscalDocumentStatusCodeId = result.FiscalDocumentStatusCodeId,
                ResultClassification = result.ResultClassification,
                FiscalIssuanceEvidenceStatus = result.FiscalIssuanceEvidenceStatus,
                FiscalNumberAssignmentState = result.FiscalNumberAssignmentState ?? FiscalNumberAssignmentState.NotAssigned,
                FiscalIssuanceState = FiscalIssuanceIntegrationState.FiscalIssuanceRecorded,
                CorrelationId = context.CorrelationId,
                PosServerResponseTimestamp = context.PosServerResponseTimestamp,
                LastUpdatedAt = DateTimeOffset.UtcNow,
                SemanticRequestHashStatus = FiscalSemanticRequestHashSourceStatus.Available,
                SemanticRequestHashSourceVersion = FiscalSemanticRequestHashCalculator.CurrentHashSourceVersion
            };
            _records[index] = updated;
            return updated;
        }

        public Task<FiscalIssuanceReferenceRecord> UpdateStateAsync(
            Guid fiscalIssuanceReferenceId,
            FiscalIssuanceStateTransitionRequest request,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<FiscalIssuanceReferenceRecord> RecordSemanticRequestHashAsync(
            Guid fiscalIssuanceReferenceId,
            FiscalSemanticRequestHashResult semanticRequestHash,
            Guid? serviceIdentityId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<FiscalIssuanceReferenceRecord?> FindByFiscalIssuanceReferenceIdAsync(
            Guid fiscalIssuanceReferenceId,
            CancellationToken cancellationToken) =>
            Task.FromResult(_records.SingleOrDefault(record => record.FiscalIssuanceReferenceId == fiscalIssuanceReferenceId));

        public Task<FiscalIssuanceReferenceRecord?> FindByPaymentConfirmationIdAsync(
            Guid paymentConfirmationId,
            CancellationToken cancellationToken) =>
            Task.FromResult(_records.SingleOrDefault(record => record.PaymentConfirmationId == paymentConfirmationId));

        public Task<FiscalIssuanceReferenceRecord?> FindLatestByPaymentAttemptIdAsync(
            Guid paymentAttemptId,
            CancellationToken cancellationToken) =>
            Task.FromResult(_records.LastOrDefault(record => record.PaymentAttemptId == paymentAttemptId));

        public Task<FiscalIssuanceReferenceRecord?> FindByUpstreamFinalityReferenceAsync(
            string upstreamFinalityReference,
            Guid? sitePosServerId,
            Guid? fiscalDocumentTypeCodeId,
            CancellationToken cancellationToken) =>
            Task.FromResult(_records.SingleOrDefault(record =>
                string.Equals(record.UpstreamFinalityReference, upstreamFinalityReference, StringComparison.Ordinal)));

        public Task<FiscalIssuanceReferenceRecord?> FindByPosServerFiscalDocumentIdAsync(
            Guid posServerFiscalDocumentId,
            CancellationToken cancellationToken) =>
            Task.FromResult(_records.SingleOrDefault(record => record.PosServerFiscalDocumentId == posServerFiscalDocumentId));

        public Task<IReadOnlyList<FiscalIssuanceReferenceRecord>> FindByFiscalDocumentNumberAsync(
            string fiscalDocumentNumber,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<FiscalIssuanceReferenceRecord>>(
                _records.Where(record => record.FiscalDocumentNumber == fiscalDocumentNumber).ToArray());
    }
}
