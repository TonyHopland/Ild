import type { AiAgent } from "../types";
import { agentLabel } from "../utils/agentLabel";
import { resolveAgentForTag } from "../utils/providerTags";

/** States the agent the backend will run on for `tag`. */
function describeAgentForTag(agents: AiAgent[], tag: string, cannotRun: string): string {
  const { agent, byTag } = resolveAgentForTag(agents, tag);
  const tagSet = tag.trim() !== "";
  if (byTag && agent) return `Runs on ${agentLabel(agent)}`;
  if (agent) {
    return tagSet
      ? `No agent has this tag — runs on the default agent (${agentLabel(agent)})`
      : `Runs on the default agent (${agentLabel(agent)})`;
  }
  return tagSet
    ? `No agent has this tag and no default agent is configured, so ${cannotRun}.`
    : `No default agent is configured, so ${cannotRun}.`;
}

/** An agent tag, resolved as an AI node's is; with `agents` null it states nothing. */
export function AiProviderTagField({
  tag,
  agents,
  onChange,
  id = "ai-provider-tag",
  disabled = false,
  cannotRun = "this node cannot run",
  fieldClassName = "config-field",
  hintClassName = "config-help-text",
}: {
  tag: string;
  agents: AiAgent[] | null;
  onChange: (value: string) => void;
  id?: string;
  disabled?: boolean;
  /** Ends the sentence shown when nothing can be resolved, e.g. "this node cannot run". */
  cannotRun?: string;
  fieldClassName?: string;
  hintClassName?: string;
}) {
  const suggestions = [...new Set((agents ?? []).flatMap((agent) => agent.tags))].sort((a, b) =>
    a.localeCompare(b, undefined, { sensitivity: "base" }),
  );
  return (
    <div className={fieldClassName}>
      <label htmlFor={id}>Agent tag</label>
      <input
        id={id}
        type="text"
        list={`${id}-suggestions`}
        value={tag}
        onChange={(event) => onChange(event.target.value)}
        placeholder="Default agent"
        disabled={disabled}
      />
      <datalist id={`${id}-suggestions`}>
        {suggestions.map((suggestion) => (
          <option key={suggestion} value={suggestion} />
        ))}
      </datalist>
      {agents && (
        <small className={hintClassName}>{describeAgentForTag(agents, tag, cannotRun)}</small>
      )}
    </div>
  );
}
