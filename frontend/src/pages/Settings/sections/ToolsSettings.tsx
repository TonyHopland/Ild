import { useCallback, useEffect, useId, useRef, useState } from "react";
import ConfirmModal from "../../../components/ConfirmModal";
import { storeToolService, ToolSettingKeys } from "../../../services/auth";
import type { StoreInventoryItem, StoreTool, StoreToolKind, StoreToolList } from "../../../types";
import { formatBytes } from "../../../utils/attachments";
import { NumericSettingField, Segmented, SettingRow, ToggleSettingField } from "../controls";
import AgentVersions, { StoredItem, storedSize } from "./AgentVersions";

const POLL_MS = 3000;

function describeError(err: unknown, fallback: string): string {
  const message = (err as { message?: unknown } | null)?.message;
  return typeof message === "string" && message ? message : fallback;
}

function stillKept({ count, bytes }: NonNullable<StoreTool["older"]>) {
  const space = bytes === null ? "" : ` (${formatBytes(bytes)})`;
  return count === 1
    ? `An older version is still in the store${space}. It goes once no run or chat uses it.`
    : `${count} older versions are still in the store${space}. They go once no run or chat uses them.`;
}

const isInstalling = (tool: StoreTool) => tool.state === "Queued" || tool.state === "Installing";

interface ToolFormProps {
  tool: StoreTool | null;
  onSaved: () => Promise<void>;
  onCancel: () => void;
}

/** Adds a tool, or edits one, whose kind and name stay: they name where it is mounted. */
function ToolForm({ tool, onSaved, onCancel }: ToolFormProps) {
  const field = useId();
  const [kind, setKind] = useState<StoreToolKind>(tool?.kind ?? "ByName");
  const [spec, setSpec] = useState(tool?.spec ?? "");
  const [name, setName] = useState(tool?.name ?? "");
  const [script, setScript] = useState(tool?.script ?? "");
  const [binFolder, setBinFolder] = useState(tool?.binFolder ?? "");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const form = useRef<HTMLElement>(null);

  // Focus also scrolls the form into view. Only as it opens: a change of kind leaves focus where it is.
  useEffect(() => {
    form.current?.querySelector<HTMLElement>("input:not(:disabled), textarea")?.focus();
  }, []);

  const save = async () => {
    if (busy) return;
    setBusy(true);
    setError(null);
    const definition =
      kind === "ByName" ? { kind, spec } : { kind, name, script, binFolder: binFolder };
    try {
      if (tool) await storeToolService.update(tool.id, definition);
      else await storeToolService.create(definition);
      await onSaved();
    } catch (err) {
      setError(describeError(err, "Failed to save the tool."));
      setBusy(false);
    }
  };

  return (
    <section ref={form}>
      <div className="settings-card-header">
        <h3 className="settings-card-title">{tool ? `Edit ${tool.name}` : "New tool"}</h3>
      </div>
      {error && <div className="settings-error">{error}</div>}
      {!tool && (
        <SettingRow label="Kind">
          <Segmented
            label="Kind"
            value={kind}
            options={[
              { value: "ByName", label: "By name" },
              { value: "ByScript", label: "By script" },
            ]}
            onChange={setKind}
          />
        </SettingRow>
      )}
      {kind === "ByName" ? (
        <SettingRow
          label="Tool"
          htmlFor={`${field}-spec`}
          help="As mise.toml names it: terraform, android-sdk, npm:prettier@3."
        >
          <input
            id={`${field}-spec`}
            className="settings-input"
            value={spec}
            onChange={(e) => setSpec(e.target.value)}
            placeholder="terraform"
          />
        </SettingRow>
      ) : (
        <>
          <SettingRow
            label="Name"
            htmlFor={`${field}-name`}
            help="Names the folder the tool is mounted at."
          >
            <input
              id={`${field}-name`}
              className="settings-input"
              value={name}
              disabled={tool !== null}
              onChange={(e) => setName(e.target.value)}
              placeholder="chrome"
            />
          </SettingRow>
          <SettingRow
            label="Folder of the programs"
            htmlFor={`${field}-bin`}
            help="Inside the tool's folder; it goes on PATH. Empty for the folder itself."
          >
            <input
              id={`${field}-bin`}
              className="settings-input"
              value={binFolder}
              onChange={(e) => setBinFolder(e.target.value)}
              placeholder="bin"
            />
          </SettingRow>
          <label className="settings-row-label" htmlFor={`${field}-script`}>
            Install script
          </label>
          <p className="settings-row-help">
            Bash, run as a user without root. Install into $ILD_TOOL_DIR. Write the version to
            $ILD_TOOL_VERSION_FILE, and exit 200 when nothing is newer than
            $ILD_TOOL_INSTALLED_VERSION.
          </p>
          <textarea
            id={`${field}-script`}
            className="settings-input tool-script"
            rows={10}
            spellCheck={false}
            value={script}
            onChange={(e) => setScript(e.target.value)}
          />
        </>
      )}
      <div className="tool-actions">
        <button type="button" className="btn btn-secondary" onClick={onCancel}>
          Cancel
        </button>
        <button
          type="button"
          className="btn btn-primary"
          onClick={() => void save()}
          disabled={busy}
        >
          Save
        </button>
      </div>
    </section>
  );
}

