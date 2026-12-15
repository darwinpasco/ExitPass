namespace ExitPass.CentralPms.Application.Security;

/// <summary>
/// Central PMS policy-to-permission mapping for operational RBAC.
/// </summary>
public static class CentralPmsRbacPolicyCatalog
{
    /// <summary>
    /// Claim/header type used for permission grants.
    /// </summary>
    public const string PermissionClaimType = "exitpass_permission";

    /// <summary>
    /// Header carrying comma-separated test/operator permissions.
    /// </summary>
    public const string PermissionsHeaderName = "X-ExitPass-Permissions";

    /// <summary>
    /// Header carrying an operator user id.
    /// </summary>
    public const string UserIdHeaderName = "X-ExitPass-User-Id";

    /// <summary>
    /// Header carrying an internal service identity id.
    /// </summary>
    public const string ServiceIdentityIdHeaderName = "X-ExitPass-Service-Identity-Id";

    private static readonly IReadOnlyDictionary<string, string[]> PolicyPermissions =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["ReconciliationViewer"] = ["reconciliation.view", "reconciliation.manage"],
            ["ReconciliationReviewer"] = ["reconciliation.review", "reconciliation.manage"],
            ["ReconciliationApprover"] = ["reconciliation.approve", "reconciliation.manage"],
            ["ReconciliationOperator"] = ["reconciliation.operate", "reconciliation.manage"],
            ["MopsTransactionImporter"] = ["mops.import", "reconciliation.manage"],
            ["MopsTransactionViewer"] = ["mops.view", "reconciliation.view", "reconciliation.manage"],
            ["EventOutboxDispatcher"] = ["event.outbox.dispatch", "event.manage"],
            ["EventRecoveryViewer"] = ["event.recovery.view", "event.manage"],
            ["EventDeadLetterReplayer"] = ["event.dead-letter.replay", "event.manage"],
            ["EventCheckpointViewer"] = ["event.checkpoint.view", "event.manage"],
            ["EventCheckpointOperator"] = ["event.checkpoint.operate", "event.manage"],

