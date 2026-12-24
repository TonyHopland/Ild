import { useState, useEffect, useRef } from "react";
import { useSearchParams } from "react-router";
import type {
  AgentAdapterDescriptor,
  AiAgent,
  AiProvider,
  ApiError,
  CredentialPath,
} from "../../types";
import {
  agentAdapterService,
  aiAgentService,
  aiProviderService,
  type CliConfigureTarget,
} from "../../services/auth";
import ProviderTerminal from "../../components/ProviderTerminal";
import "../../components/providerCards.css";
import InstalledAgentsMenu from "./InstalledAgentsMenu";
import ProviderForm from "./ProviderForm";
import AgentForm from "./AgentForm";
import MoveAgentModal from "./MoveAgentModal";
import ConfigureInCli from "./ConfigureInCli";
import ConfirmModal from "../../components/ConfirmModal";
import { adapterFor, isAntigravity } from "./adapters";

const CREDENTIAL_PATH_LABELS: Record<CredentialPath, string> = {
  gateway: "Gateway",
  "read-only-copy": "Read-only copy",
};

const CREDENTIAL_PATH_HINTS: Record<CredentialPath, string> = {
  gateway:
    "ILD adds the credential to the agent's requests. The agent only ever holds a placeholder.",
  "read-only-copy":
    "Each run gets a copy of the credential that the agent can read, but not change or share with other runs.",
};

/** How often the lists are read again while something on them is in use. */
const IN_USE_REREAD_MS = 3000;

