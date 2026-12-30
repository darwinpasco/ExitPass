import { FormEvent, KeyboardEvent, RefObject, useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import QRCode from "qrcode";
import { QrScanner } from "./QrScanner";
import { PhoneCameraCapture } from "./PhoneCameraCapture";
import { StatutoryEvidenceCapture } from "./StatutoryEvidenceCapture";
import { AutomaticMaskedIdInput } from "./AutomaticMaskedIdInput";
import { ProductRuntimeIdentity } from "./ProductRuntimeIdentity";
import {
  PaymentQrHandoffPanel,
  isQrPaymentHandoff,
  type QrPaymentPresentation
} from "./PaymentQrHandoffPanel";
import { redirectToProviderCheckout } from "./providerCheckout";
import { uploadEvidenceForNewStatutoryRequest, validateStatutoryEvidenceFile } from "./statutoryEvidence";
import { formatCustomerSupportReference } from "./customerSafeReference";
import { useCompletionSectionNavigation } from "./completionSectionNavigation";
import {
  emptyInvoiceCustomerInformation,
  invoiceCustomerInformationLimits,
  normalizeInvoiceCustomerInformation,
  validateInvoiceCustomerInformation
} from "./invoiceCustomerInformation";
import {
  clearInvoiceCustomerInformationDraft,
  loadInvoiceCustomerInformationDraft,
  saveInvoiceCustomerInformationDraft
} from "./invoiceCustomerInformationDraft";
import {
  ActivePaymentAttemptError,
  PayableBasisRefreshRequiredError,
  ReceiptPresentationError,
  applyStatutoryDiscountPayableBasis,
  createPaymentIntent,
  createRequestReference,
  createStatutoryApplicationIdempotencyKey,
  createStatutoryDecisionIdempotencyKey,
  extractPaymentIntentContext,
  formatAmount,
  getResumeUrl,
  isValidPaymentAttemptId,
  normalizeTicketReference,
  rediscoverStatutoryDiscountPendingLifecycle,
  retrieveReceiptPresentation,
  retrieveCustomerDigitalSalesInvoice,
  retrieveStatutoryReceiptPresentation,
  retrievePaymentStatus,
  retrieveStatutoryDiscountAvailability,
  retrieveStatutoryDiscountDecision,
  resolveParkingSession,
  submitStatutoryDiscountDecision
} from "./webpay";
import {
  clearStatutoryRecoveryRecord,
  createStatutoryRecoveryRecord,
  hasKnownInFlightStatutoryRecoveryStage,
  loadStatutoryRecoveryRecord,
  saveStatutoryRecoveryRecord,
  subscribeStatutoryRecoveryRecord,
  updateStatutoryRecoveryRecord
} from "./statutoryRecovery";
import type {
  ActivePaymentAttemptState,
  ParkingSessionResolveResponse,
  ParkingSessionSummary,
  PaymentIntentRequest,
  PaymentIntentResponse,
  PaymentMethod,
  InvoiceCustomerInformation,
  StatutoryDiscountEntitlementType,
  WebPayStatutoryDiscountAvailabilityResponse,
  WebPayStatutoryDiscountPendingLifecycleRediscoveryResponse,
  WebPayReceiptPresentationResponse,
  CustomerDigitalSalesInvoiceResponse,
  WebPayPaymentAttemptStatusResponse,
  WebPayStatutoryDiscountDecisionResponse
} from "./types";
import type { StatutoryRecoveryStage, WebPayStatutoryRecoveryRecord } from "./statutoryRecovery";
import {
  isTerminalStatutoryDecision,
  isZeroPayableExitAuthorized,
  isZeroPayableExitConsumed,
  isZeroPayableExitExpired,
  isZeroPayableExitInvalidated,
  pollStatutoryDecision,
  shouldPollStatutoryDecision
} from "./statutoryDecisionPolling";

const paymentMethods: Array<{ code: PaymentMethod; label: string; image: string; helper: string }> = [
  {
    code: "QRPH",
    label: "QRPh",
    image: "/assets/payment-methods/qrph.png",
    helper: "Pay using any QRPh-supported bank or e-wallet"
  },
  {
    code: "GCASH",
    label: "GCash",
    image: "/assets/payment-methods/gcash.png",
    helper: "Pay securely with your GCash wallet"
  },
  {
    code: "MAYA",
    label: "Maya",
    image: "/assets/payment-methods/maya.png",
    helper: "Pay securely with your Maya wallet"
  },
  {
    code: "CARD",
    label: "Card",
    image: "/assets/payment-methods/cards-visa-mastercard.png",
    helper: "Visa or Mastercard"
  }
];

const structuredPaymentRecoveryErrorCodes = new Set([
  "PAYMENT_PROVIDER_HANDOFF_RECONCILIATION_REQUIRED",
  "PAYMENT_PROVIDER_HANDOFF_REJECTED"
]);

type EntryMode = "ticket" | "plate";
type WebPayStage = "INPUT" | "SESSION_RESOLVED" | "REDIRECTING" | "HANDOFF_READY" | "ACTIVE_ATTEMPT" | "ERROR";
type ReturnPageMode = "success" | "cancelled";
type PaymentStatusKind = "pending" | "confirmed" | "failed" | "expired" | "cancelled";
type ReceiptPresentationStatus =
  | "idle"
  | "checking"
  | "available"
  | "pending"
  | "issuance-failed"
  | "presentation-unavailable"
  | "error";
type StatutoryDiscountFormState = {
  entitlementType: StatutoryDiscountEntitlementType;
  idControlReference: string;
  requesterAttestation: boolean;
  beneficiaryResidencySatisfied: boolean;
};

type StatutoryDiscountUiState = {
  decision: WebPayStatutoryDiscountDecisionResponse | null;
  requestReference: string;
  idempotencyKey: string;
  applicationIdempotencyKey: string;
  correlationId: string;
  isSubmitting: boolean;
  isApplying: boolean;
  isPolling: boolean;
  message: string;
  error: string;
};

type StatutoryDiscountAvailabilityUiState = {
  availability: WebPayStatutoryDiscountAvailabilityResponse | null;
  isLoading: boolean;
  error: string;
};

type RegularPaymentConfirmationState = {
  isOpen: boolean;
  amountMinorUnits: number | null;
  currency: string;
  tariffSnapshotId: string;
  isRevalidating: boolean;
  requiresRenewedConfirmation: boolean;
  message: string;
};

type RegularPaymentSelection = {
  amountMinorUnits: number;
  currency: string;
  tariffSnapshotId: string;
};

type AppliedStatutoryPaymentBasis = {
  tariffSnapshotId: string;
  amountMinorUnits: number;
  currency: string;
  statutoryDiscountDecisionCommandId: string;
  statutoryDiscountPayableBasisApplicationCommandId: string;
};

type AuthoritativeParkingSessionResolveResponse = ParkingSessionResolveResponse & {
  parkingSessionId: string;
  tariffSnapshotId: string;
  amountMinorUnits: number;
  currency: string;
  degraded?: boolean;
  payableBasisAvailable?: true;
};

const defaultStatutoryDiscountForm: StatutoryDiscountFormState = {
  entitlementType: "SENIOR_CITIZEN",
  idControlReference: "",
  requesterAttestation: false,
  beneficiaryResidencySatisfied: false
};

const emptyStatutoryDiscountUiState: StatutoryDiscountUiState = {
  decision: null,
  requestReference: "",
  idempotencyKey: "",
  applicationIdempotencyKey: "",
  correlationId: "",
  isSubmitting: false,
  isApplying: false,
  isPolling: false,
  message: "",
  error: ""
};

const emptyRegularPaymentConfirmation: RegularPaymentConfirmationState = {
  isOpen: false,
  amountMinorUnits: null,
  currency: "",
  tariffSnapshotId: "",
  isRevalidating: false,
  requiresRenewedConfirmation: false,
  message: ""
};

const emptyStatutoryDiscountAvailabilityState: StatutoryDiscountAvailabilityUiState = {
  availability: null,
  isLoading: false,
  error: ""
};

export function App() {
  const initialTicketReference = getQueryParam("ticketReference");
  const initialPaymentAttemptId = getQueryParam("paymentAttemptId");
  const initialPaymentCorrelationId = getQueryParam("correlationId");
  const resetStatutoryRecoveryForLocalValidation = shouldResetStatutoryRecoveryForLocalValidation();
  const [entryMode, setEntryMode] = useState<EntryMode>(initialTicketReference ? "ticket" : "plate");
  const [ticketReference, setTicketReference] = useState(initialTicketReference);
  const [scannedContext, setScannedContext] = useState<Partial<PaymentIntentRequest>>({});
  const [plateNumber, setPlateNumber] = useState("");
  const [paymentMethod, setPaymentMethod] = useState<PaymentMethod>("QRPH");
  const [invoiceCustomerInformation, setInvoiceCustomerInformation] = useState<InvoiceCustomerInformation>(emptyInvoiceCustomerInformation);
  const [resolvedSession, setResolvedSession] = useState<ParkingSessionResolveResponse | null>(null);
  const [result, setResult] = useState<PaymentIntentResponse | null>(null);
  const [activePaymentAttempt, setActivePaymentAttempt] = useState<ActivePaymentAttemptState | null>(null);
  const [qrPaymentPresentation, setQrPaymentPresentation] = useState<QrPaymentPresentation | null>(() =>
    initialPaymentAttemptId
      ? {
          paymentAttemptId: initialPaymentAttemptId,
          correlationId: initialPaymentCorrelationId || undefined,
          paymentMethod: "QRPH"
        }
      : null
  );
  const [error, setError] = useState("");
  const [resolveError, setResolveError] = useState("");
  const [payableBasisRefreshRequired, setPayableBasisRefreshRequired] = useState(false);
  const [isResolving, setIsResolving] = useState(false);
  const [isSubmitting, setIsSubmitting] = useState(false);
  const [isCheckingActivePayment, setIsCheckingActivePayment] = useState(false);
  const [stage, setStage] = useState<WebPayStage>("INPUT");
  const [showStatutoryDiscountForm, setShowStatutoryDiscountForm] = useState(false);
  const [statutoryDiscountForm, setStatutoryDiscountForm] = useState<StatutoryDiscountFormState>(defaultStatutoryDiscountForm);
  const [statutoryEvidenceFile, setStatutoryEvidenceFile] = useState<File | null>(null);
  const [statutoryEvidenceFileError, setStatutoryEvidenceFileError] = useState("");
  const [evidenceReviewability, setEvidenceReviewability] = useState<{ decisionId: string; ready: boolean } | null>(null);
  const pendingEvidenceDecision = useRef<WebPayStatutoryDiscountDecisionResponse | null>(null);
  const [statutoryIdReferenceValid, setStatutoryIdReferenceValid] = useState(true);
  const [statutoryDiscountState, setStatutoryDiscountState] = useState<StatutoryDiscountUiState>(emptyStatutoryDiscountUiState);
  const [statutoryAvailabilityState, setStatutoryAvailabilityState] =
    useState<StatutoryDiscountAvailabilityUiState>(emptyStatutoryDiscountAvailabilityState);
  const [statutoryPendingLifecycle, setStatutoryPendingLifecycle] =
    useState<WebPayStatutoryDiscountPendingLifecycleRediscoveryResponse | null>(null);
  const [regularPaymentConfirmation, setRegularPaymentConfirmation] =
    useState<RegularPaymentConfirmationState>(emptyRegularPaymentConfirmation);
  const [regularPaymentSelection, setRegularPaymentSelection] = useState<RegularPaymentSelection | null>(null);
  const [initialRecoveryLoad] = useState(() => {
    if (resetStatutoryRecoveryForLocalValidation) {
      clearStatutoryRecoveryRecord();
      return { record: null, cleared: false, unavailable: false, reason: "LOCAL_VALIDATION_RESET" };
    }

    return loadStatutoryRecoveryRecord();
  });
  const [statutoryRecoveryRecord, setStatutoryRecoveryRecord] = useState<WebPayStatutoryRecoveryRecord | null>(initialRecoveryLoad.record);
  const statutoryRecoveryRecordRef = useRef<WebPayStatutoryRecoveryRecord | null>(initialRecoveryLoad.record);
  const [statutoryRecoveryMessage, setStatutoryRecoveryMessage] = useState(() => getInitialRecoveryMessage(initialRecoveryLoad));
  const [isRestoringStatutoryRecovery, setIsRestoringStatutoryRecovery] = useState(false);
  const [statutoryRecoveryRefreshNonce, setStatutoryRecoveryRefreshNonce] = useState(0);
  const statutoryPollGeneration = useRef(0);
  const statutorySessionGeneration = useRef(0);
  const statutoryApplicationAttemptedDecisionIds = useRef(new Set<string>());
  const paymentIntentInFlight = useRef(false);
  const activePaymentStatusGeneration = useRef(0);
  const skipNextStatutoryRecoveryRestore = useRef(false);
  const regularPaymentButtonRef = useRef<HTMLButtonElement | null>(null);
  const regularPaymentConfirmButtonRef = useRef<HTMLButtonElement | null>(null);
  const invoiceCustomerSessionIdRef = useRef<string | null>(null);

  useEffect(() => () => {
    activePaymentStatusGeneration.current += 1;
  }, []);

  const returnPageMode = getReturnPageMode(window.location.pathname);
  if (isCustomerDigitalSalesInvoicePage(window.location.pathname)) {
    return <CustomerDigitalSalesInvoicePage />;
  }
  if (returnPageMode) {
    return <WebPayReturnPage mode={returnPageMode} />;
  }

  function invalidateActivePaymentStatusOwnership() {
    activePaymentStatusGeneration.current += 1;
    setIsCheckingActivePayment(false);
  }

  function handleQrDecoded(value: string) {
    invalidateActivePaymentStatusOwnership();
    pendingEvidenceDecision.current = null;
    statutoryApplicationAttemptedDecisionIds.current.clear();
    statutorySessionGeneration.current += 1;
    const normalized = normalizeTicketReference(value);
    const context = extractPaymentIntentContext(value);
    setEntryMode("ticket");
    setTicketReference(normalized);
    setScannedContext(context);
    setError("");
    setResolveError("");
    setPayableBasisRefreshRequired(false);
    setResult(null);
    setResolvedSession(null);
    setActivePaymentAttempt(null);
    setQrPaymentPresentation(null);
    clearPaymentAttemptResumeQuery();
    setShowStatutoryDiscountForm(false);
    setStatutoryDiscountForm(defaultStatutoryDiscountForm);
    setStatutoryEvidenceFile(null);
    setStatutoryEvidenceFileError("");
    setStatutoryIdReferenceValid(true);
    setStatutoryDiscountState(emptyStatutoryDiscountUiState);
    setStatutoryAvailabilityState(emptyStatutoryDiscountAvailabilityState);
    setStatutoryPendingLifecycle(null);
    setRegularPaymentConfirmation(emptyRegularPaymentConfirmation);
    setRegularPaymentSelection(null);
    clearActiveInvoiceCustomerInformationDraft();
    clearStatutoryRecovery();
    setStage("INPUT");
  }

  function clearLookupState() {
    invalidateActivePaymentStatusOwnership();
    pendingEvidenceDecision.current = null;
    statutoryApplicationAttemptedDecisionIds.current.clear();
    statutorySessionGeneration.current += 1;
    setError("");
    setResolveError("");
    setPayableBasisRefreshRequired(false);
    setResult(null);
    setResolvedSession(null);
    setActivePaymentAttempt(null);
    setQrPaymentPresentation(null);
    clearPaymentAttemptResumeQuery();
    setShowStatutoryDiscountForm(false);
    setStatutoryDiscountForm(defaultStatutoryDiscountForm);
    setStatutoryEvidenceFile(null);
    setStatutoryEvidenceFileError("");
    setStatutoryIdReferenceValid(true);
    setStatutoryDiscountState(emptyStatutoryDiscountUiState);
    setStatutoryAvailabilityState(emptyStatutoryDiscountAvailabilityState);
    setStatutoryPendingLifecycle(null);
    setRegularPaymentConfirmation(emptyRegularPaymentConfirmation);
    setRegularPaymentSelection(null);
    clearActiveInvoiceCustomerInformationDraft();
    setStage("INPUT");
  }

  function bindInvoiceCustomerInformationDraft(parkingSessionId: string) {
    if (invoiceCustomerSessionIdRef.current === parkingSessionId) return;

    if (invoiceCustomerSessionIdRef.current) {
      clearInvoiceCustomerInformationDraft(invoiceCustomerSessionIdRef.current);
    }
    invoiceCustomerSessionIdRef.current = parkingSessionId;
    setInvoiceCustomerInformation(
      loadInvoiceCustomerInformationDraft(parkingSessionId) ?? emptyInvoiceCustomerInformation
    );
  }

  function clearActiveInvoiceCustomerInformationDraft() {
    if (invoiceCustomerSessionIdRef.current) {
      clearInvoiceCustomerInformationDraft(invoiceCustomerSessionIdRef.current);
    }
    invoiceCustomerSessionIdRef.current = null;
    setInvoiceCustomerInformation(emptyInvoiceCustomerInformation);
  }

  function saveStatutoryRecovery(next: WebPayStatutoryRecoveryRecord) {
    const result = saveStatutoryRecoveryRecord(next);
    skipNextStatutoryRecoveryRestore.current = true;
    statutoryRecoveryRecordRef.current = result.record;
    setStatutoryRecoveryRecord(result.record);
    if (result.unavailable) {
      setStatutoryRecoveryMessage("Durable statutory discount recovery is unavailable in this browser. This page remains safe, but refresh recovery may not work.");
    } else if (hasKnownInFlightStatutoryRecoveryStage(result.record) || result.record.stage === "PAYMENT_HANDOFF") {
      setStatutoryRecoveryMessage(getCrossTabRecoveryMessage(result.record));
    }

    return result.record;
  }

  function updateCurrentStatutoryRecovery(
    patch: Partial<Omit<WebPayStatutoryRecoveryRecord, "schemaVersion" | "createdAt" | "expiresAt">>,
    fallback?: Pick<WebPayStatutoryRecoveryRecord, "parkingSessionId" | "entitlementType" | "stage"> &
      Partial<Omit<WebPayStatutoryRecoveryRecord, "schemaVersion" | "parkingSessionId" | "entitlementType" | "stage" | "createdAt" | "updatedAt" | "expiresAt">>
  ) {
    const currentRecoveryRecord = statutoryRecoveryRecordRef.current;
    if (!currentRecoveryRecord && !fallback) {
      return null;
    }

    const next = currentRecoveryRecord
      ? updateStatutoryRecoveryRecord(currentRecoveryRecord, patch)
      : createStatutoryRecoveryRecord({
          ...fallback!,
          ...patch,
          parkingSessionId: fallback!.parkingSessionId,
          entitlementType: fallback!.entitlementType,
          stage: patch.stage ?? fallback!.stage
        });

    return saveStatutoryRecovery(next);
  }

  function updateRecoveryFromDecision(
    decision: WebPayStatutoryDiscountDecisionResponse,
    fallback?: Pick<WebPayStatutoryRecoveryRecord, "parkingSessionId" | "entitlementType" | "stage"> &
      Partial<Omit<WebPayStatutoryRecoveryRecord, "schemaVersion" | "parkingSessionId" | "entitlementType" | "stage" | "createdAt" | "updatedAt" | "expiresAt">>
  ) {
    const recoveryStage = getStatutoryRecoveryStageAfterDecisionRead(
      decision,
      statutoryRecoveryRecordRef.current
    );
    return updateCurrentStatutoryRecovery(
      {
        parkingSessionId: decision.parkingSessionId,
        entitlementType: normalizeEntitlementType(decision.entitlementType, fallback?.entitlementType),
        statutoryDiscountDecisionCommandId: decision.statutoryDiscountDecisionCommandId,
        statutoryDiscountPayableBasisApplicationCommandId: decision.statutoryDiscountPayableBasisApplicationCommandId ?? undefined,
        requestReference: decision.requestReference,
        correlationId: decision.correlationId,
        stage: recoveryStage
      },
      fallback
        ? {
            ...fallback,
            parkingSessionId: decision.parkingSessionId,
            entitlementType: normalizeEntitlementType(decision.entitlementType, fallback.entitlementType),
            stage: recoveryStage
          }
        : undefined
    );
  }

  function clearStatutoryRecovery() {
    clearStatutoryRecoveryRecord();
    statutoryRecoveryRecordRef.current = null;
    setStatutoryRecoveryRecord(null);
    setStatutoryRecoveryMessage("");
  }

  function currentLookup() {
    const hasTicket = entryMode === "ticket" && ticketReference.trim().length > 0;
    const hasPlate = entryMode === "plate" && plateNumber.trim().length > 0;
    const lookupValue = entryMode === "ticket" ? ticketReference.trim() : plateNumber.trim();

    return { hasTicket, hasPlate, lookupValue };
  }

  function buildParkingSessionResolveRequest() {
    const { hasTicket, hasPlate, lookupValue } = currentLookup();
    if (!hasTicket && !hasPlate) {
      throw new Error(entryMode === "ticket" ? "Enter or scan a ticket reference." : "Enter a plate number.");
    }

    const inputError = validateLookupInput(entryMode, lookupValue);
    if (inputError) {
      throw new Error(inputError);
    }

    return {
      ticketReference: hasTicket ? lookupValue : undefined,
      plateNumber: hasPlate ? lookupValue : undefined,
      ...(hasTicket ? scannedContext : {})
    };
  }

  async function fetchCurrentParkingSession() {
    return resolveParkingSession(buildParkingSessionResolveRequest());
  }

  async function handleResolveParkingSession() {
    invalidateActivePaymentStatusOwnership();
    const sessionGeneration = statutorySessionGeneration.current + 1;
    statutorySessionGeneration.current = sessionGeneration;
    setError("");
    setResolveError("");
    setResult(null);
    setActivePaymentAttempt(null);
    setQrPaymentPresentation(null);
    clearPaymentAttemptResumeQuery();
    setIsResolving(true);

    try {
      const response = await fetchCurrentParkingSession();
      if (statutorySessionGeneration.current !== sessionGeneration) {
        return;
      }
      setError("");
      setResult(null);
      setActivePaymentAttempt(null);
      setQrPaymentPresentation(null);
      if (response.parkingSessionId) {
        bindInvoiceCustomerInformationDraft(response.parkingSessionId);
      }
      setResolvedSession(response);
      setStage("SESSION_RESOLVED");
      if (hasAuthoritativePayableBasis(response)) {
        void refreshStatutoryAvailability(response);
        await rediscoverStatutoryPendingLifecycle(response, sessionGeneration);
      } else {
        setStatutoryAvailabilityState(emptyStatutoryDiscountAvailabilityState);
        setStatutoryPendingLifecycle(null);
      }
    } catch (apiError) {
      if (statutorySessionGeneration.current !== sessionGeneration) {
        return;
      }
      setResolvedSession(null);
      setStatutoryAvailabilityState(emptyStatutoryDiscountAvailabilityState);
      setStatutoryPendingLifecycle(null);
      setResolveError(apiError instanceof Error ? apiError.message : "Parking lookup failed. Please try again.");
      setStage("ERROR");
    } finally {
      setIsResolving(false);
    }
  }

  async function refreshStatutoryAvailability(session?: ParkingSessionResolveResponse | null) {
    const activeSession = session ?? resolvedSession;
    if (!activeSession?.parkingSessionId) {
      return;
    }

    setStatutoryAvailabilityState((current) => ({ ...current, isLoading: true, error: "" }));
    try {
      const availability = await retrieveStatutoryDiscountAvailability(activeSession);
      setStatutoryAvailabilityState({
        availability,
        isLoading: false,
        error: ""
      });
      const coveredEntitlements = getCoveredStatutoryEntitlementTypes(availability);
      if (coveredEntitlements.length > 0 && !coveredEntitlements.includes(statutoryDiscountForm.entitlementType)) {
        setStatutoryDiscountForm((current) => ({ ...current, entitlementType: coveredEntitlements[0] }));
      }
    } catch (apiError) {
      setStatutoryAvailabilityState({
        availability: null,
        isLoading: false,
        error: apiError instanceof Error ? apiError.message : "Parking discount availability is temporarily unavailable."
      });
    }
  }

  async function rediscoverStatutoryPendingLifecycle(session: ParkingSessionResolveResponse, sessionGeneration: number) {
    if (!session.parkingSessionId || !session.siteId || !session.siteGroupId) {
      return;
    }

    const correlationId = createRequestReference();
    try {
      const rediscovery = await rediscoverStatutoryDiscountPendingLifecycle(
        {
          lookupMode: "PARKING_SESSION_ID",
          parkingSessionId: session.parkingSessionId,
          siteId: session.siteId,
          siteGroupId: session.siteGroupId,
          vendorSystemId: session.vendorSystemId ?? undefined
        },
        correlationId
      );
      if (statutorySessionGeneration.current !== sessionGeneration) {
        return;
      }
      setStatutoryPendingLifecycle(rediscovery);

      const classification = rediscovery.classification.toUpperCase();
      if (classification === "FOUND") {
        if (!rediscovery.statutoryDecisionCommandId?.trim()) {
          setStatutoryRecoveryMessage("An existing statutory discount request was found, but its server readback reference was incomplete. Please refresh status shortly.");
          return;
        }

        const decision = await retrieveStatutoryDiscountDecision(
          rediscovery.statutoryDecisionCommandId,
          rediscovery.correlationId || correlationId
        );
        if (statutorySessionGeneration.current !== sessionGeneration) {
          return;
        }

        if (decision.parkingSessionId !== session.parkingSessionId) {
          setStatutoryRecoveryMessage("An existing statutory discount request did not match this parking session. It was not restored.");
          return;
        }

        setShowStatutoryDiscountForm(false);
        setStatutoryDiscountForm((current) => ({
          ...current,
          entitlementType: normalizeEntitlementType(decision.entitlementType, current.entitlementType)
        }));
        setStatutoryDiscountState((current) => ({
          ...current,
          decision,
          requestReference: current.requestReference || rediscovery.requestReference || decision.requestReference,
          idempotencyKey: current.idempotencyKey,
          applicationIdempotencyKey:
            current.applicationIdempotencyKey ||
            (decision.statutoryDiscountPayableBasisApplicationCommandId
              ? createStatutoryApplicationIdempotencyKey(decision.statutoryDiscountDecisionCommandId)
              : ""),
          correlationId: rediscovery.correlationId || decision.correlationId,
          isSubmitting: false,
          isApplying: false,
          isPolling: shouldPollStatutoryDecision(decision),
          message: getStatutoryDiscountStatusCopy(decision).body,
          error: ""
        }));
        updateRecoveryFromDecision(decision, {
          parkingSessionId: decision.parkingSessionId,
          entitlementType: normalizeEntitlementType(decision.entitlementType, "SENIOR_CITIZEN"),
          requestReference: rediscovery.requestReference ?? decision.requestReference,
          correlationId: rediscovery.correlationId || decision.correlationId,
          stage: getStatutoryRecoveryStageFromDecision(decision)
        });
        setStatutoryRecoveryMessage(
          rediscovery.opaqueContinuationUrl
            ? "Your existing statutory discount request was restored. You can also use its continuation link."
            : "Your existing statutory discount request was restored."
        );
        return;
      }

      if (classification === "NOT_FOUND" || classification === "NO_ACTIVE_LIFECYCLE") {
        return;
      }

      setStatutoryRecoveryMessage(getStatutoryPendingLifecycleRediscoveryMessage(rediscovery));
    } catch (apiError) {
      if (statutorySessionGeneration.current !== sessionGeneration) {
        return;
      }
      setStatutoryPendingLifecycle(null);
      setStatutoryRecoveryMessage(
        apiError instanceof Error
          ? `Existing statutory discount request could not be checked: ${apiError.message}`
          : "Existing statutory discount request could not be checked right now."
      );
    }
  }

  async function handleCreatePaymentIntent(options?: { forceRegularAmount?: boolean; sessionOverride?: ParkingSessionResolveResponse }) {
    const paymentSession = options?.sessionOverride ?? resolvedSession;
    if (stage !== "SESSION_RESOLVED" || !resolvedSession) {
      await handleResolveParkingSession();
      return;
    }

    if (!hasAuthoritativePayableBasis(paymentSession)) {
      setError("The parking session was found, but the amount due is temporarily unavailable. Please try again before paying.");
      return;
    }

    const { hasTicket, hasPlate } = currentLookup();
    if (!hasTicket && !hasPlate) {
      setError(entryMode === "ticket" ? "Enter or scan a ticket reference." : "Enter a plate number.");
      setStage("ERROR");
      return;
    }

    setError("");
    setResult(null);
    setActivePaymentAttempt(null);
    setQrPaymentPresentation(null);
    clearPaymentAttemptResumeQuery();
    setIsSubmitting(true);
    paymentIntentInFlight.current = true;
    let paymentIntentCorrelationId: string | undefined;

    try {
      const appliedStatutoryBasis = options?.forceRegularAmount ? null : getAppliedStatutoryPaymentBasis(statutoryDiscountState.decision);
      if (appliedStatutoryBasis?.amountMinorUnits === 0) {
        setError("");
        return;
      }
      const canonicalCustomerInformationSubmitted = paymentSession?.customerInformationSubmitted === true;
      const includeStatutoryId = hasApprovedStatutoryBenefit(paymentSession, statutoryDiscountState.decision);
      const normalizedInvoiceCustomerInformation = canonicalCustomerInformationSubmitted
        ? undefined
        : normalizeInvoiceCustomerInformation(invoiceCustomerInformation, includeStatutoryId);
      if (!canonicalCustomerInformationSubmitted) {
        const customerInformationError = validateInvoiceCustomerInformation(invoiceCustomerInformation, includeStatutoryId);
        if (customerInformationError) {
          throw new Error(customerInformationError);
        }
      }
      paymentIntentCorrelationId =
        statutoryRecoveryRecord?.paymentIntentCorrelationId ||
        (appliedStatutoryBasis ? createRequestReference() : undefined);
      if (appliedStatutoryBasis && paymentIntentCorrelationId) {
        updateCurrentStatutoryRecovery(
          {
            paymentIntentCorrelationId,
            stage: "PAYMENT_SUBMITTING"
          },
          {
            parkingSessionId: paymentSession.parkingSessionId,
            entitlementType: normalizeEntitlementType(statutoryDiscountState.decision?.entitlementType, "SENIOR_CITIZEN"),
            statutoryDiscountDecisionCommandId: appliedStatutoryBasis.statutoryDiscountDecisionCommandId,
            statutoryDiscountPayableBasisApplicationCommandId: appliedStatutoryBasis.statutoryDiscountPayableBasisApplicationCommandId,
            paymentIntentCorrelationId,
            requestReference: statutoryDiscountState.requestReference,
            correlationId: statutoryDiscountState.correlationId,
            stage: "PAYMENT_SUBMITTING"
          }
        );
      }

      const response = await createPaymentIntent({
        ticketReference: hasTicket ? (paymentSession?.ticketReference ?? ticketReference.trim()) : undefined,
        plateNumber: hasPlate ? (paymentSession?.plateNumber ?? plateNumber.trim()) : undefined,
        paymentMethod,
        siteGroupId: paymentSession?.siteGroupId ?? scannedContext.siteGroupId,
        siteId: paymentSession?.siteId ?? scannedContext.siteId,
        vendorSystemId: paymentSession?.vendorSystemId ?? scannedContext.vendorSystemId,
        tariffSnapshotId: appliedStatutoryBasis?.tariffSnapshotId ?? paymentSession?.tariffSnapshotId,
        expectedAmountMinorUnits: appliedStatutoryBasis?.amountMinorUnits ?? paymentSession?.amountMinorUnits,
        expectedCurrency: appliedStatutoryBasis?.currency ?? paymentSession?.currency,
        statutoryDiscountDecisionCommandId: appliedStatutoryBasis?.statutoryDiscountDecisionCommandId,
        statutoryDiscountPayableBasisApplicationCommandId: appliedStatutoryBasis?.statutoryDiscountPayableBasisApplicationCommandId,
        invoiceCustomerInformation: normalizedInvoiceCustomerInformation,
        correlationId: paymentIntentCorrelationId
      }, fetch, {});
      if (normalizedInvoiceCustomerInformation) {
        setInvoiceCustomerInformation(normalizedInvoiceCustomerInformation);
      }
      if (normalizedInvoiceCustomerInformation && invoiceCustomerSessionIdRef.current) {
        saveInvoiceCustomerInformationDraft(invoiceCustomerSessionIdRef.current, normalizedInvoiceCustomerInformation);
      }
      setResolvedSession({
        ...toParkingSessionResolveResponse(response),
        customerInformationSubmitted: paymentSession?.customerInformationSubmitted
      });
      if (appliedStatutoryBasis) {
        updateCurrentStatutoryRecovery({
          paymentAttemptId: response.paymentAttemptId,
          paymentIntentCorrelationId,
          correlationId: response.correlationId,
          stage: "PAYMENT_HANDOFF"
        });
      }
      const providerUrl = getResumeUrl(response.handoff);
      if (providerUrl) {
        setStage("REDIRECTING");
        redirectToProviderCheckout(providerUrl);
        return;
      }

      if (isQrPaymentHandoff(response.handoff)) {
        setQrPaymentPresentation({
          paymentAttemptId: response.paymentAttemptId,
          correlationId: response.correlationId,
          providerCode: response.selectedProviderCode,
          paymentMethod: response.paymentMethod,
          amountMinorUnits: response.amountMinorUnits,
          currency: response.currency,
          paymentStatus: response.paymentStatus ?? response.status,
          handoff: response.handoff,
          recoveryState: response.recoveryState,
          replacementAllowed: response.replacementAllowed
        });
        rememberPaymentAttemptForResume(response.paymentAttemptId, response.correlationId);
        setStage("HANDOFF_READY");
        return;
      }

      setResult(response);
      setError("Payment was started, but the provider checkout link is temporarily unavailable. Keep this page open and use the payment reference for recovery.");
      setStage("HANDOFF_READY");
    } catch (apiError) {
      if (apiError instanceof ActivePaymentAttemptError) {
        const activeAttempt = apiError.activePaymentAttempt;
        if (isValidPaymentAttemptId(activeAttempt.paymentAttemptId)) {
          rememberPaymentAttemptForResume(activeAttempt.paymentAttemptId, activeAttempt.correlationId);
        }
        if (!getResumeUrl(activeAttempt.handoff) && activeAttempt.paymentAttemptId && isQrPaymentHandoff(activeAttempt.handoff)) {
          setActivePaymentAttempt(null);
          setQrPaymentPresentation({
            paymentAttemptId: activeAttempt.paymentAttemptId,
            correlationId: activeAttempt.correlationId,
            providerCode: activeAttempt.selectedProviderCode,
            paymentMethod: activeAttempt.paymentMethod,
            amountMinorUnits: activeAttempt.amountMinorUnits,
            currency: activeAttempt.currency,
            paymentStatus: activeAttempt.status,
            handoff: activeAttempt.handoff,
            recoveryState: activeAttempt.recoveryState,
            replacementAllowed: activeAttempt.replacementAllowed
          });
          rememberPaymentAttemptForResume(activeAttempt.paymentAttemptId, activeAttempt.correlationId);
          setStage("HANDOFF_READY");
        } else {
          setActivePaymentAttempt(activeAttempt);
          setStage("ACTIVE_ATTEMPT");
        }
        if (activeAttempt.paymentAttemptId) {
          updateCurrentStatutoryRecovery({
            paymentAttemptId: activeAttempt.paymentAttemptId,
            paymentIntentCorrelationId,
            correlationId: activeAttempt.correlationId ?? statutoryRecoveryRecord?.correlationId,
            stage: "PAYMENT_HANDOFF"
          });
        }
      } else {
        setPayableBasisRefreshRequired(apiError instanceof PayableBasisRefreshRequiredError);
        setError(apiError instanceof Error ? apiError.message : "Payment intent creation failed. Please try again.");
        setStage("ERROR");
        if (statutoryDiscountState.decision && getAppliedStatutoryPaymentBasis(statutoryDiscountState.decision)) {
          updateCurrentStatutoryRecovery({ stage: "PAYABLE_READY" });
        }
      }
    } finally {
      setIsSubmitting(false);
      paymentIntentInFlight.current = false;
    }
  }

  function handleQrPaymentStatusChange(status: WebPayPaymentAttemptStatusResponse) {
    applyRecoveredPaymentStatus(status);
  }

  function applyRecoveredPaymentStatus(status: WebPayPaymentAttemptStatusResponse) {
    const recoveredPaymentAttemptId = qrPaymentPresentation?.paymentAttemptId ??
      activePaymentAttempt?.paymentAttemptId ??
      status.paymentAttemptId;
    const recoveredCorrelationId = qrPaymentPresentation?.correlationId ??
      activePaymentAttempt?.correlationId ??
      status.correlationId;
    const paymentStatusKind = classifyPaymentStatus(status.paymentStatus);
    const reportedRecoveryState = status.recoveryState?.trim().toUpperCase();
    const recoveredState = reportedRecoveryState ||
      (paymentStatusKind === "expired" ? "EXPIRED" : "RECONCILIATION_REQUIRED");
    const resumeUrl = getResumeUrl(status.handoff);
    const expectedParkingSessionId = resolvedSession?.parkingSessionId;

    if (
      !areSameCanonicalUuid(recoveredPaymentAttemptId, status.paymentAttemptId) ||
      (expectedParkingSessionId && !areSameCanonicalUuid(expectedParkingSessionId, status.parkingSessionId))
    ) {
      return;
    }

    setResolvedSession((current) => ({
      ...(current ?? {}),
      ...status,
      customerInformationSubmitted: status.customerInformationSubmitted ?? current?.customerInformationSubmitted,
      exitInstruction: status.exitInstruction ?? null,
      exitBy: status.exitBy ?? null,
      exitAuthorizationStatus: status.exitAuthorizationStatus ?? null,
      exitAuthorizationExpiresAt: status.exitAuthorizationExpiresAt ?? null
    }));

    const presentation: QrPaymentPresentation = {
      paymentAttemptId: recoveredPaymentAttemptId,
      correlationId: recoveredCorrelationId,
      providerCode: status.selectedProviderCode,
      paymentMethod: status.paymentMethod,
      amountMinorUnits: status.amountMinorUnits,
      currency: status.currency,
      paymentStatus: status.paymentStatus,
      handoff: status.handoff,
      recoveryState: status.recoveryState,
      replacementAllowed: status.replacementAllowed
    };

    rememberPaymentAttemptForResume(recoveredPaymentAttemptId, recoveredCorrelationId);
    setError("");
    if (paymentStatusKind === "confirmed") {
      setActivePaymentAttempt(null);
      setQrPaymentPresentation(presentation);
      setStage("HANDOFF_READY");
      return;
    }

    if (isQrPaymentHandoff(status.handoff)) {
      setActivePaymentAttempt(null);
      setQrPaymentPresentation(presentation);
      setStage("HANDOFF_READY");
      return;
    }

    if (resumeUrl && paymentStatusKind === "pending" && recoveredState === "NONE") {
      setActivePaymentAttempt(null);
      setQrPaymentPresentation(null);
      setStage("REDIRECTING");
      redirectToProviderCheckout(resumeUrl);
      return;
    }

    setQrPaymentPresentation(null);
    setActivePaymentAttempt((current) => ({
      kind: "active-payment-attempt",
      message: recoveredState === "UNAVAILABLE"
        ? "Payment status is unavailable right now. The existing attempt remains preserved; do not start another payment."
        : "Your existing payment is being checked. Do not start another payment.",
      errorCode: current?.errorCode,
      retryable: current?.retryable,
      correlationId: recoveredCorrelationId || current?.correlationId,
      parkingSessionId: status.parkingSessionId ?? current?.parkingSessionId,
      paymentAttemptId: recoveredPaymentAttemptId,
      providerSessionId: current?.providerSessionId,
      status: status.paymentStatus ?? current?.status,
      handoff: null,
      paymentMethod: status.paymentMethod ?? current?.paymentMethod,
      selectedProviderCode: status.selectedProviderCode ?? current?.selectedProviderCode,
      fallbackProviderCode: current?.fallbackProviderCode,
      providerProduct: current?.providerProduct,
      recoveryState: recoveredState,
      replacementAllowed: status.replacementAllowed === true,
      amountMinorUnits: status.amountMinorUnits ?? current?.amountMinorUnits,
      currency: status.currency ?? current?.currency,
      siteName: status.siteName ?? current?.siteName,
      ticketReference: status.ticketReference ?? current?.ticketReference,
      plateNumber: status.plateNumber ?? current?.plateNumber
    }));
    setStage("ACTIVE_ATTEMPT");
  }

  async function handleActivePaymentStatusCheck() {
    const attempt = activePaymentAttempt;
    if (!attempt) {
      return;
    }

    if (!isValidPaymentAttemptId(attempt.paymentAttemptId)) {
      setError("The existing payment reference is missing or invalid. Contact parking support using the reference shown below.");
      return;
    }

    const generation = activePaymentStatusGeneration.current + 1;
    activePaymentStatusGeneration.current = generation;
    setIsCheckingActivePayment(true);
    setError("");
    try {
      const status = await retrievePaymentStatus(attempt.paymentAttemptId, attempt.correlationId);
      if (activePaymentStatusGeneration.current !== generation) {
        return;
      }
      applyRecoveredPaymentStatus(status);
    } catch (statusError) {
      if (activePaymentStatusGeneration.current !== generation) {
        return;
      }
      setError(statusError instanceof Error ? statusError.message : "Payment status is temporarily unavailable. Please try again shortly.");
    } finally {
      if (activePaymentStatusGeneration.current === generation) {
        setIsCheckingActivePayment(false);
      }
    }
  }

  function handleQrReplacementRequested() {
    invalidateActivePaymentStatusOwnership();
    setQrPaymentPresentation(null);
    setResult(null);
    setActivePaymentAttempt(null);
    setResolvedSession(null);
    clearPaymentAttemptResumeQuery();
    setStage("INPUT");
    setError("Recheck the parking session and current amount before starting the replacement payment.");
  }

  function openRegularPaymentConfirmation() {
    if (!hasAuthoritativePayableBasis(resolvedSession) || paymentIntentInFlight.current || isSubmitting || isResolving) {
      return;
    }

    setError("");
    setRegularPaymentConfirmation({
      isOpen: true,
      amountMinorUnits: resolvedSession.amountMinorUnits,
      currency: resolvedSession.currency,
      tariffSnapshotId: resolvedSession.tariffSnapshotId,
      isRevalidating: false,
      requiresRenewedConfirmation: false,
      message: ""
    });
  }

  function closeRegularPaymentConfirmation() {
    setRegularPaymentConfirmation(emptyRegularPaymentConfirmation);
    window.setTimeout(() => regularPaymentButtonRef.current?.focus(), 0);
  }

  function confirmRegularPayment() {
    if (!hasAuthoritativePayableBasis(resolvedSession) || regularPaymentConfirmation.isRevalidating || regularPaymentConfirmation.amountMinorUnits === null) {
      return;
    }

    statutoryPollGeneration.current += 1;
    setStatutoryDiscountState((current) => ({ ...current, isPolling: false, error: "", message: "" }));
    setRegularPaymentSelection({
      amountMinorUnits: regularPaymentConfirmation.amountMinorUnits,
      currency: regularPaymentConfirmation.currency || resolvedSession.currency,
      tariffSnapshotId: regularPaymentConfirmation.tariffSnapshotId || resolvedSession.tariffSnapshotId
    });
    setShowStatutoryDiscountForm(false);
    setRegularPaymentConfirmation(emptyRegularPaymentConfirmation);
    setError("");
  }

  async function handleCreateRegularPaymentIntent() {
    if (!hasAuthoritativePayableBasis(resolvedSession) || !regularPaymentSelection || isResolving || isSubmitting || paymentIntentInFlight.current) {
      return;
    }

    setError("");
    setIsResolving(true);

    try {
      const currentDecisionId = statutoryDiscountState.decision?.statutoryDiscountDecisionCommandId;
      if (currentDecisionId) {
        const decision = await retrieveStatutoryDiscountDecision(
          currentDecisionId,
          statutoryDiscountState.correlationId || undefined
        );
        setStatutoryDiscountState((current) => ({
          ...current,
          decision,
          isPolling: false,
          message: "",
          error: ""
        }));
        updateRecoveryFromDecision(decision);

        if (canSubmitApplicationIntent(decision) || getAppliedStatutoryPaymentBasis(decision)) {
          setRegularPaymentSelection(null);
          setError("The statutory request status changed before payment. Review the updated status before choosing how to continue.");
          return;
        }

        if (!isPendingReviewStatutoryDecision(decision) && !isRejectedStatutoryDecision(decision)) {
          setRegularPaymentSelection(null);
          setError("The statutory request status changed before payment. Review the updated status before choosing how to continue.");
          return;
        }
      }

      const latestSession = await fetchCurrentParkingSession();
      setResolvedSession(latestSession);
      setStage("SESSION_RESOLVED");

      if (!hasAuthoritativePayableBasis(latestSession)) {
        setRegularPaymentSelection(null);
        setError("The parking session was found, but the amount due is temporarily unavailable. Please try again before paying.");
        return;
      }

      const amountChanged =
        latestSession.amountMinorUnits !== regularPaymentSelection.amountMinorUnits ||
        latestSession.currency.toUpperCase() !== regularPaymentSelection.currency.toUpperCase() ||
        latestSession.tariffSnapshotId !== regularPaymentSelection.tariffSnapshotId;

      if (amountChanged) {
        setRegularPaymentConfirmation({
          isOpen: true,
          amountMinorUnits: latestSession.amountMinorUnits,
          currency: latestSession.currency,
          tariffSnapshotId: latestSession.tariffSnapshotId,
          isRevalidating: false,
          requiresRenewedConfirmation: true,
          message: "The regular parking amount changed before payment. Review the updated amount and confirm again to continue."
        });
        return;
      }

      await handleCreatePaymentIntent({ forceRegularAmount: true, sessionOverride: latestSession });
    } catch (apiError) {
      setError(apiError instanceof Error ? apiError.message : "Regular payment could not be revalidated. Please try again.");
    } finally {
      setIsResolving(false);
    }
  }

  function handleLookupEnter(event: KeyboardEvent<HTMLInputElement>) {
    if (event.key !== "Enter") {
      return;
    }

    event.preventDefault();
    void handleResolveParkingSession();
  }

  async function handleSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();

    if (isPaidStatus(resolvedSession?.paymentStatus)) {
      setError("");
      setStage("SESSION_RESOLVED");
      return;
    }

    if (activePaymentAttempt) {
      const resumeUrl = getResumeUrl(activePaymentAttempt.handoff);
      if (resumeUrl) {
        redirectToProviderCheckout(resumeUrl);
      } else {
        await handleActivePaymentStatusCheck();
      }
      return;
    }

    if (isResolving || isSubmitting || paymentIntentInFlight.current) {
      return;
    }

    if (stage !== "SESSION_RESOLVED" || !resolvedSession) {
      await handleResolveParkingSession();
      return;
    }

    if (regularPaymentSelection) {
      await handleCreateRegularPaymentIntent();
      return;
    }

    if (isStatutoryValidationPending(resolvedSession)) {
      setError("Statutory discount validation is pending review.");
      return;
    }

    if (statutoryDiscountState.decision && !getAppliedStatutoryPaymentBasis(statutoryDiscountState.decision)) {
      setError(getStatutoryDiscountPaymentBlockMessage(statutoryDiscountState.decision));
      return;
    }

    const activeRecoveryRecord = statutoryRecoveryRecord;
    if (hasKnownInFlightStatutoryRecoveryStage(activeRecoveryRecord) && activeRecoveryRecord) {
      setError(getCrossTabRecoveryMessage(activeRecoveryRecord));
      return;
    }

    if (statutoryDiscountPaymentBlocked) {
      setError("Choose Pay regular amount and confirm before continuing to payment.");
      return;
    }

    await handleCreatePaymentIntent();
  }

  async function handleRecalculateFee() {
    setPayableBasisRefreshRequired(false);
    await handleResolveParkingSession();
  }

  function buildCurrentStatutoryDiscountRequest(requestReference: string) {
    if (!hasAuthoritativePayableBasis(resolvedSession)) {
      throw new Error("Resolve your parking session before requesting a statutory discount.");
    }

    return {
      requestReference,
      parkingSessionId: resolvedSession.parkingSessionId,
      siteId: resolvedSession.siteId,
      siteGroupId: resolvedSession.siteGroupId,
      ticketReference: resolvedSession.ticketReference ?? ticketReference,
      plateNumber: resolvedSession.plateNumber ?? plateNumber,
      entitlementType: statutoryDiscountForm.entitlementType,
      idControlReference: statutoryDiscountForm.idControlReference,
      maskedIdReference: "",
      evidenceCaptureRequested: true,
      requesterAttestation: statutoryDiscountForm.requesterAttestation,
      attestationNotes: null,
      originalTariffSnapshotId: resolvedSession.tariffSnapshotId,
      beneficiaryResidencySatisfied: statutoryDiscountForm.beneficiaryResidencySatisfied
    };
  }

  async function handleSubmitStatutoryDiscount() {
    if (!hasAuthoritativePayableBasis(resolvedSession) || statutoryDiscountState.isSubmitting) {
      return;
    }

    if (!statutoryIdReferenceValid) {
      setStatutoryDiscountState((current) => ({ ...current, error: "Enter at least 4 characters for the ID No. / Control No., or leave it empty." }));
      return;
    }

    const fileError = validateStatutoryEvidenceFile(statutoryEvidenceFile, {
      allowedContentTypes: ["image/jpeg", "image/png"],
      maximumContentLengthBytes: 0
    });
    if (fileError || !statutoryEvidenceFile) {
      setStatutoryEvidenceFileError(fileError ?? "Take a photo before submitting.");
      return;
    }

    const coveredEntitlements = getCoveredStatutoryEntitlementTypes(statutoryAvailabilityState.availability);
    if (!coveredEntitlements.includes(statutoryDiscountForm.entitlementType)) {
      setStatutoryDiscountState((current) => ({
        ...current,
        error: "Parking discount requests are not available for this parking session. You may continue with the regular parking amount.",
        message: ""
      }));
      return;
    }

    const requestReference = statutoryDiscountState.requestReference || createRequestReference();
    const idempotencyKey =
      statutoryDiscountState.idempotencyKey ||
      createStatutoryDecisionIdempotencyKey(resolvedSession.parkingSessionId, statutoryDiscountForm.entitlementType);
    const correlationId = statutoryDiscountState.correlationId || createRequestReference();
    const retryDecision = pendingEvidenceDecision.current?.parkingSessionId === resolvedSession.parkingSessionId
      ? pendingEvidenceDecision.current
      : null;

    setStatutoryDiscountState((current) => ({
      ...current,
      requestReference,
      idempotencyKey,
      applicationIdempotencyKey: "",
      correlationId,
      isSubmitting: true,
      error: "",
      message: "Submitting statutory discount request..."
    }));
    const submittingRecord = createStatutoryRecoveryRecord({
      parkingSessionId: resolvedSession.parkingSessionId,
      entitlementType: statutoryDiscountForm.entitlementType,
      decisionIdempotencyKey: idempotencyKey,
      statutoryDiscountDecisionCommandId: retryDecision?.statutoryDiscountDecisionCommandId,
      requestReference,
      correlationId,
      stage: retryDecision ? "DECISION_PENDING" : "DECISION_SUBMITTING"
    });
    saveStatutoryRecovery(submittingRecord);
    setError("");

    try {
      const decision = retryDecision
        ? retryDecision
        : await submitStatutoryDiscountDecision(
            buildCurrentStatutoryDiscountRequest(requestReference),
            idempotencyKey,
            correlationId
          );
      pendingEvidenceDecision.current = decision;

      updateRecoveryFromDecision(decision, {
        ...submittingRecord,
        parkingSessionId: decision.parkingSessionId,
        entitlementType: normalizeEntitlementType(decision.entitlementType, statutoryDiscountForm.entitlementType),
        stage: getStatutoryRecoveryStageFromDecision(decision)
      });
      setStatutoryDiscountState((current) => ({ ...current, message: "Uploading the required photo for review..." }));
      const evidence = await uploadEvidenceForNewStatutoryRequest(decision.statutoryDiscountDecisionCommandId, statutoryEvidenceFile);
      setEvidenceReviewability({ decisionId: decision.statutoryDiscountDecisionCommandId, ready: evidence.readyForReview });
      pendingEvidenceDecision.current = null;

      setShowStatutoryDiscountForm(false);
      setStatutoryEvidenceFile(null);
      setStatutoryDiscountState((current) => ({
        ...current,
        decision,
        isSubmitting: false,
        isPolling: shouldPollStatutoryDecision(decision),
        message: getStatutoryDiscountStatusCopy(decision).body,
        error: ""
      }));
    } catch (apiError) {
      setStatutoryDiscountState((current) => ({
        ...current,
        isSubmitting: false,
        isPolling: false,
        error: apiError instanceof Error ? apiError.message : "Statutory discount request could not be submitted.",
        message: ""
      }));
    }
  }

  async function handleRefreshStatutoryDecision() {
    const decisionId = statutoryDiscountState.decision?.statutoryDiscountDecisionCommandId;
    if (!decisionId || statutoryDiscountState.isPolling) {
      return;
    }

    setStatutoryDiscountState((current) => ({ ...current, isPolling: true, error: "", message: "Refreshing statutory discount status..." }));
    try {
      const decision = await retrieveStatutoryDiscountDecision(decisionId, statutoryDiscountState.correlationId || undefined);
      const requiresApplicationIntent = canSubmitApplicationIntent(decision);
      if (requiresApplicationIntent) {
        statutoryApplicationAttemptedDecisionIds.current.delete(decision.statutoryDiscountDecisionCommandId);
      }
      setStatutoryDiscountState((current) => ({
        ...current,
        decision,
        isPolling: false,
        message: getStatutoryDiscountStatusCopy(decision).body,
        error: ""
      }));
      updateRecoveryFromDecision(decision);
      if (requiresApplicationIntent) {
        await applyApprovedStatutoryDecision(decision);
      }
    } catch (apiError) {
      setStatutoryDiscountState((current) => ({
        ...current,
        isPolling: false,
        error: apiError instanceof Error ? apiError.message : "Statutory discount status is temporarily unavailable.",
        message: ""
      }));
    }
  }

  async function applyApprovedStatutoryDecision(decision: WebPayStatutoryDiscountDecisionResponse) {
    const decisionId = decision.statutoryDiscountDecisionCommandId;
    if (!canSubmitApplicationIntent(decision) || statutoryApplicationAttemptedDecisionIds.current.has(decisionId)) {
      return;
    }

    statutoryApplicationAttemptedDecisionIds.current.add(decisionId);
    const applicationIdempotencyKey =
      statutoryDiscountState.applicationIdempotencyKey ||
      statutoryRecoveryRecordRef.current?.applicationIdempotencyKey ||
      createStatutoryApplicationIdempotencyKey(decisionId);
    const correlationId = statutoryDiscountState.correlationId || decision.correlationId || createRequestReference();
    setStatutoryDiscountState((current) => ({
      ...current,
      applicationIdempotencyKey,
      correlationId,
      isApplying: true,
      isPolling: false,
      message: "Applying the approved statutory discount...",
      error: ""
    }));
    updateCurrentStatutoryRecovery(
      {
        applicationIdempotencyKey,
        correlationId,
        stage: "APPLICATION_PROCESSING"
      },
      {
        parkingSessionId: decision.parkingSessionId,
        entitlementType: normalizeEntitlementType(decision.entitlementType),
        statutoryDiscountDecisionCommandId: decisionId,
        requestReference: decision.requestReference,
        applicationIdempotencyKey,
        correlationId,
        stage: "APPLICATION_PROCESSING"
      }
    );

    try {
      const applied = await applyStatutoryDiscountPayableBasis(
        decisionId,
        {
          requestReference: decision.requestReference,
          parkingSessionId: decision.parkingSessionId,
          siteId: decision.siteId,
          siteGroupId: decision.siteGroupId,
          entitlementType: normalizeEntitlementType(decision.entitlementType),
          originalTariffSnapshotId: decision.originalTariffSnapshotId
        },
        applicationIdempotencyKey,
        correlationId
      );
      setStatutoryDiscountState((current) => ({
        ...current,
        decision: applied,
        applicationIdempotencyKey,
        correlationId: applied.correlationId || correlationId,
        isApplying: false,
        isPolling: shouldPollStatutoryDecision(applied),
        message: getStatutoryDiscountStatusCopy(applied).body,
        error: ""
      }));
      updateRecoveryFromDecision(applied);
    } catch (apiError) {
      setStatutoryDiscountState((current) => ({
        ...current,
        isApplying: false,
        isPolling: false,
        message: "",
        error: apiError instanceof Error
          ? apiError.message
          : "The approved statutory discount could not be applied. Refresh status before trying again."
      }));
    }
  }

  useEffect(() => {
    const decision = statutoryDiscountState.decision;
    if (regularPaymentSelection || !decision || canSubmitApplicationIntent(decision) ||
        !statutoryDiscountState.isPolling || !shouldPollStatutoryDecision(decision)) {
      return;
    }

    const generation = statutoryPollGeneration.current + 1;
    statutoryPollGeneration.current = generation;
    const controller = new AbortController();
    void pollStatutoryDecision({
      initialDecision: decision,
      signal: controller.signal,
      read: (signal) => retrieveStatutoryDiscountDecision(
        decision.statutoryDiscountDecisionCommandId,
        statutoryDiscountState.correlationId || undefined,
        fetch,
        signal
      ),
      onDecision: (readback) => {
        if (statutoryPollGeneration.current !== generation) {
          return;
        }
        const keepPolling = shouldPollStatutoryDecision(readback);
        setStatutoryDiscountState((current) => ({
          ...current,
          decision: readback,
          isPolling: keepPolling,
          message: getStatutoryDiscountStatusCopy(readback).body,
          error: ""
        }));
        updateRecoveryFromDecision(readback);
      },
      onTransientError: (apiError) => {
        if (statutoryPollGeneration.current !== generation) {
          return;
        }
        setStatutoryDiscountState((current) => ({
          ...current,
          isPolling: true,
          error: apiError instanceof Error ? apiError.message : "Statutory discount status is temporarily unavailable. Automatic status checks will continue.",
          message: ""
        }));
      }
    });

    return () => {
      controller.abort();
    };
  }, [
    statutoryDiscountState.decision?.statutoryDiscountDecisionCommandId,
    statutoryDiscountState.isPolling,
    statutoryDiscountState.correlationId,
    resolvedSession?.parkingSessionId,
    regularPaymentSelection
  ]);

  useEffect(() => {
    const decision = statutoryDiscountState.decision;
    if (!decision || statutoryDiscountState.isApplying || !canSubmitApplicationIntent(decision)) {
      return;
    }

    void applyApprovedStatutoryDecision(decision);
  }, [statutoryDiscountState.decision, statutoryDiscountState.isApplying]);

  useLayoutEffect(() => {
    return subscribeStatutoryRecoveryRecord((record) => {
      statutoryRecoveryRecordRef.current = record;
      setStatutoryRecoveryRecord(record);
      if (!record) {
        setStatutoryRecoveryMessage("This page's saved recovery details were cleared in another tab. Your submitted request is unchanged.");
        return;
      }

      setStatutoryRecoveryMessage(getCrossTabRecoveryMessage(record));
      if (record.statutoryDiscountDecisionCommandId) {
        setStatutoryRecoveryRefreshNonce((current) => current + 1);
      }
    });
  }, []);

  useEffect(() => {
    const record = statutoryRecoveryRecord;
    if (!record) {
      return;
    }

    if (skipNextStatutoryRecoveryRestore.current) {
      skipNextStatutoryRecoveryRestore.current = false;
      return;
    }

    if (hasKnownInFlightStatutoryRecoveryStage(record)) {
      setStatutoryRecoveryMessage(getCrossTabRecoveryMessage(record));
      setIsRestoringStatutoryRecovery(false);
      return;
    }

    if (!record.statutoryDiscountDecisionCommandId) {
      setStatutoryRecoveryMessage(
        "A previous statutory discount submission did not return a server reference. This browser preserved the original request key for the current page, but restart recovery requires a returned request reference."
      );
      return;
    }

    if (resolvedSession && resolvedSession.parkingSessionId !== record.parkingSessionId) {
      clearStatutoryRecoveryRecord();
      statutoryRecoveryRecordRef.current = null;
      setStatutoryRecoveryRecord(null);
      setStatutoryRecoveryMessage("A saved statutory discount recovery record did not match this parking session and was cleared.");
      return;
    }

    const recoveryRecord = record;
    const controller = new AbortController();
    let cancelled = false;
    setIsRestoringStatutoryRecovery(true);
    setStatutoryRecoveryMessage("Restoring your existing statutory discount request...");

    async function restore() {
      try {
        const decision = await retrieveStatutoryDiscountDecision(
          recoveryRecord.statutoryDiscountDecisionCommandId!,
          recoveryRecord.correlationId,
          fetch,
          controller.signal
        );

        if (cancelled) {
          return;
        }

        setStatutoryDiscountState((current) => ({
          ...current,
          decision,
          requestReference: current.requestReference || recoveryRecord.requestReference || decision.requestReference,
          idempotencyKey: current.idempotencyKey || recoveryRecord.decisionIdempotencyKey || "",
          applicationIdempotencyKey:
            current.applicationIdempotencyKey ||
            recoveryRecord.applicationIdempotencyKey ||
            (decision.statutoryDiscountPayableBasisApplicationCommandId
              ? createStatutoryApplicationIdempotencyKey(decision.statutoryDiscountDecisionCommandId)
              : ""),
          correlationId: current.correlationId || recoveryRecord.correlationId || decision.correlationId,
          isSubmitting: false,
          isApplying: false,
          isPolling: shouldPollStatutoryDecision(decision),
          message: getStatutoryDiscountStatusCopy(decision).body,
          error: ""
        }));
        updateRecoveryFromDecision(decision, {
          ...recoveryRecord,
          parkingSessionId: decision.parkingSessionId,
          entitlementType: normalizeEntitlementType(decision.entitlementType, recoveryRecord.entitlementType),
          stage: getStatutoryRecoveryStageFromDecision(decision)
        });
        setStatutoryRecoveryMessage(
          resolvedSession
            ? "Your existing statutory discount request was restored from its latest status."
            : "Existing statutory discount request restored. Resolve the parking session again to continue payment."
        );
      } catch (apiError) {
        if (cancelled) {
          return;
        }

        setStatutoryRecoveryMessage(
          apiError instanceof Error
            ? `Saved statutory discount recovery could not be refreshed: ${apiError.message}`
            : "Saved statutory discount recovery could not be refreshed."
        );
      } finally {
        if (!cancelled) {
          setIsRestoringStatutoryRecovery(false);
        }
      }
    }

    void restore();

    return () => {
      cancelled = true;
      controller.abort();
    };
  }, [
    statutoryRecoveryRecord?.statutoryDiscountDecisionCommandId,
    statutoryRecoveryRefreshNonce,
    resolvedSession?.parkingSessionId
  ]);

  useEffect(() => {
    if (regularPaymentConfirmation.isOpen) {
      window.setTimeout(() => regularPaymentConfirmButtonRef.current?.focus(), 0);
    }
  }, [regularPaymentConfirmation.isOpen]);

  useEffect(() => {
    if (invoiceCustomerSessionIdRef.current) {
      saveInvoiceCustomerInformationDraft(invoiceCustomerSessionIdRef.current, invoiceCustomerInformation);
    }
  }, [invoiceCustomerInformation]);

  const activeResumeUrl = getResumeUrl(activePaymentAttempt?.handoff);
  const activeRecoveryState = activePaymentAttempt?.recoveryState?.trim().toUpperCase() ?? "";
  const activeReplacementAllowed = activePaymentAttempt?.replacementAllowed === true &&
    ["REPLACEMENT_ALLOWED", "EXPIRED"].includes(activeRecoveryState);
  const unresolvedSummary = resolvedSession ?? (result ? toParkingSessionResolveResponse(result) : null);
  const summary = regularPaymentSelection
    ? unresolvedSummary
    : bindAppliedStatutoryPayableBasis(unresolvedSummary, statutoryDiscountState.decision);
  const isPaymentComplete = isPaidStatus(summary?.paymentStatus);
  const isPayablePending = !regularPaymentSelection && isStatutoryValidationPending(summary);
  const isActiveStatutoryWorkflow = !regularPaymentSelection && Boolean(statutoryDiscountState.decision);
  const appliedStatutoryBasis = regularPaymentSelection ? null : getAppliedStatutoryPaymentBasis(statutoryDiscountState.decision);
  const zeroPayableStatutoryCompletion = Boolean(appliedStatutoryBasis?.amountMinorUnits === 0);
  const authoritativeSummary = hasAuthoritativePayableBasis(summary) ? summary : null;
  const isDegradedSession = Boolean(summary && !authoritativeSummary);
  const statutoryRecoveryMutationInFlight = hasKnownInFlightStatutoryRecoveryStage(statutoryRecoveryRecord);
  const hasStatutoryRequest = showStatutoryDiscountForm || isPayablePending ||
    Boolean(statutoryDiscountState.requestReference || statutoryDiscountState.decision) ||
    statutoryPendingLifecycle?.classification === "FOUND" ||
    Boolean(statutoryRecoveryRecord && (!summary || statutoryRecoveryRecord.parkingSessionId === summary.parkingSessionId));
  const canPayRegularWhilePending =
    stage === "SESSION_RESOLVED" &&
    !regularPaymentSelection &&
    Boolean(resolvedSession) &&
    !isPaymentComplete &&
    !appliedStatutoryBasis &&
    !statutoryRecoveryMutationInFlight &&
    (showStatutoryDiscountForm || Boolean(statutoryDiscountState.requestReference) ||
      isPayablePending || Boolean(statutoryDiscountState.decision && isPendingReviewStatutoryDecision(statutoryDiscountState.decision)));
  const statutoryDiscountPaymentBlocked =
    stage === "SESSION_RESOLVED" &&
    !regularPaymentSelection &&
    (isPayablePending || (hasStatutoryRequest && !appliedStatutoryBasis));
  const statutoryRecoveryPaymentBlocked = stage === "SESSION_RESOLVED" && !regularPaymentSelection && statutoryRecoveryMutationInFlight;
  const coveredStatutoryEntitlements = getCoveredStatutoryEntitlementTypes(statutoryAvailabilityState.availability);
  const canStartStatutoryDiscountRequest = coveredStatutoryEntitlements.length > 0 || Boolean(statutoryDiscountState.decision);
  const showStatutoryInvoiceId = !regularPaymentSelection && hasApprovedStatutoryBenefit(summary, statutoryDiscountState.decision);
  const invoiceCustomerInformationReadOnly = Boolean(
    resolvedSession?.customerInformationSubmitted === true || result || activePaymentAttempt || qrPaymentPresentation || stage === "REDIRECTING" || stage === "HANDOFF_READY" || stage === "ACTIVE_ATTEMPT" || zeroPayableStatutoryCompletion
  );

  return (
    <main className="app-shell">
      <header className="brand-header">
        <img className="exitpass-logo" src="/assets/logo/exitpass-logo.svg" alt="ExitPass" />
        <ProductRuntimeIdentity />
        <div className="operator-brand">
          <span>Operated with</span>
          <img src="/assets/logo/proparking-logo.png" alt="Pro Parking" />
        </div>
      </header>

      <section className="intro">
        <h1>Pay parking from your phone</h1>
        <p>Find your parking session, review the amount due, then choose how you want to pay.</p>
      </section>

      <QrScanner onDecoded={handleQrDecoded} onScanStarted={() => setEntryMode("ticket")} />

      {!regularPaymentSelection && statutoryRecoveryMessage && (
        <section className="statutory-recovery-panel" aria-live="polite" aria-labelledby="statutory-recovery-heading">
          <div>
            <p className="eyebrow">Saved request</p>
            <h2 id="statutory-recovery-heading">
              {isRestoringStatutoryRecovery ? "Restoring request" : "Saved request status"}
            </h2>
            <p>{statutoryRecoveryMessage}</p>
          </div>
          <button
            type="button"
            className="ghost-button"
            onClick={() => {
              clearStatutoryRecovery();
              setStatutoryDiscountState((current) => ({
                ...emptyStatutoryDiscountUiState,
                requestReference: current.requestReference || createRequestReference()
              }));
              setStatutoryRecoveryMessage("This page's saved recovery details were cleared. Your submitted request was not cancelled.");
            }}
          >
            Clear saved page details
          </button>
        </section>
      )}

      {!regularPaymentSelection && !summary && statutoryDiscountState.decision && (
        <StatutoryDiscountRequestPanel
          readOnly={false}
          evidenceReviewable={evidenceReviewability?.decisionId === statutoryDiscountState.decision.statutoryDiscountDecisionCommandId && evidenceReviewability.ready}
          onEvidenceReviewabilityChange={(decisionId, ready) => setEvidenceReviewability({ decisionId, ready })}
          evidenceRetryPending={false}
          form={statutoryDiscountForm}
          evidenceFile={null}
          evidenceFileError=""
          idReferenceValid={true}
          state={statutoryDiscountState}
          availabilityState={statutoryAvailabilityState}
          pendingLifecycle={statutoryPendingLifecycle}
          coveredEntitlements={coveredStatutoryEntitlements}
          canStartRequest={false}
          showForm={false}
          onShowForm={() => undefined}
          onCancel={() => undefined}
          onFormChange={setStatutoryDiscountForm}
          onIdReferenceValidityChange={() => undefined}
          onEvidenceFileChange={() => undefined}
          onSubmit={() => undefined}
          onRefresh={() => void handleRefreshStatutoryDecision()}
          onRefreshAvailability={() => undefined}
          onPayRegular={() => undefined}
          regularPaymentButtonRef={regularPaymentButtonRef}
          canPayRegularWhilePending={false}
          showSupportReference={!activePaymentAttempt && !result}
          parkingSummary={null}
        />
      )}

      <form className="payment-form" onSubmit={handleSubmit}>
        <div className="entry-tabs" role="tablist" aria-label="Parking lookup type">
          <button
            type="button"
            className={entryMode === "ticket" ? "entry-tab is-selected" : "entry-tab"}
            onClick={() => setEntryMode("ticket")}
          >
            <img src="/assets/icons/ticket.svg" alt="" aria-hidden="true" />
            Ticket
          </button>
          <button
            type="button"
            className={entryMode === "plate" ? "entry-tab is-selected" : "entry-tab"}
            onClick={() => setEntryMode("plate")}
          >
            <img src="/assets/icons/plate-number.svg" alt="" aria-hidden="true" />
            Plate
          </button>
        </div>

        {entryMode === "ticket" ? (
          <label className="field">
            <span>Ticket reference</span>
            <input
              name="ticketReference"
              value={ticketReference}
              onChange={(event) => {
                setTicketReference(event.target.value);
                setScannedContext({});
                clearLookupState();
              }}
              onKeyDown={handleLookupEnter}
              placeholder="Scan or enter ticket reference"
              autoComplete="off"
            />
          </label>
        ) : (
          <label className="field">
            <span>Plate number</span>
            <input
              name="plateNumber"
              value={plateNumber}
              onChange={(event) => {
                setPlateNumber(event.target.value);
                clearLookupState();
              }}
              onKeyDown={handleLookupEnter}
              placeholder="ABC 1234"
              autoCapitalize="characters"
              autoComplete="off"
              autoFocus
            />
          </label>
        )}

        {isResolving && (
          <div className="inline-status" role="status">
            Resolving parking session...
          </div>
        )}

        {resolveError && (
          <div className="form-error" role="alert">
            <img src="/assets/icons/error.svg" alt="" aria-hidden="true" />
            <span>{resolveError}</span>
          </div>
        )}

        {summary && <ParkingSessionSummaryPanel result={summary} />}

        {authoritativeSummary && (
          <PayableBasisPanel
            session={authoritativeSummary}
          />
        )}

        {summary && isDegradedSession && (
          <section className="payable-basis-panel" aria-live="polite" aria-labelledby="fee-unavailable-heading">
            <div className="section-heading">
              <div>
                <p className="eyebrow">Parking fee</p>
                <h2 id="fee-unavailable-heading">Parking fee temporarily unavailable</h2>
              </div>
            </div>
            <p>We could not retrieve the amount due. Please try again.</p>
            <button type="button" className="ghost-button status-button" onClick={() => void handleResolveParkingSession()} disabled={isResolving}>
              Try again
            </button>
          </section>
        )}

        {summary && !isDegradedSession && !isPaymentComplete && (
          <InvoiceCustomerInformationPanel
            value={invoiceCustomerInformation}
            showStatutoryId={showStatutoryInvoiceId}
            readOnly={invoiceCustomerInformationReadOnly}
            submitted={Boolean(result || activePaymentAttempt || stage === "REDIRECTING")}
            canonicalSubmitted={summary.customerInformationSubmitted === true}
            onChange={setInvoiceCustomerInformation}
          />
        )}

        {!isDegradedSession && summary && !isPaymentComplete && !isPayablePending &&
          (stage === "SESSION_RESOLVED" || Boolean(statutoryDiscountState.decision && (stage === "HANDOFF_READY" || stage === "ACTIVE_ATTEMPT"))) && (
          <StatutoryDiscountRequestPanel
            readOnly={stage !== "SESSION_RESOLVED"}
            evidenceReviewable={Boolean(statutoryDiscountState.decision && evidenceReviewability?.decisionId === statutoryDiscountState.decision.statutoryDiscountDecisionCommandId && evidenceReviewability.ready)}
            onEvidenceReviewabilityChange={(decisionId, ready) => setEvidenceReviewability({ decisionId, ready })}
            evidenceRetryPending={Boolean(pendingEvidenceDecision.current)}
            form={statutoryDiscountForm}
            evidenceFile={statutoryEvidenceFile}
            evidenceFileError={statutoryEvidenceFileError}
            idReferenceValid={statutoryIdReferenceValid}
            state={regularPaymentSelection ? emptyStatutoryDiscountUiState : statutoryDiscountState}
            availabilityState={statutoryAvailabilityState}
            pendingLifecycle={regularPaymentSelection ? null : statutoryPendingLifecycle}
            coveredEntitlements={coveredStatutoryEntitlements}
            canStartRequest={canStartStatutoryDiscountRequest}
            showForm={showStatutoryDiscountForm && !regularPaymentSelection}
            onShowForm={() => {
              setRegularPaymentSelection(null);
              setRegularPaymentConfirmation(emptyRegularPaymentConfirmation);
              setShowStatutoryDiscountForm(true);
              setStatutoryDiscountState({ ...emptyStatutoryDiscountUiState, requestReference: createRequestReference() });
              setStatutoryPendingLifecycle(null);
              clearStatutoryRecoveryRecord();
              statutoryRecoveryRecordRef.current = null;
              setStatutoryRecoveryRecord(null);
              setStatutoryRecoveryMessage("");
              setError("");
            }}
            onCancel={() => {
              setShowStatutoryDiscountForm(false);
              setStatutoryDiscountForm(defaultStatutoryDiscountForm);
              setStatutoryEvidenceFile(null);
              setStatutoryEvidenceFileError("");
              setStatutoryIdReferenceValid(true);
              setStatutoryDiscountState((current) => ({
                ...emptyStatutoryDiscountUiState,
                requestReference: current.requestReference
              }));
              setStatutoryPendingLifecycle(null);
              clearStatutoryRecovery();
            }}
            onFormChange={setStatutoryDiscountForm}
            onIdReferenceValidityChange={setStatutoryIdReferenceValid}
            onEvidenceFileChange={(file) => {
              const error = validateStatutoryEvidenceFile(file, {
                allowedContentTypes: ["image/jpeg", "image/png"],
                maximumContentLengthBytes: 0
              });
              setStatutoryEvidenceFile(error ? null : file);
              setStatutoryEvidenceFileError(error ?? "");
            }}
            onSubmit={() => void handleSubmitStatutoryDiscount()}
            onRefresh={() => void handleRefreshStatutoryDecision()}
            onRefreshAvailability={() => void refreshStatutoryAvailability(summary)}
            onPayRegular={() => openRegularPaymentConfirmation()}
            regularPaymentButtonRef={regularPaymentButtonRef}
            canPayRegularWhilePending={canPayRegularWhilePending}
            showSupportReference={!activePaymentAttempt && !result}
            parkingSummary={summary}
          />
        )}

        {summary && !isDegradedSession && stage === "SESSION_RESOLVED" && !isResolving && !isRestoringStatutoryRecovery &&
          !isPaymentComplete && !zeroPayableStatutoryCompletion && (regularPaymentSelection || !hasStatutoryRequest) && (
        <section className="method-section" aria-labelledby="payment-method-heading">
          <h2 id="payment-method-heading">Payment method</h2>
          <div className="method-grid">
            {/* Provider selection and fallback are server-owned; the browser submits only the payment method. */}
            {paymentMethods.map((method) => (
              <label className={paymentMethod === method.code ? "method-card is-selected" : "method-card"} key={method.code}>
                <input
                  type="radio"
                  name="paymentMethod"
                  value={method.code}
                  checked={paymentMethod === method.code}
                  onChange={() => {
                    setPaymentMethod(method.code);
                    setError("");
                  }}
                />
                <img src={method.image} alt="" aria-hidden="true" />
                <span>{method.label}</span>
                <small>{method.helper}</small>
              </label>
            ))}
          </div>
        </section>
        )}

        {error && (
          <div className="form-error" role="alert">
            <img src="/assets/icons/error.svg" alt="" aria-hidden="true" />
            <span>{error}</span>
          </div>
        )}

        {payableBasisRefreshRequired && (
          <button
            type="button"
            className="ghost-button status-button"
            onClick={() => {
              void handleRecalculateFee();
            }}
            disabled={isResolving || isSubmitting}
          >
            Recalculate Fee
          </button>
        )}

        {activePaymentAttempt && (
          <section className="active-payment-panel" aria-live="polite" aria-labelledby="active-payment-heading">
            <div>
              <p className="eyebrow">Payment already started</p>
              <h2 id="active-payment-heading">Payment already started.</h2>
              <p>
                {activeResumeUrl
                  ? "You already have an active payment for this parking session."
                  : activePaymentAttempt.errorCode && structuredPaymentRecoveryErrorCodes.has(activePaymentAttempt.errorCode)
                    ? activePaymentAttempt.message
                    : "You can check this payment status, but it cannot be resumed directly right now."}
              </p>
            </div>
            {activeResumeUrl && (
              <a
                className="primary-link"
                aria-label="Continue Existing Payment"
                href={activeResumeUrl}
              >
                Continue Existing Payment
              </a>
            )}
            <button
              type="button"
              className={activeResumeUrl ? "ghost-button status-button" : "primary-button status-button"}
              disabled={isCheckingActivePayment}
              onClick={() => void handleActivePaymentStatusCheck()}
            >
              {isCheckingActivePayment ? "Checking Status..." : "Check Status"}
            </button>
            {activeReplacementAllowed && (
              <button type="button" className="ghost-button status-button" onClick={handleQrReplacementRequested}>
                Recheck Before Replacement
              </button>
            )}
            <CustomerSupportReference value={activePaymentAttempt.correlationId} />
          </section>
        )}

        {isPaymentComplete && !qrPaymentPresentation && (
          <section className="active-payment-panel" aria-live="polite" aria-labelledby="paid-payment-heading">
            <div>
              <p className="eyebrow">Payment completed</p>
              <h2 id="paid-payment-heading">Payment completed.</h2>
              <p>This parking session has a verified payment confirmation.</p>
            </div>
          </section>
        )}

        {!isDegradedSession && !showStatutoryDiscountForm && !isPayablePending && !(isActiveStatutoryWorkflow && !appliedStatutoryBasis) && !zeroPayableStatutoryCompletion && !result && !activePaymentAttempt && !qrPaymentPresentation && stage !== "REDIRECTING" && <button type="submit" className="submit-button" disabled={isSubmitting || isResolving || isPaymentComplete || statutoryDiscountPaymentBlocked || statutoryRecoveryPaymentBlocked}>
          <img src="/assets/icons/payment.svg" alt="" aria-hidden="true" />
          {isResolving
            ? "Resolving..."
            : isSubmitting
              ? "Creating payment..."
              : stage === "SESSION_RESOLVED" && isActiveStatutoryWorkflow && !appliedStatutoryBasis && !regularPaymentSelection
                ? "Statutory discount pending"
              : isPayablePending && !regularPaymentSelection
                ? "Discount review pending"
              : isPaymentComplete
                ? "Payment completed"
                : summary
                  ? "Continue to Payment"
                  : "Continue"}
        </button>}
      </form>

      {regularPaymentConfirmation.isOpen && resolvedSession && (
        <RegularPaymentConfirmationDialog
          state={regularPaymentConfirmation}
          amountLabel={displayValue(formatCurrencyAmount(regularPaymentConfirmation.amountMinorUnits, regularPaymentConfirmation.currency || resolvedSession.currency))}
          confirmButtonRef={regularPaymentConfirmButtonRef}
          onCancel={closeRegularPaymentConfirmation}
          onConfirm={confirmRegularPayment}
        />
      )}

      {qrPaymentPresentation && (
        <PaymentQrHandoffPanel
          initialPresentation={qrPaymentPresentation}
          onStatusChange={handleQrPaymentStatusChange}
          onRequestReplacement={handleQrReplacementRequested}
        />
      )}

      {qrPaymentPresentation && resolvedSession && isPaymentComplete && (
        <ConfirmedPaymentCompletion
          summary={resolvedSession}
          paymentAttemptId={qrPaymentPresentation.paymentAttemptId}
          correlationId={qrPaymentPresentation.correlationId || resolvedSession.correlationId}
        />
      )}

      {result && (
        <section className="handoff-panel" aria-live="polite">
          <img
            src={result.status.toUpperCase().includes("FAIL") ? "/assets/illustrations/payment-failed.svg" : "/assets/illustrations/payment-pending.svg"}
            alt=""
            aria-hidden="true"
          />
          <div>
            <p className="eyebrow">Payment started</p>
            <h2>Provider checkout link unavailable</h2>
            <p>Your payment attempt is preserved. Do not start another payment while its status is being recovered.</p>
            <dl>
              <div>
                <dt>Payment Method</dt>
                <dd>{paymentMethods.find((method) => method.code === result.paymentMethod)?.label ?? "Online payment"}</dd>
              </div>
              <div>
                <dt>Payment Status</dt>
                <dd>{getPaymentHandoffStatusLabel(result.status)}</dd>
              </div>
            </dl>
            <CustomerSupportReference value={result.correlationId} />
          </div>
        </section>
      )}
    </main>
  );
}

