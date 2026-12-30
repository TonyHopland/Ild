import { useCallback, useEffect, useId, useLayoutEffect, useRef, useState } from "react";
import { useMatch } from "react-router";
import { setChatEnabled, useChatEnabled } from "../hooks/useChatEnabled";
import { usePreferencesLoaded } from "../utils/userPreferences";
import { useIsMobile } from "../hooks/useIsMobile";
import {
  DEFAULT_PANEL_SIZE,
  clampFabPosition,
  clampPanelSize,
  isOverRemoveSpot,
  loadFabPosition,
  publishShownFab,
  loadPanelPosition,
  loadPanelSize,
  loadSidebarOpen,
  panelPosition,
  removeSpot,
  renderedFabPosition,
  saveFabPosition,
  savePanelPosition,
  savePanelSize,
  saveSidebarOpen,
  FAB_SIZE,
  SIDEBAR_SIDE_BY_SIDE_MIN_WIDTH,
  viewportSize,
  type Point,
  type Size,
} from "./chatPlacement";
import { useChatInbox } from "./ChatInbox";
import { UnreadDot } from "./ChatMarks";
import ChatWorkspace from "./ChatWorkspace";
import ChatStatusIcons from "./ChatStatusIcons";
import Icon from "./Icon";
import "./ChatBubble.css";

// Treat tiny pointer movements as a click, not a drag, so the icon still opens
// the panel when tapped.
const DRAG_THRESHOLD_PX = 4;
const REMOVED_NOTICE_MS = 8000;

/**
 * Persistent chat bubble (ADR-0010) with retained chat history (ADR-0013).
 * Mounted globally so it survives navigation; chats live server-side. The bubble
 * lists the user's past chats and resumes any of them with its full transcript;
 * chats are retained until explicitly deleted (per-chat or "delete all").
 *
 * The Chat tab shows chat full screen, so the bubble shows nothing there, and its
 * chat is not mounted: the same chat is never on screen twice. Its frame stays, so
 * it comes back as it was left, on the chat the tab had open.
 */
export default function ChatBubble() {
  // Where the icon sits, how big the panel is and whether it shows at all are
  // the user's preferences: nothing is drawn until they are read, so the icon
  // never shows at its first place only to jump to the user's spot.
  return usePreferencesLoaded() ? <ChatBubbleFrame /> : null;
}

