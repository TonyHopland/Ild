import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { useSearchParams } from "react-router";
import { useSharedWorkItemHub } from "../../../hooks/useWorkItemHub";
import { useLatest } from "../../../hooks/useLatest";
import {
  aiProviderService,
  networkService,
  NetworkSettingKeys,
  settingsService,
} from "../../../services/auth";
import type {
  AiProvider,
  NetworkDecision,
  NetworkForward,
  NetworkListKind,
  NetworkLogEntry,
  NetworkMode,
  NetworkPolicyEntry,
  NetworkProtectedDestination,
  NetworkStatus,
} from "../../../types";
import ConfirmModal from "../../../components/ConfirmModal";
import { NumericSettingField, Segmented, SettingRow, Switch } from "../controls";
import { AddForwardRow, ForwardTable } from "./NetworkForwards";
import { AllowFromLogDialog, DESTINATION_DAYS, scopeRequest } from "./NetworkAllowFromLog";
import { AddRuleRow, INSTALLERS_SCOPE, RuleTable, scopeFields } from "./NetworkRules";
import { PROTECTED_ANCHOR, ProtectedDestinations } from "./NetworkProtected";
import { describeError } from "./networkShared";

const MODES: { value: NetworkMode; label: string; help: string }[] = [
  {
    value: "off",
    label: "Off",
    help: "Agents bypass the proxy, so no rule is in effect.",
  },
  {
    value: "monitor",
    label: "Monitor",
    help: "Every destination is logged and no rule is in effect. Protected destinations, ILD's loopback and other runs' networks are still refused.",
  },
  {
    value: "whitelist",
    label: "Whitelist",
    help: "Only hosts on the Whitelist are reachable; everything else is refused.",
  },
  {
    value: "blacklist",
    label: "Blacklist",
    help: "Hosts on the Blacklist are refused; everything else is reachable.",
  },
];

const LOG_TAKE = 200;

const DECISIONS: NetworkDecision[] = ["Allowed", "Blocked", "Advisory"];

/**
 * A log line arrives as a name from the REST API and must be one from the hub
 * too, but the hub has sent enums as their ordinal before; accept both so a
 * mismatch degrades to a readable row rather than a crash.
 */
function normalizeDecision(value: unknown): NetworkDecision {
  if (typeof value === "number") return DECISIONS[value] ?? "Advisory";
  const name = DECISIONS.find((d) => d.toLowerCase() === String(value).toLowerCase());
  return name ?? "Advisory";
}

function normalizeLogEntry(entry: NetworkLogEntry): NetworkLogEntry {
  return { ...entry, decision: normalizeDecision(entry.decision) };
}

export function formatWhen(timestamp: string | number | Date): string {
  const at = new Date(timestamp);
  return `${at.toLocaleDateString()} ${at.toLocaleTimeString()}`;
}

/** The stored value is kept as sent, so it is read the way the backend reads it: trimmed, any case. */
function parseMode(value: string): NetworkMode | null {
  const name = value.trim().toLowerCase();
  return MODES.find((m) => m.value === name)?.value ?? null;
}

function coversHost(pattern: string, host: string): boolean {
  if (pattern.startsWith(".")) return host === pattern.slice(1) || host.endsWith(pattern);
  return host === pattern;
}

/** A scope that has logged traffic the whitelist would refuse and no allow entry to say otherwise. */
interface UnallowedScope {
  scope: string;
  label: string;
  count: number;
}

/**
 * One log row after collapsing a run of identical destinations: the same host,
 * port, decision and provider seen several times in a row is one attempt from
 * where you sit, so it reads as one line with a count and the span it covers.
 */
interface LogGroup {
  key: string;
  entry: NetworkLogEntry;
  count: number;
  firstAt: string;
  lastAt: string;
}

export function groupConsecutive(entries: NetworkLogEntry[]): LogGroup[] {
  const groups: LogGroup[] = [];
  for (const entry of entries) {
    const signature = `${entry.host}:${entry.port}:${entry.decision}:${entry.aiProviderId ?? ""}:${entry.installer ?? ""}:${entry.reason ?? ""}:${entry.via ?? ""}`;
    const last = groups[groups.length - 1];
    if (last && last.key === signature) {
      last.count += 1;
      last.firstAt = entry.timestamp;
      continue;
    }
    groups.push({
      key: signature,
      entry,
      count: 1,
      firstAt: entry.timestamp,
      lastAt: entry.timestamp,
    });
  }
  return groups;
}

/**
 * A list that is read from the server and edited row by row. A read that
 * started before an add, save or removal settled must not undo it, so only the
 * latest read is applied; a change that dropped a read in flight reads again
 * rather than leave the list without what the dropped read had found.
 */
