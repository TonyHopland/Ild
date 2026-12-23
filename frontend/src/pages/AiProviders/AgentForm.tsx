import { useEffect, useState, type ReactNode } from "react";
import type {
  AgentAdapterDescriptor,
  AiAgent,
  AiAgentInput,
  AiAgentPreview,
  AiAgentSettingName,
  AiProvider,
  ConfigFieldDescriptor,
} from "../../types";
import { agentAdapterService, aiAgentService } from "../../services/auth";
import { agentLabel } from "../../utils/agentLabel";
import { sameTag } from "../../utils/providerTags";
import { adapterFor, isSettingField } from "./adapters";
import { FieldError, saveProblem, type SaveProblem } from "./saveProblem";

/** How long typing pauses before the server is asked what the agent would get. */
const PREVIEW_DELAY_MS = 300;

const MERGE_NOTES: Record<Exclude<AiAgentSettingName, "model">, string> = {
  customMcpServersJson:
    "Added to the provider's value and replaces only what it names; null removes something.",
  opencodeConfigJson:
    "Added to the provider's value and replaces only what it names; null removes something.",
  extraArgs: "Added to the provider's value and replaces only the flags it names.",
};

/** The tags typed into the comma-separated Tags field, first spelling of each kept. */
const parseTags = (text: string) =>
  text
    .split(",")
    .map((tag) => tag.trim())
    .filter((tag, index, all) => tag !== "" && all.findIndex((t) => sameTag(t, tag)) === index);

const prettyJson = (json: string) => {
  try {
    return JSON.stringify(JSON.parse(json), null, 2);
  } catch {
    return json;
  }
};

/** One setting: whose value it is, the switch between the two, and the value itself. */
function Setting({
  id,
  label,
  own,
  onToggle,
  children,
}: {
  id: string;
  label: string;
  own: boolean;
  onToggle: () => void;
  children: ReactNode;
}) {
  return (
    <div className="form-group ap-setting" role="group" aria-label={label}>
      <div className="ap-setting-head">
        <label htmlFor={id}>{label}</label>
        <span className={`ap-source${own ? " is-own" : ""}`}>
          {own ? "Own value" : "Provider's value"}
        </span>
        <button type="button" className="btn btn-secondary btn-small ap-toggle" onClick={onToggle}>
          {own ? "Use provider's" : "Set own value"}
        </button>
      </div>
      {children}
    </div>
  );
}

