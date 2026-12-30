import { useCallback, useEffect, useRef, useState } from "react";
import type { RefObject } from "react";
import { useLatest } from "./useLatest";

/** How close to the bottom, in pixels, still counts as being at the bottom. */
const BOTTOM_MARGIN = 40;

const distanceFromBottom = (el: HTMLElement) => el.scrollHeight - el.scrollTop - el.clientHeight;

// `scrollHeight` and `clientHeight` are rounded and `scrollTop` is not, so with display scaling the
// distance at the real bottom can be over 1 px.
const atBottom = (el: HTMLElement) => distanceFromBottom(el) < 2;

/** Where `target` stands in the view of `scroller`. */
const topInView = (scroller: HTMLElement, target: HTMLElement) =>
  target.getBoundingClientRect().top - scroller.getBoundingClientRect().top;

/**
 * Keeps a scrolling view on its newest content, but only while the reader is at the bottom.
 * Scrolling up stops it following, so streaming content no longer drags the reader back down;
 * only a scroll that lowers `scrollTop` (the reader moving up) counts, never content growing
 * under the view;
 * `showJump` then says there is something below, and `jumpToBottom` (or scrolling back down)
 * turns following on again. `reveal` shows one element of the content and holds it where it is,
 * whatever grows above it, until the reader scrolls or jumps to the bottom.
 * `onReaderScroll` is called when the reader moves the view.
 *
 * `scrollerRef` is the element that scrolls and `contentRef` the one inside it that grows. While
 * `active` is false (a hidden tab or panel) nothing is followed; on becoming active the view
 * returns to the bottom if it was following, otherwise to where the reader left it.
 * Changing `resetKey` (another chat, whose elements replace the old ones) attaches to the new
 * elements and starts following again.
 */
