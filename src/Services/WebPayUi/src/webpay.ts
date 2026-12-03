import type {
  ActivePaymentAttemptState,
  ApiError,
  CustomerDigitalSalesInvoiceResponse,
  ParkingSessionResolveRequest,
  ParkingSessionResolveResponse,
  PaymentIntentRequest,
  PaymentIntentResponse,
  StatutoryDiscountEntitlementType,
  WebPayPaymentAttemptStatusResponse,
  WebPayPaymentRecoveryState,
  WebPayReceiptPresentationResponse,
  WebPayHandoff,
  WebPayStatutoryDiscountAvailabilityResponse,
  WebPayStatutoryDiscountApplicationRequest,
  WebPayStatutoryDiscountPendingLifecycleRediscoveryRequest,
  WebPayStatutoryDiscountPendingLifecycleRediscoveryResponse,
  WebPayStatutoryDiscountDecisionRequest,
  WebPayStatutoryDiscountDecisionResponse
} from "./types";
import { maskStatutoryIdReference } from "./statutoryIdMasking";

const paymentIntentPath = "/v1/webpay/payment-intents";
const parkingSessionResolvePath = "/v1/webpay/parking-session";
const receiptPresentationPathPrefix = "/v1/webpay/payment-attempts";
const statutoryDiscountAvailabilityPath = "/v1/webpay/statutory-discounts/availability";
const statutoryDiscountPendingLifecycleRediscoveryPath = "/v1/webpay/statutory-discounts/pending-lifecycle/rediscover";
const statutoryDiscountDecisionPath = "/v1/webpay/statutory-discounts/decisions";
const activePaymentAttemptErrorCode = "ACTIVE_PAYMENT_ATTEMPT_EXISTS";
const paymentProviderHandoffReconciliationRequiredErrorCode = "PAYMENT_PROVIDER_HANDOFF_RECONCILIATION_REQUIRED";
const paymentProviderHandoffRejectedErrorCode = "PAYMENT_PROVIDER_HANDOFF_REJECTED";
const refreshRequiredErrorCode = "PAYABLE_BASIS_REFRESH_REQUIRED";
const customerDigitalSalesInvoicePath = "/v1/webpay/digital-sales-invoices/presentation";

export class ActivePaymentAttemptError extends Error {
  public readonly activePaymentAttempt: ActivePaymentAttemptState;

  public constructor(activePaymentAttempt: ActivePaymentAttemptState) {
    super(activePaymentAttempt.message);
    this.name = "ActivePaymentAttemptError";
    this.activePaymentAttempt = activePaymentAttempt;
  }
}

export class PayableBasisRefreshRequiredError extends Error {
  public readonly errorCode?: string;
  public readonly correlationId?: string;

  public constructor(errorCode: string | undefined, message: string, correlationId?: string) {
    super(message);
    this.name = "PayableBasisRefreshRequiredError";
    this.errorCode = errorCode;
    this.correlationId = correlationId;
  }
}

export class StatutoryDiscountDecisionError extends Error {
  public readonly errorCode?: string;
  public readonly retryable: boolean;
  public readonly correlationId?: string;

  public constructor(errorCode: string | undefined, message: string, retryable: boolean, correlationId?: string) {
    super(message);
    this.name = "StatutoryDiscountDecisionError";
    this.errorCode = errorCode;
    this.retryable = retryable;
    this.correlationId = correlationId;
  }
}

type WebPaySiteContext = Pick<PaymentIntentRequest, "siteGroupId" | "siteId" | "vendorSystemId">;

export function normalizeTicketReference(rawValue: string): string {
  const value = rawValue.trim();
  if (!value) {
    return "";
  }

  try {
    const parsed = JSON.parse(value) as Record<string, unknown>;
    const ticketValue = parsed.ticketReference ?? parsed.ticket_reference ?? parsed.ticket ?? parsed.ref;
    if (typeof ticketValue === "string") {
      return ticketValue.trim();
    }
  } catch {
    // Not a JSON QR payload; continue with URL and plain text handling.
  }

  try {
    const url = new URL(value);
    const ticketValue =
      url.searchParams.get("ticketReference") ??
      url.searchParams.get("ticket_reference") ??
      url.searchParams.get("ticket") ??
      url.searchParams.get("ref");
    if (ticketValue) {
      return ticketValue.trim();
    }
  } catch {
    // Not a URL QR payload; use the scanned text as the ticket reference.
  }

  return value;
}

export function extractPaymentIntentContext(rawValue: string): WebPaySiteContext {
  const value = rawValue.trim();
  if (!value) {
    return {};
  }

  try {
    const parsed = JSON.parse(value) as Record<string, unknown>;
    return {
      siteGroupId: getStringValue(parsed, "siteGroupId", "site_group_id"),
      siteId: getStringValue(parsed, "siteId", "site_id"),
      vendorSystemId: getStringValue(parsed, "vendorSystemId", "vendor_system_id", "vendor")
    };
  } catch {
    // Not a JSON QR payload; continue with URL context handling.
  }

  try {
    const url = new URL(value);
    return {
      siteGroupId: getQueryValue(url, "siteGroupId", "site_group_id"),
      siteId: getQueryValue(url, "siteId", "site_id"),
      vendorSystemId: getQueryValue(url, "vendorSystemId", "vendor_system_id", "vendor")
    };
  } catch {
    return {};
  }
}

export function getApiBaseUrl(): string {
  return (import.meta.env.VITE_WEBPAY_API_BASE_URL ?? "").replace(/\/+$/, "");
}

export function createCorrelationId(): string {
  return globalThis.crypto?.randomUUID?.() ?? `webpay-${Date.now()}-${Math.random().toString(16).slice(2)}`;
}