function useGuardedList<T extends { id: string }>(
  read: () => Promise<T[]>,
  setItems: React.Dispatch<React.SetStateAction<T[]>>,
  setError: (message: string | null) => void,
  failure: string,
) {
  const seq = useRef(0);
  const readPending = useRef(false);
  const refresh = useCallback(async () => {
    const mine = ++seq.current;
    readPending.current = true;
    try {
      const loaded = await read();
      if (mine !== seq.current) return;
      readPending.current = false;
      setError(null);
      setItems(loaded);
    } catch (err) {
      if (mine !== seq.current) return;
      readPending.current = false;
      setError(describeError(err, failure));
    }
  }, [read, setItems, setError, failure]);

  const change = (next: (prev: T[]) => T[]) => {
    const readInFlight = readPending.current;
    ++seq.current;
    setItems(next);
    if (readInFlight) void refresh();
  };

  return {
    refresh,
    add: (created: T) =>
      change((prev) => [...prev.filter((item) => item.id !== created.id), created]),
    replace: (updated: T) =>
      change((prev) => prev.map((item) => (item.id === updated.id ? updated : item))),
    remove: (id: string) => change((prev) => prev.filter((item) => item.id !== id)),
  };
}

/**
 * A single value read from the server: only the latest read is applied. `drop`
 * discards the reads in flight, for a change made here that they predate.
 */
function useLatestRead<T>(read: () => Promise<T>, apply: (value: T) => void) {
  const seq = useRef(0);
  const refresh = useCallback(async () => {
    const mine = ++seq.current;
    try {
      const value = await read();
      if (mine === seq.current) apply(value);
    } catch {
      // The value shown stays.
    }
  }, [read, apply]);
  const drop = useCallback(() => {
    seq.current++;
  }, []);
  return { refresh, drop };
}

const readMode = () => settingsService.get(NetworkSettingKeys.Mode);

/**
 * The Network page: the mode, one table of rules for both lists, the forwards
 * that carry traffic no proxy can read, and the live destination log the rules
 * are usually written from. Everything updates in place from the hub, so a click
 * here is judged by the next connection and shows up as such without a refresh.
 */
