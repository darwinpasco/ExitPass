import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { App } from "./App";
import { formatCustomerSupportReference } from "./customerSafeReference";
import {
  loadInvoiceCustomerInformationDraft,
  saveInvoiceCustomerInformationDraft
} from "./invoiceCustomerInformationDraft";
import { createStatutoryRecoveryRecord, statutoryRecoveryStorageKey } from "./statutoryRecovery";

const documentDownloadMocks = vi.hoisted(() => ({
  html2canvas: vi.fn(),
  addImage: vi.fn(),
  save: vi.fn(),
  qrToDataUrl: vi.fn()
}));

vi.mock("html2canvas", () => ({ default: documentDownloadMocks.html2canvas }));
vi.mock("jspdf", () => ({
  jsPDF: vi.fn().mockImplementation(() => ({
    addImage: documentDownloadMocks.addImage,
    save: documentDownloadMocks.save
  }))
}));
vi.mock("qrcode", () => ({ default: { toDataURL: documentDownloadMocks.qrToDataUrl } }));

const evidenceUploadMocks = vi.hoisted(() => ({ upload: vi.fn() }));
vi.mock("./statutoryEvidence", async (importOriginal) => ({
  ...await importOriginal<typeof import("./statutoryEvidence")>(),
  uploadEvidenceForNewStatutoryRequest: evidenceUploadMocks.upload
}));

const cameraCaptureMocks = vi.hoisted(() => ({ createPhoto: vi.fn() }));
vi.mock("./PhoneCameraCapture", () => ({
  PhoneCameraCapture: ({ value, disabled, onChange }: {
    value: File | null;
    disabled?: boolean;
    onChange: (photo: File | null) => void;
  }) => (
    <div aria-label="Evidence photo camera">
      <button type="button" disabled={disabled} onClick={() => onChange(cameraCaptureMocks.createPhoto())}>
        {value ? "Retake evidence photo" : "Take evidence photo"}
      </button>
      <small>A photo of the beneficiary's ID is required for review and approval. JPEG or PNG only.</small>
    </div>
  )
}));

const providerCheckoutMocks = vi.hoisted(() => ({ redirect: vi.fn() }));
vi.mock("./providerCheckout", () => ({ redirectToProviderCheckout: providerCheckoutMocks.redirect }));

const completionNavigationMocks = vi.hoisted(() => ({
  scrollIntoView: vi.fn(),
  matchMedia: vi.fn()
}));
const originalScrollIntoViewDescriptor = Object.getOwnPropertyDescriptor(
  HTMLElement.prototype,
  "scrollIntoView"
);
const originalInnerWidth = window.innerWidth;

vi.mock("@zxing/browser", () => ({
  BrowserQRCodeReader: vi.fn().mockImplementation(() => ({
    decodeFromVideoDevice: vi.fn().mockRejectedValue(new DOMException("Denied", "NotAllowedError"))
  }))
}));

const successResponse = {
  paymentAttemptId: "44444444-4444-4444-4444-444444444444",
  parkingSessionId: "55555555-5555-5555-5555-555555555555",
  tariffSnapshotId: "66666666-6666-6666-6666-666666666666",
  siteGroupId: "29b8b4f4-40dd-447b-ac06-dd52e6ad51c5",
  siteId: "93bd3cb3-e806-4c5c-ac8c-df6c4addff14",
  vendorSystemId: "45a625de-9034-4fb6-b527-0950d384e51f",
  siteGroupName: "WebPay Test Site Group 2026-05-19",
  amountMinorUnits: 12500,
  currency: "PHP",
  siteName: "Mactan Newtown Parking",
  ticketReference: "TICKET-TEST-023",
  plateNumber: "ABC 1234",
  entryTime: "2026-05-18T10:42:00+08:00",
  currentFeeCalculationTime: "2026-05-18T12:57:00+08:00",
  durationParked: "2h 15m",
  tariffName: "Weekend Rate",
  feeValidUntil: "2026-05-18T13:15:00+08:00",
  parkingStatus: "PaymentRequired",
  paymentStatus: "Not Started",
  paymentMethod: "QRPH",
  paymentProvider: "PAYMONGO",
  paymentReference: "PAYMONGO-R35-CUSTOMER-REFERENCE",
  paymentTime: "2026-05-18T12:56:30+08:00",
  exitAuthorizationStatus: "ISSUED",
  exitAuthorizationExpiresAt: "2099-05-18T13:20:00+08:00",
  selectedProviderCode: "PAYMONGO",
  fallbackProviderCode: null,
  routingReason: "PRIMARY_PROVIDER",
  status: "PENDING_PROVIDER",
  handoff: {
    type: "Redirect",
    handoffUrl: "https://payments.test/handoff",
    qrCodeUrl: "https://payments.test/qr.png"
  },
  correlationId: "77777777-7777-7777-7777-777777777777"
};

const activePaymentAttemptConflict = {
  errorCode: "ACTIVE_PAYMENT_ATTEMPT_EXISTS",
  message: "An active payment attempt already exists for parking session '55555555-5555-5555-5555-555555555555'.",
  retryable: false,
  correlationId: "77777777-7777-7777-7777-777777777777"
};

const payMongoReconciliationRequired = {
  errorCode: "PAYMENT_PROVIDER_HANDOFF_RECONCILIATION_REQUIRED",
  message: "A previous provider order may still be collectible.",
  retryable: true,
  correlationId: "77777777-7777-7777-7777-777777777777",
  parkingSessionId: "55555555-5555-5555-5555-555555555555",
  paymentAttemptId: "fb063100-1111-4111-8111-111111111111",
  status: "DISPATCHING",
  handoff: null,
  paymentMethod: "QRPH",
  amountMinorUnits: 12500,
  currency: "PHP",
  selectedProviderCode: "PAYMONGO",
  fallbackProviderCode: "AUB",
  providerProduct: "PAYMONGO_CHECKOUT"
};

const aubHandoffRejected = {
  errorCode: "PAYMENT_PROVIDER_HANDOFF_REJECTED",
  message: "The provider handoff could not be accepted safely.",
  retryable: false,
  correlationId: "88888888-8888-4888-8888-888888888888",
  parkingSessionId: "55555555-5555-5555-5555-555555555555",
  paymentAttemptId: "cd8efd00-2222-4222-8222-222222222222",
  status: "DISPATCHING",
  handoff: null,
  paymentMethod: "QRPH",
  amountMinorUnits: 12500,
  currency: "PHP",
  selectedProviderCode: "AUB",
  fallbackProviderCode: "PAYMONGO",
  providerProduct: "AUB_QRPH"
};

function stubWebPayFetch(options?: {
  resolvePayload?: unknown;
  resolvePayloads?: unknown[];
  resolveOk?: boolean;
  resolveStatus?: number;
  intentPayload?: unknown;
  intentOk?: boolean;
  intentStatus?: number;
  paymentStatusPayload?: unknown;
  paymentStatusPayloads?: unknown[];
  paymentStatusOk?: boolean;
  paymentStatusStatus?: number;
  receiptPayload?: unknown;
  receiptOk?: boolean;
  receiptStatus?: number;
  receiptResponses?: Array<{ ok: boolean; status: number; payload: unknown }>;
  statutoryReceiptPayload?: unknown;
  statutorySubmitPayload?: unknown;
  statutorySubmitOk?: boolean;
  statutorySubmitStatus?: number;
  statutoryAvailabilityPayload?: unknown;
  statutoryAvailabilityOk?: boolean;
  statutoryAvailabilityStatus?: number;
  statutoryRediscoveryPayload?: unknown;
  statutoryRediscoveryOk?: boolean;
  statutoryRediscoveryStatus?: number;
  statutoryReadPayload?: unknown;
  statutoryReadOk?: boolean;
  statutoryReadStatus?: number;
  statutoryApplyPayload?: unknown;
  statutoryApplyOk?: boolean;
  statutoryApplyStatus?: number;
  statutoryEvidencePayload?: unknown;
  statutoryEvidenceOk?: boolean;
  statutoryEvidenceStatus?: number;
}) {
  let resolvePayloadIndex = 0;
  let paymentStatusPayloadIndex = 0;
  let receiptResponseIndex = 0;
  const nextResolvePayload = () => {
    const payloads = options?.resolvePayloads;
    if (!payloads?.length) {
      return options?.resolvePayload ?? successResponse;
    }

    return payloads[Math.min(resolvePayloadIndex++, payloads.length - 1)];
  };
  const fetchMock = vi.fn(async (url: string, _init?: RequestInit) => {
    const isResolve = url.includes("/v1/webpay/parking-session");
    const isReceipt = url.includes("/v1/webpay/payment-attempts/") && url.includes("/receipt-presentation");
    const isStatutoryReceipt = url.includes("/v1/webpay/statutory-applications/") && url.includes("/receipt-presentation");
    const isPaymentStatus = url.includes("/v1/webpay/payment-attempts/") && url.endsWith("/status");
    const isStatutoryAvailability = url.endsWith("/v1/webpay/statutory-discounts/availability");
    const isStatutoryRediscovery = url.endsWith("/v1/webpay/statutory-discounts/pending-lifecycle/rediscover");
    const isStatutorySubmit = url.endsWith("/v1/webpay/statutory-discounts/decisions") && _init?.method === "POST";
    const isStatutoryApply =
      url.includes("/v1/webpay/statutory-discounts/decisions/") &&
      url.endsWith("/apply-payable-basis") &&
      _init?.method === "POST";
    const isStatutoryRead = url.includes("/v1/webpay/statutory-discounts/decisions/") && _init?.method === "GET";
    const isStatutoryEvidence = url.includes("/v1/webpay/statutory-discounts/evidence/");
    const paymentStatusPayloads = options?.paymentStatusPayloads;
    const paymentStatusPayload = isPaymentStatus && paymentStatusPayloads?.length
      ? paymentStatusPayloads[Math.min(paymentStatusPayloadIndex++, paymentStatusPayloads.length - 1)]
      : options?.paymentStatusPayload ?? options?.resolvePayload ?? successResponse;
    const receiptResponses = options?.receiptResponses;
    const receiptResponse = isReceipt && receiptResponses?.length
      ? receiptResponses[Math.min(receiptResponseIndex++, receiptResponses.length - 1)]
      : null;
    return {
      ok: isResolve
        ? options?.resolveOk ?? true
        : isReceipt
        ? receiptResponse?.ok ?? options?.receiptOk ?? true
        : isStatutoryReceipt
        ? true
        : isPaymentStatus
        ? options?.paymentStatusOk ?? true
        : isStatutoryAvailability
          ? options?.statutoryAvailabilityOk ?? true
        : isStatutoryRediscovery
          ? options?.statutoryRediscoveryOk ?? true
        : isStatutorySubmit
          ? options?.statutorySubmitOk ?? true
        : isStatutoryApply
          ? options?.statutoryApplyOk ?? true
        : isStatutoryRead
          ? options?.statutoryReadOk ?? true
        : isStatutoryEvidence
          ? options?.statutoryEvidenceOk ?? true
        : options?.intentOk ?? true,
      status: isResolve
        ? options?.resolveStatus ?? 200
        : isReceipt
        ? receiptResponse?.status ?? options?.receiptStatus ?? 200
        : isStatutoryReceipt
        ? 200
        : isPaymentStatus
        ? options?.paymentStatusStatus ?? 200
        : isStatutoryAvailability
          ? options?.statutoryAvailabilityStatus ?? 200
        : isStatutoryRediscovery
          ? options?.statutoryRediscoveryStatus ?? 200
        : isStatutorySubmit
          ? options?.statutorySubmitStatus ?? 200
        : isStatutoryApply
          ? options?.statutoryApplyStatus ?? 200
        : isStatutoryRead
          ? options?.statutoryReadStatus ?? 200
        : isStatutoryEvidence
          ? options?.statutoryEvidenceStatus ?? 200
        : options?.intentStatus ?? 200,
      json: async () => (
        isResolve
          ? nextResolvePayload()
          : isReceipt
            ? receiptResponse?.payload ?? options?.receiptPayload ?? salesInvoicePresentationResponse
          : isStatutoryReceipt
            ? options?.statutoryReceiptPayload ?? { ...salesInvoicePresentationResponse, paymentAttemptId: null, paymentConfirmationId: null }
          : isPaymentStatus
            ? paymentStatusPayload
          : isStatutoryAvailability
            ? options?.statutoryAvailabilityPayload ?? statutoryAvailabilityResponse()
          : isStatutoryRediscovery
            ? options?.statutoryRediscoveryPayload ?? statutoryPendingLifecycleRediscoveryResponse({ classification: "NO_ACTIVE_LIFECYCLE" })
          : isStatutorySubmit
            ? options?.statutorySubmitPayload ?? statutoryDecisionResponse()
          : isStatutoryApply
            ? options?.statutoryApplyPayload ?? statutoryDecisionResponse()
          : isStatutoryRead
            ? options?.statutoryReadPayload ?? statutoryDecisionResponse()
          : isStatutoryEvidence
            ? options?.statutoryEvidencePayload ?? (evidenceUploadMocks.upload.mock.calls.length > 0
                ? statutoryEvidenceResponse({ lifecycleClassification: "REVIEWABLE", readyForReview: true })
                : statutoryEvidenceResponse())
          : options?.intentPayload ?? successResponse
      )
    };
  });
  vi.stubGlobal("fetch", fetchMock);
  return fetchMock;
}

const canonicalSalesInvoiceText = [
  " Pro Parking Management Corp.",
  "123 Merchant Avenue, Cebu City",
  "VAT REG TIN     123-456-789-000",
  "MIN             MIN-SITE-A-0001",
  "S/N              SN-SITE-A-0001",
  "BRANCH / SITE                 PITX",
  "PARKING LOCATION Mactan Newtown",
  "             SALES INVOICE",
  "                ORIGINAL",
  "SI NO          SI-20260523-000001",
  "ISSUED            2026-05-23 13:00",
  "BUSINESS DATE            2026-05-23",
  "CASHIER                       System",
  "TICKET               TICKET-TEST-023",
  "PLATE                       ABC-0023",
  "ENTRY             2026-05-23 11:30",
  "PAYMENT           2026-05-23 13:00",
  "DURATION                    01:30:00",
  "-----------------------------------",
  "PARKING FEE",
  "1 x PHP 125.00              125.00",
  "-----------------------------------",
  "SUBTOTAL                    125.00",
  "DISCOUNT                      0.00",
  "VATABLE SALES               111.61",
  "VAT AMOUNT                   13.39",
  "VAT EXEMPT SALES              0.00",
  "ZERO RATED SALES              0.00",
  "TOTAL                       125.00",
  "PAYMENT",
  "TYPE                          CARD",
  "AMOUNT DUE                  125.00",
  "TOTAL PAID                  125.00",
  "-----------------------------------",
  "THIS SERVES AS YOUR SALES INVOICE",
  "PRINT DATE        2026-05-23 13:00",
  "CUSTOMER INFORMATION",
  "NAME               Juan Dela Cruz",
  "ADDRESS                 Cebu City",
  "TIN             123-456-789-000",
  "BUS. STYLE Juan Parking Services",
  "OSCA ID No.             OSCA-12345",
  "POS SOFTWARE SUPPLIER / DEVELOPER",
  "ExitPass Test Software Solutions",
  "456 Software Park, Cebu City",
  "TIN             987-654-321-000",
  "ACCR NO        ACCR-SITE-A-0001",
  "DATE ISSUED              2026-01-02",
  "PTU              PTU-SITE-A-0001",
  "PTU DATE                 2026-01-03",
  "THANK YOU FOR CHOOSING OUR SERVICE",
  "===== NOTHING FOLLOWS ====="
].join("\r\n") + "\r\n";

const salesInvoicePresentationResponse = {
  paymentAttemptId: "44444444-4444-4444-4444-444444444444",
  paymentConfirmationId: "11111111-1111-1111-1111-111111111111",
  fiscalIssuanceReferenceId: "22222222-2222-2222-2222-222222222222",
  fiscalIssuanceState: "FISCAL_ISSUANCE_RECORDED",
  posFiscalDocumentId: "33333333-3333-3333-3333-333333333333",
  fiscalDocumentNumber: "SI-20260523-000001",
  fiscalDocumentStatus: "RECORDED",
  receiptAvailabilityState: "AVAILABLE",
  presentationVersion: "digital-sales-invoice-presentation-json-v1",
  templateVersion: "digital-sales-invoice-json-v1",
  contentType: "application/json",
  authoritativePresentation: {
    canonicalText: canonicalSalesInvoiceText,
    canonicalTextAuthority: "POS_SERVER_ISSUANCE_TIME_ORIGINAL",
    canonicalTextHash: "sha256:canonical-test",
    presentation: {
      documentTitle: "Sales Invoice",
      sections: [
        {
          name: "salesInvoiceHeaderSnapshot",
          title: "Sales Invoice Header Snapshot",
          rows: [
            { key: "salesInvoiceHeaderSnapshot.registeredBusinessName", label: "Registered Business Name", displayValue: "Pro Parking Management Corp." },
            { key: "salesInvoiceHeaderSnapshot.registeredBusinessAddress", label: "Registered Business Address", displayValue: "123 Merchant Avenue, Cebu City" },
            { key: "salesInvoiceHeaderSnapshot.tin", label: "TIN", displayValue: "123-456-789-000" },
            { key: "salesInvoiceHeaderSnapshot.posSerialNumber", label: "POS Serial Number", displayValue: "SN-SITE-A-0001" },
            { key: "salesInvoiceHeaderSnapshot.machineIdentificationNumber", label: "MIN", displayValue: "MIN-SITE-A-0001" },
            { key: "salesInvoiceHeaderSnapshot.parkingLocationDisplay", label: "Parking Location", displayValue: "Mactan Newtown Parking" },
            { key: "salesInvoiceHeaderSnapshot.terminalId", label: "Terminal ID", displayValue: "WEBPAY-01" },
            { key: "salesInvoiceHeaderSnapshot.birAccreditationNumber", label: "BIR Accreditation Number", displayValue: "ACCR-SITE-A-0001" },
            { key: "salesInvoiceHeaderSnapshot.birAccreditationIssuedDate", label: "BIR Accreditation Issued Date", displayValue: "2026-01-02" },
            { key: "salesInvoiceHeaderSnapshot.ptuNumber", label: "PTU Number", displayValue: "PTU-SITE-A-0001" },
            { key: "salesInvoiceHeaderSnapshot.ptuIssuedDate", label: "PTU Issued Date", displayValue: "2026-01-03" },
            { key: "salesInvoiceHeaderSnapshot.supplierDeveloperRegisteredName", label: "Supplier / Developer Registered Name", displayValue: "ExitPass Test Software Solutions Corp." },
            { key: "salesInvoiceHeaderSnapshot.supplierDeveloperAddress", label: "Supplier / Developer Address", displayValue: "456 Software Park, Cebu City" },
            { key: "salesInvoiceHeaderSnapshot.supplierDeveloperTin", label: "Supplier / Developer TIN", displayValue: "987-654-321-000" },
            { key: "salesInvoiceHeaderSnapshot.salesInvoiceLegalStatement", label: "Sales Invoice Legal Statement", displayValue: "THIS SERVES AS YOUR SALES INVOICE" }
          ]
        },
        {
          name: "fiscalNumbering",
          rows: [
            { key: "fiscalNumbering.fiscalNumberAssignedAt", label: "Fiscal Number Assigned At", displayValue: "2026-05-23T13:00:00+08:00" }
          ]
        },
        {
          name: "lineItems",
          rows: [
            { key: "lineItems[0000].description", label: "Description", displayValue: "Parking Fee" },
            { key: "lineItems[0000].quantity", label: "Quantity", displayValue: "1" },
            { key: "lineItems[0000].unitAmount", label: "Unit Amount", displayValue: "PHP 125.00" },
            { key: "lineItems[0000].netAmount", label: "Net Amount", displayValue: "PHP 125.00" }
          ]
        },
        {
          name: "totals",
          rows: [
            { key: "totals.subtotal", label: "Subtotal", displayValue: "PHP 125.00" },
            { key: "totals.vatableSales", label: "VATable Sales", displayValue: "PHP 111.61" },
            { key: "totals.vatAmount", label: "VAT Amount", displayValue: "PHP 13.39" },
            { key: "totals.vatExempt", label: "VAT Exempt", displayValue: "PHP 0.00" },
            { key: "totals.zeroRated", label: "Zero Rated", displayValue: "PHP 0.00" }
          ]
        },
        {
          name: "tenders",
          rows: [
            { key: "tenders[0000].tenderTypeCodeKey", label: "Tender Type", displayValue: "QRPH" },
            { key: "tenders[0000].amount", label: "Tender Amount", displayValue: "PHP 125.00" }
          ]
        },
        {
          name: "customerInformation",
          rows: [
            { key: "customerInformation.customerName", label: "Customer Name", displayValue: "Juan Dela Cruz" },
            { key: "customerInformation.address", label: "Customer Address", displayValue: "Cebu City" },
            { key: "customerInformation.tin", label: "Customer TIN", displayValue: "123-456-789-000" },
            { key: "customerInformation.businessStyle", label: "Business Style", displayValue: "Juan Parking Services" },
            { key: "customerInformation.statutoryIdNumber", label: "OSCA ID No. / PWD ID No.", displayValue: "OSCA-12345" }
          ]
        }
      ]
    }
  },
  createdAt: "2026-05-23T13:00:00+08:00",
  updatedAt: "2026-05-23T13:01:00+08:00",
  correlationId: "77777777-7777-7777-7777-777777777777"
};

const statutoryDecisionCommandId = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";

function statutoryDecisionResponse(overrides?: Record<string, unknown>) {
  return {
    statutoryDiscountDecisionCommandId: statutoryDecisionCommandId,
    requestReference: "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb",
    statutoryDiscountPayableBasisApplicationCommandId: null,
    statutoryDiscountValidationId: null,
    parkingSessionId: successResponse.parkingSessionId,
    siteId: successResponse.siteId,
    siteGroupId: successResponse.siteGroupId,
    entitlementType: "SENIOR_CITIZEN",
    decisionCommandStatus: "AWAITING_REVIEW",
    decisionResultStatus: "NOT_DECIDED",
    applicationCommandStatus: "NOT_REQUESTED",
    applicationResultClassification: "NOT_REQUESTED",
    payableBasisReady: false,
    payableBasisReadinessStatus: "AWAITING_REVIEW",
    payableBasisReadinessAction: "POLL_READBACK",
    originalTariffSnapshotId: successResponse.tariffSnapshotId,
    appliedTariffSnapshotId: null,
    originalAmountMinorUnits: null,
    vatExclusiveBasisAmountMinorUnits: null,
    vatAmountMinorUnits: null,
    originalVatAmountMinorUnits: null,
    finalVatableSalesMinorUnits: null,
    finalVatAmountMinorUnits: null,
    discountPercentageBasisPoints: null,
    benefitType: null,
    ordinanceReference: null,
    vatTreatment: null,
    statutoryDiscountAmountMinorUnits: null,
    finalPayableAmountMinorUnits: null,
    currency: null,
    retryable: false,
    recoveryClassification: "PENDING",
    recoveryAction: "POLL_READBACK",
    safeErrorCode: null,
    overallResultClassification: "PENDING",
    oneShotComplete: false,
    correlationId: "77777777-7777-7777-7777-777777777777",
    createdAt: "2026-07-27T10:00:00+08:00",
    decidedAt: null,
    appliedAt: null,
    ...overrides
  };
}

function zeroPayableStatutoryDecisionResponse() {
  return statutoryDecisionResponse({
    statutoryDiscountPayableBasisApplicationCommandId: "cccccccc-cccc-4ccc-8ccc-cccccccccccc",
    statutoryDiscountValidationId: "dddddddd-dddd-4ddd-8ddd-dddddddddddd",
    decisionCommandStatus: "COMPLETED",
    decisionResultStatus: "APPROVED",
    applicationCommandStatus: "APPLIED",
    applicationResultClassification: "APPLIED",
    payableBasisReady: true,
    payableBasisReadinessStatus: "READY",
    payableBasisReadinessAction: null,
    appliedTariffSnapshotId: "99999999-9999-4999-8999-999999999999",
    originalAmountMinorUnits: 10000,
    vatExclusiveBasisAmountMinorUnits: 8929,
    vatAmountMinorUnits: 1071,
    originalVatAmountMinorUnits: 1071,
    finalVatableSalesMinorUnits: 0,
    finalVatAmountMinorUnits: 0,
    discountPercentageBasisPoints: null,
    benefitType: "FULL_FEE_EXEMPTION",
    ordinanceReference: "City Ordinance No. 48",
    vatTreatment: "VAT_INCLUSIVE_NO_EXEMPTION",
    statutoryDiscountAmountMinorUnits: 8929,
    finalPayableAmountMinorUnits: 0,
    currency: "PHP",
    zeroPayableStatutoryFinality: { finalityState: "ZERO_PAYABLE_STATUTORY_FINALITY" },
    zeroPayableFiscalCompletion: {
      fiscalIssuanceReferenceId: "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee",
      fiscalPrerequisiteSatisfied: true,
      posServerCallAttempted: true,
      fiscalIssuanceState: "FISCAL_ISSUANCE_RECORDED",
      posServerFiscalDocumentId: "ffffffff-ffff-4fff-8fff-ffffffffffff",
      fiscalDocumentNumber: "SI-00000024",
      electronicJournalEventReference: "EJ-00000024",
      completionBasis: "ZERO_PAYABLE_STATUTORY_FINALITY",
      completionAuthorityReferenceId: "12121212-1212-4121-8121-121212121212",
      safeErrorCode: null
    }
  });
}

function statutoryAvailabilityResponse(overrides?: Record<string, unknown>) {
  return {
    requestReference: "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb",
    parkingSessionId: successResponse.parkingSessionId,
    siteId: successResponse.siteId,
    siteGroupId: successResponse.siteGroupId,
    availabilityStatus: "AVAILABLE",
    statutoryParkingBenefitAvailable: true,
    coveredEntitlementTypes: ["SENIOR_CITIZEN", "PWD"],
    requestedEntitlementType: null,
    safeReasonCode: null,
    retryable: false,
    remediationAction: "CONTINUE_WITH_ORDINARY_PAYMENT",
    requiredEvidenceTypes: [],
    correlationId: "77777777-7777-7777-7777-777777777777",
    ...overrides
  };
}

function statutoryPendingLifecycleRediscoveryResponse(overrides?: Record<string, unknown>) {
  return {
    classification: "FOUND",
    statutoryDecisionId: "cccccccc-cccc-4ccc-8ccc-cccccccccccc",
    statutoryDecisionCommandId,
    requestReference: "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb",
    entitlementType: "SENIOR_CITIZEN",
    decisionStatus: "AWAITING_REVIEW",
    payableBasisStatus: "AWAITING_REVIEW",
    parkingSessionId: successResponse.parkingSessionId,
    siteId: successResponse.siteId,
    siteGroupId: successResponse.siteGroupId,
    opaqueContinuationReference: "continuation:test:existing",
    opaqueContinuationUrl: "https://pay.example.test/privilege-review/opaque-existing",
    lifecycleState: "PENDING_REVIEW",
    retryable: true,
    correlationId: "77777777-7777-7777-7777-777777777777",
    createdAt: "2026-07-27T10:00:00+08:00",
    updatedAt: "2026-07-27T10:01:00+08:00",
    submittedAt: "2026-07-27T10:00:30+08:00",
    decidedAt: null,
    reviewedAt: null,
    ...overrides
  };
}

function statutoryEvidenceResponse(overrides?: Record<string, unknown>) {
  return {
    classification: "FOUND",
    retryable: false,
    errorCode: null,
    correlationId: "77777777-7777-7777-7777-777777777777",
    evidenceRequired: true,
    evidenceSetReference: "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb",
    evidenceItemReference: "cccccccc-cccc-4ccc-8ccc-cccccccccccc",
    allowedContentTypes: ["image/jpeg", "image/png"],
    maximumContentLengthBytes: 5_000_000,
    maximumImageWidth: 1920,
    maximumImageHeight: 1080,
    maximumImagePixelCount: 2_073_600,
    requiredDocumentType: "STATUTORY_ID",
    requiredItemRole: "ENTITLEMENT_ID_FRONT",
    lifecycleClassification: "REQUIRED_NOT_STARTED",
    replacementPosture: "REPLACEMENT_ALLOWED",
    readyForReview: false,
    blockingReasonCode: "EVIDENCE_REQUIRED",
    evaluatedAt: "2026-08-05T09:00:00Z",
    ...overrides
  };
}

function routeCalls(fetchMock: ReturnType<typeof vi.fn>, path: string) {
  return fetchMock.mock.calls.filter(([url]) => String(url).includes(path));
}

function firstRouteCall(fetchMock: ReturnType<typeof vi.fn>, path: string) {
  return routeCalls(fetchMock, path)[0];
}

function stubClipboard(writeText: ReturnType<typeof vi.fn>) {
  const originalClipboard = Object.getOwnPropertyDescriptor(navigator, "clipboard");
  Object.defineProperty(navigator, "clipboard", {
    configurable: true,
    value: { writeText }
  });

  return () => {
    if (originalClipboard) {
      Object.defineProperty(navigator, "clipboard", originalClipboard);
    } else {
      Reflect.deleteProperty(navigator, "clipboard");
    }
  };
}

beforeEach(() => {
  vi.stubEnv("VITE_WEBPAY_DEFAULT_SITE_GROUP_ID", "11111111-1111-1111-1111-111111111111");
  vi.stubEnv("VITE_WEBPAY_DEFAULT_SITE_ID", "22222222-2222-2222-2222-222222222222");
  vi.stubEnv("VITE_WEBPAY_DEFAULT_VENDOR_SYSTEM_ID", "afdefaab-6be4-6b25-8f3f-3ad8309662e8");
  documentDownloadMocks.html2canvas.mockReset();
  documentDownloadMocks.addImage.mockReset();
  documentDownloadMocks.save.mockReset();
  documentDownloadMocks.qrToDataUrl.mockReset();
  documentDownloadMocks.html2canvas.mockResolvedValue({
    width: 800,
    height: 2400,
    toDataURL: () => "data:image/png;base64,c2FsZXMtaW52b2ljZQ=="
  });
  documentDownloadMocks.qrToDataUrl.mockResolvedValue("data:image/png;base64,ZXhpdC1xcg==");
  evidenceUploadMocks.upload.mockReset();
  evidenceUploadMocks.upload.mockResolvedValue(statutoryEvidenceResponse({ lifecycleClassification: "VALIDATION_PENDING" }));
  cameraCaptureMocks.createPhoto.mockReset();
  cameraCaptureMocks.createPhoto.mockImplementation(() => new File(["jpeg-bytes"], "id.jpg", { type: "image/jpeg" }));
  providerCheckoutMocks.redirect.mockReset();
  completionNavigationMocks.scrollIntoView.mockReset();
  completionNavigationMocks.matchMedia.mockReset();
  completionNavigationMocks.matchMedia.mockImplementation((query: string) => ({
    matches: false,
    media: query,
    onchange: null,
    addListener: vi.fn(),
    removeListener: vi.fn(),
    addEventListener: vi.fn(),
    removeEventListener: vi.fn(),
    dispatchEvent: vi.fn()
  }));
  vi.stubGlobal("matchMedia", completionNavigationMocks.matchMedia);
  Object.defineProperty(HTMLElement.prototype, "scrollIntoView", {
    configurable: true,
    writable: true,
    value: completionNavigationMocks.scrollIntoView
  });
  localStorage.clear();
  sessionStorage.clear();
});

