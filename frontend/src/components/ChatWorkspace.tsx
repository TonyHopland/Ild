import { useCallback, useEffect, useRef, useState } from "react";
import { Link, useMatch } from "react-router";
import JumpToBottomButton from "./JumpToBottomButton";
import { useFollowBottom } from "../hooks/useFollowBottom";
import { useSignalR } from "../hooks/useSignalR";
import { aiAgentService, chatService, type ChatSettingsChange } from "../services/auth";
import type {
  AiAgent,
  ApiError,
  ChatMessage,
  ChatSession,
  ChatSettingChange,
  ActorPermissions,
  ChatListedItem,
  ChatMessageAppendedPayload,
  ChatTurnProgressPayload,
  ChatTurnRetryingPayload,
  ChatTurnStartedPayload,
  ChatTurnCompletedPayload,
  ChatPreparedPayload,
  ChatPreparationFailedPayload,
} from "../types";
import type { RenameChat } from "./ChatRename";
import { useChatInbox } from "./ChatInbox";
import { WorkingDot } from "./ChatMarks";
import ChatSettings from "./ChatSettings";
import ChatSidebar from "./ChatSidebar";
import type { SidebarPlace } from "./chatPlacement";
import ChatTranscript, { type RequestReveal } from "./ChatTranscript";
import type { RequestPosition } from "./requestPlacement";
import { agentLabel } from "../utils/agentLabel";
import { getOpenLoopDocument } from "../utils/openLoopDocument";
import { byTranscriptOrder } from "../utils/transcriptOrder";
import { setCurrentChatSessionId } from "../services/chatSessionStore";
import {
  changeChatSettings,
  dismissChatSettingsErrors,
  endedChatSettingsWrites,
  onChatSettingsWritten,
  rememberWaitingItem,
  useChatSettingsWrites,
  waitingItem,
  writeChatSettings,
  type ChatSettingsIo,
} from "../services/chatSettingsWrites";
import { ROUTES } from "../utils/constants";
import { addedItem } from "./permissions/WorkItemPicker";
import { CHAT_PERMISSIONS, changedActorParts, saveErrorText } from "../utils/actorPermissions";
import "./ChatBubble.css";

// Stands in for the turn a message has just started, between posting it and the
// server naming that turn. A message interrupts rather than queues, so whatever
// turn id we were holding is already stale — and the chat is busy either way.
const PENDING_TURN = "pending";

/** A first message that could not be sent to the chat it started. */
export interface StartFailure {
  draft: string;
  error: string;
}

/**
 * The frame of the transcript, with the chat's settings behind a toggle at its top. Open, the settings lie
 * over the transcript and stay inside the frame (see `.chat-panel-stage` in ChatBubble.css).
 */
export function ChatPanelStage({
  settings,
  children,
  onJumpToBottom,
}: {
  settings: React.ReactNode;
  children: React.ReactNode;
  /** Set while the transcript has content below the view: shows the button that jumps to it. */
  onJumpToBottom?: () => void;
}) {
  const settingsRef = useRef<HTMLDetailsElement>(null);

  // The open settings lie over the transcript, so a press anywhere else folds them away.
  useEffect(() => {
    const onPointerDown = (e: PointerEvent) => {
      const details = settingsRef.current;
      if (details?.open && !details.contains(e.target as Node)) details.open = false;
    };
    document.addEventListener("pointerdown", onPointerDown);
    return () => document.removeEventListener("pointerdown", onPointerDown);
  }, []);

  return (
    <div className="chat-panel-stage">
      <details
        className="chat-settings"
        ref={settingsRef}
        onKeyDown={(e) => {
          if (e.key !== "Escape" || !e.currentTarget.open) return;
          e.stopPropagation();
          e.currentTarget.open = false;
          e.currentTarget.querySelector("summary")?.focus();
        }}
      >
        <summary>Chat settings</summary>
        {settings}
      </details>
      {children}
      {onJumpToBottom && (
        <JumpToBottomButton className="chat-jump-bottom" onClick={onJumpToBottom} />
      )}
    </div>
  );
}

/**
 * The message box and its buttons, the same in the open chat and in the new chat.
 * Grows with what is typed; Enter sends, Shift+Enter adds a line, as in a run's
 * feedback box.
 */
function ChatComposer({
  draft,
  setDraft,
  onSend,
  sendDisabled = false,
  leading,
  stop,
}: {
  draft: string;
  setDraft: (draft: string) => void;
  /** Called with the trimmed message; the caller decides what becomes of the draft. */
  onSend: (content: string) => void;
  sendDisabled?: boolean;
  /** Something small before the box, such as the agent picker of a new chat. */
  leading?: React.ReactNode;
  /** The Stop button, offered only while a turn is in flight. */
  stop?: { stopping: boolean; onStop: () => void };
}) {
  return (
    <form
      className="chat-input-row"
      onSubmit={(e) => {
        e.preventDefault();
        const content = draft.trim();
        if (!content || sendDisabled) return;
        onSend(content);
      }}
    >
      {leading}
      <textarea
        className="chat-input"
        placeholder="Message…"
        value={draft}
        rows={1}
        ref={(box) => {
          // Sent, the draft is empty and the box goes back to one line.
          if (box && draft === "") box.style.height = "";
        }}
        onChange={(e) => {
          setDraft(e.target.value);
          e.target.style.height = "auto";
          e.target.style.height = `${Math.min(e.target.scrollHeight, 160)}px`;
        }}
        onKeyDown={(e) => {
          const composing = e.nativeEvent.isComposing || e.nativeEvent.keyCode === 229;
          if (e.key !== "Enter" || e.shiftKey || composing) return;
          e.preventDefault();
          e.currentTarget.form?.requestSubmit();
        }}
        aria-label="Chat message"
      />
      {stop && (
        <button
          type="button"
          className="chat-stop-btn"
          aria-label="Stop"
          disabled={stop.stopping}
          onClick={stop.onStop}
        >
          <svg viewBox="0 0 16 16" width="12" height="12" aria-hidden="true">
            <rect x="0" y="0" width="16" height="16" rx="2" />
          </svg>
        </button>
      )}
      <button type="submit" className="btn btn-primary" disabled={!draft.trim() || sendDisabled}>
        Send
      </button>
    </form>
  );
}

/**
 * Why a chat whose agent was deleted takes no message, with the agents that can
 * carry it on when there are any.
 */
