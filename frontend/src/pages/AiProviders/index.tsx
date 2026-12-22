import { useState, useEffect } from "react";
import { useSearchParams } from "react-router";
import type {
  AgentAdapterDescriptor,
  AiAgent,
  AiProvider,
  ApiError,
  CredentialPath,
} from "../../types";
import { agentAdapterService, aiAgentService, aiProviderService } from "../../services/auth";
import ProviderTerminal from "../../components/ProviderTerminal";
import "../../components/providerCards.css";
import InstalledAgentsMenu from "./InstalledAgentsMenu";
import ProviderForm from "./ProviderForm";
import AgentForm from "./AgentForm";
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
  const [agentForm, setAgentForm] = useState<{
    provider: AiProvider;
    agent: AiAgent | null;
  } | null>(null);
  const [terminalProvider, setTerminalProvider] = useState<AiProvider | null>(null);
  const [defaultError, setDefaultError] = useState<string | null>(null);

  const loadData = async () => {
    try {
      const [providersResult, agentsResult, adaptersResult] = await Promise.all([
        aiProviderService.getAll(),
        aiAgentService.getAll(),
        agentAdapterService.getAdapters(),
      ]);
      setProviders(providersResult);
      setAgents(agentsResult);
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

  const closeProviderForm = () => {
    setProviderForm(null);
    if (searchParams.has("new")) setSearchParams({}, { replace: true });
  };

  const handleSetDefault = async (agent: AiAgent) => {
    setDefaultError(null);
    try {
      await aiAgentService.setDefault(agent.id);
    } catch (error) {
      setDefaultError((error as ApiError)?.message ?? "Setting the default agent failed.");
    }
    await loadData();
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

      {defaultError && (
        <div role="alert" className="ap-form-error">
          {defaultError}
        </div>
      )}

      <div className="provider-list">
        {providers.map((provider) => {
          const own = agents.filter((agent) => agent.aiProviderId === provider.id);
          const signsItself = !!adapterFor(adapters, provider.type)?.cliAuth;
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
                  <button
                    className="btn btn-secondary btn-small"
                    onClick={() => setTerminalProvider(provider)}
                    title="Open an interactive terminal session with this provider"
                  >
                    Open terminal
                  </button>
                </div>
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
                      {provider.hasApiKey ? "••••••••" : "(not set: open the terminal)"}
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
              <div className="provider-repos-head">
                <span>Agents ({own.length})</span>
                <button
                  className="btn btn-primary btn-small"
                  onClick={() => setAgentForm({ provider, agent: null })}
                >
                  + Add agent
                </button>
              </div>
              {own.length === 0 ? (
                <div className="provider-repos-empty">No agents yet.</div>
              ) : (
                <div className="provider-repos">
                  {own.map((agent) => (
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
                        </div>
                        <div className="repo-actions">
                          <button
                            className="btn btn-secondary btn-small"
                            disabled={agent.isDefault}
                            onClick={() => void handleSetDefault(agent)}
                            title={
                              agent.isDefault
                                ? "This agent is the default"
                                : "AI nodes without a matching tag run on the default agent"
                            }
                          >
                            Set as default
                          </button>
                          <button
                            className="btn btn-secondary btn-small"
                            onClick={() => setAgentForm({ provider, agent })}
                          >
                            Edit
                          </button>
                        </div>
                      </div>
                    </div>
                  ))}
                </div>
              )}
            </section>
          );
        })}
      </div>

      {terminalProvider && (
        <ProviderTerminal
          providerId={terminalProvider.id}
          providerName={terminalProvider.name}
          onClose={() => setTerminalProvider(null)}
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
          agents={agents}
          adapters={adapters}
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

        .ap-masked {
          letter-spacing: 0.125rem;
          user-select: none;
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
        }

        .provider-list .provider-facts,
        .provider-list .repo-id {
          overflow-wrap: anywhere;
        }

        @media (max-width: 767px) {
          .provider-list .repo-row-line {
            gap: 0.6rem;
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
          height: 5.5rem;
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
          height: 21rem;
        }
      `}</style>
    </>
  );
}