function CustomerDigitalSalesInvoicePage() {
  const [accessToken] = useState(() => readCustomerDigitalSalesInvoiceAccessToken(window.location.hash));
  const [invoice, setInvoice] = useState<CustomerDigitalSalesInvoiceResponse | null>(null);
  const [status, setStatus] = useState<"checking" | "available" | "error">(accessToken ? "checking" : "error");

  useEffect(() => {
    window.history.replaceState(null, "", window.location.pathname);
    if (!accessToken) return;

    let active = true;
    void retrieveCustomerDigitalSalesInvoice(accessToken)
      .then((result) => {
        if (!active) return;
        setInvoice(result);
        setStatus("available");
      })
      .catch(() => {
        if (!active) return;
        setInvoice(null);
        setStatus("error");
      });

    return () => { active = false; };
  }, [accessToken]);

  const receipt = invoice ? {
    fiscalDocumentNumber: invoice.fiscalDocumentNumber,
    authoritativePresentation: {
      presentation: invoice.presentation,
      canonicalText: invoice.canonicalText
    }
  } : null;

  return (
    <main className="app-shell public-sales-invoice-page">
      <SalesInvoicePresentationPanel
        receipt={receipt}
        status={status}
        message={status === "error" ? "Sales Invoice unavailable or link expired." : ""}
        correlationId=""
        onRefresh={() => undefined}
        canRefresh={false}
      />
    </main>
  );
}

