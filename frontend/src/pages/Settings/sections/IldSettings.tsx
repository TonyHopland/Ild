import { useEffect, useState } from "react";
import {
  GlobalVariableSettingKeys,
  SchedulerSettingKeys,
  settingsService,
} from "../../../services/auth";
import { NumericSettingField, SettingRow, Switch, ToggleSettingField } from "../controls";
import { useSchedulerState } from "../../../hooks/useSchedulerState";
import ChatRetentionSettings from "./ChatRetentionSettings";
import ChatTitlesSettings from "./ChatTitlesSettings";

/**
 * The scheduler on or off, with on meaning running: the same switch, and the
 * same live state, as the chip in the header.
 */
function SchedulerRunningField() {
  const { running, busy, error, set } = useSchedulerState();
  return (
    <SettingRow
      label="Scheduler running"
      help={
        <>
          When off, nothing new starts. Runs already going carry on to their next node. Same switch
          as the chip in the header.
          {error && (
            <span className="settings-error" role="alert">
              {" "}
              {error}
            </span>
          )}
        </>
      }
    >
      <Switch
        checked={running ?? false}
        onChange={(v) => void set(v)}
        label="Scheduler running"
        disabled={busy || running === null}
      />
    </SettingRow>
  );
}

/**
 * How the loop engine behaves: how much it runs at once, how far it goes on its
 * own, and how long it keeps what it produced.
 */
export default function IldSettings() {
  const [version, setVersion] = useState("");
  const [runHostWarning, setRunHostWarning] = useState("");

  useEffect(() => {
    void fetch("/api/v1/health")
      .then((res) => res.json() as Promise<{ version?: string }>)
      .then((data) => setVersion(data.version ?? ""))
      .catch(() => {});
  }, []);

  // Nothing is shown when the host cannot say, or when the read fails: a guess here would only mislead.
  useEffect(() => {
    void settingsService
      .getRunHost()
      .then((host) => setRunHostWarning(host.warning ?? ""))
      .catch(() => {});
  }, []);

  return (
    <>
      <div className="settings-pane-header">
        <h2>General</h2>
        <p>Scheduling, autonomy and retention for the loop engine.</p>
      </div>

      {runHostWarning && (
        <section className="settings-card">
          <div className="settings-card-header">
            <h3 className="settings-card-title">Run host</h3>
          </div>
          <p className="settings-error" role="alert">
            {runHostWarning}
          </p>
        </section>
      )}

      <section className="settings-card">
        <div className="settings-card-header">
          <h3 className="settings-card-title">Scheduler</h3>
        </div>
        <SchedulerRunningField />
        <NumericSettingField
          settingKey={SchedulerSettingKeys.MaxConcurrent}
          label="Max concurrent running work items"
          min={1}
          max={1000}
          fallback={5}
        >
          Caps how many work items the scheduler will run at once. Parallel limits for AI work are
          set on each AI provider and, optionally, on each of its agents.
        </NumericSettingField>
      </section>

      <section className="settings-card">
        <div className="settings-card-header">
          <h3 className="settings-card-title">Autonomy</h3>
        </div>
        <NumericSettingField
          settingKey={SchedulerSettingKeys.MaxAiTraversals}
          label="Max AI steps without a person answering"
          min={1}
          max={1000}
          fallback={25}
        >
          How many AI nodes a run may execute before it stops and asks you whether to carry on. The
          count resets every time a person answers the run, so a back-and-forth between you and the
          AI never reaches it; an answer from a chat or an outside AI does not reset it. At the cap
          the run is Waiting for you, and only you can continue it.
        </NumericSettingField>
        <NumericSettingField
          settingKey={SchedulerSettingKeys.PrHeartbeatSeconds}
          label="Poll PR state every"
          min={5}
          max={3600}
          fallback={60}
          unit="seconds"
        >
          How often the background poller fetches PR state (CI, reviews, merge status) for runs
          parked at a PR node awaiting merge. Lower values react faster but use more provider API
          calls.
        </NumericSettingField>
      </section>

      <section className="settings-card">
        <div className="settings-card-header">
          <h3 className="settings-card-title">Provider interruptions</h3>
        </div>
        <ToggleSettingField
          settingKey={SchedulerSettingKeys.ThrottleAutoResume}
          label="Resume throttled runs automatically"
        >
          When the AI provider stops a step — a usage or session limit, a busy provider — the run is
          Waiting for you until you click <strong>Resume</strong>. Turn this on to have ILD try the
          resume for you instead, never before the reset time the provider named. When the attempts
          below run out it leaves the run for you; resuming it yourself gives it a fresh set.
        </ToggleSettingField>
        <NumericSettingField
          settingKey={SchedulerSettingKeys.ThrottleRetryDelayMinutes}
          label="Wait between attempts"
          min={1}
          max={1440}
          fallback={60}
          unit="minutes"
        >
          How long a throttled run waits before each automatic attempt. A reset time the provider
          stated can push an attempt later than this, never earlier.
        </NumericSettingField>
        <NumericSettingField
          settingKey={SchedulerSettingKeys.ThrottleMaxRetries}
          label="Attempts before asking you"
          min={1}
          max={100}
          fallback={6}
        >
          How many automatic attempts a run may spend. Like the AI step cap, the count resets
          whenever a person answers or resumes the run.
        </NumericSettingField>
      </section>

      <ChatTitlesSettings />

      <ChatRetentionSettings />

      <section className="settings-card">
        <div className="settings-card-header">
          <h3 className="settings-card-title">Global variables</h3>
        </div>
        <NumericSettingField
          settingKey={GlobalVariableSettingKeys.MaxLength}
          label="Longest global variable value"
          min={1}
          max={8192}
          fallback={4000}
          unit="characters"
        >
          The most characters a value under Settings → Global variables may have. Lowering it leaves
          longer values as they are until they are next edited.
        </NumericSettingField>
      </section>

      <section className="settings-card">
        <div className="settings-card-header">
          <h3 className="settings-card-title">Retention</h3>
        </div>
        <NumericSettingField
          settingKey={SchedulerSettingKeys.RunRetentionDays}
          label="Keep finished runs for"
          min={0}
          max={3650}
          fallback={14}
          minLabel="0 (next cleanup)"
          unit="days"
        >
          A run&apos;s worktree, local branch and AI session data are removed as soon as the run
          ends. The run itself — its node path, event log, human feedback and PR snapshot — stays
          readable in the run view, analytics and the retro tools for this many days, then is
          deleted. <strong>0</strong> deletes it at the next cleanup. A run pinned with “Retain”
          keeps its worktree, branch, AI session data and history until it is unpinned.
        </NumericSettingField>
      </section>

      <section className="settings-card">
        <div className="settings-card-header">
          <h3 className="settings-card-title">About</h3>
        </div>
        <SettingRow label="Version">
          <span className="settings-row-label">{version ? `v${version}-beta` : "—"}</span>
        </SettingRow>
        <SettingRow
          label="Integrated Loop Dashboard"
          help="A tool for managing work items and automation loops."
        />
      </section>
    </>
  );
}
