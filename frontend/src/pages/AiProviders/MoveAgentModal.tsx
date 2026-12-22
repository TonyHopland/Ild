import { useCallback, useEffect, useState } from "react";
import type { AiAgent, AiProvider, ApiError } from "../../types";
import { aiAgentService } from "../../services/auth";

/** Moves an agent to another provider of its type, after showing what the server says will change. */
export default function MoveAgentModal({
  agent,
  targets,
  onClose,
  onMoved,
}: {
  agent: AiAgent;
  /** The other providers of the agent's type; at least one. */
  targets: AiProvider[];
  onClose: () => void;
  onMoved: () => Promise<void>;
}) {
  const [targetId, setTargetId] = useState(targets.length === 1 ? targets[0].id : "");
  // Held with the provider it was worked out for, so another choice never shows it.
  const [preview, setPreview] = useState<{ targetId: string; changes: string[] } | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [moving, setMoving] = useState(false);
  const changes = preview?.targetId === targetId ? preview.changes : null;

  const load = useCallback(
    async (id: string) => {
      const result = await aiAgentService.previewMove(agent.id, id);
      return { targetId: id, changes: result.changes };
    },
    [agent.id],
  );

  useEffect(() => {
    setError(null);
    if (!targetId) return;
    // An answer that comes after another provider was picked is dropped.
    let current = true;
    load(targetId).then(
      (loaded) => current && setPreview(loaded),
      (e: ApiError) =>
        current && setError(e?.message ?? "Could not work out what the move changes."),
    );
    return () => {
      current = false;
    };
  }, [targetId, load]);

  const move = async () => {
    if (!changes) return;
    setMoving(true);
    setError(null);
    try {
      await aiAgentService.move(agent.id, targetId, changes);
    } catch (e) {
      setError((e as ApiError)?.message ?? "Moving the agent failed.");
      // What would change may be what failed it, so it is shown as it is now.
      setPreview(await load(targetId).catch(() => null));
      setMoving(false);
      return;
    }
    await onMoved();
  };

  // A move under way reports here: closed, its end would close whichever dialog is open by then.
  const close = () => {
    if (!moving) onClose();
  };

  return (
    <div className="modal-overlay" onMouseDown={close}>
      <div
        className="modal-content"
        role="dialog"
        aria-modal="true"
        aria-label="Move agent"
        onMouseDown={(e) => e.stopPropagation()}
      >
        <div className="modal-header">
          <h2>Move {agent.name}</h2>
          <button className="btn-close" aria-label="Close" disabled={moving} onClick={close}>
            &times;
          </button>
        </div>
        <div className="modal-body">
          <p className="ap-form-note">
            The agent keeps its name, tags, default mark and own parallel limit, so whatever uses it
            keeps working.
          </p>
          <div className="form-group">
            <label htmlFor="moveTarget">Move from {agent.providerName} to</label>
            <select
              id="moveTarget"
              value={targetId}
              disabled={moving}
              onChange={(e) => setTargetId(e.target.value)}
            >
              <option value="">Select provider…</option>
              {targets.map((p) => (
                <option key={p.id} value={p.id}>
                  {p.name}
                </option>
              ))}
            </select>
          </div>
          {changes && (
            <div className="ap-changes">
              {changes.length === 0 ? (
                <p>Nothing changes for this agent.</p>
              ) : (
                <>
                  <p>This changes for the agent:</p>
                  <ul>
                    {changes.map((change) => (
                      <li key={change}>{change}</li>
                    ))}
                  </ul>
                </>
              )}
            </div>
          )}
          {error && (
            <div role="alert" className="ap-form-error">
              {error}
            </div>
          )}
        </div>
        <div className="modal-footer">
          <button className="btn btn-secondary" disabled={moving} onClick={close}>
            Cancel
          </button>
          <button
            className="btn btn-primary"
            disabled={!changes || moving}
            onClick={() => void move()}
          >
            Move
          </button>
        </div>
      </div>
    </div>
  );
}