function StatutoryDiscountRequestPanel({
  readOnly,
  evidenceReviewable,
  onEvidenceReviewabilityChange,
  evidenceRetryPending,
  form,
  evidenceFile,
  evidenceFileError,
  idReferenceValid,
  state,
  availabilityState,
  pendingLifecycle,
  coveredEntitlements,
  canStartRequest,
  showForm,
  onShowForm,
  onCancel,
  onFormChange,
  onIdReferenceValidityChange,
  onEvidenceFileChange,
  onSubmit,
  onRefresh,
  onRefreshAvailability,
  onPayRegular,
  regularPaymentButtonRef,
  canPayRegularWhilePending,
  showSupportReference,
  parkingSummary
}: {
  readOnly: boolean;
  evidenceReviewable: boolean;
  onEvidenceReviewabilityChange: (decisionId: string, ready: boolean) => void;
  evidenceRetryPending: boolean;
  form: StatutoryDiscountFormState;
  evidenceFile: File | null;
  evidenceFileError: string;
  idReferenceValid: boolean;
  state: StatutoryDiscountUiState;
  availabilityState: StatutoryDiscountAvailabilityUiState;
  pendingLifecycle: WebPayStatutoryDiscountPendingLifecycleRediscoveryResponse | null;
  coveredEntitlements: StatutoryDiscountEntitlementType[];
  canStartRequest: boolean;
  showForm: boolean;
  onShowForm: () => void;
  onCancel: () => void;
  onFormChange: (form: StatutoryDiscountFormState) => void;
  onIdReferenceValidityChange: (valid: boolean) => void;
  onEvidenceFileChange: (file: File | null) => void;
  onSubmit: () => void;
  onRefresh: () => void;
  onRefreshAvailability: () => void;
  onPayRegular: () => void;
  regularPaymentButtonRef: RefObject<HTMLButtonElement | null>;
  canPayRegularWhilePending: boolean;
  showSupportReference: boolean;
  parkingSummary: ParkingSessionResolveResponse | null;
}) {
  const decision = state.decision;
  const evidencePending = Boolean(decision && !evidenceReviewable &&
    decision.decisionCommandStatus.toUpperCase() === "AWAITING_REVIEW" &&
    decision.decisionResultStatus?.toUpperCase() === "NOT_DECIDED" &&
    decision.payableBasisReadinessStatus.toUpperCase() === "AWAITING_REVIEW" &&
    !decision.safeErrorCode);
  const copy = evidencePending
    ? { heading: "Evidence processing", body: "The photo is being checked. The request will be available for review once the evidence is ready.", tone: "pending" }
    : decision ? getStatutoryDiscountStatusCopy(decision) : null;
  const distinctTransientMessage = getDistinctStatutoryMessage(state.message, copy?.body);
  const availabilityCopy = getStatutoryAvailabilityCopy(availabilityState);
  const requiresResidencyConfirmation = availabilityState.availability?.residencyRequirement?.toUpperCase() === "RESIDENT_ONLY";
  const zeroPayableCompletion = Boolean(decision && isZeroPayableStatutoryDecision(decision));
  const zeroPayableApplicationId = decision?.statutoryDiscountPayableBasisApplicationCommandId?.trim();
  const zeroPayableCompletionIdentity = zeroPayableCompletion && decision && zeroPayableApplicationId
    ? `zero-payable:${decision.parkingSessionId.trim()}:${zeroPayableApplicationId}`
    : null;
  const zeroPayableCompletionTargetRef = useCompletionSectionNavigation<HTMLDivElement>(
    zeroPayableCompletionIdentity
  );

  return (
    <section className="statutory-discount-panel" aria-labelledby="statutory-discount-heading">
      <div className="session-summary-header">
        <div>
          <p className="eyebrow">Statutory discount</p>
          <h2 id="statutory-discount-heading">Senior Citizen or PWD request</h2>
        </div>
        {!decision && !showForm && canStartRequest && (
          <button type="button" className="secondary-button" onClick={onShowForm}>
            Request statutory discount
          </button>
        )}
      </div>

      {!decision && availabilityCopy && (
        <div className={`statutory-status is-${availabilityCopy.tone}`} aria-live="polite">
          <div>
            <h3>{availabilityCopy.heading}</h3>
            <p>{availabilityCopy.body}</p>
          </div>
          {showSupportReference && <CustomerSupportReference value={availabilityState.availability?.correlationId} />}
          {(availabilityState.isLoading || availabilityState.error || availabilityState.availability?.retryable) && (
            <button type="button" className="secondary-button" onClick={onRefreshAvailability} disabled={availabilityState.isLoading}>
              {availabilityState.isLoading ? "Checking availability..." : "Check availability"}
            </button>
          )}
        </div>
      )}

      {!decision && !showForm && (
        <p className="statutory-copy">
          {canStartRequest
            ? "Submit Senior Citizen or PWD ID for review. Discount remains unavailable until reviewed and approved."
            : "Regular parking payment remains available."}
        </p>
      )}

      {!readOnly && showForm && canStartRequest && (
        <div className="statutory-form">
          <p className="statutory-copy">Submit Senior Citizen or PWD ID for review. Discount remains unavailable until reviewed and approved.</p>
          <fieldset disabled={state.isSubmitting || state.isApplying}>
            <label className="field">
              <span>Benefit type</span>
              <select
                value={form.entitlementType}
                disabled={evidenceRetryPending}
                onChange={(event) => onFormChange({ ...form, entitlementType: event.target.value as StatutoryDiscountEntitlementType })}
              >
                {coveredEntitlements.includes("SENIOR_CITIZEN") && <option value="SENIOR_CITIZEN">Senior Citizen</option>}
                {coveredEntitlements.includes("PWD") && <option value="PWD">PWD</option>}
              </select>
            </label>

            <AutomaticMaskedIdInput
              value={form.idControlReference}
              disabled={state.isSubmitting || state.isApplying || evidenceRetryPending}
              onChange={(idControlReference) => onFormChange({ ...form, idControlReference })}
              onValidityChange={onIdReferenceValidityChange}
            />

            <label className="checkbox-field">
              <input
                name="requesterAttestation"
                type="checkbox"
                checked={form.requesterAttestation}
                disabled={evidenceRetryPending}
                onChange={(event) => onFormChange({ ...form, requesterAttestation: event.target.checked })}
              />
              <span>I confirm this request is accurate and understand that the discount requires review and approval.</span>
            </label>

            {requiresResidencyConfirmation && (
              <label className="checkbox-field">
                <input
                  name="beneficiaryResidencySatisfied"
                  type="checkbox"
                  checked={form.beneficiaryResidencySatisfied}
                  disabled={evidenceRetryPending}
                  onChange={(event) => onFormChange({ ...form, beneficiaryResidencySatisfied: event.target.checked })}
                />
                <span>I confirm the beneficiary is a resident of the policy jurisdiction and that residency evidence will be reviewed. Professional Parking Group reserves the right to reject or disapprove the discount based on the result of the review.</span>
              </label>
            )}

            <PhoneCameraCapture
              value={evidenceFile}
              disabled={state.isSubmitting || state.isApplying || evidenceRetryPending}
              onChange={onEvidenceFileChange}
            />
            {evidenceFileError && <div className="form-error" role="alert">{evidenceFileError}</div>}
          </fieldset>

          {state.isSubmitting && <p role="status">Submitting statutory discount request...</p>}
          {state.error && <div className="form-error" role="alert">{state.error}</div>}

          <div className="statutory-actions">
            <button
              type="button"
              className="primary-button"
              onClick={onSubmit}
              disabled={state.isSubmitting || !evidenceFile || !idReferenceValid || !form.requesterAttestation || (requiresResidencyConfirmation && !form.beneficiaryResidencySatisfied)}
            >
              Submit for review
            </button>
            <button type="button" className="ghost-button" onClick={onCancel} disabled={state.isSubmitting || state.isApplying}>
              Cancel
            </button>
          </div>
        </div>
      )}

      {!readOnly && canPayRegularWhilePending && (!decision || isPendingReviewStatutoryDecision(decision)) && (
        <div className="regular-payment-choice">
          <button
            type="button"
            className="primary-button regular-payment-button"
            onClick={onPayRegular}
            ref={regularPaymentButtonRef}
            disabled={state.isApplying}
          >
            Pay regular amount
          </button>
          <p>The parking discount is not applied. You may keep waiting or choose to pay the regular amount.</p>
        </div>
      )}

      {decision && copy && (
        <div className={`statutory-status is-${copy.tone}`} aria-live="polite">
          <div>
            <h3>{copy.heading}</h3>
            <p><strong>{formatStatutoryEntitlement(decision.entitlementType)}</strong></p>
            <p>{copy.body}</p>
          </div>
          {showSupportReference && <CustomerSupportReference value={decision.correlationId} />}

          {getAppliedStatutoryPaymentBasis(decision) && (
            <section aria-label="Parking Fee Calculation">
              <h3>Parking Fee Calculation</h3>
              <dl className="payable-breakdown">
                <div>
                  <dt>Original parking fee (VAT-inclusive)</dt>
                  <dd>{formatCurrencyAmount(decision.originalAmountMinorUnits, decision.currency)}</dd>
                </div>
                <div>
                  <dt>Original VAT component (12%)</dt>
                  <dd>{formatCurrencyAmount(decision.originalVatAmountMinorUnits, decision.currency)}</dd>
                </div>
                <div>
                  <dt>Original VAT-exclusive parking fee</dt>
                  <dd>{formatCurrencyAmount(decision.vatExclusiveBasisAmountMinorUnits, decision.currency)}</dd>
                </div>
                <div>
                  <dt>{formatLguBenefitLabel(decision.discountPercentageBasisPoints)}</dt>
                  <dd>{formatAdjustment(decision.statutoryDiscountAmountMinorUnits, decision.currency)}</dd>
                </div>
                {decision.ordinanceReference && <div><dt>Ordinance reference</dt><dd>{decision.ordinanceReference}</dd></div>}
                <div>
                  <dt>Final VATable sales</dt>
                  <dd>{formatCurrencyAmount(decision.finalVatableSalesMinorUnits, decision.currency)}</dd>
                </div>
                <div>
                  <dt>Final applicable VAT (12%)</dt>
                  <dd>{formatCurrencyAmount(decision.finalVatAmountMinorUnits, decision.currency)}</dd>
                </div>
                <div>
                  <dt>Total amount payable</dt>
                  <dd>{formatCurrencyAmount(decision.finalPayableAmountMinorUnits, decision.currency)}</dd>
                </div>
              </dl>
            </section>
          )}

          {zeroPayableCompletion && (
            <div
              ref={zeroPayableCompletionTargetRef}
              className="statutory-completion completion-navigation-target"
              aria-label="Statutory completion"
              tabIndex={-1}
            >
              <strong>{isTerminalStatutoryDecision(decision) && decision.exitAuthorization ? "Transaction complete" : "Full parking discount applied"}</strong>
              <p>Amount due: PHP 0.00. No payment required.</p>
              {decision.zeroPayableFiscalCompletion?.fiscalPrerequisiteSatisfied && decision.zeroPayableFiscalCompletion.fiscalDocumentNumber ? (
                <p>Sales Invoice issued. SI No: <strong>{decision.zeroPayableFiscalCompletion.fiscalDocumentNumber}</strong></p>
              ) : (
                <p>Completing your transaction... Sales Invoice and exit authorization are being prepared.</p>
              )}
              {isZeroPayableExitAuthorized(decision) &&
                decision.zeroPayableFiscalCompletion?.fiscalPrerequisiteSatisfied ? (
                  <div className="exit-instruction-panel is-ready">
                    <strong>Exit authorized</strong>
                    <p>Proceed to exit</p>
                    <p>Exit by {formatTime(decision.exitAuthorization?.expirationTimestamp)}</p>
                  </div>
                ) : isZeroPayableExitExpired(decision) ? (
                  <p>Exit authorization expired. Contact parking support before exiting.</p>
                ) : isZeroPayableExitConsumed(decision) ? (
                  <p>Exit authorization has already been used.</p>
                ) : isZeroPayableExitInvalidated(decision) ? (
                  <p>Exit authorization is no longer valid. Contact parking support before exiting.</p>
                ) : decision.zeroPayableFiscalCompletion?.fiscalPrerequisiteSatisfied ? (
                  <p>Exit authorization is being prepared.</p>
                ) : null}
            </div>
          )}

          {zeroPayableCompletion && parkingSummary && (
            <ZeroPayableReceiptAndExit decision={decision} parkingSummary={parkingSummary} />
          )}

          {state.isPolling && <p role="status">Checking statutory discount status automatically...</p>}
          {state.isApplying && <p role="status">Applying approved statutory discount...</p>}
          {distinctTransientMessage && !evidencePending && <p className="statutory-copy">{distinctTransientMessage}</p>}
          {pendingLifecycle?.classification === "FOUND" && pendingLifecycle.opaqueContinuationUrl && (
            <p className="statutory-copy">
              You may close this page and return using{" "}
              <a href={pendingLifecycle.opaqueContinuationUrl}>this continuation link</a>.
            </p>
          )}
          {state.error && <div className="form-error" role="alert">{state.error}</div>}
          {!readOnly && (
            <>
              <StatutoryEvidenceCapture
                statutoryDiscountDecisionCommandId={decision.statutoryDiscountDecisionCommandId}
                onReviewabilityChange={onEvidenceReviewabilityChange}
              />
              <div className="statutory-actions">
                {!state.isPolling && !state.isApplying && !isTerminalStatutoryDecision(decision) && (
                  <button type="button" className="secondary-button" onClick={onRefresh}>
                    Refresh status
                  </button>
                )}
              </div>
              {!(canPayRegularWhilePending && isPendingReviewStatutoryDecision(decision)) && (
                <p className="statutory-copy">
                  {getStatutoryDiscountPaymentAvailabilityCopy(decision)}
                </p>
              )}
            </>
          )}
        </div>
      )}
    </section>
  );
}

