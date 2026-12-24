import { useEffect, useState } from "react";
import Markdown from "react-markdown";
import type { AgentAdapterDescriptor, AiProvider, ConfigFieldDescriptor } from "../../types";
import { agentAdapterService, aiProviderService } from "../../services/auth";
import AdapterConfigFields from "../../components/AdapterConfigFields";
import { adapterFor, isAntigravity, prettyJson } from "./adapters";
import FormDialog from "./FormDialog";
import { FieldError, NotUsed, saveProblem, Unconverted, type SaveProblem } from "./saveProblem";

const NOT_USED_DELAY_MS = 300;

export default function ProviderForm({
  provider,
  adapters,
  onClose,
  onSaved,
}: {
  /** Null for a new provider, which gets its first agent with it. */
  provider: AiProvider | null;
  adapters: AgentAdapterDescriptor[];
  onClose: () => void;
  onSaved: () => Promise<void>;
}) {
  const [name, setName] = useState(provider?.name ?? "");
  // Null until edited: the first agent is named after the provider.
  const [agentName, setAgentName] = useState<string | null>(null);
  const [type, setType] = useState(provider?.type ?? "");
  const [baseUrl, setBaseUrl] = useState(provider?.baseUrl ?? "");
  const [apiKey, setApiKey] = useState("");
  const [storedSettings] = useState(() => prettyJson(provider?.settings ?? ""));
  const [settings, setSettings] = useState(storedSettings);
  const [dismissed, setDismissed] = useState(false);
  const [notUsed, setNotUsed] = useState(provider?.notUsed);
  const [parallelism, setParallelism] = useState(provider?.parallelism ?? 0);
  const [problem, setProblem] = useState<SaveProblem | null>(null);
  const [saving, setSaving] = useState(false);
  const [configSchema, setConfigSchema] = useState<ConfigFieldDescriptor[]>([]);
  const [extraArgs, setExtraArgs] = useState(provider?.extraArgs ?? "");

  useEffect(() => {
    if (!type || !settings.trim()) {
      setNotUsed([]);
      return;
    }
    let stale = false;
    const timer = setTimeout(() => {
      aiProviderService
        .notUsed({ id: provider?.id, name, type, baseUrl, settings })
        .then((found) => {
          if (!stale) setNotUsed(found.notUsed);
        })
        // The note is a help: without an answer the form is as usable.
        .catch(() => {});
    }, NOT_USED_DELAY_MS);
    return () => {
      stale = true;
      clearTimeout(timer);
    };
  }, [provider?.id, name, type, baseUrl, settings]);

  // Only the fields the save path persists, so what renders is always what gets saved.
  useEffect(() => {
    if (!type) {
      setConfigSchema([]);
      return;
    }
    let cancelled = false;
    agentAdapterService
      .getConfigSchema(type)
      .then((schema) => {
        if (cancelled) return;
        setConfigSchema(
          Array.isArray(schema) ? schema.filter((field) => field.name === "extraArgs") : [],
        );
      })
      .catch(() => {
        if (!cancelled) setConfigSchema([]);
      });
    return () => {
      cancelled = true;
    };
  }, [type]);

  // How the type's CLI signs itself in, when it does: such a type has no Base
  // URL / API key fields. This says nothing about the model, which every
  // adapter declares for itself — a CLI-auth provider can still choose one.
  const cliAuth = adapterFor(adapters, type)?.cliAuth ?? null;
  // A Claude subscription is used through a long-lived token (`claude setup-token`),
  // which ILD keeps and the agent never sees. It is the one sign-in that also has a field.
  const takesLongLivedToken = type.toLowerCase() === "claude-code";
  // Antigravity runs on a Gemini API key, which ILD keeps and the agent never sees.
  const takesGeminiKey = isAntigravity(type);
  const takesApiKey = !cliAuth || takesLongLivedToken || takesGeminiKey;
  const needsModel = adapterFor(adapters, type)?.modelSupport === "Required";

  const shownFields = [
    "name",
    "type",
    "parallelism",
    "settings",
    ...(!provider ? ["agentName"] : []),
    ...(!cliAuth ? ["baseUrl"] : []),
    ...(takesApiKey ? ["apiKey"] : []),
    ...configSchema.map((field) => field.name),
  ];
  const errorAt = (field: string) => (problem?.field === field ? problem.message : null);

  const handleSave = async () => {
    const data: Partial<AiProvider> = {
      name,
      type,
      baseUrl: cliAuth ? "" : baseUrl,
      parallelism,
    };
    // Left out unless edited, so that saving something else keeps what the update could not convert.
    if (settings !== storedSettings || dismissed) data.settings = settings;
    // A type without the field sends nothing for it, so that part of its config is
    // left untouched. An empty string clears it.
    if (configSchema.length > 0) data.extraArgs = extraArgs;

    setProblem(null);
    setSaving(true);
    try {
      if (provider) {
        if (takesApiKey && apiKey) data.apiKey = apiKey;
        await aiProviderService.update(provider.id, data);
      } else {
        data.apiKey = takesApiKey ? apiKey : "";
        await aiProviderService.create({ ...data, agentName: agentName ?? name });
      }
    } catch (error) {
      setProblem(saveProblem(error, "Saving the provider failed."));
      setSaving(false);
      return;
    }
    await onSaved();
  };

  return (
    <FormDialog
      title={provider ? "Edit Provider" : "New Provider"}
      busy={saving}
      submitLabel={provider ? "Update" : "Create"}
      onSubmit={() => void handleSave()}
      onClose={onClose}
    >
      <p className="ap-form-note">
        These settings are the defaults for this provider&rsquo;s agents. The parallel limit counts
        all of its agents together.
      </p>
      <div className="form-group">
        <label htmlFor="apName">Name</label>
        <input
          id="apName"
          type="text"
          value={name}
          onChange={(e) => setName(e.target.value)}
          required
        />
        <FieldError message={errorAt("name")} />
      </div>
      <div className="form-group">
        <label htmlFor="apType">Type</label>
        <select id="apType" value={type} onChange={(e) => setType(e.target.value)} required>
          <option value="">Select type...</option>
          {adapters.map((a) => (
            <option key={a.type} value={a.type}>
              {a.type}
            </option>
          ))}
        </select>
        <FieldError message={errorAt("type")} />
      </div>
      {!provider && (
        <div className="form-group">
          <label htmlFor="apAgentName">First agent&rsquo;s name</label>
          <input
            id="apAgentName"
            type="text"
            value={agentName ?? name}
            onChange={(e) => setAgentName(e.target.value)}
          />
          <small>Work runs on an agent. You can add more agents afterwards.</small>
          <FieldError message={errorAt("agentName")} />
        </div>
      )}
      {takesLongLivedToken && (
        <div className="ap-cli-note">
          A Claude subscription is used through a long-lived token that ILD keeps and the agent
          never sees. Save the provider, then use <strong>Open terminal</strong>: it runs{" "}
          <code>claude setup-token</code> and saves the token it prints. A provider that was signed
          in before has to do this once. If ILD cannot find the token, paste it below.
        </div>
      )}
      {takesGeminiKey && (
        <div className="ap-cli-note">
          Antigravity runs on a Gemini API key that ILD keeps and the agent never sees. Create one
          in Google AI Studio and paste it below. Or leave the key blank, save the provider and use{" "}
          <strong>Open terminal</strong> to sign in with your Google account: runs then use a copy
          of that sign-in. Set no model, or give <code>model</code> an id from{" "}
          <code>agy models</code>.
        </div>
      )}
      {cliAuth && !takesLongLivedToken && !takesGeminiKey ? (
        <div className="ap-cli-note">
          This provider type authenticates via the locally-installed {cliAuth.cliName} CLI. The
          first time you set it up, save the provider and then use <strong>Open terminal</strong> to
          launch the {cliAuth.cliName} TUI. Inside it,{" "}
          <Markdown allowedElements={["code", "strong"]} unwrapDisallowed>
            {cliAuth.signInStep}
          </Markdown>
          . Until you complete that one-time login, this provider will not work. Base URL and API
          key are configured by the CLI itself and are not needed here.
        </div>
      ) : !cliAuth ? (
        <div className="form-group">
          <label htmlFor="apBaseUrl">Base URL</label>
          <input
            id="apBaseUrl"
            type="text"
            value={baseUrl}
            onChange={(e) => setBaseUrl(e.target.value)}
            required
          />
          <FieldError message={errorAt("baseUrl")} />
        </div>
      ) : null}
      {takesApiKey && (
        <div className="form-group">
          <label htmlFor="apApiKey">
            {takesLongLivedToken
              ? "Long-lived token (from claude setup-token)"
              : takesGeminiKey
                ? "Gemini API key"
                : "API Key"}
          </label>
          <input
            id="apApiKey"
            type="password"
            value={apiKey}
            onChange={(e) => setApiKey(e.target.value)}
          />
          <FieldError message={errorAt("apiKey")} />
        </div>
      )}
      <div className="form-group">
        <label htmlFor="apSettings">Settings (JSON)</label>
        <textarea
          id="apSettings"
          className="ap-settings"
          rows={6}
          value={settings}
          spellCheck={false}
          onChange={(e) => setSettings(e.target.value)}
        />
        <small>
          The CLI&rsquo;s own settings under its own names, including the model and MCP servers.
          Configure in CLI, on the provider&rsquo;s card, fills this in.
          {needsModel && " Without a model here, only agents with a model of their own can run."}
        </small>
        <FieldError message={errorAt("settings")} />
        <FieldError message={provider?.launchProblem} />
        <NotUsed entries={notUsed} />
        <Unconverted
          value={dismissed ? null : provider?.settingsProblem}
          onDismiss={() => setDismissed(true)}
        />
      </div>
      {configSchema.length > 0 && (
        <AdapterConfigFields
          schema={configSchema}
          values={{ extraArgs }}
          errors={problem?.field ? { [problem.field]: problem.message } : undefined}
          onChange={(_, value) => setExtraArgs(String(value))}
        />
      )}
      <div className="form-group">
        <label htmlFor="apParallelism">Parallelism (0 = unlimited)</label>
        <input
          id="apParallelism"
          type="number"
          min={0}
          max={1000}
          value={parallelism}
          onChange={(e) => setParallelism(parseInt(e.target.value, 10) || 0)}
        />
        <FieldError message={errorAt("parallelism")} />
      </div>
      <FieldError
        message={problem && !shownFields.includes(problem.field ?? "") ? problem.message : null}
      />
    </FormDialog>
  );
}