export function useFollowBottom(
  scrollerRef: RefObject<HTMLElement | null>,
  contentRef: RefObject<HTMLElement | null>,
  {
    active = true,
    resetKey,
    onReaderScroll,
  }: { active?: boolean; resetKey?: unknown; onReaderScroll?: () => void } = {},
) {
  const followingRef = useRef(true);
  const savedScrollTop = useRef(0);
  const lastScrollTop = useRef(0);
  const [showJump, setShowJump] = useState(false);
  const heldRef = useRef<{ target: HTMLElement; top: number } | null>(null);
  const onReaderScrollRef = useLatest(onReaderScroll);

  const release = useCallback(() => {
    if (!heldRef.current) return;
    heldRef.current = null;
    scrollerRef.current?.style.removeProperty("overflow-anchor");
  }, [scrollerRef]);

  // Whether the view is somewhere this hook did not put it. Shrinking content clamping it to the
  // bottom does not count.
  const readerMoved = useCallback(
    (scroller: HTMLElement) =>
      scroller.scrollTop !== lastScrollTop.current &&
      !(atBottom(scroller) && scroller.scrollTop < lastScrollTop.current),
    [],
  );

  const keepPlace = useCallback(() => {
    const scroller = scrollerRef.current;
    const held = heldRef.current;
    // A hidden view measures nothing, and a reader's scroll whose event has yet to run wins.
    if (!scroller || !held || scroller.clientHeight === 0 || readerMoved(scroller)) return;
    if (!held.target.isConnected) return release();
    scroller.scrollTop += topInView(scroller, held.target) - held.top;
    lastScrollTop.current = scroller.scrollTop;
    savedScrollTop.current = scroller.scrollTop;
  }, [scrollerRef, readerMoved, release]);

  const toBottom = useCallback(() => {
    const scroller = scrollerRef.current;
    if (!scroller) return;
    // `scrollTo` is absent in jsdom, so guard the call rather than assume it exists.
    scroller.scrollTo?.({ top: scroller.scrollHeight });
    // What the view really moved to, so the scroll event this causes is not read as the reader
    // moving up after the content shrank (the browser clamped `scrollTop`) and then grew.
    lastScrollTop.current = scroller.scrollTop;
  }, [scrollerRef]);

  // With nothing below there is nothing to jump to, however the view got there. A revealed element
  // is still held where it is.
  const settleAtBottom = useCallback(() => {
    const scroller = scrollerRef.current;
    if (!scroller || scroller.clientHeight === 0 || !atBottom(scroller)) return;
    if (!heldRef.current) followingRef.current = true;
    setShowJump(false);
  }, [scrollerRef]);

  // Call when the content changed: follows it if the reader is at the bottom, otherwise flags
  // that there is more below.
  const contentChanged = useCallback(() => {
    const scroller = scrollerRef.current;
    if (followingRef.current) return toBottom();
    keepPlace();
    settleAtBottom();
    if (!scroller || scroller.clientHeight === 0 || !atBottom(scroller)) setShowJump(true);
  }, [scrollerRef, toBottom, keepPlace, settleAtBottom]);

  const jumpToBottom = useCallback(() => {
    release();
    followingRef.current = true;
    setShowJump(false);
    toBottom();
  }, [release, toBottom]);

  const stopFollowing = useCallback(() => {
    followingRef.current = false;
  }, []);

  // Centred, or from its top when it is taller than the view.
  const reveal = useCallback(
    (target: HTMLElement) => {
      const scroller = scrollerRef.current;
      if (!scroller) return;
      release();
      followingRef.current = false;
      // `scrollIntoView` is absent in jsdom.
      target.scrollIntoView?.({
        block: target.offsetHeight > scroller.clientHeight ? "start" : "center",
      });
      lastScrollTop.current = scroller.scrollTop;
      savedScrollTop.current = scroller.scrollTop;
      setShowJump(!atBottom(scroller));
      heldRef.current = { target, top: topInView(scroller, target) };
      // The browser's own anchoring would move the view too, and pass for the reader doing it.
      scroller.style.setProperty("overflow-anchor", "none");
    },
    [scrollerRef, release],
  );

  useEffect(() => {
    release();
    followingRef.current = true;
    setShowJump(false);
  }, [resetKey, release]);

  useEffect(() => {
    const scroller = scrollerRef.current;
    const content = contentRef.current;
    if (!active || !scroller) return;
    const onScroll = () => {
      // The event of a `reveal`'s own scroll, which must not resume following at the bottom.
      if (!followingRef.current && scroller.scrollTop === lastScrollTop.current) return;
      if (readerMoved(scroller)) {
        release();
        onReaderScrollRef.current?.();
      }
      const gap = distanceFromBottom(scroller);
      // Content growing never lowers `scrollTop`, so only a lower value means the reader scrolled
      // up, even by a few pixels. Landing exactly on the bottom comes first: a shrinking view
      // clamps `scrollTop` down to the bottom, which is not the reader moving up.
      if (atBottom(scroller)) {
        followingRef.current = true;
      } else if (scroller.scrollTop < lastScrollTop.current) {
        followingRef.current = false;
      } else if (gap < BOTTOM_MARGIN) {
        followingRef.current = true;
      }
      if (followingRef.current) setShowJump(false);
      lastScrollTop.current = scroller.scrollTop;
      savedScrollTop.current = scroller.scrollTop;
    };
    if (followingRef.current) toBottom();
    else scroller.scrollTo?.({ top: savedScrollTop.current });
    // Where that put the view, so it is not read as the reader scrolling.
    lastScrollTop.current = scroller.scrollTop;
    scroller.addEventListener("scroll", onScroll);
    const ro = typeof ResizeObserver !== "undefined" ? new ResizeObserver(contentChanged) : null;
    if (content) ro?.observe(content);
    // The view's own height changing (the composer growing) keeps it at the bottom while following.
    const viewRo =
      typeof ResizeObserver !== "undefined"
        ? new ResizeObserver(() => {
            if (followingRef.current) return toBottom();
            keepPlace();
            settleAtBottom();
          })
        : null;
    viewRo?.observe(scroller);
    return () => {
      scroller.removeEventListener("scroll", onScroll);
      ro?.disconnect();
      viewRo?.disconnect();
    };
  }, [
    active,
    resetKey,
    scrollerRef,
    contentRef,
    toBottom,
    contentChanged,
    keepPlace,
    settleAtBottom,
    readerMoved,
    release,
    onReaderScrollRef,
  ]);

  return { showJump, jumpToBottom, stopFollowing, contentChanged, reveal };
}