export async function retrieveCustomerDigitalSalesInvoice(
  accessToken: string,
  fetchImpl: typeof fetch = fetch
): Promise<CustomerDigitalSalesInvoiceResponse> {
  const token = accessToken.trim();
  if (!token) {
    throw new Error("Sales Invoice unavailable or link expired.");
  }

  const response = await fetchImpl(`${getApiBaseUrl()}${customerDigitalSalesInvoicePath}`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ accessToken: token })
  });
  const payload = (await response.json().catch(() => null)) as CustomerDigitalSalesInvoiceResponse | null;
  if (!response.ok || !payload || typeof payload.canonicalText !== "string" || !payload.canonicalText.trim()) {
    throw new Error("Sales Invoice unavailable or link expired.");
  }

  return payload;
}

export function createRequestReference(): string {
  return createCorrelationId();
}

export function createStatutoryDecisionIdempotencyKey(parkingSessionId: string, entitlementType: StatutoryDiscountEntitlementType): string {
  const normalizedSessionId = parkingSessionId.trim();
  if (!normalizedSessionId) {
    throw new Error("Parking session is required before requesting a statutory discount.");
  }

  return `webpay-statutory-discount-decision:${normalizedSessionId}:${entitlementType}:${createCorrelationId()}`;
}

export function createStatutoryApplicationIdempotencyKey(statutoryDiscountDecisionCommandId: string): string {
  const normalizedDecisionId = statutoryDiscountDecisionCommandId.trim();
  if (!normalizedDecisionId) {
    throw new Error("Statutory discount request reference is required before applying the approved discount.");
  }

  return `webpay-statutory-discount-application:${normalizedDecisionId}`;
}

function withCorrelationId<TRequest extends object>(request: TRequest): TRequest & { correlationId: string } {
  const existing = (request as { correlationId?: unknown }).correlationId;
  const correlationId = typeof existing === "string" && existing.trim() ? existing.trim() : createCorrelationId();

  return {
    ...request,
    correlationId
  };
}

function jsonHeaders(correlationId: string): HeadersInit {
  return {
    "Content-Type": "application/json",
    "X-Correlation-Id": correlationId
  };
}

export function getDefaultSiteContext(): WebPaySiteContext {
  return {
    siteGroupId: (import.meta.env.VITE_WEBPAY_DEFAULT_SITE_GROUP_ID ?? "").trim() || undefined,
    siteId: (import.meta.env.VITE_WEBPAY_DEFAULT_SITE_ID ?? "").trim() || undefined,
    vendorSystemId: (import.meta.env.VITE_WEBPAY_DEFAULT_VENDOR_SYSTEM_ID ?? "").trim() || undefined
  };
}

export function buildPaymentIntentBody(
  request: PaymentIntentRequest,
  defaultContext: WebPaySiteContext = getDefaultSiteContext()
): PaymentIntentRequest {
  /*
   * ExitPass v1.2 BRD 18.3 Payment Initiation.
   * ExitPass v1.2 SDD 10.2.4 Initiate Payment Attempt.
   * Invariant: WebPay submits only the customer-selected payment method. Provider routing and fallback
   * remain server-owned and are never selected by the browser.
   */
  if (!["QRPH", "GCASH", "MAYA", "CARD"].includes(request.paymentMethod)) {
    throw new Error("Only QRPh, GCash, Maya, and Card payment are available right now.");
  }

  const body: PaymentIntentRequest = {
    paymentMethod: request.paymentMethod
  };

  const siteGroupId = firstNonBlank(request.siteGroupId, defaultContext.siteGroupId);
  const siteId = firstNonBlank(request.siteId, defaultContext.siteId);
  const vendorSystemId = firstNonBlank(request.vendorSystemId, defaultContext.vendorSystemId);

  if (siteGroupId) {
    body.siteGroupId = siteGroupId;
  }

  if (siteId) {
    body.siteId = siteId;
  }

  if (vendorSystemId) {
    body.vendorSystemId = vendorSystemId;
  }

  if (request.ticketReference?.trim()) {
    body.ticketReference = request.ticketReference.trim();
  }

  if (request.plateNumber?.trim()) {
    body.plateNumber = request.plateNumber.trim().toUpperCase();
  }

  if (request.tariffSnapshotId?.trim()) {
    body.tariffSnapshotId = request.tariffSnapshotId.trim();
  }

  if (Number.isFinite(request.expectedAmountMinorUnits)) {
    body.expectedAmountMinorUnits = request.expectedAmountMinorUnits;
  }

  if (request.expectedCurrency?.trim()) {
    body.expectedCurrency = request.expectedCurrency.trim().toUpperCase();
  }

  if (request.statutoryDiscountDecisionCommandId?.trim()) {
    body.statutoryDiscountDecisionCommandId = request.statutoryDiscountDecisionCommandId.trim();
  }

  if (request.statutoryDiscountPayableBasisApplicationCommandId?.trim()) {
    body.statutoryDiscountPayableBasisApplicationCommandId = request.statutoryDiscountPayableBasisApplicationCommandId.trim();
  }

  if (request.invoiceCustomerInformation) {
    body.invoiceCustomerInformation = {
      customerName: request.invoiceCustomerInformation.customerName.trim(),
      address: request.invoiceCustomerInformation.address.trim(),
      tin: request.invoiceCustomerInformation.tin.trim(),
      businessStyle: request.invoiceCustomerInformation.businessStyle.trim(),
      statutoryIdNumber: request.invoiceCustomerInformation.statutoryIdNumber.trim()
    };
  }

  if (request.correlationId?.trim()) {
    body.correlationId = request.correlationId.trim();
  }

  return body;
}

export function buildParkingSessionResolveBody(
  request: ParkingSessionResolveRequest,
  defaultContext: WebPaySiteContext = getDefaultSiteContext()
): ParkingSessionResolveRequest {
  const body = buildPaymentIntentBody(
    {
      ...request,
      paymentMethod: "QRPH"
    },
    defaultContext
  );

  const { paymentMethod: _, ...resolveBody } = body;
  return resolveBody;
}