export default function AgentForm({
  provider,
  agent,
  agents,
  adapters,
  onClose,
  onSaved,
}: {
  provider: AiProvider;
  /** Null for a new agent. */
  agent: AiAgent | null;
  /** Every agent, for saying whom a tag would move from. */
  agents: AiAgent[];
  adapters: AgentAdapterDescriptor[];
  onClose: () => void;
  onSaved: () => Promise<void>;
}) {
  const [name, setName] = useState(agent?.name ?? "");
  const [tagsText, setTagsText] = useState((agent?.tags ?? []).join(", "));
  // The text typed for a setting is kept while the provider's is shown, so switching back restores it.
  const [values, setValues] = useState<Record<AiAgentSettingName, string>>({
    model: agent?.model ?? "",
    customMcpServersJson: agent?.customMcpServersJson ?? "",
    opencodeConfigJson: agent?.opencodeConfigJson ?? "",
    extraArgs: agent?.extraArgs ?? "",
  });
  const [own, setOwn] = useState({
    model: !!agent?.model,
    customMcpServersJson: !!agent?.customMcpServersJson,
    opencodeConfigJson: !!agent?.opencodeConfigJson,
    extraArgs: !!agent?.extraArgs,
    parallelism: !!agent?.parallelism,
  });
  const [limit, setLimit] = useState(agent?.parallelism ?? 0);
  const [schema, setSchema] = useState<ConfigFieldDescriptor[]>([]);
  const [preview, setPreview] = useState<{
    result: AiAgentPreview;
    sentModel: string;
  } | null>(null);
  const [previewFailed, setPreviewFailed] = useState(false);
  const [schemaFailed, setSchemaFailed] = useState(false);
  const [problem, setProblem] = useState<SaveProblem | null>(null);
  const [saving, setSaving] = useState(false);

  const modelSupport = adapterFor(adapters, provider.type)?.modelSupport;
  const supportsModel = modelSupport === "Required" || modelSupport === "Optional";

  useEffect(() => {
    let cancelled = false;
    agentAdapterService
      .getConfigSchema(provider.type)
      .then((found) => {
        if (!cancelled) setSchema(Array.isArray(found) ? found : []);
      })
      .catch(() => {
        if (!cancelled) setSchemaFailed(true);
      });
    return () => {
      cancelled = true;
    };
  }, [provider.type]);

  const ownValue = (field: AiAgentSettingName) => (own[field] ? values[field] : "");
  const model = ownValue("model");
  const customMcpServersJson = ownValue("customMcpServersJson");
  const opencodeConfigJson = ownValue("opencodeConfigJson");
  const extraArgs = ownValue("extraArgs");

  useEffect(() => {
    let stale = false;
    const timer = setTimeout(() => {
      aiAgentService
        .preview({
          aiProviderId: provider.id,
          model,
          customMcpServersJson,
          opencodeConfigJson,
          extraArgs,
        })
        .then((result) => {
          if (stale) return;
          setPreview({ result, sentModel: model });
          setPreviewFailed(false);
        })
        .catch(() => {
          if (!stale) setPreviewFailed(true);
        });
    }, PREVIEW_DELAY_MS);
    return () => {
      stale = true;
      clearTimeout(timer);
    };
  }, [provider.id, model, customMcpServersJson, opencodeConfigJson, extraArgs]);

  const settingFields = schema.flatMap((field) =>
    isSettingField(field.name) ? [{ name: field.name, label: field.label }] : [],
  );
  const shownFields = [
    "name",
    "tags",
    "parallelism",
    ...(supportsModel ? ["model"] : []),
    ...settingFields.map((field) => field.name),
  ];
  const saveErrorAt = (field: string) => (problem?.field === field ? problem.message : null);
  const settingError = (field: AiAgentSettingName) =>
    saveErrorAt(field) ??
    // After a failed preview the last answer is about values no longer in the form.
    (previewFailed ? null : preview?.result.problems.find((p) => p.field === field)?.message) ??
    null;

  const change = (field: AiAgentSettingName, value: string) => {
    setValues((current) => ({ ...current, [field]: value }));
    setProblem((current) => (current?.field === field ? null : current));
  };
  const toggle = (field: keyof typeof own) => {
    setOwn((current) => ({ ...current, [field]: !current[field] }));
    setProblem((current) => (current?.field === field ? null : current));
  };

  // A tag has one holder, so saving one another agent holds takes it from them.
  const tagMoves = parseTags(tagsText).flatMap((tag) => {
    const holder = agents.find(
      (other) => other.id !== agent?.id && other.tags.some((held) => sameTag(held, tag)),
    );
    return holder ? [{ tag, from: agentLabel(holder) }] : [];
  });

  const handleSave = async () => {
    // A setting the form does not offer for this type is sent back as stored.
    const sent = (field: AiAgentSettingName) =>
      shownFields.includes(field) ? ownValue(field) : (agent?.[field] ?? "");
    const data: AiAgentInput = {
      aiProviderId: provider.id,
      name,
      tags: parseTags(tagsText),
      parallelism: own.parallelism ? limit : 0,
      model: sent("model"),
      customMcpServersJson: sent("customMcpServersJson"),
      opencodeConfigJson: sent("opencodeConfigJson"),
      extraArgs: sent("extraArgs"),
    };
    setProblem(null);
    setSaving(true);
    try {
      if (agent) await aiAgentService.update(agent.id, data);
      else await aiAgentService.create(data);
    } catch (error) {
      setProblem(saveProblem(error, "Saving the agent failed."));
      setSaving(false);
      return;
    }
    await onSaved();
  };

  // Until a preview without an own model has answered, the provider's stored one stands in.
  const inheritedModel = preview?.sentModel === "" ? preview.result.model : provider.model;

  const resultOf = (field: Exclude<AiAgentSettingName, "model">) => {
    if (previewFailed) return "Could not work out the result.";
    if (!preview) return "…";
    if (preview.result.problems.some((p) => p.field === field)) return "—";
    const value = preview.result[field];
    if (!value) return "Nothing";
    return field === "extraArgs" ? value : prettyJson(value);
  };

  return (
    <div className="modal-overlay" onMouseDown={onClose}>
      <div
        className="modal-content"
        onMouseDown={(e) => e.stopPropagation()}
        role="dialog"
        aria-modal="true"
        aria-label={agent ? "Edit Agent" : "New Agent"}
      >
        <div className="modal-header">
          <h2>{agent ? "Edit Agent" : "New Agent"}</h2>
          <button className="btn-close" onClick={onClose}>
            &times;
          </button>
        </div>
        <div className="modal-body">
          <p className="ap-form-note">
            An agent of {provider.name}. What it has no value of its own for is the
            provider&rsquo;s.
          </p>
          <div className="form-group">
            <label htmlFor="agentName">Name</label>
            <input
              id="agentName"
              type="text"
              value={name}
              onChange={(e) => setName(e.target.value)}
              required
            />
            <FieldError message={saveErrorAt("name")} />
          </div>
          <div className="form-group">
            <label htmlFor="agentTags">Tags (comma-separated)</label>
            <input
              id="agentTags"
              type="text"
              value={tagsText}
              onChange={(e) => setTagsText(e.target.value)}
              placeholder="QA, Fast, Thinking"
            />
            <small>AI nodes with one of these tags run on this agent.</small>
            {tagMoves.map((move) => (
              <div key={move.tag} className="ap-tag-move">
                Saving moves {move.tag} from {move.from}
              </div>
            ))}
            <FieldError message={saveErrorAt("tags")} />
          </div>
          {supportsModel && (
            <Setting
              id="agent-model"
              label="Model"
              own={own.model}
              onToggle={() => toggle("model")}
            >
              <input
                id="agent-model"
                type="text"
                value={own.model ? values.model : (inheritedModel ?? "")}
                readOnly={!own.model}
                placeholder={
                  own.model ? "An alias or a full model id" : "The CLI's own default model"
                }
                onChange={(e) => change("model", e.target.value)}
              />
              <FieldError message={settingError("model")} />
            </Setting>
          )}
          <FieldError
            message={
              schemaFailed
                ? "Could not load the other settings of this provider type. Close the form and try again."
                : null
            }
          />
          {settingFields.map(({ name: field, label }) => (
            <Setting
              key={field}
              id={`agent-${field}`}
              label={label}
              own={own[field]}
              onToggle={() => toggle(field)}
            >
              <textarea
                id={`agent-${field}`}
                rows={3}
                value={own[field] ? values[field] : (provider[field] ?? "")}
                readOnly={!own[field]}
                placeholder={own[field] ? "" : "The provider sets nothing"}
                spellCheck={false}
                onChange={(e) => change(field, e.target.value)}
              />
              <FieldError message={settingError(field)} />
              <small>{MERGE_NOTES[field]}</small>
              <span className="ap-result-label">The agent gets</span>
              <pre
                className={field === "extraArgs" ? "ap-result" : "ap-result ap-result-json"}
                data-testid={`result-${field}`}
              >
                {resultOf(field)}
              </pre>
            </Setting>
          ))}
          <Setting
            id="agent-parallelism"
            label="Parallel limit"
            own={own.parallelism}
            onToggle={() => toggle("parallelism")}
          >
            <input
              id="agent-parallelism"
              type={own.parallelism ? "number" : "text"}
              min={1}
              max={1000}
              value={own.parallelism ? limit || "" : provider.parallelism || "Unlimited"}
              readOnly={!own.parallelism}
              onChange={(e) => setLimit(parseInt(e.target.value, 10) || 0)}
            />
            <FieldError message={saveErrorAt("parallelism")} />
            <small>
              An own limit applies beside the provider&rsquo;s, which counts all its agents
              together.
            </small>
          </Setting>
          <FieldError
            message={problem && !shownFields.includes(problem.field ?? "") ? problem.message : null}
          />
        </div>
        <div className="modal-footer">
          <button className="btn btn-secondary" onClick={onClose}>
            Cancel
          </button>
          <button className="btn btn-primary" disabled={saving} onClick={() => void handleSave()}>
            {agent ? "Update" : "Create"}
          </button>
        </div>
      </div>
    </div>
  );
}
