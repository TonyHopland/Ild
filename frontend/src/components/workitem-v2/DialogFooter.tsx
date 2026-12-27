import { useLayoutEffect, useRef, type ReactNode } from "react";
import { FAB_SIZE, useShownFab, type Point } from "../chatPlacement";

const GAP = 8;

/**
 * The chat button stays above open dialogs, wherever the user put it. The footer
 * gives up room on that side only while the button lies over something in it.
 */
function keepClearOf(footer: HTMLElement, fab: Point | null) {
  // Always measured unpadded, so the answer cannot depend on the previous one.
  footer.style.paddingLeft = footer.style.paddingRight = "";
  if (!fab) return;
  const right = fab.x + FAB_SIZE;
  const bottom = fab.y + FAB_SIZE;
  const covered = Array.from(footer.children).some((child) => {
    if (child.classList.contains("wiv2-footer-spacer")) return false;
    const box = child.getBoundingClientRect();
    return box.left < right && fab.x < box.right && box.top < bottom && fab.y < box.bottom;
  });
  if (!covered) return;
  const box = footer.getBoundingClientRect();
  if (fab.x + right > box.left + box.right) {
    footer.style.paddingRight = `${box.right - fab.x + GAP}px`;
  } else {
    footer.style.paddingLeft = `${right - box.left + GAP}px`;
  }
}

export default function DialogFooter({ children }: { children: ReactNode }) {
  const ref = useRef<HTMLDivElement>(null);
  const fab = useShownFab();
  useLayoutEffect(() => {
    keepClearOf(ref.current!, fab);
  });
  useLayoutEffect(() => {
    const footer = ref.current!;
    const measure = () => keepClearOf(footer, fab);
    const observer = new ResizeObserver(measure);
    observer.observe(footer, { box: "border-box" });
    window.addEventListener("resize", measure);
    return () => {
      observer.disconnect();
      window.removeEventListener("resize", measure);
    };
  }, [fab]);
  return (
    <div className="wiv2-footer" ref={ref}>
      {children}
    </div>
  );
}