export async function resolveParkingSession(
  request: ParkingSessionResolveRequest,
  fetchImpl: typeof fetch = fetch
): Promise<ParkingSessionResolveResponse> {
  const body = buildParkingSessionResolveBody(request);
  if (!body.vendorSystemId) {
    throw new Error("WebPay is missing vendor configuration. Set VITE_WEBPAY_DEFAULT_VENDOR_SYSTEM_ID for local testing.");
  }

  const correlatedBody = withCorrelationId(body);

  const response = await fetchImpl(`${getApiBaseUrl()}${parkingSessionResolvePath}`, {
    method: "POST",
    headers: jsonHeaders(correlatedBody.correlationId),
    body: JSON.stringify(correlatedBody)
  });

  const payload = (await response.json().catch(() => ({}))) as ParkingSessionResolveResponse | ApiError;
  if (!response.ok) {
    const error = payload as ApiError;
    throw new Error(toParkingLookupError(error.errorCode));
  }

  return payload as ParkingSessionResolveResponse;
}

export function toParkingLookupError(errorCode?: string): string {
  switch ((errorCode ?? "").toUpperCase()) {
    case "INVALID_TICKET":
    case "INVALID_PLATE":
    case "INVALID_TICKET_OR_PLATE":
    case "VALIDATION_FAILED":
      return "Check the ticket reference or plate number and try again.";
    case "SESSION_NOT_FOUND":
    case "PARKING_SESSION_NOT_FOUND":
      return "We could not find an active parking session for those details.";
    case "AMBIGUOUS_MATCH":
    case "VENDOR_SESSION_AMBIGUOUS":
      return "Multiple matching parking sessions were found. Please use the ticket reference instead.";
    case "INVALID_VENDOR_ROUTING_SCOPE":
    case "SITE_ADAPTER_MAPPING_NOT_FOUND":
    case "SITE_ADAPTER_IMMUTABLE_ROUTE_MISMATCH":
    case "VENDOR_CONFIGURATION_ERROR":
    case "VENDOR_UNAVAILABLE":
    case "VENDOR_PARKING_RESOLUTION_FAILED":
      return "Parking lookup is temporarily unavailable. Please try again shortly.";
    case "TARIFF_CALCULATION_FAILED":
    case "TARIFF_SNAPSHOT_NOT_FOUND":
    case "TARIFF_SNAPSHOT_INVALID":
      return "We could not calculate the parking fee. Please try again shortly.";
    default:
      return "Parking session could not be resolved. Please try again.";
  }
}

export async function retrievePaymentStatus(
  paymentAttemptId: string,
  correlationId?: string,
  fetchImpl: typeof fetch = fetch
): Promise<WebPayPaymentAttemptStatusResponse> {
  /*
   * ExitPass v1.2 BRD 18.3 Payment Initiation.
   * ExitPass v1.2 SDD 10.2.4 Initiate Payment Attempt.
   * Invariant: WebPay status display is read-only and must derive payment state from server-side
   * Central PMS status, never from checkout redirect state.
   */
  const normalizedPaymentAttemptId = paymentAttemptId.trim();
  if (!normalizedPaymentAttemptId) {
    throw new Error("Payment reference is missing.");
  }

  const requestCorrelationId = correlationId?.trim() || createCorrelationId();
  const response = await fetchImpl(
    `${getApiBaseUrl()}${receiptPresentationPathPrefix}/${encodeURIComponent(normalizedPaymentAttemptId)}/status`,
    {
      method: "GET",
      headers: { "X-Correlation-Id": requestCorrelationId }
    }
  );
  const payload = (await response.json().catch(() => ({}))) as WebPayPaymentAttemptStatusResponse | ApiError;
  if (!response.ok) {
    const error = payload as ApiError;
    throw new Error(toPaymentAttemptStatusMessage(error.errorCode));
  }

  return payload as WebPayPaymentAttemptStatusResponse;
}

function toPaymentAttemptStatusMessage(errorCode?: string): string {
  switch ((errorCode ?? "").toUpperCase()) {
    case "PAYMENT_ATTEMPT_ID_REQUIRED":
    case "INVALID_REQUEST":
      return "Payment reference is missing.";
    case "WEBPAY_PAYMENT_ATTEMPT_NOT_FOUND":
    case "PAYMENT_ATTEMPT_NOT_FOUND":
    case "UNKNOWN_PAYMENT_ATTEMPT":
      return "Payment reference was not found.";
    default:
      return "Payment status is temporarily unavailable. Please try again shortly.";
  }
}

export async function retrieveReceiptPresentation(
  paymentAttemptId: string,
  correlationId?: string,
  fetchImpl: typeof fetch = fetch
): Promise<WebPayReceiptPresentationResponse> {
  const normalizedPaymentAttemptId = paymentAttemptId.trim();
  if (!normalizedPaymentAttemptId) {
    throw new Error("Payment reference is missing.");
  }

  const requestCorrelationId = correlationId?.trim() || createCorrelationId();
  const response = await fetchImpl(
    `${getApiBaseUrl()}${receiptPresentationPathPrefix}/${encodeURIComponent(normalizedPaymentAttemptId)}/receipt-presentation`,
    {
      method: "GET",
      headers: {
        "X-Correlation-Id": requestCorrelationId
      }
    }
  );

  const payload = (await response.json().catch(() => ({}))) as WebPayReceiptPresentationResponse | ApiError;
  if (!response.ok) {
    const error = payload as ApiError;
    throw new ReceiptPresentationError(
      error.errorCode,
      toReceiptPresentationMessage(error.errorCode, error.message),
      Boolean(error.retryable),
      error.correlationId
    );
  }

  if (!hasCanonicalSalesInvoiceText(payload)) {
    throw new ReceiptPresentationError(
      "MALFORMED_WEBPAY_RECEIPT_PRESENTATION_RESPONSE",
      "Sales Invoice presentation is temporarily unavailable.",
      true
    );
  }

  return payload as WebPayReceiptPresentationResponse;
}

