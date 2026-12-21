import { useCallback, useEffect, useRef, useState } from "react";
import type { RefObject } from "react";

/** How close to the bottom, in pixels, still counts as being at the bottom. */
const BOTTOM_MARGIN = 40;

/**
 * Keeps a scrolling view on its newest content, but only while the reader is at the bottom.
 * Scrolling up stops it following, so streaming content no longer drags the reader back down;
 * only a scroll that lowers `scrollTop` (the reader moving up) counts, never content growing
 * under the view;
 * `showJump` then says there is something below, and `jumpToBottom` (or scrolling back down)
 * turns following on again.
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
  { active = true, resetKey }: { active?: boolean; resetKey?: unknown } = {},
) {
  const followingRef = useRef(true);
  const savedScrollTop = useRef(0);
  const lastScrollTop = useRef(0);
  const [showJump, setShowJump] = useState(false);

  const toBottom = useCallback(() => {
    const scroller = scrollerRef.current;
    if (!scroller) return;
    // `scrollTo` is absent in jsdom, so guard the call rather than assume it exists.
    scroller.scrollTo?.({ top: scroller.scrollHeight });
    // What the view really moved to, so the scroll event this causes is not read as the reader
    // moving up after the content shrank (the browser clamped `scrollTop`) and then grew.
    lastScrollTop.current = scroller.scrollTop;
  }, [scrollerRef]);

  // Call when the content changed: follows it if the reader is at the bottom, otherwise flags
  // that there is more below.
  const contentChanged = useCallback(() => {
    if (followingRef.current) toBottom();
    else setShowJump(true);
  }, [toBottom]);

  const jumpToBottom = useCallback(() => {
    followingRef.current = true;
    setShowJump(false);
    toBottom();
  }, [toBottom]);

  const stopFollowing = useCallback(() => {
    followingRef.current = false;
  }, []);

  useEffect(() => {
    followingRef.current = true;
    setShowJump(false);
  }, [resetKey]);

  useEffect(() => {
    const scroller = scrollerRef.current;
    const content = contentRef.current;
    if (!active || !scroller) return;
    const onScroll = () => {
      const gap = scroller.scrollHeight - scroller.scrollTop - scroller.clientHeight;
      // Content growing never lowers `scrollTop`, so only a lower value means the reader scrolled
      // up, even by a few pixels. Landing exactly on the bottom comes first: a shrinking view
      // clamps `scrollTop` down to the bottom, which is not the reader moving up.
      if (gap < 1) {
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
    lastScrollTop.current = scroller.scrollTop;
    if (followingRef.current) toBottom();
    else scroller.scrollTo?.({ top: savedScrollTop.current });
    scroller.addEventListener("scroll", onScroll);
    const ro = typeof ResizeObserver !== "undefined" ? new ResizeObserver(contentChanged) : null;
    if (content) ro?.observe(content);
    // The view's own height changing (the composer growing) keeps it at the bottom while following.
    const viewRo =
      typeof ResizeObserver !== "undefined"
        ? new ResizeObserver(() => {
            if (followingRef.current) toBottom();
          })
        : null;
    viewRo?.observe(scroller);
    return () => {
      scroller.removeEventListener("scroll", onScroll);
      ro?.disconnect();
      viewRo?.disconnect();
    };
  }, [active, resetKey, scrollerRef, contentRef, toBottom, contentChanged]);

  return { showJump, jumpToBottom, stopFollowing, contentChanged };
}