function ChatBubbleFrame() {
  const onChatTab = useMatch("/chat/*") !== null;
  const [open, setOpen] = useState(false);
  const { loaded, unreadCount, activeChatId } = useChatInbox();

  // Placement: a draggable icon position and a resizable panel size. State holds
  // what the user chose and only a drag or resize changes it; what is drawn is
  // that choice clamped to the current viewport, so a window that shrinks for a
  // moment never overwrites it.
  const chatEnabled = useChatEnabled();
  const [vp, setVp] = useState<Size>(viewportSize);
  // null until the user drags the icon: it then sits at its first place. A phone and a wide screen
  // each keep their own, or a spot chosen on one would land on the other's controls.
  const [chosenFabs, setChosenFabs] = useState(() => ({
    wide: loadFabPosition(),
    phone: loadFabPosition(true),
  }));
  // Set while the icon is being dragged: whether letting go now would remove it.
  const [drag, setDrag] = useState<{ removes: boolean } | null>(null);
  const [removed, setRemoved] = useState(false);
  const [chosenSize, setChosenSize] = useState<Size>(loadPanelSize);
  // The panel's own position once the user drags its header; until then it stays
  // anchored to the icon (null).
  const [panelOverride, setPanelOverride] = useState<Point | null>(loadPanelPosition);
  const isMobile = useIsMobile();
  const layout = isMobile ? "phone" : "wide";
  const chosenFab = chosenFabs[layout];
  const fabPos = renderedFabPosition(chosenFab, vp, isMobile);
  const panelSize = clampPanelSize(chosenSize, vp);
  const fabShown = chatEnabled && !open && !onChatTab;
  useLayoutEffect(() => {
    publishShownFab(fabShown ? { x: fabPos.x, y: fabPos.y } : null);
  }, [fabShown, fabPos.x, fabPos.y]);
  useLayoutEffect(() => () => publishShownFab(null), []);
  // Set while a drag exceeds the threshold so the trailing click does not also
  // open the panel.
  const draggedRef = useRef(false);
  // Latest drawn panel size, read by callbacks that should not re-subscribe on
  // every size change.
  const panelSizeRef = useRef(panelSize);
  panelSizeRef.current = panelSize;

  // The chat list: beside the chat in a wide panel, in place of it in a narrow one.
  // Stored only when the user opens or closes it, so until then each load picks the
  // default from the panel's width.
  const [sidebarOpen, setSidebarOpenState] = useState(() => loadSidebarOpen(panelSize.width));
  const setSidebarOpen = useCallback((next: boolean) => {
    setSidebarOpenState(next);
    saveSidebarOpen(next);
  }, []);
  const wide = panelSize.width >= SIDEBAR_SIDE_BY_SIDE_MIN_WIDTH;
  const unreadBadgeId = useId();
  const chatCovered = sidebarOpen && !wide;

  // Persist what the user chose; a window resize only redraws. The icon's spot is saved where a
  // drag ends, so the spot it is removed at never is.
  useEffect(() => {
    // The default size is not a choice, so a bubble never resized stores nothing.
    if (chosenSize !== DEFAULT_PANEL_SIZE) savePanelSize(chosenSize);
  }, [chosenSize]);
  useEffect(() => {
    if (panelOverride) savePanelPosition(panelOverride);
  }, [panelOverride]);
  useEffect(() => {
    const onResize = () => setVp(viewportSize());
    window.addEventListener("resize", onResize);
    return () => window.removeEventListener("resize", onResize);
  }, []);

  const startDrag = useCallback(
    (e: React.PointerEvent) => {
      draggedRef.current = false;
      const { pointerId } = e;
      const origin = { px: e.clientX, py: e.clientY, ox: fabPos.x, oy: fabPos.y };
      const before = chosenFab;
      let at: Point | null = null;
      const choose = (spot: Point | null) => setChosenFabs((fabs) => ({ ...fabs, [layout]: spot }));
      const onMove = (ev: PointerEvent) => {
        if (ev.pointerId !== pointerId) return;
        const dx = ev.clientX - origin.px;
        const dy = ev.clientY - origin.py;
        if (!at && Math.abs(dx) <= DRAG_THRESHOLD_PX && Math.abs(dy) <= DRAG_THRESHOLD_PX) return;
        draggedRef.current = true;
        const now = viewportSize();
        at = clampFabPosition({ x: origin.ox + dx, y: origin.oy + dy }, now);
        choose(at);
        setDrag({ removes: isOverRemoveSpot(at, now) });
      };
      const end = () => {
        window.removeEventListener("pointermove", onMove);
        window.removeEventListener("pointerup", onUp);
        window.removeEventListener("pointercancel", onCancel);
        setDrag(null);
      };
      const onUp = (ev: PointerEvent) => {
        if (ev.pointerId !== pointerId) return;
        end();
        if (!at) return;
        if (!isOverRemoveSpot(at, viewportSize())) {
          saveFabPosition(at, layout === "phone");
          return;
        }
        choose(null);
        saveFabPosition(null, layout === "phone");
        setChatEnabled(false);
        setRemoved(true);
      };
      const onCancel = (ev: PointerEvent) => {
        if (ev.pointerId !== pointerId) return;
        end();
        choose(before);
      };
      window.addEventListener("pointermove", onMove);
      window.addEventListener("pointerup", onUp);
      window.addEventListener("pointercancel", onCancel);
    },
    [fabPos.x, fabPos.y, chosenFab, layout],
  );

  useEffect(() => {
    if (!removed) return;
    const timer = setTimeout(() => setRemoved(false), REMOVED_NOTICE_MS);
    return () => clearTimeout(timer);
  }, [removed]);

  const startResize = useCallback(
    (e: React.PointerEvent) => {
      e.preventDefault();
      const origin = { px: e.clientX, py: e.clientY, w: panelSize.width, h: panelSize.height };
      const onMove = (ev: PointerEvent) => {
        const now = viewportSize();
        const next = clampPanelSize(
          {
            width: origin.w + (ev.clientX - origin.px),
            height: origin.h + (ev.clientY - origin.py),
          },
          now,
        );
        setChosenSize(next);
        // Keep a moved panel on-screen as it grows toward the viewport edge.
        setPanelOverride((p) => (p ? panelPosition(p, next, now) : p));
      };
      const onUp = () => {
        window.removeEventListener("pointermove", onMove);
        window.removeEventListener("pointerup", onUp);
      };
      window.addEventListener("pointermove", onMove);
      window.addEventListener("pointerup", onUp);
    },
    [panelSize.width, panelSize.height],
  );

  const startHeaderDrag = useCallback(
    (e: React.PointerEvent) => {
      // Let the header's own controls (chat list, close) work without dragging.
      if ((e.target as HTMLElement).closest("button, input")) return;
      const base = panelOverride ?? panelPosition(fabPos, panelSize, viewportSize());
      const origin = { px: e.clientX, py: e.clientY, ox: base.x, oy: base.y };
      const onMove = (ev: PointerEvent) => {
        setPanelOverride(
          panelPosition(
            { x: origin.ox + (ev.clientX - origin.px), y: origin.oy + (ev.clientY - origin.py) },
            panelSize,
            viewportSize(),
          ),
        );
      };
      const onUp = () => {
        window.removeEventListener("pointermove", onMove);
        window.removeEventListener("pointerup", onUp);
      };
      window.addEventListener("pointermove", onMove);
      window.addEventListener("pointerup", onUp);
    },
    [panelOverride, fabPos, panelSize],
  );

  const openPanel = useCallback(() => {
    setOpen(true);
  }, []);

  const onFabClick = useCallback(() => {
    // Swallow the click that ends a drag; a genuine click re-arms and opens.
    if (draggedRef.current) {
      draggedRef.current = false;
      return;
    }
    openPanel();
  }, [openPanel]);

  // A narrow panel's list gives way to the chat it has put on screen.
  const foldNarrowList = useCallback(() => {
    if (panelSizeRef.current.width < SIDEBAR_SIDE_BY_SIDE_MIN_WIDTH) setSidebarOpen(false);
  }, [setSidebarOpen]);

  if (onChatTab) return null;

  const spot = removeSpot(vp);
  const spotCentre = { left: spot.x + FAB_SIZE / 2, top: spot.y + FAB_SIZE / 2 };

  return (
    <>
      {drag && (
        <div
          className={`chat-remove-target${drag.removes ? " is-armed" : ""}`}
          style={spotCentre}
          data-testid="chat-remove-target"
        >
          <Icon name="close" />
          {drag.removes ? "Release to remove" : "Remove"}
        </div>
      )}
      {removed && !chatEnabled && (
        <div className="chat-removed-notice" role="status">
          Chat button removed. You can turn AI chat bubble on again in User settings.
        </div>
      )}
      <ChatWorkspace
        initialChatId={activeChatId}
        routeContext
        shown={chatEnabled && open}
        covered={chatCovered}
        sidebarShown={sidebarOpen}
        sidebarPlace="bubble"
        onChatShown={foldNarrowList}
      >
        {({
          title,
          permissions,
          followedCount,
          overrideWorkItemPermissions,
          error,
          sidebar,
          content,
        }) => {
          if (!chatEnabled) {
            return null;
          }

          if (!open) {
            return (
              <button
                type="button"
                className="chat-bubble-fab"
                aria-label="Open chat"
                style={{ left: fabPos.x, top: fabPos.y }}
                onPointerDown={startDrag}
                onClick={onFabClick}
              >
                <Icon name="chat" size={24} />
                {unreadCount > 0 && <UnreadDot />}
              </button>
            );
          }

          const panelPos = panelPosition(panelOverride ?? fabPos, panelSize, vp);
          // The button's name stays "Chat list"; the badge reaches screen readers as its description.
          const showUnreadBadge = !sidebarOpen && unreadCount > 0;

          return (
            <div
              // A phone shows the chat as a full-screen sheet that neither moves nor resizes.
              className={`chat-panel${isMobile ? " chat-panel--sheet" : ""}`}
              role="dialog"
              aria-label="AI chat"
              // A click on its plain text then puts the keyboard here, not on the page behind.
              tabIndex={-1}
              style={
                isMobile
                  ? undefined
                  : {
                      left: panelPos.x,
                      top: panelPos.y,
                      width: panelSize.width,
                      height: panelSize.height,
                    }
              }
            >
              <div
                className="chat-panel-header"
                onPointerDown={isMobile ? undefined : startHeaderDrag}
              >
                <button
                  type="button"
                  className="chat-link-btn chat-sidebar-toggle"
                  aria-label="Chat list"
                  aria-expanded={sidebarOpen}
                  aria-describedby={showUnreadBadge ? unreadBadgeId : undefined}
                  onClick={() => setSidebarOpen(!sidebarOpen)}
                >
                  <Icon name="menu" />
                  {showUnreadBadge && (
                    <span id={unreadBadgeId} className="chat-sidebar-badge count-badge">
                      {unreadCount}
                    </span>
                  )}
                </button>
                <div className="chat-panel-heading">
                  <span className="chat-panel-title" title={title ?? "AI Chat"}>
                    {title ?? "AI Chat"}
                  </span>
                  <ChatStatusIcons
                    permissions={permissions}
                    followedCount={followedCount}
                    overrideWorkItemPermissions={overrideWorkItemPermissions}
                  />
                </div>
                <div className="chat-panel-header-actions">
                  <button
                    type="button"
                    className="chat-link-btn"
                    aria-label="Close chat"
                    onClick={() => setOpen(false)}
                  >
                    ✕
                  </button>
                </div>
              </div>

              {error && <div className="chat-error">{error}</div>}

              {!loaded ? (
                <div className="chat-panel-body chat-muted">Loading…</div>
              ) : (
                <div className="chat-panel-main">
                  {sidebar}
                  {content}
                </div>
              )}

              {!isMobile && (
                <div
                  className="chat-resize-handle"
                  role="button"
                  tabIndex={-1}
                  aria-label="Resize chat"
                  onPointerDown={startResize}
                />
              )}
            </div>
          );
        }}
      </ChatWorkspace>
    </>
  );
}