export default function NetworkSettings() {
  const { on, off, connectionState } = useSharedWorkItemHub();
  const [searchParams, setSearchParams] = useSearchParams();
  const workItemId = searchParams.get("workItemId") ?? "";
  const runId = searchParams.get("runId") ?? "";
  const chatId = searchParams.get("chatId") ?? "";
  const [workItemDraft, setWorkItemDraft] = useState(workItemId);
  const typedWorkItemIdsRef = useRef<string[]>([]);
  // A link from elsewhere arrives with a filter; it is the log that was asked for.
  const [linkedToLog] = useState(() => Boolean(runId || chatId || workItemId));
  const [topRead, setTopRead] = useState(false);
  const [logRead, setLogRead] = useState(false);
  const logCardRef = useRef<HTMLElement>(null);
  const scrolledToLogRef = useRef(false);
  const [status, setStatus] = useState<NetworkStatus | null>(null);
  const [mode, setMode] = useState<NetworkMode | null>(null);
  const [confirmingOff, setConfirmingOff] = useState(false);
  const [modeError, setModeError] = useState<string | null>(null);
  const [entries, setEntries] = useState<NetworkPolicyEntry[]>([]);
  const [forwards, setForwards] = useState<NetworkForward[]>([]);
  // Only a container host maps a forward's name; nothing is claimed while the host is unknown.
  const [answersRealName, setAnswersRealName] = useState(false);
  useEffect(() => {
    void settingsService
      .getRunHost()
      .then((host) => setAnswersRealName(host.kind === "container"))
      .catch(() => {});
  }, []);
  const [protectedDestinations, setProtectedDestinations] = useState<NetworkProtectedDestination[]>(
    [],
  );
  const [protectedError, setProtectedError] = useState<string | null>(null);
  const [log, setLog] = useState<NetworkLogEntry[]>([]);
  const [hasOlder, setHasOlder] = useState(false);
  const [loadingOlder, setLoadingOlder] = useState(false);
  // Rows loaded on purpose stay; until then the view is the newest page and live rows push the oldest off it.
  const olderLoadedRef = useRef(false);
  const refreshRequestRef = useRef(0);
  const logGenerationRef = useRef(0);
  const [providers, setProviders] = useState<AiProvider[]>([]);
  // Only a list that was read says a provider it does not hold has been deleted.
  const [providersRead, setProvidersRead] = useState(false);
  const [listError, setListError] = useState<string | null>(null);
  const [forwardError, setForwardError] = useState<string | null>(null);
  const [logError, setLogError] = useState<string | null>(null);
  const [ruleFilter, setRuleFilter] = useState("");
  const [kindFilter, setKindFilter] = useState<"All" | NetworkListKind>("All");
  const [logFilter, setLogFilter] = useState("");
  const [decisionFilter, setDecisionFilter] = useState<"All" | NetworkDecision>("All");
  const [grouped, setGrouped] = useState(true);
  const [allowFromLog, setAllowFromLog] = useState<string | null>(null);
  const [unallowed, setUnallowed] = useState<UnallowedScope[]>([]);
  /**
   * The other way onto a list from the log: a host loaded into the add form
   * rather than committed, for when the rule wants widening to `.example.com`
   * or narrowing to one provider first.
   */
  const [draftHost, setDraftHost] = useState<{ host: string; kind: NetworkListKind } | null>(null);

  const entryList = useGuardedList(
    networkService.getEntries,
    setEntries,
    setListError,
    "Failed to load the network lists.",
  );
  const forwardList = useGuardedList(
    networkService.getForwards,
    setForwards,
    setForwardError,
    "Failed to load the forwards.",
  );
  const protectedList = useGuardedList(
    networkService.getProtected,
    setProtectedDestinations,
    setProtectedError,
    "Failed to load the protected destinations.",
  );
  const refreshProtected = protectedList.refresh;

  const toggleProtected = async (id: string, enabled: boolean) => {
    try {
      protectedList.replace(await networkService.setProtected(id, enabled));
      setProtectedError(null);
    } catch (err) {
      // Read first: a read that lands clears the error.
      await refreshProtected();
      setProtectedError(describeError(err, "Failed to change the protection."));
    }
  };
  const refreshEntries = entryList.refresh;
  const refreshForwards = forwardList.refresh;

  const { refresh: refreshStatus } = useLatestRead(networkService.getStatus, setStatus);
  const applyMode = useCallback((s: { value: string }) => setMode(parseMode(s.value)), []);
  const { refresh: refreshMode, drop: dropModeReads } = useLatestRead(readMode, applyMode);
  // The forwards go with the policy: their listener set and the verdict on each
  // destination both move with the lists and the mode.
  const refreshPolicy = useCallback(
    () => Promise.all([refreshEntries(), refreshForwards(), refreshProtected(), refreshMode()]),
    [refreshEntries, refreshForwards, refreshProtected, refreshMode],
  );

  const refreshLog = useCallback(async () => {
    const request = ++refreshRequestRef.current;
    logGenerationRef.current++;
    olderLoadedRef.current = false;
    try {
      const page = await networkService.getLog({
        take: LOG_TAKE,
        runId: runId || undefined,
        chatId: chatId || undefined,
        workItemId: workItemId || undefined,
      });
      if (request !== refreshRequestRef.current) return;
      logGenerationRef.current++;
      olderLoadedRef.current = false;
      setLoadingOlder(false);
      setLogError(null);
      setLog(page.entries.map(normalizeLogEntry));
      setHasOlder(page.hasMore);
      setLogRead(true);
    } catch (err) {
      if (request === refreshRequestRef.current) {
        setLogRead(true);
        setLoadingOlder(false);
        setLogError(describeError(err, "Failed to load the network log."));
      }
    }
  }, [runId, chatId, workItemId]);

  // A live row that pushes the oldest rows off the first page leaves them behind it.
  useEffect(() => {
    if (!olderLoadedRef.current && log.length >= LOG_TAKE) setHasOlder(true);
  }, [log]);

  const loadOlder = async () => {
    const oldest = log[log.length - 1];
    if (!oldest || loadingOlder) return;
    const generation = logGenerationRef.current;
    const hadOlder = olderLoadedRef.current;
    olderLoadedRef.current = true;
    setLoadingOlder(true);
    try {
      const page = await networkService.getLog({
        take: LOG_TAKE,
        before: { timestamp: oldest.timestamp, id: oldest.id },
        runId: runId || undefined,
        chatId: chatId || undefined,
        workItemId: workItemId || undefined,
      });
      if (generation !== logGenerationRef.current) return;
      setLogError(null);
      setLog((prev) => {
        const seen = new Set(prev.map((e) => e.id));
        return [...prev, ...page.entries.filter((e) => !seen.has(e.id)).map(normalizeLogEntry)];
      });
      setHasOlder(page.hasMore);
    } catch (err) {
      if (generation === logGenerationRef.current) {
        olderLoadedRef.current = hadOlder;
        setLogError(describeError(err, "Failed to load older log entries."));
      }
    } finally {
      if (generation === logGenerationRef.current) setLoadingOlder(false);
    }
  };

  const setLogFilterParam = (name: "workItemId" | "runId" | "chatId", value: string) =>
    setSearchParams(
      (prev) => {
        const next = new URLSearchParams(prev);
        if (value) next.set(name, value);
        else next.delete(name);
        return next;
      },
      { replace: true },
    );

  const typeWorkItemFilter = (text: string) => {
    setWorkItemDraft(text);
    const next = text.trim();
    if (
      next === (typedWorkItemIdsRef.current[typedWorkItemIdsRef.current.length - 1] ?? workItemId)
    )
      return;
    typedWorkItemIdsRef.current.push(next);
    setLogFilterParam("workItemId", next);
  };

  // The URL can lag behind typing, so only a change made from elsewhere replaces the text.
  useEffect(() => {
    const typed = typedWorkItemIdsRef.current.indexOf(workItemId);
    if (typed >= 0) {
      const caughtUp =
        typedWorkItemIdsRef.current[typedWorkItemIdsRef.current.length - 1] === workItemId;
      typedWorkItemIdsRef.current.splice(0, caughtUp ? Infinity : typed + 1);
      return;
    }
    typedWorkItemIdsRef.current = [];
    setWorkItemDraft(workItemId);
  }, [workItemId]);

  useEffect(() => {
    void Promise.all([
      refreshStatus(),
      refreshPolicy(),
      aiProviderService
        .getAll()
        .then((all) => {
          setProviders(all);
          setProvidersRead(true);
        })
        .catch(() => {}),
    ]).then(() => setTopRead(true));
  }, [refreshStatus, refreshPolicy]);

  // Waits for what is above the log, which would otherwise push it back out of view.
  useEffect(() => {
    if (!linkedToLog || !topRead || !logRead || scrolledToLogRef.current) return;
    scrolledToLogRef.current = true;
    logCardRef.current?.scrollIntoView?.({ block: "start" });
  }, [linkedToLog, topRead, logRead]);

  useEffect(() => {
    void refreshLog();
  }, [refreshLog]);

  // What was announced while the connection was down is lost for good, so every
  // connection reads the page again, unless the mount's own reads ran under it.
  const rereadRef = useLatest(() => {
    void refreshLog();
    void refreshPolicy();
    void refreshStatus();
  });
  const readUnderRef = useRef(connectionState);
  useEffect(() => {
    if (readUnderRef.current === connectionState) return;
    readUnderRef.current = connectionState;
    if (connectionState === "connected") rereadRef.current();
  }, [connectionState, rereadRef]);

  useEffect(() => {
    const onPolicyChanged = () => void refreshPolicy();
    const onLogAppended = (message: { payload: NetworkLogEntry }) => {
      const entry = normalizeLogEntry(message.payload);
      if (runId && entry.runId !== runId) return;
      if (chatId && entry.chatSessionId !== chatId) return;
      if (workItemId && entry.workItemId?.toLowerCase() !== workItemId.toLowerCase()) return;
      setLog((prev) => {
        const next = [entry, ...prev.filter((e) => e.id !== entry.id)];
        return olderLoadedRef.current ? next : next.slice(0, LOG_TAKE);
      });
    };
    // Lines were removed wholesale — by a manual clear, or by the retention
    // sweep, which leaves the newer ones behind. Re-read rather than empty the
    // view, so a sweep does not read as a clear.
    const onLogCleared = () => void refreshLog();

    on("NetworkPolicyChanged", onPolicyChanged);
    on("NetworkLogAppended", onLogAppended);
    on("NetworkLogCleared", onLogCleared);
    return () => {
      off("NetworkPolicyChanged", onPolicyChanged);
      off("NetworkLogAppended", onLogAppended);
      off("NetworkLogCleared", onLogCleared);
    };
  }, [on, off, refreshPolicy, refreshLog, runId, chatId, workItemId]);

  const showProtected = (event: React.MouseEvent) => {
    event.preventDefault();
    document.getElementById(PROTECTED_ANCHOR)?.scrollIntoView?.({ behavior: "smooth" });
  };

  const changeMode = async (next: NetworkMode) => {
    const previous = mode;
    dropModeReads();
    setMode(next);
    setModeError(null);
    try {
      await settingsService.put(NetworkSettingKeys.Mode, next);
    } catch (err) {
      setMode(previous);
      setModeError(describeError(err, "Failed to change the mode."));
      // The value put back may be outdated, and a read in flight was dropped.
      void refreshMode();
      return;
    }
    if (next === "whitelist" && previous !== "whitelist") void warnAboutUnallowed();
    else setUnallowed([]);
  };

  /**
   * Whitelist refuses what no allow entry covers, and the policy ships empty. A scope that has
   * been in use but has nothing allowed would stop working, so say so once and offer the way to fix it.
   */
  const warnAboutUnallowed = async () => {
    const allowed = entries.filter((e) => e.listKind === "Whitelist");
    const hasGlobal = allowed.some((e) => e.aiProviderId === null && !e.installers);
    const scopes = [
      {
        scope: INSTALLERS_SCOPE,
        label: "Installers",
        covered: hasGlobal || allowed.some((e) => e.installers),
      },
      ...providers.map((p) => ({
        scope: p.id,
        label: p.name,
        covered: hasGlobal || allowed.some((e) => e.aiProviderId === p.id),
      })),
    ].filter((s) => !s.covered);
    const found = await Promise.all(
      scopes.map(async ({ scope, label }) => {
        const { kind, providerId } = scopeRequest(scope);
        try {
          const hosts = await networkService.getLogDestinations(kind, providerId, DESTINATION_DAYS);
          return { scope, label, count: hosts.filter((h) => !h.allowed).length, failed: false };
        } catch {
          return { scope, label, count: 0, failed: true };
        }
      }),
    );
    const unchecked = found.filter((f) => f.failed).map((f) => f.label);
    if (unchecked.length > 0)
      setModeError(
        `Could not check the recent traffic of ${unchecked.join(", ")}; review the log before relying on whitelist.`,
      );
    setUnallowed(found.filter((f) => f.count > 0));
  };

  const chooseMode = (next: NetworkMode) => {
    if (next === "off" && mode !== "off") setConfirmingOff(true);
    else void changeMode(next);
  };

  const addEntry = async (host: string, kind: NetworkListKind, scope: string) => {
    const created = await networkService.addEntry({ host, listKind: kind, ...scopeFields(scope) });
    entryList.add(created);
  };

  const updateEntry = async (id: string, host: string, kind: NetworkListKind, scope: string) => {
    const updated = await networkService.updateEntry(id, {
      host,
      listKind: kind,
      ...scopeFields(scope),
    });
    entryList.replace(updated);
  };

  const removeEntry = async (id: string) => {
    try {
      await networkService.deleteEntry(id);
      entryList.remove(id);
    } catch (err) {
      setListError(describeError(err, "Failed to remove the entry."));
    }
  };

  const addForward = async (name: string, host: string, port: number, localPort: number) => {
    const created = await networkService.addForward({
      name: name.trim(),
      host: host.trim(),
      port,
      localPort,
    });
    forwardList.add(created);
  };

  const updateForward = async (
    id: string,
    name: string,
    host: string,
    port: number,
    localPort: number,
  ) => {
    const updated = await networkService.updateForward(id, {
      name: name.trim(),
      host: host.trim(),
      port,
      localPort,
    });
    forwardList.replace(updated);
  };

  const removeForward = async (id: string) => {
    try {
      await networkService.deleteForward(id);
      forwardList.remove(id);
    } catch (err) {
      setForwardError(describeError(err, "Failed to remove the forward."));
    }
  };

  /**
   * The forward is transport; the lists are the decision. Allowing a blocked
   * destination is therefore the same click as anywhere else — one whitelist
   * entry — and the refetch the broadcast triggers re-reads the verdict.
   */
  const whitelistForwardHost = async (host: string) => {
    try {
      await addEntry(host, "Whitelist", "");
      await refreshForwards();
    } catch (err) {
      setForwardError(describeError(err, "Failed to add the host to the whitelist."));
    }
  };

  /** Take a host straight off the log onto a list, without retyping it. */
  const promote = async (entry: NetworkLogEntry, kind: NetworkListKind) => {
    try {
      const created = entry.installer
        ? await networkService.addLogEntryToList(entry.id, kind, false, true)
        : await networkService.addLogEntryToList(entry.id, kind);
      entryList.add(created);
    } catch (err) {
      setListError(describeError(err, "Failed to add the host to the list."));
    }
  };

  const clearLog = async () => {
    try {
      await networkService.clearLog();
      setLog([]);
      setHasOlder(false);
    } catch (err) {
      setLogError(describeError(err, "Failed to clear the log."));
    }
  };

  const visibleRules = useMemo(() => {
    const needle = ruleFilter.trim().toLowerCase();
    return [...entries]
      .sort((a, b) => a.host.localeCompare(b.host))
      .filter(
        (e) =>
          (kindFilter === "All" || e.listKind === kindFilter) &&
          (!needle || e.host.toLowerCase().includes(needle)),
      );
  }, [entries, ruleFilter, kindFilter]);

  const visibleLog = useMemo(() => {
    const needle = logFilter.trim().toLowerCase();
    const filtered = log.filter(
      (e) =>
        (decisionFilter === "All" || e.decision === decisionFilter) &&
        (!needle || e.host.toLowerCase().includes(needle)),
    );
    return grouped
      ? groupConsecutive(filtered)
      : filtered.map((entry) => ({
          key: entry.id,
          entry,
          count: 1,
          firstAt: entry.timestamp,
          lastAt: entry.timestamp,
        }));
  }, [log, logFilter, decisionFilter, grouped]);

  // An installer's connection is judged by the global and the installers' rules, any other by the global and its provider's.
  const ruleFor = (host: string, installer?: string | null) =>
    entries.find(
      (e) => (installer ? e.aiProviderId === null : !e.installers) && coversHost(e.host, host),
    );

  const blockRulesFor = (host: string) =>
    mode === "blacklist"
      ? entries
          .filter(
            (e) =>
              e.listKind === "Blacklist" &&
              e.aiProviderId === null &&
              !e.installers &&
              coversHost(e.host, host),
          )
          .map((e) => e.host)
      : [];

  const activeMode = MODES.find((m) => m.value === mode);
  const contained = status?.contained === true;
  const routes = status?.directRoutes ?? [];
  const filtering = mode === "whitelist" || mode === "blacklist";
  const inEffect = entries.filter(
    (e) => (e.listKind === "Whitelist" ? "whitelist" : "blacklist") === mode,
  ).length;

  return (
    <>
      <div className="settings-pane-header">
        <h2>Network</h2>
        <p>Where agents may connect, and everywhere they have tried.</p>
      </div>

      {status && status.enforcement !== "enforced" && (
        <div className="net-banner" role="status">
          <strong>
            {status.enforcement === "unverified"
              ? "Agent network limits are not verified."
              : "Advisory mode — agent network limits are not enforced."}
          </strong>{" "}
          {status.reason}
        </div>
      )}
      {mode === "off" && (
        <div className="net-banner">
          <strong>Network mode is Off.</strong> Agents connect directly, to any host and over any
          protocol (SSH and UDP too), and only forwards and model calls are logged.
          {contained && (
            <>
              {" "}
              In a run's container or pod every process of that run can use this route, and
              Protected destinations don't apply: agents can reach ILD's database, the WorkItem
              Server and the Kubernetes API.
            </>
          )}
        </div>
      )}
      {routes.length > 0 && (
        <div className="net-banner" role="status">
          <strong>Direct route:</strong>{" "}
          {routes.map((r) => (r.chat ? "all chats" : `run ${r.ownerId.slice(0, 8)}`)).join(", ")}. A
          run keeps it until an agent is launched after Off and nothing launched in Off is still
          running. Chats share one container, so one chat opens it for all of them.
        </div>
      )}
      {listError && <div className="settings-error">{listError}</div>}

      <section className="settings-card">
        <div className="settings-card-header">
          <h3 className="settings-card-title">Filter mode</h3>
        </div>
        <SettingRow
          label="Mode"
          help={
            <>
              {activeMode?.help} A change to or from Off applies from the next agent launch; running
              agents keep their network. Other changes apply to the next connection.
              {filtering && (
                <>
                  {" "}
                  <strong>{inEffect}</strong> {inEffect === 1 ? "rule is" : "rules are"} in effect.
                </>
              )}
              {modeError && <span className="settings-error"> {modeError}</span>}
            </>
          }
        >
          <Segmented
            label="Filter mode"
            value={mode}
            onChange={chooseMode}
            options={MODES.map((m) => ({
              value: m.value,
              label: m.label,
            }))}
          />
        </SettingRow>
      </section>

      {unallowed.length > 0 && (
        <div className="net-banner" role="status">
          {unallowed.map((u) => (
            <div key={u.scope}>
              <strong>
                {u.count} {u.count === 1 ? "host was" : "hosts were"} used in the last{" "}
                {DESTINATION_DAYS} days and {u.count === 1 ? "isn't" : "aren't"} allowed
              </strong>{" "}
              ({u.label}).{" "}
              <button
                type="button"
                className="btn"
                onClick={() => {
                  setUnallowed((prev) => prev.filter((p) => p.scope !== u.scope));
                  setAllowFromLog(u.scope);
                }}
              >
                Add allowed hosts from the log
              </button>
            </div>
          ))}
        </div>
      )}

      <ConfirmModal
        isOpen={confirmingOff}
        title="Turn the network proxy off?"
        message="Agents launched from now on connect directly to any host, including your LAN, cloud metadata, ILD's database, the WorkItem Server and the Kubernetes API. In a container or pod the whole run gets that route. Running agents keep their network."
        confirmText="Turn off"
        onCancel={() => setConfirmingOff(false)}
        onConfirm={() => {
          setConfirmingOff(false);
          void changeMode("off");
        }}
      />

      <ProtectedDestinations
        destinations={protectedDestinations}
        onToggle={toggleProtected}
        error={protectedError}
      />

      <section className="settings-card">
        <div className="settings-card-header">
          <h3 className="settings-card-title">Rules</h3>
        </div>
        <p className="settings-card-note">
          ILD ships with an empty Whitelist: run in Monitor, then allow hosts from the traffic log.
          Installers rules cover toolchain downloads, which provider rules don&apos;t.
        </p>
        <div className="net-toolbar">
          <input
            type="search"
            className="settings-input"
            value={ruleFilter}
            onChange={(e) => setRuleFilter(e.target.value)}
            placeholder="Filter rules by host"
            aria-label="Filter rules"
          />
          <Segmented
            label="Rule kind filter"
            value={kindFilter}
            onChange={setKindFilter}
            options={[
              { value: "All" as const, label: "All" },
              { value: "Whitelist" as const, label: "Allow" },
              { value: "Blacklist" as const, label: "Block" },
            ]}
          />
        </div>
        <RuleTable
          entries={visibleRules}
          providers={providers}
          mode={mode}
          filtered={kindFilter !== "All" || ruleFilter.trim() !== ""}
          onUpdate={updateEntry}
          onRemove={removeEntry}
        />
        <AddRuleRow providers={providers} draft={draftHost} onAdd={addEntry} />
        <div className="net-add">
          <button type="button" className="btn" onClick={() => setAllowFromLog("")}>
            Add allowed hosts from the log
          </button>
        </div>
      </section>

      <section className="settings-card">
        <div className="settings-card-header">
          <h3 className="settings-card-title">Forwards</h3>
        </div>
        <p className="settings-card-note">
          For clients that can&apos;t use a proxy, such as databases and mail: point them at{" "}
          <code>127.0.0.1:&lt;local port&gt;</code>. The rules and the traffic log apply as usual.
        </p>
        {forwardError && <div className="settings-error">{forwardError}</div>}
        <ForwardTable
          forwards={forwards}
          onUpdate={updateForward}
          onRemove={removeForward}
          onWhitelist={mode === "whitelist" ? whitelistForwardHost : undefined}
          blockRulesFor={blockRulesFor}
          answersRealName={answersRealName}
        />
        <AddForwardRow onAdd={addForward} />
      </section>

      <section className="settings-card" ref={logCardRef}>
        <div className="settings-card-header">
          <h3 className="settings-card-title">Traffic log</h3>
          <div className="net-header-actions">
            <button type="button" className="btn" onClick={() => setAllowFromLog("")}>
              Add allowed hosts from the log
            </button>
            <button
              type="button"
              className="btn"
              onClick={() => void clearLog()}
              disabled={log.length === 0}
            >
              Clear log
            </button>
          </div>
        </div>
        <div className="net-toolbar">
          <input
            type="search"
            className="settings-input"
            value={logFilter}
            onChange={(e) => setLogFilter(e.target.value)}
            placeholder="Filter by host"
            aria-label="Filter the traffic log by host"
          />
          <Segmented
            label="Decision"
            value={decisionFilter}
            onChange={setDecisionFilter}
            options={[
              { value: "All" as const, label: "All" },
              { value: "Allowed" as const, label: "Allowed" },
              { value: "Blocked" as const, label: "Blocked" },
              { value: "Advisory" as const, label: "Advisory" },
            ]}
          />
          <input
            type="search"
            className="settings-input"
            value={workItemDraft}
            onChange={(e) => typeWorkItemFilter(e.target.value)}
            placeholder="Work item id"
            aria-label="Filter the traffic log by work item"
          />
          <label className="net-group-toggle">
            <Switch checked={grouped} onChange={setGrouped} label="Group repeats" />
            Group repeats
          </label>
        </div>
        {(runId || chatId) && (
          <div className="net-toolbar">
            {runId && (
              <button
                type="button"
                className="btn"
                onClick={() => setLogFilterParam("runId", "")}
                aria-label={`Remove the run filter ${runId}`}
              >
                Run {runId.slice(0, 8)} ×
              </button>
            )}
            {chatId && (
              <button
                type="button"
                className="btn"
                onClick={() => setLogFilterParam("chatId", "")}
                aria-label={`Remove the chat filter ${chatId}`}
              >
                Chat {chatId.slice(0, 8)} ×
              </button>
            )}
          </div>
        )}
        {logError && <div className="settings-error">{logError}</div>}
        {visibleLog.length === 0 ? (
          <p className="settings-card-note">
            {runId || chatId || workItemId
              ? "No destinations recorded for this filter."
              : "No destinations recorded yet."}
          </p>
        ) : (
          <div className="net-scroll">
            <table className="net-table net-log" aria-label="Traffic log">
              <thead>
                <tr>
                  <th>When</th>
                  <th>Destination</th>
                  <th>Decision</th>
                  <th>Provider or installer</th>
                  <th />
                </tr>
              </thead>
              <tbody>
                {visibleLog.map((group) => {
                  const rule = ruleFor(group.entry.host, group.entry.installer);
                  return (
                    <tr key={group.key + group.lastAt}>
                      <td className="net-sub">
                        {formatWhen(group.lastAt)}
                        {group.count > 1 && (
                          <span className="net-sub">first at {formatWhen(group.firstAt)}</span>
                        )}
                      </td>
                      <td>
                        <span className="net-host">
                          {group.entry.host}
                          <span className="net-port">:{group.entry.port}</span>
                        </span>
                        {group.count > 1 && <span className="net-count">×{group.count}</span>}
                      </td>
                      <td>
                        <span
                          className={`net-decision net-decision-${group.entry.decision.toLowerCase()}`}
                        >
                          {group.entry.decision}
                        </span>
                        {group.entry.reason && (
                          <span className="net-sub"> {group.entry.reason}</span>
                        )}
                      </td>
                      <td className="net-sub">
                        {group.entry.installer
                          ? `Installer: ${group.entry.installer}`
                          : group.entry.aiProviderId
                            ? (providers.find((p) => p.id === group.entry.aiProviderId)?.name ??
                              (providersRead ? "Deleted provider" : "—"))
                            : "—"}
                        {group.entry.via === "gateway" && (
                          <span className="net-sub"> · via model gateway</span>
                        )}
                      </td>
                      <td className="net-actions">
                        {group.entry.reason ? (
                          group.entry.reason.startsWith("protected") ? (
                            <a href={`#${PROTECTED_ANCHOR}`} onClick={showProtected}>
                              Protected destinations
                            </a>
                          ) : null
                        ) : rule ? (
                          <span className="net-sub">
                            covered by <span className="net-host">{rule.host}</span>
                          </span>
                        ) : (
                          <>
                            <button
                              type="button"
                              className="btn"
                              onClick={() => void promote(group.entry, "Whitelist")}
                              aria-label={`Add ${group.entry.host} to whitelist`}
                            >
                              Allow
                            </button>
                            <button
                              type="button"
                              className="btn"
                              onClick={() => void promote(group.entry, "Blacklist")}
                              aria-label={`Add ${group.entry.host} to blacklist`}
                            >
                              Block
                            </button>
                            <button
                              type="button"
                              className="btn"
                              onClick={() =>
                                setDraftHost({ host: group.entry.host, kind: "Whitelist" })
                              }
                              aria-label={`Write a rule for ${group.entry.host}`}
                              title="Load this host into the rule form"
                            >
                              Edit…
                            </button>
                          </>
                        )}
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
        )}
        {hasOlder && (
          <button
            type="button"
            className="btn"
            onClick={() => void loadOlder()}
            disabled={loadingOlder}
          >
            {loadingOlder ? "Loading…" : "Load older"}
          </button>
        )}
        <NumericSettingField
          settingKey={NetworkSettingKeys.LogRetentionDays}
          label="Delete log entries after"
          min={0}
          max={3650}
          fallback={30}
          minLabel="0 (disabled)"
          unit="days"
        >
          How long a destination stays in the log before it is deleted. Every agent connection adds
          a line, so without a limit the log only grows. Set to <strong>0</strong> to keep every
          line forever.
        </NumericSettingField>
      </section>

      {allowFromLog !== null && (
        <AllowFromLogDialog
          providers={providers}
          initialScope={allowFromLog}
          onClose={() => setAllowFromLog(null)}
          onAdded={(created) => created.forEach((entry) => entryList.add(entry))}
        />
      )}

      <style>{`
        .net-banner {
          background-color: var(--attention-soft);
          border: 1px solid var(--attention-border);
          border-radius: 0.375rem;
          color: var(--attention-text);
          font-size: 0.8rem;
          padding: 0.5rem 0.75rem;
        }
        .net-header-actions { display: flex; gap: 0.5rem; }
        .net-table { width: 100%; border-collapse: collapse; font-size: 0.8rem; }
        .net-table th {
          text-align: left;
          font-weight: 500;
          color: var(--text-3);
          font-size: 0.7rem;
          text-transform: uppercase;
          letter-spacing: 0.05em;
          padding: 0 0.4rem 0.35rem;
        }
        .net-table td { padding: 0.45rem 0.4rem; border-top: 1px solid var(--border); color: var(--text-2); vertical-align: top; }
        .net-log td { vertical-align: baseline; }
        .net-log td:first-child { white-space: nowrap; }
        /* A long host wraps, but its column never narrows below a readable width. */
        .net-log .net-host { display: inline-block; min-width: 11rem; overflow-wrap: anywhere; }
        .net-log .net-sub .net-host { display: inline; min-width: 0; }
        .net-row-idle { opacity: 0.55; }
        .net-idle-note { font-size: 0.7rem; color: var(--text-3); margin-left: 0.4rem; }
        .net-host { font-family: monospace; color: var(--text); }
        .net-port { color: var(--text-3); }
        .net-sub { display: block; font-size: 0.72rem; color: var(--text-3); }
        td.net-sub { display: table-cell; }
        .net-sub .net-host { font-size: 0.72rem; }
        .net-count {
          margin-left: 0.4rem;
          padding: 0.05rem 0.35rem;
          border-radius: 999px;
          background-color: var(--surface-3);
          color: var(--text-2);
          font-size: 0.7rem;
        }
        .net-pill {
          display: inline-block;
          padding: 0.1rem 0.45rem;
          border-radius: 0.25rem;
          font-size: 0.7rem;
          text-transform: uppercase;
          letter-spacing: 0.04em;
        }
        .net-pill-whitelist { background-color: var(--success-soft); color: var(--success-text); }
        .net-pill-blacklist { background-color: var(--danger-soft); color: var(--danger-text); }
        .net-actions { text-align: right; white-space: nowrap; }
        .net-actions .btn { padding: 0.25rem 0.6rem; font-size: 0.75rem; background-color: var(--surface-3); color: var(--text-2); }
        .net-actions .btn:hover { background-color: var(--surface-hover); }
        .net-actions .btn + .btn { margin-left: 0.4rem; }
        .net-allow { max-width: 44rem; }
        .net-allow .net-host { overflow-wrap: anywhere; }
        .net-allow .net-table { margin-top: 0.75rem; }
        /* Phone: each host's facts stack beside its checkbox. */
        @media (max-width: 767px) {
          .net-allow thead { display: none; }
          .net-allow tbody, .net-allow tbody td { display: block; }
          .net-allow tbody tr { display: grid; grid-template-columns: auto minmax(0, 1fr); border-top: 1px solid var(--border); padding: 0.3rem 0; }
          .net-allow tbody td { grid-column: 2; border: 0; padding-block: 0.15rem; }
          .net-allow tbody td:first-child { grid-column: 1; grid-row: 1 / span 4; }
        }
        .net-add { margin-top: 0.9rem; padding-top: 0.9rem; border-top: 1px solid var(--border); }
        .net-add-row { display: flex; gap: 0.5rem; align-items: center; }
        .net-add-row > input[type="text"] { flex: 1 1 16rem; min-width: 0; }
        .net-add-row > select { flex: 0 1 14rem; }
        @media (max-width: 767px) {
          .net-add-row { flex-wrap: wrap; }
          .net-add-row > input[type="text"], .net-add-row > select { flex: 1 1 100%; }
        }
        .net-toolbar { display: flex; gap: 0.75rem; align-items: center; margin-bottom: 0.75rem; flex-wrap: wrap; }
        .net-toolbar input[type="search"] { flex: 1; min-width: 10rem; }
        @media (max-width: 767px) {
          .net-toolbar input[type="search"] { flex-basis: 100%; }
        }
        .net-group-toggle { display: flex; align-items: center; gap: 0.5rem; font-size: 0.78rem; color: var(--text-2); }
        .net-decision { font-size: 0.75rem; }
        .net-decision-blocked { color: var(--danger-text); }
        .net-decision-allowed { color: var(--success-text); }
        .net-decision-advisory { color: var(--text-2); }
        .net-forward-ok { color: var(--success-text); }
        .net-forward-warn { color: var(--attention-text); }
        .net-forward-blocked { color: var(--danger-text); }
        .net-port-input { width: 6rem; flex: 0 0 auto; }
        .net-forward-add { align-items: flex-end; flex-wrap: wrap; }
        .net-field { display: flex; flex: 1 1 11rem; flex-direction: column; gap: 0.25rem; min-width: 0; }
        .net-field-destination { flex: 2 1 16rem; }
        .net-field-local { flex: 0 0 auto; }
        .net-field-label {
          color: var(--text-3);
          font-size: 0.7rem;
          text-transform: uppercase;
          letter-spacing: 0.05em;
        }
        .net-field-pair { display: flex; gap: 0.35rem; align-items: center; }
        .net-host-input { flex: 1 1 auto; min-width: 0; }
        .net-field-sep, .net-fixed-host { font-family: monospace; color: var(--text-3); }
      `}</style>
    </>
  );
}