export async function retrieveStatutoryReceiptPresentation(
  applicationCommandId: string,
  decisionCommandId: string,
  parkingSessionId: string,
  correlationId?: string,
  fetchImpl: typeof fetch = fetch
): Promise<WebPayReceiptPresentationResponse> {
  const query = new URLSearchParams({ decisionCommandId, parkingSessionId });
  const response = await fetchImpl(
    `${getApiBaseUrl()}/v1/webpay/statutory-applications/${encodeURIComponent(applicationCommandId)}/receipt-presentation?${query}`,
    { headers: { "X-Correlation-Id": correlationId?.trim() || createCorrelationId() } }
  );
  const payload = (await response.json().catch(() => ({}))) as WebPayReceiptPresentationResponse | ApiError;
  if (!response.ok) {
    const error = payload as ApiError;
    throw new ReceiptPresentationError(
      error.errorCode,
      toReceiptPresentationMessage(error.errorCode, error.message),
      Boolean(error.retryable),
      error.correlationId
    );
  }
  if (!hasCanonicalSalesInvoiceText(payload)) {
    throw new ReceiptPresentationError(
      "MALFORMED_WEBPAY_RECEIPT_PRESENTATION_RESPONSE",
      "Sales Invoice presentation is temporarily unavailable.",
      true
    );
  }
  return payload as WebPayReceiptPresentationResponse;
}

function hasCanonicalSalesInvoiceText(
  payload: WebPayReceiptPresentationResponse | ApiError
): payload is WebPayReceiptPresentationResponse {
  const canonicalText = (payload as WebPayReceiptPresentationResponse)
    .authoritativePresentation?.canonicalText;
  return typeof canonicalText === "string" && canonicalText.trim().length > 0;
}

export async function createPaymentIntent(
  request: PaymentIntentRequest,
  fetchImpl: typeof fetch = fetch,
  defaultContext?: WebPaySiteContext
): Promise<PaymentIntentResponse> {
  const body = buildPaymentIntentBody(request, defaultContext);
  if (!body.vendorSystemId) {
    throw new Error("WebPay is missing vendor configuration. Set VITE_WEBPAY_DEFAULT_VENDOR_SYSTEM_ID for local testing.");
  }

  const correlatedBody = withCorrelationId(body);

  const response = await fetchImpl(`${getApiBaseUrl()}${paymentIntentPath}`, {
    method: "POST",
    headers: jsonHeaders(correlatedBody.correlationId),
    body: JSON.stringify(correlatedBody)
  });

  const payload = (await response.json().catch(() => ({}))) as PaymentIntentResponse | ApiError;
  if (!response.ok) {
    const error = payload as ApiError;
    if (isActivePaymentAttemptConflict(response.status, error)) {
      const errorCode = (error.errorCode ?? "").trim().toUpperCase();
      throw new ActivePaymentAttemptError({
        kind: "active-payment-attempt",
        message: toActivePaymentRecoveryMessage(errorCode),
        errorCode,
        retryable: error.retryable === true,
        correlationId: error.correlationId,
        parkingSessionId: error.parkingSessionId,
        paymentAttemptId: error.paymentAttemptId,
        providerSessionId: error.providerSessionId,
        status: error.status,
        handoff: normalizeHandoff(error),
        statusUrl: error.statusUrl,
        checkStatusUrl: error.checkStatusUrl,
        paymentMethod: error.paymentMethod,
        selectedProviderCode: error.selectedProviderCode,
        fallbackProviderCode: error.fallbackProviderCode,
        providerProduct: error.providerProduct,
        recoveryState: normalizeActivePaymentRecoveryState(errorCode, error),
        replacementAllowed: error.replacementAllowed,
        amountMinorUnits: error.amountMinorUnits,
        currency: error.currency,
        siteName: error.siteName,
        ticketReference: error.ticketReference,
        plateNumber: error.plateNumber
      });
    }

    if (isPayableBasisRefreshRequired(error)) {
      throw new PayableBasisRefreshRequiredError(
        error.errorCode,
        toFriendlyError(error.errorCode, error.message),
        error.correlationId);
    }

    throw new Error(toFriendlyError(error.errorCode, error.message));
  }

  return payload as PaymentIntentResponse;
}

export async function retrieveStatutoryDiscountAvailability(
  session: Pick<ParkingSessionResolveResponse, "parkingSessionId" | "siteId" | "siteGroupId">,
  requestedEntitlementType?: StatutoryDiscountEntitlementType,
  correlationId?: string,
  fetchImpl: typeof fetch = fetch,
  signal?: AbortSignal
): Promise<WebPayStatutoryDiscountAvailabilityResponse> {
  const requestCorrelationId = correlationId?.trim() || createCorrelationId();
  const body = {
    requestReference: createRequestReference(),
    parkingSessionId: session.parkingSessionId,
    siteId: session.siteId ?? null,
    siteGroupId: session.siteGroupId ?? null,
    requestedEntitlementType: requestedEntitlementType ?? null
  };

  const response = await fetchImpl(`${getApiBaseUrl()}${statutoryDiscountAvailabilityPath}`, {
    method: "POST",
    headers: jsonHeaders(requestCorrelationId),
    body: JSON.stringify(body),
    signal
  });

  const payload = (await response.json().catch(() => ({}))) as WebPayStatutoryDiscountAvailabilityResponse | ApiError;
  if (!response.ok) {
    const error = payload as ApiError;
    throw new StatutoryDiscountDecisionError(
      error.errorCode,
      toStatutoryDiscountAvailabilityMessage(error.errorCode, error.message),
      Boolean(error.retryable),
      error.correlationId
    );
  }

  return payload as WebPayStatutoryDiscountAvailabilityResponse;
}