export default function AiProviders() {
  const [providers, setProviders] = useState<AiProvider[]>([]);
  const [agents, setAgents] = useState<AiAgent[]>([]);
  const [adapters, setAdapters] = useState<AgentAdapterDescriptor[]>([]);
  const [isLoading, setIsLoading] = useState(true);
  const [searchParams, setSearchParams] = useSearchParams();
  // The setup checklist links here with ?new=provider to open the new-provider form at once.
  const [providerForm, setProviderForm] = useState<{ provider: AiProvider | null } | null>(() =>
    searchParams.get("new") === "provider" ? { provider: null } : null,
  );
  // The dialogs hold the lists as they were when opened, so that a background read changes nothing in them.
  const [agentForm, setAgentForm] = useState<{
    provider: AiProvider;
    agent: AiAgent | null;
    agents: AiAgent[];
  } | null>(null);
  const [terminalProvider, setTerminalProvider] = useState<AiProvider | null>(null);
  const [configuring, setConfiguring] = useState<(CliConfigureTarget & { name: string }) | null>(
    null,
  );
  const [actionError, setActionError] = useState<string | null>(null);
  const [moving, setMoving] = useState<{ agent: AiAgent; targets: AiProvider[] } | null>(null);
  const [deletion, setDeletion] = useState<{
    title: string;
    message: string;
    items?: string[];
    notes?: string[];
    busy?: boolean;
    run: () => Promise<void>;
  } | null>(null);
  // Which question to delete is the current one, so that a late answer about another is dropped.
  const asked = useRef(0);

  // Reads are numbered as they are asked, so that an older answer never replaces a newer one.
  const reads = useRef({ asked: 0, shown: 0 });
  const readLists = async () => {
    const read = ++reads.current.asked;
    const [providersResult, agentsResult] = await Promise.all([
      aiProviderService.getAll(),
      aiAgentService.getAll(),
    ]);
    if (read < reads.current.shown) return;
    reads.current.shown = read;
    setProviders(providersResult);
    setAgents(agentsResult);
  };

  const loadData = async () => {
    try {
      const [, adaptersResult] = await Promise.all([
        readLists(),
        agentAdapterService.getAdapters(),
      ]);
      setAdapters(adaptersResult);
    } catch (error) {
      console.error("Failed to load AI providers:", error);
    } finally {
      setIsLoading(false);
    }
  };

  useEffect(() => {
    void loadData();
  }, []);

  // Nothing says when a run ends, so while something is shown as in use the lists are read again.
  // Only where that is what a Delete says: another reason would stay when the run ends.
  const anyInUse =
    providers.some((p) => p.inUse && !agents.some((a) => a.aiProviderId === p.id)) ||
    agents.some((a) => a.inUse && !a.isDefault);
  useEffect(() => {
    if (!anyInUse) return;
    let stopped = false;
    let timer: ReturnType<typeof setTimeout>;
    const readLater = () => {
      timer = setTimeout(async () => {
        await readLists().catch((error) => console.error("Failed to load AI providers:", error));
        if (!stopped) readLater();
      }, IN_USE_REREAD_MS);
    };
    readLater();
    return () => {
      stopped = true;
      clearTimeout(timer);
    };
  }, [anyInUse]);

  const closeProviderForm = () => {
    setProviderForm(null);
    if (searchParams.has("new")) setSearchParams({}, { replace: true });
  };

  /** Runs one change, says why it failed, and shows what is stored either way. */
  const act = async (change: () => Promise<unknown>, failure: string) => {
    setActionError(null);
    try {
      await change();
    } catch (error) {
      setActionError((error as ApiError)?.message ?? failure);
    }
    await loadData();
  };

  const askToDeleteAgent = async (agent: AiAgent) => {
    setActionError(null);
    const question = ++asked.current;
    const ask = {
      title: "Delete agent",
      run: () => act(() => aiAgentService.delete(agent.id), "Deleting the agent failed."),
    };
    setDeletion({ ...ask, message: `Checking what uses ${agent.name}…`, busy: true });
    try {
      const { uses, notes } = await aiAgentService.getUsage(agent.id);
      if (asked.current !== question) return;
      setDeletion({
        ...ask,
        message: `Delete the agent ${agent.name}? ${
          uses.length > 0 ? "It is used by:" : "Nothing was found that uses it."
        }`,
        items: uses,
        notes,
      });
    } catch (error) {
      if (asked.current !== question) return;
      setDeletion(null);
      setActionError((error as ApiError)?.message ?? "Could not check what uses the agent.");
    }
  };

  const askToDeleteProvider = (provider: AiProvider) => {
    asked.current++;
    setDeletion({
      title: "Delete provider",
      message: `Delete the provider ${provider.name}? Its stored token is deleted with it and its network rules are removed. Network log entries stay.`,
      run: () => act(() => aiProviderService.delete(provider.id), "Deleting the provider failed."),
    });
  };

  const closeDeletion = () => {
    asked.current++;
    setDeletion(null);
  };

  if (isLoading) {
    return <p className="settings-card-note">Loading...</p>;
  }

  return (
    <>
      <div className="ap-header">
        <div className="settings-pane-header">
          <h2>AI Providers</h2>
        </div>
        <div className="ap-header-actions">
          <InstalledAgentsMenu />
          <button className="btn btn-primary" onClick={() => setProviderForm({ provider: null })}>
            + New Provider
          </button>
        </div>
      </div>

      {actionError && (
        <div role="alert" className="ap-form-error">
          {actionError}
        </div>
      )}

      <div className="provider-list">
        {providers.map((provider) => {
          const own = agents.filter((agent) => agent.aiProviderId === provider.id);
          const signsItself = !!adapterFor(adapters, provider.type)?.cliAuth;
          const typeName = adapterFor(adapters, provider.type)?.displayName || provider.type;
          const canMove = providers.some(
            (other) =>
              other.id !== provider.id && other.type.toLowerCase() === provider.type.toLowerCase(),
          );
          const providerBlocked =
            own.length > 0
              ? "move or delete its agents first."
              : provider.inUse
                ? "a run or chat turn is still using it."
                : null;
          const providerWhy = `why-provider-${provider.id}`;
          return (
            <section key={provider.id} className="provider-card" aria-label={provider.name}>
              <div className="provider-card-header">
                <div className="provider-name">
                  {provider.name}
                  <span className="provider-type">{provider.type}</span>
                </div>
                <div className="repo-actions">
                  <button
                    className="btn btn-secondary btn-small"
                    onClick={() => setProviderForm({ provider })}
                  >
                    Edit
                  </button>
                  {adapterFor(adapters, provider.type)?.canSignIn && (
                    <button
                      className="btn btn-secondary btn-small"
                      onClick={() => setTerminalProvider(provider)}
                      title="Sign this provider in. Change its settings with Configure in CLI."
                    >
                      Sign in
                    </button>
                  )}
                  <button
                    className="btn btn-secondary btn-small"
                    onClick={() =>
                      setConfiguring({ kind: "provider", id: provider.id, name: provider.name })
                    }
                    title="Pick a model and add MCP servers in the provider’s own CLI"
                  >
                    Configure in CLI
                  </button>
                  <button
                    className="btn btn-danger btn-small"
                    disabled={providerBlocked !== null}
                    aria-describedby={providerBlocked ? providerWhy : undefined}
                    onClick={() => askToDeleteProvider(provider)}
                  >
                    Delete
                  </button>
                </div>
                {providerBlocked && (
                  <div className="ap-why" id={providerWhy}>
                    Delete: {providerBlocked}
                  </div>
                )}
              </div>
              <div className="provider-facts">
                {provider.baseUrl && (
                  <span>
                    <span className="repo-label">URL</span>
                    <span className="repo-value">{provider.baseUrl}</span>
                  </span>
                )}
                {provider.model && (
                  <span>
                    <span className="repo-label">Default model</span>
                    <span className="repo-value">{provider.model}</span>
                  </span>
                )}
                {(!signsItself || isAntigravity(provider.type)) && (
                  <span>
                    <span className="repo-label">
                      {isAntigravity(provider.type) ? "Gemini API key" : "API Key"}
                    </span>
                    <span className={`repo-value${provider.apiKey ? " repo-masked" : ""}`}>
                      {provider.apiKey ? "••••••••" : "(not set)"}
                    </span>
                  </span>
                )}
                {provider.type.toLowerCase() === "claude-code" && (
                  <span>
                    <span className="repo-label">Long-lived token</span>
                    <span className={`repo-value${provider.hasApiKey ? " repo-masked" : ""}`}>
                      {provider.hasApiKey ? "••••••••" : "(not set: use Sign in)"}
                    </span>
                  </span>
                )}
                {provider.credentialPath && (
                  <span>
                    <span className="repo-label">Credentials</span>
                    <span
                      className="repo-value"
                      data-testid={`credential-path-${provider.id}`}
                      title={CREDENTIAL_PATH_HINTS[provider.credentialPath]}
                    >
                      {CREDENTIAL_PATH_LABELS[provider.credentialPath]}
                    </span>
                  </span>
                )}
              </div>
              {provider.launchProblem && <div className="ap-why">{provider.launchProblem}</div>}
              {provider.settingsProblem && (
                <div className="ap-why">
                  A stored setting is not used. Edit the provider to see it.
                </div>
              )}
              <div className="provider-repos-head">
                <span>Agents ({own.length})</span>
                <button
                  className="btn btn-primary btn-small"
                  onClick={() => setAgentForm({ provider, agent: null, agents })}
                >
                  + Add agent
                </button>
              </div>
              {own.length === 0 ? (
                <div className="provider-repos-empty">No agents yet.</div>
              ) : (
                <div className="provider-repos">
                  {own.map((agent) => {
                    const why = `why-agent-${agent.id}`;
                    const reasons = [
                      {
                        action: "Set as default",
                        reason: agent.isDefault ? "this agent is the default." : null,
                      },
                      {
                        action: "Move",
                        reason: canMove ? null : `there is no other ${typeName} provider.`,
                      },
                      {
                        action: "Delete",
                        reason: agent.isDefault
                          ? "choose another default first."
                          : agent.inUse
                            ? "a run or chat turn is using it."
                            : null,
                      },
                    ];
                    const [defaultBlocked, moveBlocked, deleteBlocked] = reasons.map((r, i) =>
                      r.reason ? `${why}-${i}` : undefined,
                    );
                    return (
                      <div key={agent.id} className="repo-row" role="group" aria-label={agent.name}>
                        <div className="repo-row-line">
                          <div className="repo-id">
                            <div className="repo-name">
                              {agent.name}
                              {agent.isDefault && <span className="ap-default-badge">Default</span>}
                              {agent.tags.map((tag) => (
                                <span key={tag} className="ap-tag-badge">
                                  {tag}
                                </span>
                              ))}
                            </div>
                            <div className="repo-url">
                              {agent.effectiveModel || "CLI's default model"}
                            </div>
                            {agent.launchProblem &&
                              agent.launchProblem !== provider.launchProblem && (
                                <div className="ap-why">{agent.launchProblem}</div>
                              )}
                            {agent.settingsProblem && (
                              <div className="ap-why">
                                A stored setting is not used. Edit the agent to see it.
                              </div>
                            )}
                          </div>
                          <div className="repo-actions">
                            <button
                              className="btn btn-secondary btn-small"
                              disabled={!!defaultBlocked}
                              aria-describedby={defaultBlocked}
                              onClick={() =>
                                void act(
                                  () => aiAgentService.setDefault(agent.id),
                                  "Setting the default agent failed.",
                                )
                              }
                              title="AI nodes without a matching tag run on the default agent"
                            >
                              Set as default
                            </button>
                            <button
                              className="btn btn-secondary btn-small"
                              onClick={() => setAgentForm({ provider, agent, agents })}
                            >
                              Edit
                            </button>
                            <button
                              className="btn btn-secondary btn-small"
                              onClick={() =>
                                setConfiguring({ kind: "agent", id: agent.id, name: agent.name })
                              }
                              title="Change this agent’s own settings in its CLI"
                            >
                              Configure in CLI
                            </button>
                            <button
                              className="btn btn-secondary btn-small"
                              disabled={!!moveBlocked}
                              aria-describedby={moveBlocked}
                              onClick={() =>
                                setMoving({
                                  agent,
                                  targets: providers.filter(
                                    (p) =>
                                      p.id !== agent.aiProviderId &&
                                      p.type.toLowerCase() === agent.providerType.toLowerCase(),
                                  ),
                                })
                              }
                            >
                              Move
                            </button>
                            <button
                              className="btn btn-danger btn-small"
                              disabled={!!deleteBlocked}
                              aria-describedby={deleteBlocked}
                              onClick={() => void askToDeleteAgent(agent)}
                            >
                              Delete
                            </button>
                          </div>
                          {reasons.some((r) => r.reason) && (
                            <div className="ap-why">
                              {reasons.map(
                                (r, i) =>
                                  r.reason && (
                                    <span key={r.action} id={`${why}-${i}`}>
                                      {r.action}: {r.reason}
                                    </span>
                                  ),
                              )}
                            </div>
                          )}
                        </div>
                      </div>
                    );
                  })}
                </div>
              )}
            </section>
          );
        })}
      </div>

      {moving && (
        <MoveAgentModal
          agent={moving.agent}
          targets={moving.targets}
          onClose={() => setMoving(null)}
          onMoved={async () => {
            await loadData();
            setMoving(null);
          }}
        />
      )}

      <ConfirmModal
        isOpen={deletion !== null}
        title={deletion?.title ?? ""}
        message={deletion?.message ?? ""}
        items={deletion?.items}
        notes={deletion?.notes}
        busy={deletion?.busy}
        onCancel={closeDeletion}
        onConfirm={() => {
          const run = deletion?.run;
          setDeletion(null);
          void run?.();
        }}
      />

      {terminalProvider && (
        <ProviderTerminal
          providerId={terminalProvider.id}
          providerName={terminalProvider.name}
          onClose={() => setTerminalProvider(null)}
        />
      )}

      {configuring && (
        <ConfigureInCli
          key={`${configuring.kind}-${configuring.id}`}
          target={configuring}
          name={configuring.name}
          onClose={() => setConfiguring(null)}
          onSaved={async () => {
            await loadData();
            setConfiguring(null);
          }}
        />
      )}

      {providerForm && (
        <ProviderForm
          provider={providerForm.provider}
          adapters={adapters}
          onClose={closeProviderForm}
          onSaved={async () => {
            await loadData();
            closeProviderForm();
          }}
        />
      )}

      {agentForm && (
        <AgentForm
          provider={agentForm.provider}
          agent={agentForm.agent}
          agents={agentForm.agents}
          onClose={() => setAgentForm(null)}
          onSaved={async () => {
            await loadData();
            setAgentForm(null);
          }}
        />
      )}

      <style>{`
        .ap-header {
          display: flex;
          flex-wrap: wrap;
          gap: 0.6rem;
          justify-content: space-between;
          align-items: center;
          margin-bottom: 1rem;
        }

        .ap-header-actions {
          display: flex;
          flex-wrap: wrap;
          justify-content: flex-end;
          align-items: center;
          gap: 0.6rem;
          margin-left: auto;
        }

        /* Hung from the whole button row on a phone: from its own button it would leave the screen. */
        @media (max-width: 767px) {
          .ap-header-actions {
            position: relative;
          }

          .ap-header-actions .ap-agents-wrap {
            position: static;
          }
        }

        .ap-default-badge {
          font-size: 0.65rem;
          font-weight: 600;
          padding: 0.125rem 0.375rem;
          border-radius: 0.25rem;
          background-color: #1a3a2a;
          color: #22c55e;
        }

        .ap-tag-badge {
          font-size: 0.65rem;
          font-weight: 500;
          padding: 0.125rem 0.375rem;
          border-radius: 0.25rem;
          background-color: #1e2a3a;
          color: #93c5fd;
        }

        .ap-tag-move {
          margin-top: 0.375rem;
          font-size: 0.75rem;
          color: #f59e0b;
        }

        .ap-form-error {
          margin-top: 0.75rem;
          font-size: 0.8rem;
          color: #ef4444;
        }

        .modal-body .form-group {
          display: flex;
          flex-direction: column;
          gap: 0.25rem;
        }

        .modal-body label {
          font-size: 0.75rem;
          color: #a0a0b0;
        }

        .modal-body input,
        .modal-body select,
        .modal-body textarea {
          padding: 0.5rem;
          background-color: #2a2a40;
          border: 1px solid #3a3a5c;
          border-radius: 0.375rem;
          color: #e0e0e0;
          font-size: 0.875rem;
        }

        .modal-body textarea {
          font-family: inherit;
          resize: vertical;
        }

        /* Schema-driven adapter config fields (AdapterConfigFields) reuse the
           LoopEditor class names, which aren't in scope here — mirror the
           .form-group layout so they sit flush with the fixed fields. */
        .modal-body .config-field {
          display: flex;
          flex-direction: column;
          gap: 0.25rem;
        }

        .modal-body .config-help-text {
          font-size: 0.7rem;
          color: #707090;
          line-height: 1.4;
        }

        .modal-body .config-field .checkbox-label {
          flex-direction: row;
          align-items: center;
          gap: 0.5rem;
          cursor: pointer;
        }

        .modal-body textarea.ap-settings {
          font-family: monospace;
        }
        .ap-unconverted {
          margin-top: 0.5rem;
          font-size: 0.8rem;
          color: #f59e0b;
        }
        .ap-unconverted p { margin: 0 0 0.25rem; overflow-wrap: anywhere; }
        .ap-unconverted pre {
          margin: 0;
          white-space: pre-wrap;
          overflow-wrap: anywhere;
        }
        .ap-cli-note {
          font-size: 0.8rem;
          color: #a0a0b0;
          background-color: #2a2a40;
          border: 1px solid #3a3a5c;
          padding: 0.5rem 0.75rem;
          border-radius: 0.375rem;
          line-height: 1.4;
        }

        .ap-cli-note code {
          background-color: #1e1e30;
          padding: 0 0.25rem;
          border-radius: 0.25rem;
        }

        .provider-list .provider-card-header,
        .provider-list .provider-repos-head {
          flex-wrap: wrap;
          gap: 0.6rem;
        }

        .provider-list .provider-name,
        .provider-list .repo-name {
          display: flex;
          flex-wrap: wrap;
          align-items: center;
          gap: 0.5rem;
        }

        .provider-list .repo-row-line {
          grid-template-columns: 1fr auto;
          row-gap: 0.35rem;
        }

        .provider-list .repo-actions {
          flex-wrap: wrap;
        }

        /* A row of its own, so a reason never moves the buttons it is about. */
        .provider-list .ap-why {
          grid-column: 1 / -1;
          flex-basis: 100%;
          display: flex;
          flex-wrap: wrap;
          justify-content: flex-end;
          gap: 0 0.75rem;
          font-size: 0.7rem;
          color: #a0a0b0;
        }

        /* A problem of the whole provider is inset like the facts above it. */
        .provider-list .provider-card > .ap-why {
          padding: 0 1.25rem 0.75rem;
          justify-content: flex-start;
          overflow-wrap: anywhere;
        }

        .provider-list .provider-facts,
        .provider-list .repo-id {
          overflow-wrap: anywhere;
        }

        @media (max-width: 767px) {
          .provider-list .repo-row-line {
            gap: 0.6rem;
          }

          /* Beside a short name only, the buttons would move from card to card. */
          .provider-list .provider-card-header .repo-actions {
            flex-basis: 100%;
          }

          .provider-list .ap-why {
            justify-content: flex-start;
          }

          .provider-list .provider-facts {
            flex-direction: column;
            gap: 0.4rem;
          }
        }

        .ap-form-note {
          margin: 0 0 0.75rem;
          font-size: 0.8rem;
          color: #a0a0b0;
          line-height: 1.4;
        }

        .ap-changes {
          font-size: 0.8rem;
          line-height: 1.4;
          overflow-wrap: anywhere;
        }

        .ap-changes p {
          margin: 0 0 0.25rem;
        }

        .ap-changes ul {
          margin: 0;
          padding-left: 1.25rem;
        }

        .modal-body .form-group small {
          font-size: 0.7rem;
          color: #707090;
          line-height: 1.4;
        }

        .ap-setting-head {
          display: flex;
          align-items: center;
          gap: 0.5rem;
        }

        .ap-setting-head label {
          flex: 1;
          min-width: 0;
        }

        /* As wide either way: the label beside it must not rewrap when the value changes hands. */
        .ap-source {
          flex: none;
          width: 7rem;
          text-align: center;
          white-space: nowrap;
          font-size: 0.65rem;
          font-weight: 600;
          padding: 0.125rem 0.375rem;
          border-radius: 0.25rem;
          background-color: #2d2d44;
          color: #a0a0b0;
        }

        .ap-source.is-own {
          background-color: #1e2a3a;
          color: #93c5fd;
        }

        .modal-body .ap-toggle {
          flex: none;
          width: 8rem;
        }

        @media (max-width: 767px) {
          .ap-setting-head {
            flex-wrap: wrap;
          }

          .ap-setting-head label {
            flex-basis: 100%;
          }
        }

        .modal-body .ap-setting input[readonly],
        .modal-body .ap-setting textarea[readonly] {
          background-color: transparent;
          border-style: dashed;
          color: #a0a0b0;
        }

        .modal-body .ap-setting textarea {
          font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace;
          font-size: 0.8rem;
        }

        .ap-result-label {
          font-size: 0.7rem;
          color: #a0a0b0;
        }

        .ap-result {
          margin: 0;
          max-height: 5.5rem;
          overflow: auto;
          padding: 0.5rem;
          border-radius: 0.375rem;
          background-color: #15151e;
          color: #c0c0d0;
          font-size: 0.75rem;
          white-space: pre-wrap;
          overflow-wrap: anywhere;
        }

        .ap-result-json {
          max-height: 21rem;
        }
      `}</style>
    </>
  );
}
