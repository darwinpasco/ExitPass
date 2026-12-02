import { act, cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  PaymentQrHandoffPanel,
  maximumAutomaticQrStatusChecks,
  qrStatusPollIntervalMs
} from "./PaymentQrHandoffPanel";

const qrMocks = vi.hoisted(() => ({ toDataUrl: vi.fn() }));
vi.mock("qrcode", () => ({ default: { toDataURL: qrMocks.toDataUrl } }));

const initialPresentation = {
  paymentAttemptId: "44444444-4444-4444-4444-444444444444",
  correlationId: "77777777-7777-7777-7777-777777777777",
  providerCode: "AUB",
  paymentMethod: "QRPH",
  amountMinorUnits: 12500,
  currency: "PHP",
  paymentStatus: "PENDING_PROVIDER",
  handoff: {
    type: "QrDisplay",
    qrPayload: "00020101021226760016AUB.TEST.QRPH",
    qrImageUrl: "https://payments.test/aub-qr.png",
    expiresAt: "2026-12-02T15:30:00+08:00"
  },
  recoveryState: "NONE",
  replacementAllowed: false
};

function statusResponse(overrides?: Record<string, unknown>) {
  return {
    paymentAttemptId: initialPresentation.paymentAttemptId,
    parkingSessionId: "55555555-5555-5555-5555-555555555555",
    tariffSnapshotId: "66666666-6666-6666-6666-666666666666",
    amountMinorUnits: 12500,
    currency: "PHP",
    selectedProviderCode: "AUB",
    paymentMethod: "QRPH",
    paymentStatus: "PENDING_PROVIDER",
    handoff: initialPresentation.handoff,
    recoveryState: "NONE",
    replacementAllowed: false,
    correlationId: initialPresentation.correlationId,
    ...overrides
  };
}

function stubStatus(response = statusResponse()) {
  const fetchMock = vi.fn().mockResolvedValue({
    ok: true,
    status: 200,
    json: async () => response
  });
  vi.stubGlobal("fetch", fetchMock);
  return fetchMock;
}

describe("PaymentQrHandoffPanel", () => {
  beforeEach(() => {
    qrMocks.toDataUrl.mockReset();
    qrMocks.toDataUrl.mockResolvedValue("data:image/png;base64,YXViLXFy");
  });

  afterEach(() => {
    cleanup();
    vi.useRealTimers();
    vi.unstubAllGlobals();
  });

  it("renders the explicit QR payload, amount, expiry, and selected provider without creating another order", async () => {
    const fetchMock = stubStatus();
    render(<PaymentQrHandoffPanel initialPresentation={initialPresentation} />);

    expect(await screen.findByRole("heading", { name: /scan to pay with qrph/i })).toBeInTheDocument();
    expect(await screen.findByRole("img", { name: /qrph payment code/i })).toHaveAttribute(
      "src",
      "data:image/png;base64,YXViLXFy"
    );
    expect(screen.getByText("PHP 125.00")).toBeInTheDocument();
    expect(screen.getByText("AUB QRPh")).toBeInTheDocument();
    expect(screen.getByText(/Dec 2, 2026/i)).toBeInTheDocument();
    expect(qrMocks.toDataUrl).toHaveBeenCalledWith(
      initialPresentation.handoff.qrPayload,
      expect.objectContaining({ errorCorrectionLevel: "M" })
    );

    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(1));
    expect(fetchMock.mock.calls[0][0]).toBe(
      "/v1/webpay/payment-attempts/44444444-4444-4444-4444-444444444444/status"
    );
    expect((fetchMock.mock.calls[0][1] as RequestInit).method).toBe("GET");
    expect(fetchMock.mock.calls.every((call) => (call[1] as RequestInit).method !== "POST")).toBe(true);
  });

  it("stops automatic polling after server-confirmed payment", async () => {
    vi.useFakeTimers();
    const fetchMock = stubStatus(statusResponse({ paymentStatus: "PAID" }));
    render(<PaymentQrHandoffPanel initialPresentation={initialPresentation} />);

    await act(async () => {
      await Promise.resolve();
      await Promise.resolve();
    });
    await act(async () => {
      await vi.advanceTimersByTimeAsync(qrStatusPollIntervalMs * 3);
    });

    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(screen.getByRole("heading", { name: /payment confirmed/i })).toBeInTheDocument();
  });

  it("bounds automatic pending-status polling", async () => {
    vi.useFakeTimers();
    const fetchMock = stubStatus();
    render(<PaymentQrHandoffPanel initialPresentation={initialPresentation} />);

    await act(async () => {
      await vi.advanceTimersByTimeAsync(qrStatusPollIntervalMs * (maximumAutomaticQrStatusChecks + 2));
    });

    expect(fetchMock).toHaveBeenCalledTimes(maximumAutomaticQrStatusChecks);
    expect(screen.getByText(/automatic checks paused/i)).toBeInTheDocument();
  });

  it("shows reconciliation without offering a replacement", async () => {
    stubStatus(statusResponse({ recoveryState: "RECONCILIATION_REQUIRED", replacementAllowed: false }));
    render(<PaymentQrHandoffPanel initialPresentation={initialPresentation} onRequestReplacement={vi.fn()} />);

    expect(await screen.findByRole("heading", { name: /payment needs reconciliation/i })).toBeInTheDocument();
    expect(screen.getByText(/do not create another payment/i)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /replacement payment/i })).not.toBeInTheDocument();
  });

  it("offers replacement only when the backend explicitly allows it", async () => {
    const onRequestReplacement = vi.fn();
    const fetchMock = stubStatus(statusResponse({
      recoveryState: "REPLACEMENT_ALLOWED",
      replacementAllowed: true,
      paymentStatus: "EXPIRED"
    }));
    render(
      <PaymentQrHandoffPanel
        initialPresentation={initialPresentation}
        onRequestReplacement={onRequestReplacement}
      />
    );

    const replacementButton = await screen.findByRole("button", { name: /start a replacement payment/i });
    await userEvent.click(replacementButton);

    expect(onRequestReplacement).toHaveBeenCalledOnce();
    expect(fetchMock.mock.calls.every((call) => (call[1] as RequestInit).method !== "POST")).toBe(true);
  });

  it("rejects an insecure provider image URL and preserves status recovery", async () => {
    stubStatus(statusResponse({
      handoff: {
        type: "QrDisplay",
        qrPayload: null,
        qrImageUrl: "http://payments.test/aub-qr.png"
      }
    }));
    render(
      <PaymentQrHandoffPanel
        initialPresentation={{
          ...initialPresentation,
          handoff: { type: "QrDisplay", qrImageUrl: "http://payments.test/aub-qr.png" }
        }}
      />
    );

    expect(await screen.findByText(/retrieving the secure qr payment code/i)).toBeInTheDocument();
    expect(screen.queryByRole("img", { name: /qrph payment code/i })).not.toBeInTheDocument();
  });
});