interface ToolItemProps {
  tool: StoreTool;
  storeOn: boolean;
  /** One form at a time, so that opening another does not discard what was typed. */
  formOpen: boolean;
  onEdit: () => void;
  onInstall: () => Promise<void>;
  onRemove: () => Promise<void>;
}

function ToolItem({ tool, storeOn, formOpen, onEdit, onInstall, onRemove }: ToolItemProps) {
  const [confirming, setConfirming] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const act = async (action: () => Promise<void>, fallback: string) => {
    setBusy(true);
    setError(null);
    try {
      await action();
    } catch (err) {
      setError(describeError(err, fallback));
    }
    setBusy(false);
  };

  const installing = isInstalling(tool);
  // With the store off nothing installs, so what waits for an install does not show as on its way.
  const state = !installing ? tool.state : storeOn ? "Installing" : "Not installed";

  return (
    <li className="tool-item">
      <div className="tool-head">
        <span className="tool-name">{tool.name}</span>
        <span className={`settings-badge tool-state-${state.toLowerCase().replace(" ", "-")}`}>
          {state}
        </span>
        {tool.version && <span className="tool-version">{tool.version}</span>}
      </div>
      <div className="tool-detail">
        {tool.spec ?? "Install script"} · <code>{tool.path}</code>
        {tool.installed && ` · ${storedSize(tool.bytes)}`}
      </div>
      {storeOn && tool.installed && state !== "Installed" && (
        <div className="tool-detail">
          {tool.version ? `Version ${tool.version}` : "The installed version"} stays in use.
        </div>
      )}
      {storeOn && tool.older && <div className="tool-detail">{stillKept(tool.older)}</div>}
      {tool.state === "Failed" && tool.error && (
        <div className="settings-error tool-error">{tool.error}</div>
      )}
      {tool.state === "Failed" && tool.log && (
        <details className="tool-log">
          <summary>End of the install log</summary>
          <pre>{tool.log}</pre>
        </details>
      )}
      {error && <div className="settings-error">{error}</div>}
      <div className="tool-actions">
        <button
          type="button"
          className="btn btn-secondary"
          disabled={busy || installing || !storeOn}
          onClick={() => void act(onInstall, "Failed to start the install.")}
        >
          {tool.state === "Failed" ? "Retry" : "Update now"}
        </button>
        <button type="button" className="btn btn-secondary" disabled={formOpen} onClick={onEdit}>
          Edit
        </button>
        <button
          type="button"
          className="btn btn-secondary"
          disabled={busy}
          onClick={() => setConfirming(true)}
        >
          Remove
        </button>
      </div>
      <ConfirmModal
        isOpen={confirming}
        title={`Remove ${tool.name}?`}
        message="Runs and chats started from now on do not get it. Its files are removed within about two hours, once no run or chat uses them."
        confirmText="Remove"
        onCancel={() => setConfirming(false)}
        onConfirm={() => {
          setConfirming(false);
          void act(onRemove, "Failed to remove the tool.");
        }}
      />
    </li>
  );
}

interface InventoryListProps {
  label: string;
  items: StoreInventoryItem[];
  /** Says which repository asked for each. */
  byRepository?: boolean;
}