            ["ReconciliationExceptionViewer"] = ["reconciliation.view", "reconciliation.manage"],
            ["ReconciliationExceptionAssignment"] = ["reconciliation.review", "reconciliation.operate", "reconciliation.manage"],
            ["ReconciliationExceptionStatusUpdate"] = ["reconciliation.review", "reconciliation.operate", "reconciliation.manage"],
            ["ReconciliationExceptionResolution"] = ["reconciliation.review", "reconciliation.operate", "reconciliation.manage"],
            ["ReconciliationExceptionRejection"] = ["reconciliation.approve", "reconciliation.manage"],
            ["ReconciliationExceptionEscalation"] = ["reconciliation.operate", "reconciliation.manage"],
            ["ReconciliationExceptionClosure"] = ["reconciliation.approve", "reconciliation.manage"],
            ["ReconciliationRunCreator"] = ["reconciliation.operate", "reconciliation.manage"],
            ["ReconciliationRunViewer"] = ["reconciliation.view", "reconciliation.manage"],
            ["ReconciliationItemViewer"] = ["reconciliation.view", "reconciliation.manage"],
            ["ReconciliationEvaluator"] = ["reconciliation.evaluate", "reconciliation.manage"],
            ["ReconciliationRunEvaluator"] = ["reconciliation.evaluate", "reconciliation.manage"],
            ["VendorPaymentAcknowledgmentViewer"] = ["reconciliation.view", "reconciliation.manage"],
            ["FiscalIssuanceStatusRead"] =
            [
                "fiscal-issuance.status.read",
                "reconciliation.view",
                "reconciliation.manage"
            ],
            ["FiscalVoidActionAuditReview"] =
            [
                "fiscal-issuance.void.audit.read",
                "reconciliation.manage"
            ],
            ["VendorSessionProjectionHealthViewer"] =
            [
                "projection-health.view",
                "ops.vendor-session-projection-health.view",
                "operator-console.vendor-projection-health.view",
                "reconciliation.view",
                "reconciliation.manage"
            ],
            ["VendorSessionProjectionSyncOperator"] =
            [
                "ops.vendor-session-projection-sync.execute"
            ],
            ["ManagementPlatformIdentityRbacInventoryRead"] =
            [
                "management-platform.identity-rbac.inventory.read"
            ],
            ["ManagementDeviceRead"] = ["device.view"],
            ["ManagementDeviceManage"] = ["device.manage"],
            ["ManagementPlatformConfigRead"] = ["platform-config.view"],
            ["ManagementPlatformConfigManage"] = ["platform-config.manage"],
            ["ManagementPlatformDashboardCatalogRead"] =
            [
                "reports.view"
            ],
            ["ManagementPlatformOperationalOverviewRead"] =
            [
                "dashboard.view"
            ],
            ["ManagementPlatformPaymentReconciliationSummaryRead"] =
            [
                "reconciliation.view"
            ],
            ["ManagementPlatformFiscalExceptionSummaryRead"] =
            [
                "sales-invoice-report.view"
            ],
            ["ManagementPlatformPitxSubmissionReportRead"] =
            [
                "pitx-submission-report.view"
            ],
            ["FiscalReportingElectronicJournalRead"] = ["fiscal-reporting.ej.read"],
            ["FiscalReportingElectronicJournalExport"] = ["fiscal-reporting.ej.export"],
            ["FiscalReportingXRead"] = ["fiscal-reporting.x.read"],
            ["FiscalReportingXGenerate"] = ["fiscal-reporting.x.generate"],
            ["FiscalReportingZRead"] = ["fiscal-reporting.z.read"],
            ["FiscalReportingZGenerate"] = ["fiscal-reporting.z.generate"],
            ["FiscalReportingAnnexE1KnownZeroAttest"] = ["fiscal-reporting.annex-e1.known-zero.attest"],
            ["FiscalReportingAnnexE1Correct"] = ["fiscal-reporting.annex-e1.correct"],
            ["FiscalReportingSiteCatalogRead"] =
            [
                "fiscal-reporting.ej.read",
                "fiscal-reporting.ej.export",
                "fiscal-reporting.x.read",
                "fiscal-reporting.x.generate",
                "fiscal-reporting.z.read",
                "fiscal-reporting.z.generate"
            ],
            ["SalesInvoiceCustomerInformationRead"] =
            [
                "sales-invoice-customer-information.read"
            ],
            ["SalesInvoiceCustomerInformationManage"] =
            [
                "sales-invoice-customer-information.manage"
            ],
            ["ManagementPlatformStatutoryBenefitReviewList"] =
            [
                "statutory-discounts.review.queue.read"
            ],
            ["ManagementPlatformStatutoryBenefitReviewDetail"] =
            [
                "statutory-discounts.review.detail.read"
            ],
            ["ManagementPlatformStatutoryBenefitReviewEvidence"] =
            [
                "statutory-discounts.evidence.review.view"
            ],
            ["ManagementPlatformStatutoryBenefitReviewDecision"] =
            [
                "statutory-discounts.decision.approve",
                "statutory-discounts.decision.reject"
            ],
            ["ManagementPlatformStatutoryDiscountPolicyCoverageRead"] =
            [
                "statutory-discount-policy.view"
            ],
            ["StatutoryEvidenceGovernanceView"] =
            [
                "statutory-discounts.evidence-governance.view"
            ],
            ["StatutoryEvidenceScanExecute"] =
            [
                "statutory-discounts.evidence.scan.execute"
            ],
            ["SalesInvoiceProfileRead"] =
            [
                "sales-invoice-profile.read"
            ],
            ["SalesInvoiceProfileManage"] =
            [
                "sales-invoice-profile.manage"
            ],
            ["SalesInvoiceProfileApprove"] =
            [
                "sales-invoice-profile.approve"
            ],
            ["TerminalCashPayableBasisRead"] =
            [
                AptHumanPermissionCatalog.PayableBasisRead,
                AptHumanPermissionCatalog.CashierOperate
            ],
            ["ShiftManagementView"] =
            [
                "shift-management.view"
            ],
            ["ShiftManagementManage"] =
            [
                "shift-management.manage"
            ],
            ["AptStatutoryOrdinanceAvailabilityRead"] =
            [
                "statutory-discounts.ordinance-availability.read.apt"
            ],

