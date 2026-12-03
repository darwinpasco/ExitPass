import { useEffect, useMemo, useRef, useState } from "react";
import QRCode from "qrcode";
import { formatCustomerSupportReference } from "./customerSafeReference";
import type {
  WebPayHandoff,
  WebPayPaymentAttemptStatusResponse,
  WebPayPaymentRecoveryState
} from "./types";
import { formatAmount, retrievePaymentStatus } from "./webpay";

export const qrStatusPollIntervalMs = 3_000;
export const maximumAutomaticQrStatusChecks = 20;

export type QrPaymentPresentation = {
  paymentAttemptId: string;
  correlationId?: string | null;
  providerCode?: string | null;
  paymentMethod?: string | null;
  amountMinorUnits?: number | null;
  currency?: string | null;
  paymentStatus?: string | null;
  handoff?: WebPayHandoff | null;
  recoveryState?: WebPayPaymentRecoveryState | string | null;
  replacementAllowed?: boolean;
};

type PaymentQrHandoffPanelProps = {
  initialPresentation: QrPaymentPresentation;
  onStatusChange?: (status: WebPayPaymentAttemptStatusResponse) => void;
  onRequestReplacement?: () => void;
};

type AutomaticPollingControl = {
  rearm: () => void;
  stop: () => void;
};

type StatusRequestOwnership = {
  generation: number;
  token: symbol;
};

