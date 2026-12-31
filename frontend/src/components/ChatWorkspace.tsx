import { useCallback, useEffect, useRef, useState } from "react";
import { useMatch } from "react-router";
import { useFollowBottom } from "../hooks/useFollowBottom";
import { chatService } from "../services/auth";
import type { ApiError, ChatSession, ActorPermissions, ChatListedItem } from "../types";
import { ChatConversation } from "./ChatConversation";
import type { RenameChat } from "./ChatRename";
import { useChatInbox } from "./ChatInbox";
import { ChatMissingAgent } from "./ChatMissingAgent";
import ChatSettings from "./ChatSettings";
import ChatSidebar from "./ChatSidebar";
import type { SidebarPlace } from "./chatPlacement";
import { ChatStart } from "./ChatStart";
import { useChatOpening, useChatSession } from "./useChatSession";
import { PENDING_TURN, useChatTurn } from "./useChatTurn";
import { useRequestReveal } from "./useRequestReveal";
import { useStartChat } from "./useStartChat";
import type { MessageContext } from "./useStartChat";
import { getOpenLoopDocument } from "../utils/openLoopDocument";
import {
  dismissChatSettingsErrors,
  rememberWaitingItem,
  useChatSettingsWrites,
  waitingItem,
  writeChatSettings,
} from "../services/chatSettingsWrites";
import { errorMessage } from "../utils/errorMessage";
import { addedItem } from "./permissions/WorkItemPicker";
import { CHAT_PERMISSIONS, changedActorParts, saveErrorText } from "../utils/actorPermissions";
import "./ChatBubble.css";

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
  onActiveChatChange?: (chatSessionId: string | null) => void;
  /**
   * Whether the frame shows a chat started here by routing to it, so the start
   * form leaves it to the view the route brings rather than opening it in place.
   */
  routesStartedChat?: boolean;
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
  const { history, refreshHistory, setActiveChatId, keepUnsent } = inbox;
  const turn = useChatTurn();
  const {
    streaming,
    retry,
    turnRef,
    epochRef,
    sendRef,
    pendingSendRef,
    busy,
    applyTurn,
    clearStreamUnlessFrom,
    isStopping,
    stop,
  } = turn;
  const { requestReveal, askForRequest, cancelRequestReveal, onRequestShown } = useRequestReveal(
    initialShowRequest,
    initialChatId,
  );
  const settingsWrites = useChatSettingsWrites();
  const [error, setError] = useState<string | null>(null);
  const chat = useChatSession({
    initialChatId,
    shown,
    covered,
    onActiveChatChange,
    inbox,
    turn,
  });
  const {
    session,
    setSession,
    messages,
    sessionIdRef,
    appliedReadRef,
    visitRef,
    openingRef,
    openingInitial,
    beginVisit,
    onScreen,
    refreshActiveState,
    reloadSettings,
    setPreparation,
    settingsIo,
    changeSettings,
  } = chat;
  const stopping = isStopping(session?.id);

  const scrollRef = useRef<HTMLDivElement | null>(null);

  // The ambient per-turn Chat Context (ADR-0011): the work item the user
  // currently has open, read from the route. Sent with each message so the agent
  // can act on whatever the human is looking at. Held in a ref so `send` always
  // reads the latest value without re-creating the callback.
  const openWorkItemMatch = useMatch("/taskboard/:workItemId");
  const openWorkItemId = openWorkItemMatch?.params.workItemId ?? null;
  const openWorkItemIdRef = useRef<string | null>(openWorkItemId);
  openWorkItemIdRef.current = openWorkItemId;
  // Only which Settings section is open, never anything from the page: Settings hold secrets.
  // `/settings` on its own shows the first one.
  const settingsMatch = useMatch("/settings/:section");
  const bareSettingsMatch = useMatch("/settings");
  const openSettingsSection = settingsMatch?.params.section ?? (bareSettingsMatch ? "ild" : null);
  const openSettingsSectionRef = useRef<string | null>(openSettingsSection);
  openSettingsSectionRef.current = openSettingsSection;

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

  const {
    agents,
    agentsLoaded,
    providerId,
    setProviderId,
    startError,
    setStartError,
    starting,
    startRepositories,
    setStartRepositories,
    startPermissions,
    setStartPermissions,
    startItems,
    setStartItems,
    startOverride,
    setStartOverride,
    startChat,
  } = useStartChat({
    shown,
    routesStartedChat,
    setError,
    keepUnsent,
    refreshHistory,
    setActiveChatId,
    chat,
    turn,
  });

  // What a message carries besides its text: the work item open on the taskboard, the
  // open Settings section, and the open Loop Editor's live, possibly-unsaved document, so the agent can read and
  // edit what the user is looking at (ADR-0011). Serialized to the same JSON the
  // editor's import/export use.
  const messageContext = (): MessageContext => {
    const openLoop = routeContext ? getOpenLoopDocument() : null;
    return [
      routeContext ? openWorkItemIdRef.current : null,
      openLoop ? JSON.stringify(openLoop) : null,
      routeContext ? openSettingsSectionRef.current : null,
    ];
  };

  const send = async (content: string, target: ChatSession | null = session): Promise<void> => {
    if (!target) return;
    setError(null);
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
    } catch (e) {
      // The text goes back to the box of the chat it was sent to, with its reason:
      // the user may have left by now, and it is not news in another chat. A missing
      // agent has its own notice, which the read below brings.
      const agentMissing = (e as ApiError)?.code === "agent-missing";
      const reason = agentMissing ? null : errorMessage(e, "Could not send message.");
      keepUnsent(target.id, { draft: content, error: reason });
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
    } finally {
      // Released only by the send that claimed it, so a later send that has already
      // taken over keeps its own claim.
      if (pendingSendRef.current?.send === mySend) pendingSendRef.current = null;
    }
  };

  const { leaveChat, pickChat } = useChatOpening({
    chat,
    turn,
    setStartOverride,
    setError,
    refreshHistory,
    setActiveChatId,
    onChatShown,
    onOpenChat,
  });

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
          chatSessionId={session.id}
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
      onStop={() => void stop(session, refreshActiveState)}
      onSendError={setError}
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
        onStart={(content) => startChat(content, send, messageContext)}
        onSendError={setStartError}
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
