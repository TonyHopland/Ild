import { useContext, useEffect, useState } from "react";
import { chatService } from "../services/auth";
import { WorkItemStatus, type ChatListedItem } from "../types";
import { workItemStatusLabel } from "../utils/labels";
import { SettingsOpenContext } from "./settingsOpen";

/** The work items the chat created, read anew each time the settings are opened. */
export function ChatCreatedItems({ chatSessionId }: { chatSessionId: string }) {
  const open = useContext(SettingsOpenContext);
  const [items, setItems] = useState<ChatListedItem[] | null>(null);
  const [failed, setFailed] = useState(false);
  const [showDone, setShowDone] = useState(false);

  useEffect(() => {
    if (!open) return;
    let current = true;
    setFailed(false);
    chatService
      .createdWorkItems(chatSessionId)
      .then((read) => current && setItems(read))
      .catch(() => current && setFailed(true));
    return () => {
      current = false;
    };
  }, [chatSessionId, open]);

  const notDone = items?.filter((i) => i.status !== WorkItemStatus.Done) ?? [];
  const done = items?.filter((i) => i.status === WorkItemStatus.Done) ?? [];
  const shown = showDone ? [...notDone, ...done] : notDone;

  return (
    <>
      <span className="chat-field-label">Created by this chat</span>
      {failed ? (
        <span className="chat-error" role="alert">
          Could not load the work items this chat created.
        </span>
      ) : !items ? (
        <span className="chat-muted">Loading work items…</span>
      ) : items.length === 0 ? (
        <span className="chat-muted">This chat has not created any work items.</span>
      ) : (
        <>
          {shown.length > 0 && (
            <ul className="chat-created-list" aria-label="Work items created by this chat">
              {shown.map((item) => (
                <li key={item.workItemId} className="chat-created-item">
                  <span className="chat-listed-id">{item.workItemId}</span>
                  <span className="chat-created-title">{item.title}</span>
                  <span className="chat-listed-status">
                    {item.status && workItemStatusLabel(item.status)}
                  </span>
                </li>
              ))}
            </ul>
          )}
          {!showDone && done.length > 0 && (
            <button
              type="button"
              className="btn btn-secondary btn-sm chat-created-done"
              onClick={() => setShowDone(true)}
            >
              Show {done.length} done
            </button>
          )}
        </>
      )}
    </>
  );
}