            ["OperatorConsoleStatutoryDiscountSessionLookup"] =
            [
                "ticket.lookup",
                "statutory-discounts.session.lookup",
                "reconciliation.manage"
            ],
            ["OperatorConsoleStatutoryDiscountDraftView"] =
            [
                "statutory-discounts.draft.view",
                "reconciliation.manage"
            ],
            ["OperatorConsoleStatutoryDiscountDraftCreate"] =
            [
                "statutory-discounts.draft.create",
                "reconciliation.manage"
            ],
            ["OperatorConsoleStatutoryDiscountEvidenceView"] =
            [
                "statutory-discounts.evidence.view",
                "reconciliation.manage"
            ],
            ["OperatorConsoleStatutoryEvidenceReviewView"] =
            [
                "statutory-discounts.evidence.review.view"
            ],
            ["OperatorConsoleStatutoryDiscountEvidenceCapture"] =
            [
                "statutory-discounts.evidence.capture",
                "reconciliation.manage"
            ],
            ["OperatorConsoleStatutoryDiscountDecisionReview"] =
            [
                "statutory-discounts.decision.review",
                "reconciliation.manage"
            ],
            ["OperatorConsoleStatutoryDiscountReviewQueueRead"] =
            [
                "statutory-discounts.review.queue.read",
                "statutory-discounts.decision.review",
                "reconciliation.manage"
            ],
            ["OperatorConsoleStatutoryDiscountReviewDetailRead"] =
            [
                "statutory-discounts.review.detail.read",
                "statutory-discounts.decision.review",
                "reconciliation.manage"
            ],
            ["OperatorConsoleStatutoryDiscountDecisionMutate"] =
            [
                "statutory-discounts.decision.approve",
                "statutory-discounts.decision.reject",
                "reconciliation.manage"
            ],
            ["OperatorConsoleStatutoryDiscountDecisionApprove"] =
            [
                "statutory-discounts.decision.approve",
                "reconciliation.manage"
            ],
            ["OperatorConsoleStatutoryDiscountDecisionReject"] =
            [
                "statutory-discounts.decision.reject",
                "reconciliation.manage"
            ],
            ["OperatorConsoleStatutoryDiscountPolicyResolve"] =
            [
                "statutory-discounts.policy.resolve",
                "reconciliation.manage"
            ],
            ["OperatorConsoleStatutoryDiscountAuditRead"] =
            [
                "statutory-discounts.audit.read",
                "reconciliation.manage"
            ],
            ["CentralPmsStatutoryDiscountDecisionSubmit"] =
            [
                "statutory-discounts.decision.submit.operator-console",
                "statutory-discounts.decision.submit.webpay",
                "statutory-discounts.decision.submit.assisted-payment-terminal",
                "reconciliation.manage"
            ],
            ["CentralPmsStatutoryDiscountDecisionRead"] =
            [
                "statutory-discounts.decision.read",
                "statutory-discounts.draft.view",
                "reconciliation.manage"
            ],
            ["WebPayStatutoryDiscountPendingLifecycleRediscover"] =
            [
                "statutory-discounts.pending-lifecycle.rediscover.webpay"
            ],
            ["WebPayStatutoryEvidenceCapture"] =
            [
                "statutory-discounts.evidence.capture.webpay"
            ],
            ["AptStatutoryEvidenceCapture"] =
            [
                "statutory-discounts.evidence.capture.assisted-payment-terminal"
            ],
            ["CentralPmsStatutoryEvidenceCaptureMetadata"] =
            [
                "statutory-discounts.evidence.capture"
            ],
            ["CentralPmsStatutoryEvidenceViewMetadata"] =
            [
                "statutory-discounts.evidence.view"
            ],
            ["CentralPmsStatutoryEvidenceHoldManage"] =
            [
                "statutory-discounts.evidence.hold"
            ],
            ["CentralPmsStatutoryEvidenceDeletionRequest"] =
            [
                "statutory-discounts.evidence.delete-request"
            ],
            ["ManagementSiteRead"] = ["site.view"],
            ["ManagementSiteManage"] = ["site.manage"],
            ["ManagementJurisdictionRead"] = ["jurisdiction.view"],
            ["ManagementJurisdictionManage"] = ["jurisdiction.manage"],
            ["ManagementStatutoryPolicyRead"] = ["statutory-discount-policy.view"],
            ["ManagementStatutoryPolicyManage"] = ["statutory-discount-policy.manage"],
            ["ManagementSiteTariffRead"] = ["site-tariff.view"],
            ["ManagementSiteTariffManage"] = ["site-tariff.manage"],

            ["OperatorConsolePolicyImportReviewSubmit"] = ["operator-console.policy-import-review.submit", "operator-console.policy-import-review.manage"],
            ["OperatorConsolePolicyImportReviewViewer"] =
            [
                "operator-console.policy-import-review.view-own",
                "operator-console.policy-import-review.review",
                "operator-console.policy-import-review.manage",
                "operator-console.policy-import-review.approve.legal",
                "operator-console.policy-import-review.approve.ops",
                "operator-console.policy-import-review.approve.qa",
                "operator-console.policy-import-review.approve.db"
            ],
            ["OperatorConsolePolicyImportReviewDecision"] =
            [
                "operator-console.policy-import-review.review",
                "operator-console.policy-import-review.manage",
                "operator-console.policy-import-review.approve.legal",
                "operator-console.policy-import-review.approve.ops",
                "operator-console.policy-import-review.approve.qa",
                "operator-console.policy-import-review.approve.db"
            ]
        };

    /// <summary>
    /// Resolves the permissions that can satisfy a policy.
    /// </summary>
    public static IReadOnlyList<string> ResolvePermissions(string policyName) =>
        PolicyPermissions.TryGetValue(policyName, out var permissions)
            ? permissions
            : [policyName];

    public static IReadOnlyDictionary<string, IReadOnlyList<string>> ListPolicyMappings() =>
        PolicyPermissions.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<string>)pair.Value.ToArray(),
            StringComparer.OrdinalIgnoreCase);
}