function RegularPaymentConfirmationDialog({
  state,
  amountLabel,
  confirmButtonRef,
  onCancel,
  onConfirm
}: {
  state: RegularPaymentConfirmationState;
  amountLabel: string;
  confirmButtonRef: RefObject<HTMLButtonElement | null>;
  onCancel: () => void;
  onConfirm: () => void;
}) {
  function handleKeyDown(event: KeyboardEvent<HTMLDivElement>) {
    if (event.key === "Escape" && !state.isRevalidating) {
      event.preventDefault();
      onCancel();
    }
  }

  return (
    <div className="dialog-backdrop" role="presentation" onKeyDown={handleKeyDown}>
      <section
        className="regular-payment-dialog"
        role="dialog"
        aria-modal="true"
        aria-labelledby="regular-payment-heading"
        aria-describedby="regular-payment-description"
      >
        <p className="eyebrow">Regular payment confirmation</p>
        <h2 id="regular-payment-heading">Proceed without the parking discount?</h2>
        <div id="regular-payment-description" className="dialog-copy">
          <p>
            The statutory parking discount has not been applied. If you continue now, this payment will use the current
            regular parking amount: <strong>{amountLabel}</strong>.
          </p>
          <p>Approval after payment will not automatically refund or retroactively adjust this transaction.</p>
          <p>You may keep waiting and check the review status again.</p>
        </div>
        {state.message && (
          <div className={state.requiresRenewedConfirmation ? "inline-status" : "form-error"} role={state.requiresRenewedConfirmation ? "status" : "alert"}>
            {state.message}
          </div>
        )}
        <div className="dialog-actions">
          <button
            type="button"
            className="primary-button"
            onClick={onConfirm}
            ref={confirmButtonRef}
            disabled={state.isRevalidating}
          >
            {state.isRevalidating ? "Checking regular amount..." : "Continue with regular payment"}
          </button>
          <button type="button" className="ghost-button" onClick={onCancel} disabled={state.isRevalidating}>
            Keep waiting
          </button>
        </div>
      </section>
    </div>
  );
}

