import { useState } from "react";
import { Link } from "react-router";
import { useAuth } from "../hooks/useAuth";
import { ENV_PASSWORD_WARNING_DISMISSED_KEY } from "../services/auth";

interface EnvironmentPasswordWarningProps {
  className?: string;
  /** Where to change the password, for a warning shown away from the form. */
  changeLink?: boolean;
  /** Without it the warning cannot be dismissed. */
  onDismiss?: () => void;
}

export default function EnvironmentPasswordWarning({
  className = "",
  changeLink = false,
  onDismiss,
}: EnvironmentPasswordWarningProps) {
  return (
    <div className={`env-password-warning ${className}`} role="status">
      <div>
        <p>
          You are signed in with the password from <code>ILD_INITIAL_PASSWORD</code>. Anyone who can
          read the server's environment can sign in.{" "}
          {changeLink && <Link to="/settings/user">Change password</Link>}
        </p>
        <p className="env-password-warning-help">
          This goes away when you change the password, or remove <code>ILD_INITIAL_PASSWORD</code>{" "}
          from the environment and restart ILD.
        </p>
      </div>
      {onDismiss && (
        <button type="button" className="btn btn-sm btn-ghost" onClick={onDismiss}>
          Dismiss
        </button>
      )}
    </div>
  );
}

/** The warning under the header, until dismissed for this sign-in. */
export function EnvironmentPasswordBanner() {
  const { user } = useAuth();
  const [dismissed, setDismissed] = useState(
    () => sessionStorage.getItem(ENV_PASSWORD_WARNING_DISMISSED_KEY) !== null,
  );

  if (!user?.usesEnvironmentPassword || dismissed) return null;
  return (
    <EnvironmentPasswordWarning
      className="env-password-banner"
      changeLink
      onDismiss={() => {
        sessionStorage.setItem(ENV_PASSWORD_WARNING_DISMISSED_KEY, "true");
        setDismissed(true);
      }}
    />
  );
}