export function PaymentQrHandoffPanel({
  initialPresentation,
  onStatusChange,
  onRequestReplacement
}: PaymentQrHandoffPanelProps) {
  const [presentation, setPresentation] = useState(initialPresentation);
  const [qrDataUrl, setQrDataUrl] = useState("");
  const [qrRenderFailed, setQrRenderFailed] = useState(false);
  const [isChecking, setIsChecking] = useState(false);
  const [statusError, setStatusError] = useState("");
  const [automaticChecksComplete, setAutomaticChecksComplete] = useState(false);
  const requestInFlight = useRef<StatusRequestOwnership | null>(null);
  const requestGeneration = useRef(0);
  const automaticPollingControl = useRef<AutomaticPollingControl | null>(null);
  const onStatusChangeRef = useRef(onStatusChange);

  const ownsStatusRequest = (ownership: StatusRequestOwnership) =>
    requestGeneration.current === ownership.generation && requestInFlight.current === ownership;

  useEffect(() => {
    onStatusChangeRef.current = onStatusChange;
  }, [onStatusChange]);

  useEffect(() => {
    setPresentation(initialPresentation);
  }, [initialPresentation]);

  const qrPayload = presentation.handoff?.qrPayload?.trim() ?? "";
  const providerImageUrl = useMemo(
    () => getSafeQrImageUrl(presentation.handoff?.qrImageUrl ?? presentation.handoff?.qrCodeUrl),
    [presentation.handoff?.qrCodeUrl, presentation.handoff?.qrImageUrl]
  );

  useEffect(() => {
    let active = true;
    setQrDataUrl("");
    setQrRenderFailed(false);

    if (!qrPayload) {
      return () => {
        active = false;
      };
    }

    void QRCode.toDataURL(qrPayload, { errorCorrectionLevel: "M", margin: 1, width: 280 })
      .then((value) => {
        if (active) {
          setQrDataUrl(value);
        }
      })
      .catch(() => {
        if (active) {
          setQrRenderFailed(true);
        }
      });

    return () => {
      active = false;
    };
  }, [qrPayload]);

  useEffect(() => {
    const generation = requestGeneration.current + 1;
    requestGeneration.current = generation;
    requestInFlight.current = null;
    let active = true;
    let timer: number | undefined;
    let completedChecks = 0;
    let pollingStopped = false;
    setAutomaticChecksComplete(false);

    const clearTimer = () => {
      if (timer !== undefined) {
        window.clearTimeout(timer);
        timer = undefined;
      }
    };

    const stop = () => {
      pollingStopped = true;
      clearTimer();
      if (active) {
        setAutomaticChecksComplete(true);
      }
    };

    const scheduleNext = () => {
      if (!active || pollingStopped) {
        return;
      }

      if (completedChecks >= maximumAutomaticQrStatusChecks) {
        stop();
        return;
      }

      clearTimer();
      timer = window.setTimeout(() => void poll(), qrStatusPollIntervalMs);
    };

    async function poll() {
      timer = undefined;
      if (!active || pollingStopped) {
        return;
      }

      if (requestInFlight.current !== null) {
        scheduleNext();
        return;
      }

      const ownership = { generation, token: Symbol("qr-status-request") };
      requestInFlight.current = ownership;
      setIsChecking(true);
      try {
        const response = await retrievePaymentStatus(
          initialPresentation.paymentAttemptId,
          initialPresentation.correlationId ?? undefined
        );
        if (!active || !ownsStatusRequest(ownership)) {
          return;
        }

        setPresentation((current) => mergeQrPaymentPresentation(current, response));
        setStatusError("");
        onStatusChangeRef.current?.(response);
        completedChecks += 1;
        if (shouldAutomaticallyPollQrStatus(response) && completedChecks < maximumAutomaticQrStatusChecks) {
          scheduleNext();
        } else {
          stop();
        }
      } catch (error) {
        if (!active || !ownsStatusRequest(ownership)) {
          return;
        }

        completedChecks += 1;
        setStatusError(error instanceof Error ? error.message : "Payment status is temporarily unavailable.");
        if (completedChecks < maximumAutomaticQrStatusChecks) {
          scheduleNext();
        } else {
          stop();
        }
      } finally {
        if (active && ownsStatusRequest(ownership)) {
          requestInFlight.current = null;
          setIsChecking(false);
        }
      }
    }

    const control = { rearm: scheduleNext, stop };
    automaticPollingControl.current = control;
    void poll();
    return () => {
      active = false;
      clearTimer();
      if (requestGeneration.current === generation) {
        requestGeneration.current = generation + 1;
      }
      if (requestInFlight.current?.generation === generation) {
        requestInFlight.current = null;
      }
      if (automaticPollingControl.current === control) {
        automaticPollingControl.current = null;
      }
    };
  }, [initialPresentation.correlationId, initialPresentation.paymentAttemptId]);

  const refreshStatus = async () => {
    if (requestInFlight.current !== null) {
      return;
    }

    const generation = requestGeneration.current;
    const ownership = { generation, token: Symbol("qr-status-request") };
    requestInFlight.current = ownership;
    setIsChecking(true);
    try {
      const response = await retrievePaymentStatus(
        presentation.paymentAttemptId,
        presentation.correlationId ?? undefined
      );
      if (!ownsStatusRequest(ownership)) {
        return;
      }

      setPresentation((current) => mergeQrPaymentPresentation(current, response));
      setStatusError("");
      onStatusChangeRef.current?.(response);
      if (shouldAutomaticallyPollQrStatus(response)) {
        automaticPollingControl.current?.rearm();
      } else {
        automaticPollingControl.current?.stop();
      }
    } catch (error) {
      if (!ownsStatusRequest(ownership)) {
        return;
      }

      setStatusError(error instanceof Error ? error.message : "Payment status is temporarily unavailable.");
      automaticPollingControl.current?.rearm();
    } finally {
      if (ownsStatusRequest(ownership)) {
        requestInFlight.current = null;
        setIsChecking(false);
      }
    }
  };

  const recoveryState = normalizeRecoveryState(presentation.recoveryState);
  const display = getQrPaymentDisplay(presentation.paymentStatus, recoveryState);
  const replacementAllowed =
    presentation.replacementAllowed === true &&
    (recoveryState === "REPLACEMENT_ALLOWED" || recoveryState === "EXPIRED");
  const qrImageSource = qrDataUrl || providerImageUrl;
  const showQr = display.kind === "pending" && Boolean(qrImageSource);
  const supportReference = formatCustomerSupportReference(presentation.correlationId);

  return (
    <section className={`qr-payment-panel is-${display.kind}`} aria-live="polite" aria-labelledby="qr-payment-heading">
      <div className="qr-payment-heading">
        <div>
          <p className="eyebrow">QRPh payment</p>
          <h2 id="qr-payment-heading">{display.heading}</h2>
        </div>
        <span className="qr-payment-status">{display.statusLabel}</span>
      </div>

      <p>{display.body}</p>

      {showQr && <img className="qr-payment-code" src={qrImageSource} alt="QRPh payment code" />}
      {display.kind === "pending" && !qrImageSource && !qrRenderFailed && (
        <p role="status">Retrieving the secure QR payment code.</p>
      )}
      {display.kind === "pending" && qrRenderFailed && !providerImageUrl && (
        <p className="qr-payment-warning" role="alert">
          The QR image could not be displayed. Your payment attempt is preserved; check its status before trying again.
        </p>
      )}

      <dl className="qr-payment-details">
        <div>
          <dt>Amount</dt>
          <dd>{formatPaymentAmount(presentation.amountMinorUnits, presentation.currency)}</dd>
        </div>
        <div>
          <dt>Provider</dt>
          <dd>{formatProviderName(presentation.providerCode)}</dd>
        </div>
        <div>
          <dt>Expires</dt>
          <dd>{formatExpiry(presentation.handoff?.expiresAt)}</dd>
        </div>
      </dl>

      {statusError && <p className="qr-payment-warning" role="alert">{statusError}</p>}
      {automaticChecksComplete && display.kind === "pending" && (
        <p className="qr-payment-note">Automatic checks paused. Use Check Status to refresh without creating another payment.</p>
      )}

      <div className="qr-payment-actions">
        <button type="button" className="ghost-button status-button" disabled={isChecking} onClick={() => void refreshStatus()}>
          {isChecking ? "Checking Status..." : "Check Status"}
        </button>
        {replacementAllowed && onRequestReplacement && (
          <button type="button" className="primary-button status-button" onClick={onRequestReplacement}>
            Start a Replacement Payment
          </button>
        )}
      </div>

      {supportReference && <p className="support-reference">Support reference: <strong>{supportReference}</strong></p>}
    </section>
  );
}