function ConfirmedPaymentCompletion({
  summary,
  paymentAttemptId,
  correlationId
}: {
  summary: ParkingSessionResolveResponse;
  paymentAttemptId: string;
  correlationId?: string | null;
}) {
  const [completionSummary, setCompletionSummary] = useState(summary);
  const [receiptStatus, setReceiptStatus] = useState<ReceiptPresentationStatus>("idle");
  const [receipt, setReceipt] = useState<WebPayReceiptPresentationResponse | null>(null);
  const [receiptMessage, setReceiptMessage] = useState("");
  const [receiptCorrelationId, setReceiptCorrelationId] = useState("");
  const [isRefreshingCompletion, setIsRefreshingCompletion] = useState(false);
  const [completionRefreshMessage, setCompletionRefreshMessage] = useState("");
  const [exitAuthorizationExpiryRevision, setExitAuthorizationExpiryRevision] = useState(0);
  const receiptRequestGeneration = useRef(0);
  const completionRefreshGeneration = useRef(0);
  const normalizedPaymentAttemptId = paymentAttemptId.trim();
  const summaryPaymentAttemptId = "paymentAttemptId" in summary &&
    typeof summary.paymentAttemptId === "string"
    ? summary.paymentAttemptId
    : null;
  const hasMatchingAuthoritativePaymentIdentity = areSameCanonicalUuid(
    normalizedPaymentAttemptId,
    summaryPaymentAttemptId
  );
  const completionNavigationTargetRef = useCompletionSectionNavigation<HTMLHeadingElement>(
    hasMatchingAuthoritativePaymentIdentity ? `payment:${normalizedPaymentAttemptId}` : null
  );
  const completionIdentity = useMemo(() => ({
    paymentAttemptId,
    parkingSessionId: summary.parkingSessionId
  }), [paymentAttemptId]);

  async function loadReceipt(maxAttempts: number) {
    const generation = receiptRequestGeneration.current + 1;
    receiptRequestGeneration.current = generation;
    setReceiptStatus("checking");
    setReceipt(null);
    setReceiptMessage("");
    setReceiptCorrelationId("");

    for (let attempt = 1; attempt <= maxAttempts; attempt += 1) {
      try {
        const response = await retrieveReceiptPresentation(paymentAttemptId, correlationId ?? undefined);
        if (receiptRequestGeneration.current !== generation) {
          return;
        }

        setReceipt(response);
        setReceiptStatus("available");
        setReceiptCorrelationId(response.correlationId);
        return;
      } catch (apiError) {
        if (receiptRequestGeneration.current !== generation) {
          return;
        }

        if (apiError instanceof ReceiptPresentationError) {
          const presentationStatus = classifyReceiptPresentationError(apiError);
          setReceiptStatus(presentationStatus);
          setReceiptMessage(apiError.message);
          setReceiptCorrelationId(apiError.correlationId ?? correlationId ?? "");

          if (presentationStatus !== "pending" || !apiError.retryable || attempt === maxAttempts) {
            return;
          }
        } else {
          setReceiptStatus("presentation-unavailable");
          setReceiptMessage("Sales Invoice retrieval is temporarily unavailable. Please try again shortly.");
          setReceiptCorrelationId(correlationId ?? "");
          return;
        }

        await new Promise((resolve) => window.setTimeout(resolve, 750));
      }
    }
  }

  useEffect(() => {
    const matchesPaymentAttempt = !summaryPaymentAttemptId || areSameCanonicalUuid(
      completionIdentity.paymentAttemptId,
      summaryPaymentAttemptId,
    );
    const matchesParkingSession = !completionIdentity.parkingSessionId || areSameCanonicalUuid(
      completionIdentity.parkingSessionId,
      summary.parkingSessionId,
    );

    if (matchesPaymentAttempt && matchesParkingSession) {
      setCompletionSummary((current) => ({
        ...current,
        ...summary,
        paymentStatus: current.paymentStatus,
        paymentReference: current.paymentReference,
        paymentTime: current.paymentTime,
        exitInstruction: summary.exitInstruction ?? null,
        exitBy: summary.exitBy ?? null,
        exitAuthorizationStatus: summary.exitAuthorizationStatus ?? null,
        exitAuthorizationExpiresAt: summary.exitAuthorizationExpiresAt ?? null
      }));
    }
  }, [completionIdentity, summary]);

  useEffect(() => {
    setCompletionRefreshMessage("");
    void loadReceipt(3);
    return () => {
      receiptRequestGeneration.current += 1;
      completionRefreshGeneration.current += 1;
    };
  }, [completionIdentity, correlationId, paymentAttemptId]);

  const refreshReceipt = async () => {
    await loadReceipt(1);
  };

  const refreshCompletion = async () => {
    if (isRefreshingCompletion) {
      return;
    }

    const normalizedPaymentAttemptId = paymentAttemptId.trim();
    if (!normalizedPaymentAttemptId) {
      setCompletionRefreshMessage("Completion status cannot be refreshed without the recorded payment reference.");
      return;
    }

    const generation = completionRefreshGeneration.current + 1;
    completionRefreshGeneration.current = generation;
    setIsRefreshingCompletion(true);
    setCompletionRefreshMessage("");

    try {
      const refreshed = await retrievePaymentStatus(
        normalizedPaymentAttemptId,
        correlationId ?? completionSummary.correlationId,
      );
      if (completionRefreshGeneration.current !== generation) {
        return;
      }

      if (
        !areSameCanonicalUuid(normalizedPaymentAttemptId, refreshed.paymentAttemptId) ||
        (completionSummary.parkingSessionId &&
          !areSameCanonicalUuid(completionSummary.parkingSessionId, refreshed.parkingSessionId))
      ) {
        setCompletionRefreshMessage("Completion status could not be matched safely. Contact parking support using the reference shown below.");
        return;
      }

      if (!isPaidStatus(refreshed.paymentStatus)) {
        setCompletionRefreshMessage("Payment remains confirmed, but downstream completion status is temporarily unavailable.");
        return;
      }

      setCompletionSummary((current) => ({
        ...current,
        ...refreshed,
        paymentStatus: current.paymentStatus,
        paymentReference: current.paymentReference,
        paymentTime: current.paymentTime,
        exitInstruction: refreshed.exitInstruction ?? null,
        exitBy: refreshed.exitBy ?? null,
        exitAuthorizationStatus: refreshed.exitAuthorizationStatus ?? null,
        exitAuthorizationExpiresAt: refreshed.exitAuthorizationExpiresAt ?? null
      }));
      await loadReceipt(1);
    } catch {
      if (completionRefreshGeneration.current === generation) {
        setCompletionRefreshMessage("Completion status is temporarily unavailable. Payment remains confirmed.");
      }
    } finally {
      if (completionRefreshGeneration.current === generation) {
        setIsRefreshingCompletion(false);
      }
    }
  };

  const exitAuthorizationStatus = completionSummary.exitInstruction?.status ?? completionSummary.exitAuthorizationStatus;
  const exitAuthorizationExpiresAt =
    completionSummary.exitInstruction?.exitBy ??
    completionSummary.exitBy ??
    completionSummary.exitInstruction?.expiresAt ??
    completionSummary.exitAuthorizationExpiresAt;

  useEffect(() => {
    if (!hasIssuedExitAuthorizationStatus(exitAuthorizationStatus) || !exitAuthorizationExpiresAt) {
      return undefined;
    }

    const expiry = Date.parse(exitAuthorizationExpiresAt);
    const remainingMilliseconds = expiry - Date.now();
    if (!Number.isFinite(expiry) || remainingMilliseconds <= 0) {
      return undefined;
    }

    const maximumTimerDelay = 2_147_483_647;
    const timer = window.setTimeout(
      () => setExitAuthorizationExpiryRevision((revision) => revision + 1),
      Math.min(Math.ceil(remainingMilliseconds) + 1, maximumTimerDelay),
    );

    return () => window.clearTimeout(timer);
  }, [exitAuthorizationExpiresAt, exitAuthorizationExpiryRevision, exitAuthorizationStatus]);

  const exitAuthorizationAvailable = isExitAuthorizationAvailable(
    exitAuthorizationStatus,
    exitAuthorizationExpiresAt,
  );

  return (
    <>
      <PaymentStatusPanel
        summary={completionSummary}
        statusKind="confirmed"
        onRefreshCompletion={() => void refreshCompletion()}
        isRefreshingCompletion={isRefreshingCompletion}
        completionRefreshMessage={completionRefreshMessage}
        completionCorrelationId={correlationId ?? completionSummary.correlationId}
        completionNavigationTargetRef={completionNavigationTargetRef}
      />
      <SalesInvoicePresentationPanel
        receipt={receipt}
        status={receiptStatus}
        message={receiptMessage}
        correlationId={receiptCorrelationId}
        onRefresh={() => void refreshReceipt()}
        canRefresh
      />
      {exitAuthorizationAvailable && (
        <ExitQrCodePanel ticketReference={completionSummary.ticketReference ?? undefined} />
      )}
    </>
  );
}

