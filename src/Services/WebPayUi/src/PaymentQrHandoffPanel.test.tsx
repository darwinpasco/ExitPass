import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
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

  it("rearms automatic polling when a deferred manual request overlaps the scheduled check", async () => {
    vi.useFakeTimers();
    let resolveManualRequest!: (value: unknown) => void;
    const manualRequest = new Promise((resolve) => {
      resolveManualRequest = resolve;
    });
    const response = () => ({
      ok: true,
      status: 200,
      json: async () => statusResponse()
    });
    const fetchMock = vi.fn()
      .mockResolvedValueOnce(response())
      .mockReturnValueOnce(manualRequest)
      .mockResolvedValue(response());
    vi.stubGlobal("fetch", fetchMock);

    render(<PaymentQrHandoffPanel initialPresentation={initialPresentation} />);

    await act(async () => {
      await Promise.resolve();
      await Promise.resolve();
    });
    expect(fetchMock).toHaveBeenCalledTimes(1);

    fireEvent.click(screen.getByRole("button", { name: /check status/i }));
    expect(fetchMock).toHaveBeenCalledTimes(2);

    await act(async () => {
      await vi.advanceTimersByTimeAsync(qrStatusPollIntervalMs);
    });
    expect(fetchMock).toHaveBeenCalledTimes(2);

    await act(async () => {
      resolveManualRequest(response());
      await Promise.resolve();
      await Promise.resolve();
    });
    await act(async () => {
      await vi.advanceTimersByTimeAsync(qrStatusPollIntervalMs);
    });

    expect(fetchMock).toHaveBeenCalledTimes(3);
  });

  it("ignores a late manual status response after the panel unmounts", async () => {
    let resolveManualRequest!: (value: unknown) => void;
    const manualRequest = new Promise((resolve) => {
      resolveManualRequest = resolve;
    });
    const response = (body: unknown) => ({
      ok: true,
      status: 200,
      json: async () => body
    });
    const fetchMock = vi.fn()
      .mockResolvedValueOnce(response(statusResponse()))
      .mockReturnValueOnce(manualRequest);
    vi.stubGlobal("fetch", fetchMock);
    const onStatusChange = vi.fn();

    const { unmount } = render(
      <PaymentQrHandoffPanel initialPresentation={initialPresentation} onStatusChange={onStatusChange} />
    );
    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(1));
    await waitFor(() => expect(onStatusChange).toHaveBeenCalledTimes(1));
    onStatusChange.mockClear();

    fireEvent.click(screen.getByRole("button", { name: /check status/i }));
    expect(fetchMock).toHaveBeenCalledTimes(2);
    unmount();

    await act(async () => {
      resolveManualRequest(response(statusResponse({ paymentStatus: "PAID" })));
      await Promise.resolve();
      await Promise.resolve();
    });

    expect(onStatusChange).not.toHaveBeenCalled();
  });

  it("does not let a stale attempt request clear ownership of a newer in-flight request", async () => {
    vi.useFakeTimers();
    let resolveOldRequest!: (value: unknown) => void;
    let resolveNewRequest!: (value: unknown) => void;
    const oldRequest = new Promise((resolve) => {
      resolveOldRequest = resolve;
    });
    const newRequest = new Promise((resolve) => {
      resolveNewRequest = resolve;
    });
    const response = (body: unknown) => ({
      ok: true,
      status: 200,
      json: async () => body
    });
    const fetchMock = vi.fn()
      .mockReturnValueOnce(oldRequest)
      .mockReturnValueOnce(newRequest)
      .mockResolvedValue(response(statusResponse()));
    vi.stubGlobal("fetch", fetchMock);
    const onStatusChange = vi.fn();
    const nextPresentation = {
      ...initialPresentation,
      paymentAttemptId: "88888888-8888-4888-8888-888888888888",
      correlationId: "99999999-9999-4999-8999-999999999999"
    };

    const { rerender } = render(
      <PaymentQrHandoffPanel initialPresentation={initialPresentation} onStatusChange={onStatusChange} />
    );
    await act(async () => {
      await Promise.resolve();
    });
    expect(fetchMock).toHaveBeenCalledTimes(1);

    rerender(<PaymentQrHandoffPanel initialPresentation={nextPresentation} onStatusChange={onStatusChange} />);
    await act(async () => {
      await Promise.resolve();
    });
    expect(fetchMock).toHaveBeenCalledTimes(2);

    await act(async () => {
      resolveOldRequest(response(statusResponse({ paymentStatus: "PAID" })));
      await Promise.resolve();
      await Promise.resolve();
      await vi.advanceTimersByTimeAsync(qrStatusPollIntervalMs * 2);
    });

    expect(fetchMock).toHaveBeenCalledTimes(2);
    expect(onStatusChange).not.toHaveBeenCalled();
    expect(screen.getByRole("heading", { name: /scan to pay with qrph/i })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /checking status/i })).toBeDisabled();

    await act(async () => {
      resolveNewRequest(response(statusResponse({
        paymentAttemptId: nextPresentation.paymentAttemptId,
        correlationId: nextPresentation.correlationId
      })));
      await Promise.resolve();
      await Promise.resolve();
    });

    expect(fetchMock).toHaveBeenCalledTimes(2);
    expect(onStatusChange).toHaveBeenCalledTimes(1);
    expect(onStatusChange).toHaveBeenLastCalledWith(expect.objectContaining({
      paymentAttemptId: nextPresentation.paymentAttemptId
    }));
  });

  it("shows reconciliation without offering a replacement", async () => {
    stubStatus(statusResponse({ recoveryState: "RECONCILIATION_REQUIRED", replacementAllowed: false }));
    render(<PaymentQrHandoffPanel initialPresentation={initialPresentation} onRequestReplacement={vi.fn()} />);

    expect(await screen.findByRole("heading", { name: /payment needs reconciliation/i })).toBeInTheDocument();
    expect(screen.getByText(/do not create another payment/i)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /replacement payment/i })).not.toBeInTheDocument();
  });

  it("shows provider unavailability without offering a replacement or continuing automatic polling", async () => {
    vi.useFakeTimers();
    const fetchMock = stubStatus(statusResponse({ recoveryState: "UNAVAILABLE", replacementAllowed: false }));
    render(<PaymentQrHandoffPanel initialPresentation={initialPresentation} onRequestReplacement={vi.fn()} />);

    await act(async () => {
      await Promise.resolve();
      await Promise.resolve();
    });
    await act(async () => {
      await vi.advanceTimersByTimeAsync(qrStatusPollIntervalMs * 3);
    });

    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(screen.getByRole("heading", { name: /qr payment unavailable/i })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /replacement payment/i })).not.toBeInTheDocument();
  });

  it("shows an expired QR without a replacement action when the backend has not allowed replacement", async () => {
    stubStatus(statusResponse({ recoveryState: "EXPIRED", replacementAllowed: false, paymentStatus: "EXPIRED" }));
    render(<PaymentQrHandoffPanel initialPresentation={initialPresentation} onRequestReplacement={vi.fn()} />);

    expect(await screen.findByRole("heading", { name: /qr payment expired/i })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /replacement payment/i })).not.toBeInTheDocument();
  });

  it("recovers through a manual status check after an automatic status request fails", async () => {
    const fetchMock = vi.fn()
      .mockRejectedValueOnce(new Error("temporary status failure"))
      .mockResolvedValueOnce({
        ok: true,
        status: 200,
        json: async () => statusResponse({ paymentStatus: "PAID" })
      });
    vi.stubGlobal("fetch", fetchMock);
    render(<PaymentQrHandoffPanel initialPresentation={initialPresentation} />);

    expect(await screen.findByRole("alert")).toHaveTextContent("temporary status failure");
    await userEvent.click(screen.getByRole("button", { name: /check status/i }));

    expect(await screen.findByRole("heading", { name: /payment confirmed/i })).toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    expect(fetchMock).toHaveBeenCalledTimes(2);
  });

  it.each([
    ["RECONCILIATION_REQUIRED", true],
    ["REPLACEMENT_ALLOWED", false]
  ])("fails closed for contradictory recovery state %s and replacementAllowed=%s", async (recoveryState, replacementAllowed) => {
    stubStatus(statusResponse({ recoveryState, replacementAllowed }));
    render(<PaymentQrHandoffPanel initialPresentation={initialPresentation} onRequestReplacement={vi.fn()} />);

    await screen.findByRole("heading");
    expect(screen.queryByRole("button", { name: /replacement payment/i })).not.toBeInTheDocument();
  });

  it.each(["REPLACEMENT_ALLOWED", "EXPIRED"])(
    "offers replacement for %s only when the backend explicitly allows it",
    async (recoveryState) => {
      const onRequestReplacement = vi.fn();
      const fetchMock = stubStatus(statusResponse({
        recoveryState,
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
    }
  );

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
