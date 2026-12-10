import { cleanup, render } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { useCompletionSectionNavigation } from "./completionSectionNavigation";

function CompletionTarget({ identity }: { identity: string | null }) {
  const targetRef = useCompletionSectionNavigation<HTMLHeadingElement>(identity);
  return (
    <>
      <h2 ref={targetRef} tabIndex={-1}>
        Transaction completion
      </h2>
      <button type="button">Later action</button>
    </>
  );
}

describe("completion section navigation", () => {
  const scrollIntoView = vi.fn();

  beforeEach(() => {
    scrollIntoView.mockReset();
    Object.defineProperty(HTMLElement.prototype, "scrollIntoView", {
      configurable: true,
      writable: true,
      value: scrollIntoView
    });
    vi.stubGlobal("matchMedia", vi.fn((query: string) => ({
      matches: false,
      media: query,
      onchange: null,
      addListener: vi.fn(),
      removeListener: vi.fn(),
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
      dispatchEvent: vi.fn()
    })));
  });

  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
    Reflect.deleteProperty(HTMLElement.prototype, "scrollIntoView");
  });

  it("navigates once for one identity and again when a different transaction completes", () => {
    const view = render(<CompletionTarget identity="payment:first" />);
    const heading = view.getByRole("heading", { name: "Transaction completion" });

    expect(document.activeElement).toBe(heading);
    expect(scrollIntoView).toHaveBeenCalledTimes(1);

    view.getByRole("button", { name: "Later action" }).focus();
    view.rerender(<CompletionTarget identity="payment:first" />);
    expect(scrollIntoView).toHaveBeenCalledTimes(1);
    expect(document.activeElement).toBe(view.getByRole("button", { name: "Later action" }));

    view.rerender(<CompletionTarget identity="payment:second" />);
    expect(document.activeElement).toBe(heading);
    expect(scrollIntoView).toHaveBeenCalledTimes(2);

    view.rerender(<CompletionTarget identity={null} />);
    view.rerender(<CompletionTarget identity="payment:first" />);
    expect(scrollIntoView).toHaveBeenCalledTimes(3);
  });
});