export function isQrPaymentHandoff(handoff?: WebPayHandoff | null): boolean {
  if (!handoff) {
    return false;
  }

  const normalizedType = handoff.type?.trim().replace(/[-_\s]/g, "").toUpperCase() ?? "";
  if (normalizedType === "REDIRECT" && (handoff.resumePaymentUrl?.trim() || handoff.handoffUrl?.trim() || handoff.checkoutUrl?.trim())) {
    return false;
  }
  return normalizedType === "QR" || normalizedType === "QRDISPLAY" || Boolean(
    handoff.qrPayload?.trim() || handoff.qrImageUrl?.trim() || handoff.qrCodeUrl?.trim()
  );
}

export function mergeQrPaymentPresentation(
  current: QrPaymentPresentation,
  response: WebPayPaymentAttemptStatusResponse
): QrPaymentPresentation {
  return {
    ...current,
    correlationId: response.correlationId?.trim() || current.correlationId,
    providerCode: response.selectedProviderCode?.trim() || current.providerCode,
    paymentMethod: response.paymentMethod?.trim() || current.paymentMethod,
    amountMinorUnits: response.amountMinorUnits ?? current.amountMinorUnits,
    currency: response.currency?.trim() || current.currency,
    paymentStatus: response.paymentStatus?.trim() || current.paymentStatus,
    handoff: response.handoff ?? current.handoff,
    recoveryState: response.recoveryState ?? current.recoveryState,
    replacementAllowed: response.replacementAllowed ?? current.replacementAllowed
  };
}

export function shouldAutomaticallyPollQrStatus(
  status: Pick<WebPayPaymentAttemptStatusResponse, "paymentStatus" | "recoveryState">
): boolean {
  const recoveryState = normalizeRecoveryState(status.recoveryState);
  if (["RECONCILIATION_REQUIRED", "REPLACEMENT_ALLOWED", "UNAVAILABLE", "EXPIRED"].includes(recoveryState)) {
    return false;
  }

  const normalizedStatus = status.paymentStatus?.trim().toUpperCase() ?? "";
  return !["PAID", "COMPLETED", "CONFIRMED", "FAILED", "DECLINED", "EXPIRED", "CANCELLED", "CANCELED"].includes(
    normalizedStatus
  );
}

