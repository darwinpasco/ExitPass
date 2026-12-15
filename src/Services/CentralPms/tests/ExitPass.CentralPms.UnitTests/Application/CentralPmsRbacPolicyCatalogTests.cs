using ExitPass.CentralPms.Application.Security;
using FluentAssertions;
using Xunit;

namespace ExitPass.CentralPms.UnitTests.Application;

/// <summary>
/// Unit tests for Central PMS RBAC policy mapping.
/// </summary>
public sealed class CentralPmsRbacPolicyCatalogTests
{
    [Theory]
    [InlineData("ReconciliationViewer", "reconciliation.view")]
    [InlineData("ReconciliationReviewer", "reconciliation.review")]
    [InlineData("ReconciliationApprover", "reconciliation.approve")]
    [InlineData("MopsTransactionImporter", "mops.import")]
    [InlineData("EventOutboxDispatcher", "event.outbox.dispatch")]
    [InlineData("EventRecoveryViewer", "event.recovery.view")]
    [InlineData("EventDeadLetterReplayer", "event.dead-letter.replay")]
    [InlineData("EventCheckpointViewer", "event.checkpoint.view")]
    [InlineData("EventCheckpointOperator", "event.checkpoint.operate")]
    [InlineData("VendorPaymentAcknowledgmentViewer", "reconciliation.view")]
    [InlineData("FiscalIssuanceStatusRead", "fiscal-issuance.status.read")]
    [InlineData("FiscalVoidActionAuditReview", "fiscal-issuance.void.audit.read")]
    [InlineData("VendorSessionProjectionHealthViewer", "projection-health.view")]
    [InlineData("ManagementPlatformIdentityRbacInventoryRead", "management-platform.identity-rbac.inventory.read")]
    [InlineData("ManagementPlatformPaymentReconciliationSummaryRead", "reconciliation.view")]
    [InlineData("ManagementPlatformFiscalExceptionSummaryRead", "sales-invoice-report.view")]
    [InlineData("ManagementPlatformPitxSubmissionReportRead", "pitx-submission-report.view")]
    [InlineData("ManagementPlatformStatutoryBenefitReviewList", "statutory-discounts.review.queue.read")]
    [InlineData("ManagementPlatformStatutoryBenefitReviewDetail", "statutory-discounts.review.detail.read")]
    [InlineData("ManagementPlatformStatutoryBenefitReviewEvidence", "statutory-discounts.evidence.review.view")]
    [InlineData("ManagementPlatformStatutoryBenefitReviewDecision", "statutory-discounts.decision.approve")]
    [InlineData("ManagementPlatformStatutoryBenefitReviewDecision", "statutory-discounts.decision.reject")]
    [InlineData("OperatorConsoleStatutoryDiscountSessionLookup", "statutory-discounts.session.lookup")]
    [InlineData("OperatorConsoleStatutoryDiscountDraftView", "statutory-discounts.draft.view")]
    [InlineData("OperatorConsoleStatutoryDiscountDraftCreate", "statutory-discounts.draft.create")]
    [InlineData("OperatorConsoleStatutoryDiscountEvidenceView", "statutory-discounts.evidence.view")]
    [InlineData("OperatorConsoleStatutoryDiscountEvidenceCapture", "statutory-discounts.evidence.capture")]
    [InlineData("OperatorConsoleStatutoryDiscountDecisionReview", "statutory-discounts.decision.review")]
    [InlineData("OperatorConsoleStatutoryDiscountReviewQueueRead", "statutory-discounts.review.queue.read")]
    [InlineData("OperatorConsoleStatutoryDiscountReviewDetailRead", "statutory-discounts.review.detail.read")]
    [InlineData("OperatorConsoleStatutoryDiscountDecisionMutate", "statutory-discounts.decision.approve")]
    [InlineData("OperatorConsoleStatutoryDiscountDecisionMutate", "statutory-discounts.decision.reject")]
    [InlineData("OperatorConsoleStatutoryDiscountDecisionApprove", "statutory-discounts.decision.approve")]
    [InlineData("OperatorConsoleStatutoryDiscountDecisionReject", "statutory-discounts.decision.reject")]
    [InlineData("OperatorConsoleStatutoryDiscountPolicyResolve", "statutory-discounts.policy.resolve")]
    [InlineData("OperatorConsoleStatutoryDiscountAuditRead", "statutory-discounts.audit.read")]
    [InlineData("WebPayStatutoryDiscountPendingLifecycleRediscover", "statutory-discounts.pending-lifecycle.rediscover.webpay")]
    [InlineData("WebPayStatutoryEvidenceCapture", "statutory-discounts.evidence.capture.webpay")]
    [InlineData("AptStatutoryEvidenceCapture", "statutory-discounts.evidence.capture.assisted-payment-terminal")]
    [InlineData("AptStatutoryOrdinanceAvailabilityRead", "statutory-discounts.ordinance-availability.read.apt")]
    [InlineData("ShiftManagementView", "shift-management.view")]
    [InlineData("ShiftManagementManage", "shift-management.manage")]
    [InlineData("SalesInvoiceCustomerInformationRead", "sales-invoice-customer-information.read")]
    [InlineData("SalesInvoiceCustomerInformationManage", "sales-invoice-customer-information.manage")]
    [InlineData("CentralPmsStatutoryEvidenceCaptureMetadata", "statutory-discounts.evidence.capture")]
    [InlineData("CentralPmsStatutoryEvidenceViewMetadata", "statutory-discounts.evidence.view")]
    [InlineData("CentralPmsStatutoryEvidenceHoldManage", "statutory-discounts.evidence.hold")]
    [InlineData("CentralPmsStatutoryEvidenceDeletionRequest", "statutory-discounts.evidence.delete-request")]
    public void ResolvePermissions_ReturnsExpectedPermission(string policyName, string expectedPermission)
    {
        var permissions = CentralPmsRbacPolicyCatalog.ResolvePermissions(policyName);

        permissions.Should().Contain(expectedPermission);
    }