export function buildStatutoryDiscountPendingLifecycleRediscoveryBody(
  request: WebPayStatutoryDiscountPendingLifecycleRediscoveryRequest
): WebPayStatutoryDiscountPendingLifecycleRediscoveryRequest {
  const lookupMode = request.lookupMode;
  if (lookupMode !== "PARKING_SESSION_ID" && lookupMode !== "TICKET_REFERENCE" && lookupMode !== "PLATE_NUMBER") {
    throw new Error("Choose a valid statutory recovery lookup mode.");
  }

  const siteId = request.siteId?.trim();
  const siteGroupId = request.siteGroupId?.trim();
  if (!siteId || !siteGroupId) {
    throw new Error("Statutory recovery requires the resolved Site and Site Group.");
  }

  const body: WebPayStatutoryDiscountPendingLifecycleRediscoveryRequest = {
    lookupMode,
    siteId,
    siteGroupId
  };

  const parkingSessionId = request.parkingSessionId?.trim();
  const ticketReference = request.ticketReference?.trim();
  const plateNumber = request.plateNumber?.trim().toUpperCase();

  if (lookupMode === "PARKING_SESSION_ID") {
    if (!parkingSessionId) {
      throw new Error("Statutory recovery requires the resolved parking session.");
    }

    body.parkingSessionId = parkingSessionId;
  } else if (lookupMode === "TICKET_REFERENCE") {
    if (!ticketReference) {
      throw new Error("Statutory recovery requires the ticket reference.");
    }

    body.ticketReference = ticketReference;
  } else {
    if (!plateNumber) {
      throw new Error("Statutory recovery requires the plate number.");
    }

    body.plateNumber = plateNumber;
  }

  if (request.vendorSystemId?.trim()) {
    body.vendorSystemId = request.vendorSystemId.trim();
  }

  if (request.entitlementType === "SENIOR_CITIZEN" || request.entitlementType === "PWD") {
    body.entitlementType = request.entitlementType;
  }

  return body;
}

export async function rediscoverStatutoryDiscountPendingLifecycle(
  request: WebPayStatutoryDiscountPendingLifecycleRediscoveryRequest,
  correlationId?: string,
  fetchImpl: typeof fetch = fetch,
  signal?: AbortSignal
): Promise<WebPayStatutoryDiscountPendingLifecycleRediscoveryResponse> {
  const body = buildStatutoryDiscountPendingLifecycleRediscoveryBody(request);
  const requestCorrelationId = correlationId?.trim() || createCorrelationId();

  const response = await fetchImpl(`${getApiBaseUrl()}${statutoryDiscountPendingLifecycleRediscoveryPath}`, {
    method: "POST",
    headers: jsonHeaders(requestCorrelationId),
    body: JSON.stringify(body),
    signal
  });

  const payload = (await response.json().catch(() => ({}))) as WebPayStatutoryDiscountPendingLifecycleRediscoveryResponse | ApiError;
  if (!response.ok) {
    const error = payload as ApiError;
    throw new StatutoryDiscountDecisionError(
      error.errorCode,
      toStatutoryPendingLifecycleRediscoveryMessage(error.errorCode, error.message),
      Boolean(error.retryable),
      error.correlationId
    );
  }

  return payload as WebPayStatutoryDiscountPendingLifecycleRediscoveryResponse;
}

export function buildStatutoryDiscountDecisionBody(
  request: WebPayStatutoryDiscountDecisionRequest
): WebPayStatutoryDiscountDecisionRequest {
  const entitlementType = request.entitlementType;
  if (entitlementType !== "SENIOR_CITIZEN" && entitlementType !== "PWD") {
    throw new Error("Choose Senior Citizen or PWD.");
  }

  if (!request.parkingSessionId?.trim()) {
    throw new Error("Resolve your parking session before requesting a statutory discount.");
  }

  const idControlReference = request.idControlReference?.trim() ?? "";
  const idReference = idControlReference ? maskStatutoryIdReference(idControlReference) : null;
  if (idReference && !idReference.ok) {
    throw new Error(idReference.message);
  }
  const maskedIdReference = idReference?.ok ? idReference.maskedValue : "";

  if (!request.requesterAttestation) {
    throw new Error("Confirm that the entitlement details you entered are correct.");
  }

  const body: WebPayStatutoryDiscountDecisionRequest = {
    requestReference: request.requestReference.trim() || createRequestReference(),
    parkingSessionId: request.parkingSessionId.trim(),
    entitlementType,
    maskedIdReference,
    evidenceCaptureRequested: Boolean(request.evidenceCaptureRequested),
    requesterAttestation: true
  };

  if (idControlReference) {
    body.idControlReference = idControlReference;
  }

  if (request.siteId?.trim()) {
    body.siteId = request.siteId.trim();
  }

  if (request.siteGroupId?.trim()) {
    body.siteGroupId = request.siteGroupId.trim();
  }

  if (request.ticketReference?.trim()) {
    body.ticketReference = request.ticketReference.trim();
  }

  if (request.plateNumber?.trim()) {
    body.plateNumber = request.plateNumber.trim().toUpperCase();
  }

  if (request.attestationNotes?.trim()) {
    body.attestationNotes = request.attestationNotes.trim();
  }

  if (request.originalTariffSnapshotId?.trim()) {
    body.originalTariffSnapshotId = request.originalTariffSnapshotId.trim();
  }

  if (request.beneficiaryResidencySatisfied !== undefined && request.beneficiaryResidencySatisfied !== null) {
    body.beneficiaryResidencySatisfied = request.beneficiaryResidencySatisfied;
  }

  return body;
}

export async function submitStatutoryDiscountDecision(
  request: WebPayStatutoryDiscountDecisionRequest,
  idempotencyKey: string,
  correlationId?: string,
  fetchImpl: typeof fetch = fetch,
  signal?: AbortSignal
): Promise<WebPayStatutoryDiscountDecisionResponse> {
  const body = buildStatutoryDiscountDecisionBody(request);
  const normalizedIdempotencyKey = idempotencyKey.trim();
  if (!normalizedIdempotencyKey) {
    throw new Error("A request key is required to submit the statutory discount request safely.");
  }

  const requestCorrelationId = correlationId?.trim() || createCorrelationId();
  const response = await fetchImpl(`${getApiBaseUrl()}${statutoryDiscountDecisionPath}`, {
    method: "POST",
    headers: {
      ...jsonHeaders(requestCorrelationId),
      "Idempotency-Key": normalizedIdempotencyKey
    },
    body: JSON.stringify(body),
    signal
  });

  return readStatutoryDiscountDecisionResponse(response);
}

