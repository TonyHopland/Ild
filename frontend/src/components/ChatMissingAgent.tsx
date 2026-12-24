import { useEffect, useState } from "react";
import { aiAgentService } from "../services/auth";
import type { AiAgent, ApiError } from "../types";
import { agentLabel } from "../utils/agentLabel";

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
