import { act, cleanup, fireEvent, render, screen } from "@testing-library/react";
import { useRef } from "react";
import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { useFollowBottom } from "./useFollowBottom";

const observers = new Set<ResizeObserverCallback>();
/** The scroller's measured box; jsdom measures everything as 0. */
let scrollHeight = 1000;
const clientHeight = 300;

function Harness({ active = true, resetKey }: { active?: boolean; resetKey?: string }) {
  const scrollerRef = useRef<HTMLDivElement | null>(null);
  const contentRef = useRef<HTMLDivElement | null>(null);
  const { showJump, jumpToBottom } = useFollowBottom(scrollerRef, contentRef, { active, resetKey });
  return (
    <div data-testid="scroller" ref={scrollerRef}>
      <div ref={contentRef}>content</div>
      {showJump && <button onClick={jumpToBottom}>↓ New messages</button>}
    </div>
  );
}

let scrollTo: ReturnType<typeof vi.fn>;
let scroller: HTMLElement;

function setup(props: Parameters<typeof Harness>[0] = {}) {
  const view = render(<Harness {...props} />);
  scroller = screen.getByTestId("scroller");
  Object.defineProperty(scroller, "scrollHeight", { configurable: true, get: () => scrollHeight });
  Object.defineProperty(scroller, "clientHeight", { configurable: true, get: () => clientHeight });
  return view;
}

function scrollToTop(top: number) {
  Object.defineProperty(scroller, "scrollTop", { configurable: true, writable: true, value: top });
  fireEvent.scroll(scroller);
}

function contentGrows() {
  scrollHeight += 200;
  act(() => observers.forEach((cb) => cb([], {} as ResizeObserver)));
}

beforeEach(() => {
  scrollHeight = 1000;
  observers.clear();
  scrollTo = vi.fn();
  HTMLElement.prototype.scrollTo = scrollTo as unknown as typeof HTMLElement.prototype.scrollTo;
  vi.stubGlobal(
    "ResizeObserver",
    class {
      private cb: ResizeObserverCallback;
      constructor(cb: ResizeObserverCallback) {
        this.cb = cb;
      }
      observe() {
        observers.add(this.cb);
      }
      unobserve() {}
      disconnect() {
        observers.delete(this.cb);
      }
    },
  );
});

afterEach(() => {
  cleanup();
  delete (HTMLElement.prototype as Partial<HTMLElement>).scrollTo;
  vi.unstubAllGlobals();
});

describe("useFollowBottom", () => {
  test("at the bottom, new content is followed", () => {
    setup();
    scrollTo.mockClear();
    scrollToTop(1000 - clientHeight - 10);
    contentGrows();
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 1200 });
    expect(screen.queryByText("↓ New messages")).toBeNull();
  });

  test("scrolled up, new content leaves the position and shows the button", () => {
    setup();
    scrollToTop(100);
    scrollTo.mockClear();
    contentGrows();
    expect(scrollTo).not.toHaveBeenCalled();
    expect(screen.getByText("↓ New messages")).toBeTruthy();
  });

  test("the button jumps to the bottom and turns following back on", () => {
    setup();
    scrollToTop(100);
    contentGrows();
    fireEvent.click(screen.getByText("↓ New messages"));
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 1200 });
    expect(screen.queryByText("↓ New messages")).toBeNull();
    contentGrows();
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 1400 });
  });

  test("scrolling back to the bottom turns following on and hides the button", () => {
    setup();
    scrollToTop(100);
    contentGrows();
    scrollToTop(1200 - clientHeight);
    expect(screen.queryByText("↓ New messages")).toBeNull();
    contentGrows();
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 1400 });
  });

  test("a new reset key follows again", () => {
    const view = setup();
    scrollToTop(100);
    view.rerender(<Harness resetKey="b" />);
    scrollTo.mockClear();
    contentGrows();
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 1200 });
  });

  test("coming back on screen restores the place the reader left", () => {
    const view = setup();
    scrollToTop(100);
    view.rerender(<Harness active={false} />);
    scrollTo.mockClear();
    view.rerender(<Harness active={true} />);
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 100 });
  });
});
