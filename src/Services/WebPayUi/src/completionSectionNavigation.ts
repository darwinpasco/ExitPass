import { RefObject, useEffect, useRef } from "react";

export function useCompletionSectionNavigation<T extends HTMLElement>(
  completionIdentity: string | null | undefined
): RefObject<T | null> {
  const targetRef = useRef<T>(null);
  const lastNavigatedIdentityRef = useRef<string | null>(null);

  useEffect(() => {
    const normalizedIdentity = completionIdentity?.trim() ?? "";
    if (!normalizedIdentity) {
      lastNavigatedIdentityRef.current = null;
      return;
    }

    if (lastNavigatedIdentityRef.current === normalizedIdentity) {
      return;
    }

    const target = targetRef.current;
    if (!target) {
      return;
    }

    lastNavigatedIdentityRef.current = normalizedIdentity;
    const reducedMotion = typeof window.matchMedia === "function" &&
      window.matchMedia("(prefers-reduced-motion: reduce)").matches;

    target.focus({ preventScroll: true });
    target.scrollIntoView({
      behavior: reducedMotion ? "auto" : "smooth",
      block: "start"
    });
  }, [completionIdentity]);

  return targetRef;
}