function WebPayReturnPage({ mode }: { mode: ReturnPageMode }) {
  const [status, setStatus] = useState<"checking" | "loaded" | "error">("checking");
  const [summary, setSummary] = useState<ParkingSessionResolveResponse | null>(null);
  const [error, setError] = useState("");
  const paymentAttemptId = getQueryParam("paymentAttemptId");
  const returnCorrelationId = getQueryParam("correlationId");
  const isCancelled = mode === "cancelled";
  const paymentStatusKind = classifyPaymentStatus(summary?.paymentStatus, isCancelled);
  const isPaid = paymentStatusKind === "confirmed";
  async function refreshStatus() {
    if (!paymentAttemptId) {
      setStatus("error");
      setError("Payment reference is missing.");
      return;
    }

    setStatus("checking");
    setError("");

    try {
      const response = await retrievePaymentStatus(paymentAttemptId, returnCorrelationId ?? undefined);
      if (!areSameCanonicalUuid(paymentAttemptId, response.paymentAttemptId)) {
        setSummary(null);
        setStatus("error");
        setError("Payment status could not be matched safely. Please return to the original transaction or contact parking support.");
        return;
      }

      setSummary(response);
      setStatus("loaded");
    } catch (apiError) {
      setSummary(null);
      setStatus("error");
      setError(apiError instanceof Error ? apiError.message : "Payment status is unavailable. Please try again.");
    }
  }

  useEffect(() => {
    void refreshStatus();
  }, [paymentAttemptId, returnCorrelationId]);

  return (
    <main className="app-shell">
      <header className="brand-header">
        <img className="exitpass-logo" src="/assets/logo/exitpass-logo.svg" alt="ExitPass" />
        <ProductRuntimeIdentity />
        <div className="operator-brand">
          <span>Operated with</span>
          <img src="/assets/logo/proparking-logo.png" alt="Pro Parking" />
        </div>
      </header>

      <section className="return-panel" aria-live="polite">
        {!isPaid && <p className="eyebrow">{isCancelled ? "Payment cancelled" : "Payment return"}</p>}
        {!isPaid && <h1>{status === "checking" ? "Checking payment status" : "Payment status"}</h1>}

        {status === "checking" && <p role="status">Checking payment status</p>}

        {status === "error" && (
          <div className="form-error" role="alert">
            <img src="/assets/icons/error.svg" alt="" aria-hidden="true" />
            <span>{error}</span>
          </div>
        )}

        {status === "loaded" && summary && (
          <>
            {isPaid && paymentAttemptId ? (
              <ConfirmedPaymentCompletion
                summary={summary}
                paymentAttemptId={paymentAttemptId}
                correlationId={returnCorrelationId ?? summary.correlationId}
              />
            ) : (
              <PaymentStatusPanel
                summary={summary}
                statusKind={paymentStatusKind}
              />
            )}
          </>
        )}

        {!isPaid && (
          <div className="return-actions">
            <button type="button" className="primary-button status-button" onClick={() => void refreshStatus()}>
              Check Status
            </button>
          </div>
        )}
      </section>
    </main>
  );
}

function bindAppliedStatutoryPayableBasis(
  session: ParkingSessionResolveResponse | null,
  decision?: WebPayStatutoryDiscountDecisionResponse | null
): ParkingSessionResolveResponse | null {
  const applied = getAppliedStatutoryPaymentBasis(decision);
  if (!session || !decision || !applied ||
      decision.originalAmountMinorUnits === null || decision.originalAmountMinorUnits === undefined ||
      decision.statutoryDiscountAmountMinorUnits === null || decision.statutoryDiscountAmountMinorUnits === undefined) {
    return session;
  }

  const couponAdjustment = session.sessionSummary?.couponAdjustmentMinorUnits ?? session.couponAdjustmentMinorUnits ?? 0;
  const statutoryAdjustment = decision.statutoryDiscountAmountMinorUnits;
  const sessionSummary = session.sessionSummary
    ? {
        ...session.sessionSummary,
        amountMinorUnits: applied.amountMinorUnits,
        originalAmountMinorUnits: decision.originalAmountMinorUnits,
        statutoryAdjustmentMinorUnits: statutoryAdjustment,
        totalAdjustmentMinorUnits: couponAdjustment + statutoryAdjustment,
        statutoryStatus: "APPLIED",
        statutoryDiscountStatus: "APPLIED",
        statutoryDiscountValidationStatus: "APPROVED",
        currency: applied.currency
      }
    : session.sessionSummary;

  return {
    ...session,
    tariffSnapshotId: applied.tariffSnapshotId,
    amountMinorUnits: applied.amountMinorUnits,
    originalAmountMinorUnits: decision.originalAmountMinorUnits,
    statutoryAdjustmentMinorUnits: statutoryAdjustment,
    totalAdjustmentMinorUnits: couponAdjustment + statutoryAdjustment,
    statutoryStatus: "APPLIED",
    statutoryDiscountStatus: "APPLIED",
    statutoryDiscountValidationStatus: "APPROVED",
    currency: applied.currency,
    sessionSummary
  };
}

function PayableBasisPanel({ session }: { session: AuthoritativeParkingSessionResolveResponse }) {
  const originalAmount = session.originalAmountMinorUnits ?? session.totalFeeMinorUnits ?? session.amountMinorUnits;
  const couponAdjustment = session.couponAdjustmentMinorUnits ?? 0;
  const statutoryAdjustment = session.statutoryAdjustmentMinorUnits ?? 0;
  const totalAdjustment = session.totalAdjustmentMinorUnits ?? couponAdjustment + statutoryAdjustment;
  const statutoryStatus = getStatutoryDiscountDisplay(session);

  return (
    <section className="payable-basis-panel" aria-labelledby="payable-basis-heading">
      <div className="session-summary-header">
        <div>
          <p className="eyebrow">Fee summary</p>
          <h2 id="payable-basis-heading">Parking fee</h2>
        </div>
        <div className="amount-due">
          <span>Amount Due</span>
          <strong>{formatAmount(session.amountMinorUnits, session.currency)}</strong>
          <small>{session.currency}</small>
        </div>
      </div>

      <dl className="payable-breakdown">
        <div>
          <dt>Original parking fee</dt>
          <dd>{formatCurrencyAmount(originalAmount, session.currency)}</dd>
        </div>
        <div>
          <dt>Coupon discount</dt>
          <dd>{formatCurrencyAmount(couponAdjustment, session.currency)}</dd>
        </div>
        <div>
          <dt>Statutory benefit</dt>
          <dd>{formatCurrencyAmount(statutoryAdjustment, session.currency)}</dd>
        </div>
        <div>
          <dt>Total adjustments</dt>
          <dd>{formatCurrencyAmount(totalAdjustment, session.currency)}</dd>
        </div>
        <div>
          <dt>Amount due</dt>
          <dd>{formatCurrencyAmount(session.amountMinorUnits, session.currency)}</dd>
        </div>
      </dl>

      <div className="modifier-grid">
        <div className="modifier-card" aria-labelledby="coupon-basis-heading">
          <h3 id="coupon-basis-heading">Coupon</h3>
          <p className="modifier-message">
            {couponAdjustment > 0
              ? `Applied adjustment: ${formatAdjustment(couponAdjustment, session.currency)}`
              : "No approved coupon adjustment found."}
          </p>
        </div>

        <div className="modifier-card" aria-labelledby="statutory-basis-heading">
          <h3 id="statutory-basis-heading">Statutory discount</h3>
          <p className={statutoryStatus.isBlocking ? "modifier-message is-warning" : "modifier-message"}>
            {statutoryStatus.label}
          </p>
          {statutoryStatus.isBlocking && (
            <p className="modifier-instruction">
              Please ask the parking site operator to validate your Senior Citizen or PWD discount before payment.
            </p>
          )}
        </div>
      </div>
    </section>
  );
}

function InvoiceCustomerInformationPanel({
  value,
  showStatutoryId,
  readOnly,
  submitted,
  canonicalSubmitted,
  onChange
}: {
  value: InvoiceCustomerInformation;
  showStatutoryId: boolean;
  readOnly: boolean;
  submitted: boolean;
  canonicalSubmitted: boolean;
  onChange: (value: InvoiceCustomerInformation) => void;
}) {
  const update = (field: keyof InvoiceCustomerInformation, fieldValue: string) => {
    onChange({ ...value, [field]: fieldValue });
  };

  return (
    <section className="customer-information-panel" aria-labelledby="customer-information-heading">
      <div className="section-heading">
        <div>
          <p className="eyebrow">Sales Invoice</p>
          <h2 id="customer-information-heading">Customer Information</h2>
        </div>
        <span className="optional-badge">Optional</span>
      </div>
      <p id="customer-information-help" className="section-help">
        {canonicalSubmitted
          ? "Customer information already provided."
          : submitted
          ? "These details were submitted for your Sales Invoice."
          : readOnly
            ? "These details are retained for this WebPay transaction."
            : "Add these details only if you want them shown on your Sales Invoice."}
      </p>
      {!canonicalSubmitted && <div className="customer-information-grid" aria-describedby="customer-information-help">
        <label className="field">
          <span>Customer Name</span>
          <input
            name="customerName"
            value={value.customerName}
            maxLength={invoiceCustomerInformationLimits.customerName}
            autoComplete="name"
            readOnly={readOnly}
            onChange={(event) => update("customerName", event.target.value)}
          />
        </label>
        <label className="field field-wide">
          <span>Address</span>
          <input
            name="customerAddress"
            value={value.address}
            maxLength={invoiceCustomerInformationLimits.address}
            autoComplete="street-address"
            readOnly={readOnly}
            onChange={(event) => update("address", event.target.value)}
          />
        </label>
        <label className="field">
          <span>TIN</span>
          <input
            name="customerTin"
            value={value.tin}
            maxLength={invoiceCustomerInformationLimits.tin}
            autoComplete="off"
            inputMode="text"
            readOnly={readOnly}
            onChange={(event) => update("tin", event.target.value)}
          />
        </label>
        <label className="field">
          <span>Business Style / Business Name</span>
          <input
            name="businessStyle"
            value={value.businessStyle}
            maxLength={invoiceCustomerInformationLimits.businessStyle}
            autoComplete="organization"
            readOnly={readOnly}
            onChange={(event) => update("businessStyle", event.target.value)}
          />
        </label>
        {showStatutoryId && (
          <label className="field field-wide">
            <span>OSCA ID No. / PWD ID No.</span>
            <input
              name="statutoryIdNumber"
              value={value.statutoryIdNumber}
              maxLength={invoiceCustomerInformationLimits.statutoryIdNumber}
              autoComplete="off"
              readOnly={readOnly}
              onChange={(event) => update("statutoryIdNumber", event.target.value)}
            />
            <small>This field appears because an approved parking benefit is linked to this session.</small>
          </label>
        )}
      </div>}
    </section>
  );
}

function PaymentStatusPanel({
  summary,
  statusKind,
  onRefreshCompletion,
  isRefreshingCompletion = false,
  completionRefreshMessage = "",
  completionCorrelationId,
  completionNavigationTargetRef
}: {
  summary: ParkingSessionResolveResponse;
  statusKind: PaymentStatusKind;
  onRefreshCompletion?: () => void;
  isRefreshingCompletion?: boolean;
  completionRefreshMessage?: string;
  completionCorrelationId?: string | null;
  completionNavigationTargetRef?: RefObject<HTMLHeadingElement | null>;
}) {
  const [paymentReferenceCopyState, setPaymentReferenceCopyState] = useState<"idle" | "copied" | "failed">("idle");
  const paymentReferenceCopyResetTimer = useRef<number | null>(null);
  const paymentReference = summary.paymentReference?.trim() || "";

  useEffect(
    () => () => {
      if (paymentReferenceCopyResetTimer.current !== null) {
        window.clearTimeout(paymentReferenceCopyResetTimer.current);
      }
    },
    []
  );

  const copyPaymentReference = async () => {
    if (!paymentReference) {
      return;
    }

    try {
      if (!navigator.clipboard?.writeText) {
        throw new Error("Clipboard access is unavailable.");
      }

      await navigator.clipboard.writeText(paymentReference);
      setPaymentReferenceCopyState("copied");
    } catch {
      setPaymentReferenceCopyState("failed");
    }

    if (paymentReferenceCopyResetTimer.current !== null) {
      window.clearTimeout(paymentReferenceCopyResetTimer.current);
    }

    paymentReferenceCopyResetTimer.current = window.setTimeout(() => {
      setPaymentReferenceCopyState("idle");
      paymentReferenceCopyResetTimer.current = null;
    }, 1800);
  };

  if (statusKind === "confirmed") {
    return (
      <>
        <section className="payment-confirmation-panel" aria-labelledby="payment-confirmation-heading">
          <h2
            ref={completionNavigationTargetRef}
            id="payment-confirmation-heading"
            className="completion-navigation-target"
            tabIndex={completionNavigationTargetRef ? -1 : undefined}
          >
            Payment Confirmation
          </h2>
          <div className="payment-reference">
            <span>Payment reference number:</span>
            <div className="payment-reference-value">
              <strong>{paymentReference || "Unavailable"}</strong>
              <button
                type="button"
                className="copy-payment-reference"
                aria-label="Copy payment reference number"
                title="Copy payment reference number"
                disabled={!paymentReference}
                onClick={() => void copyPaymentReference()}
              >
                {paymentReferenceCopyState === "copied"
                  ? "Copied"
                  : paymentReferenceCopyState === "failed"
                    ? "Copy unavailable"
                    : "Copy"}
              </button>
            </div>
          </div>
        </section>
        <ExitInstructionPanel
          summary={summary}
          onRefresh={onRefreshCompletion}
          isRefreshing={isRefreshingCompletion}
          refreshMessage={completionRefreshMessage}
          correlationId={completionCorrelationId}
        />
      </>
    );
  }

  const copy = getPaymentStatusCopy(statusKind);
  return (
    <div className={`return-state is-${statusKind}`}>
      <img src={copy.image} alt="" aria-hidden="true" />
      <div>
        <h2>{copy.heading}</h2>
        <p>{copy.body}</p>
      </div>
    </div>
  );
}

function ZeroPayableReceiptAndExit({
  decision,
  parkingSummary
}: {
  decision: WebPayStatutoryDiscountDecisionResponse;
  parkingSummary: ParkingSessionResolveResponse;
}) {
  const [receipt, setReceipt] = useState<WebPayReceiptPresentationResponse | null>(null);
  const [status, setStatus] = useState<ReceiptPresentationStatus>("pending");
  const [message, setMessage] = useState("");
  const [refreshGeneration, setRefreshGeneration] = useState(0);
  const fiscal = decision.zeroPayableFiscalCompletion;
  const applicationId = decision.statutoryDiscountPayableBasisApplicationCommandId;
  const ready = Boolean(fiscal?.fiscalPrerequisiteSatisfied && fiscal.posServerFiscalDocumentId && fiscal.fiscalDocumentNumber && applicationId);

  useEffect(() => {
    if (!ready || !applicationId) {
      return;
    }

    let cancelled = false;
    let retryTimer: number | undefined;
    const read = async () => {
      setStatus("checking");
      try {
        const result = await retrieveStatutoryReceiptPresentation(
          applicationId, decision.statutoryDiscountDecisionCommandId, decision.parkingSessionId
        );
        if (!cancelled) {
          setReceipt(result);
          setStatus("available");
          setMessage("");
        }
      } catch (error) {
        if (cancelled) return;
        const retryable = error instanceof ReceiptPresentationError && error.retryable;
        setStatus(error instanceof ReceiptPresentationError
          ? classifyReceiptPresentationError(error)
          : "presentation-unavailable");
        setMessage(error instanceof Error ? error.message : "Sales Invoice is temporarily unavailable.");
        if (retryable) retryTimer = window.setTimeout(() => void read(), 3_000);
      }
    };
    void read();
    return () => {
      cancelled = true;
      if (retryTimer !== undefined) window.clearTimeout(retryTimer);
    };
  }, [ready, applicationId, decision.statutoryDiscountDecisionCommandId, decision.parkingSessionId, refreshGeneration]);

  return (
    <>
      {ready && <SalesInvoicePresentationPanel
        receipt={receipt}
        status={status}
        message={message}
        correlationId={decision.correlationId}
        onRefresh={() => setRefreshGeneration((current) => current + 1)}
        canRefresh={status === "issuance-failed" || status === "presentation-unavailable"}
      />}
      {isZeroPayableExitAuthorized(decision) &&
        fiscal?.fiscalPrerequisiteSatisfied &&
        <ExitQrCodePanel ticketReference={parkingSummary.ticketReference ?? undefined} />}
    </>
  );
}

function SalesInvoicePresentationPanel({
  receipt,
  status,
  message,
  correlationId,
  onRefresh,
  canRefresh
}: {
  receipt: Pick<WebPayReceiptPresentationResponse, "fiscalDocumentNumber" | "authoritativePresentation"> | null;
  status: ReceiptPresentationStatus;
  message: string;
  correlationId: string;
  onRefresh: () => void;
  canRefresh: boolean;
}) {
  const presentation = receipt?.authoritativePresentation?.presentation ?? null;
  const canonicalText = receipt?.authoritativePresentation?.canonicalText ?? "";
  const hasCanonicalText = canonicalText.trim().length > 0;
  const receiptElementRef = useRef<HTMLElement>(null);
  const receiptPreviewRef = useRef<HTMLDivElement>(null);
  const receiptPreviewStageRef = useRef<HTMLDivElement>(null);
  const [isDownloading, setIsDownloading] = useState(false);
  const [downloadError, setDownloadError] = useState("");

  useLayoutEffect(() => {
    const paper = receiptElementRef.current;
    const preview = receiptPreviewRef.current;
    const stage = receiptPreviewStageRef.current;
    if (!paper || !preview || !stage) return;
    let active = true;
    const updatePreview = () => {
      if (!active) return;
      fitSalesInvoiceCanonicalText(paper);
      const size = getComputedStyle(paper);
      const width = Number.parseFloat(size.width);
      const height = Number.parseFloat(size.height);
      const scale = Math.min(4 / 3, preview.clientWidth / width);
      paper.style.transform = `scale(${scale})`;
      stage.style.width = `${width * scale}px`;
      stage.style.height = `${height * scale}px`;
    };
    updatePreview();
    const observer = typeof ResizeObserver === "undefined" ? null : new ResizeObserver(updatePreview);
    observer?.observe(preview);
    observer?.observe(paper);
    void document.fonts?.ready.then(updatePreview);
    return () => { active = false; observer?.disconnect(); };
  }, [canonicalText, status]);

  return (
    <section className="sales-invoice-panel" aria-labelledby="sales-invoice-heading">
      <h2 id="sales-invoice-heading">{presentation?.documentTitle ?? "Sales Invoice"}</h2>

      {status === "checking" && <p role="status">Retrieving Sales Invoice</p>}

      {status === "pending" && (
        <div className="invoice-status is-pending" role="status">
          <strong>Sales Invoice processing is pending</strong>
          <span>{message || "The Sales Invoice is still being prepared."}</span>
          <CustomerSupportReference value={correlationId} compact />
        </div>
      )}

      {status === "issuance-failed" && (
        <div className="invoice-status is-error" role="alert">
          <strong>Sales Invoice issuance failed</strong>
          <span>{message || "Sales Invoice issuance failed. Please contact support."}</span>
          <CustomerSupportReference value={correlationId} compact />
        </div>
      )}

      {(status === "presentation-unavailable" || status === "error") && (
        <div className="invoice-status is-error" role="alert">
          <strong>Sales Invoice presentation unavailable</strong>
          <span>{message || "Sales Invoice retrieval is temporarily unavailable. Please try again shortly."}</span>
          <CustomerSupportReference value={correlationId} compact />
        </div>
      )}

      {status === "available" && receipt && !hasCanonicalText && (
        <div className="invoice-status is-error" role="alert">
          <strong>Sales Invoice presentation is unavailable</strong>
          <span>The POS-authoritative Sales Invoice text could not be verified.</span>
        </div>
      )}

      {status === "available" && receipt && hasCanonicalText && (
        <div className="sales-invoice-preview" ref={receiptPreviewRef}>
          <div className="sales-invoice-preview-stage" ref={receiptPreviewStageRef}>
          <article
            ref={receiptElementRef}
            className="thermal-receipt"
            data-paper-width="57mm"
            aria-label="Printable Sales Invoice"
          >
            <pre className="canonical-sales-invoice-text">{canonicalText}</pre>
          </article>
          </div>
        </div>
      )}

      {status !== "checking" && (
        <div className="invoice-actions">
          {status === "available" && receipt && hasCanonicalText && (
            <button
              type="button"
              className="primary-button"
              disabled={isDownloading}
              onClick={() => {
                if (!receiptElementRef.current) return;
                setIsDownloading(true);
                setDownloadError("");
                void downloadSalesInvoicePdf(receiptElementRef.current, receipt.fiscalDocumentNumber)
                  .catch(() => setDownloadError("Sales Invoice download is temporarily unavailable."))
                  .finally(() => setIsDownloading(false));
              }}
            >
              {isDownloading ? "Preparing Sales Invoice" : "Download Sales Invoice"}
            </button>
          )}
          {canRefresh && (
            <button type="button" className="secondary-button" onClick={onRefresh}>
              Retrieve Sales Invoice
            </button>
          )}
        </div>
      )}
      {downloadError && <p className="inline-error" role="alert">{downloadError}</p>}
    </section>
  );
}