function InventoryList({ label, items, byRepository }: InventoryListProps) {
  if (items.length === 0) return <p className="tool-detail">None.</p>;
  return (
    <ul className="tool-list" aria-label={label}>
      {items.map((item) => (
        <StoredItem
          key={`${item.name} ${item.version} ${item.repository} ${item.askedAt}`}
          item={item}
        >
          {byRepository && (
            <div className="tool-detail">
              {item.repository ?? "Another ILD's repository, or one removed here"}
            </div>
          )}
        </StoredItem>
      ))}
    </ul>
  );
}

function Section({ title, children }: { title: string; children: React.ReactNode }) {
  return (
    <section className="settings-card" aria-label={title}>
      <div className="settings-card-header">
        <h3 className="settings-card-title">{title}</h3>
      </div>
      {children}
    </section>
  );
}

interface FieldProps {
  settings: StoreToolList["settings"];
  settingKey: string;
  onSaved: () => void;
}

/** Said at a setting whose environment variable is set and does not hold. */
function Overridden({ settings, settingKey }: Omit<FieldProps, "onSaved">) {
  const variable = settings.overridden[settingKey];
  return variable ? <> {variable} is set, but the value here holds.</> : null;
}

function AutoUpdateField({ settings, settingKey, onSaved, on }: FieldProps & { on: boolean }) {
  return (
    <>
      <ToggleSettingField settingKey={settingKey} label="Update automatically" onSaved={onSaved}>
        Installs newer versions by itself.
        <Overridden settings={settings} settingKey={settingKey} />
      </ToggleSettingField>
      {!on && (
        <p className="settings-error tools-warning">
          Nothing here gets security fixes until someone updates it by hand.
        </p>
      )}
    </>
  );
}

function WaitField({
  settings,
  settingKey,
  onSaved,
  fallback,
  children,
}: FieldProps & { fallback: number; children: React.ReactNode }) {
  return (
    <NumericSettingField
      settingKey={settingKey}
      label="Wait before installing a new release"
      min={0}
      max={365}
      fallback={fallback}
      unit="days"
      onSaved={onSaved}
    >
      {children}
      <Overridden settings={settings} settingKey={settingKey} />
    </NumericSettingField>
  );
}

const SHOWN_NAMES = 5;

function removedList(names: string[]) {
  if (names.length === 0) return "";
  const more = names.length - SHOWN_NAMES;
  return `: ${names.slice(0, SHOWN_NAMES).join(", ")}${more > 0 ? `, and ${more} more` : ""}`;
}

function CleanUpResult({ cleanUp }: { cleanUp: NonNullable<StoreToolList["cleanUp"]> }) {
  const { finishedAt, removed, freedBytes, removedNames, error } = cleanUp;
  const when = finishedAt && new Date(finishedAt).toLocaleString();
  return (
    <>
      {(removed > 0 || !error) && (
        <p className="settings-card-note" role="status">
          Cleaned up {when}:{" "}
          {removed > 0
            ? `freed ${formatBytes(freedBytes)}${removedList(removedNames)}.`
            : "there was nothing to remove."}
        </p>
      )}
      {error && (
        <div className="settings-error clean-up-error" role="alert">
          {removed > 0 ? "Not everything could be cleaned up" : `Clean-up failed ${when}`}: {error}
        </div>
      )}
    </>
  );
}

function CleanUp({
  cleanUp,
  onCleanUp,
}: {
  cleanUp: StoreToolList["cleanUp"];
  onCleanUp: () => Promise<void>;
}) {
  const [starting, setStarting] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const running = starting || cleanUp?.running === true;

  const start = async () => {
    setStarting(true);
    setError(null);
    try {
      await onCleanUp();
    } catch (err) {
      setError(describeError(err, "Failed to start the clean-up."));
    }
    setStarting(false);
  };

  return (
    <div className="clean-up">
      <button
        type="button"
        className="btn btn-secondary"
        disabled={running}
        onClick={() => void start()}
      >
        {running ? "Cleaning up…" : "Clean up now"}
      </button>
      {error && <div className="settings-error">{error}</div>}
      {!running && cleanUp && <CleanUpResult cleanUp={cleanUp} />}
    </div>
  );
}