export async function retrieveStatutoryDiscountDecision(
  statutoryDiscountDecisionCommandId: string,
  correlationId?: string,
  fetchImpl: typeof fetch = fetch,
  signal?: AbortSignal
): Promise<WebPayStatutoryDiscountDecisionResponse> {
  const normalizedDecisionId = statutoryDiscountDecisionCommandId.trim();
  if (!normalizedDecisionId) {
    throw new Error("Statutory discount request reference is missing.");
  }

  const requestCorrelationId = correlationId?.trim() || createCorrelationId();
  const response = await fetchImpl(
    `${getApiBaseUrl()}${statutoryDiscountDecisionPath}/${encodeURIComponent(normalizedDecisionId)}`,
    {
      method: "GET",
      headers: {
        "X-Correlation-Id": requestCorrelationId
      },
      signal
    }
  );

  return readStatutoryDiscountDecisionResponse(response);
}

export async function applyStatutoryDiscountPayableBasis(
  statutoryDiscountDecisionCommandId: string,
  request: WebPayStatutoryDiscountApplicationRequest,
  idempotencyKey: string,
  correlationId?: string,
  fetchImpl: typeof fetch = fetch,
  signal?: AbortSignal
): Promise<WebPayStatutoryDiscountDecisionResponse> {
  const normalizedDecisionId = statutoryDiscountDecisionCommandId.trim();
  if (!normalizedDecisionId) {
    throw new Error("Statutory discount request reference is missing.");
  }

  const normalizedIdempotencyKey = idempotencyKey.trim();
  if (!normalizedIdempotencyKey) {
    throw new Error("A request key is required to apply the approved statutory discount safely.");
  }

  const body = buildStatutoryDiscountApplicationBody(request);
  const requestCorrelationId = correlationId?.trim() || createCorrelationId();
  const response = await fetchImpl(
    `${getApiBaseUrl()}${statutoryDiscountDecisionPath}/${encodeURIComponent(normalizedDecisionId)}/apply-payable-basis`,
    {
      method: "POST",
      headers: {
        ...jsonHeaders(requestCorrelationId),
        "Idempotency-Key": normalizedIdempotencyKey
      },
      body: JSON.stringify(body),
      signal
    }
  );

  return readStatutoryDiscountDecisionResponse(response);
}

export function buildStatutoryDiscountApplicationBody(
  request: WebPayStatutoryDiscountApplicationRequest
): WebPayStatutoryDiscountApplicationRequest {
  const requestReference = request.requestReference?.trim();
  const parkingSessionId = request.parkingSessionId?.trim();
  const entitlementType = request.entitlementType;
  if (!requestReference || !parkingSessionId) {
    throw new Error("The approved statutory discount is missing its canonical request references.");
  }

  if (entitlementType !== "SENIOR_CITIZEN" && entitlementType !== "PWD") {
    throw new Error("The approved statutory discount has an unsupported entitlement.");
  }

  return {
    requestReference,
    parkingSessionId,
    entitlementType,
    ...(request.siteId?.trim() ? { siteId: request.siteId.trim() } : {}),
    ...(request.siteGroupId?.trim() ? { siteGroupId: request.siteGroupId.trim() } : {}),
    ...(request.originalTariffSnapshotId?.trim()
      ? { originalTariffSnapshotId: request.originalTariffSnapshotId.trim() }
      : {})
  };
}

export function toFriendlyError(errorCode?: string, _message?: string): string {
  switch ((errorCode ?? "").toUpperCase()) {
    case "INVALID_TICKET":
    case "INVALID_PLATE":
    case "INVALID_TICKET_OR_PLATE":
    case "VALIDATION_FAILED":
      return "Check the ticket reference or plate number and try again.";
    case "SESSION_NOT_FOUND":
    case "PARKING_SESSION_NOT_FOUND":
    case "PAYMENT_ATTEMPT_NOT_FOUND":
    case "UNKNOWN_PAYMENT_ATTEMPT":
      return "We could not find an active parking session for those details.";
    case "VENDOR_UNAVAILABLE":
    case "VENDOR_PARKING_RESOLUTION_FAILED":
      return "Parking lookup is temporarily unavailable. Please try again shortly.";
    case "PAYMENT_PROVIDER_ROUTE_NOT_AVAILABLE":
    case "NO_PAYMENT_ROUTE":
    case "NO_ROUTE":
    case "UNSUPPORTED_PAYMENT_METHOD":
      return "This payment method is not available right now. Please choose another method.";
    case "AMBIGUOUS_MATCH":
      return "Multiple matching parking sessions were found. Please use the ticket reference instead.";
    case "TARIFF_CALCULATION_FAILED":
    case "TARIFF_SNAPSHOT_NOT_FOUND":
    case "TARIFF_SNAPSHOT_INVALID":
      return "We could not calculate the parking fee. Please try again shortly.";
    case "PAYABLE_BASIS_REFRESH_REQUIRED":
      return "Your parking fee quote has expired. Please recalculate the fee to continue.";
    case "WEBPAY_PAYMENT_INTENT_FAILED":
    case "PAYMENT_PROVIDER_CONFIGURATION_ERROR":
      return "We could not start payment. Please try again.";
    case "STATUTORY_DISCOUNT_PENDING_REVIEW":
    case "PENDING_REVIEW":
      return "Statutory discount validation is pending review.";
    case "STATUTORY_DISCOUNT_REJECTED":
    case "REJECTED":
      return "Statutory discount validation was rejected.";
    case "STATUTORY_DISCOUNT_EXPIRED":
      return "Statutory discount validation has expired.";
    case "PAYABLE_BASIS_LOCKED":
    case "STATUTORY_DISCOUNT_APPLIED_SNAPSHOT_MISMATCH":
    case "STATUTORY_DISCOUNT_FINAL_PAYABLE_AMOUNT_MISMATCH":
    case "STATUTORY_DISCOUNT_CURRENCY_MISMATCH":
      return "The payable amount changed or payment has already started. Please restart from lookup.";
    case "PAYMENT_ALREADY_INITIATED":
      return "Payment has already been initiated for this payable amount.";
    default:
      return "Payment intent creation failed. Please try again.";
  }
}

