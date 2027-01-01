import { useCallback, useEffect, useState } from "react";
import { useAuth } from "../../../hooks/useAuth";
import { useChatEnabled, setChatEnabled } from "../../../hooks/useChatEnabled";
import {
  useSubmitDefaultOnEnter,
  setSubmitDefaultOnEnter,
} from "../../../hooks/useSubmitDefaultOnEnter";
import { authService, SessionSettingKeys } from "../../../services/auth";
import { UserSession } from "../../../types";
import {
  PreferenceKeys,
  setPreference,
  usePreference,
  usePreferencesLoaded,
} from "../../../utils/userPreferences";
import FoldedList from "../../../components/FoldedList";
import EnvironmentPasswordWarning from "../../../components/EnvironmentPasswordWarning";
import { errorMessage } from "../../../utils/errorMessage";
import { NumericSettingField, SettingRow, Switch } from "../controls";
import AppearanceSettings from "./AppearanceSettings";

/**
 * A user agent is unreadable; the browser name is what tells one of your own
 * devices from another. The full string stays available as a tooltip for when
 * the guess is not enough.
 */
export function describeDevice(userAgent: string | null | undefined): string {
  if (!userAgent) return "Unknown device";
  const browser = [
    ["Edg/", "Edge"],
    ["OPR/", "Opera"],
    ["Firefox/", "Firefox"],
    ["Chrome/", "Chrome"],
    ["Safari/", "Safari"],
  ].find(([token]) => userAgent.includes(token))?.[1];
  const platform = [
    ["Android", "Android"],
    ["iPhone", "iPhone"],
    ["iPad", "iPad"],
    ["Mac OS X", "macOS"],
    ["Windows", "Windows"],
    ["Linux", "Linux"],
  ].find(([token]) => userAgent.includes(token))?.[1];

  if (browser && platform) return `${browser} on ${platform}`;
  return browser ?? platform ?? userAgent.slice(0, 40);
}

const emptyPasswords = { current: "", next: "", confirm: "" };

const passwordFields = [
  { key: "current", label: "Current password", autoComplete: "current-password" },
  { key: "next", label: "New password", autoComplete: "new-password" },
  { key: "confirm", label: "Confirm new password", autoComplete: "new-password" },
] as const;

function ChangePasswordCard({ onChanged }: { onChanged: () => Promise<void> }) {
  const { user, refreshUser } = useAuth();
  const [passwords, setPasswords] = useState(emptyPasswords);
  const [error, setError] = useState<string | null>(null);
  const [changed, setChanged] = useState(false);
  const [saving, setSaving] = useState(false);

  const submit = async (event: React.FormEvent) => {
    event.preventDefault();
    setChanged(false);
    if (passwords.next !== passwords.confirm) {
      setError("The new passwords do not match.");
      return;
    }
    setError(null);
    setSaving(true);
    try {
      await authService.changePassword(passwords.current, passwords.next);
      setPasswords(emptyPasswords);
      setChanged(true);
      await Promise.all([refreshUser?.(), onChanged()]);
    } catch (err) {
      setError(errorMessage(err, "Failed to change the password."));
    } finally {
      setSaving(false);
    }
  };

  return (
    <section className="settings-card">
      <div className="settings-card-header">
        <h3 className="settings-card-title">Change password</h3>
      </div>
      {user?.usesEnvironmentPassword && (
        <EnvironmentPasswordWarning className="settings-password-warning" />
      )}
      <form onSubmit={(event) => void submit(event)}>
        {/* Tells a password manager which account the new password belongs to. */}
        <input type="text" autoComplete="username" value={user?.username ?? ""} readOnly hidden />
        {passwordFields.map(({ key, label, autoComplete }) => (
          <SettingRow key={key} label={label} htmlFor={`password-${key}`}>
            <input
              id={`password-${key}`}
              type="password"
              className="settings-input"
              autoComplete={autoComplete}
              required
              value={passwords[key]}
              onChange={(e) => setPasswords({ ...passwords, [key]: e.target.value })}
            />
          </SettingRow>
        ))}
        <div className="settings-password-footer">
          <button type="submit" className="btn btn-sm btn-primary" disabled={saving}>
            Change password
          </button>
          {error && (
            <span className="settings-error" role="alert">
              {error}
            </span>
          )}
          {changed && (
            <span className="settings-success" role="status">
              Password changed. Your other sessions were signed out.
            </span>
          )}
        </div>
      </form>
      <p className="settings-row-help">
        At least 12 characters. After you change it here, <code>ILD_INITIAL_PASSWORD</code> in the
        environment is no longer used for this user.
      </p>
    </section>
  );
}