function normalizeRecoveryState(value?: string | null): WebPayPaymentRecoveryState {
  const normalized = value?.trim().toUpperCase();
  return normalized === "RECONCILIATION_REQUIRED" ||
    normalized === "REPLACEMENT_ALLOWED" ||
    normalized === "UNAVAILABLE" ||
    normalized === "EXPIRED"
    ? normalized
    : "NONE";
}

function getQrPaymentDisplay(
  paymentStatus?: string | null,
  recoveryState: WebPayPaymentRecoveryState = "NONE"
): { kind: "pending" | "success" | "warning" | "error"; heading: string; body: string; statusLabel: string } {
  if (recoveryState === "RECONCILIATION_REQUIRED") {
    return {
      kind: "warning",
      heading: "Payment needs reconciliation",
      body: "ExitPass is checking the existing provider order. Do not create another payment while this review is in progress.",
      statusLabel: "Reconciliation required"
    };
  }

  if (recoveryState === "UNAVAILABLE") {
    return {
      kind: "error",
      heading: "QR payment unavailable",
      body: "The providers are unavailable right now. Your payment attempt remains recorded for safe recovery.",
      statusLabel: "Unavailable"
    };
  }

  if (recoveryState === "EXPIRED") {
    return {
      kind: "warning",
      heading: "QR payment expired",
      body: "This QR can no longer collect payment. Start a replacement only when ExitPass offers that action.",
      statusLabel: "Expired"
    };
  }

  if (recoveryState === "REPLACEMENT_ALLOWED") {
    return {
      kind: "warning",
      heading: "Replacement payment is available",
      body: "The previous provider order can no longer collect payment. Recheck the parking session before starting a replacement.",
      statusLabel: "Replacement allowed"
    };
  }

  const normalizedStatus = paymentStatus?.trim().toUpperCase() ?? "";
  if (["PAID", "COMPLETED", "CONFIRMED"].includes(normalizedStatus)) {
    return {
      kind: "success",
      heading: "Payment confirmed",
      body: "ExitPass confirmed the payment using authoritative server status.",
      statusLabel: "Confirmed"
    };
  }

  if (["FAILED", "DECLINED"].includes(normalizedStatus)) {
    return {
      kind: "error",
      heading: "Payment could not be confirmed",
      body: "Check the existing payment status. Do not start another payment unless ExitPass explicitly allows a replacement.",
      statusLabel: "Failed"
    };
  }

  if (normalizedStatus === "EXPIRED") {
    return {
      kind: "warning",
      heading: "QR payment expired",
      body: "This QR expired before payment was confirmed. A replacement is available only when ExitPass explicitly offers it.",
      statusLabel: "Expired"
    };
  }

  return {
    kind: "pending",
    heading: "Scan to pay with QRPh",
    body: "Open a QRPh-supported banking or wallet app, scan this code, and keep this page open while ExitPass confirms payment.",
    statusLabel: "Awaiting payment"
  };
}

function getSafeQrImageUrl(value?: string | null): string {
  const candidate = value?.trim();
  if (!candidate) {
    return "";
  }

  try {
    const parsed = new URL(candidate);
    return parsed.protocol === "https:" ? candidate : "";
  } catch {
    return "";
  }
}

function formatPaymentAmount(amountMinorUnits?: number | null, currency?: string | null): string {
  if (amountMinorUnits === null || amountMinorUnits === undefined) {
    return "Unavailable";
  }

  const normalizedCurrency = currency?.trim().toUpperCase() || "PHP";
  return `${normalizedCurrency} ${formatAmount(amountMinorUnits, normalizedCurrency)}`;
}

function formatProviderName(providerCode?: string | null): string {
  const normalized = providerCode?.trim().toUpperCase();
  if (normalized === "AUB") {
    return "AUB QRPh";
  }
  if (normalized === "PAYMONGO") {
    return "PayMongo";
  }
  return normalized || "Selected automatically";
}

function formatExpiry(value?: string | null): string {
  const candidate = value?.trim();
  if (!candidate) {
    return "Unavailable";
  }

  const date = new Date(candidate);
  if (Number.isNaN(date.getTime())) {
    return "Unavailable";
  }

  return new Intl.DateTimeFormat("en-PH", {
    dateStyle: "medium",
    timeStyle: "short"
  }).format(date);
}