export function toStatutoryDiscountMessage(errorCode?: string, _message?: string): string {
  switch ((errorCode ?? "").toUpperCase()) {
    case "IDEMPOTENCY_KEY_REQUIRED":
    case "WEBPAY_STATUTORY_DISCOUNT_REQUEST_INVALID":
    case "VALIDATION_FAILED":
      return "Review the entitlement request fields and try again.";
    case "STATUTORY_DISCOUNT_AWAITING_REVIEW":
    case "AWAITING_REVIEW":
      return "Your statutory discount request is awaiting review.";
    case "STATUTORY_DISCOUNT_REJECTED":
    case "DECISION_REJECTED":
    case "REJECTED":
      return "The statutory discount request was not approved.";
    case "STATUTORY_DISCOUNT_APPLICATION_REQUIRED":
    case "DECISION_APPROVED_APPLICATION_NOT_REQUESTED":
      return "Entitlement was approved. Discount application is pending and payment is not ready yet.";
    case "STATUTORY_DISCOUNT_APPLICATION_PROCESSING":
    case "APPLICATION_PROCESSING":
      return "The approved statutory discount is still being applied.";
    case "STATUTORY_DISCOUNT_PAYABLE_BASIS_APPLICATION_TEMPORARILY_UNAVAILABLE":
    case "STATUTORY_DISCOUNT_DECISION_TEMPORARILY_UNAVAILABLE":
    case "WEBPAY_STATUTORY_REQUEST_TEMPORARILY_UNAVAILABLE":
      return "Statutory discount status is temporarily unavailable. Refresh status shortly.";
    case "WEBPAY_STATUTORY_SERVICE_UNAVAILABLE":
      return "Parking discount requests are temporarily unavailable. Please try again later or ask a parking attendant for assistance.";
    case "STATUTORY_DISCOUNT_PAYABLE_BASIS_FACTS_UNAVAILABLE":
      return "Statutory discount payable basis is missing required authoritative facts.";
    case "STATUTORY_DISCOUNT_TERMINAL_FAILURE":
    case "TERMINAL_FAILURE":
    case "FAILED":
      return "Statutory discount processing could not be completed. Please ask for assistance.";
    case "STATUTORY_DISCOUNT_DECISION_NOT_FOUND":
    case "NOT_FOUND":
      return "The statutory discount request could not be found.";
    default:
      return "Statutory discount status is unavailable. Please try again shortly.";
  }
}

export function toStatutoryDiscountAvailabilityMessage(errorCode?: string, _message?: string): string {
  switch ((errorCode ?? "").toUpperCase()) {
    case "WEBPAY_STATUTORY_PRIVILEGE_NOT_AVAILABLE":
    case "STATUTORY_DISCOUNT_LOCAL_ORDINANCE_UNAVAILABLE":
    case "NO_APPLICABLE_LOCAL_ORDINANCE":
    case "ENTITLEMENT_NOT_COVERED":
    case "PARKING_SERVICE_NOT_COVERED":
    case "POLICY_NOT_YET_EFFECTIVE":
    case "POLICY_EXPIRED":
    case "POLICY_SUSPENDED":
    case "POLICY_WITHDRAWN":
    case "POLICY_SUPERSEDED_WITHOUT_SUCCESSOR":
    case "POLICY_UNVERIFIED":
    case "POLICY_NOT_PUBLISHED":
    case "REQUIRED_POLICY_FACTS_INCOMPLETE":
    case "BENEFIT_EFFECT_NOT_SUPPORTED":
      return "Parking discount requests are not available for this parking session. You may continue with the regular parking amount.";
    case "WEBPAY_STATUTORY_AVAILABILITY_TEMPORARILY_UNAVAILABLE":
    case "WEBPAY_STATUTORY_SERVICE_UNAVAILABLE":
    case "TEMPORARILY_UNAVAILABLE":
      return "Parking discount availability is temporarily unavailable. You may continue with the regular parking amount or try again shortly.";
    default:
      return "Parking discount availability is temporarily unavailable. You may continue with the regular parking amount or try again shortly.";
  }
}

export function toStatutoryPendingLifecycleRediscoveryMessage(errorCode?: string, _message?: string): string {
  switch ((errorCode ?? "").toUpperCase()) {
    case "WEBPAY_STATUTORY_PENDING_LIFECYCLE_REDISCOVERY_REQUEST_INVALID":
    case "VALIDATION_FAILED":
      return "The parking discount request could not be checked for this parking session. Please try again.";
    case "WEBPAY_STATUTORY_SERVICE_UNAVAILABLE":
    case "WEBPAY_STATUTORY_REQUEST_TEMPORARILY_UNAVAILABLE":
    case "CENTRAL_PMS_UNAVAILABLE":
    case "SOURCE_UNAVAILABLE":
    case "UNEXPECTED_FAILURE":
      return "The parking discount request could not be checked right now. Please try again.";
    case "ACCESS_DENIED":
      return "Parking-privilege requests are temporarily unavailable. Please try again later or ask a parking attendant for assistance.";
    default:
      return "The parking discount request could not be checked right now. Please try again.";
  }
}

export class ReceiptPresentationError extends Error {
  public readonly errorCode?: string;
  public readonly retryable: boolean;
  public readonly correlationId?: string;

  public constructor(errorCode: string | undefined, message: string, retryable: boolean, correlationId?: string) {
    super(message);
    this.name = "ReceiptPresentationError";
    this.errorCode = errorCode;
    this.retryable = retryable;
    this.correlationId = correlationId;
  }
}