    [Fact]
    public void InvoiceCustomerInformationPolicies_DoNotGrantUnrelatedOperatorAuthority()
    {
        var permissions = new[]
        {
            "SalesInvoiceCustomerInformationRead",
            "SalesInvoiceCustomerInformationManage"
        }.SelectMany(CentralPmsRbacPolicyCatalog.ResolvePermissions).ToArray();

        permissions.Should().BeEquivalentTo([
            "sales-invoice-customer-information.read",
            "sales-invoice-customer-information.manage"]);
        permissions.Should().NotContain(permission =>
            permission.Contains("approve", StringComparison.OrdinalIgnoreCase) ||
            permission.Contains("reject", StringComparison.OrdinalIgnoreCase) ||
            permission.Contains("reconciliation", StringComparison.OrdinalIgnoreCase) ||
            permission.Contains("fiscal-reporting.z", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ResolvePermissions_AllowsReconciliationManageAsBreakGlassForReconciliationPolicies()
    {
        var permissions = CentralPmsRbacPolicyCatalog.ResolvePermissions("ReconciliationApprover");

        permissions.Should().Contain("reconciliation.manage");
    }

    [Fact]
    public void ResolvePermissions_KeepsStatutoryReviewReadSeparateFromApproveAndReject()
    {
        var reviewPermissions = CentralPmsRbacPolicyCatalog.ResolvePermissions("OperatorConsoleStatutoryDiscountDecisionReview");

        reviewPermissions.Should().Contain("statutory-discounts.decision.review");
        reviewPermissions.Should().NotContain("statutory-discounts.decision.approve");
        reviewPermissions.Should().NotContain("statutory-discounts.decision.reject");
    }

    [Fact]
    public void ResolvePermissions_KeepsStatutoryDiscountRuntimeSeparateFromPolicyImportReview()
    {
        var runtimePermissions = new[]
        {
            "OperatorConsoleStatutoryDiscountSessionLookup",
            "OperatorConsoleStatutoryDiscountDraftView",
            "OperatorConsoleStatutoryDiscountDraftCreate",
            "OperatorConsoleStatutoryDiscountEvidenceView",
            "OperatorConsoleStatutoryDiscountEvidenceCapture",
            "OperatorConsoleStatutoryDiscountDecisionReview",
            "OperatorConsoleStatutoryDiscountReviewQueueRead",
            "OperatorConsoleStatutoryDiscountReviewDetailRead",
            "OperatorConsoleStatutoryDiscountDecisionMutate",
            "OperatorConsoleStatutoryDiscountDecisionApprove",
            "OperatorConsoleStatutoryDiscountDecisionReject",
            "OperatorConsoleStatutoryDiscountPolicyResolve",
            "OperatorConsoleStatutoryDiscountAuditRead"
        }
            .SelectMany(CentralPmsRbacPolicyCatalog.ResolvePermissions)
            .ToArray();

        runtimePermissions.Should().NotContain(permission => permission.StartsWith("operator-console.policy-import-review.", StringComparison.Ordinal));

        var policyImportPermissions = new[]
        {
            "OperatorConsolePolicyImportReviewSubmit",
            "OperatorConsolePolicyImportReviewViewer",
            "OperatorConsolePolicyImportReviewDecision"
        }
            .SelectMany(CentralPmsRbacPolicyCatalog.ResolvePermissions)
            .ToArray();

        policyImportPermissions.Should().NotContain(permission => permission.StartsWith("statutory-discounts.", StringComparison.Ordinal));
    }

    [Fact]
    public void ResolvePermissions_KeepsChannelEvidenceCaptureSeparateFromInternalEvidenceAuthorities()
    {
        var webPay = CentralPmsRbacPolicyCatalog.ResolvePermissions("WebPayStatutoryEvidenceCapture");
        var apt = CentralPmsRbacPolicyCatalog.ResolvePermissions("AptStatutoryEvidenceCapture");
        var internalAuthorities = new[]
        {
            "CentralPmsStatutoryEvidenceCaptureMetadata",
            "CentralPmsStatutoryEvidenceViewMetadata",
            "CentralPmsStatutoryEvidenceHoldManage",
            "CentralPmsStatutoryEvidenceDeletionRequest",
            "StatutoryEvidenceGovernanceView",
            "StatutoryEvidenceScanExecute"
        }.SelectMany(CentralPmsRbacPolicyCatalog.ResolvePermissions).ToArray();

        webPay.Should().ContainSingle().Which.Should().Be("statutory-discounts.evidence.capture.webpay");
        apt.Should().ContainSingle().Which.Should().Be("statutory-discounts.evidence.capture.assisted-payment-terminal");
        internalAuthorities.Should().NotContain(webPay);
        internalAuthorities.Should().NotContain(apt);
    }

    [Fact]
    public void ListPolicyMappings_DoesNotExposeOperatorConsolePayableBasisApplyPolicy()
    {
        var mappings = CentralPmsRbacPolicyCatalog.ListPolicyMappings();

        mappings.Should().NotContainKey("OperatorConsoleStatutoryDiscountPayableBasisApply");
        mappings.Values.SelectMany(permissions => permissions)
            .Should()
            .NotContain("statutory-discounts.payable-basis.apply");
    }

    [Fact]
    public void ListPolicyMappings_DoesNotExposeOperatorConsoleFiscalVoidCommandPolicy()
    {
        var mappings = CentralPmsRbacPolicyCatalog.ListPolicyMappings();

        mappings.Should().NotContainKey("FiscalIssuanceVoidCommand");
        mappings.Values.SelectMany(permissions => permissions)
            .Should()
            .NotContain("fiscal-issuance.void.command");
    }

    [Fact]
    public void ListPolicyMappings_ReturnsInventoryPolicyMapping()
    {
        var mappings = CentralPmsRbacPolicyCatalog.ListPolicyMappings();

        mappings.Should().ContainKey("ManagementPlatformIdentityRbacInventoryRead");
        mappings["ManagementPlatformIdentityRbacInventoryRead"]
            .Should()
            .Contain("management-platform.identity-rbac.inventory.read");
    }

    [Fact]
    public void AptHumanPermissionCatalog_DefinesOperationSpecificAuthoritiesWithoutRoleOrGlobalShortcuts()
    {
        AptHumanPermissionCatalog.Access.Should().Be("apt.access");
        AptHumanPermissionCatalog.CashierShiftOperate.Should().Be("cashier-shifts.operate");
        AptHumanPermissionCatalog.CashCustodyOperate.Should().Be("cash-custody.operate");
        AptHumanPermissionCatalog.TerminalCashReceive.Should().Be("terminal-cash.receive");

        AptHumanPermissionCatalog.OperationalPermissions.Should().OnlyHaveUniqueItems().And.HaveCount(4);
        AptHumanPermissionCatalog.OperationalPermissions.Should().NotContain(AptHumanPermissionCatalog.PayableBasisRead);
        AptHumanPermissionCatalog.OperationalPermissions.Should().NotContain(permission =>
            permission.Contains("GLOBAL", StringComparison.OrdinalIgnoreCase) ||
            permission.Contains("HANDOVER", StringComparison.OrdinalIgnoreCase) ||
            permission.Contains("SUPERVISOR", StringComparison.OrdinalIgnoreCase) ||
            permission.Contains("SITE_OPERATOR", StringComparison.OrdinalIgnoreCase));

        CentralPmsRbacPolicyCatalog.ListPolicyMappings().Values
            .SelectMany(permissions => permissions)
            .Should()
            .NotContain(AptHumanPermissionCatalog.OperationalPermissions);
    }

    [Fact]
    public void TerminalCashPayableBasisRead_RemainsReadOnlyAndDoesNotSatisfyAptOperationalAuthorities()
    {
        var payableBasis = CentralPmsRbacPolicyCatalog.ResolvePermissions("TerminalCashPayableBasisRead");

        payableBasis.Should().BeEquivalentTo(
            AptHumanPermissionCatalog.PayableBasisRead,
            AptHumanPermissionCatalog.CashierOperate);
        payableBasis.Should().NotContain(AptHumanPermissionCatalog.OperationalPermissions);
        AptHumanPermissionCatalog.ReadOnlyPermissions.Should().ContainSingle()
            .Which.Should().Be(AptHumanPermissionCatalog.PayableBasisRead);
    }
}