/** The space the store takes, how it is cleaned up, and the clean-up by hand. */
function DiskSpace({
  list,
  onCleanUp,
  onSaved,
}: {
  list: StoreToolList;
  onCleanUp: () => Promise<void>;
  onSaved: () => void;
}) {
  const { settings } = list;
  const days = settings.unusedDays;
  return (
    <Section title="Disk space">
      {list.readAt && (
        <>
          <p className="installed-total">
            The store takes {formatBytes(list.totalBytes)}
            {list.totalIncomplete && ", not counting what is not measured yet"}.
          </p>
          <p className="tool-detail">Last read {new Date(list.readAt).toLocaleString()}</p>
        </>
      )}
      <p className="settings-card-note disk-space-rules">
        {days > 0
          ? `ILD cleans up by itself every day and keeps what was used in the last ${days === 1 ? "day" : `${days} days`}; versions an update has replaced go after about 2 days.`
          : "Automatic clean-up is off: languages, repository tools and agent versions stay until Clean up now."}{" "}
        Clean up now keeps only what was used in the last 2 days. Your own tools, the installed
        agents and what a run or chat is using always stay; what is needed again is downloaded
        again. The version an agent&apos;s Roll back returns to stays too. ILDs that share one store
        clean up for each other, so the shortest time holds for all.
      </p>
      <CleanUp cleanUp={list.cleanUp} onCleanUp={onCleanUp} />
      <NumericSettingField
        settingKey={ToolSettingKeys.UnusedDays}
        label="Remove what has not been used for"
        min={0}
        max={3650}
        minLabel="0 (never)"
        fallback={14}
        unit="days"
        onSaved={onSaved}
      >
        0 means never.
        <Overridden settings={settings} settingKey={ToolSettingKeys.UnusedDays} />
      </NumericSettingField>
    </Section>
  );
}

