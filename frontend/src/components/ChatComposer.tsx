/**
 * The message box and its buttons, the same in the open chat and in the new chat.
 * Grows with what is typed; Enter sends, Shift+Enter adds a line, as in a run's
 * feedback box.
 */
export function ChatComposer({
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