/** Who you are signed in as, on what, and the preferences that follow you around. */
export default function UserSettings() {
  const { user } = useAuth();
  const chatEnabled = useChatEnabled();
  const submitDefaultOnEnter = useSubmitDefaultOnEnter();
  const preferencesLoaded = usePreferencesLoaded();
  const notificationsEnabled = usePreference(PreferenceKeys.NotificationsEnabled) !== "false";
  const [sessions, setSessions] = useState<UserSession[]>([]);
  const [sessionsError, setSessionsError] = useState<string | null>(null);

  const refreshSessions = useCallback(async () => {
    try {
      setSessions(await authService.getSessions());
      setSessionsError(null);
    } catch (err) {
      setSessionsError(err instanceof Error ? err.message : "Failed to load sessions.");
    }
  }, []);

  useEffect(() => {
    void refreshSessions();
  }, [refreshSessions]);

  const revokeSession = async (id: string) => {
    try {
      await authService.revokeSession(id);
      await refreshSessions();
    } catch (err) {
      setSessionsError(err instanceof Error ? err.message : "Failed to sign that device out.");
    }
  };

  const revokeOtherSessions = async () => {
    try {
      await authService.revokeOtherSessions();
      await refreshSessions();
    } catch (err) {
      setSessionsError(
        err instanceof Error ? err.message : "Failed to sign the other devices out.",
      );
    }
  };

  const toggleNotifications = (val: boolean) => {
    setPreference(PreferenceKeys.NotificationsEnabled, val ? "true" : "false");
    if (val && typeof Notification !== "undefined" && Notification.permission === "default") {
      void Notification.requestPermission();
    }
  };

  const otherDevices = sessions.filter((s) => !s.isCurrent).length;
  // Every sign-in adds a row, so the list starts at this device and the most
  // recent others, with the rest a click away.
  const ordered = [...sessions.filter((s) => s.isCurrent), ...sessions.filter((s) => !s.isCurrent)];

  return (
    <>
      <div className="settings-pane-header">
        <h2>User</h2>
        <p>Your account, your devices, and your preferences, which follow you to every device.</p>
      </div>

      <section className="settings-card">
        <div className="settings-card-header">
          <h3 className="settings-card-title">Profile</h3>
        </div>
        <SettingRow label="Username">
          <span className="settings-row-label">{user?.username}</span>
        </SettingRow>
      </section>

      {preferencesLoaded && <AppearanceSettings />}

      {/* Shown once your preferences are read, so no switch shows a default first. */}
      {preferencesLoaded && (
        <section className="settings-card">
          <div className="settings-card-header">
            <h3 className="settings-card-title">Preferences</h3>
          </div>
          <SettingRow
            label="Browser notifications"
            help="Get a notification when a run needs you. This follows you to every device, but each browser still has to grant permission: it asks the first time you turn this on there."
          >
            <Switch
              checked={notificationsEnabled}
              onChange={toggleNotifications}
              label="Enable browser notifications"
            />
          </SettingRow>
          <SettingRow
            label="AI chat bubble"
            help="Shows the floating chat bubble. Turn it off to hide the bubble entirely so it cannot obstruct the view."
          >
            <Switch checked={chatEnabled} onChange={setChatEnabled} label="Enable AI chat bubble" />
          </SettingRow>
          <SettingRow
            label="Submit default on Enter"
            help="In a run's feedback box, Enter takes the node's default output and Shift+Enter adds a new line. Turn it off to have Enter always add a new line."
          >
            <Switch
              checked={submitDefaultOnEnter}
              onChange={setSubmitDefaultOnEnter}
              label="Enable submit default on Enter"
            />
          </SettingRow>
        </section>
      )}

      <section className="settings-card">
        <div className="settings-card-header">
          <h3 className="settings-card-title">Signed-in devices</h3>
          <button
            type="button"
            className="btn btn-sm btn-secondary"
            onClick={() => void revokeOtherSessions()}
            disabled={otherDevices === 0}
          >
            Sign out everywhere else
          </button>
        </div>
        {sessionsError && <div className="settings-error">{sessionsError}</div>}
        <FoldedList items={ordered} noun="devices">
          {(shownSessions) => (
            <ul className="settings-sessions">
              {shownSessions.map((session) => (
                <li key={session.id} className="settings-session">
                  <div>
                    <span className="settings-row-label" title={session.userAgent ?? undefined}>
                      {describeDevice(session.userAgent)}
                    </span>
                    {session.isCurrent && <span className="settings-badge">This device</span>}
                    <div className="settings-row-help">
                      Last active {new Date(session.lastSeenAt).toLocaleString()}
                      {session.createdFromIp ? ` · ${session.createdFromIp}` : ""}
                    </div>
                  </div>
                  {!session.isCurrent && (
                    <button
                      type="button"
                      className="btn btn-sm btn-ghost"
                      onClick={() => void revokeSession(session.id)}
                      aria-label={`Sign out ${describeDevice(session.userAgent)}`}
                    >
                      Sign out
                    </button>
                  )}
                </li>
              ))}
            </ul>
          )}
        </FoldedList>
      </section>

      <ChangePasswordCard onChanged={refreshSessions} />

      <section className="settings-card">
        <div className="settings-card-header">
          <h3 className="settings-card-title">Sign-in expiry</h3>
        </div>
        <p className="settings-card-note">
          Set either to <strong>0</strong> to disable that limit. The inactivity window applies to
          devices already signed in; the second only to sign-ins made after you change it.
        </p>
        <NumericSettingField
          settingKey={SessionSettingKeys.IdleDays}
          label="Sign out after inactivity"
          min={0}
          max={3650}
          fallback={30}
          minLabel="0 (never)"
          unit="days"
        />
        <NumericSettingField
          settingKey={SessionSettingKeys.MaxDays}
          label="Sign out after, however active"
          min={0}
          max={3650}
          fallback={90}
          minLabel="0 (never)"
          unit="days"
        />
      </section>

      <style>{`
        .settings-sessions { list-style: none; margin: 0; padding: 0; }
        .settings-session {
          display: flex;
          align-items: center;
          justify-content: space-between;
          gap: 0.5rem;
          padding: 0.6rem 0;
          border-top: 1px solid var(--border);
        }
        .settings-session:first-child { border-top: none; padding-top: 0; }
        .settings-session .settings-badge { margin-left: 0.5rem; }
        .settings-password-warning { margin-bottom: 0.75rem; }
        .settings-password-footer { display: flex; flex-wrap: wrap; align-items: center; gap: 0.75rem; }
      `}</style>
    </>
  );
}