export default function ToolsSettings() {
  const [list, setList] = useState<StoreToolList | null>(null);
  const [loadError, setLoadError] = useState<string | null>(null);
  // Which form is open: a new tool's, or an entry's as it was opened, so it stays that entry's if another tab removes it.
  // The key remounts it for every opening.
  const [editing, setEditing] = useState<{ tool: StoreTool | null; key: number } | null>(null);
  const openings = useRef(0);
  const latestLoad = useRef(0);

  const refresh = useCallback(async () => {
    const load = ++latestLoad.current;
    try {
      const loaded = await storeToolService.list();
      if (load !== latestLoad.current) return;
      setList(loaded);
      setLoadError(null);
    } catch (err) {
      if (load === latestLoad.current)
        setLoadError(describeError(err, "Failed to load the tools."));
    }
  }, []);

  useEffect(() => {
    void refresh();
  }, [refresh]);

  const busy =
    list?.enabled === true && (list.tools.some(isInstalling) || list.cleanUp?.running === true);
  useEffect(() => {
    if (!busy) return;
    const timer = setInterval(() => void refresh(), POLL_MS);
    return () => clearInterval(timer);
  }, [busy, refresh]);

  const saved = () => void refresh();
  const open = (tool: StoreTool | null) => setEditing({ tool, key: ++openings.current });
  const editedInList = list?.tools.some((t) => t.id === editing?.tool?.id) ?? false;
  const form = editing && (
    <ToolForm
      key={editing.key}
      tool={editing.tool}
      onCancel={() => setEditing(null)}
      onSaved={async () => {
        await refresh();
        setEditing((current) => (current === editing ? null : current));
      }}
    />
  );

  return (
    <>
      <div className="settings-pane-header">
        <h2>Tools</h2>
        <p>ILD downloads what is on this page from whoever makes it.</p>
      </div>

      {list && !list.enabled && (
        <div className="settings-card settings-error" role="status">
          The toolchain store is off, so ILD installs no tools listed here, no languages and no
          repository tools, and there is nothing to clean up.
        </div>
      )}

      <section className="settings-card" aria-label="Your tools">
        <div className="settings-card-header">
          <h3 className="settings-card-title">Your tools</h3>
          <button
            type="button"
            className="btn btn-primary"
            disabled={editing !== null}
            onClick={() => open(null)}
          >
            Add tool
          </button>
        </div>
        <p className="settings-card-note">
          Tools you add yourself, such as Terraform or a browser. Every run and chat gets all of
          them. A tool you gave an exact version stays at it. A repository&apos;s own version of a
          tool wins.
        </p>
        {loadError && <div className="settings-error">{loadError}</div>}
        {list?.enabled && (
          <div className="tool-settings">
            <AutoUpdateField
              settings={list.settings}
              settingKey={ToolSettingKeys.ToolsAutoUpdate}
              on={list.settings.toolsAutoUpdate}
              onSaved={saved}
            />
            <WaitField
              settings={list.settings}
              settingKey={ToolSettingKeys.ToolsWaitDays}
              fallback={7}
              onSaved={saved}
            >
              Only automatic updates wait: Update now installs the newest at once. A tool with an
              install script picks its own version and does not wait.
            </WaitField>
          </div>
        )}
        {/* A new tool's form, or that of an entry another tab removed while it was edited. */}
        {!editedInList && form}
        {list && list.tools.length === 0 && !editing && (
          <p className="settings-card-note">No tools yet.</p>
        )}
        {list && list.tools.length > 0 && (
          <ul className="tool-list" aria-label="Your tools">
            {list.tools.map((tool) =>
              editing?.tool?.id === tool.id ? (
                <li key={tool.id} className="tool-item">
                  {form}
                </li>
              ) : (
                <ToolItem
                  key={tool.id}
                  tool={tool}
                  storeOn={list.enabled}
                  formOpen={editing !== null}
                  onEdit={() => open(tool)}
                  onInstall={async () => {
                    await storeToolService.install(tool.id);
                    await refresh();
                  }}
                  onRemove={async () => {
                    await storeToolService.remove(tool.id);
                    await refresh();
                  }}
                />
              ),
            )}
          </ul>
        )}
      </section>

      <AgentVersions
        stored={list?.enabled ? list.agents : []}
        settled={list !== null || loadError !== null}
      >
        {list && (
          <div className="tool-settings">
            <AutoUpdateField
              settings={list.settings}
              settingKey={ToolSettingKeys.AgentsAutoUpdate}
              on={list.settings.agentsAutoUpdate}
              onSaved={saved}
            />
            <WaitField
              settings={list.settings}
              settingKey={ToolSettingKeys.AgentsWaitDays}
              fallback={1}
              onSaved={saved}
            >
              Only automatic updates wait: Update installs the newest at once.
            </WaitField>
          </div>
        )}
      </AgentVersions>

      {list?.enabled && (
        <>
          {!list.readAt && (
            <div className="settings-card tool-detail">
              Nothing read yet. Languages, repository tools and disk space are filled in when ILD
              next installs into the store or cleans it up.
            </div>
          )}
          <Section title="Languages">
            <p className="settings-card-note">
              Such as Node or .NET. Repositories choose them: a run gets those its repository asks
              for, a chat those of the repositories cloned into it.{" "}
              {list.settings.followsNewVersions
                ? "ILD follows newer versions within what the repository allows; an exact version stays."
                : "ILD does not follow newer versions here: a version stays as first installed."}
            </p>
            <div className="tool-settings">
              <WaitField
                settings={list.settings}
                settingKey={ToolSettingKeys.LanguagesWaitDays}
                fallback={7}
                onSaved={saved}
              >
                Only newer releases wait: a first install and an exact version do not. Holds for the
                repository tools too.
              </WaitField>
            </div>
            {list.readAt && <InventoryList label="Languages" items={list.languages} />}
          </Section>
          <Section title="Repository tools">
            <p className="settings-card-note">
              Other tools a repository asks for, updated like the languages. Only runs of that
              repository get them; chats do not.
            </p>
            {list.readAt && (
              <InventoryList label="Repository tools" items={list.repositoryTools} byRepository />
            )}
            <p className="tool-detail installed-image">
              Other tools, such as git and Python, come with the runner image and change only with
              it.
            </p>
          </Section>
          <DiskSpace
            list={list}
            onSaved={saved}
            onCleanUp={async () => {
              await storeToolService.cleanUp();
              await refresh();
            }}
          />
        </>
      )}
    </>
  );
}
