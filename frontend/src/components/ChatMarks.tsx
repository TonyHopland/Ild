import "./ChatMarks.css";

const WORKING = "Working…";
const UNREAD = "Unread reply";
const NEEDS_YOU = "Needs you: a request is waiting for your decision";

/** The chat has a turn running. `decorative` where the text beside it already says so. */
export function WorkingDot({ decorative = false }: { decorative?: boolean }) {
  return (
    <span
      className="chat-working-dot"
      {...(decorative
        ? { "aria-hidden": true }
        : { role: "img", "aria-label": WORKING, title: WORKING })}
    />
  );
}

/** Marks the chat button, or a past chat, as holding a reply the user has not read. */
export function UnreadDot() {
  return <span className="chat-unread-dot" role="img" aria-label={UNREAD} title={UNREAD} />;
}

/** The chat has a request nobody has decided. */
export function NeedsYouMark() {
  return (
    <span className="chat-needs-you" role="img" aria-label={NEEDS_YOU} title={NEEDS_YOU}>
      !
    </span>
  );
}