function ExitQrCodePanel({ ticketReference }: { ticketReference?: string }) {
  const [qrDataUrl, setQrDataUrl] = useState("");

  useEffect(() => {
    let stale = false;
    const ticket = ticketReference?.trim();
    if (!ticket) {
      setQrDataUrl("");
      return () => { stale = true; };
    }

    void QRCode.toDataURL(ticket, { errorCorrectionLevel: "M", margin: 1, width: 320 })
      .then((dataUrl) => {
        if (!stale) setQrDataUrl(dataUrl);
      });
    return () => { stale = true; };
  }, [ticketReference]);

  const ticket = ticketReference?.trim();
  return (
    <section className="exit-qr-panel" aria-labelledby="exit-qr-heading" data-qr-source="ticket-reference">
      <h2 id="exit-qr-heading">Exit QR Code</h2>
      {qrDataUrl && <img src={qrDataUrl} alt="Exit QR Code" />}
      <p>Present this QR code to the scanner at the exit validator.</p>
      <button
        type="button"
        className="secondary-button"
        disabled={!qrDataUrl || !ticket}
        onClick={() => {
          if (qrDataUrl && ticket) downloadDataUrl(qrDataUrl, `ExitPass-Ticket-${safeFileName(ticket)}.png`);
        }}
      >
        Download Exit QR Code
      </button>
    </section>
  );
}

function fitSalesInvoiceCanonicalText(receiptElement: HTMLElement): void {
  const text = receiptElement.querySelector<HTMLElement>(".canonical-sales-invoice-text");
  const view = receiptElement.ownerDocument.defaultView;
  if (!text || !view) return;
  text.style.removeProperty("font-size");
  const paperStyle = view.getComputedStyle(receiptElement);
  const textStyle = view.getComputedStyle(text);
  const available = Number.parseFloat(paperStyle.width)
    - Number.parseFloat(paperStyle.paddingLeft) - Number.parseFloat(paperStyle.paddingRight);
  const required = Number.parseFloat(textStyle.width);
  if (required > available && available > 0) {
    text.style.fontSize = `${Number.parseFloat(textStyle.fontSize) * (available - 0.1) / required}px`;
  }
}

async function downloadSalesInvoicePdf(receiptElement: HTMLElement, fiscalDocumentNumber?: string | null): Promise<void> {
  const [{ default: html2canvas }, { jsPDF }] = await Promise.all([
    import("html2canvas"),
    import("jspdf")
  ]);
  const canvas = await html2canvas(receiptElement, {
    backgroundColor: "#ffffff",
    logging: false,
    scale: 2,
    useCORS: true,
    windowWidth: 1024,
    onclone: (clonedDocument, paper) => {
      clonedDocument.body.appendChild(paper);
      paper.dataset.siPdfCapture = "true";
      Object.assign(paper.style, {
        position: "absolute", left: "0", top: "0", width: "57mm", maxWidth: "none",
        margin: "0", transform: "none", outline: "none"
      });
      fitSalesInvoiceCanonicalText(paper);
    }
  });
  const widthMm = 57;
  const heightMm = Math.max(1, (canvas.height * widthMm) / canvas.width);
  const pdf = new jsPDF({
    orientation: heightMm >= widthMm ? "portrait" : "landscape",
    unit: "mm",
    format: [widthMm, heightMm],
    compress: true
  });
  pdf.addImage(canvas.toDataURL("image/png"), "PNG", 0, 0, widthMm, heightMm, undefined, "FAST");
  pdf.save(`${safeFileName(fiscalDocumentNumber?.trim() || "Sales-Invoice")}.pdf`);
}

function downloadDataUrl(dataUrl: string, filename: string): void {
  const link = document.createElement("a");
  link.href = dataUrl;
  link.download = filename;
  document.body.appendChild(link);
  link.click();
  link.remove();
}