export function ChatMissingAgent({
  providerType,
  replaceable,
  onPick,
}: {
  providerType: string;
  replaceable: boolean;
  onPick: (agentId: string) => Promise<void>;
}) {
  // Null until fetched, so the notice never claims there is no agent before it knows.
  const [agents, setAgents] = useState<AiAgent[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  // Picked, then confirmed: it cannot be undone, and arrow keys change a closed select.
  const [picked, setPicked] = useState("");
  const [changing, setChanging] = useState(false);

  useEffect(() => {
    if (!replaceable) return;
    let cancelled = false;
    aiAgentService
      .getAll()
      .then((all) => {
        if (!cancelled) setAgents(all.filter((a) => sameType(a.providerType, providerType)));
      })
      .catch(() => {
        if (!cancelled) setError("Could not load AI agents.");
      });
    return () => {
      cancelled = true;
    };
  }, [providerType, replaceable]);

  const canPick = replaceable && (agents === null || agents.length > 0);
  return (
    <div className="chat-agent-gone" role="status">
      <span>
        This chat&rsquo;s agent has been deleted.{" "}
        {canPick ? "Pick another agent to carry on." : "Start a new chat to carry on."}
      </span>
      {canPick && (
        <>
          <select
            className="chat-select"
            aria-label="Carry on with agent"
            value={picked}
            disabled={agents === null || changing}
            onChange={(e) => {
              setError(null);
              setPicked(e.target.value);
            }}
          >
            <option value="">Agent…</option>
            {agents?.map((a) => (
              <option key={a.id} value={a.id}>
                {agentLabel(a)}
              </option>
            ))}
          </select>
          <button
            type="button"
            className="btn btn-primary"
            disabled={!picked || changing}
            onClick={() => {
              setChanging(true);
              onPick(picked)
                .catch((err: ApiError) => setError(err?.message ?? "Could not change the agent."))
                .finally(() => setChanging(false));
            }}
          >
            Carry on
          </button>
        </>
      )}
      {error && (
        <span className="chat-agent-gone-error" role="alert">
          {error}
        </span>
      )}
    </div>
  );
}

const sameType = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();

/**
 * A new chat, laid out like an open one: an empty transcript, the message box and the
 * settings folded behind their toggle. Sending the first message starts the chat.
 */
export function ChatStart({
  settings,
  agents,
  agentsLoaded,
  providerId,
  onProviderChange,
  error,
  starting,
  onStart,
  initialDraft = "",
}: {
  settings: React.ReactNode;
  agents: AiAgent[];
  /** Whether the agents have been fetched, so an empty list means none are set up. */
  agentsLoaded: boolean;
  providerId: string;
  onProviderChange: (id: string) => void;
  error: string | null;
  starting: boolean;
  /** Starts the chat and sends the message; resolves true once it has, so the draft can go. */
  onStart: (content: string) => Promise<boolean>;
  /** What the message box holds when the form opens. */
  initialDraft?: string;
}) {
  const [draft, setDraft] = useState(initialDraft);
  const noAgents = agentsLoaded && agents.length === 0;

  return (
    <div className="chat-panel-content" role="group" aria-label="New chat">
      <ChatPanelStage settings={settings}>
        <div className="chat-panel-body" />
      </ChatPanelStage>
      {error && (
        <div className="chat-error" role="alert">
          {error}
        </div>
      )}
      {noAgents ? (
        <div className="chat-muted chat-start-hint">
          No AI agents configured. <Link to={ROUTES.AI_PROVIDERS}>Set one up</Link> to start a chat.
        </div>
      ) : (
        <ChatComposer
          draft={draft}
          setDraft={setDraft}
          sendDisabled={starting}
          onSend={(content) =>
            void onStart(content).then((started) => {
              if (started) setDraft("");
            })
          }
          leading={
            <select
              className="chat-select chat-provider-select"
              aria-label="AI agent"
              value={providerId}
              onChange={(e) => onProviderChange(e.target.value)}
            >
              <option value="">Agent…</option>
              {agents.map((a) => (
                <option key={a.id} value={a.id}>
                  {agentLabel(a)}
                </option>
              ))}
            </select>
          }
        />
      )}
    </div>
  );
}

/**
 * The open chat: its transcript and the message being typed. Keyed by the chat, so
 * a draft belongs to the chat it was typed in and goes when the user leaves it. It
 * stays mounted, showing nothing, while the chat list covers a narrow panel, so a
 * resize across the breakpoint keeps the draft.
 */
function ChatConversation({
  chatSessionId,
  covered,
  messages,
  streaming,
  retry,
  revealGlobalProposalId,
  requestReveal,
  onRequestShown,
  scrollToCard,
  busy,
  stopping,
  preparing,
  preparationError,
  settingChanges,
  settings,
  settingsError,
  onDismissSettingsError,
  scrollRef,
  contentRef,
  showJump,
  onJumpToBottom,
  onSend,
  onStop,
  restoredDraft,
  onDraftRestored,
  missingAgent,
}: {
  chatSessionId: string;
  covered: boolean;
  messages: ChatMessage[];
  streaming: string;
  /** The agent is waiting to retry a temporary provider fault, until text arrives or the turn ends. */
  retry: { attempt: number; maxAttempts: number } | null;
  revealGlobalProposalId: string | null;
  requestReveal: RequestReveal | null;
  onRequestShown: (click: number, request: RequestPosition | null) => void;
  scrollToCard: (card: HTMLElement) => void;
  busy: boolean;
  stopping: boolean;
  preparing: boolean;
  preparationError: string | null;
  settingChanges: ChatSettingChange[];
  /** The chat's settings, behind a toggle above the transcript and opening over it. */
  settings: React.ReactNode;
  /** Why the last settings change failed; shown outside the folded settings so it is seen and announced. */
  settingsError: string | null;
  onDismissSettingsError: () => void;
  scrollRef: React.RefObject<HTMLDivElement | null>;
  contentRef: React.RefObject<HTMLDivElement | null>;
  /** The transcript has content below the view. */
  showJump: boolean;
  onJumpToBottom: () => void;
  onSend: (content: string) => void;
  onStop: () => void;
  /** A message that could not be sent, put back into the box if it is empty. */
  restoredDraft: string | null;
  /** The box has taken it, or holds something else: it is not to be put back again. */
  onDraftRestored: () => void;
  /** Set when the chat's agent has been deleted, so that nothing can be sent. */
  missingAgent: React.ReactNode;
}) {
  const [draft, setDraft] = useState("");
  const lastSent = useRef<string | null>(null);

  useEffect(() => {
    if (restoredDraft === null) return;
    setDraft((current) => (current === "" ? restoredDraft : current));
    onDraftRestored();
  }, [restoredDraft, onDraftRestored]);

  // A message the failed preparation could not carry goes back into an empty box to be sent again.
  useEffect(() => {
    if (preparationError === null || lastSent.current === null) return;
    const message = lastSent.current;
    lastSent.current = null;
    setDraft((current) => (current === "" ? message : current));
  }, [preparationError]);

  if (covered) return null;

  return (
    <div className="chat-panel-content">
      {settingsError && (
        <span className="chat-error" role="alert">
          {settingsError}
          <button type="button" className="chat-error-dismiss" onClick={onDismissSettingsError}>
            Dismiss
          </button>
        </span>
      )}
      <ChatPanelStage settings={settings} onJumpToBottom={showJump ? onJumpToBottom : undefined}>
        <div className="chat-panel-body" ref={scrollRef}>
          <div className="chat-panel-transcript" ref={contentRef}>
            <ChatTranscript
              chatSessionId={chatSessionId}
              messages={messages}
              streaming={streaming}
              settingChanges={settingChanges}
              revealGlobalProposalId={revealGlobalProposalId}
              requestReveal={requestReveal}
              onRequestShown={onRequestShown}
              scrollToCard={scrollToCard}
            />
            {/* Visible for the whole turn — including while text streams — so it
              is clear the agent is still working rather than done. */}
            {preparing && (
              <div className="chat-muted chat-typing" role="status">
                Preparing container…
                <WorkingDot decorative />
              </div>
            )}
            {preparationError !== null && (
              <div className="chat-error" role="alert">
                The chat's container could not be prepared: {preparationError}
              </div>
            )}
            {busy && (
              <div className="chat-muted chat-typing" role="status">
                {streaming
                  ? "Responding"
                  : retry
                    ? `Provider error, retrying (${retry.attempt} of ${retry.maxAttempts})`
                    : "Thinking"}
                <WorkingDot decorative />
              </div>
            )}
          </div>
        </div>
      </ChatPanelStage>

      {missingAgent}
      <ChatComposer
        draft={draft}
        setDraft={setDraft}
        sendDisabled={missingAgent !== null}
        onSend={(content) => {
          setDraft("");
          lastSent.current = content;
          onJumpToBottom();
          onSend(content);
        }}
        stop={busy ? { stopping, onStop } : undefined}
      />
    </div>
  );
}

/** The parts of the chat a frame lays out. */
export interface ChatWorkspaceView {
  /** The server's current title for the open chat, or null when none is open. */
  title: string | null;
  /** The open chat's permissions, for the status icons in the frame's header; null when none is open. */
  permissions: ActorPermissions | null;
  /** How many work items the open chat follows; 0 when none is open. */
  followedCount: number;
  /** Whether the open chat overrides work item permissions, for the colour of its ILD flame; false when none is open. */
  overrideWorkItemPermissions: boolean;
  error: string | null;
  /** The chat list, or nothing while the frame has it closed. */
  sidebar: React.ReactNode;
  /** The open chat or the start form, or nothing while the chat list covers it. */
  content: React.ReactNode;
}

/**
 * The chat itself, shared by the floating bubble and the Chat tab: the open chat
 * with its live turn, the start form, and the chat list wired to them. The frame
 * around it decides where each part goes.
 */
export default function ChatWorkspace({
  initialChatId = null,
  routeContext,
  shown,
  covered,
  chatHidden = false,
  sidebarShown,
  sidebarPlace,
  onActiveChatChange,
  routesStartedChat = false,
  initialFailure = null,
  initialDraft,
  onChatShown,
  onOpenChat,
  sidebarExtras,
  revealGlobalProposalId = null,
  initialShowRequest = false,
  children,
}: {
  /** The chat opened on mount. Read once: later changes are not followed. */
  initialChatId?: string | null;
  /**
   * Whether a message carries the Chat Context (ADR-0011) the route gives: the
   * work item open on the taskboard and the open Loop Editor's document.
   */
  routeContext: boolean;
  /** Whether the frame is showing chat at all. */
  shown: boolean;
  /** Whether the chat list fills the frame, so the chat behind it is not on screen. */
  covered: boolean;
  /** Whether the frame keeps the open chat mounted but out of sight, so nothing is revealed in it yet. */
  chatHidden?: boolean;
  sidebarShown: boolean;
  /** Which stored width the chat list uses. */
  sidebarPlace: SidebarPlace;
  /**
   * Told the chat this view has installed, or null when it has left for the start
   * form. Told a chat it started without installing it when routesStartedChat.
   */
  onActiveChatChange?: (chatSessionId: string | null, failure?: StartFailure) => void;
  /**
   * Whether the frame shows a chat started here by routing to it, so the start
   * form leaves it to the view the route brings rather than opening it in place.
   */
  routesStartedChat?: boolean;
  /** The first message of the chat this view opens that could not be sent, and why. Read once. */
  initialFailure?: StartFailure | null;
  /** What the start form's message box holds when it opens. Read once. */
  initialDraft?: string;
  /** A chat picked from the list, or the start form, has been put on screen. */
  onChatShown?: () => void;
  /** Opens a chat picked from the list in place of opening it here. */
  onOpenChat?: (chatSessionId: string, showRequest: boolean) => void;
  /** Entries the frame adds to the chat list. */
  sidebarExtras?: React.ReactNode;
  /** The global variable suggestion a link points at, scrolled to once its card shows. */
  revealGlobalProposalId?: string | null;
  /** Whether the chat this view opens was picked by its "Needs you" mark. Read once. */
  initialShowRequest?: boolean;
  children: (view: ChatWorkspaceView) => React.ReactNode;
}) {
  const inbox = useChatInbox();
  const { history, loaded, markChatRead, refreshHistory, setActiveChatId } = inbox;
  const [session, setSession] = useState<ChatSession | null>(null);
  const [messages, setMessages] = useState<ChatMessage[]>([]);
  const [streaming, setStreaming] = useState("");
  const [retry, setRetry] = useState<{ attempt: number; maxAttempts: number } | null>(null);
  // Which turn wrote what is in the streamed buffer, so a delta from another turn
  // replaces it instead of appending to it.
  const streamingTurnRef = useRef<string | null>(null);
  // The turn the server has in flight for the open chat, or null when it is idle:
  // the one thing the working indicator and the stop button are drawn from. The
  // server owns this — inferring it from message events is what lost the stop
  // button the moment one turn handed over to the next.
  const [turn, setTurn] = useState<string | null>(null);
  const turnRef = useRef<string | null>(null);
  // Turns the open chat's view saw another turn's start replace. A replaced turn
  // is over, so no read may make it the chat's turn again — a read taken during
  // the hand-over can still name it, and completing it would then end the chat
  // under the turn that replaced it. Belongs to the chat open now: cleared
  // whenever the view moves to another chat or none.
  const replacedTurnsRef = useRef(new Set<string>());
  // Bumped by every turn change a read must not overrule — a hub event, a send,
  // leaving or opening a chat — so a snapshot taken before one of those can tell
  // that what it was asked about has moved on. Monotonic on purpose: a turn value
  // that left and came back is still a later epoch. A read applying its own
  // answer deliberately does not move it; reads are ordered against each other
  // below, and moving the epoch here would let one read silence a newer one.
  const epochRef = useRef(0);
  // Numbers each state read as it goes out, and records the newest one whose
  // answer has been applied. Reads are ordered by what has landed rather than by
  // what has been started, so a read that fails or never comes back cannot
  // silence the answer of one that did.
  const readRef = useRef(0);
  const appliedReadRef = useRef(0);
  // The send currently in flight and the chat it was sent to, or null when there is
  // none. Until it comes back the server may not have registered its turn yet, so
  // for that chat every other snapshot is answering about a chat it cannot know is
  // busy: only the send's own read, taken once the request has returned, may settle
  // what it put up. It says nothing about any other chat, which goes on reading its
  // own state as usual.
  const sendRef = useRef(0);
  const pendingSendRef = useRef<{ chatSessionId: string; send: number } | null>(null);
  // The stop request in flight and the chat it was sent to, or null when there is
  // none. Held by chat rather than as a bare flag because the view is one
  // component for every chat: a stop pressed in one of them must not disable the
  // button in another the user opens while it is still going. Numbered like the
  // send above, and for the same reason — the chat id alone does not say which stop
  // this is, so a stop coming back late would release a newer stop's claim and
  // re-enable the button underneath it, with that one still in flight.
  const stopRef = useRef(0);
  const [stoppingChat, setStoppingChat] = useState<{ chatSessionId: string; stop: number } | null>(
    null,
  );
  const stopping = stoppingChat !== null && stoppingChat.chatSessionId === session?.id;

  // Both claims above are held only while a request of this view's is still out,
  // and each is released by the request that made it — but a request that never
  // comes back never releases anything, and a claim belongs to the view that made
  // it rather than to the chat or to the process. So leaving a chat drops them.
  // Otherwise the next visit to that chat would discard the very read that settles
  // its controls, leaving a stop button and a working indicator that nothing can
  // clear, and would keep that button disabled for a stop nobody is waiting for.
  // Nothing needs releasing on unmount: these die with the component, and closing
  // the panel does not unmount it or leave the chat.
  const releaseRequestClaims = useCallback(() => {
    pendingSendRef.current = null;
    setStoppingChat(null);
  }, []);

  // Which visit to a chat view this is. A chat is opened by an awaited read, and
  // the list stays on screen while that read is in flight, so two opens can race:
  // click one chat, then another before the first answers. Without this the slower
  // answer installs its chat over the one the user is now looking at — transcript,
  // turn and all — and the stop button on that view would interrupt a turn in a
  // chat they never opened. Counted rather than compared by id, because the second
  // open may be the same chat as the first; bumped by leaving as well, so an open
  // the user walked away from cannot install itself either, and by deleting the
  // chat an open is on its way for.
  const visitRef = useRef(0);
  // The chat the newest visit is opening, while its read is in flight.
  const openingRef = useRef<{ chatSessionId: string; visit: number } | null>(null);
  // Until the chat this view was mounted on has been opened or has failed to, it
  // shows neither that chat nor the start form. Any later visit ends the wait.
  const [initialChat] = useState(initialChatId);
  const [openingInitial, setOpeningInitial] = useState(initialChat !== null);
  const beginVisit = useCallback(() => {
    setOpeningInitial(false);
    return ++visitRef.current;
  }, []);
  const busy = turn !== null;

  // Held here, not in the transcript, which a narrow panel unmounts behind the chat list.
  const [requestReveal, setRequestReveal] = useState<RequestReveal | null>(() =>
    initialShowRequest && initialChatId !== null
      ? { chatSessionId: initialChatId, click: 1, pending: true, shown: null }
      : null,
  );
  const askForRequest = (chatSessionId: string) =>
    setRequestReveal((last) => ({
      chatSessionId,
      click: (last?.click ?? 0) + 1,
      pending: true,
      shown: last?.chatSessionId === chatSessionId ? last.shown : null,
    }));
  /** Drops a click not yet answered; with a chat named, only one meant for that chat. */
  const cancelRequestReveal = (chatSessionId?: string | null) =>
    setRequestReveal((last) =>
      last?.pending && (chatSessionId === undefined || last.chatSessionId === chatSessionId)
        ? { ...last, pending: false }
        : last,
    );
  const onRequestShown = useCallback((click: number, request: RequestPosition | null) => {
    setRequestReveal((last) =>
      last?.click === click ? { ...last, pending: false, shown: request ?? last.shown } : last,
    );
  }, []);

  // Start form
  const [agents, setAgents] = useState<AiAgent[]>([]);
  const [agentsLoaded, setAgentsLoaded] = useState(false);
  const [providerId, setProviderId] = useState("");
  const [startError, setStartError] = useState<string | null>(null);
  const [starting, setStarting] = useState(false);
  const startingRef = useRef(false);
  // A first message that could not be sent, put back into the new chat's empty box.
  const [restoredDraft, setRestoredDraft] = useState<{
    chatSessionId: string;
    draft: string;
  } | null>(
    initialFailure && initialChat
      ? { chatSessionId: initialChat, draft: initialFailure.draft }
      : null,
  );
  const forgetRestoredDraft = useCallback(() => setRestoredDraft(null), []);
  const [startRepositories, setStartRepositories] = useState(false);
  const [startPermissions, setStartPermissions] = useState<ActorPermissions>(CHAT_PERMISSIONS);
  const [startItems, setStartItems] = useState<ChatListedItem[]>([]);
  const [startOverride, setStartOverride] = useState(false);
  const settingsWrites = useChatSettingsWrites();
  const [error, setError] = useState<string | null>(initialFailure?.error ?? null);

  const { connectionState, on, off, invoke } = useSignalR("/hubs/chat");
  const sessionIdRef = useRef<string | null>(null);
  const scrollRef = useRef<HTMLDivElement | null>(null);
  const onActiveChatChangeRef = useRef(onActiveChatChange);
  onActiveChatChangeRef.current = onActiveChatChange;

  // The ambient per-turn Chat Context (ADR-0011): the work item the user
  // currently has open, read from the route. Sent with each message so the agent
  // can act on whatever the human is looking at. Held in a ref so `send` always
  // reads the latest value without re-creating the callback.
  const openWorkItemMatch = useMatch("/taskboard/:workItemId");
  const openWorkItemId = openWorkItemMatch?.params.workItemId ?? null;
  const openWorkItemIdRef = useRef<string | null>(openWorkItemId);
  openWorkItemIdRef.current = openWorkItemId;

  // A chat on screen has been read up to its newest message. One behind the chat
  // list filling a narrow panel is not on screen, and neither is one whose frame
  // still shows the history loading in its place.
  const onScreen = shown && !covered && loaded;
  useEffect(() => {
    if (!onScreen || !session || messages.length === 0) return;
    markChatRead(session.id, Math.max(...messages.map((m) => m.sequence)));
  }, [onScreen, session, messages, markChatRead]);

  const upsertMessage = useCallback((message: ChatMessage) => {
    setMessages((prev) =>
      prev.some((m) => m.id === message.id) ? prev : [...prev, message].sort(byTranscriptOrder),
    );
  }, []);

  // Whether an event belongs to the turn whose text is on screen.
  //
  // The placeholder matches anything, and lives only from the click until the send
  // request answers with the turn it started. That is deliberate rather than
  // approximate: within that window the server has not registered the message yet,
  // so the turn being displaced is still running and still the turn on screen — its
  // deltas are the text the user is reading, and rejecting them would tear a hole
  // in it, including on a send that never arrives, where that turn simply carries
  // on. What it streamed in the window is dropped wholesale when the turn value
  // moves on, because a start or an answer naming a different turn clears the
  // buffer, so its text is never grown on top of.
  //
  // Once the send has answered there is no placeholder to abuse: from then on this
  // chat's turn is known by id, whether or not the start broadcast ever arrived.
  const isCurrentTurn = useCallback(
    (turnId: string) => turnRef.current === PENDING_TURN || turnRef.current === turnId,
    [],
  );

  // The only writer of the turn value, so the ref the once-registered hub
  // handlers read never drifts from the state the view renders.
  const setTurnValue = useCallback((next: string | null) => {
    turnRef.current = next;
    setTurn(next);
  }, []);

  // Every turn change except a state read applying its own answer: those are the
  // changes a snapshot already in flight must not be allowed to undo.
  const applyTurn = useCallback(
    (next: string | null) => {
      epochRef.current += 1;
      setTurnValue(next);
    },
    [setTurnValue],
  );

  // The streamed text belongs to the turn that wrote it. A delta from a different
  // turn starts the buffer over rather than adding to it, so two turns' replies can
  // never run together on screen — not while the placeholder is up, and not if a
  // start broadcast goes missing. Deltas append only within one turn.
  const streamDelta = useCallback((turnId: string, delta: string) => {
    const carryOn = streamingTurnRef.current === turnId;
    streamingTurnRef.current = turnId;
    setRetry(null);
    setStreaming((prev) => (carryOn ? prev + delta : delta));
  }, []);

  /** Nothing should be streaming at all: a turn ended, or the view left the chat. */
  const clearStream = useCallback(() => {
    streamingTurnRef.current = null;
    setStreaming("");
    setRetry(null);
  }, []);

  // Drops a partial written by any turn other than this one, and keeps one written
  // by this turn: learning the name of the turn already streaming must not throw
  // away the text it has streamed so far.
  const clearStreamUnlessFrom = useCallback(
    (turnId: string | null) => {
      if (streamingTurnRef.current !== null && streamingTurnRef.current !== turnId) clearStream();
    },
    [clearStream],
  );

  // The chat's settings as the server holds them now. Only these parts of the open chat are taken from a read,
  // so a transcript it carries never disturbs the one on screen. Reads are ordered like the history's: an answer
  // lands only if no newer one already has.
  const settingsReadRef = useRef(0);
  const appliedSettingsReadRef = useRef(0);
  const applySettings = useCallback((view: ChatSession, read: number) => {
    // A read of a chat that is not open, after a save in the background, must not outrank one of the open chat.
    if (sessionIdRef.current !== view.id || read <= appliedSettingsReadRef.current) return;
    appliedSettingsReadRef.current = read;
    setSession((prev) =>
      prev && prev.id === view.id
        ? {
            ...prev,
            tools: view.tools,
            permissions: view.permissions,
            overrideWorkItemPermissions: view.overrideWorkItemPermissions,
            selectedItems: view.selectedItems,
            followedItems: view.followedItems,
            settingChanges: view.settingChanges,
            aiProviderId: view.aiProviderId,
            agentMissing: view.agentMissing,
            agentReplaceable: view.agentReplaceable,
          }
        : prev,
    );
  }, []);
  const reloadSettings = useCallback(
    async (id: string) => {
      const read = ++settingsReadRef.current;
      applySettings(await chatService.getById(id), read);
    },
    [applySettings],
  );

  const setPreparation = useCallback((id: string, preparing: boolean, error: string | null) => {
    setSession((prev) =>
      prev?.id === id &&
      (prev.preparing ?? false) === preparing &&
      (prev.preparationError ?? null) === error
        ? prev
        : prev?.id === id
          ? { ...prev, preparing, preparationError: error }
          : prev,
    );
  }, []);

  // Re-read the chat whenever the client may be holding a belief the server has
  // already contradicted: on every join of its live stream, after a stop the
  // server accepted, and after a send that failed. Nothing else can tell a view
  // that has just loaded, or just come back from an outage, that a turn is still
  // running — or that the one it was watching is long over.
  const refreshActiveState = useCallback(
    async (id: string, forSend = 0) => {
      const epoch = epochRef.current;
      const read = ++readRef.current;
      const settingsRead = ++settingsReadRef.current;
      const view = await chatService.getById(id);
      // A newer read has already answered, so ours is stale by construction: a
      // join and a stop's own reconciliation can be in flight together, and
      // without this the first to answer would win however old it was, leaving a
      // stopped chat holding its stop button. Judged on answers rather than on
      // requests, so a read that fails or never returns takes nothing with it.
      if (read <= appliedReadRef.current) return;
      // Discard an answer about a chat we have left, or one taken before a turn
      // we have since learned about: a snapshot may never overrule a newer fact.
      if (sessionIdRef.current !== id || epochRef.current !== epoch) return;
      // This chat has a send in flight and this is not its read. The request has
      // not come back, so the server may not have registered its turn when this
      // snapshot was taken, and an idle answer would take the controls off a chat
      // that is about to be — or already is — working. Its own read settles it
      // instead. A send waiting in another chat holds nothing back here.
      const pendingSend = pendingSendRef.current;
      if (pendingSend?.chatSessionId === id && pendingSend.send !== forSend) return;
      appliedReadRef.current = read;
      applySettings(view, settingsRead);

      // Merged in one pass, never replaced. The snapshot predates whatever
      // arrived over the hub while it was in flight, so it may add what we
      // missed but must not drop what we know — the new turn's own user message,
      // say. A whole transcript arrives at once here, unlike the single message
      // an append carries, so it is merged as one.
      setMessages((prev) => {
        const known = new Set(prev.map((m) => m.id));
        const missing = view.messages.filter((m) => !known.has(m.id));
        return missing.length === 0 ? prev : [...prev, ...missing].sort(byTranscriptOrder);
      });

      setPreparation(id, view.preparing ?? false, view.preparationError ?? null);
      const named = view.activeTurnId ?? null;
      const active =
        named !== null && replacedTurnsRef.current.has(named) ? turnRef.current : named;
      // A streamed partial belongs to the turn that produced it, and only that
      // turn's own finalized reply replaces it. If the server no longer names
      // that turn, the text on screen is from a turn that has ended.
      clearStreamUnlessFrom(active);
      setTurnValue(active);
    },
    [setTurnValue, setPreparation, applySettings],
  );

  // Another window, or this one, changed the open chat's settings: read them again.
  const { settingsChanged } = inbox;
  useEffect(() => {
    if (!settingsChanged || settingsChanged.chatSessionId !== sessionIdRef.current) return;
    void reloadSettings(settingsChanged.chatSessionId).catch((err) => console.error(err));
  }, [settingsChanged, reloadSettings]);

  const settingsIo: ChatSettingsIo = {
    update: (id, change) => chatService.updateSettings(id, change),
    refreshHistory,
  };
  const changeSettings = (change: ChatSettingsChange) =>
    session ? changeChatSettings(session.id, change, settingsIo) : Promise.resolve();
  useEffect(() => onChatSettingsWritten(reloadSettings), [reloadSettings]);

  // Join the active chat's group whenever we are connected, and leave it on
  // resume/back so streamed turns only ever reach the chat currently open.
  useEffect(() => {
    if (connectionState !== "connected" || !session?.id) return;
    const id = session.id;
    void (async () => {
      try {
        // The server refuses a chat the caller does not own, so the invocation
        // can reject: log it rather than leaving an unhandled rejection. Nothing
        // to show the user — a chat that is not ours has no turns to stream here,
        // and nothing to re-read either.
        await invoke("SubscribeToChat", id);
      } catch (err) {
        console.error(err);
        return;
      }
      try {
        // Only once the join has taken effect: a turn that ended in the gap
        // between reading and joining would be missed for good.
        await refreshActiveState(id);
      } catch (err) {
        // The view keeps what it had; the next join asks again.
        console.error(err);
      }
    })();
    return () => {
      void invoke("UnsubscribeFromChat", id)?.catch((err) => console.error(err));
    };
  }, [connectionState, session?.id, invoke, refreshActiveState]);

  // Publish the session id so other components (the LoopEditor) can join the same
  // chat group — including a session created or restarted after they mount.
  useEffect(() => {
    setCurrentChatSessionId(session?.id ?? null);
  }, [session?.id]);

  useEffect(() => {
    const onAppended = (msg: { payload: ChatMessageAppendedPayload }) => {
      if (msg.payload.chatSessionId !== sessionIdRef.current) return;
      upsertMessage(msg.payload.message);
      // The transcript takes every finalized message, whichever turn wrote it — an
      // interrupted reply belongs in it as much as a complete one. The streamed
      // partial it replaces is its own, and only its own: a reply finalized by the
      // turn that was displaced says nothing about what the turn now streaming has
      // written, so it must not wipe it.
      if (
        msg.payload.message.role === "assistant" &&
        streamingTurnRef.current === msg.payload.turnId
      ) {
        clearStream();
      }
    };
    const onProgress = (msg: { payload: ChatTurnProgressPayload }) => {
      if (msg.payload.chatSessionId !== sessionIdRef.current) return;
      // Deltas append, so one from a turn that is no longer current would grow
      // the live turn's reply on top of a dead one's.
      if (!isCurrentTurn(msg.payload.turnId)) return;
      streamDelta(msg.payload.turnId, msg.payload.delta);
    };
    const onRetrying = (msg: { payload: ChatTurnRetryingPayload }) => {
      if (msg.payload.chatSessionId !== sessionIdRef.current) return;
      if (!isCurrentTurn(msg.payload.turnId)) return;
      setRetry({ attempt: msg.payload.attempt, maxAttempts: msg.payload.maxAttempts });
    };
    const onStarted = (msg: { payload: ChatTurnStartedPayload }) => {
      if (msg.payload.chatSessionId !== sessionIdRef.current) return;
      // The streamed buffer holds whatever arrived while the turn being replaced
      // was the current one, and deltas append: carrying it over would grow the
      // new turn's reply on top of the old one's. Its own finalized message
      // usually clears it, but that message can be missed in an outage, and a
      // snapshot afterwards sees a partial that matches the running turn and
      // keeps it. Dropped only when the turn really changes, so a start that
      // merely confirms the turn we are already on leaves its text alone.
      clearStreamUnlessFrom(msg.payload.turnId);
      setRetry(null);
      const outgoing = turnRef.current;
      if (outgoing !== null && outgoing !== PENDING_TURN && outgoing !== msg.payload.turnId) {
        replacedTurnsRef.current.add(outgoing);
      }
      applyTurn(msg.payload.turnId);
    };
    const onCompleted = (msg: { payload: ChatTurnCompletedPayload }) => {
      if (msg.payload.chatSessionId !== sessionIdRef.current) return;
      // Only the turn we believe is running can end the turn: hub sends carry no
      // ordering guarantee between turns, so a replaced turn's completion can
      // arrive after its successor has already announced itself.
      if (msg.payload.turnId !== turnRef.current) return;
      clearStream();
      applyTurn(null);
    };

    const onPrepared = (msg: { payload: ChatPreparedPayload }) => {
      if (msg.payload.chatSessionId !== sessionIdRef.current) return;
      setPreparation(msg.payload.chatSessionId, false, null);
    };
    const onPreparationFailed = (msg: { payload: ChatPreparationFailedPayload }) => {
      if (msg.payload.chatSessionId !== sessionIdRef.current) return;
      setPreparation(msg.payload.chatSessionId, false, msg.payload.error);
    };

    on("ChatMessageAppended", onAppended);
    on("ChatTurnProgress", onProgress);
    on("ChatTurnRetrying", onRetrying);
    on("ChatTurnStarted", onStarted);
    on("ChatTurnCompleted", onCompleted);
    on("ChatPrepared", onPrepared);
    on("ChatPreparationFailed", onPreparationFailed);
    return () => {
      off("ChatMessageAppended", onAppended);
      off("ChatTurnProgress", onProgress);
      off("ChatTurnRetrying", onRetrying);
      off("ChatTurnStarted", onStarted);
      off("ChatTurnCompleted", onCompleted);
      off("ChatPrepared", onPrepared);
      off("ChatPreparationFailed", onPreparationFailed);
    };
  }, [on, off, upsertMessage, applyTurn, isCurrentTurn, setPreparation]);

  // Keep the transcript on the newest content while the reader is at the bottom of it,
  // including whenever it comes on screen: from behind the chat list, in a panel opened
  // again, or once the history has loaded in its place. Scrolled up, the reader stays
  // where they are and a button offers the way down. `contentChanged` also runs on every
  // change to the messages, for browsers without a `ResizeObserver` (jsdom).
  const contentRef = useRef<HTMLDivElement | null>(null);
  // What the reader does in the open chat says nothing about a click on another chat still being opened.
  const cancelOpenChatReveal = () => cancelRequestReveal(sessionIdRef.current);
  const { showJump, jumpToBottom, contentChanged, reveal } = useFollowBottom(
    scrollRef,
    contentRef,
    {
      active: onScreen && session !== null,
      resetKey: session?.id,
      // A click still unanswered must not move a reader who has since gone elsewhere.
      onReaderScroll: cancelOpenChatReveal,
    },
  );
  const jumpToNewest = () => {
    cancelOpenChatReveal();
    jumpToBottom();
  };
  useEffect(() => {
    contentChanged();
  }, [messages, streaming, contentChanged]);

  // Load the AI agents each time the start form is shown: a list kept from before
  // could offer an agent deleted since, and a failed first load is tried again.
  useEffect(() => {
    if (!shown || session || openingInitial) return;
    let cancelled = false;
    void (async () => {
      try {
        const loaded = await aiAgentService.getAll();
        if (cancelled) return;
        setAgents(loaded);
        setAgentsLoaded(true);
        // Keeps the user's pick while it exists, and otherwise pre-selects the default agent.
        setProviderId((picked) =>
          loaded.some((a) => a.id === picked)
            ? picked
            : (loaded.find((a) => a.isDefault)?.id ?? ""),
        );
      } catch {
        if (!cancelled) setError("Could not load AI agents.");
      }
    })();
    return () => {
      cancelled = true;
    };
  }, [shown, session, openingInitial]);

  // What a message carries besides its text: the work item open on the taskboard and
  // the open Loop Editor's live, possibly-unsaved document, so the agent can read and
  // edit what the user is looking at (ADR-0011). Serialized to the same JSON the
  // editor's import/export use.
  const messageContext = (): [string | null, string | null] => {
    const openLoop = routeContext ? getOpenLoopDocument() : null;
    return [
      routeContext ? openWorkItemIdRef.current : null,
      openLoop ? JSON.stringify(openLoop) : null,
    ];
  };

  // Sending the first message starts the chat: it is created with the settings chosen
  // in the folded panel, then the message goes to it. Resolves true once the chat is
  // started, so the box can let go of the draft; false keeps it, with the error shown.
  const startChat = async (content: string): Promise<boolean> => {
    if (startingRef.current) return false;
    if (!providerId) {
      setStartError("Pick an AI agent first.");
      return false;
    }
    startingRef.current = true;
    setStarting(true);
    const visit = beginVisit();
    setStartError(null);
    try {
      const created = await chatService.start(
        providerId,
        startRepositories,
        startPermissions,
        startPermissions.scope === "selected" ? startItems.map((i) => i.workItemId) : [],
        startOverride,
      );
      // The chat exists now whatever became of this view, and the list outlives the
      // view. Starting a chat sends no inbox hint, and a chat with nothing in it yet
      // has nothing to mark read, so nothing else would put it in the list.
      void refreshHistory().catch((err) => console.error(err));
      if (visitRef.current !== visit) {
        // The user has gone to another chat while this one was starting. The chat stands
        // in the list and the message still goes to it; nothing is installed or routed.
        try {
          await chatService.sendMessage(created.id, content, ...messageContext());
        } catch (e) {
          console.error(e);
          setRestoredDraft({ chatSessionId: created.id, draft: content });
        }
        return true;
      }
      setStartPermissions(CHAT_PERMISSIONS);
      setStartItems([]);
      setStartOverride(false);
      if (routesStartedChat) {
        // The view the route brings reads the chat, turn included. A message that
        // could not be sent goes with the visit, back into the new chat's box.
        let failure: StartFailure | undefined;
        try {
          await chatService.sendMessage(created.id, content, ...messageContext());
        } catch (e) {
          failure = {
            draft: content,
            error: (e as { message?: string })?.message ?? "Could not send message.",
          };
        }
        // Left for another view while the message was on its way: the chat stands in the
        // list, and the route is not moved back to it.
        if (visitRef.current !== visit) return true;
        onActiveChatChangeRef.current?.(created.id, failure);
        return true;
      }
      setSession(created);
      setMessages(created.messages);
      applyTurn(created.activeTurnId ?? null);
      sessionIdRef.current = created.id;
      replacedTurnsRef.current = new Set();
      releaseRequestClaims();
      setActiveChatId(created.id);
      onActiveChatChangeRef.current?.(created.id);
      if (!(await send(content, created)))
        setRestoredDraft({ chatSessionId: created.id, draft: content });
      return true;
    } catch (e) {
      if (visitRef.current === visit) {
        setStartError((e as { message?: string })?.message ?? "Could not start chat.");
      }
      return false;
    } finally {
      startingRef.current = false;
      setStarting(false);
    }
  };

  const send = async (content: string, target: ChatSession | null = session): Promise<boolean> => {
    if (!target) return false;
    // The message interrupts whatever was running, so the chat is busy from here
    // whichever turn the server ends up naming. The turn being displaced is kept:
    // a send that never reaches the server displaces nothing, and only the turn
    // value from before it can say so.
    if (target.preparationError) setPreparation(target.id, true, null);
    const displaced = turnRef.current;
    const visit = visitRef.current;
    applyTurn(PENDING_TURN);
    const pendingEpoch = epochRef.current;
    const pendingRead = appliedReadRef.current;
    // Claims the pending state for this send. Until it comes back, no other
    // snapshot may settle or clear what it just put up: a join or a reconnect can
    // read the chat before the server has registered this turn, and an idle answer
    // would take the controls away while the message is still on its way.
    const mySend = ++sendRef.current;
    pendingSendRef.current = { chatSessionId: target.id, send: mySend };
    try {
      const startedTurn = await chatService.sendMessage(target.id, content, ...messageContext());
      // The answer names the turn it started, which retires the placeholder as soon
      // as the request comes back: from here the view knows its turn by id, so the
      // events of the turn this one displaced — still finalizing its own reply — are
      // told apart from this turn's own, which a placeholder matching anything
      // cannot do.
      //
      // Applied only if nothing has moved the turn on since: a start or a completion
      // arriving while the request was in flight knows better than this does, and
      // the epoch is what says one has. The name may also be missing, which the API
      // does not do — then the read below settles it, exactly as it used to.
      // Any falsy answer counts as no answer — a turn id is a non-empty string, and
      // an absent one must fall through to the read below rather than be applied as
      // the turn.
      if (
        startedTurn &&
        sessionIdRef.current === target.id &&
        visitRef.current === visit &&
        sendRef.current === mySend &&
        epochRef.current === pendingEpoch
      ) {
        // Anything the displaced turn streamed into the buffer goes now that this
        // turn is named, so its tail is never read as the start of this turn's reply.
        clearStreamUnlessFrom(startedTurn);
        applyTurn(startedTurn);
      }
      // Read back as well, because the answer says which turn started, not what has
      // become of it: broadcasts are dropped on failure by design, so a turn that
      // has since ended without this client hearing would leave a stop button on an
      // idle chat. The read carries the same guards as any other, so it cannot undo
      // a turn learned since it was issued.
      await refreshActiveState(target.id, mySend).catch((err) => console.error(err));
      return true;
    } catch (e) {
      // Refused without being saved: the text goes back, and the read below brings the notice saying why.
      const agentMissing = (e as ApiError)?.code === "agent-missing";
      if (agentMissing) setRestoredDraft({ chatSessionId: target.id, draft: content });
      // Only where it happened: this send belongs to a chat the user may have left
      // by now, and its failure is not news in whatever chat is open instead.
      if (sessionIdRef.current === target.id && !agentMissing) {
        setError((e as { message?: string })?.message ?? "Could not send message.");
      }
      // Put back the turn this send claimed to replace before anything reads the
      // turn value again: the send may never have reached the runner, and that
      // turn is then still running. Skipped once anything else has moved the turn
      // on — a start announced while this send was unwinding, or a state read
      // that has landed since, both of which know better than this does.
      if (epochRef.current === pendingEpoch && appliedReadRef.current === pendingRead) {
        applyTurn(displaced);
      }
      // The message may still have reached the runner, and a turn it did not
      // reach may be running regardless — so ask the server rather than trusting
      // either guess. On failure the view keeps the turn it had before the send.
      try {
        await refreshActiveState(target.id, mySend);
      } catch (err) {
        console.error(err);
      }
      return false;
    } finally {
      // Released only by the send that claimed it, so a later send that has already
      // taken over keeps its own claim.
      if (pendingSendRef.current?.send === mySend) pendingSendRef.current = null;
    }
  };

  // Cancel the in-flight turn. The turn value is deliberately left alone: the
  // server persists the partial reply and announces it over the hub, so the turn
  // ends through the same ChatTurnCompleted the client waits for when one
  // finishes on its own. The turn can also finish between render and click, which
  // makes the call a no-op (or a 404 on a chat already gone) — nothing to report,
  // so it is swallowed.
  const stop = async () => {
    if (!session || stopping) return;
    const id = session.id;
    const myStop = ++stopRef.current;
    setStoppingChat({ chatSessionId: id, stop: myStop });
    let accepted = false;
    try {
      await chatService.interrupt(id);
      accepted = true;
    } catch {
      /* nothing left to cancel */
    } finally {
      // Released only by the stop that claimed it, so a stop that comes back late —
      // after the user left the chat and pressed stop again in it — leaves the claim
      // of the one still in flight alone, rather than re-enabling its button.
      setStoppingChat((current) => (current?.stop === myStop ? null : current));
    }

    // Only a stop the server accepted tells us anything: by then it may have
    // ended the turn without its completion ever reaching us. A rejected one
    // changes nothing, and must leave the button live for another attempt.
    if (accepted) await refreshActiveState(id).catch((err) => console.error(err));
  };

  // Drop the in-conversation view for the start form. The chat is retained and
  // resumable — leaving never deletes (ADR-0013). Refresh history so the chat
  // re-sorts to the top with its freshly-derived name.
  const leaveChat = useCallback(() => {
    beginVisit();
    setSession(null);
    setStartOverride(false);
    setMessages([]);
    clearStream();
    applyTurn(null);
    setError(null);
    sessionIdRef.current = null;
    replacedTurnsRef.current = new Set();
    releaseRequestClaims();
    void refreshHistory().catch(() => {});
    setActiveChatId(null);
    onActiveChatChangeRef.current?.(null);
  }, [beginVisit, refreshHistory, applyTurn, releaseRequestClaims, setActiveChatId]);

  // Resume a past chat: load its transcript and continue the same agent session.
  // Resolves whether it was installed. The open this view was mounted on is the one
  // visit that does not end the wait for itself.
  const resumeChat = async (id: string, initial = false) => {
    const visit = initial ? ++visitRef.current : beginVisit();
    openingRef.current = { chatSessionId: id, visit };
    // The open this view was mounted on keeps the error it was handed: a first message that could not be sent.
    if (!initial) setError(null);
    const writesEnded = endedChatSettingsWrites(id);
    try {
      const resumed = await chatService.getById(id);
      // Another chat has been opened since, or the user has gone back to the list:
      // this answer is about a visit that is over and installs nothing.
      if (visitRef.current !== visit) return false;
      setSession(resumed);
      setMessages(resumed.messages);
      clearStream();
      // A chat opened mid-turn shows it running straight away, stop button and
      // all — the transcript is not the only thing being resumed.
      applyTurn(resumed.activeTurnId ?? null);
      sessionIdRef.current = resumed.id;
      replacedTurnsRef.current = new Set();
      // Opened fresh, so it starts with no claim of its own — the same rule from
      // the other end, for a chat entered by any path that did not go via the list.
      releaseRequestClaims();
      setActiveChatId(resumed.id);
      onActiveChatChangeRef.current?.(resumed.id);
      // A write of this chat ended while it opened: its read-back found the chat not open yet and was not applied,
      // and this answer may be older than the write. A write still on its way reads back by itself.
      if (endedChatSettingsWrites(id) !== writesEnded)
        void reloadSettings(id).catch((err) => console.error(err));
      return true;
    } catch (e) {
      if (visitRef.current !== visit) return false;
      setError((e as { message?: string })?.message ?? "Could not open chat.");
      // The view keeps whatever it had installed, which may be no chat at all.
      setActiveChatId(sessionIdRef.current);
      return false;
    } finally {
      if (openingRef.current?.visit === visit) openingRef.current = null;
    }
  };

  // A view that has gone ends its visit, so an open or a start still on its way
  // cannot name its chat as the active one over the view that replaced it.
  useEffect(
    () => () => {
      visitRef.current += 1;
    },
    [],
  );

  // Mount only: a later chat is opened through the list, never by this prop. A view
  // mounted on the start form has no chat, and says so.
  useEffect(() => {
    if (initialChat === null) {
      setActiveChatId(null);
      return;
    }
    let mounted = true;
    void resumeChat(initialChat, true).finally(() => {
      if (mounted) setOpeningInitial(false);
    });
    return () => {
      mounted = false;
    };
  }, []);

  // A narrow panel's list gives way to the chat only once it is there to show, so a
  // chat it would uncover in the meantime is not marked read unseen.
  const openChat = async (id: string) => {
    if (id === sessionIdRef.current) {
      // Already open, so nothing is re-read; an open still on its way is overruled.
      beginVisit();
    } else if (!(await resumeChat(id))) {
      return;
    }
    onChatShown?.();
  };

  const pickChat = (id: string, showRequest: boolean) => {
    // The frame routes a pick to another chat and puts it on screen; the chat this view
    // was mounted on, when it is not installed (its open failed), is retried here.
    const retry = id === initialChat && sessionIdRef.current !== id;
    onOpenChat?.(id, showRequest);
    if (!onOpenChat || retry) void openChat(id);
  };

  const newChat = () => {
    leaveChat();
    onChatShown?.();
  };

  // Deleting the chat this view is showing, or the one it is opening with nothing
  // else installed, leaves it for the start form. Deleting one it is opening over
  // another chat only calls the open off, and the installed chat stays.
  const leaveOrCallOff = (ids: ReadonlySet<string>) => {
    const openingId =
      openingRef.current?.visit === visitRef.current ? openingRef.current.chatSessionId : null;
    const opening = openingId !== null && ids.has(openingId);
    const open = sessionIdRef.current;
    if ((open !== null && ids.has(open)) || (opening && open === null)) leaveChat();
    else if (opening) beginVisit();
  };

  const deleteChat = (id: string) => {
    leaveOrCallOff(new Set([id]));
    return inbox.deleteChat(id);
  };

  const deleteChats = (ids: string[]) => {
    leaveOrCallOff(new Set(ids));
    return inbox.deleteChats(ids);
  };

  const renameInbox = inbox.renameChat;
  const renameChat = useCallback<RenameChat>(
    async (chatSessionId, name) => {
      if (!(await renameInbox(chatSessionId, name))) return false;
      setSession((open) => (open?.id === chatSessionId ? { ...open, name } : open));
      return true;
    },
    [renameInbox],
  );

  // The server's current title for the open chat: the history row, which every
  // title hint re-reads, before what the chat was opened with.
  const title = session ? (history.find((c) => c.id === session.id)?.name ?? session.name) : null;
  // A choice made and not yet read back or failed shows as made, whether its write is in flight or waiting for the one in flight.
  const shownPermissions: ActorPermissions = {
    ...(session?.permissions ?? CHAT_PERMISSIONS),
    ...(session
      ? Object.fromEntries(
          Object.entries(settingsWrites.chosen[session.id] ?? {}).map(([key, choice]) => [
            key,
            choice.value,
          ]),
        )
      : undefined),
  };
  const waitingChange = session ? settingsWrites.waiting[session.id] : undefined;
  // A list choice still waiting shows as made too; an added item is shown with what was known of it when it was picked.
  const shownItems: ChatListedItem[] = session
    ? [
        ...(session.selectedItems ?? []),
        ...(waitingChange?.addWorkItemIds ?? [])
          .filter((id) => !(session.selectedItems ?? []).some((i) => i.workItemId === id))
          .map(
            (id) =>
              waitingItem(id) ?? {
                workItemId: id,
                title: null,
                status: null,
                gone: false,
              },
          ),
      ].filter((i) => !(waitingChange?.removeWorkItemIds ?? []).includes(i.workItemId))
    : [];
  // The open chat's own read when it has one, so a change shows before the list has been read again.
  const permissions = session
    ? (session.permissions ??
      history.find((c) => c.id === session.id)?.permissions ??
      CHAT_PERMISSIONS)
    : null;

  const overrideWorkItemPermissions = session
    ? (session.overrideWorkItemPermissions ??
      history.find((c) => c.id === session.id)?.overrideWorkItemPermissions ??
      false)
    : false;

  const followedCount = session
    ? (session.followedItems?.length ??
      history.find((c) => c.id === session.id)?.followedCount ??
      0)
    : 0;

  const sidebar = sidebarShown && (
    <ChatSidebar
      history={history}
      currentChatId={session?.id ?? null}
      place={sidebarPlace}
      full={covered}
      onOpen={(id) => {
        cancelRequestReveal();
        pickChat(id, false);
      }}
      onShowRequest={(id) => {
        askForRequest(id);
        pickChat(id, true);
      }}
      onNewChat={newChat}
      onDelete={(id) => void deleteChat(id)}
      onDeleteMany={(ids) => void deleteChats(ids)}
      renameChat={renameChat}
      renamesInFlight={inbox.renamesInFlight}
      onFavorite={(id, favorite) => void inbox.setFavorite(id, favorite)}
      favoritesInFlight={inbox.favoritesInFlight}
      extras={sidebarExtras}
    />
  );

  const content = session ? (
    <ChatConversation
      key={session.id}
      chatSessionId={session.id}
      covered={covered}
      messages={messages}
      streaming={streaming}
      retry={retry}
      revealGlobalProposalId={revealGlobalProposalId}
      requestReveal={
        !chatHidden && requestReveal?.chatSessionId === session.id ? requestReveal : null
      }
      onRequestShown={onRequestShown}
      scrollToCard={reveal}
      busy={busy}
      stopping={stopping}
      preparing={session.preparing ?? false}
      preparationError={session.preparationError ?? null}
      settingChanges={session.settingChanges ?? []}
      settingsError={saveErrorText(settingsWrites.errors[session.id] ?? {}) || null}
      onDismissSettingsError={() => dismissChatSettingsErrors(session.id)}
      settings={
        <ChatSettings
          midChat
          disabled={settingsWrites.busy.has(session.id)}
          permissions={shownPermissions}
          items={shownItems}
          repositories={waitingChange?.repositories ?? session.tools.includes("repositories")}
          onRepositoriesChange={(value) => void changeSettings({ repositories: value })}
          onPermissions={(next) =>
            void changeSettings({ permissions: changedActorParts(shownPermissions, next) })
          }
          overrideItemPermissions={
            waitingChange?.overrideWorkItemPermissions ??
            session.overrideWorkItemPermissions ??
            false
          }
          onOverrideChange={(value) => void changeSettings({ overrideWorkItemPermissions: value })}
          onAdd={(item) => {
            rememberWaitingItem({
              workItemId: item.id,
              title: item.title,
              status: item.status,
              gone: false,
            });
            void changeSettings({ addWorkItemIds: [item.id] });
          }}
          onRemove={(id) => void changeSettings({ removeWorkItemIds: [id] })}
          followed={session.followedItems ?? []}
          onFollow={(item) =>
            void writeChatSettings(
              session.id,
              () => chatService.follow(session.id, item.id),
              settingsIo,
            )
          }
          onStopFollowing={(id) =>
            void writeChatSettings(
              session.id,
              () => chatService.unfollow(session.id, id),
              settingsIo,
            )
          }
        />
      }
      scrollRef={scrollRef}
      contentRef={contentRef}
      showJump={showJump}
      onJumpToBottom={jumpToNewest}
      onSend={(content) => void send(content)}
      onStop={() => void stop()}
      restoredDraft={restoredDraft?.chatSessionId === session.id ? restoredDraft.draft : null}
      onDraftRestored={forgetRestoredDraft}
      missingAgent={
        session.agentMissing ? (
          <ChatMissingAgent
            providerType={session.providerType}
            replaceable={!!session.agentReplaceable}
            onPick={async (agentId) => {
              await chatService.setAgent(session.id, agentId);
              await reloadSettings(session.id);
            }}
          />
        ) : null
      }
    />
  ) : (
    !covered &&
    !openingInitial && (
      <ChatStart
        agents={agents}
        agentsLoaded={agentsLoaded}
        providerId={providerId}
        onProviderChange={setProviderId}
        error={startError}
        starting={starting}
        onStart={startChat}
        initialDraft={initialDraft}
        settings={
          <ChatSettings
            midChat={false}
            permissions={startPermissions}
            items={startItems}
            repositories={startRepositories}
            onRepositoriesChange={setStartRepositories}
            onPermissions={setStartPermissions}
            overrideItemPermissions={startOverride}
            onOverrideChange={setStartOverride}
            onAdd={(item) => setStartItems((prev) => addedItem(prev, item))}
            onRemove={(id) => setStartItems((prev) => prev.filter((i) => i.workItemId !== id))}
          />
        }
      />
    )
  );

  return children({
    title,
    permissions,
    followedCount,
    overrideWorkItemPermissions,
    error,
    sidebar,
    content,
  });
}
