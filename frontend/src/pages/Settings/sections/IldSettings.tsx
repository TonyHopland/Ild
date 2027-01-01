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
import CommitIdentitySettings from "./CommitIdentitySettings";
import InstanceSettings from "./InstanceSettings";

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
          When off, nothing new starts and schedules don&apos;t fire. Runs already going continue.
          Same switch as the chip in the header.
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

      <InstanceSettings />

      <CommitIdentitySettings />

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
          How many AI nodes a run may execute before it asks you whether to carry on. A
          person&apos;s answer resets the count, one from a chat or outside AI doesn&apos;t, and
          only you can continue a run at the cap.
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
          When the provider stops a step (a usage limit, a busy provider), ILD presses{" "}
          <strong>Resume</strong> for you, never before the reset time the provider named. After the
          attempts below, the run waits for you.
        </ToggleSettingField>
        <NumericSettingField
          settingKey={SchedulerSettingKeys.ThrottleRetryDelayMinutes}
          label="Wait between attempts"
          min={1}
          max={1440}
          fallback={60}
          unit="minutes"
        >
          A later reset time named by the provider wins.
        </NumericSettingField>
        <NumericSettingField
          settingKey={SchedulerSettingKeys.ThrottleMaxRetries}
          label="Attempts before asking you"
          min={1}
          max={100}
          fallback={6}
        >
          A person answering or resuming the run resets the count.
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
          How long a run&apos;s history (path, log, feedback, PR) is kept after it ended. It is
          deleted once its work item is also Done or deleted; <strong>0</strong> means at the next
          cleanup. The worktree, local branch and AI session data go earlier: as soon as a run
          completes or is cancelled, or, for a failed run, when its work item is Done, so that it
          can be retried until then. If the run loses its work item, for example to another ILD,
          they are kept as long as set here. A pinned run keeps everything until unpinned.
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
          label="ILD (In-Loop Development)"
          help="A tool for managing work items and automation loops."
        />
      </section>
    </>
  );
}