afterEach(() => {
  cleanup();
  vi.useRealTimers();
  vi.restoreAllMocks();
  vi.unstubAllEnvs();
  vi.unstubAllGlobals();
  if (originalScrollIntoViewDescriptor) {
    Object.defineProperty(HTMLElement.prototype, "scrollIntoView", originalScrollIntoViewDescriptor);
  } else {
    Reflect.deleteProperty(HTMLElement.prototype, "scrollIntoView");
  }
  Object.defineProperty(window, "innerWidth", { configurable: true, value: originalInnerWidth });
  localStorage.clear();
  sessionStorage.clear();
  window.history.pushState({}, "", "/");
});

describe("ExitPass WebPay UI", () => {
  async function selectTicketInput() {
    if (!screen.queryByLabelText(/ticket reference/i)) {
      await userEvent.click(screen.getByRole("button", { name: /^ticket$/i }));
    }
    return screen.getByLabelText(/ticket reference/i);
  }

  async function resolveTicket(ticketReference = "TICKET-001", expectedAmount = "125.00") {
    await userEvent.type(await selectTicketInput(), ticketReference);
    await userEvent.click(screen.getByRole("button", { name: /^continue$/i }));
    expect((await screen.findAllByText(expectedAmount)).length).toBeGreaterThan(0);
  }

  async function continueToPayment() {
    await userEvent.click(screen.getByRole("button", { name: /continue to payment/i }));
  }

  async function captureEvidencePhoto(file = new File(["jpeg-bytes"], "id.jpg", { type: "image/jpeg" })) {
    cameraCaptureMocks.createPhoto.mockReturnValueOnce(file);
    await userEvent.click(screen.getByRole("button", { name: /take evidence photo/i }));
  }

  async function submitBasicStatutoryRequest() {
    await resolveTicket("TICKET-STAT-104");
    await userEvent.click(screen.getByRole("button", { name: /request statutory discount/i }));
    await userEvent.type(screen.getByLabelText(/id no\. \/ control no\./i), "SC00001234");
    await userEvent.click(screen.getByLabelText(/i confirm this request is accurate/i));
    await captureEvidencePhoto();
    await userEvent.click(screen.getByRole("button", { name: /submit for review/i }));
  }

  function expectPaymentMethodsHidden() {
    expect(screen.queryByRole("heading", { name: /^payment method$/i })).not.toBeInTheDocument();
    for (const method of ["QRPh", "GCash", "Maya", "Card"]) {
      expect(screen.queryByRole("radio", { name: new RegExp(`^${method}`, "i") })).not.toBeInTheDocument();
    }
  }

  it("PaymentMethodVisibility_HidesImmediatelyOnRequestAndOnlyExplicitRegularConfirmationRestoresIt", async () => {
    const fetchMock = stubWebPayFetch();
    render(<App />);
    await resolveTicket();
    expect(await screen.findByRole("heading", { name: /^payment method$/i })).toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: /request statutory discount/i }));
    expectPaymentMethodsHidden();
    expect(screen.getByRole("button", { name: /take evidence photo/i })).toBeInTheDocument();
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
    expect(routeCalls(fetchMock, "/v1/webpay/statutory-discounts/decisions")).toHaveLength(0);

    await userEvent.click(screen.getByRole("button", { name: /^cancel$/i }));
    expectPaymentMethodsHidden();
    await userEvent.click(screen.getByRole("button", { name: /pay regular amount/i }));
    expect(screen.getByRole("dialog", { name: /proceed without the parking discount/i })).toBeInTheDocument();
    expectPaymentMethodsHidden();
    await userEvent.keyboard("{Escape}");
    expectPaymentMethodsHidden();
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: /pay regular amount/i }));
    await userEvent.click(screen.getByRole("button", { name: /keep waiting/i }));
    expectPaymentMethodsHidden();
    await userEvent.click(screen.getByRole("button", { name: /pay regular amount/i }));
    await userEvent.click(screen.getByRole("button", { name: /continue with regular payment/i }));
    expect(screen.getByRole("heading", { name: /^payment method$/i })).toBeInTheDocument();
    for (const method of ["QRPh", "GCash", "Maya", "Card"]) {
      expect(screen.getByRole("radio", { name: new RegExp(`^${method}`, "i") })).toBeInTheDocument();
    }
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);

    await userEvent.click(screen.getByRole("button", { name: /request statutory discount/i }));
    expectPaymentMethodsHidden();
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
  });

  it("PaymentMethodVisibility_RemainsHiddenDuringSubmissionAndPendingReview", async () => {
    const baseFetch = stubWebPayFetch();
    let releaseSubmit!: () => void;
    const submitting = new Promise<void>((resolve) => { releaseSubmit = resolve; });
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      if (url.endsWith("/v1/webpay/statutory-discounts/decisions") && init?.method === "POST") {
        await submitting;
      }
      return baseFetch(url, init);
    }));
    render(<App />);
    await submitBasicStatutoryRequest();
    expect(screen.getByRole("button", { name: /submit for review/i })).toBeDisabled();
    expectPaymentMethodsHidden();
    await act(async () => { releaseSubmit(); });
    expect(await screen.findByRole("heading", { name: /awaiting review|evidence processing/i })).toBeInTheDocument();
    expectPaymentMethodsHidden();
    expect(routeCalls(baseFetch, "/v1/webpay/payment-intents")).toHaveLength(0);
  });

  it.each(["visible action", "form submission"] as const)(
    "RegularPaymentChoice_CancelledStatutoryFormCannotBypassConfirmationThrough %s",
    async (action) => {
      const fetchMock = stubWebPayFetch();
      render(<App />);
      await resolveTicket();
      await screen.findByRole("heading", { name: /^payment method$/i });
      await userEvent.click(screen.getByRole("button", { name: /request statutory discount/i }));
      await userEvent.click(screen.getByRole("button", { name: /^cancel$/i }));
      expectPaymentMethodsHidden();

      const continueButton = screen.getByRole("button", { name: /^continue to payment$/i });
      if (action === "visible action") {
        await userEvent.click(continueButton);
      } else {
        await act(async () => { fireEvent.submit(continueButton.closest("form")!); });
      }
      await act(async () => {});

      expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
      expect(providerCheckoutMocks.redirect).not.toHaveBeenCalled();
      expectPaymentMethodsHidden();
      if (action === "visible action") {
        expect(continueButton).toBeDisabled();
      } else {
        expect(screen.getByRole("alert")).toHaveTextContent(/pay regular amount.*confirm/i);
      }
    }
  );

  it("RegularPaymentChoice_CancelledRequestRequiresConfirmationThenSeparatePaymentAction", async () => {
    const fetchMock = stubWebPayFetch();
    render(<App />);
    await resolveTicket();
    await screen.findByRole("heading", { name: /^payment method$/i });
    await userEvent.click(screen.getByRole("button", { name: /request statutory discount/i }));
    await userEvent.click(screen.getByRole("button", { name: /^cancel$/i }));
    expect(screen.getByRole("button", { name: /^continue to payment$/i })).toBeDisabled();

    await userEvent.click(screen.getByRole("button", { name: /pay regular amount/i }));
    await userEvent.click(screen.getByRole("button", { name: /continue with regular payment/i }));
    expect(screen.getByRole("heading", { name: /^payment method$/i })).toBeInTheDocument();
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
    expect(providerCheckoutMocks.redirect).not.toHaveBeenCalled();

    await userEvent.click(screen.getByRole("button", { name: /^continue to payment$/i }));
    await waitFor(() => expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1));
    expect(providerCheckoutMocks.redirect).toHaveBeenCalledTimes(1);
  });

  it("PaymentMethodVisibility_DoesNotFlashWhileRediscoveredRequestDetailsAreLoading", async () => {
    const baseFetch = stubWebPayFetch({ statutoryRediscoveryPayload: statutoryPendingLifecycleRediscoveryResponse() });
    let releaseRead!: () => void;
    const loading = new Promise<void>((resolve) => { releaseRead = resolve; });
    const fetchMock = vi.fn(async (url: string, init?: RequestInit) => {
      if (url.includes("/v1/webpay/statutory-discounts/decisions/") && init?.method === "GET") {
        await loading;
      }
      return baseFetch(url, init);
    });
    vi.stubGlobal("fetch", fetchMock);
    render(<App />);
    await resolveTicket();
    await waitFor(() => expect(fetchMock.mock.calls.some(([url, init]) =>
      url.includes("/v1/webpay/statutory-discounts/decisions/") && init?.method === "GET")).toBe(true));
    expectPaymentMethodsHidden();
    await act(async () => { releaseRead(); });
    expect(await screen.findByText(/existing statutory discount request was restored/i)).toBeInTheDocument();
    expectPaymentMethodsHidden();
    expect(routeCalls(baseFetch, "/v1/webpay/payment-intents")).toHaveLength(0);
  });

  it("defaults to Plate lookup and focuses the plate input while preserving Ticket selection", async () => {
    stubWebPayFetch();

    render(<App />);

    const plateInput = screen.getByLabelText(/plate number/i);
    expect(plateInput).toHaveFocus();
    expect(screen.queryByLabelText(/ticket reference/i)).not.toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: /^ticket$/i }));

    expect(screen.getByLabelText(/ticket reference/i)).toBeInTheDocument();
    expect(screen.queryByLabelText(/plate number/i)).not.toBeInTheDocument();
  });

  it("uses Ticket lookup when an explicit ticket deep link is present", () => {
    window.history.pushState({}, "", "/?ticketReference=DEEPLINK-TICKET-001");
    stubWebPayFetch();

    render(<App />);

    expect(screen.getByLabelText(/ticket reference/i)).toHaveValue("DEEPLINK-TICKET-001");
    expect(screen.queryByLabelText(/plate number/i)).not.toBeInTheDocument();
  });

  it("WebPay_WhenStatutoryFormOpens_ExplainsAutomaticMaskingWithoutManualAsteriskInstructions", async () => {
    stubWebPayFetch();

    render(<App />);

    await resolveTicket("TICKET-STAT-104");
    await userEvent.click(screen.getByRole("button", { name: /request statutory discount/i }));

    expect(screen.getByLabelText(/id no\. \/ control no\./i)).toBeInTheDocument();
    expect(screen.getByText(/webpay masks the reference automatically/i)).toBeInTheDocument();
    expect(screen.queryByText(/use a masked reference with asterisks/i)).not.toBeInTheDocument();
    expect(screen.getByText("Submit Senior Citizen or PWD ID for review. Discount remains unavailable until reviewed and approved.")).toBeInTheDocument();
    expect(screen.getByText("A photo of the beneficiary's ID is required for review and approval. JPEG or PNG only.")).toBeInTheDocument();
    expect(screen.queryByLabelText(/id document type/i)).not.toBeInTheDocument();
    expect(screen.queryByLabelText(/issuing authority/i)).not.toBeInTheDocument();
    expect(screen.queryByLabelText(/date of birth/i)).not.toBeInTheDocument();
    expect(screen.queryByLabelText(/expiry date/i)).not.toBeInTheDocument();
  });

  it("WebPay_OnMobile_HidesTheGlobalPaymentCtaThroughoutEvidenceCaptureAndRequiresConfirmationAfterCancel", async () => {
    const originalInnerWidth = window.innerWidth;
    Object.defineProperty(window, "innerWidth", { configurable: true, value: 390 });
    stubWebPayFetch();
    render(<App />);

    await resolveTicket("TICKET-MOBILE-CAPTURE");
    expect(screen.getByRole("button", { name: /continue to payment/i })).toBeEnabled();

    await userEvent.click(screen.getByRole("button", { name: /request statutory discount/i }));
    expect(screen.queryByRole("button", { name: /continue to payment/i })).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: /take evidence photo/i })).toBeEnabled();

    await captureEvidencePhoto();
    expect(screen.getByRole("button", { name: /retake evidence photo/i })).toBeEnabled();
    expect(screen.getByRole("button", { name: /submit for review/i })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /continue to payment/i })).not.toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: /^cancel$/i }));
    expect(screen.getByRole("button", { name: /continue to payment/i })).toBeDisabled();
    expectPaymentMethodsHidden();
    Object.defineProperty(window, "innerWidth", { configurable: true, value: originalInnerWidth });
  });

  it("requires a selected JPEG or PNG before the statutory decision is submitted", async () => {
    const fetchMock = stubWebPayFetch();
    render(<App />);
    await resolveTicket("TICKET-PHOTO-REQUIRED");
    await userEvent.click(screen.getByRole("button", { name: /request statutory discount/i }));
    await userEvent.click(screen.getByLabelText(/i confirm this request is accurate/i));

    const submit = screen.getByRole("button", { name: /submit for review/i });
    expect(submit).toBeDisabled();
    expect(routeCalls(fetchMock, "/v1/webpay/statutory-discounts/decisions")).toHaveLength(0);

    await captureEvidencePhoto(new File(["pdf"], "id.pdf", { type: "application/pdf" }));
    expect(submit).toBeDisabled();
    expect(routeCalls(fetchMock, "/v1/webpay/statutory-discounts/decisions")).toHaveLength(0);

    await captureEvidencePhoto();
    expect(submit).toBeEnabled();
  });

  it("allows a blank optional ID and completes the protected photo upload before showing review status", async () => {
    const fetchMock = stubWebPayFetch({ statutoryEvidencePayload: statutoryEvidenceResponse({ lifecycleClassification: "VALIDATION_PENDING" }) });
    let completeUpload: (value: unknown) => void = () => undefined;
    evidenceUploadMocks.upload.mockReturnValueOnce(new Promise((resolve) => { completeUpload = resolve; }));
    render(<App />);
    await resolveTicket("TICKET-OPTIONAL-ID");
    await userEvent.click(screen.getByRole("button", { name: /request statutory discount/i }));
    await userEvent.click(screen.getByLabelText(/i confirm this request is accurate/i));
    await captureEvidencePhoto(new File(["png-bytes"], "id.png", { type: "image/png" }));
    await userEvent.click(screen.getByRole("button", { name: /submit for review/i }));

    await waitFor(() => expect(evidenceUploadMocks.upload).toHaveBeenCalledTimes(1));
    const decisionPost = firstRouteCall(fetchMock, "/v1/webpay/statutory-discounts/decisions");
    const body = JSON.parse((decisionPost[1] as RequestInit).body as string);
    expect(body.maskedIdReference).toBe("");
    expect(body).not.toHaveProperty("idControlReference");
    expect(body).not.toHaveProperty("birthDate");
    expect(body).not.toHaveProperty("expiryDate");
    expect(body).not.toHaveProperty("idDocumentType");
    expect(body).not.toHaveProperty("issuingAuthority");
    expect(screen.queryByRole("heading", { name: /awaiting review/i })).not.toBeInTheDocument();
    completeUpload(statutoryEvidenceResponse({ lifecycleClassification: "VALIDATION_PENDING" }));
    expect(await screen.findByRole("heading", { name: /evidence processing/i })).toBeInTheDocument();
    expect(screen.getByText("Senior Citizen")).toBeInTheDocument();
  });

  it("retries a failed photo upload against the same statutory decision", async () => {
    const fetchMock = stubWebPayFetch();
    evidenceUploadMocks.upload.mockRejectedValueOnce(new Error("Photo upload failed safely."));
    render(<App />);
    await resolveTicket("TICKET-RETRY-PHOTO");
    await userEvent.click(screen.getByRole("button", { name: /request statutory discount/i }));
    await userEvent.click(screen.getByLabelText(/i confirm this request is accurate/i));
    await captureEvidencePhoto();
    await userEvent.click(screen.getByRole("button", { name: /submit for review/i }));

    expect(await screen.findByRole("alert")).toHaveTextContent("Photo upload failed safely.");
    expect(screen.queryByRole("heading", { name: /awaiting review/i })).not.toBeInTheDocument();
    expect(routeCalls(fetchMock, "/v1/webpay/statutory-discounts/decisions").filter((call) => (call[1] as RequestInit)?.method === "POST")).toHaveLength(1);

    await userEvent.click(screen.getByRole("button", { name: /submit for review/i }));
    await waitFor(() => expect(evidenceUploadMocks.upload).toHaveBeenCalledTimes(2));
    expect(evidenceUploadMocks.upload.mock.calls[1][0]).toBe(evidenceUploadMocks.upload.mock.calls[0][0]);
    expect(routeCalls(fetchMock, "/v1/webpay/statutory-discounts/decisions").filter((call) => (call[1] as RequestInit)?.method === "POST")).toHaveLength(1);
  });

  it("keeps a four-character ID visible while submitting its authoritative value", async () => {
    const fetchMock = stubWebPayFetch();
    render(<App />);
    await resolveTicket("TICKET-FOUR-ID");
    await userEvent.click(screen.getByRole("button", { name: /request statutory discount/i }));
    await userEvent.type(screen.getByLabelText(/id no\. \/ control no\./i), "AB12");
    await userEvent.click(screen.getByLabelText(/i confirm this request is accurate/i));
    expect(screen.getByLabelText(/id no\. \/ control no\./i)).toHaveValue("AB12");
    await captureEvidencePhoto();
    await userEvent.click(screen.getByRole("button", { name: /submit for review/i }));
    await waitFor(() => expect(routeCalls(fetchMock, "/v1/webpay/statutory-discounts/decisions").filter((call) => (call[1] as RequestInit)?.method === "POST")).toHaveLength(1));
    const body = JSON.parse((firstRouteCall(fetchMock, "/v1/webpay/statutory-discounts/decisions")[1] as RequestInit).body as string);
    expect(body.idControlReference).toBe("AB12");
    expect(body.maskedIdReference).toBe("AB12");
  });

  it("WebPay_WhenEnterPressedInTicketInput_ResolvesSessionOnly", async () => {
    const fetchMock = stubWebPayFetch();

    render(<App />);

    await userEvent.type(await selectTicketInput(), "TICKET-TEST-027{Enter}");

    expect(await screen.findByText("Parking Session Summary")).toBeInTheDocument();
    expect(fetchMock.mock.calls.filter(([url]) => String(url).includes("/v1/webpay/parking-session"))).toHaveLength(1);
    expect(fetchMock.mock.calls.some(([url]) => String(url).includes("/v1/webpay/payment-intents"))).toBe(false);
  });

  it("WebPay_WhenEnterPressedInPlateInput_ResolvesSessionOnly", async () => {
    const fetchMock = stubWebPayFetch();

    render(<App />);

    await userEvent.click(screen.getByRole("button", { name: /plate/i }));
    await userEvent.type(screen.getByLabelText(/plate number/i), "ABC 1234{Enter}");

    expect(await screen.findByText("Parking Session Summary")).toBeInTheDocument();
    expect(fetchMock.mock.calls.filter(([url]) => String(url).includes("/v1/webpay/parking-session"))).toHaveLength(1);
    expect(fetchMock.mock.calls.some(([url]) => String(url).includes("/v1/webpay/payment-intents"))).toBe(false);
  });

  it("WebPay_WhenInitialContinueClicked_ResolvesSessionBeforePaymentIntent", async () => {
    const fetchMock = stubWebPayFetch();

    render(<App />);

    await userEvent.type(await selectTicketInput(), "TICKET-TEST-027");
    await userEvent.click(screen.getByRole("button", { name: /^continue$/i }));

    expect(await screen.findByText("Parking Session Summary")).toBeInTheDocument();
    expect(screen.getAllByText("125.00").length).toBeGreaterThan(0);
    expect(fetchMock.mock.calls.filter(([url]) => String(url).includes("/v1/webpay/parking-session"))).toHaveLength(1);
    expect(fetchMock.mock.calls.some(([url]) => String(url).includes("/v1/webpay/payment-intents"))).toBe(false);
  });

  it("WebPay_WhenBothEntitlementsAreCovered_ShowsStatutoryRequestAction", async () => {
    stubWebPayFetch({
      statutoryAvailabilityPayload: statutoryAvailabilityResponse({
        coveredEntitlementTypes: ["SENIOR_CITIZEN", "PWD"]
      })
    });

    render(<App />);
    await resolveTicket("TICKET-COVERED-BOTH");

    expect(await screen.findByText("Parking discount request available")).toBeInTheDocument();
    await userEvent.click(screen.getByRole("button", { name: /request statutory discount/i }));
    const entitlementSelect = screen.getByLabelText(/benefit type/i);
    expect(entitlementSelect).toHaveTextContent("Senior Citizen");
    expect(entitlementSelect).toHaveTextContent("PWD");
    expect(screen.queryByRole("button", { name: /continue to payment/i })).not.toBeInTheDocument();
  });

  it("WebPay_WhenOnlySeniorCitizenIsCovered_HidesPwdOption", async () => {
    stubWebPayFetch({
      statutoryAvailabilityPayload: statutoryAvailabilityResponse({
        coveredEntitlementTypes: ["SENIOR_CITIZEN"]
      })
    });

    render(<App />);
    await resolveTicket("TICKET-COVERED-SENIOR");
    await screen.findByText("Parking discount request available");
    await userEvent.click(screen.getByRole("button", { name: /request statutory discount/i }));

    const entitlementSelect = screen.getByLabelText(/benefit type/i);
    expect(entitlementSelect).toHaveTextContent("Senior Citizen");
    expect(entitlementSelect).not.toHaveTextContent("PWD");
    expect(screen.queryByRole("button", { name: /continue to payment/i })).not.toBeInTheDocument();
  });

  it("WebPay_WhenOnlyPwdIsCovered_HidesSeniorCitizenOption", async () => {
    stubWebPayFetch({
      statutoryAvailabilityPayload: statutoryAvailabilityResponse({
        coveredEntitlementTypes: ["PWD"]
      })
    });

    render(<App />);
    await resolveTicket("TICKET-COVERED-PWD");
    await screen.findByText("Parking discount request available");
    await userEvent.click(screen.getByRole("button", { name: /request statutory discount/i }));

    const entitlementSelect = screen.getByLabelText(/benefit type/i);
    await waitFor(() => expect(entitlementSelect).toHaveValue("PWD"));
    expect(entitlementSelect).toHaveTextContent("PWD");
    expect(entitlementSelect).not.toHaveTextContent("Senior Citizen");
  });

  it("WebPay_WhenNoOrdinanceCoverage_HidesStatutoryControlsAndPreservesOrdinaryPayment", async () => {
    stubWebPayFetch({
      statutoryAvailabilityPayload: statutoryAvailabilityResponse({
        availabilityStatus: "NO_APPLICABLE_LOCAL_ORDINANCE",
        statutoryParkingBenefitAvailable: false,
        coveredEntitlementTypes: [],
        safeReasonCode: "NO_APPLICABLE_LOCAL_ORDINANCE"
      })
    });

    render(<App />);
    await resolveTicket("TICKET-NO-COVERAGE");

    expect(await screen.findByText("Parking discount request not available")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /request statutory discount/i })).not.toBeInTheDocument();
    expect(screen.queryByLabelText(/entitlement type/i)).not.toBeInTheDocument();
    expect(screen.queryByLabelText(/id document type/i)).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: /continue to payment/i })).toBeEnabled();
  });

  it("WebPay_WhenAvailabilityIsTemporarilyUnavailable_HidesStatutoryControlsAndKeepsPaymentAvailable", async () => {
    stubWebPayFetch({
      statutoryAvailabilityOk: false,
      statutoryAvailabilityStatus: 503,
      statutoryAvailabilityPayload: {
        errorCode: "WEBPAY_STATUTORY_AVAILABILITY_TEMPORARILY_UNAVAILABLE",
        message: "Parking privilege availability is temporarily unavailable. You may continue with the regular parking amount or try again shortly.",
        retryable: true,
        correlationId: "77777777-7777-7777-7777-777777777777"
      }
    });

    render(<App />);
    await resolveTicket("TICKET-AVAILABILITY-UNAVAILABLE");

    expect(await screen.findByText("Parking discount availability unavailable")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /request statutory discount/i })).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: /check availability/i })).toBeEnabled();
    expect(screen.getByRole("button", { name: /continue to payment/i })).toBeEnabled();
    expect(screen.queryByText(/central pms/i)).not.toBeInTheDocument();
    expect(screen.queryByText(/httpclient/i)).not.toBeInTheDocument();
  });

  it("WebPay_WhenLookupInputIsInvalid_RejectsClientSide", async () => {
    const fetchMock = stubWebPayFetch();

    render(<App />);

    await userEvent.type(await selectTicketInput(), "@@");
    await userEvent.click(screen.getByRole("button", { name: /^continue$/i }));

    expect(await screen.findByRole("alert")).toHaveTextContent("Enter a valid ticket reference.");
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it("WebPay_WhenLiveTariffResolved_ShowsNormalCustomerPresentationAndCreatesPaymentIntent", async () => {
    const liveResponse = {
      ...successResponse,
      sessionSource: "LIVE_VENDOR",
      degraded: false,
      payableBasisAvailable: true,
      tariffSource: "LIVE_VENDOR",
      tariffVersion: "PITX-L3-CAR-V1",
      manualExitRequired: false,
      vehicleTypeCode: "CAR"
    };
    const fetchMock = stubWebPayFetch({ resolvePayload: liveResponse });

    render(<App />);

    await resolveTicket("TICKET-TEST-027");
    expect(screen.getByText("Parking Session Summary")).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: /parking fee/i })).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: /customer information/i })).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: /payment method/i })).toBeInTheDocument();
    expect(screen.queryByText("Tariff Version")).not.toBeInTheDocument();
    expect(document.body).not.toHaveTextContent(/projection|continuity|degraded|fallback|hikcentral|tariff source|manual exit required/i);
    expect(screen.queryByText("PaymentRequired")).not.toBeInTheDocument();
    await continueToPayment();

    await waitFor(() => expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1));
    expect(routeCalls(fetchMock, "/v1/webpay/parking-session")).toHaveLength(1);
    const paymentIntentCall = firstRouteCall(fetchMock, "/v1/webpay/payment-intents");
    const paymentIntentBody = JSON.parse(paymentIntentCall[1]?.body as string) as Record<string, unknown>;
    expect(paymentIntentBody.tariffSnapshotId).toBe(liveResponse.tariffSnapshotId);
    expect(paymentIntentBody.expectedAmountMinorUnits).toBe(liveResponse.amountMinorUnits);
  });

  it("WebPay_WhenProjectionSessionResolved_ShowsSessionAndBlocksFinancialWorkUntilLiveRetrySucceeds", async () => {
    const projectedResponse = {
      parkingSessionId: null,
      tariffSnapshotId: null,
      sessionFound: true,
      sessionSource: "VENDOR_SESSION_PROJECTION",
      degraded: true,
      payableBasisAvailable: false,
      siteGroupId: successResponse.siteGroupId,
      siteId: successResponse.siteId,
      vendorSystemId: successResponse.vendorSystemId,
      siteName: "PITX Level 3",
      ticketReference: "1474119573147",
      plateNumber: "ABC1147",
      entryTime: "2026-10-05T08:00:00+08:00",
      parkingStatus: "ACTIVE",
      paymentStatus: null,
      amountMinorUnits: null,
      currency: null,
      vendorSessionProjectionId: "455bfa51-98b3-4fbf-9efb-336339596a34",
      projectionStatus: "ACTIVE",
      correlationId: successResponse.correlationId
    };
    const liveResponse = {
      ...successResponse,
      sessionFound: true,
      sessionSource: "LIVE_VENDOR",
      degraded: false,
      payableBasisAvailable: true,
      ticketReference: "1474119573147",
      plateNumber: "ABC1147"
    };
    const fetchMock = stubWebPayFetch({ resolvePayloads: [projectedResponse, liveResponse] });

    render(<App />);
    await userEvent.type(await selectTicketInput(), "1474119573147");
    await userEvent.click(screen.getByRole("button", { name: /^continue$/i }));

    expect(await screen.findByText("ABC1147")).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: /^parking fee temporarily unavailable$/i })).toBeInTheDocument();
    expect(document.body).not.toHaveTextContent(/projection|continuity|degraded|fallback|hikcentral|tariff source|manual exit required/i);
    expect(screen.queryByRole("heading", { name: /payment method/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /customer information/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /continue to payment/i })).not.toBeInTheDocument();
    expect(routeCalls(fetchMock, "/v1/webpay/statutory-discounts/availability")).toHaveLength(0);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);

    await userEvent.click(screen.getByRole("button", { name: /^try again$/i }));

    expect(await screen.findByRole("heading", { name: /payment method/i })).toBeInTheDocument();
    expect(document.body).not.toHaveTextContent(/projection|continuity|degraded|fallback|hikcentral|tariff source|manual exit required/i);
    expect(routeCalls(fetchMock, "/v1/webpay/parking-session")).toHaveLength(2);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
  });

  it("WebPay_WhenProjectionHasContinuityPayableBasis_ShowsFeeAndAllowsNormalPayment", async () => {
    const continuityResponse = {
      ...successResponse,
      sessionFound: true,
      sessionSource: "VENDOR_SESSION_PROJECTION",
      degraded: true,
      payableBasisAvailable: true,
      tariffSource: "EXITPASS_CONTINUITY",
      tariffVersion: "EXITPASS-CONTINUITY:PITX-L3-CAR-V1",
      manualExitRequired: true,
      siteName: "PITX Level 3",
      vehicleTypeCode: "CAR",
      ticketReference: "1474119573147",
      plateNumber: "ABC1147",
      amountMinorUnits: 10000,
      currency: "PHP"
    };
    const fetchMock = stubWebPayFetch({ resolvePayload: continuityResponse });

    render(<App />);
    await resolveTicket("1474119573147", "100.00");

    expect(screen.getByRole("heading", { name: "PITX Level 3" })).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: /^parking fee$/i })).toBeInTheDocument();
    expect(screen.getByText("CAR")).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: /customer information/i })).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: /payment method/i })).toBeInTheDocument();
    expect(screen.getAllByText("PHP 100.00").length).toBeGreaterThan(0);
    expect(screen.queryByText("Tariff Version")).not.toBeInTheDocument();
    expect(screen.queryByText("EXITPASS-CONTINUITY:PITX-L3-CAR-V1")).not.toBeInTheDocument();
    expect(screen.queryByText(/site continuity tariff/i)).not.toBeInTheDocument();
    expect(screen.queryByText(/fee calculated using the site parking tariff/i)).not.toBeInTheDocument();
    expect(document.body).not.toHaveTextContent(/projection|continuity|degraded|fallback|hikcentral|tariff source|manual exit required/i);

    expect(continuityResponse.sessionSource).toBe("VENDOR_SESSION_PROJECTION");
    expect(continuityResponse.tariffSource).toBe("EXITPASS_CONTINUITY");
    expect(continuityResponse.tariffVersion).toBe("EXITPASS-CONTINUITY:PITX-L3-CAR-V1");
    expect(continuityResponse.degraded).toBe(true);
    expect(continuityResponse.manualExitRequired).toBe(true);

    await continueToPayment();

    await waitFor(() => expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1));
    const paymentIntentBody = JSON.parse(firstRouteCall(fetchMock, "/v1/webpay/payment-intents")[1]?.body as string) as Record<string, unknown>;
    expect(paymentIntentBody.tariffSnapshotId).toBe(continuityResponse.tariffSnapshotId);
    expect(paymentIntentBody.expectedAmountMinorUnits).toBe(10000);
  });

  it("WebPay_WhenDisplayedPayableBasisExists_ContinueToPaymentDoesNotResolveAgain", async () => {
    const displayedBasis = {
      ...successResponse,
      tariffSnapshotId: "99999999-9999-9999-9999-999999999999",
      amountMinorUnits: 9900
    };
    const fetchMock = stubWebPayFetch({ resolvePayload: displayedBasis });

    render(<App />);

    await resolveTicket("TICKET-DISPLAYED-001", "99.00");
    await continueToPayment();

    await waitFor(() => expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1));
    expect(routeCalls(fetchMock, "/v1/webpay/parking-session")).toHaveLength(1);
    const paymentIntentCall = firstRouteCall(fetchMock, "/v1/webpay/payment-intents");
    const paymentIntentBody = JSON.parse(paymentIntentCall[1]?.body as string) as Record<string, unknown>;
    expect(paymentIntentBody.tariffSnapshotId).toBe(displayedBasis.tariffSnapshotId);
    expect(paymentIntentBody.expectedAmountMinorUnits).toBe(displayedBasis.amountMinorUnits);
  });

  it("WebPay_WhenSessionResolved_DoesNotRenderCouponEntryControls", async () => {
    const fetchMock = stubWebPayFetch();

    render(<App />);

    await resolveTicket("TICKET-COUPON-001");

    expect(screen.queryByLabelText(/coupon code/i)).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /apply coupon/i })).not.toBeInTheDocument();
    expect(fetchMock.mock.calls.map((call) => String(call[0]))).not.toContainEqual(expect.stringContaining("/v1/public/coupons/apply"));
  });

  it("WebPay_WhenSessionResolved_ShowsOptionalEditableSalesInvoiceCustomerFields", async () => {
    stubWebPayFetch();
    render(<App />);

    expect(screen.queryByRole("heading", { name: /customer information/i })).not.toBeInTheDocument();
    await resolveTicket("TICKET-CUSTOMER-001");

    expect(screen.getByRole("heading", { name: /customer information/i })).toBeInTheDocument();
    expect(screen.getByText("Optional")).toBeInTheDocument();
    expect(screen.getByLabelText(/customer name/i)).toBeEnabled();
    expect(screen.getByLabelText(/^address$/i)).toBeEnabled();
    expect(screen.getByLabelText(/^tin$/i)).toBeEnabled();
    expect(screen.getByLabelText(/business style/i)).toBeEnabled();
    expect(screen.queryByLabelText(/OSCA ID No/i)).not.toBeInTheDocument();
  });

  it("WebPay_WhenCanonicalCustomerInformationExists_ShowsPresenceWithoutReturningOrResubmittingPii", async () => {
    const fetchMock = stubWebPayFetch({
      resolvePayload: { ...successResponse, customerInformationSubmitted: true }
    });
    render(<App />);

    await resolveTicket("TICKET-CUSTOMER-CANONICAL");

    expect(screen.getByRole("heading", { name: /customer information/i })).toBeInTheDocument();
    expect(screen.getByText("Customer information already provided.")).toBeInTheDocument();
    expect(screen.queryByLabelText(/customer name/i)).not.toBeInTheDocument();
    expect(screen.queryByLabelText(/^address$/i)).not.toBeInTheDocument();
    expect(screen.queryByLabelText(/^tin$/i)).not.toBeInTheDocument();
    expect(screen.queryByLabelText(/business style/i)).not.toBeInTheDocument();

    await continueToPayment();

    await waitFor(() => expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1));
    const body = JSON.parse(firstRouteCall(fetchMock, "/v1/webpay/payment-intents")[1]?.body as string);
    expect(body).not.toHaveProperty("invoiceCustomerInformation");
  });

  it("WebPay_WhenSessionResolved_RendersCustomerInformationBeforeStatutoryDiscount", async () => {
    stubWebPayFetch();
    render(<App />);

    await resolveTicket("TICKET-CUSTOMER-ORDER");

    const customerHeading = screen.getByRole("heading", { name: /customer information/i });
    const statutoryHeading = screen.getByRole("heading", { name: /senior citizen or pwd request/i });
    expect(customerHeading.compareDocumentPosition(statutoryHeading) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });

  it("WebPay_WhenSameSessionIsResolved_RestoresItsCustomerInformationDraft", async () => {
    saveInvoiceCustomerInformationDraft(successResponse.parkingSessionId, {
      customerName: "Juan Dela Cruz",
      address: "Paranaque City",
      tin: "123-456-789-000",
      businessStyle: "Juan Parking Services",
      statutoryIdNumber: ""
    });
    stubWebPayFetch();
    render(<App />);

    await resolveTicket("TICKET-CUSTOMER-RESTORE");

    expect(screen.getByLabelText(/customer name/i)).toHaveValue("Juan Dela Cruz");
    expect(screen.getByLabelText(/^address$/i)).toHaveValue("Paranaque City");
    expect(screen.getByLabelText(/^tin$/i)).toHaveValue("123-456-789-000");
    expect(screen.getByLabelText(/business style/i)).toHaveValue("Juan Parking Services");
  });

  it("WebPay_WhenLookupIsIntentionallyReplaced_ClearsTheActiveSessionDraft", async () => {
    stubWebPayFetch();
    render(<App />);
    await resolveTicket("TICKET-CUSTOMER-CLEAR");

    await userEvent.type(screen.getByLabelText(/customer name/i), "Juan Dela Cruz");
    await waitFor(() => expect(
      loadInvoiceCustomerInformationDraft(successResponse.parkingSessionId)?.customerName
    ).toBe("Juan Dela Cruz"));

    await userEvent.clear(screen.getByLabelText(/ticket reference/i));

    expect(loadInvoiceCustomerInformationDraft(successResponse.parkingSessionId)).toBeNull();
    expect(screen.queryByRole("heading", { name: /customer information/i })).not.toBeInTheDocument();
  });

  it("WebPay_WhenStatutoryReviewLifecycleChanges_PreservesCustomerInformation", async () => {
    const fetchMock = stubWebPayFetch();
    render(<App />);
    await resolveTicket("TICKET-CUSTOMER-STATUTORY");

    await userEvent.type(screen.getByLabelText(/customer name/i), "Juan Dela Cruz");
    await userEvent.type(screen.getByLabelText(/^address$/i), "Paranaque City");
    await userEvent.type(screen.getByLabelText(/^tin$/i), "123-456-789-000");
    await userEvent.type(screen.getByLabelText(/business style/i), "Juan Parking Services");
    await userEvent.click(screen.getByRole("button", { name: /request statutory discount/i }));

    expect(screen.getByLabelText(/customer name/i)).toHaveValue("Juan Dela Cruz");
    await userEvent.click(screen.getByLabelText(/i confirm this request is accurate/i));
    await captureEvidencePhoto();
    await userEvent.click(screen.getByRole("button", { name: /submit for review/i }));

    expect(await screen.findByRole("heading", { name: /awaiting review/i })).toBeInTheDocument();
    expect(screen.getByLabelText(/customer name/i)).toHaveValue("Juan Dela Cruz");
    expect(screen.getByLabelText(/^address$/i)).toHaveValue("Paranaque City");
    expect(screen.getByLabelText(/^tin$/i)).toHaveValue("123-456-789-000");
    expect(screen.getByLabelText(/business style/i)).toHaveValue("Juan Parking Services");
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
  });

  it("WebPay_WhenCustomerInformationEntered_CarriesTrimmedFieldsAndPreservesPayableAmount", async () => {
    const fetchMock = stubWebPayFetch();
    render(<App />);
    await resolveTicket("TICKET-CUSTOMER-002");

    await userEvent.type(screen.getByLabelText(/customer name/i), "  Juan Dela Cruz  ");
    await userEvent.type(screen.getByLabelText(/^address$/i), "  Cebu City  ");
    await userEvent.type(screen.getByLabelText(/^tin$/i), "  123-456-789-000  ");
    await userEvent.type(screen.getByLabelText(/business style/i), "  Juan Parking Services  ");
    await continueToPayment();

    await waitFor(() => expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1));
    const body = JSON.parse(firstRouteCall(fetchMock, "/v1/webpay/payment-intents")[1]?.body as string);
    expect(body.invoiceCustomerInformation).toEqual({
      customerName: "Juan Dela Cruz",
      address: "Cebu City",
      tin: "123-456-789-000",
      businessStyle: "Juan Parking Services",
      statutoryIdNumber: ""
    });
    expect(body.expectedAmountMinorUnits).toBe(successResponse.amountMinorUnits);
  });

  it("WebPay_WhenApprovedStatutoryBenefitExists_ShowsAndCarriesStatutoryInvoiceIdWithoutCreatingEntitlement", async () => {
    const fetchMock = stubWebPayFetch({
      resolvePayload: { ...successResponse, statutoryDiscountStatus: "APPROVED" }
    });
    render(<App />);
    await resolveTicket("TICKET-CUSTOMER-APPROVED");

    const statutoryId = screen.getByLabelText(/OSCA ID No\. \/ PWD ID No\./i);
    await userEvent.type(statutoryId, "  OSCA-12345  ");
    await continueToPayment();

    await waitFor(() => expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1));
    const body = JSON.parse(firstRouteCall(fetchMock, "/v1/webpay/payment-intents")[1]?.body as string);
    expect(body.invoiceCustomerInformation.statutoryIdNumber).toBe("OSCA-12345");
    expect(fetchMock.mock.calls.filter(([url]) => String(url).endsWith("/statutory-discounts/decisions"))).toHaveLength(0);
  });

  it("WebPay_WhenStatutoryStatusPendingFromBackend_BlocksPaymentInitiation", async () => {
    const fetchMock = stubWebPayFetch({
      resolvePayload: {
        ...successResponse,
        statutoryDiscountStatus: "PENDING_OPERATOR_VALIDATION"
      }
    });

    render(<App />);

    await resolveTicket("TICKET-STAT-001");
    expect(screen.queryByLabelText(/evidence reference/i)).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /request statutory discount/i })).not.toBeInTheDocument();
    expect(screen.getByText("Pending operator validation.")).toBeInTheDocument();
    expect(screen.getByText("Please ask the parking site operator to validate your Senior Citizen or PWD discount before payment.")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /discount review pending/i })).not.toBeInTheDocument();

    expect(routeCalls(fetchMock, "/v1/webpay/parking-session")).toHaveLength(1);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
    expect(fetchMock.mock.calls.map((call) => String(call[0]))).not.toContainEqual(expect.stringContaining("/v1/public/discounts/statutory/validate"));
    expect(completionNavigationMocks.scrollIntoView).not.toHaveBeenCalled();
  });

  it("WebPay_WhenSessionResolved_AllowsSeniorCitizenRequestThroughPaymentOrchestratorOnly", async () => {
    const fetchMock = stubWebPayFetch();

    render(<App />);

    await resolveTicket("TICKET-STAT-101");
    await userEvent.click(screen.getByRole("button", { name: /request statutory discount/i }));
    expect(screen.queryByText(/Entitlement details for review/i)).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: /take evidence photo/i })).toBeInTheDocument();

    await userEvent.selectOptions(screen.getByLabelText(/benefit type/i), "SENIOR_CITIZEN");
    await userEvent.type(screen.getByLabelText(/id no\. \/ control no\./i), "SC00001234");
    await userEvent.click(screen.getByLabelText(/i confirm this request is accurate/i));
    await captureEvidencePhoto();
    await userEvent.click(screen.getByRole("button", { name: /submit for review/i }));

    await waitFor(() =>
      expect(fetchMock.mock.calls.some((call) => String(call[0]).endsWith("/v1/webpay/statutory-discounts/decisions"))).toBe(true)
    );
    const statutoryCall = fetchMock.mock.calls.find((call) => String(call[0]).endsWith("/v1/webpay/statutory-discounts/decisions"))!;
    const body = JSON.parse((statutoryCall[1] as RequestInit).body as string);
    const headers = (statutoryCall[1] as RequestInit).headers as Record<string, string>;
    expect((statutoryCall[1] as RequestInit).method).toBe("POST");
    expect(headers["Idempotency-Key"]).toContain("webpay-statutory-discount-decision");
    expect(headers["X-Correlation-Id"]).toBeTruthy();
    expect(body.entitlementType).toBe("SENIOR_CITIZEN");
    expect(body.parkingSessionId).toBe(successResponse.parkingSessionId);
    expect(body.originalTariffSnapshotId).toBe(successResponse.tariffSnapshotId);
    expect(body.idControlReference).toBe("SC00001234");
    expect(body.maskedIdReference).toBe("******1234");
    expect(body.evidenceCaptureRequested).toBe(true);
    expect(body).not.toHaveProperty("idDocumentType");
    expect(body).not.toHaveProperty("issuingAuthority");
    expect(body).not.toHaveProperty("expiryDate");
    expect(evidenceUploadMocks.upload).toHaveBeenCalledWith(statutoryDecisionCommandId, expect.objectContaining({ name: "id.jpg" }));
    expect(body).not.toHaveProperty("sourceChannel");
    expect(body).not.toHaveProperty("reviewerUserId");
    expect(body).not.toHaveProperty("reviewerAttestation");
    expect(body).not.toHaveProperty("operatorDeviceBindingId");
    expect(body).not.toHaveProperty("operatorShiftId");
    expect(body).not.toHaveProperty("statutoryDiscountAmountMinorUnits");
    expect(body).not.toHaveProperty("vatAmountMinorUnits");
    expect(body).not.toHaveProperty("finalPayableAmountMinorUnits");
    expect(screen.queryByRole("button", { name: /statutory discount pending/i })).not.toBeInTheDocument();
    expect(fetchMock.mock.calls.map((call) => String(call[0]))).not.toContainEqual(expect.stringContaining("/apply-payable-basis"));
    expect(fetchMock.mock.calls.map((call) => String(call[0]))).not.toContainEqual(expect.stringContaining("/v1/statutory-discounts/decisions"));
  });

  it("WebPay_WhenPolicyIsResidentOnly_RequiresAndSubmitsResidencyConfirmation", async () => {
    const fetchMock = stubWebPayFetch({
      statutoryAvailabilityPayload: statutoryAvailabilityResponse({ residencyRequirement: "RESIDENT_ONLY" })
    });

    render(<App />);
    await resolveTicket("TICKET-PITX-RESIDENT");
    await userEvent.click(screen.getByRole("button", { name: /request statutory discount/i }));
    await userEvent.type(screen.getByLabelText(/id no\. \/ control no\./i), "SC00001234");
    await userEvent.click(screen.getByLabelText(/i confirm this request is accurate/i));
    await captureEvidencePhoto();

    const submit = screen.getByRole("button", { name: /submit for review/i });
    expect(submit).toBeDisabled();
    await userEvent.click(screen.getByLabelText(/beneficiary is a resident/i));
    expect(submit).toBeEnabled();
    await userEvent.click(submit);

    const decisionPosts = () => routeCalls(fetchMock, "/v1/webpay/statutory-discounts/decisions")
      .filter((call) => (call[1] as RequestInit)?.method === "POST");
    await waitFor(() => expect(decisionPosts()).toHaveLength(1));
    const body = JSON.parse((decisionPosts()[0][1] as RequestInit).body as string);
    expect(body.beneficiaryResidencySatisfied).toBe(true);
  });

  it("WebPay_WhenPolicyAllowsNonResidents_DoesNotRequireResidencyConfirmation", async () => {
    stubWebPayFetch({
      statutoryAvailabilityPayload: statutoryAvailabilityResponse({ residencyRequirement: "NON_RESIDENT_ALLOWED" })
    });

    render(<App />);
    await resolveTicket("TICKET-PITX-NON-RESIDENT");
    await userEvent.click(screen.getByRole("button", { name: /request statutory discount/i }));

    expect(screen.queryByLabelText(/beneficiary is a resident/i)).not.toBeInTheDocument();
  });

  it("WebPay_WhenAuthoritativeAvailabilityRequiresEvidence_RequestsCaptureAndBootstrapsI016AfterDecision", async () => {
    const fetchMock = stubWebPayFetch({
      statutoryAvailabilityPayload: statutoryAvailabilityResponse({
        requiredEvidenceTypes: [{
          evidenceType: "STATUTORY_ID",
          requirementStatus: "REQUIRED",
          safeRequirementLabel: "Entitlement photo",
          safeRequirementNotes: "Choose a clear photo."
        }]
      })
    });
    render(<App />);

    await submitBasicStatutoryRequest();

    const decisionCall = firstRouteCall(fetchMock, "/v1/webpay/statutory-discounts/decisions");
    const body = JSON.parse((decisionCall[1] as RequestInit).body as string);
    expect(body.evidenceCaptureRequested).toBe(true);
    expect(await screen.findByRole("button", { name: /take evidence photo/i })).toBeInTheDocument();
    expect(routeCalls(fetchMock, "/v1/webpay/statutory-discounts/evidence/bootstrap")).toHaveLength(1);
    expect(screen.getByRole("button", { name: /pay regular amount/i })).toBeInTheDocument();
  });

  it("WebPay_WhenManualServiceAuthPendingReviewReadbackIsRetryable_RendersAwaitingReviewNotUnavailable", async () => {
    const manualPendingReviewPayload = statutoryDecisionResponse({
      statutoryDiscountDecisionCommandId: "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",
      requestReference: "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb",
      decisionCommandStatus: "AWAITING_REVIEW",
      decisionResultStatus: "NOT_DECIDED",
      applicationCommandStatus: "NOT_REQUESTED",
      applicationResultClassification: "NOT_REQUESTED",
      payableBasisReady: false,
      payableBasisReadinessStatus: "AWAITING_REVIEW",
      payableBasisReadinessAction: "POLL_READBACK",
      retryable: true,
      recoveryClassification: "PENDING_REVIEW",
      recoveryAction: "POLL_READBACK",
      safeErrorCode: null,
      overallResultClassification: "PENDING_REVIEW",
      currency: "PHP",
      correlationId: "11111111-1111-4111-8111-111111111111"
    });
    const fetchMock = stubWebPayFetch({
      statutorySubmitPayload: manualPendingReviewPayload,
      statutoryReadPayload: manualPendingReviewPayload
    });

    render(<App />);

    await submitBasicStatutoryRequest();

    expect(await screen.findByRole("heading", { name: /awaiting review/i })).toBeInTheDocument();
    expect(screen.getAllByText(/parking discount request was received and is awaiting review/i)).toHaveLength(1);
    expect(document.body).not.toHaveTextContent("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
    expect(document.body).not.toHaveTextContent("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    expect(document.body).not.toHaveTextContent("11111111-1111-4111-8111-111111111111");
    expect(document.body).not.toHaveTextContent(successResponse.parkingSessionId);
    expect(document.body).not.toHaveTextContent(successResponse.siteId);
    expect(document.body).not.toHaveTextContent(successResponse.siteGroupId);
    expect(screen.getByText(formatCustomerSupportReference("11111111-1111-4111-8111-111111111111")!)).toBeInTheDocument();
    await waitFor(() => expect(
      routeCalls(fetchMock, `/v1/webpay/statutory-discounts/decisions/${statutoryDecisionCommandId}`).length
    ).toBeGreaterThan(0));
    expect(screen.getByText(/checking statutory discount status automatically/i)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /refresh status/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /status temporarily unavailable/i })).not.toBeInTheDocument();
    expect(screen.queryByText(/statutory discount status is temporarily unavailable/i)).not.toBeInTheDocument();
    expect(screen.queryByText(/CentralPmsStatutoryDiscountDecisionSubmit/i)).not.toBeInTheDocument();
    expect(screen.queryByText(/statutory-discounts\.decision\.submit\.webpay/i)).not.toBeInTheDocument();
    expect(screen.queryByText(/stack trace/i)).not.toBeInTheDocument();
      expect(screen.queryByRole("button", { name: /statutory discount pending/i })).not.toBeInTheDocument();

    expect(fetchMock.mock.calls.some((call) => String(call[0]).includes(`/v1/webpay/statutory-discounts/decisions/${statutoryDecisionCommandId}`))).toBe(true);
  });

  it("WebPay_WhenAwaitingReviewIsRediscovered_RendersCanonicalStatusOnlyOnceAlongsidePolling", async () => {
    stubWebPayFetch({
      statutoryRediscoveryPayload: statutoryPendingLifecycleRediscoveryResponse(),
      statutoryReadPayload: statutoryDecisionResponse(),
      statutoryEvidencePayload: statutoryEvidenceResponse({ lifecycleClassification: "REVIEWABLE", readyForReview: true })
    });
    render(<App />);

    await resolveTicket("TICKET-STAT-REDISCOVER-REVIEWABLE");

    expect(await screen.findByRole("heading", { name: /awaiting review/i })).toBeInTheDocument();
    expect(screen.getAllByText(/parking discount request was received and is awaiting review/i)).toHaveLength(1);
    expect(screen.getByText(/checking statutory discount status automatically/i)).toBeInTheDocument();
    expect(screen.getByText(/existing statutory discount request was restored/i)).toBeInTheDocument();
  });

  it("WebPay_WhenPendingLifecycleRediscoveryFindsExistingDecision_RestoresPendingPanelAndContinuationWithoutNewDecision", async () => {
    const fetchMock = stubWebPayFetch({
      statutoryRediscoveryPayload: statutoryPendingLifecycleRediscoveryResponse(),
      statutoryReadPayload: statutoryDecisionResponse()
    });

    render(<App />);

    await resolveTicket("TICKET-STAT-REDISCOVER");

    expect(await screen.findByRole("heading", { name: /evidence processing/i })).toBeInTheDocument();
    expect(screen.getByText("Senior Citizen")).toBeInTheDocument();
    expect(await screen.findByRole("button", { name: /take evidence photo/i })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /^upload photo$/i })).toBeInTheDocument();
    expect(screen.getByText(/existing statutory discount request was restored/i)).toBeInTheDocument();
    expect(screen.getByRole("link", { name: /this continuation link/i })).toHaveAttribute(
      "href",
      "https://pay.example.test/privilege-review/opaque-existing"
    );
    expect(screen.getByRole("button", { name: /pay regular amount/i })).toBeInTheDocument();

    const rediscoveryCall = firstRouteCall(fetchMock, "/v1/webpay/statutory-discounts/pending-lifecycle/rediscover");
    const rediscoveryBody = JSON.parse((rediscoveryCall[1] as RequestInit).body as string);
    const rediscoveryHeaders = (rediscoveryCall[1] as RequestInit).headers as Record<string, string>;
    expect(rediscoveryBody.lookupMode).toBe("PARKING_SESSION_ID");
    expect(rediscoveryBody.parkingSessionId).toBe(successResponse.parkingSessionId);
    expect(rediscoveryBody.siteId).toBe(successResponse.siteId);
    expect(rediscoveryBody.siteGroupId).toBe(successResponse.siteGroupId);
    expect(rediscoveryBody).not.toHaveProperty("ticketReference");
    expect(rediscoveryBody).not.toHaveProperty("plateNumber");
    expect(rediscoveryHeaders["X-Correlation-Id"]).toBeTruthy();
    expect(rediscoveryHeaders).not.toHaveProperty("X-ExitPass-Service-Identity-Id");
    expect(rediscoveryHeaders).not.toHaveProperty("X-ExitPass-Permissions");
    expect(rediscoveryHeaders).not.toHaveProperty("Authorization");

    expect(routeCalls(fetchMock, `/v1/webpay/statutory-discounts/decisions/${statutoryDecisionCommandId}`).length).toBeGreaterThanOrEqual(1);
    expect(routeCalls(fetchMock, "/v1/webpay/statutory-discounts/decisions").filter((call) => (call[1] as RequestInit)?.method === "POST")).toHaveLength(0);
    expect(routeCalls(fetchMock, "/apply-payable-basis")).toHaveLength(0);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
  });

  it("WebPay_WhenPlateReentered_RediscoversPendingRequestAndRestoresRequiredPhotoCapture", async () => {
    stubWebPayFetch({
      statutoryRediscoveryPayload: statutoryPendingLifecycleRediscoveryResponse(),
      statutoryReadPayload: statutoryDecisionResponse(),
      statutoryEvidencePayload: statutoryEvidenceResponse({
        lifecycleClassification: "ITEM_CREATED",
        readyForReview: false
      })
    });
    render(<App />);

    await userEvent.click(screen.getByRole("button", { name: "Plate" }));
    await userEvent.type(screen.getByLabelText(/plate number/i), "ABC1234");
    await userEvent.click(screen.getByRole("button", { name: /^continue$/i }));

    expect(await screen.findByRole("heading", { name: /evidence processing/i })).toBeInTheDocument();
    expect(await screen.findByRole("button", { name: /take evidence photo/i })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /^upload photo$/i })).toBeInTheDocument();
  });

  it("WebPay_WhenPlateReentered_RediscoversAndRendersTheExistingAppliedZeroPayableRequest", async () => {
    const applied = zeroPayableStatutoryDecisionResponse();
    const fetchMock = stubWebPayFetch({
      statutoryRediscoveryPayload: statutoryPendingLifecycleRediscoveryResponse({
        decisionStatus: "APPROVED",
        payableBasisStatus: "READY",
        lifecycleState: "APPLIED",
        retryable: false
      }),
      statutoryReadPayload: applied
    });
    render(<App />);

    await userEvent.click(screen.getByRole("button", { name: "Plate" }));
    await userEvent.type(screen.getByLabelText(/plate number/i), "ABC1234");
    await userEvent.click(screen.getByRole("button", { name: /^continue$/i }));

    expect(await screen.findByRole("heading", { name: /full parking discount applied/i })).toBeInTheDocument();
    expect(screen.getAllByText("LGU ordinance benefit").some((label) => label.parentElement?.textContent?.includes("-PHP 89.29"))).toBe(true);
    expect(screen.getAllByText("Total amount payable").some((label) => label.parentElement?.textContent?.includes("PHP 0.00"))).toBe(true);
    expect(screen.queryByRole("heading", { name: /payment method/i })).not.toBeInTheDocument();
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
    expect(routeCalls(fetchMock, "/apply-payable-basis")).toHaveLength(0);
  });

  it("WebPay_WhenZeroPayableFiscalAndExitAreCanonical_PresentsInvoiceAndExitWithoutPayment", async () => {
    const applied = {
      ...zeroPayableStatutoryDecisionResponse(),
      exitAuthorization: {
        exitAuthorizationId: "12121212-1212-4121-8121-121212121212",
        parkingSessionId: successResponse.parkingSessionId,
        tariffSnapshotId: "99999999-9999-4999-8999-999999999999",
        completionBasis: "ZERO_PAYABLE_STATUTORY_FINALITY",
        authorizationStatus: "ISSUED",
        issuedAt: "2026-09-21T00:00:00Z",
        expirationTimestamp: "2030-09-21T00:15:00Z"
      }
    };
    const fetchMock = stubWebPayFetch({
      statutoryRediscoveryPayload: statutoryPendingLifecycleRediscoveryResponse({
        decisionStatus: "APPROVED", payableBasisStatus: "READY", lifecycleState: "APPLIED", retryable: false
      }),
      statutoryReadPayload: applied,
      statutoryReceiptPayload: {
        ...salesInvoicePresentationResponse,
        authoritativePresentation: {
          ...salesInvoicePresentationResponse.authoritativePresentation,
          canonicalText: canonicalSalesInvoiceText
            .replace("TYPE                          CARD", "TYPE           NO PAYMENT REQUIRED")
            .replace("AMOUNT DUE                  125.00", "AMOUNT DUE                    0.00")
            .replace("TOTAL PAID                  125.00", "TOTAL PAID                    0.00")
        }
      }
    });
    render(<App />);

    await userEvent.click(screen.getByRole("button", { name: "Plate" }));
    await userEvent.type(screen.getByLabelText(/plate number/i), "ABC1234");
    await userEvent.click(screen.getByRole("button", { name: /^continue$/i }));

    expect(await screen.findByText("Transaction complete")).toBeInTheDocument();
    expect(screen.getByText("Proceed to exit")).toBeInTheDocument();
    expect(await screen.findByRole("heading", { name: "Sales Invoice" })).toBeInTheDocument();
    expect(screen.getByLabelText("Printable Sales Invoice")).toHaveTextContent("NO PAYMENT REQUIRED");
    expect(routeCalls(fetchMock, "/v1/webpay/statutory-applications/")).toHaveLength(1);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
    expect(screen.queryByRole("button", { name: /continue to payment/i })).not.toBeInTheDocument();
  });

  it("WebPay_OnNarrowMobileViewport_NavigatesToTheAuthoritativeZeroPayableCompletionWithoutPayment", async () => {
    Object.defineProperty(window, "innerWidth", { configurable: true, value: 390 });
    completionNavigationMocks.matchMedia.mockImplementation((query: string) => ({
      matches: query === "(prefers-reduced-motion: reduce)",
      media: query,
      onchange: null,
      addListener: vi.fn(),
      removeListener: vi.fn(),
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
      dispatchEvent: vi.fn()
    }));
    const fetchMock = stubWebPayFetch({
      statutoryRediscoveryPayload: statutoryPendingLifecycleRediscoveryResponse({
        decisionStatus: "APPROVED",
        payableBasisStatus: "READY",
        lifecycleState: "APPLIED",
        retryable: false
      }),
      statutoryReadPayload: zeroPayableStatutoryDecisionResponse()
    });

    render(<App />);
    await userEvent.click(screen.getByRole("button", { name: "Plate" }));
    await userEvent.type(screen.getByLabelText(/plate number/i), "ABC1234");
    await userEvent.click(screen.getByRole("button", { name: /^continue$/i }));

    const completion = await screen.findByLabelText("Statutory completion");
    await waitFor(() => expect(document.activeElement).toBe(completion));
    expect(completion).toHaveAttribute("tabindex", "-1");
    expect(completion).toHaveTextContent("PHP 0.00");
    expect(completion).toHaveTextContent("No payment required");
    expect(completionNavigationMocks.scrollIntoView).toHaveBeenCalledTimes(1);
    expect(completionNavigationMocks.scrollIntoView).toHaveBeenCalledWith({
      behavior: "auto",
      block: "start"
    });
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
  });

  it.each([
    ["EXPIRED", "Exit authorization expired. Contact parking support before exiting."],
    ["CONSUMED", "Exit authorization has already been used."],
    ["INVALIDATED", "Exit authorization is no longer valid. Contact parking support before exiting."]
  ])("WebPay_WhenZeroPayableExitAuthorizationIs%s_PresentsTheAuthoritativeStatus", async (authorizationStatus, expectedMessage) => {
    const applied = {
      ...zeroPayableStatutoryDecisionResponse(),
      exitAuthorization: {
        exitAuthorizationId: "12121212-1212-4121-8121-121212121212",
        parkingSessionId: successResponse.parkingSessionId,
        tariffSnapshotId: "99999999-9999-4999-8999-999999999999",
        completionBasis: "ZERO_PAYABLE_STATUTORY_FINALITY",
        authorizationStatus,
        issuedAt: "2026-09-21T00:00:00Z",
        expirationTimestamp: "2030-09-21T00:15:00Z"
      }
    };
    stubWebPayFetch({
      statutoryRediscoveryPayload: statutoryPendingLifecycleRediscoveryResponse({
        decisionStatus: "APPROVED", payableBasisStatus: "READY", lifecycleState: "APPLIED", retryable: false
      }),
      statutoryReadPayload: applied
    });
    render(<App />);

    await userEvent.click(screen.getByRole("button", { name: "Plate" }));
    await userEvent.type(screen.getByLabelText(/plate number/i), "ABC1234");
    await userEvent.click(screen.getByRole("button", { name: /^continue$/i }));

    expect(await screen.findByText(expectedMessage)).toBeInTheDocument();
    expect(screen.queryByText("Exit authorization is being prepared.")).not.toBeInTheDocument();
    expect(screen.queryByText("Proceed to exit")).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /^exit qr code$/i })).not.toBeInTheDocument();
  });

  it("WebPay_WhenPendingLifecycleRediscoveryHasNoActiveLifecycle_DoesNotFabricatePendingState", async () => {
    const fetchMock = stubWebPayFetch({
      statutoryRediscoveryPayload: statutoryPendingLifecycleRediscoveryResponse({
        classification: "NO_ACTIVE_LIFECYCLE",
        statutoryDecisionId: null,
        statutoryDecisionCommandId: null,
        requestReference: null,
        opaqueContinuationReference: null,
        opaqueContinuationUrl: null,
        retryable: false
      })
    });

    render(<App />);

    await resolveTicket("TICKET-NO-ACTIVE-LIFECYCLE");

    expect(await screen.findByRole("button", { name: /continue to payment/i })).toBeEnabled();
    expect(screen.queryByRole("heading", { name: /awaiting review/i })).not.toBeInTheDocument();
    expect(screen.queryByText(/continuation link/i)).not.toBeInTheDocument();
    expect(routeCalls(fetchMock, "/v1/webpay/statutory-discounts/pending-lifecycle/rediscover")).toHaveLength(1);
    expect(routeCalls(fetchMock, "/v1/webpay/statutory-discounts/decisions").filter((call) => (call[1] as RequestInit)?.method === "POST")).toHaveLength(0);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
  });

  it("WebPay_WhenPendingLifecycleRediscoveryIsUnavailable_ShowsSafeRetryWithoutNewDecision", async () => {
    const fetchMock = stubWebPayFetch({
      statutoryRediscoveryPayload: {
        errorCode: "WEBPAY_STATUTORY_REQUEST_TEMPORARILY_UNAVAILABLE",
        message: "The parking discount request could not be checked right now. Please try again.",
        retryable: true,
        correlationId: "77777777-7777-7777-7777-777777777777"
      },
      statutoryRediscoveryOk: false,
      statutoryRediscoveryStatus: 503
    });

    render(<App />);

    await resolveTicket("TICKET-REDISCOVERY-UNAVAILABLE");

    expect(await screen.findByText(/existing statutory discount request could not be checked/i)).toBeInTheDocument();
    expect(screen.queryByText(/authenticated Central PMS/i)).not.toBeInTheDocument();
    expect(screen.queryByText(/X-ExitPass-Permissions/i)).not.toBeInTheDocument();
    expect(routeCalls(fetchMock, "/v1/webpay/statutory-discounts/decisions").filter((call) => (call[1] as RequestInit)?.method === "POST")).toHaveLength(0);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
  });

  it("WebPay_WhenPendingReviewCustomerCancelsRegularPaymentWarning_KeepsReviewPendingWithoutPaymentIntent", async () => {
    const fetchMock = stubWebPayFetch();

    render(<App />);

    await submitBasicStatutoryRequest();
    expectPaymentMethodsHidden();
    await userEvent.type(screen.getByLabelText(/customer name/i), "Juan Dela Cruz");
    const payRegular = await screen.findByRole("button", { name: /pay regular amount/i });
    await waitFor(() => expect(payRegular).toBeEnabled(), { timeout: 6000 });
    expect(payRegular).toHaveClass("primary-button", "regular-payment-button");
    expect(payRegular).not.toHaveClass("ghost-button");
    expect(screen.getByRole("button", { name: /upload replacement photo/i })).not.toHaveClass("primary-button");
    expect(screen.getByRole("button", { name: /refresh evidence status/i })).not.toHaveClass("primary-button");
    await userEvent.click(payRegular);

    expect(screen.getByRole("dialog", { name: /proceed without the parking discount/i })).toBeInTheDocument();
    expectPaymentMethodsHidden();
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
    expect(screen.getByText(/approval after payment will not automatically refund or retroactively adjust/i)).toBeInTheDocument();
    await userEvent.click(screen.getByRole("button", { name: /keep waiting/i }));

    expect(screen.queryByRole("dialog", { name: /proceed without the parking discount/i })).not.toBeInTheDocument();
    expect(screen.getByRole("heading", { name: /awaiting review/i })).toBeInTheDocument();
    expectPaymentMethodsHidden();
    expect(screen.getByLabelText(/customer name/i)).toHaveValue("Juan Dela Cruz");
    expect(fetchMock.mock.calls.filter((call) => String(call[0]).includes("/v1/webpay/payment-intents"))).toHaveLength(0);
  });

  it("WebPay_WhenPendingReviewCustomerConfirmsRegularPayment_ReturnsToEditableOrdinaryPaymentBeforeCreatingIntent", async () => {
    const fetchMock = stubWebPayFetch();

    render(<App />);

    await submitBasicStatutoryRequest();
    expectPaymentMethodsHidden();
    await userEvent.type(screen.getByLabelText(/customer name/i), "Juan Dela Cruz");
    await userEvent.type(screen.getByLabelText(/^address$/i), "Paranaque City");
    await userEvent.type(screen.getByLabelText(/^tin$/i), "123-456-789-000");
    await userEvent.type(screen.getByLabelText(/business style/i), "Juan Parking Services");
    const payRegular = await screen.findByRole("button", { name: /pay regular amount/i });
    await waitFor(() => expect(payRegular).toBeEnabled(), { timeout: 6000 });
    await userEvent.click(payRegular);
    expectPaymentMethodsHidden();
    await userEvent.click(screen.getByRole("button", { name: /continue with regular payment/i }));

    await waitFor(() => expect(screen.queryByRole("dialog", { name: /proceed without the parking discount/i })).not.toBeInTheDocument());
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
    expect(routeCalls(fetchMock, "/v1/webpay/parking-session")).toHaveLength(1);
    expect(screen.queryByRole("heading", { name: /awaiting review/i })).not.toBeInTheDocument();
    expect(screen.queryByText(/checking statutory discount status automatically/i)).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /upload replacement photo/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /refresh evidence status/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /pay regular amount/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /payment already started/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("link", { name: /continue existing payment/i })).not.toBeInTheDocument();
    expect(screen.getByRole("heading", { name: /payment method/i })).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: /customer information/i })).toBeInTheDocument();
    expect(screen.getByLabelText(/customer name/i)).toBeEnabled();
    expect(screen.getByLabelText(/customer name/i)).not.toHaveAttribute("readonly");

    for (const label of ["QRPh", "GCash", "Maya", "Card"]) {
      const method = screen.getByRole("radio", { name: new RegExp(`^${label}`, "i") });
      await userEvent.click(method);
      expect(method).toBeChecked();
    }
    await userEvent.click(screen.getByRole("radio", { name: /^Maya/i }));
    expect(screen.getAllByRole("button", { name: /continue to payment/i })).toHaveLength(1);
    expect(screen.queryByRole("link", { name: /continue to payment/i })).not.toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: /continue to payment/i }));
    await waitFor(() => expect(providerCheckoutMocks.redirect).toHaveBeenCalledWith("https://payments.test/handoff"));
    expect(screen.queryByText(/payment handoff ready/i)).not.toBeInTheDocument();
    expect(routeCalls(fetchMock, "/v1/webpay/parking-session").length).toBeGreaterThanOrEqual(2);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1);

    const paymentIntentCall = firstRouteCall(fetchMock, "/v1/webpay/payment-intents");
    const body = JSON.parse((paymentIntentCall[1] as RequestInit).body as string);
    expect(body.paymentMethod).toBe("MAYA");
    expect(body.expectedAmountMinorUnits).toBe(successResponse.amountMinorUnits);
    expect(body.expectedCurrency).toBe(successResponse.currency);
    expect(body.tariffSnapshotId).toBe(successResponse.tariffSnapshotId);
    expect(body.invoiceCustomerInformation).toEqual({
      customerName: "Juan Dela Cruz",
      address: "Paranaque City",
      tin: "123-456-789-000",
      businessStyle: "Juan Parking Services",
      statutoryIdNumber: ""
    });
    expect(body).not.toHaveProperty("statutoryDiscountDecisionCommandId");
    expect(body).not.toHaveProperty("statutoryDiscountPayableBasisApplicationCommandId");
    expect(screen.getByRole("heading", { name: /customer information/i })).toBeInTheDocument();
    expect(screen.getByLabelText(/customer name/i)).toHaveValue("Juan Dela Cruz");
    expect(screen.getByLabelText(/customer name/i)).toHaveAttribute("readonly");
    expect(screen.getByLabelText(/^address$/i)).toHaveValue("Paranaque City");
    expect(screen.getByLabelText(/^tin$/i)).toHaveValue("123-456-789-000");
    expect(screen.getByLabelText(/business style/i)).toHaveValue("Juan Parking Services");
    expect(screen.getByText(/these details were submitted for your sales invoice/i)).toBeInTheDocument();
    expect(screen.queryByText(/payment handoff ready/i)).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /continue to payment/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("link", { name: /continue to payment/i })).not.toBeInTheDocument();
  });

  it("WebPay_WhenRegularAmountChangesBeforePendingReviewPayment_RequiresRenewedConfirmation", async () => {
    let resolveCount = 0;
    const changedResolve = {
      ...successResponse,
      tariffSnapshotId: "12121212-1212-4121-8121-121212121212",
      amountMinorUnits: 13000
    };
    const fetchMock = vi.fn(async (url: string, init?: RequestInit) => {
      const isResolve = url.includes("/v1/webpay/parking-session");
      const isAvailability = url.endsWith("/v1/webpay/statutory-discounts/availability");
      const isRediscovery = url.endsWith("/v1/webpay/statutory-discounts/pending-lifecycle/rediscover");
      const isStatutorySubmit = url.endsWith("/v1/webpay/statutory-discounts/decisions") && init?.method === "POST";
      const isStatutoryRead = url.includes("/v1/webpay/statutory-discounts/decisions/") && init?.method === "GET";
      return {
        ok: true,
        status: 200,
        json: async () => {
          if (isResolve) {
            resolveCount += 1;
            return resolveCount === 1 ? successResponse : changedResolve;
          }
          if (isAvailability) {
            return statutoryAvailabilityResponse();
          }
          if (isRediscovery) {
            return statutoryPendingLifecycleRediscoveryResponse({ classification: "NO_ACTIVE_LIFECYCLE" });
          }
          if (isStatutorySubmit || isStatutoryRead) {
            return statutoryDecisionResponse();
          }
          return { ...successResponse, ...changedResolve };
        }
      };
    });
    vi.stubGlobal("fetch", fetchMock);

    render(<App />);

    await submitBasicStatutoryRequest();
    const payRegular = await screen.findByRole("button", { name: /pay regular amount/i });
    await waitFor(() => expect(payRegular).toBeEnabled(), { timeout: 6000 });
    await userEvent.click(payRegular);
    await userEvent.click(screen.getByRole("button", { name: /continue with regular payment/i }));

    expect(screen.getByRole("heading", { name: /payment method/i })).toBeInTheDocument();
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);

    await userEvent.click(screen.getByRole("button", { name: /continue to payment/i }));
    expect(await screen.findByText(/regular parking amount changed before payment/i)).toBeInTheDocument();
    expect(screen.getAllByText(/PHP 130.00/i).length).toBeGreaterThan(0);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);

    await userEvent.click(screen.getByRole("button", { name: /continue with regular payment/i }));
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
    expect(screen.getByRole("heading", { name: /payment method/i })).toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: /continue to payment/i }));
    await waitFor(() => expect(providerCheckoutMocks.redirect).toHaveBeenCalledWith("https://payments.test/handoff"));

    const paymentIntentCall = firstRouteCall(fetchMock, "/v1/webpay/payment-intents");
    const body = JSON.parse((paymentIntentCall[1] as RequestInit).body as string);
    expect(body.expectedAmountMinorUnits).toBe(13000);
    expect(body.tariffSnapshotId).toBe(changedResolve.tariffSnapshotId);
    expect(body).not.toHaveProperty("statutoryDiscountDecisionCommandId");
  });

  it("WebPay_WhenRegularPaymentMeetsPreExistingActiveAttempt_PreservesRecoveryOnlyAfterOrdinaryContinue", async () => {
    const fetchMock = stubWebPayFetch({
      intentOk: false,
      intentStatus: 409,
      intentPayload: {
        ...activePaymentAttemptConflict,
        handoff: {
          type: "Redirect",
          resumePaymentUrl: "https://payments.test/existing"
        }
      }
    });

    render(<App />);
    await submitBasicStatutoryRequest();
    const payRegular = await screen.findByRole("button", { name: /pay regular amount/i });
    await waitFor(() => expect(payRegular).toBeEnabled(), { timeout: 6000 });
    await userEvent.click(payRegular);
    await userEvent.click(screen.getByRole("button", { name: /continue with regular payment/i }));

    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
    expect(screen.queryByRole("heading", { name: /payment already started/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("link", { name: /continue existing payment/i })).not.toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: /continue to payment/i }));

    expect(await screen.findByRole("heading", { name: /payment already started/i })).toBeInTheDocument();
    expect(screen.getByRole("link", { name: /continue existing payment/i })).toHaveAttribute(
      "href",
      "https://payments.test/existing"
    );
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1);
  });

  it("WebPay_WhenLocalValidationRecoveryResetParamPresent_ClearsOnlyStatutoryRecoveryBeforeLoad", () => {
    const staleRecovery = createStatutoryRecoveryRecord({
      parkingSessionId: successResponse.parkingSessionId,
      entitlementType: "SENIOR_CITIZEN",
      stage: "DECISION_SUBMITTING",
      decisionIdempotencyKey: "stale-decision-key"
    });
    localStorage.setItem(statutoryRecoveryStorageKey, JSON.stringify(staleRecovery));
    localStorage.setItem("exitpass:webpay:unrelated-local-state", "keep");
    window.history.pushState({}, "", "/?ticketReference=WEBPAY-STAT-SERVICE-AUTH-001&webpayStatutoryRecoveryReset=1");
    stubWebPayFetch();

    render(<App />);

    expect(localStorage.getItem(statutoryRecoveryStorageKey)).toBeNull();
    expect(localStorage.getItem("exitpass:webpay:unrelated-local-state")).toBe("keep");
    expect(screen.queryByText(/another page may be submitting this statutory discount request/i)).not.toBeInTheDocument();
    expect(screen.getByLabelText(/ticket reference/i)).toHaveValue("WEBPAY-STAT-SERVICE-AUTH-001");
  });

  it("WebPay_WhenPwdRequestSubmitted_EntersPendingReviewAndPreventsDuplicateSubmit", async () => {
    const fetchMock = stubWebPayFetch();

    render(<App />);

    await resolveTicket("TICKET-STAT-102");
    await userEvent.click(screen.getByRole("button", { name: /request statutory discount/i }));
    await userEvent.selectOptions(screen.getByLabelText(/benefit type/i), "PWD");
    await userEvent.type(screen.getByLabelText(/id no\. \/ control no\./i), "PW00005678");
    await userEvent.click(screen.getByLabelText(/i confirm this request is accurate/i));
    await captureEvidencePhoto();
    const submit = screen.getByRole("button", { name: /submit for review/i });
    await userEvent.dblClick(submit);

    await screen.findByRole("heading", { name: /awaiting review/i });
    const statutoryPosts = fetchMock.mock.calls.filter((call) => String(call[0]).endsWith("/v1/webpay/statutory-discounts/decisions"));
    expect(statutoryPosts).toHaveLength(1);
    const body = JSON.parse((statutoryPosts[0][1] as RequestInit).body as string);
    expect(body.entitlementType).toBe("PWD");
    expect(screen.getAllByText(/parking discount request was received and is awaiting review/i)).toHaveLength(1);
    expect(screen.queryByRole("button", { name: /statutory discount pending/i })).not.toBeInTheDocument();
  });

  it("WebPay_WhenFullIdReferenceEntered_PreservesAuthoritativeValueAndMasksPresentation", async () => {
    const fetchMock = stubWebPayFetch();

    render(<App />);

    await resolveTicket("TICKET-STAT-103");
    await userEvent.click(screen.getByRole("button", { name: /request statutory discount/i }));
    const idInput = screen.getByLabelText(/id no\. \/ control no\./i);
    await userEvent.type(idInput, "123456789012");
    await userEvent.click(screen.getByLabelText(/i confirm this request is accurate/i));
    await captureEvidencePhoto();
    await userEvent.click(screen.getByRole("button", { name: /submit for review/i }));

    await screen.findByRole("heading", { name: /awaiting review/i });
    const statutoryPosts = fetchMock.mock.calls.filter((call) => String(call[0]).endsWith("/statutory-discounts/decisions"));
    expect(statutoryPosts).toHaveLength(1);
    const body = JSON.parse((statutoryPosts[0][1] as RequestInit).body as string);
    expect(body.idControlReference).toBe("123456789012");
    expect(body.maskedIdReference).toBe("********9012");
    expect(document.body.innerHTML).not.toContain("123456789012");
    expect(JSON.stringify(localStorage)).not.toContain("123456789012");
  });

  it("WebPay_WhenIdReferenceTooShort_BlocksBeforeApiCallAndClearsTheValue", async () => {
    const fetchMock = stubWebPayFetch();

    render(<App />);

    await resolveTicket("TICKET-STAT-103");
    await userEvent.click(screen.getByRole("button", { name: /request statutory discount/i }));
    const idInput = screen.getByLabelText(/id no\. \/ control no\./i);
    await userEvent.type(idInput, "AB1");
    await userEvent.tab();

    expect(idInput).toHaveValue("");
    expect(await screen.findByRole("alert")).toHaveTextContent(/at least 4 characters/i);
    expect(document.body.innerHTML).not.toContain("AB1");
    expect(fetchMock.mock.calls.filter((call) => String(call[0]).includes("/statutory-discounts/decisions"))).toHaveLength(0);
  });

  it("WebPay_WhenPollingReadbackReturnsApplicationRequired_ShowsAutomaticProcessingWithoutParkerAction", async () => {
    const applicationProcessing = statutoryDecisionResponse({
      statutoryDiscountPayableBasisApplicationCommandId: "cccccccc-cccc-4ccc-8ccc-cccccccccccc",
      decisionCommandStatus: "COMPLETED",
      decisionResultStatus: "APPROVED",
      applicationCommandStatus: "PROCESSING",
      applicationResultClassification: "PROCESSING",
      payableBasisReadinessStatus: "APPLICATION_PROCESSING",
      payableBasisReadinessAction: "POLL_READBACK"
    });
    const fetchMock = stubWebPayFetch({
      statutoryReadPayload: statutoryDecisionResponse({
        decisionCommandStatus: "COMPLETED",
        decisionResultStatus: "APPROVED",
        payableBasisReadinessStatus: "DECISION_APPROVED_APPLICATION_NOT_REQUESTED",
        payableBasisReadinessAction: "SUBMIT_APPLICATION_INTENT",
        overallResultClassification: "COMPLETED"
      }),
      statutoryApplyPayload: applicationProcessing
    });

    render(<App />);

    await submitBasicStatutoryRequest();

    expect(await screen.findByRole("heading", { name: /discount application processing/i })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /apply approved discount/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /statutory discount pending/i })).not.toBeInTheDocument();
    const paths = fetchMock.mock.calls.map((call) => String(call[0]));
    expect(paths.filter((path) => path.includes("/apply-payable-basis"))).toHaveLength(1);
    expect(paths.filter((path) => path.includes("/v1/webpay/payment-intents"))).toHaveLength(0);
  });

  it("WebPay_WhenApprovalIsProcessing_ObservesReadbackWithoutSubmittingApplicationOrPayment", async () => {
    const applicationProcessing = statutoryDecisionResponse({
      statutoryDiscountPayableBasisApplicationCommandId: "cccccccc-cccc-4ccc-8ccc-cccccccccccc",
      decisionCommandStatus: "COMPLETED",
      decisionResultStatus: "APPROVED",
      applicationCommandStatus: "PROCESSING",
      applicationResultClassification: "PROCESSING",
      payableBasisReadinessStatus: "APPLICATION_PROCESSING",
      payableBasisReadinessAction: "POLL_READBACK"
    });
    const fetchMock = stubWebPayFetch({
      statutorySubmitPayload: statutoryDecisionResponse({
        decisionCommandStatus: "COMPLETED",
        decisionResultStatus: "APPROVED",
        payableBasisReadinessStatus: "DECISION_APPROVED_APPLICATION_NOT_REQUESTED",
        payableBasisReadinessAction: "SUBMIT_APPLICATION_INTENT",
        overallResultClassification: "COMPLETED"
      }),
      statutoryApplyPayload: applicationProcessing,
      statutoryReadPayload: applicationProcessing
    });

    render(<App />);

    await submitBasicStatutoryRequest();

    expect(await screen.findByRole("heading", { name: /discount application processing/i })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /statutory discount pending/i })).not.toBeInTheDocument();
    const paths = fetchMock.mock.calls.map((call) => String(call[0]));
    expect(paths.filter((path) => path.includes("/apply-payable-basis"))).toHaveLength(1);
    expect(paths.filter((path) => path.includes("/v1/webpay/payment-intents"))).toHaveLength(0);
    expect(paths.filter((path) => path.includes("/v1/webpay/statutory-discounts/decisions/") && !path.includes("/apply-payable-basis")).length).toBeGreaterThan(0);
  });

  it("WebPay_WhenAutomaticApplicationIsRetryable_SubmitsOnceAndDoesNotExposeParkerApplicationCommand", async () => {
    const retryableApplication = statutoryDecisionResponse({
      decisionCommandStatus: "COMPLETED",
      decisionResultStatus: "APPROVED",
      retryable: true,
      safeErrorCode: "STATUTORY_DISCOUNT_PAYABLE_BASIS_APPLICATION_TEMPORARILY_UNAVAILABLE",
      payableBasisReadinessStatus: "APPLICATION_PROCESSING",
      payableBasisReadinessAction: "WAIT_THEN_RETRY_ORIGINAL_IDEMPOTENCY_KEY",
      recoveryAction: "WAIT_THEN_RETRY_ORIGINAL_IDEMPOTENCY_KEY"
    });
    const fetchMock = stubWebPayFetch({
      statutorySubmitPayload: statutoryDecisionResponse({
        decisionCommandStatus: "COMPLETED",
        decisionResultStatus: "APPROVED",
        payableBasisReadinessStatus: "DECISION_APPROVED_APPLICATION_NOT_REQUESTED",
        payableBasisReadinessAction: "SUBMIT_APPLICATION_INTENT",
        overallResultClassification: "COMPLETED"
      }),
      statutoryApplyPayload: retryableApplication,
      statutoryReadPayload: retryableApplication
    });

    render(<App />);

    await submitBasicStatutoryRequest();

    expect(await screen.findByRole("heading", { name: /discount application temporarily unavailable/i })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /apply approved discount|retry discount application/i })).not.toBeInTheDocument();
    expect(fetchMock.mock.calls.filter((call) => String(call[0]).includes("/apply-payable-basis"))).toHaveLength(1);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
  });

  it("WebPay_WhenApplicationRequestFails_DoesNotAutoRetryAndManualRefreshReusesTheRequestKey", async () => {
    const applicationRequired = statutoryDecisionResponse({
      decisionCommandStatus: "COMPLETED",
      decisionResultStatus: "APPROVED",
      payableBasisReadinessStatus: "DECISION_APPROVED_APPLICATION_NOT_REQUESTED",
      payableBasisReadinessAction: "SUBMIT_APPLICATION_INTENT",
      overallResultClassification: "COMPLETED"
    });
    const fetchMock = stubWebPayFetch({
      statutorySubmitPayload: applicationRequired,
      statutoryReadPayload: applicationRequired,
      statutoryApplyOk: false,
      statutoryApplyStatus: 503,
      statutoryApplyPayload: {
        errorCode: "STATUTORY_DISCOUNT_PAYABLE_BASIS_APPLICATION_TEMPORARILY_UNAVAILABLE",
        message: "The approved statutory discount could not be applied yet.",
        retryable: true,
        correlationId: "77777777-7777-7777-7777-777777777777"
      }
    });

    render(<App />);
    await submitBasicStatutoryRequest();

    expect(await screen.findByRole("alert")).toHaveTextContent(/status is temporarily unavailable/i);
    let applicationCalls = fetchMock.mock.calls.filter((call) => String(call[0]).includes("/apply-payable-basis"));
    expect(applicationCalls).toHaveLength(1);
    const originalKey = new Headers((applicationCalls[0][1] as RequestInit).headers).get("Idempotency-Key");

    await userEvent.click(screen.getByRole("button", { name: /refresh status/i }));
    await waitFor(() => {
      applicationCalls = fetchMock.mock.calls.filter((call) => String(call[0]).includes("/apply-payable-basis"));
      expect(applicationCalls).toHaveLength(2);
    });
    expect(new Headers((applicationCalls[1][1] as RequestInit).headers).get("Idempotency-Key")).toBe(originalKey);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
  });

  it("WebPay_WhenApplicationReadbackBecomesApplied_DisplaysAuthoritativeAmountsUnchanged", async () => {
    const appliedDecision = statutoryDecisionResponse({
      statutoryDiscountPayableBasisApplicationCommandId: "cccccccc-cccc-4ccc-8ccc-cccccccccccc",
      decisionCommandStatus: "COMPLETED",
      decisionResultStatus: "APPROVED",
      applicationCommandStatus: "APPLIED",
      applicationResultClassification: "APPLIED",
      payableBasisReady: true,
      payableBasisReadinessStatus: "READY",
      payableBasisReadinessAction: null,
      appliedTariffSnapshotId: "99999999-9999-4999-8999-999999999999",
      originalAmountMinorUnits: 11200,
      vatExclusiveBasisAmountMinorUnits: 10000,
      vatAmountMinorUnits: 1200,
      originalVatAmountMinorUnits: 1200,
      finalVatableSalesMinorUnits: 8000,
      finalVatAmountMinorUnits: 960,
      discountPercentageBasisPoints: 2000,
      benefitType: "STATUTORY_DISCOUNT_VAT_EXEMPT",
      ordinanceReference: "Approved LGU Ordinance",
      vatTreatment: "VAT_INCLUSIVE_NO_EXEMPTION",
      statutoryDiscountAmountMinorUnits: 2000,
      finalPayableAmountMinorUnits: 8960,
      currency: "PHP"
    });
    const fetchMock = stubWebPayFetch({
      statutorySubmitPayload: statutoryDecisionResponse({
        decisionCommandStatus: "COMPLETED",
        decisionResultStatus: "APPROVED",
        payableBasisReadinessStatus: "DECISION_APPROVED_APPLICATION_NOT_REQUESTED",
        payableBasisReadinessAction: "SUBMIT_APPLICATION_INTENT",
        overallResultClassification: "COMPLETED"
      }),
      statutoryApplyPayload: appliedDecision,
      statutoryReadPayload: appliedDecision
    });

    render(<App />);

    await submitBasicStatutoryRequest();

    expect(await screen.findByRole("heading", { name: /statutory discount applied/i })).toBeInTheDocument();
    const calculation = screen.getByRole("region", { name: "Parking Fee Calculation" });
    expect(calculation).toHaveTextContent("Original parking fee (VAT-inclusive)PHP 112.00");
    expect(calculation).toHaveTextContent("Original VAT component (12%)PHP 12.00");
    expect(calculation).toHaveTextContent("Original VAT-exclusive parking feePHP 100.00");
    expect(calculation).toHaveTextContent("LGU ordinance discount (20%)-PHP 20.00");
    expect(calculation).toHaveTextContent("Ordinance referenceApproved LGU Ordinance");
    expect(calculation).toHaveTextContent("Final VATable salesPHP 80.00");
    expect(calculation).toHaveTextContent("Final applicable VAT (12%)PHP 9.60");
    expect(calculation).toHaveTextContent("Total amount payablePHP 89.60");
    expect(screen.getByRole("button", { name: /continue to payment/i })).toBeEnabled();
    expect(fetchMock.mock.calls.map((call) => String(call[0])).filter((path) => path.includes("/v1/webpay/payment-intents"))).toHaveLength(0);
  });

  it("WebPay_WhenFullFeeExemptionIsApplied_CompletesWithoutPaymentIntent", async () => {
    const appliedDecision = zeroPayableStatutoryDecisionResponse();
    const fetchMock = stubWebPayFetch({
      statutorySubmitPayload: statutoryDecisionResponse({
        decisionCommandStatus: "COMPLETED",
        decisionResultStatus: "APPROVED",
        payableBasisReadinessStatus: "DECISION_APPROVED_APPLICATION_NOT_REQUESTED",
        payableBasisReadinessAction: "SUBMIT_APPLICATION_INTENT",
        overallResultClassification: "COMPLETED"
      }),
      statutoryApplyPayload: appliedDecision,
      statutoryReadPayload: appliedDecision
    });

    render(<App />);
    await submitBasicStatutoryRequest();

    expect(await screen.findByRole("heading", { name: /full parking discount applied/i })).toBeInTheDocument();
    expect(screen.getAllByText(/No payment is required/i).length).toBeGreaterThan(0);
    expect(screen.getByText(/SI-00000024/i)).toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /payment method/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /continue to payment/i })).not.toBeInTheDocument();
    expect(screen.getByRole("heading", { name: /customer information/i, level: 2 })).toBeInTheDocument();
    expect(screen.getByLabelText(/customer name/i)).toHaveAttribute("readonly");
    expect(screen.getAllByText("LGU ordinance benefit").some((label) => label.parentElement?.textContent?.includes("-PHP 89.29"))).toBe(true);
    expect(screen.getAllByText("Total amount payable").some((label) => label.parentElement?.textContent?.includes("PHP 0.00"))).toBe(true);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
    expect(fetchMock.mock.calls.filter((call) => String(call[0]).includes("/apply-payable-basis"))).toHaveLength(1);
    const completion = screen.getByLabelText("Statutory completion");
    await waitFor(() => expect(document.activeElement).toBe(completion));
    expect(completionNavigationMocks.scrollIntoView).toHaveBeenCalledTimes(1);
  });

  it("WebPay_WhenApplicationConflictOrTerminalReturned_StopsSafelyAndKeepsPaymentDisabled", async () => {
    const cases = [
      {
        payload: statutoryDecisionResponse({
          safeErrorCode: "STATUTORY_DISCOUNT_APPLICATION_SEMANTIC_CONFLICT",
          payableBasisReadinessStatus: "APPLICATION_SEMANTIC_CONFLICT",
          payableBasisReadinessAction: "DO_NOT_RETRY",
          overallResultClassification: "TERMINAL_FAILURE"
        }),
        heading: /statutory discount conflict/i
      },
      {
        payload: statutoryDecisionResponse({
          safeErrorCode: "STATUTORY_DISCOUNT_APPLICATION_FAILED",
          payableBasisReadinessStatus: "FAILED",
          payableBasisReadinessAction: "DO_NOT_RETRY",
          overallResultClassification: "TERMINAL_FAILURE"
        }),
        heading: /statutory discount unavailable/i
      }
    ];

    for (const currentCase of cases) {
      const fetchMock = stubWebPayFetch({
        statutorySubmitPayload: statutoryDecisionResponse({
          decisionCommandStatus: "COMPLETED",
          decisionResultStatus: "APPROVED",
          payableBasisReadinessStatus: "DECISION_APPROVED_APPLICATION_NOT_REQUESTED",
          payableBasisReadinessAction: "SUBMIT_APPLICATION_INTENT",
          overallResultClassification: "COMPLETED"
        }),
        statutoryApplyPayload: currentCase.payload,
        statutoryReadPayload: currentCase.payload
      });

      render(<App />);
      await submitBasicStatutoryRequest();

      expect(await screen.findByRole("heading", { name: currentCase.heading })).toBeInTheDocument();
      expect(screen.queryByRole("button", { name: /statutory discount pending/i })).not.toBeInTheDocument();
      expect(fetchMock.mock.calls.map((call) => String(call[0])).filter((path) => path.includes("/apply-payable-basis"))).toHaveLength(1);
      expect(fetchMock.mock.calls.map((call) => String(call[0])).filter((path) => path.includes("/v1/webpay/payment-intents"))).toHaveLength(0);
      cleanup();
      vi.unstubAllGlobals();
    }
  });

  it.each([
    [
      "rejected",
      statutoryDecisionResponse({
        decisionCommandStatus: "COMPLETED",
        decisionResultStatus: "REJECTED",
        payableBasisReadinessStatus: "DECISION_REJECTED",
        payableBasisReadinessAction: "DO_NOT_RETRY",
        overallResultClassification: "TERMINAL_FAILURE"
      }),
      /entitlement not approved/i
    ],
    [
      "retryable",
      statutoryDecisionResponse({
        retryable: true,
        payableBasisReadinessStatus: "APPLICATION_PROCESSING",
        payableBasisReadinessAction: "WAIT_THEN_RETRY_ORIGINAL_IDEMPOTENCY_KEY",
        safeErrorCode: "STATUTORY_DISCOUNT_PAYABLE_BASIS_APPLICATION_TEMPORARILY_UNAVAILABLE"
      }),
      /discount application temporarily unavailable/i
    ],
    [
      "terminal",
      statutoryDecisionResponse({
        retryable: false,
        payableBasisReadinessStatus: "FAILED",
        payableBasisReadinessAction: "DO_NOT_RETRY",
        overallResultClassification: "TERMINAL_FAILURE"
      }),
      /statutory discount unavailable/i
    ]
  ])("WebPay_WhenStatutoryReadbackIs%s_DisplaysSafeState", async (_caseName, readback, heading) => {
    stubWebPayFetch({ statutorySubmitPayload: readback, statutoryReadPayload: readback });

    render(<App />);

    await submitBasicStatutoryRequest();

    expect(await screen.findByRole("heading", { name: heading })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /statutory discount pending/i })).not.toBeInTheDocument();
    expect(screen.queryByText(/stack trace|http:\/\/central-pms|reviewer/i)).not.toBeInTheDocument();
  });

  it("WebPay_WhenReadyReadbackReturned_DisplaysAuthoritativeAmountsWithoutCalculatingThem", async () => {
    stubWebPayFetch({
      statutorySubmitPayload: statutoryDecisionResponse({
        statutoryDiscountPayableBasisApplicationCommandId: "cccccccc-cccc-4ccc-8ccc-cccccccccccc",
        decisionCommandStatus: "COMPLETED",
        decisionResultStatus: "APPROVED",
        applicationCommandStatus: "APPLIED",
        applicationResultClassification: "APPLIED",
        payableBasisReady: true,
        payableBasisReadinessStatus: "READY",
        payableBasisReadinessAction: null,
        appliedTariffSnapshotId: "99999999-9999-4999-8999-999999999999",
        originalAmountMinorUnits: 11200,
        vatExclusiveBasisAmountMinorUnits: 10000,
        vatAmountMinorUnits: 1200,
        originalVatAmountMinorUnits: 1200,
        finalVatableSalesMinorUnits: 8000,
        finalVatAmountMinorUnits: 960,
        discountPercentageBasisPoints: 2000,
        benefitType: "STATUTORY_DISCOUNT_VAT_EXEMPT",
        ordinanceReference: "Synthetic approved policy",
        vatTreatment: "VAT_INCLUSIVE_NO_EXEMPTION",
        statutoryDiscountAmountMinorUnits: 2000,
        finalPayableAmountMinorUnits: 8960,
        currency: "PHP"
      })
    });

    render(<App />);

    await submitBasicStatutoryRequest();

    expect(await screen.findByRole("heading", { name: /statutory discount applied/i })).toBeInTheDocument();
    const calculation = screen.getByRole("region", { name: "Parking Fee Calculation" });
    expect(calculation).toHaveTextContent("Original parking fee (VAT-inclusive)PHP 112.00");
    expect(calculation).toHaveTextContent("Original VAT component (12%)PHP 12.00");
    expect(calculation).toHaveTextContent("Original VAT-exclusive parking feePHP 100.00");
    expect(calculation).toHaveTextContent("LGU ordinance discount (20%)-PHP 20.00");
    expect(calculation).toHaveTextContent("Final VATable salesPHP 80.00");
    expect(calculation).toHaveTextContent("Final applicable VAT (12%)PHP 9.60");
    expect(calculation).toHaveTextContent("Total amount payablePHP 89.60");
    expect(screen.queryByText("VAT Treatment")).not.toBeInTheDocument();
    expect(screen.queryByText("VAT_EXEMPT_WITH_DISCOUNT")).not.toBeInTheDocument();
    expect(screen.getAllByText(/approved statutory discount is included in the amount due/i).length).toBeGreaterThan(0);
    expect(screen.getByRole("button", { name: /continue to payment/i })).toBeEnabled();
  });

  it("WebPay_WhenStatutoryReadbackIsReady_PaymentIntentUsesAppliedBasisAndCanonicalLinkage", async () => {
    const fetchMock = stubWebPayFetch({
      statutorySubmitPayload: statutoryDecisionResponse({
        statutoryDiscountPayableBasisApplicationCommandId: "cccccccc-cccc-4ccc-8ccc-cccccccccccc",
        decisionCommandStatus: "COMPLETED",
        decisionResultStatus: "APPROVED",
        applicationCommandStatus: "APPLIED",
        applicationResultClassification: "APPLIED",
        payableBasisReady: true,
        payableBasisReadinessStatus: "READY",
        payableBasisReadinessAction: null,
        originalTariffSnapshotId: successResponse.tariffSnapshotId,
        appliedTariffSnapshotId: "99999999-9999-4999-8999-999999999999",
        originalAmountMinorUnits: 5000,
        vatExclusiveBasisAmountMinorUnits: 3571,
        vatAmountMinorUnits: 429,
        vatTreatment: "VAT_EXEMPT_WITH_DISCOUNT",
        statutoryDiscountAmountMinorUnits: 1000,
        finalPayableAmountMinorUnits: 4000,
        currency: "PHP"
      }),
      intentPayload: {
        ...successResponse,
        tariffSnapshotId: "99999999-9999-4999-8999-999999999999",
        amountMinorUnits: 4000,
        currency: "PHP"
      }
    });

    render(<App />);

    await submitBasicStatutoryRequest();
    await continueToPayment();

    await waitFor(() =>
      expect(fetchMock.mock.calls.map((call) => String(call[0])).filter((path) => path.includes("/v1/webpay/payment-intents"))).toHaveLength(1)
    );
    const paymentCall = fetchMock.mock.calls.find((call) => String(call[0]).includes("/v1/webpay/payment-intents"));
    const body = JSON.parse((paymentCall?.[1] as RequestInit).body as string);
    expect(body.tariffSnapshotId).toBe("99999999-9999-4999-8999-999999999999");
    expect(body.tariffSnapshotId).not.toBe(successResponse.tariffSnapshotId);
    expect(body.expectedAmountMinorUnits).toBe(4000);
    expect(body.expectedCurrency).toBe("PHP");
    const persistedRecovery = JSON.parse(localStorage.getItem(statutoryRecoveryStorageKey) ?? "{}") as Record<string, unknown>;
    expect(body.correlationId).toBe(persistedRecovery.paymentIntentCorrelationId);
    expect(body.statutoryDiscountDecisionCommandId).toBe(statutoryDecisionCommandId);
    expect(body.statutoryDiscountPayableBasisApplicationCommandId).toBe("cccccccc-cccc-4ccc-8ccc-cccccccccccc");
    expect(body).not.toHaveProperty("statutoryDiscountAmountMinorUnits");
    expect(body).not.toHaveProperty("vatAmountMinorUnits");
    expect(body).not.toHaveProperty("vatExclusiveBasisAmountMinorUnits");
    expect(body).not.toHaveProperty("sourceChannel");
    await waitFor(() => expect(providerCheckoutMocks.redirect).toHaveBeenCalledWith("https://payments.test/handoff"));
    expect(screen.queryByText(/payment handoff ready/i)).not.toBeInTheDocument();
  });

  it("WebPay_WhenRecoveryHasDecisionCommandId_ResumesWithGetReadbackAndDoesNotRepeatDecisionPost", async () => {
    const fetchMock = stubWebPayFetch({
      statutoryReadPayload: statutoryDecisionResponse({
        decisionCommandStatus: "AWAITING_REVIEW",
        decisionResultStatus: "NOT_DECIDED"
      })
    });
    const recovery = createStatutoryRecoveryRecord({
      parkingSessionId: successResponse.parkingSessionId,
      entitlementType: "SENIOR_CITIZEN",
      statutoryDiscountDecisionCommandId: statutoryDecisionCommandId,
      decisionIdempotencyKey: "webpay-statutory-discount-decision:original",
      applicationIdempotencyKey: "webpay-statutory-discount-application:original",
      requestReference: "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb",
      correlationId: "77777777-7777-7777-7777-777777777777",
      stage: "DECISION_PENDING"
    });
    localStorage.setItem(statutoryRecoveryStorageKey, JSON.stringify(recovery));

    render(<App />);

    expect(await screen.findByText(/Existing statutory discount request restored/i)).toBeInTheDocument();
    expectPaymentMethodsHidden();
    expect(await screen.findByRole("button", { name: /take evidence photo/i })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /^upload photo$/i })).toBeInTheDocument();
    const paths = fetchMock.mock.calls.map((call) => `${(call[1] as RequestInit | undefined)?.method ?? "GET"} ${String(call[0])}`);
    expect(paths.some((path) => path.includes(`GET /v1/webpay/statutory-discounts/decisions/${statutoryDecisionCommandId}`))).toBe(true);
    expect(paths.filter((path) => path === "POST /v1/webpay/statutory-discounts/decisions")).toHaveLength(0);
  });

  it("WebPay_WhenReloadRestoresAppliedZeroPayableDecision_RendersAuthoritativeStateWithoutManualRefresh", async () => {
    const fetchMock = stubWebPayFetch({ statutoryReadPayload: zeroPayableStatutoryDecisionResponse() });
    localStorage.setItem(statutoryRecoveryStorageKey, JSON.stringify(createStatutoryRecoveryRecord({
      parkingSessionId: successResponse.parkingSessionId,
      entitlementType: "SENIOR_CITIZEN",
      statutoryDiscountDecisionCommandId: statutoryDecisionCommandId,
      statutoryDiscountPayableBasisApplicationCommandId: "cccccccc-cccc-4ccc-8ccc-cccccccccccc",
      decisionIdempotencyKey: "webpay-statutory-discount-decision:original",
      requestReference: "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb",
      correlationId: "77777777-7777-7777-7777-777777777777",
      stage: "PAYABLE_READY"
    })));

    render(<App />);

    expect(await screen.findByRole("heading", { name: /full parking discount applied/i })).toBeInTheDocument();
    expect(screen.getAllByText("Total amount payable").some((label) => label.parentElement?.textContent?.includes("PHP 0.00"))).toBe(true);
    expect(screen.queryByRole("button", { name: /refresh status/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /apply approved discount/i })).not.toBeInTheDocument();
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
  });

  it("WebPay_WhenRecoveredApplicationProcessing_UsesGetReadbackAndDoesNotRepeatApplicationPost", async () => {
    const fetchMock = stubWebPayFetch({
      statutoryReadPayload: statutoryDecisionResponse({
        statutoryDiscountPayableBasisApplicationCommandId: "cccccccc-cccc-4ccc-8ccc-cccccccccccc",
        decisionCommandStatus: "COMPLETED",
        decisionResultStatus: "APPROVED",
        applicationCommandStatus: "PROCESSING",
        applicationResultClassification: "PROCESSING",
        payableBasisReady: false,
        payableBasisReadinessStatus: "APPLICATION_PROCESSING",
        payableBasisReadinessAction: "POLL_READBACK"
      })
    });
    const recovery = createStatutoryRecoveryRecord({
      parkingSessionId: successResponse.parkingSessionId,
      entitlementType: "SENIOR_CITIZEN",
      statutoryDiscountDecisionCommandId: statutoryDecisionCommandId,
      statutoryDiscountPayableBasisApplicationCommandId: "cccccccc-cccc-4ccc-8ccc-cccccccccccc",
      decisionIdempotencyKey: "webpay-statutory-discount-decision:original",
      applicationIdempotencyKey: "webpay-statutory-discount-application:original",
      requestReference: "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb",
      correlationId: "77777777-7777-7777-7777-777777777777",
      stage: "APPLICATION_PROCESSING"
    });
    localStorage.setItem(statutoryRecoveryStorageKey, JSON.stringify(recovery));

    render(<App />);

    expect(await screen.findByText(/Existing statutory discount request restored/i)).toBeInTheDocument();
    const calls = fetchMock.mock.calls.map((call) => ({ url: String(call[0]), method: (call[1] as RequestInit | undefined)?.method ?? "GET" }));
    expect(calls.some((call) => call.method === "GET" && call.url.includes("/v1/webpay/statutory-discounts/decisions/"))).toBe(true);
    expect(calls.some((call) => call.method === "POST" && call.url.includes("/apply-payable-basis"))).toBe(false);
  });

  it("WebPay_WhenPersistedReadyStageExists_RequiresFreshReadbackBeforePaymentEnablement", async () => {
    const fetchMock = stubWebPayFetch({
      statutoryReadPayload: statutoryDecisionResponse({
        statutoryDiscountPayableBasisApplicationCommandId: "cccccccc-cccc-4ccc-8ccc-cccccccccccc",
        decisionCommandStatus: "COMPLETED",
        decisionResultStatus: "APPROVED",
        applicationCommandStatus: "APPLIED",
        applicationResultClassification: "APPLIED",
        payableBasisReady: true,
        payableBasisReadinessStatus: "READY",
        payableBasisReadinessAction: null,
        appliedTariffSnapshotId: "99999999-9999-4999-8999-999999999999",
        finalPayableAmountMinorUnits: 4000,
        currency: "PHP"
      }),
      intentPayload: {
        ...successResponse,
        tariffSnapshotId: "99999999-9999-4999-8999-999999999999",
        amountMinorUnits: 4000,
        currency: "PHP"
      }
    });
    localStorage.setItem(statutoryRecoveryStorageKey, JSON.stringify(createStatutoryRecoveryRecord({
      parkingSessionId: successResponse.parkingSessionId,
      entitlementType: "SENIOR_CITIZEN",
      statutoryDiscountDecisionCommandId: statutoryDecisionCommandId,
      decisionIdempotencyKey: "webpay-statutory-discount-decision:original",
      applicationIdempotencyKey: "webpay-statutory-discount-application:original",
      requestReference: "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb",
      correlationId: "77777777-7777-7777-7777-777777777777",
      stage: "PAYABLE_READY"
    })));

    window.history.pushState({}, "", "/?ticketReference=TICKET-001");
    render(<App />);

    expect(await screen.findByText(/Existing statutory discount request restored/i)).toBeInTheDocument();
    await userEvent.click(screen.getByRole("button", { name: /^continue$/i }));
    expect((await screen.findAllByText("125.00")).length).toBeGreaterThan(0);
    await continueToPayment();

    await waitFor(() =>
      expect(fetchMock.mock.calls.map((call) => String(call[0])).filter((path) => path.includes("/v1/webpay/payment-intents"))).toHaveLength(1)
    );
    const paymentCall = fetchMock.mock.calls.find((call) => String(call[0]).includes("/v1/webpay/payment-intents"));
    const body = JSON.parse((paymentCall?.[1] as RequestInit).body as string);
    expect(body.tariffSnapshotId).toBe("99999999-9999-4999-8999-999999999999");
    expect(body.expectedAmountMinorUnits).toBe(4000);
  });

  it("WebPay_WhenRecoveryRecordIsMalformed_ClearsMetadataAndDoesNotEnableStatutoryPayment", async () => {
    const fetchMock = stubWebPayFetch();
    localStorage.setItem(statutoryRecoveryStorageKey, "{broken");

    render(<App />);

    expect(screen.getByText(/expired saved page details were cleared/i)).toBeInTheDocument();
    expect(localStorage.getItem(statutoryRecoveryStorageKey)).toBeNull();
    expect(fetchMock.mock.calls.some((call) => String(call[0]).includes("/statutory-discounts/decisions/"))).toBe(false);
  });

  it("WebPay_WhenAnotherTabRecordedPaymentSubmitting_DisablesPaymentAndCreatesNoPaymentIntent", async () => {
    const fetchMock = stubWebPayFetch();
    localStorage.setItem(statutoryRecoveryStorageKey, JSON.stringify(createStatutoryRecoveryRecord({
      parkingSessionId: successResponse.parkingSessionId,
      entitlementType: "SENIOR_CITIZEN",
      decisionIdempotencyKey: "webpay-statutory-discount-decision:original",
      paymentIntentCorrelationId: "99999999-9999-4999-8999-999999999999",
      stage: "PAYMENT_SUBMITTING"
    })));

    render(<App />);

    await resolveTicket();
    expect(screen.getByRole("button", { name: /continue to payment/i })).toBeDisabled();
    await userEvent.click(screen.getByRole("button", { name: /continue to payment/i }));
    expect(fetchMock.mock.calls.map((call) => String(call[0])).filter((path) => path.includes("/v1/webpay/payment-intents"))).toHaveLength(0);
  });

  it("WebPay_WhenRediscoveryReadsAppliedDecision_PreservesSameSessionPaymentSubmittingBlock", async () => {
    const appliedDecision = statutoryDecisionResponse({
      statutoryDiscountPayableBasisApplicationCommandId: "cccccccc-cccc-4ccc-8ccc-cccccccccccc",
      decisionCommandStatus: "COMPLETED",
      decisionResultStatus: "APPROVED",
      applicationCommandStatus: "APPLIED",
      applicationResultClassification: "APPLIED",
      payableBasisReady: true,
      payableBasisReadinessStatus: "READY",
      payableBasisReadinessAction: null,
      appliedTariffSnapshotId: "99999999-9999-4999-8999-999999999999",
      finalPayableAmountMinorUnits: 4000,
      currency: "PHP"
    });
    const fetchMock = stubWebPayFetch({
      statutoryRediscoveryPayload: statutoryPendingLifecycleRediscoveryResponse({
        decisionStatus: "APPROVED",
        payableBasisStatus: "READY",
        lifecycleState: "APPLIED",
        retryable: false
      }),
      statutoryReadPayload: appliedDecision
    });
    localStorage.setItem(statutoryRecoveryStorageKey, JSON.stringify(createStatutoryRecoveryRecord({
      parkingSessionId: successResponse.parkingSessionId,
      entitlementType: "SENIOR_CITIZEN",
      statutoryDiscountDecisionCommandId: statutoryDecisionCommandId,
      statutoryDiscountPayableBasisApplicationCommandId: "cccccccc-cccc-4ccc-8ccc-cccccccccccc",
      paymentIntentCorrelationId: "99999999-9999-4999-8999-999999999999",
      stage: "PAYMENT_SUBMITTING"
    })));

    render(<App />);
    await resolveTicket();

    await waitFor(() =>
      expect(routeCalls(fetchMock, "/v1/webpay/statutory-discounts/pending-lifecycle/rediscover")).toHaveLength(1)
    );
    await waitFor(() =>
      expect(routeCalls(fetchMock, `/v1/webpay/statutory-discounts/decisions/${statutoryDecisionCommandId}`)).not.toHaveLength(0)
    );
    expect(screen.getByRole("button", { name: /continue to payment/i })).toBeDisabled();
    expect(JSON.parse(localStorage.getItem(statutoryRecoveryStorageKey) ?? "{}").stage).toBe("PAYMENT_SUBMITTING");
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
  });

  it("WebPay_WhenClearRecoveryClicked_RemovesOnlyBrowserMetadata", async () => {
    localStorage.setItem(statutoryRecoveryStorageKey, JSON.stringify(createStatutoryRecoveryRecord({
      parkingSessionId: successResponse.parkingSessionId,
      entitlementType: "SENIOR_CITIZEN",
      statutoryDiscountDecisionCommandId: statutoryDecisionCommandId,
      decisionIdempotencyKey: "webpay-statutory-discount-decision:original",
      stage: "DECISION_PENDING"
    })));
    stubWebPayFetch();

    render(<App />);

    await screen.findByRole("button", { name: /clear saved page details/i });
    await userEvent.click(screen.getByRole("button", { name: /clear saved page details/i }));

    expect(localStorage.getItem(statutoryRecoveryStorageKey)).toBeNull();
    expect(screen.getByText(/submitted request was not cancelled/i)).toBeInTheDocument();
  });

  it("WebPay_WhenStatutoryReadyPaymentClickedRapidly_SubmitsOnePaymentIntent", async () => {
    const fetchMock = stubWebPayFetch({
      statutorySubmitPayload: statutoryDecisionResponse({
        statutoryDiscountPayableBasisApplicationCommandId: "cccccccc-cccc-4ccc-8ccc-cccccccccccc",
        decisionCommandStatus: "COMPLETED",
        decisionResultStatus: "APPROVED",
        applicationCommandStatus: "APPLIED",
        applicationResultClassification: "APPLIED",
        payableBasisReady: true,
        payableBasisReadinessStatus: "READY",
        payableBasisReadinessAction: null,
        appliedTariffSnapshotId: "99999999-9999-4999-8999-999999999999",
        finalPayableAmountMinorUnits: 4000,
        currency: "PHP"
      }),
      intentPayload: {
        ...successResponse,
        tariffSnapshotId: "99999999-9999-4999-8999-999999999999",
        amountMinorUnits: 4000,
        currency: "PHP"
      }
    });

    render(<App />);

    await submitBasicStatutoryRequest();
    const paymentButton = screen.getByRole("button", { name: /continue to payment/i });
    await userEvent.dblClick(paymentButton);

    await waitFor(() =>
      expect(fetchMock.mock.calls.map((call) => String(call[0])).filter((path) => path.includes("/v1/webpay/payment-intents"))).toHaveLength(1)
    );
  });

  it("WebPay_WhenBackendRejectsStaleAppliedBasis_ShowsSafeRefreshGuidanceWithoutHandoff", async () => {
    const fetchMock = stubWebPayFetch({
      statutorySubmitPayload: statutoryDecisionResponse({
        statutoryDiscountPayableBasisApplicationCommandId: "cccccccc-cccc-4ccc-8ccc-cccccccccccc",
        decisionCommandStatus: "COMPLETED",
        decisionResultStatus: "APPROVED",
        applicationCommandStatus: "APPLIED",
        applicationResultClassification: "APPLIED",
        payableBasisReady: true,
        payableBasisReadinessStatus: "READY",
        payableBasisReadinessAction: null,
        appliedTariffSnapshotId: "99999999-9999-4999-8999-999999999999",
        finalPayableAmountMinorUnits: 4000,
        currency: "PHP"
      }),
      intentOk: false,
      intentStatus: 409,
      intentPayload: {
        errorCode: "STATUTORY_DISCOUNT_APPLIED_SNAPSHOT_MISMATCH",
        message: "Downstream mismatch detail should not be shown.",
        retryable: false,
        correlationId: "77777777-7777-7777-7777-777777777777"
      }
    });

    render(<App />);

    await submitBasicStatutoryRequest();
    await continueToPayment();

    expect(await screen.findByRole("alert")).toHaveTextContent("The payable amount changed or payment has already started. Please restart from lookup.");
    expect(screen.queryByRole("link", { name: /continue to payment/i })).not.toBeInTheDocument();
    expect(fetchMock.mock.calls.map((call) => String(call[0])).filter((path) => path.includes("/v1/webpay/payment-intents"))).toHaveLength(1);
  });

  it.each([
    ["missing applied snapshot", { appliedTariffSnapshotId: null }],
    ["missing final amount", { finalPayableAmountMinorUnits: null }],
    ["missing currency", { currency: null }]
  ])("WebPay_WhenReadyReadbackHas%s_KeepsPaymentDisabled", async (_caseName, missingFact) => {
    const fetchMock = stubWebPayFetch({
      statutorySubmitPayload: statutoryDecisionResponse({
        statutoryDiscountPayableBasisApplicationCommandId: "cccccccc-cccc-4ccc-8ccc-cccccccccccc",
        decisionCommandStatus: "COMPLETED",
        decisionResultStatus: "APPROVED",
        applicationCommandStatus: "APPLIED",
        applicationResultClassification: "APPLIED",
        payableBasisReady: true,
        payableBasisReadinessStatus: "READY",
        payableBasisReadinessAction: null,
        appliedTariffSnapshotId: "99999999-9999-4999-8999-999999999999",
        finalPayableAmountMinorUnits: 4000,
        currency: "PHP",
        ...missingFact
      })
    });

    render(<App />);

    await submitBasicStatutoryRequest();

    expect(await screen.findByRole("heading", { name: /approved amount not ready/i })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /statutory discount pending/i })).not.toBeInTheDocument();
    expect(fetchMock.mock.calls.map((call) => String(call[0])).filter((path) => path.includes("/v1/webpay/payment-intents"))).toHaveLength(0);
  });

  it("WebPay_WhenApprovedPayableBasisExists_DisplaysReadOnlyAdjustments", async () => {
    stubWebPayFetch({
      resolvePayload: {
        ...successResponse,
        amountMinorUnits: 7500,
        originalAmountMinorUnits: 12500,
        couponAdjustmentMinorUnits: 5000,
        statutoryAdjustmentMinorUnits: 0,
        totalAdjustmentMinorUnits: 5000,
        couponStatus: "APPROVED",
        statutoryDiscountStatus: "APPROVED"
      }
    });

    render(<App />);

    await resolveTicket("TICKET-COUPON-003", "75.00");

    expect(screen.getByText("Applied adjustment: -PHP 50.00")).toBeInTheDocument();
    expect(screen.getByText("Approved.")).toBeInTheDocument();
    expect(screen.getAllByText("PHP 50.00").length).toBeGreaterThan(0);
    expect(screen.getAllByText("PHP 75.00").length).toBeGreaterThan(0);
  });

  it.each([
    ["REJECTED", "Rejected."],
    ["EXPIRED", "Expired."],
    [undefined, "No approved statutory discount found."]
  ])("WebPay_WhenStatutoryStatusIs%s_DisplaysReadOnlyStatus", async (status, expectedLabel) => {
    stubWebPayFetch({
      resolvePayload: {
        ...successResponse,
        statutoryDiscountStatus: status
      }
    });

    render(<App />);

    await resolveTicket("TICKET-STAT-003");
    expect(screen.getByText(expectedLabel)).toBeInTheDocument();
  });

  it("WebPay_WhenBackendApprovedCouponBasisReturned_PaymentInitiationUsesFinalApprovedBasis", async () => {
    const fetchMock = stubWebPayFetch({
      resolvePayload: {
        ...successResponse,
        tariffSnapshotId: "77777777-7777-7777-7777-777777777777",
        amountMinorUnits: 7500,
        originalAmountMinorUnits: 12500,
        couponAdjustmentMinorUnits: 5000,
        totalAdjustmentMinorUnits: 5000,
        couponStatus: "APPROVED"
      }
    });

    render(<App />);

    await resolveTicket("TICKET-COUPON-004", "75.00");
    await continueToPayment();

    await waitFor(() => expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1));
    const paymentIntentCall = firstRouteCall(fetchMock, "/v1/webpay/payment-intents");
    const body = JSON.parse((paymentIntentCall[1] as RequestInit).body as string);
    expect(body.tariffSnapshotId).toBe("77777777-7777-7777-7777-777777777777");
    expect(body.expectedAmountMinorUnits).toBe(7500);
  });

  it("WebPay_WhenPaymentInitiated_DiscountAndCouponRemainReadOnly", async () => {
    stubWebPayFetch({
      resolvePayload: {
        ...successResponse,
        tariffSnapshotId: "77777777-7777-7777-7777-777777777777",
        amountMinorUnits: 7500,
        originalAmountMinorUnits: 12500,
        couponAdjustmentMinorUnits: 5000,
        totalAdjustmentMinorUnits: 5000,
        couponStatus: "APPROVED"
      }
    });

    render(<App />);

    await resolveTicket("TICKET-COUPON-005", "75.00");
    await continueToPayment();

    await waitFor(() => expect(providerCheckoutMocks.redirect).toHaveBeenCalledWith("https://payments.test/handoff"));
    expect(screen.queryByLabelText(/coupon code/i)).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /apply coupon/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /request statutory discount/i })).not.toBeInTheDocument();
  });

  it("WebPay_WhenResolved_DoesNotRenderStatutoryEvidenceControls", async () => {
    stubWebPayFetch();

    render(<App />);

    await resolveTicket("TICKET-STAT-004");

    expect(screen.getByText("No approved statutory discount found.")).toBeInTheDocument();
    expect(screen.queryByLabelText(/evidence reference/i)).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: /request statutory discount/i })).toBeInTheDocument();
  });

  it("WebPay_WhenResolvedSessionIsPaid_DoesNotCreatePaymentIntent", async () => {
    const fetchMock = stubWebPayFetch({
      resolvePayload: {
        ...successResponse,
        paymentStatus: "Paid"
      }
    });

    render(<App />);

    await resolveTicket("WEBPAY-20260521-FRESH-005");

    expect(await screen.findByRole("heading", { name: /payment completed/i })).toBeInTheDocument();
    expect(screen.getAllByText(/payment completed/i).length).toBeGreaterThan(0);
    expect(screen.queryByText("PaymentRequired")).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: /payment completed/i })).toBeDisabled();

    await userEvent.click(screen.getByRole("button", { name: /payment completed/i }));

    expect(routeCalls(fetchMock, "/v1/webpay/parking-session")).toHaveLength(1);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
  });

  it("WebPay_WhenResolvedSessionHasContext_UsesResolvedContextForPaymentIntentInsteadOfDefaults", async () => {
    vi.stubEnv("VITE_WEBPAY_DEFAULT_SITE_GROUP_ID", "00000000-0000-0000-0000-000000000001");
    vi.stubEnv("VITE_WEBPAY_DEFAULT_SITE_ID", "00000000-0000-0000-0000-000000000002");
    vi.stubEnv("VITE_WEBPAY_DEFAULT_VENDOR_SYSTEM_ID", "00000000-0000-0000-0000-000000000003");
    const fetchMock = stubWebPayFetch();

    render(<App />);

    await resolveTicket("WEBPAY-20260519-FRESH-001");
    await continueToPayment();

    await waitFor(() => expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1));
    const paymentIntentCall = firstRouteCall(fetchMock, "/v1/webpay/payment-intents");
    const body = JSON.parse((paymentIntentCall[1] as RequestInit).body as string);
    expect(body.siteGroupId).toBe("29b8b4f4-40dd-447b-ac06-dd52e6ad51c5");
    expect(body.siteId).toBe("93bd3cb3-e806-4c5c-ac8c-df6c4addff14");
    expect(body.vendorSystemId).toBe("45a625de-9034-4fb6-b527-0950d384e51f");
    expect(body.siteGroupId).not.toBe("00000000-0000-0000-0000-000000000001");
    expect(body.siteId).not.toBe("00000000-0000-0000-0000-000000000002");
    expect(body.vendorSystemId).not.toBe("00000000-0000-0000-0000-000000000003");
  });

  it("WebPay_WhenMay21SessionResolved_DoesNotUseMockIdsOrRender2030Dates", async () => {
    vi.stubEnv("VITE_WEBPAY_DEFAULT_SITE_GROUP_ID", "00000000-0000-0000-0000-000000000001");
    vi.stubEnv("VITE_WEBPAY_DEFAULT_SITE_ID", "00000000-0000-0000-0000-000000000002");
    vi.stubEnv("VITE_WEBPAY_DEFAULT_VENDOR_SYSTEM_ID", "00000000-0000-0000-0000-000000000003");
    const fetchMock = stubWebPayFetch({
      resolvePayload: {
        ...successResponse,
        siteGroupId: "d392e487-fba0-4281-bdf4-8d62f923d518",
        siteId: "6c4b92bd-ced4-44e3-a61a-4349aa81f91d",
        vendorSystemId: "25831de5-7144-4a34-a6ea-4ef2bd65c89c",
        siteGroupName: "WebPay Test Site Group 2026-05-21",
        siteName: "WebPay Test Site 2026-05-21",
        ticketReference: "WEBPAY-20260521-FRESH-001",
        plateNumber: "WEBPAY001",
        entryTime: "2026-05-20T18:01:00+00:00",
        currentFeeCalculationTime: "2026-05-21T00:00:00+00:00",
        feeValidUntil: "2026-05-21T15:59:59+00:00",
        amountMinorUnits: 10000,
        parkingStatus: "PaymentRequired",
        paymentStatus: "Not Started"
      },
      intentPayload: {
        ...successResponse,
        siteGroupId: "d392e487-fba0-4281-bdf4-8d62f923d518",
        siteId: "6c4b92bd-ced4-44e3-a61a-4349aa81f91d",
        vendorSystemId: "25831de5-7144-4a34-a6ea-4ef2bd65c89c",
        ticketReference: "WEBPAY-20260521-FRESH-001",
        entryTime: "2026-05-20T18:01:00+00:00",
        currentFeeCalculationTime: "2026-05-21T00:00:00+00:00",
        feeValidUntil: "2026-05-21T15:59:59+00:00",
        amountMinorUnits: 10000
      }
    });

    render(<App />);

    await resolveTicket("WEBPAY-20260521-FRESH-001", "100.00");

    expect(screen.getAllByText("WebPay Test Site 2026-05-21").length).toBeGreaterThan(0);
    expect(screen.getAllByText("WEBPAY-20260521-FRESH-001").length).toBeGreaterThan(0);
    expect(screen.getAllByText(/May 21, 2026/).length).toBeGreaterThan(0);
    expect(screen.queryByText(/Apr 1, 2030/i)).not.toBeInTheDocument();

    await continueToPayment();

    await waitFor(() => expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1));
    const paymentIntentCall = firstRouteCall(fetchMock, "/v1/webpay/payment-intents");
    const body = JSON.parse((paymentIntentCall[1] as RequestInit).body as string);
    expect(body.siteGroupId).toBe("d392e487-fba0-4281-bdf4-8d62f923d518");
    expect(body.siteId).toBe("6c4b92bd-ced4-44e3-a61a-4349aa81f91d");
    expect(body.vendorSystemId).toBe("25831de5-7144-4a34-a6ea-4ef2bd65c89c");
    expect(body.siteGroupId).not.toBe("00000000-0000-0000-0000-000000000001");
    expect(body.siteId).not.toBe("00000000-0000-0000-0000-000000000002");
    expect(body.vendorSystemId).not.toBe("00000000-0000-0000-0000-000000000003");
  });

  it("WebPay_WhenTicketChanges_ClearsStalePaymentIntentError", async () => {
    stubWebPayFetch({
      intentOk: false,
      intentStatus: 502,
      intentPayload: { errorCode: "PAYMENT_FAILED", message: "Payment intent creation failed. Please try again." }
    });

    render(<App />);

    await resolveTicket("TICKET-TEST-027");
    await continueToPayment();
    expect(await screen.findByRole("alert")).toHaveTextContent("Payment intent creation failed");

    await userEvent.type(screen.getByLabelText(/ticket reference/i), "8");

    expect(screen.queryByText(/Payment intent creation failed/i)).not.toBeInTheDocument();
  });

  it("WebPay_WhenPayableBasisRefreshRequired_ShowsRecalculateFeeAction", async () => {
    const refreshedResponse = {
      ...successResponse,
      tariffSnapshotId: "88888888-8888-8888-8888-888888888888",
      amountMinorUnits: 12600
    };
    let resolveCount = 0;
    const fetchMock = vi.fn(async (url: string, _init?: RequestInit) => {
      const isResolve = url.includes("/v1/webpay/parking-session");
      if (isResolve) {
        resolveCount += 1;
        return {
          ok: true,
          status: 200,
          json: async () => (resolveCount === 1 ? successResponse : refreshedResponse)
        };
      }

      return {
        ok: false,
        status: 409,
        json: async () => ({
          errorCode: "PAYABLE_BASIS_REFRESH_REQUIRED",
          message: "Tariff snapshot has expired. Refresh the payable basis before retrying payment.",
          retryable: true,
          correlationId: "77777777-7777-7777-7777-777777777777"
        })
      };
    });
    vi.stubGlobal("fetch", fetchMock);

    render(<App />);

    await resolveTicket("TICKET-EXPIRED-001");
    await continueToPayment();

    expect(await screen.findByRole("alert")).toHaveTextContent("Your parking fee quote has expired. Please recalculate the fee to continue.");
    expect(screen.getByRole("button", { name: /recalculate fee/i })).toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /payment completed/i })).not.toBeInTheDocument();
    expect(routeCalls(fetchMock, "/v1/webpay/parking-session")).toHaveLength(1);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1);
    const paymentIntentCall = firstRouteCall(fetchMock, "/v1/webpay/payment-intents");
    const paymentIntentBody = JSON.parse(paymentIntentCall[1]?.body as string) as Record<string, unknown>;
    expect(paymentIntentBody.tariffSnapshotId).toBe(successResponse.tariffSnapshotId);
    expect(paymentIntentBody.expectedAmountMinorUnits).toBe(successResponse.amountMinorUnits);

    await userEvent.click(screen.getByRole("button", { name: /recalculate fee/i }));

    await waitFor(() => expect(routeCalls(fetchMock, "/v1/webpay/parking-session")).toHaveLength(2));
    expect(screen.getAllByText("126.00").length).toBeGreaterThan(0);
    expect(screen.queryByRole("button", { name: /recalculate fee/i })).not.toBeInTheDocument();
  });

  it("WebPay_WhenPayableBasisLocked_ShowsRestartOnlyMessage", async () => {
    stubWebPayFetch({
      intentOk: false,
      intentStatus: 409,
      intentPayload: {
        errorCode: "PAYABLE_BASIS_LOCKED",
        message: "The payable basis changed before payment initiation. Restart from parking lookup.",
        retryable: false,
        correlationId: "77777777-7777-7777-7777-777777777777"
      }
    });

    render(<App />);

    await resolveTicket("TICKET-LOCKED-001");
    await continueToPayment();

    expect(await screen.findByRole("alert")).toHaveTextContent("The payable amount changed or payment has already started. Please restart from lookup.");
    expect(screen.queryByRole("button", { name: /recalculate fee/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /payment completed/i })).not.toBeInTheDocument();
  });

  it("WebPay_WhenApiReturnsHandoff_RedirectsImmediatelyWithoutSecondContinueAction", async () => {
    stubWebPayFetch();

    render(<App />);

    await resolveTicket("TICKET-001");
    await continueToPayment();

    await waitFor(() => expect(providerCheckoutMocks.redirect).toHaveBeenCalledTimes(1));
    expect(providerCheckoutMocks.redirect).toHaveBeenCalledWith("https://payments.test/handoff");
    expect(screen.queryByText(/payment handoff ready/i)).not.toBeInTheDocument();
    expect(screen.queryByRole("link", { name: /continue to payment/i })).not.toBeInTheDocument();
    await waitFor(() => expect(screen.queryByRole("button", { name: /continue to payment/i })).not.toBeInTheDocument());
  });

  it.each([
    ["QRPh", "QRPH"],
    ["GCash", "GCASH"],
    ["Maya", "MAYA"],
    ["Card", "CARD"]
  ])("WebPay_When%sSelected_SubmitsSelectedMethodAndRedirectsOnce", async (label, code) => {
    const fetchMock = stubWebPayFetch();
    render(<App />);

    await resolveTicket(`TICKET-${code}`);
    await userEvent.click(screen.getByRole("radio", { name: new RegExp(label, "i") }));
    await continueToPayment();

    await waitFor(() => expect(providerCheckoutMocks.redirect).toHaveBeenCalledTimes(1));
    expect(providerCheckoutMocks.redirect).toHaveBeenCalledWith("https://payments.test/handoff");
    const intentCalls = routeCalls(fetchMock, "/v1/webpay/payment-intents");
    expect(intentCalls).toHaveLength(1);
    expect(JSON.parse((intentCalls[0][1] as RequestInit).body as string).paymentMethod).toBe(code);
  });

  it("WebPay_WhenNewAttemptHasNoUsableHandoffUrl_PreservesAttemptAndPreventsDuplicateCreation", async () => {
    const fetchMock = stubWebPayFetch({
      intentPayload: { ...successResponse, handoff: { type: "Redirect", handoffUrl: "javascript:alert(1)" } }
    });
    render(<App />);

    await resolveTicket("TICKET-MISSING-HANDOFF");
    await continueToPayment();

    expect(await screen.findByRole("heading", { name: /provider checkout link unavailable/i })).toBeInTheDocument();
    expect(providerCheckoutMocks.redirect).not.toHaveBeenCalled();
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1);
    expect(screen.queryByRole("button", { name: /continue to payment/i })).not.toBeInTheDocument();
    expect(screen.queryByText(/payment handoff ready/i)).not.toBeInTheDocument();
  });

  it("WebPay_WhenApiReturnsSessionSummary_DisplaysParkingSessionSummary", async () => {
    stubWebPayFetch();

    render(<App />);

    await resolveTicket("TICKET-TEST-023");

    expect(await screen.findByRole("heading", { name: /mactan newtown parking/i })).toBeInTheDocument();
    expect(screen.getByText("Parking Session Summary")).toBeInTheDocument();
    expect(screen.queryByText("Site Group")).not.toBeInTheDocument();
    expect(screen.queryByText("WebPay Test Site Group 2026-05-19")).not.toBeInTheDocument();
    expect(screen.getAllByText("Ticket").length).toBeGreaterThan(0);
    expect(screen.getAllByText("Plate").length).toBeGreaterThan(0);
    expect(screen.getByText("Entry Time")).toBeInTheDocument();
    expect(screen.getByText("Duration")).toBeInTheDocument();
    expect(screen.getByText("Original parking fee")).toBeInTheDocument();
    const summary = screen.getByRole("region", { name: /mactan newtown parking/i });
    const feeSummary = screen.getByRole("region", { name: /parking fee/i });
    expect(summary).not.toHaveTextContent("Amount Due");
    expect(feeSummary).toHaveTextContent("Amount Due");
    expect(screen.queryByText("PaymentRequired")).not.toBeInTheDocument();
    expect(screen.queryByText("Not Started")).not.toBeInTheDocument();
    expect(screen.getByText("Fee Valid Until")).toBeInTheDocument();
    for (const label of ["Ticket", "Plate", "Entry Time", "Duration", "Fee Valid Until"]) {
      const row = Array.from(summary.querySelectorAll("dl > div")).find((candidate) => candidate.querySelector("dt")?.textContent === label);
      expect(row?.querySelector("dd")?.textContent).toBeTruthy();
    }
    expect(screen.getByText("TICKET-TEST-023")).toBeInTheDocument();
    expect(screen.getByText("ABC 1234")).toBeInTheDocument();
    expect(screen.getAllByText(/May 18, 2026/).length).toBeGreaterThanOrEqual(2);
    expect(screen.getAllByText("125.00").length).toBeGreaterThan(0);
    expect(screen.getAllByText("PHP 125.00").length).toBeGreaterThan(0);
    expect(screen.queryByText(/Apr 1, 2030/i)).not.toBeInTheDocument();
  });

  it("WebPay_WhenNewParkingSessionIsResolved_ClearsStalePaymentState", async () => {
    const fetchMock = stubWebPayFetch({
      intentOk: false,
      intentStatus: 409,
      intentPayload: {
        ...activePaymentAttemptConflict,
        handoff: {
          type: "Redirect",
          resumePaymentUrl: "https://payments.test/existing"
        }
      }
    });

    render(<App />);

    await resolveTicket("TICKET-001");
    await continueToPayment();
    expect(await screen.findByRole("link", { name: /continue existing payment/i })).toBeInTheDocument();

    await userEvent.clear(screen.getByLabelText(/ticket reference/i));
    await userEvent.type(screen.getByLabelText(/ticket reference/i), "TICKET-002");
    await userEvent.click(screen.getByRole("button", { name: /^continue$/i }));

    expect(await screen.findByText("Parking Session Summary")).toBeInTheDocument();
    expect(screen.queryByRole("link", { name: /continue existing payment/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /payment already started/i })).not.toBeInTheDocument();
    expect(screen.queryByText("https://payments.test/existing")).not.toBeInTheDocument();
    expect(routeCalls(fetchMock, "/v1/webpay/parking-session")).toHaveLength(2);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1);
  });

  it("WebPay_WhenSiteNameMissing_UsesSafeGenericSiteName", async () => {
    stubWebPayFetch({ resolvePayload: { ...successResponse, siteName: undefined } });

    render(<App />);

    await resolveTicket("TICKET-TEST-023");

    expect(await screen.findByRole("heading", { name: /^parking site$/i })).toBeInTheDocument();
    expect(screen.getAllByText("Parking Site").length).toBeGreaterThan(0);
    expect(screen.queryByText("22222222-2222-2222-2222-222222222222")).not.toBeInTheDocument();
  });

  it("WebPay_WhenBackendReturnsGuidDerivedSiteNames_UsesSafeGenericNames", async () => {
    stubWebPayFetch({
      resolvePayload: {
        ...successResponse,
        siteGroupName: "Site Group bca924a0a27f5b9dacca291bf1391b49",
        siteName: "Site a153da55e9895cdbafb8373eccf589e0"
      }
    });

    render(<App />);

    await resolveTicket("TICKET-TEST-023");

    expect(await screen.findByRole("heading", { name: /^parking site$/i })).toBeInTheDocument();
    expect(screen.queryByText("Site Group")).not.toBeInTheDocument();
    expect(screen.getAllByText("Parking Site").length).toBeGreaterThan(0);
    expect(screen.queryByText(/a153da55e9895cdbafb8373eccf589e0/i)).not.toBeInTheDocument();
    expect(screen.queryByText(/bca924a0a27f5b9dacca291bf1391b49/i)).not.toBeInTheDocument();
    expect(screen.queryByText(/Site a153da55e9895cdbafb8373eccf589e0/i)).not.toBeInTheDocument();
    expect(screen.queryByText(/Site Group bca924a0a27f5b9dacca291bf1391b49/i)).not.toBeInTheDocument();
  });

  it("WebPay_WhenSummaryRenders_DoesNotExposeInternalUuidFieldsInNormalUi", async () => {
    stubWebPayFetch();

    render(<App />);

    await resolveTicket("TICKET-TEST-023");

    expect(screen.getByText("Parking Session Summary")).toBeInTheDocument();
    expect(screen.queryByText("55555555-5555-5555-5555-555555555555")).not.toBeInTheDocument();
    expect(screen.queryByText("66666666-6666-6666-6666-666666666666")).not.toBeInTheDocument();
    expect(screen.queryByText("44444444-4444-4444-4444-444444444444")).not.toBeInTheDocument();
  });

  it("WebPay_WhenPaymentHandoffRedirects_DoesNotRenderIntermediateStatus", async () => {
    stubWebPayFetch({
      resolvePayload: {
        ...successResponse,
        parkingStatus: "PAYABLE"
      }
    });

    render(<App />);

    await resolveTicket("TICKET-TEST-023");
    await continueToPayment();

    await waitFor(() => expect(providerCheckoutMocks.redirect).toHaveBeenCalledTimes(1));
    expect(screen.queryByText("Payment Status")).not.toBeInTheDocument();
    expect(screen.queryByText(/ready to continue/i)).not.toBeInTheDocument();
  });

  it("WebPay_WhenApiReturnsQrCodeUrl_StillUsesCanonicalRedirectInsteadOfQrIntermediate", async () => {
    stubWebPayFetch();

    render(<App />);

    await resolveTicket("TICKET-001");
    await continueToPayment();

    await waitFor(() => expect(providerCheckoutMocks.redirect).toHaveBeenCalledWith("https://payments.test/handoff"));
    expect(screen.queryByText(/QR payment instructions/i)).not.toBeInTheDocument();
    expect(screen.queryByText("https://payments.test/qr.png")).not.toBeInTheDocument();
  });

  it("WebPay_WhenAubReturnsQrHandoff_RendersQrAndPollsStatusWithoutRedirectingOrCreatingAnotherOrder", async () => {
    const qrHandoff = {
      type: "QrDisplay",
      qrPayload: "00020101021226760016AUB.TEST.QRPH",
      qrImageUrl: "https://payments.test/aub-qr.png",
      expiresAt: "2026-12-02T15:30:00+08:00"
    };
    const intentPayload = {
      ...successResponse,
      selectedProviderCode: "AUB",
      handoff: qrHandoff
    };
    const fetchMock = stubWebPayFetch({
      intentPayload,
      paymentStatusPayload: {
        ...intentPayload,
        recoveryState: "NONE",
        replacementAllowed: false
      }
    });

    render(<App />);
    await resolveTicket("TICKET-AUB-QR-001");
    await continueToPayment();

    expect(await screen.findByRole("heading", { name: /scan to pay with qrph/i })).toBeInTheDocument();
    expect(await screen.findByRole("img", { name: /qrph payment code/i })).toBeInTheDocument();
    expect(screen.getByText("AUB QRPh")).toBeInTheDocument();
    expect(screen.getAllByText("PHP 125.00").length).toBeGreaterThan(0);
    expect(providerCheckoutMocks.redirect).not.toHaveBeenCalled();
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1);
    await waitFor(() => expect(routeCalls(fetchMock, "/status")).toHaveLength(1));
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1);
    expect(JSON.parse((routeCalls(fetchMock, "/v1/webpay/payment-intents")[0][1] as RequestInit).body as string))
      .not.toHaveProperty("preferredProviderCode");
  });

  it("WebPay_WhenOldManualQrStatusReturnsAfterNewLookup_PreservesTheCurrentSession", async () => {
    type MockStatusResponse = { ok: boolean; status: number; json: () => Promise<unknown> };
    let resolveOldManualStatus!: (value: MockStatusResponse) => void;
    const oldManualStatus = new Promise<MockStatusResponse>((resolve) => {
      resolveOldManualStatus = resolve;
    });
    const qrHandoff = {
      type: "QrDisplay",
      qrPayload: "00020101021226760016AUB.TEST.STALE",
      expiresAt: "2026-12-02T15:30:00+08:00"
    };
    const intentPayload = {
      ...successResponse,
      ticketReference: "TICKET-OLD",
      selectedProviderCode: "AUB",
      handoff: qrHandoff
    };
    const nextSession = {
      ...successResponse,
      parkingSessionId: "99999999-9999-4999-8999-999999999999",
      ticketReference: "TICKET-NEW",
      amountMinorUnits: 7700,
      paymentStatus: "Not Started",
      status: "PAYABLE"
    };
    const fetchMock = stubWebPayFetch({
      resolvePayloads: [successResponse, nextSession],
      intentPayload,
      paymentStatusPayload: {
        ...intentPayload,
        paymentStatus: "PENDING_PROVIDER",
        recoveryState: "NONE",
        replacementAllowed: false
      }
    });
    const originalFetch = fetchMock.getMockImplementation()!;
    let statusRequestCount = 0;
    fetchMock.mockImplementation((url: string, init?: RequestInit) => {
      if (url.includes("/v1/webpay/payment-attempts/") && url.endsWith("/status")) {
        statusRequestCount += 1;
        if (statusRequestCount === 2) {
          return oldManualStatus;
        }
      }
      return originalFetch(url, init);
    });

    render(<App />);
    await resolveTicket("TICKET-OLD");
    await continueToPayment();

    expect(await screen.findByRole("heading", { name: /scan to pay with qrph/i })).toBeInTheDocument();
    await waitFor(() => expect(statusRequestCount).toBe(1));
    await userEvent.click(screen.getByRole("button", { name: /check status/i }));
    expect(statusRequestCount).toBe(2);

    const ticketInput = await selectTicketInput();
    await userEvent.clear(ticketInput);
    await userEvent.type(ticketInput, "TICKET-NEW");
    await userEvent.click(screen.getByRole("button", { name: /^continue$/i }));
    expect((await screen.findAllByText("77.00")).length).toBeGreaterThan(0);

    await act(async () => {
      resolveOldManualStatus({
        ok: true,
        status: 200,
        json: async () => ({
          ...intentPayload,
          paymentStatus: "Paid",
          status: "SUCCEEDED",
          recoveryState: "NONE",
          replacementAllowed: false
        })
      });
      await Promise.resolve();
      await Promise.resolve();
    });

    expect(screen.getByText("TICKET-NEW")).toBeInTheDocument();
    expect(screen.getAllByText("77.00").length).toBeGreaterThan(0);
    expect(screen.queryByRole("heading", { name: /payment completed/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /^payment confirmation$/i })).not.toBeInTheDocument();
  });

  it("WebPay_WhenInlineAubPaymentIsConfirmed_ReusesReceiptAndExitJourneyWithoutCreatingAnotherAttempt", async () => {
    const paymentIntentCorrelationId = "11111111-1111-4111-8111-111111111111";
    const qrHandoff = {
      type: "QrDisplay",
      qrPayload: "00020101021226760016AUB.TEST.INLINE",
      expiresAt: "2026-12-02T15:30:00+08:00"
    };
    const intentPayload = {
      ...successResponse,
      correlationId: paymentIntentCorrelationId,
      selectedProviderCode: "AUB",
      handoff: qrHandoff,
      exitAuthorizationStatus: null,
      exitAuthorizationExpiresAt: null
    };
    const pendingStatus = {
      ...intentPayload,
      correlationId: "22222222-2222-4222-8222-222222222222",
      paymentStatus: "PENDING_PROVIDER",
      recoveryState: "NONE",
      replacementAllowed: false
    };
    const paidStatus = {
      ...intentPayload,
      correlationId: "33333333-3333-4333-8333-333333333333",
      paymentStatus: "Paid",
      status: "SUCCEEDED",
      recoveryState: "NONE",
      replacementAllowed: false
    };
    const fetchMock = stubWebPayFetch({
      resolvePayload: {
        ...successResponse,
        exitAuthorizationStatus: null,
        exitAuthorizationExpiresAt: null
      },
      intentPayload,
      paymentStatusPayloads: [
        pendingStatus,
        paidStatus,
        {
          ...paidStatus,
          exitAuthorizationStatus: "ISSUED",
          exitAuthorizationExpiresAt: "2099-05-18T13:20:00+08:00"
        }
      ],
      receiptResponses: [
        {
          ok: false,
          status: 409,
          payload: {
            errorCode: "WEBPAY_RECEIPT_PRESENTATION_NOT_READY",
            message: "Fiscal issuance is not recorded; Sales Invoice presentation is not available yet.",
            retryable: false,
            correlationId: successResponse.correlationId
          }
        },
        { ok: true, status: 200, payload: salesInvoicePresentationResponse }
      ]
    });

    render(<App />);
    await resolveTicket("TICKET-AUB-QR-INLINE");
    await continueToPayment();

    expect(await screen.findByRole("heading", { name: /scan to pay with qrph/i })).toBeInTheDocument();
    expect(completionNavigationMocks.scrollIntoView).not.toHaveBeenCalled();
    await userEvent.click(screen.getByRole("button", { name: /check status/i }));

    const paymentConfirmationHeading = await screen.findByRole("heading", { name: /^payment confirmation$/i });
    await waitFor(() => expect(document.activeElement).toBe(paymentConfirmationHeading));
    expect(paymentConfirmationHeading).toHaveAttribute("tabindex", "-1");
    expect(completionNavigationMocks.scrollIntoView).toHaveBeenCalledTimes(1);
    expect(completionNavigationMocks.scrollIntoView).toHaveBeenCalledWith({
      behavior: "smooth",
      block: "start"
    });
    expect(await screen.findByText("Your payment is recorded. The Sales Invoice is still being prepared.")).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: /^exit instruction$/i })).toBeInTheDocument();
    expect(screen.getByText("Exit authorization is being prepared")).toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /^exit qr code$/i })).not.toBeInTheDocument();
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1);

    const statusRequestCount = routeCalls(fetchMock, "/status").length;
    const completionRefreshButton = screen.getByRole("button", { name: /refresh completion status/i });
    await userEvent.click(completionRefreshButton);

    expect(await screen.findByLabelText("Printable Sales Invoice")).toHaveTextContent("SI-20260523-000001");
    expect(await screen.findByRole("heading", { name: /^exit qr code$/i })).toBeInTheDocument();
    expect(routeCalls(fetchMock, "/receipt-presentation")).toHaveLength(2);
    expect(routeCalls(fetchMock, "/v1/webpay/parking-session")).toHaveLength(1);
    expect(routeCalls(fetchMock, "/status")).toHaveLength(statusRequestCount + 1);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1);
    const receiptHeaders = (routeCalls(fetchMock, "/receipt-presentation")[1][1] as RequestInit).headers as Record<string, string>;
    expect(receiptHeaders["X-Correlation-Id"]).toBe(paymentIntentCorrelationId);
    expect(completionNavigationMocks.scrollIntoView).toHaveBeenCalledTimes(1);
  });

  it("WebPay_WhenNormalCheckStatusReturnsIssuedAuthorization_UpdatesConfirmedCompletionImmediately", async () => {
    const intentPayload = {
      ...successResponse,
      correlationId: "11111111-1111-4111-8111-111111111111",
      selectedProviderCode: "AUB",
      paymentReference: "AUB-SYNC-ISSUED-REFERENCE",
      handoff: {
        type: "QrDisplay",
        qrPayload: "00020101021226760016AUB.TEST.SYNC.ISSUED",
        expiresAt: "2099-05-18T13:30:00+08:00"
      },
      exitInstruction: null,
      exitBy: null,
      exitAuthorizationStatus: null,
      exitAuthorizationExpiresAt: null
    };
    const pendingStatus = {
      ...intentPayload,
      paymentStatus: "PENDING_PROVIDER",
      recoveryState: "NONE",
      replacementAllowed: false
    };
    const confirmedPendingAuthorization = {
      ...intentPayload,
      paymentStatus: "CONFIRMED",
      status: "SUCCEEDED",
      recoveryState: "NONE",
      replacementAllowed: false,
      exitInstruction: null,
      exitBy: null,
      exitAuthorizationStatus: null,
      exitAuthorizationExpiresAt: null
    };
    const confirmedIssuedAuthorization = {
      ...confirmedPendingAuthorization,
      paymentReference: "AUB-SHOULD-NOT-REPLACE-CONFIRMED-REFERENCE",
      exitAuthorizationStatus: "ISSUED",
      exitAuthorizationExpiresAt: "2099-05-18T13:20:00+08:00"
    };
    const fetchMock = stubWebPayFetch({
      resolvePayload: {
        ...successResponse,
        exitInstruction: null,
        exitBy: null,
        exitAuthorizationStatus: null,
        exitAuthorizationExpiresAt: null
      },
      intentPayload,
      paymentStatusPayloads: [
        pendingStatus,
        confirmedPendingAuthorization,
        confirmedIssuedAuthorization
      ]
    });

    render(<App />);
    await resolveTicket("TICKET-COMPLETION-SYNC-ISSUED");
    await continueToPayment();

    expect(await screen.findByRole("heading", { name: /scan to pay with qrph/i })).toBeInTheDocument();
    await userEvent.click(screen.getByRole("button", { name: /^check status$/i }));

    expect(await screen.findByRole("heading", { name: /^payment confirmation$/i })).toBeInTheDocument();
    await waitFor(() => expect(completionNavigationMocks.scrollIntoView).toHaveBeenCalledTimes(1));
    expect(screen.getByText("Exit authorization is being prepared")).toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /^exit qr code$/i })).not.toBeInTheDocument();
    const statusRequestCount = routeCalls(fetchMock, "/status").length;

    await userEvent.click(screen.getByRole("button", { name: /^check status$/i }));

    expect(await screen.findByText("Proceed to exit")).toBeInTheDocument();
    expect(await screen.findByRole("heading", { name: /^exit qr code$/i })).toBeInTheDocument();
    expect(screen.getByText("AUB-SYNC-ISSUED-REFERENCE")).toBeInTheDocument();
    expect(screen.queryByText("AUB-SHOULD-NOT-REPLACE-CONFIRMED-REFERENCE")).not.toBeInTheDocument();
    expect(routeCalls(fetchMock, "/status")).toHaveLength(statusRequestCount + 1);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1);
    expect(completionNavigationMocks.scrollIntoView).toHaveBeenCalledTimes(1);
  });

  it("WebPay_WhenNormalCheckStatusClearsAuthorization_RemovesExitGuidanceImmediately", async () => {
    const intentPayload = {
      ...successResponse,
      correlationId: "11111111-1111-4111-8111-111111111111",
      selectedProviderCode: "AUB",
      paymentReference: "AUB-SYNC-CLEARED-REFERENCE",
      handoff: {
        type: "QrDisplay",
        qrPayload: "00020101021226760016AUB.TEST.SYNC.CLEARED",
        expiresAt: "2099-05-18T13:30:00+08:00"
      },
      exitInstruction: null,
      exitBy: null,
      exitAuthorizationStatus: null,
      exitAuthorizationExpiresAt: null
    };
    const pendingStatus = {
      ...intentPayload,
      paymentStatus: "PENDING_PROVIDER",
      recoveryState: "NONE",
      replacementAllowed: false
    };
    const confirmedIssuedAuthorization = {
      ...intentPayload,
      paymentStatus: "CONFIRMED",
      status: "SUCCEEDED",
      recoveryState: "NONE",
      replacementAllowed: false,
      exitInstruction: null,
      exitBy: null,
      exitAuthorizationStatus: "ISSUED",
      exitAuthorizationExpiresAt: "2099-05-18T13:20:00+08:00"
    };
    const confirmedClearedAuthorization = {
      ...confirmedIssuedAuthorization,
      paymentReference: "AUB-SHOULD-NOT-REPLACE-CLEARED-REFERENCE",
      exitInstruction: null,
      exitBy: null,
      exitAuthorizationStatus: null,
      exitAuthorizationExpiresAt: null
    };
    const fetchMock = stubWebPayFetch({
      resolvePayload: {
        ...successResponse,
        exitInstruction: null,
        exitBy: null,
        exitAuthorizationStatus: null,
        exitAuthorizationExpiresAt: null
      },
      intentPayload,
      paymentStatusPayloads: [
        pendingStatus,
        confirmedIssuedAuthorization,
        confirmedClearedAuthorization
      ]
    });

    render(<App />);
    await resolveTicket("TICKET-COMPLETION-SYNC-CLEARED");
    await continueToPayment();

    expect(await screen.findByRole("heading", { name: /scan to pay with qrph/i })).toBeInTheDocument();
    await userEvent.click(screen.getByRole("button", { name: /^check status$/i }));

    expect(await screen.findByText("Proceed to exit")).toBeInTheDocument();
    expect(await screen.findByRole("heading", { name: /^exit qr code$/i })).toBeInTheDocument();
    await waitFor(() => expect(completionNavigationMocks.scrollIntoView).toHaveBeenCalledTimes(1));
    const statusRequestCount = routeCalls(fetchMock, "/status").length;

    await userEvent.click(screen.getByRole("button", { name: /^check status$/i }));

    expect(await screen.findByText("Exit authorization is being prepared")).toBeInTheDocument();
    expect(screen.queryByText("Proceed to exit")).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /^exit qr code$/i })).not.toBeInTheDocument();
    expect(screen.getByText("AUB-SYNC-CLEARED-REFERENCE")).toBeInTheDocument();
    expect(screen.queryByText("AUB-SHOULD-NOT-REPLACE-CLEARED-REFERENCE")).not.toBeInTheDocument();
    expect(routeCalls(fetchMock, "/status")).toHaveLength(statusRequestCount + 1);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1);
    expect(completionNavigationMocks.scrollIntoView).toHaveBeenCalledTimes(1);
  });

  it("WebPay_WhenNormalCheckStatusReturnsAnotherPaymentIdentity_IgnoresTheCompletionState", async () => {
    const intentPayload = {
      ...successResponse,
      correlationId: "11111111-1111-4111-8111-111111111111",
      selectedProviderCode: "AUB",
      handoff: {
        type: "QrDisplay",
        qrPayload: "00020101021226760016AUB.TEST.SYNC.IDENTITY",
        expiresAt: "2099-05-18T13:30:00+08:00"
      },
      exitAuthorizationStatus: null,
      exitAuthorizationExpiresAt: null
    };
    const fetchMock = stubWebPayFetch({
      resolvePayload: {
        ...successResponse,
        exitAuthorizationStatus: null,
        exitAuthorizationExpiresAt: null
      },
      intentPayload,
      paymentStatusPayloads: [
        {
          ...intentPayload,
          paymentStatus: "PENDING_PROVIDER",
          recoveryState: "NONE",
          replacementAllowed: false
        },
        {
          ...intentPayload,
          paymentAttemptId: "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee",
          parkingSessionId: "99999999-9999-4999-8999-999999999999",
          paymentStatus: "CONFIRMED",
          status: "SUCCEEDED",
          exitAuthorizationStatus: "ISSUED",
          exitAuthorizationExpiresAt: "2099-05-18T13:20:00+08:00"
        }
      ]
    });

    render(<App />);
    await resolveTicket("TICKET-COMPLETION-SYNC-IDENTITY");
    await continueToPayment();

    expect(await screen.findByRole("heading", { name: /scan to pay with qrph/i })).toBeInTheDocument();
    await userEvent.click(screen.getByRole("button", { name: /^check status$/i }));
    await waitFor(() => expect(routeCalls(fetchMock, "/status")).toHaveLength(2));

    expect(screen.queryByRole("heading", { name: /^payment confirmation$/i })).not.toBeInTheDocument();
    expect(screen.queryByText("Proceed to exit")).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /^exit qr code$/i })).not.toBeInTheDocument();
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1);
    expect(completionNavigationMocks.scrollIntoView).not.toHaveBeenCalled();
  });

  it("WebPay_WhenQrAttemptIsReloaded_ResumesFromReadOnlyStatusWithoutCreatingAnotherOrder", async () => {
    const paymentStatusPayload = {
      ...successResponse,
      selectedProviderCode: "AUB",
      handoff: {
        type: "QrDisplay",
        qrPayload: "00020101021226760016AUB.TEST.RESUME",
        expiresAt: "2026-12-02T15:30:00+08:00"
      },
      recoveryState: "NONE",
      replacementAllowed: false
    };
    const fetchMock = stubWebPayFetch({ paymentStatusPayload });
    window.history.pushState(
      {},
      "",
      "/?paymentAttemptId=44444444-4444-4444-4444-444444444444&correlationId=77777777-7777-7777-7777-777777777777"
    );

    render(<App />);

    expect(await screen.findByRole("heading", { name: /scan to pay with qrph/i })).toBeInTheDocument();
    expect(routeCalls(fetchMock, "/v1/webpay/payment-attempts/44444444-4444-4444-4444-444444444444/status"))
      .toHaveLength(1);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
  });

  it("WebPay_WhenApiReturnsError_DisplaysFriendlyError", async () => {
    stubWebPayFetch({
      resolveOk: false,
      resolveStatus: 404,
      resolvePayload: { errorCode: "SESSION_NOT_FOUND", message: "Vendor parking session was not found." }
    });

    render(<App />);

    await userEvent.type(await selectTicketInput(), "UNKNOWN");
    await userEvent.click(screen.getByRole("button", { name: /^continue$/i }));

    expect(await screen.findByRole("alert")).toHaveTextContent("could not find an active parking session");
  });

  it("WebPay_WhenActivePaymentAttemptConflict_ShowsPaymentAlreadyStarted", async () => {
    const fetchMock = stubWebPayFetch({
      intentOk: false,
      intentStatus: 409,
      intentPayload: activePaymentAttemptConflict
    });

    render(<App />);

    await resolveTicket("TICKET-001");
    await continueToPayment();

    expect(await screen.findByRole("heading", { name: /payment already started/i })).toBeInTheDocument();
    expect(screen.getByText(/cannot be resumed directly/i)).toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    expect(routeCalls(fetchMock, "/v1/webpay/parking-session")).toHaveLength(1);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1);
  });

  it("WebPay_WhenPayMongoHandoffRequiresReconciliation_CheckStatusResumesTheSameRedirectOrder", async () => {
    const fetchMock = stubWebPayFetch({
      intentOk: false,
      intentStatus: 409,
      intentPayload: payMongoReconciliationRequired,
      paymentStatusPayload: {
        ...successResponse,
        paymentAttemptId: payMongoReconciliationRequired.paymentAttemptId,
        correlationId: payMongoReconciliationRequired.correlationId,
        selectedProviderCode: "PAYMONGO",
        paymentStatus: "PENDING_PROVIDER",
        handoff: {
          type: "Redirect",
          resumePaymentUrl: "https://payments.test/paymongo-existing-order"
        },
        recoveryState: "NONE",
        replacementAllowed: false
      }
    });

    render(<App />);
    await resolveTicket("TICKET-PAYMONGO-RECOVERY");
    await continueToPayment();

    expect(await screen.findByRole("heading", { name: /payment already started/i })).toBeInTheDocument();
    expect(screen.getByText(/may still be processing/i)).toBeInTheDocument();
    expect(window.location.search).toContain(`paymentAttemptId=${payMongoReconciliationRequired.paymentAttemptId}`);
    await userEvent.click(screen.getByRole("button", { name: /^check status$/i }));

    await waitFor(() => expect(providerCheckoutMocks.redirect).toHaveBeenCalledWith(
      "https://payments.test/paymongo-existing-order"
    ));
    expect(routeCalls(fetchMock, `/v1/webpay/payment-attempts/${payMongoReconciliationRequired.paymentAttemptId}/status`))
      .toHaveLength(1);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1);
  });

  it("WebPay_WhenAubHandoffWasRejected_KeepsTheRecordedAttemptBlockedWithoutAnotherProviderOrder", async () => {
    const fetchMock = stubWebPayFetch({
      intentOk: false,
      intentStatus: 409,
      intentPayload: aubHandoffRejected,
      paymentStatusPayload: {
        ...successResponse,
        paymentAttemptId: aubHandoffRejected.paymentAttemptId,
        correlationId: aubHandoffRejected.correlationId,
        selectedProviderCode: "AUB",
        paymentStatus: "PENDING_PROVIDER",
        handoff: {
          type: "Redirect",
          resumePaymentUrl: "https://payments.test/blocked-aub-order"
        },
        recoveryState: "RECONCILIATION_REQUIRED",
        replacementAllowed: false
      }
    });

    render(<App />);
    await resolveTicket("TICKET-AUB-REJECTED");
    await continueToPayment();

    expect(await screen.findByText(/could not be confirmed safely/i)).toBeInTheDocument();
    await userEvent.click(screen.getByRole("button", { name: /^check status$/i }));
    expect(await screen.findByText(/existing payment is being checked/i)).toBeInTheDocument();
    expect(screen.queryByRole("link", { name: /continue existing payment/i })).not.toBeInTheDocument();
    expect(providerCheckoutMocks.redirect).not.toHaveBeenCalled();
    expect(screen.queryByRole("button", { name: /replacement/i })).not.toBeInTheDocument();
    expect(await screen.findByText(formatCustomerSupportReference(aubHandoffRejected.correlationId)!)).toBeInTheDocument();
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1);
    expect(routeCalls(fetchMock, `/v1/webpay/payment-attempts/${aubHandoffRejected.paymentAttemptId}/status`))
      .toHaveLength(1);
    expect(fetchMock.mock.calls.every(([url]) => String(url).startsWith("/v1/webpay/"))).toBe(true);
  });

  it.each(["Paid", "CONFIRMED"])("WebPay_WhenRecordedHandoffStatusIs%s_WithRetainedRedirect_ReusesInvoiceAndExitCompletionWithoutRedirecting", async (paymentStatus) => {
    const retainedCheckoutUrl = "https://payments.test/already-paid-order";
    const fetchMock = stubWebPayFetch({
      intentOk: false,
      intentStatus: 409,
      intentPayload: payMongoReconciliationRequired,
      paymentStatusPayload: {
        ...successResponse,
        paymentAttemptId: payMongoReconciliationRequired.paymentAttemptId,
        correlationId: payMongoReconciliationRequired.correlationId,
        selectedProviderCode: "PAYMONGO",
        paymentStatus,
        handoff: {
          type: "Redirect",
          resumePaymentUrl: retainedCheckoutUrl
        },
        recoveryState: "NONE",
        replacementAllowed: false
      }
    });

    render(<App />);
    await resolveTicket("TICKET-PAYMONGO-PAID");
    await continueToPayment();
    await userEvent.click(await screen.findByRole("button", { name: /^check status$/i }));

    expect(await screen.findByRole("heading", { name: /^payment confirmation$/i })).toBeInTheDocument();
    expect(await screen.findByLabelText("Printable Sales Invoice")).toHaveTextContent("SI-20260523-000001");
    expect(screen.getByRole("heading", { name: /^exit instruction$/i })).toBeInTheDocument();
    expect(providerCheckoutMocks.redirect).not.toHaveBeenCalled();
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1);
    expect(routeCalls(fetchMock, "/receipt-presentation")).toHaveLength(1);
  });

  it("WebPay_WhenRecordedHandoffIsExpiredAndReplacementAuthorized_WithRetainedRedirect_RevalidatesBeforeReplacement", async () => {
    const fetchMock = stubWebPayFetch({
      intentOk: false,
      intentStatus: 409,
      intentPayload: payMongoReconciliationRequired,
      paymentStatusPayload: {
        ...successResponse,
        paymentAttemptId: payMongoReconciliationRequired.paymentAttemptId,
        correlationId: payMongoReconciliationRequired.correlationId,
        selectedProviderCode: "PAYMONGO",
        paymentStatus: "EXPIRED",
        handoff: {
          type: "Redirect",
          resumePaymentUrl: "https://payments.test/expired-order"
        },
        recoveryState: "EXPIRED",
        replacementAllowed: true
      }
    });

    render(<App />);
    await resolveTicket("TICKET-PAYMONGO-EXPIRED");
    await continueToPayment();
    await userEvent.click(await screen.findByRole("button", { name: /^check status$/i }));

    expect(await screen.findByRole("button", { name: /recheck before replacement/i })).toBeInTheDocument();
    expect(screen.queryByRole("link", { name: /continue existing payment/i })).not.toBeInTheDocument();
    expect(providerCheckoutMocks.redirect).not.toHaveBeenCalled();
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1);

    await userEvent.click(screen.getByRole("button", { name: /recheck before replacement/i }));
    expect(screen.getByRole("alert")).toHaveTextContent(/recheck the parking session and current amount/i);
    expect(routeCalls(fetchMock, "/v1/webpay/parking-session")).toHaveLength(1);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1);

    await userEvent.click(screen.getByRole("button", { name: /^continue$/i }));
    await waitFor(() => expect(routeCalls(fetchMock, "/v1/webpay/parking-session")).toHaveLength(2));
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1);
    expect(providerCheckoutMocks.redirect).not.toHaveBeenCalled();
  });

  it.each([
    ["missing", undefined],
    ["invalid", "not-a-payment-attempt-id"]
  ])("WebPay_WhenRecordedHandoffHas%sAttemptId_ShowsSafeGuidanceWithoutAStatusOrCreateRetry", async (_case, paymentAttemptId) => {
    const fetchMock = stubWebPayFetch({
      intentOk: false,
      intentStatus: 409,
      intentPayload: { ...aubHandoffRejected, paymentAttemptId }
    });

    render(<App />);
    await resolveTicket(`TICKET-${_case.toUpperCase()}-ATTEMPT`);
    await continueToPayment();
    await userEvent.click(await screen.findByRole("button", { name: /^check status$/i }));

    expect(await screen.findByRole("alert")).toHaveTextContent(/reference is missing or invalid/i);
    expect(routeCalls(fetchMock, "/status")).toHaveLength(0);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1);
  });

  it("WebPay_WhenRecordedStatusRequestCompletesAfterLookupChange_IgnoresTheLateResult", async () => {
    type MockStatusResponse = { ok: boolean; status: number; json: () => Promise<unknown> };
    let resolveStatus!: (value: MockStatusResponse) => void;
    const deferredStatus = new Promise<MockStatusResponse>((resolve) => {
      resolveStatus = resolve;
    });
    const nextSession = {
      ...successResponse,
      parkingSessionId: "99999999-9999-4999-8999-999999999999",
      ticketReference: "TICKET-NEW-RECOVERY",
      amountMinorUnits: 7700,
      paymentStatus: "Not Started"
    };
    const fetchMock = stubWebPayFetch({
      resolvePayloads: [successResponse, nextSession],
      intentOk: false,
      intentStatus: 409,
      intentPayload: aubHandoffRejected
    });
    const originalFetch = fetchMock.getMockImplementation()!;
    fetchMock.mockImplementation((url: string, init?: RequestInit) =>
      url.includes(`/v1/webpay/payment-attempts/${aubHandoffRejected.paymentAttemptId}/status`)
        ? deferredStatus
        : originalFetch(url, init));

    render(<App />);
    await resolveTicket("TICKET-OLD-RECOVERY");
    await continueToPayment();
    const checkStatus = await screen.findByRole("button", { name: /^check status$/i });
    await userEvent.click(checkStatus);
    await userEvent.click(checkStatus);
    expect(routeCalls(fetchMock, `/v1/webpay/payment-attempts/${aubHandoffRejected.paymentAttemptId}/status`))
      .toHaveLength(1);

    const ticketInput = await selectTicketInput();
    await userEvent.clear(ticketInput);
    await userEvent.type(ticketInput, "TICKET-NEW-RECOVERY");
    await userEvent.click(screen.getByRole("button", { name: /^continue$/i }));
    expect((await screen.findAllByText("77.00")).length).toBeGreaterThan(0);

    resolveStatus({
      ok: true,
      status: 200,
      json: async () => ({
        ...successResponse,
        paymentAttemptId: aubHandoffRejected.paymentAttemptId,
        paymentStatus: "Paid"
      })
    });
    await waitFor(() => expect(screen.getByText("TICKET-NEW-RECOVERY")).toBeInTheDocument());
    expect(screen.queryByRole("heading", { name: /^payment confirmation$/i })).not.toBeInTheDocument();
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1);
  });

  it("WebPay_WhenOldStatusRequestIsInvalidated_NewAttemptRemainsCheckableAndKeepsItsRequestOwnership", async () => {
    type MockStatusResponse = { ok: boolean; status: number; json: () => Promise<unknown> };
    let resolveOldStatus!: (value: MockStatusResponse) => void;
    let resolveNewStatus!: (value: MockStatusResponse) => void;
    const oldStatus = new Promise<MockStatusResponse>((resolve) => {
      resolveOldStatus = resolve;
    });
    const newStatus = new Promise<MockStatusResponse>((resolve) => {
      resolveNewStatus = resolve;
    });
    const nextSession = {
      ...successResponse,
      parkingSessionId: "99999999-9999-4999-8999-999999999999",
      ticketReference: "TICKET-NEW-OWNER",
      amountMinorUnits: 7700,
      paymentStatus: "Not Started"
    };
    const nextAttempt = {
      ...payMongoReconciliationRequired,
      correlationId: "66666666-6666-4666-8666-666666666666",
      parkingSessionId: nextSession.parkingSessionId,
      paymentAttemptId: "44444444-4444-4444-8444-444444444444",
      ticketReference: nextSession.ticketReference
    };
    const fetchMock = stubWebPayFetch({
      resolvePayloads: [successResponse, nextSession],
      intentOk: false,
      intentStatus: 409,
      intentPayload: aubHandoffRejected
    });
    const originalFetch = fetchMock.getMockImplementation()!;
    let intentRequestCount = 0;
    fetchMock.mockImplementation((url: string, init?: RequestInit) => {
      if (url.endsWith("/v1/webpay/payment-intents")) {
        intentRequestCount += 1;
        if (intentRequestCount === 2) {
          return Promise.resolve({
            ok: false,
            status: 409,
            json: async () => nextAttempt
          });
        }
      }

      if (url.includes(`/v1/webpay/payment-attempts/${aubHandoffRejected.paymentAttemptId}/status`)) {
        return oldStatus;
      }

      if (url.includes(`/v1/webpay/payment-attempts/${nextAttempt.paymentAttemptId}/status`)) {
        return newStatus;
      }

      return originalFetch(url, init);
    });

    render(<App />);
    await resolveTicket("TICKET-OLD-OWNER");
    await continueToPayment();
    await userEvent.click(await screen.findByRole("button", { name: /^check status$/i }));
    expect(screen.getByRole("button", { name: /checking status/i })).toBeDisabled();

    const ticketInput = await selectTicketInput();
    await userEvent.clear(ticketInput);
    await userEvent.type(ticketInput, nextSession.ticketReference);
    await userEvent.click(screen.getByRole("button", { name: /^continue$/i }));
    expect((await screen.findAllByText("77.00")).length).toBeGreaterThan(0);
    await continueToPayment();

    const nextCheckStatus = await screen.findByRole("button", { name: /^check status$/i });
    expect(nextCheckStatus).toBeEnabled();
    await userEvent.click(nextCheckStatus);
    expect(screen.getByRole("button", { name: /checking status/i })).toBeDisabled();

    await act(async () => {
      resolveOldStatus({
        ok: true,
        status: 200,
        json: async () => ({
          ...successResponse,
          paymentAttemptId: aubHandoffRejected.paymentAttemptId,
          paymentStatus: "Paid"
        })
      });
      await Promise.resolve();
      await Promise.resolve();
    });

    expect(screen.getByText(nextSession.ticketReference)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /checking status/i })).toBeDisabled();
    expect(screen.queryByRole("heading", { name: /^payment confirmation$/i })).not.toBeInTheDocument();

    await act(async () => {
      resolveNewStatus({
        ok: true,
        status: 200,
        json: async () => ({
          ...nextSession,
          correlationId: nextAttempt.correlationId,
          paymentAttemptId: nextAttempt.paymentAttemptId,
          selectedProviderCode: nextAttempt.selectedProviderCode,
          paymentMethod: "QRPH",
          paymentStatus: "PENDING_PROVIDER",
          handoff: null,
          recoveryState: "RECONCILIATION_REQUIRED",
          replacementAllowed: false
        })
      });
      await Promise.resolve();
      await Promise.resolve();
    });

    expect(await screen.findByRole("button", { name: /^check status$/i })).toBeEnabled();
    expect(screen.getByText(formatCustomerSupportReference(nextAttempt.correlationId)!)).toBeInTheDocument();
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(2);
  });

  it("WebPay_WhenActivePaymentAttemptHasHandoff_ShowsContinueExistingPayment", async () => {
    stubWebPayFetch({
      intentOk: false,
      intentStatus: 409,
      intentPayload: {
        ...activePaymentAttemptConflict,
        handoff: {
          type: "Redirect",
          resumePaymentUrl: "https://payments.test/existing"
        }
      }
    });

    render(<App />);

    await resolveTicket("TICKET-001");
    await continueToPayment();

    expect(await screen.findByRole("link", { name: /continue existing payment/i })).toHaveAttribute(
      "href",
      "https://payments.test/existing"
    );
    expect(screen.getByRole("button", { name: /check status/i })).toBeInTheDocument();
  });

  it("WebPay_WhenActiveAubQrAttemptExists_ResumesQrWithoutCreatingADuplicate", async () => {
    const qrHandoff = {
      type: "QrDisplay",
      qrPayload: "00020101021226760016AUB.TEST.ACTIVE",
      expiresAt: "2026-12-02T15:30:00+08:00"
    };
    const activeAttempt = {
      ...activePaymentAttemptConflict,
      paymentAttemptId: successResponse.paymentAttemptId,
      selectedProviderCode: "AUB",
      paymentMethod: "QRPH",
      amountMinorUnits: 12500,
      currency: "PHP",
      status: "PENDING_PROVIDER",
      handoff: qrHandoff
    };
    const fetchMock = stubWebPayFetch({
      intentOk: false,
      intentStatus: 409,
      intentPayload: activeAttempt,
      paymentStatusPayload: {
        ...successResponse,
        selectedProviderCode: "AUB",
        handoff: qrHandoff,
        recoveryState: "NONE",
        replacementAllowed: false
      }
    });

    render(<App />);
    await resolveTicket("TICKET-001");
    await continueToPayment();

    expect(await screen.findByRole("heading", { name: /scan to pay with qrph/i })).toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /payment already started/i })).not.toBeInTheDocument();
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1);
    await waitFor(() => expect(routeCalls(fetchMock, "/status")).toHaveLength(1));
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1);
  });

  it("WebPay_WhenActivePaymentAttemptHasNoHandoff_ShowsCheckStatusFallback", async () => {
    stubWebPayFetch({
      intentOk: false,
      intentStatus: 409,
      intentPayload: activePaymentAttemptConflict
    });

    render(<App />);

    await resolveTicket("TICKET-001");
    await continueToPayment();

    expect((await screen.findAllByRole("button", { name: /check status/i })).length).toBeGreaterThan(0);
    expect(screen.queryByRole("link", { name: /continue existing payment/i })).not.toBeInTheDocument();
    expect(screen.getByText(/cannot be resumed directly/i)).toBeInTheDocument();
  });

  it("WebPay_WhenActivePaymentAttemptVisible_OuterContinueDoesNotCreateDuplicateAttempt", async () => {
    const fetchMock = stubWebPayFetch({
      intentOk: false,
      intentStatus: 409,
      intentPayload: activePaymentAttemptConflict
    });

    render(<App />);

    await resolveTicket("TICKET-001");
    await continueToPayment();
    await screen.findAllByRole("button", { name: /check status/i });
    await userEvent.click(screen.getAllByRole("button", { name: /check status/i }).at(-1)!);

    expect(routeCalls(fetchMock, "/v1/webpay/parking-session")).toHaveLength(1);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1);
  });

  it("WebPay_WhenActivePaymentAttemptConflict_DoesNotExposeProviderChoice", async () => {
    stubWebPayFetch({
      intentOk: false,
      intentStatus: 409,
      intentPayload: {
        ...activePaymentAttemptConflict,
        selectedProviderCode: "AUB",
        fallbackProviderCode: "PAYMONGO"
      }
    });

    render(<App />);

    await resolveTicket("TICKET-001");
    await continueToPayment();

    expect(await screen.findByRole("heading", { name: /payment already started/i })).toBeInTheDocument();
    expect(screen.queryByText("AUB")).not.toBeInTheDocument();
    expect(screen.queryByText("PAYMONGO")).not.toBeInTheDocument();
  });

  it("WebPay_WhenActivePaymentAttemptConflict_ShowsOnlyCustomerSafeSupportReference", async () => {
    stubWebPayFetch({
      intentOk: false,
      intentStatus: 409,
      intentPayload: activePaymentAttemptConflict
    });

    render(<App />);

    await resolveTicket("TICKET-001");
    await continueToPayment();
    expect(await screen.findByText(formatCustomerSupportReference("77777777-7777-7777-7777-777777777777")!)).toBeInTheDocument();
    expect(document.body).not.toHaveTextContent("77777777-7777-7777-7777-777777777777");
    expect(document.body).not.toHaveTextContent("55555555-5555-5555-5555-555555555555");
    expect(document.body).not.toHaveTextContent("44444444-4444-4444-4444-444444444444");
  });

  it("WebPay_WhenCameraUnavailable_ShowsManualFallback", async () => {
    vi.stubGlobal("navigator", { mediaDevices: undefined });

    render(<App />);

    await userEvent.click(screen.getByRole("button", { name: /scan qr/i }));

    expect(await screen.findByRole("alert")).toHaveTextContent("Camera is unavailable");
    expect(screen.getByLabelText(/ticket reference/i)).toBeInTheDocument();
  });

  it("WebPay_WhenCameraDenied_ShowsManualFallback", async () => {
    vi.stubGlobal("navigator", {
      mediaDevices: {
        getUserMedia: vi.fn()
      }
    });

    render(<App />);

    await userEvent.click(screen.getByRole("button", { name: /scan qr/i }));

    expect(await screen.findByRole("alert")).toHaveTextContent(/Camera permission was denied|Camera is unavailable/);
    expect(screen.getByLabelText(/ticket reference/i)).toBeInTheDocument();
  });

  it("WebPay_UsesExistingAssetPaths", () => {
    render(<App />);

    expect(screen.getByAltText("ExitPass")).toHaveAttribute("src", "/assets/logo/exitpass-logo.svg");
    expect(screen.getByAltText("Pro Parking")).toHaveAttribute("src", "/assets/logo/proparking-logo.png");
    expect(screen.queryByRole("heading", { name: /payment method/i })).not.toBeInTheDocument();
    expect(screen.queryByText("AUB")).not.toBeInTheDocument();
  });

  it.each([
    ["QRPh", "QRPH"],
    ["GCash", "GCASH"],
    ["Maya", "MAYA"],
    ["Card", "CARD"]
  ])("WebPay_When%sSelected_InitiatesPaymentWithSelectedMethod", async (label, expectedMethod) => {
    const fetchMock = stubWebPayFetch({ intentPayload: { ...successResponse, paymentMethod: expectedMethod } });

    render(<App />);

    await resolveTicket("TICKET-001");
    await userEvent.click(screen.getByLabelText(new RegExp(label, "i")));
    await continueToPayment();

    await waitFor(() => expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1));
    const paymentIntentCall = firstRouteCall(fetchMock, "/v1/webpay/payment-intents");
    const body = JSON.parse((paymentIntentCall[1] as RequestInit).body as string);
    expect(body.paymentMethod).toBe(expectedMethod);
  });

  it("WebPay_WhenPlateEntered_SubmitsPlateNumber", async () => {
    const fetchMock = stubWebPayFetch({ intentPayload: { ...successResponse, paymentMethod: "QRPH" } });

    render(<App />);

    await userEvent.click(screen.getByRole("button", { name: /plate/i }));
    await userEvent.type(screen.getByLabelText(/plate number/i), "abc 1234");
    await userEvent.click(screen.getByRole("button", { name: /^continue$/i }));
    await screen.findByText("Parking Session Summary");
    await continueToPayment();

    await waitFor(() => expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(1));
    const intentCall = firstRouteCall(fetchMock, "/v1/webpay/payment-intents");
    expect(intentCall).toBeDefined();
    const request = intentCall?.[1] as RequestInit;
    const body = JSON.parse(request.body as string);
    expect(body).toMatchObject({
      plateNumber: "ABC 1234",
      paymentMethod: "QRPH",
      siteGroupId: "29b8b4f4-40dd-447b-ac06-dd52e6ad51c5",
      siteId: "93bd3cb3-e806-4c5c-ac8c-df6c4addff14",
      vendorSystemId: "45a625de-9034-4fb6-b527-0950d384e51f",
      tariffSnapshotId: "66666666-6666-6666-6666-666666666666",
      expectedAmountMinorUnits: 12500
    });
    expect((request.headers as Record<string, string>)["X-Correlation-Id"]).toBe(body.correlationId);
    expect(body.correlationId).toBeTruthy();
  });

  it("WebPayReturnPage_LoadsStatusByPaymentAttemptWithoutOfferingAnotherPayment", async () => {
    const fetchMock = stubWebPayFetch();
    window.history.pushState({}, "", "/webpay/payment-return?paymentAttemptId=44444444-4444-4444-4444-444444444444");

    render(<App />);

    expect(screen.getAllByText("Checking payment status").length).toBeGreaterThan(0);
    expect(await screen.findByRole("heading", { name: /payment is still being verified/i })).toBeInTheDocument();
    expect(routeCalls(fetchMock, "/v1/webpay/payment-attempts/44444444-4444-4444-4444-444444444444/status")).toHaveLength(1);
    expect(screen.queryByRole("link", { name: /retry payment/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("link", { name: /pay again/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("link", { name: /start new payment/i })).not.toBeInTheDocument();
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
    expect(screen.queryByText("Parking Session Summary")).not.toBeInTheDocument();
  });

  it("WebPayReturnPage_DoesNotMarkPaidOnlyBecauseOfRedirect", async () => {
    stubWebPayFetch({
      resolvePayload: {
        ...successResponse,
        paymentStatus: "Not Started",
        parkingStatus: "PaymentRequired"
      }
    });
    window.history.pushState({}, "", "/webpay/payment-return?paymentAttemptId=44444444-4444-4444-4444-444444444444&result=success");

    render(<App />);

    expect(await screen.findByRole("heading", { name: /payment is still being verified/i })).toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /payment confirmed/i })).not.toBeInTheDocument();
    expect(screen.queryByText("Parking Session Summary")).not.toBeInTheDocument();
  });

  it("WebPayReturnPage_WhenPaidStatusBelongsToAnotherAttempt_FailsClosedWithoutCompletionNavigation", async () => {
    const fetchMock = stubWebPayFetch({
      paymentStatusPayload: {
        ...successResponse,
        paymentAttemptId: "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee",
        paymentStatus: "Paid"
      }
    });
    window.history.pushState(
      {},
      "",
      "/webpay/payment-return?paymentAttemptId=44444444-4444-4444-4444-444444444444"
    );

    render(<App />);

    expect(await screen.findByRole("alert")).toHaveTextContent(/could not be matched safely/i);
    expect(screen.queryByRole("heading", { name: /^payment confirmation$/i })).not.toBeInTheDocument();
    expect(completionNavigationMocks.scrollIntoView).not.toHaveBeenCalled();
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-attempts/44444444-4444-4444-4444-444444444444/status")).toHaveLength(1);
  });

  it("WebPayReturnPage_WhenPaymentReferenceIsCopied_CopiesOnlyReferenceAndDoesNotCallApi", async () => {
    const fetchMock = stubWebPayFetch({
      resolvePayload: { ...successResponse, paymentStatus: "Paid" }
    });
    const writeText = vi.fn().mockResolvedValue(undefined);
    const restoreClipboard = stubClipboard(writeText);
    window.history.pushState(
      {},
      "",
      "/webpay/payment-return?paymentAttemptId=44444444-4444-4444-4444-444444444444"
    );

    try {
      render(<App />);

      const copyButton = await screen.findByRole("button", { name: "Copy payment reference number" });
      await screen.findByRole("button", { name: /retrieve sales invoice/i });
      const requestCountBeforeCopy = fetchMock.mock.calls.length;

      await userEvent.click(copyButton);

      expect(writeText).toHaveBeenCalledOnce();
      expect(writeText).toHaveBeenCalledWith("PAYMONGO-R35-CUSTOMER-REFERENCE");
      await waitFor(() => expect(copyButton).toHaveTextContent("Copied"));
      expect(fetchMock).toHaveBeenCalledTimes(requestCountBeforeCopy);
      expect(fetchMock.mock.calls.filter((call) => (call[1] as RequestInit | undefined)?.method === "POST")).toHaveLength(0);
    } finally {
      restoreClipboard();
    }
  });

  it("WebPayReturnPage_WhenClipboardWriteFails_RemainsUsableWithoutCallingApi", async () => {
    const fetchMock = stubWebPayFetch({
      resolvePayload: { ...successResponse, paymentStatus: "Paid" }
    });
    const writeText = vi.fn().mockRejectedValue(new DOMException("Denied", "NotAllowedError"));
    const restoreClipboard = stubClipboard(writeText);
    window.history.pushState(
      {},
      "",
      "/webpay/payment-return?paymentAttemptId=44444444-4444-4444-4444-444444444444"
    );

    try {
      render(<App />);

      const copyButton = await screen.findByRole("button", { name: "Copy payment reference number" });
      await screen.findByRole("button", { name: /retrieve sales invoice/i });
      const requestCountBeforeCopy = fetchMock.mock.calls.length;

      await userEvent.click(copyButton);

      await waitFor(() => expect(copyButton).toHaveTextContent("Copy unavailable"));
      expect(screen.getByRole("heading", { name: /^payment confirmation$/i })).toBeInTheDocument();
      expect(fetchMock).toHaveBeenCalledTimes(requestCountBeforeCopy);
    } finally {
      restoreClipboard();
    }
  });

  it("WebPayReturnPage_WhenBackendConfirmsAndReceiptIsAvailable_DisplaysAuthoritativeSalesInvoice", async () => {
    const printSpy = vi.spyOn(window, "print").mockImplementation(() => undefined);
    const fetchMock = stubWebPayFetch({
      resolvePayload: {
        ...successResponse,
        paymentStatus: "Paid",
        parkingStatus: "PaymentRequired",
        paymentMethod: "CARD"
      }
    });
    window.history.pushState(
      {},
      "",
      "/webpay/payment-return?paymentAttemptId=44444444-4444-4444-4444-444444444444&correlationId=77777777-7777-7777-7777-777777777777"
    );

    render(<App />);

    expect(await screen.findByRole("heading", { name: /^payment confirmation$/i })).toBeInTheDocument();
    expect(await screen.findByRole("heading", { name: /^sales invoice$/i })).toBeInTheDocument();
    expect(screen.getByText("PAYMONGO-R35-CUSTOMER-REFERENCE")).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: /^exit instruction$/i })).toBeInTheDocument();
    expect(screen.getByText("Proceed to exit")).toBeInTheDocument();
    expect(screen.getByText(/^Exit by /)).toBeInTheDocument();
    expect(screen.getByText("Additional parking charges will apply if you do not exit by the expiry time.")).toBeInTheDocument();
    expect(screen.getByText("Do not close this page until you have exited the parking lot.")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Copy payment reference number" })).toBeInTheDocument();
    expect(screen.queryByText("Amount Paid")).not.toBeInTheDocument();
    expect(screen.queryByText("Payment Status")).not.toBeInTheDocument();
    expect(screen.queryByText("Payment Completed")).not.toBeInTheDocument();
    expect(screen.queryByText("Parking Session Summary")).not.toBeInTheDocument();
    expect(screen.queryByText(/This presentation is retrieved from/i)).not.toBeInTheDocument();
    expect(document.querySelectorAll(".return-panel > section")).toHaveLength(4);
    expect(screen.queryByText("Fiscal Document Type")).not.toBeInTheDocument();
    expect(screen.queryByText("Fiscal Document Status")).not.toBeInTheDocument();
    expect(screen.queryByText("Recorded At")).not.toBeInTheDocument();
    expect(screen.queryByText("Tender Type")).not.toBeInTheDocument();
    expect(screen.queryByText("Not available")).not.toBeInTheDocument();
    const printableInvoice = screen.getByLabelText("Printable Sales Invoice");
    expect(printableInvoice).toHaveTextContent("SI-20260523-000001");
    expect(printableInvoice.querySelector("pre")?.textContent).toBe(canonicalSalesInvoiceText);
    expect(printableInvoice).toHaveTextContent("BUSINESS DATE");
    expect(printableInvoice).toHaveTextContent("CASHIER");
    expect(printableInvoice).toHaveTextContent("System");
    expect(printableInvoice).toHaveTextContent("DURATION");
    expect(printableInvoice).toHaveTextContent("01:30:00");
    expect(printableInvoice).toHaveTextContent("AMOUNT DUE");
    expect(printableInvoice).toHaveTextContent("TOTAL PAID");
    expect(printableInvoice).not.toHaveTextContent("PROVIDER");
    expect(printableInvoice).not.toHaveTextContent("PayMongo");
    expect(printableInvoice).toHaveAttribute("data-paper-width", "80mm");
    expect(screen.queryByRole("group", { name: /receipt paper width/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "57 mm" })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "58 mm" })).not.toBeInTheDocument();
    expect(screen.queryByText("Presentation Version")).not.toBeInTheDocument();
    expect(screen.queryByText(/44444444-4444-4444-4444-444444444444/i)).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /payment receipt/i })).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: /retrieve sales invoice/i })).toBeInTheDocument();
    expect(fetchMock.mock.calls.some((call) => String(call[0]).includes("/receipt-presentation"))).toBe(true);
    const receiptRequestCount = fetchMock.mock.calls.filter((call) =>
      String(call[0]).includes("/receipt-presentation")
    ).length;

    await userEvent.click(screen.getByRole("button", { name: /download sales invoice/i }));

    await waitFor(() => expect(documentDownloadMocks.save).toHaveBeenCalledWith("SI-20260523-000001.pdf"));
    expect(documentDownloadMocks.html2canvas).toHaveBeenCalledWith(
      printableInvoice,
      expect.objectContaining({ backgroundColor: "#ffffff", scale: 2 })
    );
    expect(documentDownloadMocks.addImage).toHaveBeenCalledOnce();
    expect(printSpy).not.toHaveBeenCalled();
    expect(fetchMock.mock.calls.filter((call) => String(call[0]).includes("/receipt-presentation"))).toHaveLength(
      receiptRequestCount
    );
  });

  it("WebPayReturnPage_WhenStructuredSupplierRowsDrift_StillUsesCanonicalPosText", async () => {
    const receiptWithoutSupplierIdentity = {
      ...salesInvoicePresentationResponse,
      authoritativePresentation: {
        ...salesInvoicePresentationResponse.authoritativePresentation,
        presentation: {
          ...salesInvoicePresentationResponse.authoritativePresentation.presentation,
          sections: salesInvoicePresentationResponse.authoritativePresentation.presentation.sections.map((section) =>
            section.name === "salesInvoiceHeaderSnapshot"
              ? {
                  ...section,
                  rows: section.rows.filter((row) => !row.key.startsWith("salesInvoiceHeaderSnapshot.supplierDeveloper"))
                }
              : section
          )
        }
      }
    };
    stubWebPayFetch({
      resolvePayload: {
        ...successResponse,
        paymentStatus: "Paid",
        paymentMethod: "CARD"
      },
      receiptPayload: receiptWithoutSupplierIdentity
    });
    window.history.pushState(
      {},
      "",
      "/webpay/payment-return?paymentAttemptId=44444444-4444-4444-4444-444444444444&correlationId=77777777-7777-7777-7777-777777777777"
    );

    render(<App />);

    const invoice = await screen.findByLabelText("Printable Sales Invoice");
    expect(invoice.querySelector("pre")?.textContent).toBe(canonicalSalesInvoiceText);
    expect(screen.getByRole("button", { name: /download sales invoice/i })).toBeInTheDocument();
  });

  it("WebPayReturnPage_WhenStructuredMerchantRowsDrift_DoesNotSubstituteSiteName", async () => {
    const receiptWithoutMerchantIdentity = {
      ...salesInvoicePresentationResponse,
      authoritativePresentation: {
        ...salesInvoicePresentationResponse.authoritativePresentation,
        presentation: {
          ...salesInvoicePresentationResponse.authoritativePresentation.presentation,
          sections: salesInvoicePresentationResponse.authoritativePresentation.presentation.sections.map((section) =>
            section.name === "salesInvoiceHeaderSnapshot"
              ? {
                  ...section,
                  rows: section.rows.filter(
                    (row) => row.key !== "salesInvoiceHeaderSnapshot.registeredBusinessName"
                  )
                }
              : section
          )
        }
      }
    };
    stubWebPayFetch({
      resolvePayload: {
        ...successResponse,
        siteName: "Restart 38 Site A",
        paymentStatus: "Paid",
        paymentMethod: "CARD"
      },
      receiptPayload: receiptWithoutMerchantIdentity
    });
    window.history.pushState(
      {},
      "",
      "/webpay/payment-return?paymentAttemptId=44444444-4444-4444-4444-444444444444&correlationId=77777777-7777-7777-7777-777777777777"
    );

    render(<App />);

    const invoice = await screen.findByLabelText("Printable Sales Invoice");
    expect(invoice.querySelector("pre")?.textContent).toBe(canonicalSalesInvoiceText);
    expect(invoice).not.toHaveTextContent("Restart 38 Site A");
  });

  it("WebPayReturnPage_WhenPaid_RendersDownloadableTicketExitQrWithoutMutation", async () => {
    const fetchMock = stubWebPayFetch({
      resolvePayload: { ...successResponse, paymentStatus: "Paid" }
    });
    const anchorClick = vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(() => undefined);
    window.history.pushState({}, "", "/webpay/payment-return?paymentAttemptId=44444444-4444-4444-4444-444444444444");

    render(<App />);

    expect(await screen.findByRole("heading", { name: /^exit qr code$/i })).toBeInTheDocument();
    const qrImage = await screen.findByRole("img", { name: /^exit qr code$/i });
    expect(qrImage).toHaveAttribute("src", "data:image/png;base64,ZXhpdC1xcg==");
    expect(documentDownloadMocks.qrToDataUrl).toHaveBeenCalledWith(
      "TICKET-TEST-023",
      expect.objectContaining({ errorCorrectionLevel: "M" })
    );
    expect(documentDownloadMocks.qrToDataUrl).not.toHaveBeenCalledWith(
      successResponse.paymentAttemptId,
      expect.anything()
    );
    expect(documentDownloadMocks.qrToDataUrl).not.toHaveBeenCalledWith(successResponse.plateNumber, expect.anything());
    expect(screen.getByText("Present this QR code to the scanner at the exit validator.")).toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: /download exit qr code/i }));

    const downloadedLink = document.querySelector<HTMLAnchorElement>('a[download="ExitPass-Ticket-TICKET-TEST-023.png"]');
    expect(downloadedLink).toBeNull();
    expect(anchorClick).toHaveBeenCalledOnce();
    expect(fetchMock.mock.calls.filter((call) => (call[1] as RequestInit | undefined)?.method === "POST")).toHaveLength(0);
  });

  it("SalesInvoice_WhenAuthoritativeChannelIsAptCash_ShowsTenderedAmountAndChange", async () => {
    stubWebPayFetch({
      resolvePayload: {
        ...successResponse,
        paymentStatus: "Paid",
        paymentMethod: "CASH",
        paymentProvider: null
      },
      receiptPayload: {
        ...salesInvoicePresentationResponse,
        authoritativePresentation: {
          canonicalText: canonicalSalesInvoiceText
            .replace("TYPE                          CARD", "TYPE                          CASH")
            .replace("TOTAL PAID                  125.00", "TOTAL PAID                   60.00\r\nTENDERED                     80.00\r\nCHANGE                       20.00"),
          presentation: {
            ...salesInvoicePresentationResponse.authoritativePresentation.presentation,
            sections: [
              ...salesInvoicePresentationResponse.authoritativePresentation.presentation.sections.filter((section) => section.name !== "tenders"),
              {
                name: "tenders",
                rows: [
                  { key: "tenders[0000].tenderTypeCodeKey", label: "Tender Type", displayValue: "CASH" },
                  { key: "tenders[0000].amount", label: "Tender Amount", displayValue: "PHP 60.00" },
                  { key: "tenders[0000].cashReceived", label: "Cash Received", displayValue: "PHP 80.00" },
                  { key: "tenders[0000].change", label: "Change", displayValue: "PHP 20.00" }
                ]
              }
            ]
          }
        }
      }
    });
    window.history.pushState({}, "", "/webpay/payment-return?paymentAttemptId=44444444-4444-4444-4444-444444444444");

    render(<App />);

    const printableInvoice = await screen.findByLabelText("Printable Sales Invoice");
    expect(printableInvoice).toHaveTextContent("CASH");
    expect(printableInvoice).toHaveTextContent("TENDERED");
    expect(printableInvoice).toHaveTextContent("80.00");
    expect(printableInvoice).toHaveTextContent("CHANGE");
    expect(printableInvoice).toHaveTextContent("20.00");
    expect(printableInvoice).toHaveTextContent("TOTAL PAID");
  });

  it("WebPayReturnPage_WhenReceiptIsPending_DoesNotFabricateFallbackReceipt", async () => {
    const fetchMock = stubWebPayFetch({
      resolvePayload: {
        ...successResponse,
        paymentStatus: "Paid"
      },
      receiptOk: false,
      receiptStatus: 409,
      receiptPayload: {
        errorCode: "WEBPAY_RECEIPT_PRESENTATION_NOT_READY",
        message: "Fiscal issuance is not recorded; Sales Invoice presentation is not available yet.",
        retryable: false,
        correlationId: "77777777-7777-7777-7777-777777777777"
      }
    });
    window.history.pushState(
      {},
      "",
      "/webpay/payment-return?paymentAttemptId=44444444-4444-4444-4444-444444444444"
    );

    render(<App />);

    expect(await screen.findByText("Your payment is recorded. The Sales Invoice is still being prepared.")).toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /payment receipt/i })).not.toBeInTheDocument();
    expect(screen.queryByText("SI-20260523-000001")).not.toBeInTheDocument();
    const initialReceiptRequests = routeCalls(fetchMock, "/receipt-presentation").length;

    await userEvent.click(screen.getByRole("button", { name: /retrieve sales invoice/i }));

    await waitFor(() => expect(routeCalls(fetchMock, "/receipt-presentation")).toHaveLength(initialReceiptRequests + 1));
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
  });

  it("WebPayReturnPage_WhenPaymentFailed_ShowsDeterministicFailure", async () => {
    stubWebPayFetch({
      resolvePayload: {
        ...successResponse,
        paymentStatus: "Failed"
      }
    });
    window.history.pushState({}, "", "/webpay/payment-return?paymentAttemptId=44444444-4444-4444-4444-444444444444");

    render(<App />);

    expect(await screen.findByRole("heading", { name: /payment failed/i })).toBeInTheDocument();
    expect(screen.getByText(/could not confirm this payment/i)).toBeInTheDocument();
  });

  it("WebPayReturnPage_WhenPaymentExpired_ShowsDeterministicExpiry", async () => {
    stubWebPayFetch({
      resolvePayload: {
        ...successResponse,
        paymentStatus: "Expired"
      }
    });
    window.history.pushState({}, "", "/webpay/payment-return?paymentAttemptId=44444444-4444-4444-4444-444444444444");

    render(<App />);

    expect(await screen.findByRole("heading", { name: /payment expired/i })).toBeInTheDocument();
    expect(screen.getByText(/checkout session expired/i)).toBeInTheDocument();
  });

  it("WebPayReturnPage_WhenConfirmedWithExitInstruction_RendersExitGuidance", async () => {
    stubWebPayFetch({
      resolvePayload: {
        ...successResponse,
        paymentStatus: "Paid",
        exitInstruction: {
          status: "ISSUED",
          message: "Proceed to the exit lane and present your ticket.",
          laneName: "Main Exit",
          exitBy: "2099-05-23T13:15:00+08:00"
        },
        providerRawPayload: {
          secret: "do-not-render"
        }
      }
    });
    window.history.pushState({}, "", "/webpay/payment-return?paymentAttemptId=44444444-4444-4444-4444-444444444444");

    render(<App />);

    expect(await screen.findByRole("heading", { name: /^exit instruction$/i })).toBeInTheDocument();
    expect(screen.getByText("Proceed to exit")).toBeInTheDocument();
    expect(screen.getByText(/^Exit by /)).toBeInTheDocument();
    expect(screen.getByText("Additional parking charges will apply if you do not exit by the expiry time.")).toBeInTheDocument();
    expect(screen.getByText("Do not close this page until you have exited the parking lot.")).toBeInTheDocument();
    expect(screen.queryByText("Proceed to the exit lane and present your ticket.")).not.toBeInTheDocument();
    expect(screen.queryByText("Lane: Main Exit")).not.toBeInTheDocument();
    expect(screen.queryByText(/do-not-render/i)).not.toBeInTheDocument();
  });

  it("WebPayReturnPage_WhenIssuedExitAuthorizationIsExpired_FailsClosedWithoutExitQr", async () => {
    stubWebPayFetch({
      paymentStatusPayload: {
        ...successResponse,
        paymentStatus: "Paid",
        exitAuthorizationStatus: "ISSUED",
        exitAuthorizationExpiresAt: "2000-01-01T00:00:00+08:00"
      }
    });
    window.history.pushState({}, "", "/webpay/payment-return?paymentAttemptId=44444444-4444-4444-4444-444444444444");

    render(<App />);

    expect(await screen.findByText("Exit authorization expired")).toBeInTheDocument();
    expect(screen.queryByText("Proceed to exit")).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /^exit qr code$/i })).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: /refresh completion status/i })).toBeInTheDocument();
  });

  it("WebPayReturnPage_WhenIssuedExitAuthorizationExpiresWhileOpen_RemovesExitQrWithoutNetworkActivity", async () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date("2026-05-18T05:19:00.000Z"));
    const fetchMock = stubWebPayFetch({
      paymentStatusPayload: {
        ...successResponse,
        paymentStatus: "Paid",
        exitAuthorizationStatus: "ISSUED",
        exitAuthorizationExpiresAt: "2026-05-18T13:20:00+08:00"
      }
    });
    window.history.pushState({}, "", "/webpay/payment-return?paymentAttemptId=44444444-4444-4444-4444-444444444444");

    render(<App />);
    await act(async () => {
      await Promise.resolve();
      await Promise.resolve();
    });

    expect(screen.getByText("Proceed to exit")).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: /^exit qr code$/i })).toBeInTheDocument();
    const totalRequestCount = fetchMock.mock.calls.length;
    const statusRequestCount = routeCalls(fetchMock, "/status").length;
    const paymentIntentRequestCount = routeCalls(fetchMock, "/v1/webpay/payment-intents").length;

    await act(async () => {
      await vi.advanceTimersByTimeAsync(60_001);
    });

    expect(screen.getByText("Exit authorization expired")).toBeInTheDocument();
    expect(screen.queryByText("Proceed to exit")).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /^exit qr code$/i })).not.toBeInTheDocument();
    expect(fetchMock).toHaveBeenCalledTimes(totalRequestCount);
    expect(routeCalls(fetchMock, "/status")).toHaveLength(statusRequestCount);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(paymentIntentRequestCount);
  });

  it("WebPayReturnPage_WhenConfirmedWithoutExitAuthorization_RendersPreparingState", async () => {
    const canonicalPaymentAttemptId = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee";
    const fetchMock = stubWebPayFetch({
      paymentStatusPayloads: [
        {
          ...successResponse,
          paymentAttemptId: canonicalPaymentAttemptId,
          paymentStatus: "Paid",
          exitInstruction: null,
          exitAuthorizationStatus: null,
          exitAuthorizationExpiresAt: null
        },
        {
          ...successResponse,
          paymentAttemptId: canonicalPaymentAttemptId,
          paymentStatus: "Paid",
          exitInstruction: {
            status: "ISSUED",
            exitBy: "2099-05-18T13:20:00+08:00"
          },
          exitAuthorizationStatus: "ISSUED",
          exitAuthorizationExpiresAt: "2099-05-18T13:20:00+08:00"
        }
      ]
    });
    window.history.pushState({}, "", `/webpay/payment-return?paymentAttemptId=${canonicalPaymentAttemptId.toUpperCase()}`);

    render(<App />);

    expect(await screen.findByRole("heading", { name: /^exit instruction$/i })).toBeInTheDocument();
    expect(screen.getByText("Exit authorization is being prepared")).toBeInTheDocument();
    expect(screen.getByText("Please try again shortly.")).toBeInTheDocument();
    expect(screen.queryByText("Proceed to exit")).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /^exit qr code$/i })).not.toBeInTheDocument();

    const initialStatusRequests = routeCalls(fetchMock, "/status").length;
    await userEvent.click(screen.getByRole("button", { name: /refresh completion status/i }));

    expect(await screen.findByText("Proceed to exit")).toBeInTheDocument();
    expect(await screen.findByRole("heading", { name: /^exit qr code$/i })).toBeInTheDocument();
    expect(routeCalls(fetchMock, "/v1/webpay/parking-session")).toHaveLength(0);
    expect(routeCalls(fetchMock, "/status")).toHaveLength(initialStatusRequests + 1);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
  });

  it("WebPayReturnPage_WhenCompletionRefreshReturnsAnotherAttempt_FailsClosed", async () => {
    const fetchMock = stubWebPayFetch({
      paymentStatusPayloads: [
        {
          ...successResponse,
          paymentStatus: "Paid",
          exitAuthorizationStatus: null,
          exitAuthorizationExpiresAt: null
        },
        {
          ...successResponse,
          paymentAttemptId: "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee",
          paymentStatus: "Paid",
          exitAuthorizationStatus: "ISSUED",
          exitAuthorizationExpiresAt: "2099-05-18T13:20:00+08:00"
        }
      ]
    });
    window.history.pushState({}, "", "/webpay/payment-return?paymentAttemptId=44444444-4444-4444-4444-444444444444");

    render(<App />);

    expect(await screen.findByText("Exit authorization is being prepared")).toBeInTheDocument();
    await userEvent.click(screen.getByRole("button", { name: /refresh completion status/i }));

    expect(await screen.findByText(/could not be matched safely/i)).toBeInTheDocument();
    expect(screen.queryByText("Proceed to exit")).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /^exit qr code$/i })).not.toBeInTheDocument();
    expect(routeCalls(fetchMock, "/status")).toHaveLength(2);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
  });

  it("WebPayReturnPage_WhenFiscalIssuanceFails_KeepsPaymentConfirmedAndRecoversThroughCompletionRefresh", async () => {
    const fetchMock = stubWebPayFetch({
      paymentStatusPayloads: [
        {
          ...successResponse,
          paymentStatus: "Paid",
          exitAuthorizationStatus: null,
          exitAuthorizationExpiresAt: null
        },
        {
          ...successResponse,
          paymentStatus: "Paid",
          exitAuthorizationStatus: "ISSUED",
          exitAuthorizationExpiresAt: "2099-05-18T13:20:00+08:00"
        }
      ],
      receiptResponses: [
        {
          ok: false,
          status: 409,
          payload: {
            errorCode: "WEBPAY_FISCAL_ISSUANCE_FAILED",
            message: "Fiscal issuance failed.",
            retryable: true,
            correlationId: "77777777-7777-7777-7777-777777777777"
          }
        },
        { ok: true, status: 200, payload: salesInvoicePresentationResponse }
      ]
    });
    window.history.pushState(
      {},
      "",
      "/webpay/payment-return?paymentAttemptId=44444444-4444-4444-4444-444444444444"
    );

    render(<App />);

    expect(await screen.findByRole("heading", { name: /^payment confirmation$/i })).toBeInTheDocument();
    expect(await screen.findByText("Sales Invoice issuance failed. Please contact support.")).toBeInTheDocument();
    expect(screen.getByText("Exit authorization is being prepared")).toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /^exit qr code$/i })).not.toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: /refresh completion status/i }));

    expect(await screen.findByLabelText("Printable Sales Invoice")).toHaveTextContent("SI-20260523-000001");
    expect(await screen.findByRole("heading", { name: /^exit qr code$/i })).toBeInTheDocument();
    expect(routeCalls(fetchMock, "/receipt-presentation")).toHaveLength(2);
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
  });

  it("WebPayReturnPage_WhenInvoiceExistsButPresentationIsUnavailable_DistinguishesPresentationFailure", async () => {
    stubWebPayFetch({
      paymentStatusPayload: {
        ...successResponse,
        paymentStatus: "Paid",
        exitAuthorizationStatus: null
      },
      receiptOk: false,
      receiptStatus: 503,
      receiptPayload: {
        errorCode: "POS_SERVER_RECEIPT_PRESENTATION_UNAVAILABLE",
        message: "POS presentation channel unavailable.",
        retryable: true,
        correlationId: "77777777-7777-7777-7777-777777777777"
      }
    });
    window.history.pushState(
      {},
      "",
      "/webpay/payment-return?paymentAttemptId=44444444-4444-4444-4444-444444444444"
    );

    render(<App />);

    expect(await screen.findByRole("heading", { name: /^payment confirmation$/i })).toBeInTheDocument();
    expect(await screen.findByText("Sales Invoice retrieval is temporarily unavailable. Please try again shortly.")).toBeInTheDocument();
    expect(screen.getByText("Sales Invoice presentation unavailable")).toBeInTheDocument();
    expect(screen.queryByText("Sales Invoice processing is pending")).not.toBeInTheDocument();
  });

  it("WebPayReturnPage_WhenContinuityRequiresOperationalHandling_KeepsInternalStateOutOfCustomerPresentation", async () => {
    stubWebPayFetch({
      resolvePayload: {
        ...successResponse,
        paymentStatus: "Paid",
        sessionSource: "VENDOR_SESSION_PROJECTION",
        tariffSource: "EXITPASS_CONTINUITY",
        tariffVersion: "EXITPASS-CONTINUITY:PITX-L3-CAR-V1",
        degraded: true,
        manualExitRequired: true,
        exitInstruction: null,
        exitAuthorizationStatus: "MANUAL_EXIT_REQUIRED"
      }
    });
    window.history.pushState({}, "", "/webpay/payment-return?paymentAttemptId=44444444-4444-4444-4444-444444444444");

    render(<App />);

    expect(await screen.findByRole("heading", { name: /^exit instruction$/i })).toBeInTheDocument();
    expect(screen.getByText("Keep your Sales Invoice available and follow the parking site's exit instructions.")).toBeInTheDocument();
    expect(screen.queryByText("Exit authorization is being prepared")).not.toBeInTheDocument();
    expect(document.body).not.toHaveTextContent(/projection|continuity|degraded|fallback|hikcentral|tariff source|manual exit/i);
  });

  it("WebPayCancelledPage_AllowsStatusRefreshWithoutOfferingAnotherPayment", async () => {
    const fetchMock = stubWebPayFetch({
      resolvePayload: {
        ...successResponse,
        ticketReference: "WEBPAY-20260523-FRESH-011",
        paymentStatus: "Not Started",
        parkingStatus: "PaymentRequired"
      }
    });
    window.history.pushState({}, "", "/webpay/payment-cancelled?paymentAttemptId=44444444-4444-4444-4444-444444444444");

    render(<App />);

    expect(await screen.findByRole("heading", { name: /payment was cancelled/i })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /check status/i })).toBeInTheDocument();
    expect(screen.queryByRole("link", { name: /retry payment/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("link", { name: /pay again/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("link", { name: /start new payment/i })).not.toBeInTheDocument();
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);

    await userEvent.click(screen.getByRole("button", { name: /check status/i }));
    await waitFor(() => expect(routeCalls(fetchMock, "/v1/webpay/payment-attempts/44444444-4444-4444-4444-444444444444/status")).toHaveLength(2));
    expect(routeCalls(fetchMock, "/v1/webpay/payment-intents")).toHaveLength(0);
  });
});