function safeFileName(value: string): string {
  return value.replace(/[<>:"/\\|?*\u0000-\u001f]/g, "-").replace(/\s+/g, "-");
}

function ExitInstructionPanel({
  summary,
  onRefresh,
  isRefreshing = false,
  refreshMessage = "",
  correlationId
}: {
  summary: ParkingSessionResolveResponse;
  onRefresh?: () => void;
  isRefreshing?: boolean;
  refreshMessage?: string;
  correlationId?: string | null;
}) {
  const instruction = summary.exitInstruction;
  const authorizationStatus = instruction?.status ?? summary.exitAuthorizationStatus;
  const exitBy = instruction?.exitBy ?? summary.exitBy ?? instruction?.expiresAt ?? summary.exitAuthorizationExpiresAt;
  const hasExitAuthorization = isExitAuthorizationAvailable(authorizationStatus, exitBy);
  const exitAuthorizationExpired = isExitAuthorizationExpired(authorizationStatus, exitBy);
  const manualExitRequired = authorizationStatus === "MANUAL_EXIT_REQUIRED";

  return (
    <section className={hasExitAuthorization ? "exit-instruction-panel is-ready" : "exit-instruction-panel"} aria-labelledby="exit-instruction-heading">
      <h2 id="exit-instruction-heading">Exit Instruction</h2>
      {hasExitAuthorization ? (
        <>
          <strong>Proceed to exit</strong>
          {exitBy && <p className="exit-deadline">Exit by {formatTime(exitBy)}</p>}
          <p>Additional parking charges will apply if you do not exit by the expiry time.</p>
          <p>Do not close this page until you have exited the parking lot.</p>
        </>
      ) : exitAuthorizationExpired ? (
        <>
          <strong>Exit authorization expired</strong>
          <p>Do not proceed to exit. Refresh completion status or contact parking support for assistance.</p>
          {refreshMessage && <p className="inline-error" role="alert">{refreshMessage}</p>}
          {onRefresh && (
            <button
              type="button"
              className="secondary-button"
              disabled={isRefreshing}
              onClick={onRefresh}
            >
              {isRefreshing ? "Refreshing completion status..." : "Refresh completion status"}
            </button>
          )}
          <CustomerSupportReference value={correlationId ?? summary.correlationId} compact />
        </>
      ) : manualExitRequired ? (
        <>
          <strong>Payment complete</strong>
          <p>Keep your Sales Invoice available and follow the parking site's exit instructions.</p>
        </>
      ) : (
        <>
          <strong>Exit authorization is being prepared</strong>
          <p>Please try again shortly.</p>
          <p>Do not proceed to exit until authorization becomes available.</p>
          {refreshMessage && <p className="inline-error" role="alert">{refreshMessage}</p>}
          {onRefresh && (
            <button type="button" className="secondary-button" disabled={isRefreshing} onClick={onRefresh}>
              {isRefreshing ? "Refreshing completion status..." : "Refresh completion status"}
            </button>
          )}
          <CustomerSupportReference value={correlationId ?? summary.correlationId} compact />
        </>
      )}
    </section>
  );
}

function ParkingSessionSummaryPanel({ result }: { result: ParkingSessionResolveResponse }) {
  const summary: ParkingSessionSummary = {
    ...result.sessionSummary,
    siteGroupName: result.sessionSummary?.siteGroupName ?? result.siteGroupName,
    siteName: result.sessionSummary?.siteName ?? result.siteName,
    ticketReference: result.sessionSummary?.ticketReference ?? result.ticketReference,
    plateNumber: result.sessionSummary?.plateNumber ?? result.plateNumber,
    entryTime: result.sessionSummary?.entryTime ?? result.entryTime,
    exitTime: result.sessionSummary?.exitTime ?? result.exitTime,
    currentFeeCalculationTime: result.sessionSummary?.currentFeeCalculationTime ?? result.currentFeeCalculationTime,
    durationParked: result.sessionSummary?.durationParked ?? result.durationParked,
    tariffName: result.sessionSummary?.tariffName ?? result.tariffName,
    totalFeeMinorUnits: result.sessionSummary?.totalFeeMinorUnits ?? result.totalFeeMinorUnits ?? result.amountMinorUnits,
    amountMinorUnits: result.sessionSummary?.amountMinorUnits ?? result.amountMinorUnits,
    originalAmountMinorUnits: result.sessionSummary?.originalAmountMinorUnits ?? result.originalAmountMinorUnits ?? result.totalFeeMinorUnits ?? result.amountMinorUnits,
    couponAdjustmentMinorUnits: result.sessionSummary?.couponAdjustmentMinorUnits ?? result.couponAdjustmentMinorUnits,
    statutoryAdjustmentMinorUnits: result.sessionSummary?.statutoryAdjustmentMinorUnits ?? result.statutoryAdjustmentMinorUnits,
    totalAdjustmentMinorUnits: result.sessionSummary?.totalAdjustmentMinorUnits ?? result.totalAdjustmentMinorUnits,
    couponStatus: result.sessionSummary?.couponStatus ?? result.couponStatus,
    statutoryStatus: result.sessionSummary?.statutoryStatus ?? result.statutoryStatus,
    statutoryDiscountStatus: result.sessionSummary?.statutoryDiscountStatus ?? result.statutoryDiscountStatus,
    statutoryDiscountValidationStatus: result.sessionSummary?.statutoryDiscountValidationStatus ?? result.statutoryDiscountValidationStatus,
    currency: result.sessionSummary?.currency ?? result.currency,
    sessionStatus: result.sessionSummary?.sessionStatus ?? result.parkingStatus,
    parkingStatus: result.sessionSummary?.parkingStatus ?? result.parkingStatus,
    paymentStatus: result.sessionSummary?.paymentStatus ?? result.paymentStatus,
    feeValidUntil: result.sessionSummary?.feeValidUntil ?? result.feeValidUntil ?? result.tariffExpiresAt,
    tariffExpiresAt: result.sessionSummary?.tariffExpiresAt ?? result.tariffExpiresAt
  };
  const siteName = getParkerFacingSiteName(summary.siteName);

  const rows = [
    ["Ticket", displayValue(summary.ticketReference)],
    ["Plate", displayValue(summary.plateNumber)],
    ["Vehicle Type", displayValue(result.vehicleTypeCode)],
    ["Entry Time", displayValue(formatDateTime(summary.entryTime))],
    ["Duration", displayValue(summary.durationParked ?? formatDuration(summary.entryTime, summary.currentFeeCalculationTime))],
    ["Fee Valid Until", displayValue(formatDateTime(summary.feeValidUntil ?? summary.tariffExpiresAt))]
  ];

  return (
    <section className="session-summary" aria-labelledby="session-summary-heading">
      <div className="session-summary-header">
        <div>
          <p className="eyebrow">Parking Session Summary</p>
          <h2 id="session-summary-heading">{siteName}</h2>
        </div>
      </div>
      <dl>
        {rows.map(([label, value]) => (
          <div key={label}>
            <dt>{label}</dt>
            <dd>{value}</dd>
          </div>
        ))}
      </dl>
    </section>
  );
}

function hasAuthoritativePayableBasis(
  session?: ParkingSessionResolveResponse | null
): session is AuthoritativeParkingSessionResolveResponse {
  return Boolean(
    session &&
    session.payableBasisAvailable !== false &&
    (session.degraded !== true ||
      (session.sessionSource === "VENDOR_SESSION_PROJECTION" &&
        session.tariffSource === "EXITPASS_CONTINUITY" &&
        session.manualExitRequired === true)) &&
    session.parkingSessionId &&
    session.tariffSnapshotId &&
    typeof session.amountMinorUnits === "number" &&
    session.amountMinorUnits >= 0 &&
    session.currency?.trim()
  );
}

function toParkingSessionResolveResponse(result: PaymentIntentResponse): ParkingSessionResolveResponse {
  return {
    parkingSessionId: result.parkingSessionId,
    tariffSnapshotId: result.tariffSnapshotId,
    siteGroupId: result.siteGroupId,
    siteId: result.siteId,
    vendorSystemId: result.vendorSystemId,
    siteGroupName: result.siteGroupName,
    amountMinorUnits: result.amountMinorUnits,
    originalAmountMinorUnits: result.totalFeeMinorUnits ?? result.amountMinorUnits,
    couponAdjustmentMinorUnits: result.sessionSummary?.couponAdjustmentMinorUnits ?? result.couponAdjustmentMinorUnits ?? 0,
    statutoryAdjustmentMinorUnits: result.sessionSummary?.statutoryAdjustmentMinorUnits ?? result.statutoryAdjustmentMinorUnits ?? 0,
    totalAdjustmentMinorUnits: result.sessionSummary?.totalAdjustmentMinorUnits ?? result.totalAdjustmentMinorUnits ?? 0,
    couponStatus: result.sessionSummary?.couponStatus ?? result.couponStatus,
    statutoryStatus: result.sessionSummary?.statutoryStatus ?? result.statutoryStatus,
    statutoryDiscountStatus: result.sessionSummary?.statutoryDiscountStatus ?? result.statutoryDiscountStatus,
    statutoryDiscountValidationStatus: result.sessionSummary?.statutoryDiscountValidationStatus ?? result.statutoryDiscountValidationStatus,
    currency: result.currency,
    correlationId: result.correlationId,
    siteName: result.siteName,
    ticketReference: result.ticketReference,
    plateNumber: result.plateNumber,
    entryTime: result.entryTime,
    exitTime: result.exitTime,
    currentFeeCalculationTime: result.currentFeeCalculationTime,
    durationParked: result.durationParked,
    tariffName: result.tariffName,
    totalFeeMinorUnits: result.totalFeeMinorUnits,
    paymentStatus: result.paymentStatus ?? result.status,
    parkingStatus: result.parkingStatus,
    feeValidUntil: result.feeValidUntil,
    tariffExpiresAt: result.tariffExpiresAt,
    sessionSummary: result.sessionSummary
  };
}

function canSubmitApplicationIntent(decision: WebPayStatutoryDiscountDecisionResponse): boolean {
  const decisionCommandStatus = decision.decisionCommandStatus.toUpperCase();
  const decisionResult = decision.decisionResultStatus?.toUpperCase() ?? "";
  const readinessStatus = decision.payableBasisReadinessStatus.toUpperCase();
  const readinessAction = decision.payableBasisReadinessAction?.toUpperCase() ?? "";
  return !decision.payableBasisReady &&
    decisionCommandStatus === "COMPLETED" &&
    decisionResult === "APPROVED" &&
    readinessStatus === "DECISION_APPROVED_APPLICATION_NOT_REQUESTED" &&
    readinessAction === "SUBMIT_APPLICATION_INTENT";
}

function getAppliedStatutoryPaymentBasis(
  decision?: WebPayStatutoryDiscountDecisionResponse | null
): AppliedStatutoryPaymentBasis | null {
  if (!decision) {
    return null;
  }

  const decisionResult = decision.decisionResultStatus?.toUpperCase() ?? "";
  const applicationStatus = decision.applicationCommandStatus.toUpperCase();
  const appliedTariffSnapshotId = decision.appliedTariffSnapshotId?.trim();
  const currency = decision.currency?.trim();
  const applicationCommandId = decision.statutoryDiscountPayableBasisApplicationCommandId?.trim();

  if (
    decisionResult !== "APPROVED" ||
    applicationStatus !== "APPLIED" ||
    !decision.payableBasisReady ||
    !appliedTariffSnapshotId ||
    decision.finalPayableAmountMinorUnits === null ||
    decision.finalPayableAmountMinorUnits === undefined ||
    !Number.isFinite(decision.finalPayableAmountMinorUnits) ||
    !currency ||
    !applicationCommandId ||
    !decision.statutoryDiscountDecisionCommandId.trim()
  ) {
    return null;
  }

  return {
    tariffSnapshotId: appliedTariffSnapshotId,
    amountMinorUnits: decision.finalPayableAmountMinorUnits,
    currency: currency.toUpperCase(),
    statutoryDiscountDecisionCommandId: decision.statutoryDiscountDecisionCommandId.trim(),
    statutoryDiscountPayableBasisApplicationCommandId: applicationCommandId
  };
}

function isZeroPayableStatutoryDecision(
  decision?: WebPayStatutoryDiscountDecisionResponse | null
): boolean {
  return getAppliedStatutoryPaymentBasis(decision)?.amountMinorUnits === 0;
}

function isPendingReviewStatutoryDecision(decision: WebPayStatutoryDiscountDecisionResponse): boolean {
  const readinessStatus = decision.payableBasisReadinessStatus.toUpperCase();
  const decisionCommandStatus = decision.decisionCommandStatus.toUpperCase();
  const decisionResult = decision.decisionResultStatus?.toUpperCase() ?? "";
  const overall = decision.overallResultClassification.toUpperCase();
  const recovery = decision.recoveryClassification.toUpperCase();

  return !decision.payableBasisReady &&
    !isTerminalStatutoryDecision(decision) &&
    (readinessStatus === "AWAITING_REVIEW" ||
      decisionCommandStatus === "AWAITING_REVIEW" ||
      decisionResult === "NOT_DECIDED" ||
      overall === "PENDING_REVIEW" ||
      recovery === "PENDING_REVIEW" ||
      recovery === "PENDING");
}

function isRejectedStatutoryDecision(decision: WebPayStatutoryDiscountDecisionResponse): boolean {
  const readinessStatus = decision.payableBasisReadinessStatus.toUpperCase();
  const decisionResult = decision.decisionResultStatus?.toUpperCase() ?? "";
  return readinessStatus === "DECISION_REJECTED" || decisionResult === "REJECTED";
}

function getStatutoryDiscountPaymentAvailabilityCopy(decision: WebPayStatutoryDiscountDecisionResponse): string {
  if (isZeroPayableStatutoryDecision(decision)) {
    return "The approved parking discount reduced the amount due to PHP 0.00. No payment is required.";
  }

  if (getAppliedStatutoryPaymentBasis(decision)) {
    return "Your approved statutory discount is included in the amount due.";
  }

  if (isPendingReviewStatutoryDecision(decision)) {
    return "The parking discount is not applied while review is pending. You may keep waiting or explicitly choose to pay the regular amount.";
  }

  return "Payment with the statutory discount is not ready yet. Check the request status before continuing.";
}

function getDistinctStatutoryMessage(message: string, canonicalBody?: string): string {
  const candidate = message.trim();
  if (!candidate) return "";
  const normalize = (value: string) => value.replace(/\s+/g, " ").trim().toLocaleLowerCase();
  return canonicalBody && normalize(candidate) === normalize(canonicalBody) ? "" : candidate;
}

function getCoveredStatutoryEntitlementTypes(
  availability: WebPayStatutoryDiscountAvailabilityResponse | null
): StatutoryDiscountEntitlementType[] {
  if (!availability ||
      !availability.statutoryParkingBenefitAvailable ||
      availability.availabilityStatus.toUpperCase() !== "AVAILABLE") {
    return [];
  }

  return availability.coveredEntitlementTypes.filter(
    (entitlement): entitlement is StatutoryDiscountEntitlementType => entitlement === "SENIOR_CITIZEN" || entitlement === "PWD"
  );
}

function statutoryAvailabilityRequiresEvidence(
  availability: WebPayStatutoryDiscountAvailabilityResponse | null
): boolean {
  return Boolean(
    availability?.requiredEvidenceTypes.some(
      (requirement) => requirement.requirementStatus.trim().toUpperCase() === "REQUIRED"
    )
  );
}

function getStatutoryAvailabilityCopy(
  state: StatutoryDiscountAvailabilityUiState
): { heading: string; body: string; tone: "pending" | "success" | "warning" | "error" } | null {
  if (state.isLoading) {
    return {
      heading: "Checking parking discount availability",
      body: "Checking whether this parking session has an active covered Senior Citizen or PWD parking discount.",
      tone: "pending"
    };
  }

  if (state.error) {
    return {
      heading: "Parking discount availability unavailable",
      body: state.error,
      tone: "warning"
    };
  }

  const availability = state.availability;
  if (!availability) {
    return null;
  }

  const covered = getCoveredStatutoryEntitlementTypes(availability);
  if (covered.length > 0) {
    const label = covered.length === 2
      ? "Senior Citizen and PWD"
      : covered[0] === "SENIOR_CITIZEN" ? "Senior Citizen" : "PWD";
    return {
      heading: "Parking discount request available",
      body: `${label} parking discount requests may be submitted for review for this parking session.`,
      tone: "success"
    };
  }

  return {
    heading: "Parking discount request not available",
    body: "Parking discount requests are not available for this parking session. You may continue with the regular parking amount.",
    tone: "warning"
  };
}

function getStatutoryPendingLifecycleRediscoveryMessage(
  rediscovery: WebPayStatutoryDiscountPendingLifecycleRediscoveryResponse
): string {
  switch (rediscovery.classification.toUpperCase()) {
    case "AMBIGUOUS_SESSION":
      return "A prior statutory discount request could not be safely matched to one parking session. Use the ticket reference or ask for assistance.";
    case "SOURCE_UNAVAILABLE":
    case "UNEXPECTED_FAILURE":
      return "Existing statutory discount request recovery is temporarily unavailable. You may try again shortly.";
    case "MALFORMED_AUTHORITATIVE_STATE":
      return "An existing statutory discount request could not be safely restored. Automatic recovery will retry when the session is resolved; ask for assistance if it continues.";
    case "ACCESS_DENIED":
      return "Parking-privilege request recovery is temporarily unavailable. Please try again later or ask a parking attendant for assistance.";
    default:
      return "Existing statutory discount request recovery is temporarily unavailable. Please try again shortly.";
  }
}

function getStatutoryRecoveryStageFromDecision(decision: WebPayStatutoryDiscountDecisionResponse): StatutoryRecoveryStage {
  if (getAppliedStatutoryPaymentBasis(decision)) {
    return "PAYABLE_READY";
  }

  if (isTerminalStatutoryDecision(decision)) {
    return "TERMINAL";
  }

  if (canSubmitApplicationIntent(decision)) {
    return "APPLICATION_PROCESSING";
  }

  const readinessStatus = decision.payableBasisReadinessStatus.toUpperCase();
  const applicationStatus = decision.applicationCommandStatus.toUpperCase();
  if (readinessStatus === "APPLICATION_PROCESSING" || applicationStatus === "PROCESSING") {
    return "APPLICATION_PROCESSING";
  }

  return "DECISION_PENDING";
}

function getStatutoryRecoveryStageAfterDecisionRead(
  decision: WebPayStatutoryDiscountDecisionResponse,
  currentRecovery: WebPayStatutoryRecoveryRecord | null
): StatutoryRecoveryStage {
  if (
    currentRecovery?.parkingSessionId === decision.parkingSessionId &&
    currentRecovery.stage === "PAYMENT_SUBMITTING"
  ) {
    return "PAYMENT_SUBMITTING";
  }

  return getStatutoryRecoveryStageFromDecision(decision);
}

function normalizeEntitlementType(value: string | null | undefined, fallback: StatutoryDiscountEntitlementType = "SENIOR_CITIZEN"): StatutoryDiscountEntitlementType {
  return value === "PWD" || value === "SENIOR_CITIZEN" ? value : fallback;
}

function getInitialRecoveryMessage(load: { record: WebPayStatutoryRecoveryRecord | null; cleared: boolean; unavailable: boolean; reason?: string }): string {
  if (load.unavailable) {
    return "Durable statutory discount recovery is unavailable in this browser. This page remains safe, but refresh recovery may not work.";
  }

  if (load.cleared) {
    return "Expired saved page details were cleared. The latest request status will be checked before payment.";
  }

  if (load.record) {
    return getCrossTabRecoveryMessage(load.record);
  }

  return "";
}

function getCrossTabRecoveryMessage(record: WebPayStatutoryRecoveryRecord): string {
  switch (record.stage) {
    case "DECISION_SUBMITTING":
      return "Another page may be submitting this statutory discount request. Wait while the server status is checked automatically.";
    case "APPLICATION_SUBMITTING":
      return "Another page may be applying the approved statutory discount. Its status will be checked automatically.";
    case "PAYMENT_SUBMITTING":
      return "Another page may be starting this payment. Wait before trying again.";
    case "PAYMENT_HANDOFF":
      return "Payment was already started for this request. Continue the existing payment or return to its status page.";
    case "PAYABLE_READY":
      return "Your approved discount is ready. The latest amount will be checked before payment is enabled.";
    default:
      return "A saved statutory discount request was found. Its latest status will be restored.";
  }
}

function getStatutoryDiscountPaymentBlockMessage(decision: WebPayStatutoryDiscountDecisionResponse): string {
  if (decision.payableBasisReady) {
    if (isZeroPayableStatutoryDecision(decision)) {
      return "No payment is required for this approved parking discount.";
    }

    return getAppliedStatutoryPaymentBasis(decision)
      ? "Payment is available with the approved statutory discount."
      : "The approved amount is temporarily incomplete. Refresh the status before payment.";
  }

  return getStatutoryDiscountStatusCopy(decision).body;
}

function getStatutoryDiscountStatusCopy(decision: WebPayStatutoryDiscountDecisionResponse): { heading: string; body: string; tone: "pending" | "success" | "warning" | "error" } {
  const readinessStatus = decision.payableBasisReadinessStatus.toUpperCase();
  const readinessAction = decision.payableBasisReadinessAction?.toUpperCase() ?? "";
  const decisionStatus = decision.decisionResultStatus?.toUpperCase() ?? "";
  const applicationStatus = decision.applicationCommandStatus.toUpperCase();

  if (isZeroPayableStatutoryDecision(decision)) {
    const fiscalState = (decision.zeroPayableFiscalCompletion?.fiscalIssuanceState ?? "").toUpperCase().replaceAll("_", "");
    if (["FISCALISSUANCECONFLICT", "FISCALISSUANCEFAILEDREQUEST", "FISCALISSUANCEEXCEPTIONRELEASED"].includes(fiscalState)) {
      return {
        heading: "Transaction completion unavailable",
        body: "The Sales Invoice could not be completed. Please contact parking support with the request reference.",
        tone: "error"
      };
    }
    const fiscalDocumentNumber = decision.zeroPayableFiscalCompletion?.fiscalDocumentNumber?.trim();
    return {
      heading: "Full parking discount applied",
      body: fiscalDocumentNumber
        ? "The amount due is PHP 0.00. No payment is required, and the Digital Sales Invoice is available."
        : "The amount due is PHP 0.00. No payment is required; required transaction completion is in progress.",
      tone: "success"
    };
  }

  if (decision.payableBasisReady && decision.appliedTariffSnapshotId && decision.finalPayableAmountMinorUnits !== null && decision.finalPayableAmountMinorUnits !== undefined && decision.currency) {
    return {
      heading: "Statutory discount applied",
      body: "Your approved statutory discount is included in the amount due. Continue when you are ready to pay.",
      tone: "success"
    };
  }

  if (decision.payableBasisReady) {
    return {
      heading: "Approved amount not ready",
      body: "The approved amount is temporarily incomplete. Refresh the status before payment.",
      tone: "warning"
    };
  }

  if (readinessStatus === "DECISION_REJECTED" || decisionStatus === "REJECTED") {
    return {
      heading: "Entitlement not approved",
      body: "The statutory discount request was not approved. No discounted payable amount is available.",
      tone: "error"
    };
  }

  if (readinessStatus === "DECISION_APPROVED_APPLICATION_NOT_REQUESTED" || readinessAction === "SUBMIT_APPLICATION_INTENT") {
    return {
      heading: "Entitlement approved",
      body: "Central PMS is applying the approved parking discount. This page will update automatically.",
      tone: "pending"
    };
  }

  if (decision.retryable && readinessAction === "WAIT_THEN_RETRY_ORIGINAL_IDEMPOTENCY_KEY") {
    return {
      heading: "Discount application temporarily unavailable",
      body: "The approved discount could not be applied yet. Try again after a short wait.",
      tone: "warning"
    };
  }

  if (readinessStatus.includes("CONFLICT") || (decision.safeErrorCode?.toUpperCase() ?? "").includes("SEMANTIC_CONFLICT")) {
    return {
      heading: "Statutory discount conflict",
      body: "The approved discount could not be applied because the request details no longer match. Please ask for assistance.",
      tone: "error"
    };
  }

  if (readinessStatus === "APPLICATION_PROCESSING" || applicationStatus === "PROCESSING") {
    return {
      heading: "Discount application processing",
      body: "The approved statutory discount is still being applied.",
      tone: "pending"
    };
  }

  if (readinessAction === "DO_NOT_RETRY" || decision.overallResultClassification.toUpperCase().includes("TERMINAL")) {
    return {
      heading: "Statutory discount unavailable",
      body: "Statutory discount processing could not be completed. Please ask for assistance.",
      tone: "error"
    };
  }

  if (
    readinessStatus === "AWAITING_REVIEW" ||
    decision.decisionCommandStatus.toUpperCase() === "AWAITING_REVIEW" ||
    decision.overallResultClassification.toUpperCase() === "PENDING_REVIEW" ||
    decision.recoveryClassification.toUpperCase() === "PENDING_REVIEW"
  ) {
    return {
      heading: "Awaiting review",
      body: "Your Senior Citizen or PWD parking discount request was received and is awaiting review. Payment remains unavailable until review and payable-basis application are complete.",
      tone: "pending"
    };
  }

  if (decision.retryable || readinessAction.includes("RETRY")) {
    return {
      heading: "Status temporarily unavailable",
      body: "Statutory discount status is temporarily unavailable. Automatic status checks will continue.",
      tone: "warning"
    };
  }

  return {
    heading: "Awaiting review",
    body: "Your Senior Citizen or PWD parking discount request was received and is awaiting review. Payment remains unavailable until review and payable-basis application are complete.",
    tone: "pending"
  };
}

function isStatutoryValidationPending(session?: ParkingSessionResolveResponse | null): boolean {
  return getNormalizedStatutoryStatus(session) === "PENDING";
}

function formatStatutoryEntitlement(entitlementType?: string | null): string {
  return entitlementType?.toUpperCase() === "PWD" ? "PWD" : "Senior Citizen";
}

function getStatutoryDiscountDisplay(session: ParkingSessionResolveResponse): { label: string; isBlocking: boolean } {
  switch (getNormalizedStatutoryStatus(session)) {
    case "PENDING":
      return { label: "Pending operator validation.", isBlocking: true };
    case "APPROVED":
      return { label: "Approved.", isBlocking: false };
    case "REJECTED":
      return { label: "Rejected.", isBlocking: false };
    case "EXPIRED":
      return { label: "Expired.", isBlocking: false };
    default:
      return { label: "No approved statutory discount found.", isBlocking: false };
  }
}

function firstNonBlank(...values: Array<string | null | undefined>): string | undefined {
  return values.find((value) => typeof value === "string" && value.trim().length > 0)?.trim();
}

function getNormalizedStatutoryStatus(session?: ParkingSessionResolveResponse | null): "NONE" | "PENDING" | "APPROVED" | "REJECTED" | "EXPIRED" {
  const status = firstNonBlank(
    session?.statutoryDiscountStatus,
    session?.statutoryDiscountValidationStatus,
    session?.statutoryStatus
  )?.toUpperCase();

  switch (status) {
    case "APPROVED":
    case "APPROVED_OPERATOR_VALIDATION":
      return "APPROVED";
    case "PENDING":
    case "PENDING_REVIEW":
    case "PENDING_OPERATOR_REVIEW":
    case "PENDING_OPERATOR_VALIDATION":
    case "REQUESTED":
      return "PENDING";
    case "REJECTED":
    case "DECLINED":
      return "REJECTED";
    case "EXPIRED":
      return "EXPIRED";
    default:
      return "NONE";
  }
}

function hasApprovedStatutoryBenefit(
  session?: ParkingSessionResolveResponse | null,
  decision?: WebPayStatutoryDiscountDecisionResponse | null
): boolean {
  if (getNormalizedStatutoryStatus(session) === "APPROVED") {
    return true;
  }

  if (!decision?.payableBasisReady) {
    return false;
  }

  const result = firstNonBlank(
    decision.applicationResultClassification,
    decision.payableBasisReadinessStatus,
    decision.overallResultClassification
  )?.toUpperCase();
  return result === "APPLIED" || result === "READY" || result === "PAYABLE_BASIS_READY";
}

function isPaidStatus(status?: string | null): boolean {
  if (!status) {
    return false;
  }

  const normalized = status.trim().toUpperCase();
  return normalized === "PAID" || normalized === "COMPLETED" || normalized === "CONFIRMED";
}

function classifyPaymentStatus(status?: string | null, checkoutWasCancelled = false): PaymentStatusKind {
  if (isPaidStatus(status)) {
    return "confirmed";
  }

  const normalized = status?.trim().toUpperCase() ?? "";
  if (normalized === "FAILED" || normalized === "DECLINED") {
    return "failed";
  }

  if (normalized === "EXPIRED") {
    return "expired";
  }

  if (checkoutWasCancelled || normalized === "CANCELLED" || normalized === "CANCELED") {
    return "cancelled";
  }

  return "pending";
}

function getPaymentStatusCopy(statusKind: PaymentStatusKind): { heading: string; body: string; image: string } {
  switch (statusKind) {
    case "failed":
      return {
        heading: "Payment failed",
        body: "We could not confirm this payment. Check status again or return to WebPay session lookup.",
        image: "/assets/illustrations/payment-failed.svg"
      };
    case "expired":
      return {
        heading: "Payment expired",
        body: "This checkout session expired before payment was confirmed. Return to WebPay session lookup.",
        image: "/assets/illustrations/payment-failed.svg"
      };
    case "cancelled":
      return {
        heading: "Payment was cancelled",
        body: "Check status again or return to WebPay session lookup.",
        image: "/assets/illustrations/payment-failed.svg"
      };
    case "confirmed":
      return {
        heading: "Payment confirmed",
        body: "Payment has been confirmed by ExitPass.",
        image: "/assets/illustrations/payment-success.svg"
      };
    case "pending":
    default:
      return {
        heading: "Payment is still being verified",
        body: "Payment is pending server-side confirmation. Check status again in a moment.",
        image: "/assets/illustrations/payment-pending.svg"
      };
  }
}

function getPaymentHandoffStatusLabel(status?: string | null): string {
  switch (classifyPaymentStatus(status)) {
    case "confirmed":
      return "Payment confirmed";
    case "failed":
      return "Payment could not be completed";
    case "expired":
      return "Payment link expired";
    case "cancelled":
      return "Payment cancelled";
    default:
      return "Ready to continue";
  }
}

function hasIssuedExitAuthorizationStatus(status?: string | null): boolean {
  if (!status) {
    return false;
  }

  const normalized = status.trim().toUpperCase();
  return normalized === "ISSUED" || normalized === "ACTIVE" || normalized === "AUTHORIZED";
}

function isExitAuthorizationAvailable(
  status: string | null | undefined,
  expiresAt: string | null | undefined,
): boolean {
  if (!hasIssuedExitAuthorizationStatus(status) || !expiresAt) {
    return false;
  }

  const expiry = Date.parse(expiresAt);
  return Number.isFinite(expiry) && expiry > Date.now();
}

function isExitAuthorizationExpired(
  status: string | null | undefined,
  expiresAt: string | null | undefined,
): boolean {
  if (!hasIssuedExitAuthorizationStatus(status) || !expiresAt) {
    return false;
  }

  const expiry = Date.parse(expiresAt);
  return Number.isFinite(expiry) && expiry <= Date.now();
}

function areSameCanonicalUuid(
  expected: string | null | undefined,
  actual: string | null | undefined,
): boolean {
  const uuidPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
  const normalizedExpected = expected?.trim();
  const normalizedActual = actual?.trim();

  return Boolean(
    normalizedExpected &&
    normalizedActual &&
    uuidPattern.test(normalizedExpected) &&
    uuidPattern.test(normalizedActual) &&
    normalizedExpected.toLowerCase() === normalizedActual.toLowerCase(),
  );
}

function classifyReceiptPresentationError(error: ReceiptPresentationError): ReceiptPresentationStatus {
  switch ((error.errorCode ?? "").trim().toUpperCase()) {
    case "WEBPAY_FISCAL_ISSUANCE_NOT_FOUND":
    case "WEBPAY_RECEIPT_PRESENTATION_NOT_READY":
    case "POS_SERVER_RECEIPT_PRESENTATION_NOT_READY":
    case "POS_FISCAL_DOCUMENT_ID_MISSING":
      return "pending";
    case "WEBPAY_FISCAL_ISSUANCE_FAILED":
      return "issuance-failed";
    default:
      return "presentation-unavailable";
  }
}

function getReturnPageMode(pathname: string): ReturnPageMode | null {
  const normalized = pathname.replace(/\/+$/, "").toLowerCase();
  if (normalized === "/webpay/payment-return") {
    return "success";
  }

  if (normalized === "/webpay/payment-cancelled") {
    return "cancelled";
  }

  return null;
}

function isCustomerDigitalSalesInvoicePage(pathname: string): boolean {
  return pathname.replace(/\/+$/, "").toLowerCase() === "/webpay/sales-invoice";
}

function readCustomerDigitalSalesInvoiceAccessToken(hash: string): string {
  if (!hash.startsWith("#")) return "";
  return new URLSearchParams(hash.slice(1)).get("access")?.trim() ?? "";
}

function getQueryParam(name: string): string {
  return new URLSearchParams(window.location.search).get(name)?.trim() ?? "";
}

function rememberPaymentAttemptForResume(paymentAttemptId: string, correlationId?: string | null): void {
  const url = new URL(window.location.href);
  url.searchParams.set("paymentAttemptId", paymentAttemptId);
  if (correlationId?.trim()) {
    url.searchParams.set("correlationId", correlationId.trim());
  } else {
    url.searchParams.delete("correlationId");
  }
  window.history.replaceState(window.history.state, "", `${url.pathname}${url.search}${url.hash}`);
}

function clearPaymentAttemptResumeQuery(): void {
  const url = new URL(window.location.href);
  if (!url.searchParams.has("paymentAttemptId") && !url.searchParams.has("correlationId")) {
    return;
  }

  url.searchParams.delete("paymentAttemptId");
  url.searchParams.delete("correlationId");
  window.history.replaceState(window.history.state, "", `${url.pathname}${url.search}${url.hash}`);
}

function shouldResetStatutoryRecoveryForLocalValidation(): boolean {
  const value = getQueryParam("webpayStatutoryRecoveryReset").toLowerCase();
  if (value !== "1" && value !== "true") {
    return false;
  }

  const hostname = window.location.hostname.toLowerCase();
  return hostname === "127.0.0.1" || hostname === "localhost" || hostname === "::1";
}

function validateLookupInput(entryMode: EntryMode, lookupValue: string): string {
  const normalized = lookupValue.trim();
  const allowedLookupPattern = /^[A-Za-z0-9][A-Za-z0-9 -]{2,63}$/;
  if (!allowedLookupPattern.test(normalized)) {
    return entryMode === "ticket"
      ? "Enter a valid ticket reference."
      : "Enter a valid plate number.";
  }

  return "";
}

function getParkerFacingParkingStatus(summary: ParkingSessionSummary): string | undefined {
  if (isPaidStatus(summary.paymentStatus)) {
    return "Payment Completed";
  }

  return summary.parkingStatus ?? summary.sessionStatus ?? undefined;
}

function formatDateTime(value?: string | null): string | undefined {
  if (!value) {
    return undefined;
  }

  const date = new Date(value);
  if (Number.isNaN(date.getTime())) {
    return value;
  }

  return new Intl.DateTimeFormat("en-PH", {
    year: "numeric",
    month: "short",
    day: "numeric",
    hour: "numeric",
    minute: "2-digit"
  }).format(date);
}

function formatTime(value?: string | null): string | undefined {
  if (!value) {
    return undefined;
  }

  const date = new Date(value);
  if (Number.isNaN(date.getTime())) {
    return value;
  }

  return new Intl.DateTimeFormat("en-PH", {
    hour: "numeric",
    minute: "2-digit"
  }).format(date);
}

function formatDuration(entryTime?: string | null, calculationTime?: string | null): string | undefined {
  if (!entryTime || !calculationTime) {
    return undefined;
  }

  const entry = new Date(entryTime);
  const calculation = new Date(calculationTime);
  if (Number.isNaN(entry.getTime()) || Number.isNaN(calculation.getTime())) {
    return undefined;
  }

  const totalMinutes = Math.max(0, Math.floor((calculation.getTime() - entry.getTime()) / 60000));
  const hours = Math.floor(totalMinutes / 60);
  const minutes = totalMinutes % 60;

  if (hours > 0 && minutes > 0) {
    return `${hours}h ${minutes}m`;
  }

  if (hours > 0) {
    return `${hours}h`;
  }

  return `${minutes}m`;
}

function formatCurrencyAmount(amountMinorUnits?: number | null, currency?: string | null): string | undefined {
  if (amountMinorUnits === null || amountMinorUnits === undefined) {
    return undefined;
  }

  const normalizedCurrency = currency?.trim() || "PHP";
  return `${normalizedCurrency.toUpperCase()} ${formatAmount(amountMinorUnits, normalizedCurrency)}`;
}

function formatLguBenefitLabel(discountPercentageBasisPoints?: number | null): string {
  if (discountPercentageBasisPoints == null) return "LGU ordinance benefit";
  return `LGU ordinance discount (${discountPercentageBasisPoints / 100}%)`;
}

function formatAdjustment(amountMinorUnits?: number | null, currency?: string | null): string | undefined {
  const amount = amountMinorUnits ?? 0;
  if (amount <= 0) {
    return formatCurrencyAmount(0, currency);
  }

  return `-${formatCurrencyAmount(amount, currency)}`;
}

function CustomerSupportReference({ value, compact = false }: { value?: string | null; compact?: boolean }) {
  const supportReference = formatCustomerSupportReference(value);
  if (!supportReference) {
    return null;
  }

  const content = <>Support reference: <strong>{supportReference}</strong></>;
  return compact
    ? <small className="support-reference">{content}</small>
    : <p className="support-reference">{content}</p>;
}

function displayValue(value?: string | number | null): string {
  if (typeof value === "number") {
    return Number.isFinite(value) ? value.toString() : "Not available";
  }

  return value?.trim() || "Not available";
}

function getParkerFacingSiteName(value?: string | null): string {
  return getParkerFacingDisplayName(value, "Parking Site");
}

function getParkerFacingSiteGroupName(value?: string | null): string {
  return getParkerFacingDisplayName(value, "Parking Group");
}

function getParkerFacingDisplayName(value: string | null | undefined, fallback: string): string {
  const normalized = value?.trim();
  if (!normalized || isFallbackLookingDisplayName(normalized)) {
    return fallback;
  }

  return normalized;
}

function isFallbackLookingDisplayName(value: string): boolean {
  const normalized = value.trim();
  const uuidPattern = /^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/;
  const uuidWithoutDashesPattern = /^[0-9a-fA-F]{32}$/;

  if (uuidPattern.test(normalized) || uuidWithoutDashesPattern.test(normalized)) {
    return true;
  }

  const lowered = normalized.toLowerCase();
  for (const prefix of ["site ", "site group "]) {
    if (lowered.startsWith(prefix) && isFallbackLookingDisplayName(normalized.slice(prefix.length))) {
      return true;
    }
  }

  return false;
}