export function toReceiptPresentationMessage(errorCode?: string, _message?: string): string {
  switch ((errorCode ?? "").toUpperCase()) {
    case "WEBPAY_FISCAL_ISSUANCE_NOT_FOUND":
    case "WEBPAY_RECEIPT_PRESENTATION_NOT_READY":
    case "POS_SERVER_RECEIPT_PRESENTATION_NOT_READY":
    case "POS_FISCAL_DOCUMENT_ID_MISSING":
      return "Your payment is recorded. The Sales Invoice is still being prepared.";
    case "POS_SERVER_RECEIPT_PRESENTATION_UNAVAILABLE":
    case "WEBPAY_RECEIPT_PRESENTATION_READ_FAILED":
      return "Sales Invoice retrieval is temporarily unavailable. Please try again shortly.";
    case "POS_FISCAL_DOCUMENT_PRESENTATION_INCONSISTENT":
      return "Sales Invoice retrieval needs support review.";
    case "WEBPAY_FISCAL_ISSUANCE_FAILED":
      return "Sales Invoice issuance failed. Please contact support.";
    case "INVALID_REQUEST":
    case "PAYMENT_ATTEMPT_ID_REQUIRED":
      return "Payment reference is missing. Please check your payment confirmation link.";
    default:
      return "Sales Invoice retrieval is temporarily unavailable. Please try again shortly.";
  }
}

function isPayableBasisRefreshRequired(error: ApiError): boolean {
  return (error.errorCode ?? "").toUpperCase() === refreshRequiredErrorCode;
}

async function readStatutoryDiscountDecisionResponse(response: Response): Promise<WebPayStatutoryDiscountDecisionResponse> {
  const payload = (await response.json().catch(() => ({}))) as WebPayStatutoryDiscountDecisionResponse | ApiError;
  if (!response.ok) {
    const error = payload as ApiError;
    throw new StatutoryDiscountDecisionError(
      error.errorCode,
      toStatutoryDiscountMessage(error.errorCode, error.message),
      Boolean(error.retryable),
      error.correlationId
    );
  }

  return payload as WebPayStatutoryDiscountDecisionResponse;
}

export function formatAmount(amountMinorUnits: number, currency: string): string {
  const normalizedCurrency = currency || "PHP";
  if (normalizedCurrency.toUpperCase() === "PHP") {
    return new Intl.NumberFormat("en-PH", {
      minimumFractionDigits: 2,
      maximumFractionDigits: 2
    }).format((amountMinorUnits || 0) / 100);
  }

  return new Intl.NumberFormat("en-PH", {
    style: "currency",
    currency: normalizedCurrency
  }).format((amountMinorUnits || 0) / 100);
}

export function isActivePaymentAttemptConflict(statusCode: number, error: ApiError): boolean {
  const errorCode = (error.errorCode ?? "").trim().toUpperCase();
  return statusCode === 409 && [
    activePaymentAttemptErrorCode,
    paymentProviderHandoffReconciliationRequiredErrorCode,
    paymentProviderHandoffRejectedErrorCode
  ].includes(errorCode);
}

export function isValidPaymentAttemptId(value?: string | null): value is string {
  return typeof value === "string" &&
    /^[0-9a-f]{8}-[0-9a-f]{4}-[1-5][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i.test(value.trim());
}

function toActivePaymentRecoveryMessage(errorCode: string): string {
  switch (errorCode) {
    case paymentProviderHandoffReconciliationRequiredErrorCode:
      return "Your existing payment may still be processing. Check its status; do not start another payment.";
    case paymentProviderHandoffRejectedErrorCode:
      return "The existing provider handoff could not be confirmed safely. Check the recorded payment status or contact support.";
    default:
      return "You already have an active payment for this parking session. Continue your existing payment or check its status.";
  }
}

function normalizeActivePaymentRecoveryState(
  errorCode: string,
  error: ApiError
): WebPayPaymentRecoveryState | string | null | undefined {
  const explicit = error.recoveryState?.trim().toUpperCase();
  if (["NONE", "RECONCILIATION_REQUIRED", "REPLACEMENT_ALLOWED", "UNAVAILABLE", "EXPIRED"].includes(explicit ?? "")) {
    return explicit;
  }

  if (errorCode === paymentProviderHandoffReconciliationRequiredErrorCode) {
    return "RECONCILIATION_REQUIRED";
  }

  if (errorCode === paymentProviderHandoffRejectedErrorCode) {
    return "UNAVAILABLE";
  }

  return error.recoveryState;
}

export function getResumeUrl(handoff?: WebPayHandoff | null): string | undefined {
  const candidate = firstNonBlank(handoff?.resumePaymentUrl ?? undefined, handoff?.handoffUrl ?? undefined, handoff?.checkoutUrl ?? undefined);
  if (!candidate) {
    return undefined;
  }

  try {
    const parsed = new URL(candidate);
    return parsed.protocol === "https:" || parsed.protocol === "http:" ? candidate : undefined;
  } catch {
    return undefined;
  }
}

function normalizeHandoff(error: ApiError): WebPayHandoff | null {
  const handoff = error.handoff ?? {};
  const resumePaymentUrl = firstNonBlank(error.resumePaymentUrl ?? undefined, handoff.resumePaymentUrl ?? undefined);
  const handoffUrl = firstNonBlank(error.handoffUrl ?? undefined, handoff.handoffUrl ?? undefined);
  const checkoutUrl = firstNonBlank(error.checkoutUrl ?? undefined, handoff.checkoutUrl ?? undefined);

  if (
    !resumePaymentUrl &&
    !handoffUrl &&
    !checkoutUrl &&
    !handoff.qrCodeUrl &&
    !handoff.qrPayload &&
    !handoff.qrImageUrl &&
    !handoff.expiresAt &&
    !handoff.type
  ) {
    return null;
  }

  return {
    ...handoff,
    resumePaymentUrl,
    handoffUrl,
    checkoutUrl
  };
}

function firstNonBlank(...values: Array<string | undefined>): string | undefined {
  for (const value of values) {
    const trimmed = value?.trim();
    if (trimmed) {
      return trimmed;
    }
  }

  return undefined;
}

function getStringValue(source: Record<string, unknown>, ...keys: string[]): string | undefined {
  for (const key of keys) {
    const value = source[key];
    if (typeof value === "string" && value.trim()) {
      return value.trim();
    }
  }

  return undefined;
}

function getQueryValue(url: URL, ...keys: string[]): string | undefined {
  for (const key of keys) {
    const value = url.searchParams.get(key);
    if (value?.trim()) {
      return value.trim();
    }
  }

  return undefined;
}
