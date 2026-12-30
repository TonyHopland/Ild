import { act, cleanup, fireEvent, render, screen } from "@testing-library/react";
import { useRef } from "react";
import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { useFollowBottom } from "./useFollowBottom";

const observers = new Map<ResizeObserverCallback, Element>();
/** The scroller's measured box; jsdom measures everything as 0. */
let scrollHeight = 1000;
let clientHeight = 300;

function Harness({ active = true, resetKey }: { active?: boolean; resetKey?: string }) {
  const scrollerRef = useRef<HTMLDivElement | null>(null);
  const contentRef = useRef<HTMLDivElement | null>(null);
  const { showJump, jumpToBottom, reveal } = useFollowBottom(scrollerRef, contentRef, {
    active,
    resetKey,
  });
  const cardRef = useRef<HTMLDivElement | null>(null);
  return (
    <div data-testid="scroller" ref={scrollerRef}>
      <div ref={contentRef}>content</div>
      <div ref={cardRef} />
      <button onClick={() => reveal(cardRef.current!)}>Reveal</button>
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

/** A reader who is at the bottom scrolls up by `by` pixels, as in a browser. */
function readerScrollsUp(by: number) {
  scrollToTop(scrollHeight - clientHeight);
  scrollToTop(scrollHeight - clientHeight - by);
}

/** Only the observers of the scroller itself fire, as when the composer changes its height. */
function viewResizes() {
  act(() =>
    observers.forEach((el, cb) => {
      if (el === scroller) cb([], {} as ResizeObserver);
    }),
  );
}

function contentGrows() {
  scrollHeight += 200;
  act(() => observers.forEach((_, cb) => cb([], {} as ResizeObserver)));
}

beforeEach(() => {
  scrollHeight = 1000;
  clientHeight = 300;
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
      observe(el: Element) {
        observers.set(this.cb, el);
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
    readerScrollsUp(600);
    scrollTo.mockClear();
    contentGrows();
    expect(scrollTo).not.toHaveBeenCalled();
    expect(screen.getByText("↓ New messages")).toBeTruthy();
  });

  test("the button jumps to the bottom and turns following back on", () => {
    setup();
    readerScrollsUp(600);
    contentGrows();
    fireEvent.click(screen.getByText("↓ New messages"));
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 1200 });
    expect(screen.queryByText("↓ New messages")).toBeNull();
    contentGrows();
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 1400 });
  });

  test("scrolling back to the bottom turns following on and hides the button", () => {
    setup();
    readerScrollsUp(600);
    contentGrows();
    scrollToTop(1200 - clientHeight);
    expect(screen.queryByText("↓ New messages")).toBeNull();
    contentGrows();
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 1400 });
  });

  test("content growing between the scroll and its scroll event keeps following", () => {
    setup();
    scrollToTop(scrollHeight - clientHeight);
    scrollTo.mockClear();
    // The view scrolled to the bottom; before that scroll event ran, a tall chunk was added.
    scrollHeight += 200;
    fireEvent.scroll(scroller);
    contentGrows();
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 1400 });
    expect(screen.queryByText("↓ New messages")).toBeNull();
  });

  test("scrolling up even a little stops following until the reader is back at the bottom", () => {
    setup();
    readerScrollsUp(5);
    scrollTo.mockClear();
    contentGrows();
    expect(scrollTo).not.toHaveBeenCalled();
    expect(screen.getByText("↓ New messages")).toBeTruthy();
    scrollToTop(scrollHeight - clientHeight);
    expect(screen.queryByText("↓ New messages")).toBeNull();
    contentGrows();
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 1400 });
  });

  test("content shrinking so the browser clamps scrollTop to the bottom keeps following", () => {
    setup();
    scrollToTop(scrollHeight - clientHeight);
    scrollHeight = 800;
    scrollToTop(scrollHeight - clientHeight);
    scrollTo.mockClear();
    contentGrows();
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 1000 });
    expect(screen.queryByText("↓ New messages")).toBeNull();
  });

  test("content shrinking and then growing before the clamp's scroll event keeps following", () => {
    setup();
    scrollToTop(scrollHeight - clientHeight);
    // The content shrinks; the browser clamps scrollTop, and that scroll event is still queued.
    scrollHeight = 900;
    scroller.scrollTop = scrollHeight - clientHeight;
    act(() => observers.forEach((_, cb) => cb([], {} as ResizeObserver)));
    // More content is committed before the event runs.
    scrollHeight += 100;
    fireEvent.scroll(scroller);
    scrollTo.mockClear();
    contentGrows();
    expect(scrollTo).toHaveBeenCalledWith({ top: 1200 });
    expect(screen.queryByText("↓ New messages")).toBeNull();
  });

  test("the view itself resizing keeps the bottom only while following", () => {
    setup();
    scrollToTop(scrollHeight - clientHeight);
    scrollTo.mockClear();
    viewResizes();
    expect(scrollTo).toHaveBeenCalledWith({ top: 1000 });
    readerScrollsUp(50);
    scrollTo.mockClear();
    viewResizes();
    expect(scrollTo).not.toHaveBeenCalled();
    expect(screen.queryByText("↓ New messages")).toBeNull();
  });

  test("the view growing until nothing is below drops the button and follows again", () => {
    setup();
    readerScrollsUp(600);
    contentGrows();
    // The reader's place is now the bottom, so no scroll event fires.
    clientHeight = scrollHeight - scroller.scrollTop;
    viewResizes();
    expect(screen.queryByText("↓ New messages")).toBeNull();
    contentGrows();
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 1400 });
  });

  test("a bottom that display scaling leaves over 1 px away is still the bottom", () => {
    setup();
    readerScrollsUp(600);
    contentGrows();
    scrollHeight = scroller.scrollTop + clientHeight + 1.4;
    act(() => observers.forEach((_, cb) => cb([], {} as ResizeObserver)));
    expect(screen.queryByText("↓ New messages")).toBeNull();
    contentGrows();
    expect(scrollTo).toHaveBeenLastCalledWith({ top: scrollHeight });
  });

  test.each([
    ["near the bottom", 20, true],
    ["at the bottom", 0, false],
  ])("a revealed element %s is not scrolled away from", (_, below, jump) => {
    setup();
    scrollToTop(scrollHeight - clientHeight);
    // What scrolling the element into view does to the scroller.
    HTMLElement.prototype.scrollIntoView = () => {
      scroller.scrollTop = scrollHeight - clientHeight - below;
    };
    try {
      fireEvent.click(screen.getByText("Reveal"));
    } finally {
      delete (HTMLElement.prototype as Partial<HTMLElement>).scrollIntoView;
    }
    fireEvent.scroll(scroller);
    expect(screen.queryByText("↓ New messages") !== null).toBe(jump);
    scrollTo.mockClear();
    viewResizes();
    contentGrows();
    expect(scrollTo).not.toHaveBeenCalled();
    expect(screen.getByText("↓ New messages")).toBeTruthy();
  });

  describe("a revealed element", () => {
    /** The card's place in the content, and so in the view once the scroll is taken off. */
    let cardAt: number;

    function reveal() {
      setup();
      cardAt = 500;
      scrollToTop(scrollHeight - clientHeight);
      HTMLElement.prototype.scrollIntoView = () => {
        scroller.scrollTop = 400;
      };
      Object.defineProperty(HTMLElement.prototype, "getBoundingClientRect", {
        configurable: true,
        value(this: HTMLElement) {
          return { top: this === scroller ? 0 : cardAt - scroller.scrollTop } as DOMRect;
        },
      });
      fireEvent.click(screen.getByText("Reveal"));
      fireEvent.scroll(scroller);
    }

    function growAbove(by: number) {
      cardAt += by;
      contentGrows();
    }

    afterEach(() => {
      delete (HTMLElement.prototype as Partial<HTMLElement>).scrollIntoView;
      delete (HTMLElement.prototype as Partial<HTMLElement>).getBoundingClientRect;
    });

    test("stays where it is while content above it grows", () => {
      reveal();
      growAbove(200);
      fireEvent.scroll(scroller);
      growAbove(100);
      expect(scroller.scrollTop).toBe(700);
    });

    test("is let go once the reader scrolls", () => {
      reveal();
      scrollToTop(350);
      growAbove(200);
      expect(scroller.scrollTop).toBe(350);
    });

    test("is let go when the reader scrolls just before content grows", () => {
      reveal();
      scroller.scrollTop = 350;
      growAbove(200);
      expect(scroller.scrollTop).toBe(350);
    });

    test("is let go on jumping to the bottom", () => {
      reveal();
      growAbove(200);
      expect(scroller.style.getPropertyValue("overflow-anchor")).toBe("none");
      fireEvent.click(screen.getByText("↓ New messages"));
      expect(scroller.style.getPropertyValue("overflow-anchor")).toBe("");
      const at = scroller.scrollTop;
      growAbove(100);
      expect(scroller.scrollTop).toBe(at);
    });
  });

  test("a new reset key follows again", () => {
    const view = setup();
    readerScrollsUp(600);
    view.rerender(<Harness resetKey="b" />);
    scrollTo.mockClear();
    contentGrows();
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 1200 });
  });

  test("coming back on screen restores the place the reader left", () => {
    const view = setup();
    readerScrollsUp(600);
    view.rerender(<Harness active={false} />);
    scrollTo.mockClear();
    view.rerender(<Harness active={true} />);
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 100 });
  });
});
