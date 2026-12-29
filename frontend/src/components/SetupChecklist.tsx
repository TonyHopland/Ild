import { useState } from "react";
import { Link } from "react-router";
import { setupService, type SetupStatus } from "../services/auth";
import { notifySetupChanged } from "../hooks/useSetupStatus";
import { ROUTES } from "../utils/constants";
import { errorMessage } from "../utils/errorMessage";
import "./SetupChecklist.css";

/** The bundled example loops, as the checklist describes them. */
const EXAMPLE_LOOPS = [
  {
    name: "Develop",
    about: "Plan, build, check and review a change, then open a pull request.",
  },
  {
    name: "Prototype",
    about: "Build a throwaway prototype and refine it with you in a live preview.",
  },
  {
    name: "Ask",
    about:
      "Ask an agent about the code and talk it through, until you press Complete. Nothing is changed.",
  },
  {
    name: "Review",
    about:
      "Review a co-worker's branch and post the findings on its pull request, when you say so.",
  },
];

interface Props {
  status: SetupStatus;
  /** Opens the new work item form. */
  onCreateWorkItem: () => void;
  /** Reads the status again after one of the checklist's own actions. */
  onChanged: () => void;
}

function Tick({ done }: { done: boolean }) {
  return (
    <span className={`setup-tick${done ? " is-done" : ""}`} aria-hidden="true">
      {done && (
        <svg
          viewBox="0 0 24 24"
          width="14"
          height="14"
          fill="none"
          stroke="currentColor"
          strokeWidth="3"
        >
          <path d="m5 12 5 5 9-10" />
        </svg>
      )}
    </span>
  );
}

function Step({
  done,
  title,
  children,
}: {
  done: boolean;
  title: string;
  children: React.ReactNode;
}) {
  return (
    <li className={`setup-step${done ? " is-done" : ""}`}>
      <Tick done={done} />
      <div className="setup-step-body">
        <h3 className="setup-step-title">
          {title}
          <span className="setup-sr">{done ? " (done)" : " (to do)"}</span>
        </h3>
        {children}
      </div>
    </li>
  );
}

/**
 * Shown in place of the empty taskboard while the instance lacks a repository, an AI provider or a loop.
 * Every tick comes from the server's status, never from a click.
 */
export default function SetupChecklist({ status, onCreateWorkItem, onChanged }: Props) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const ready = status.hasRepository && status.hasAiProvider && status.hasLoopTemplate;
  const done = [
    status.hasRepository,
    status.hasAiProvider,
    status.hasLoopTemplate,
    status.hasWorkItem,
  ].filter(Boolean).length;

  const run = async (action: () => Promise<unknown>, fallback: string) => {
    setBusy(true);
    setError("");
    try {
      await action();
      onChanged();
      notifySetupChanged();
    } catch (err) {
      setError(errorMessage(err, fallback));
    } finally {
      setBusy(false);
    }
  };

  return (
    <section className="setup-checklist" aria-labelledby="setup-title">
      <header className="setup-header">
        <h2 id="setup-title">Set up ILD</h2>
        <span className="setup-progress">{done} of 4</span>
      </header>
      <div
        className="setup-bar"
        role="progressbar"
        aria-valuemin={0}
        aria-valuemax={4}
        aria-valuenow={done}
        aria-label="Setup progress"
      >
        <div className="setup-bar-fill" style={{ width: `${(done / 4) * 100}%` }} />
      </div>
      {error && (
        <p className="setup-error" role="alert">
          {error}
        </p>
      )}
      <ol className="setup-steps">
        <Step done={status.hasRepository} title="Connect a code host and a repository">
          <p>ILD clones the repository, runs agents in it and opens pull requests on its host.</p>
          {status.hasCodeHost ? (
            <Link className="btn btn-secondary" to={`${ROUTES.REPOSITORIES}?new=repository`}>
              Add a repository
            </Link>
          ) : (
            <Link className="btn btn-secondary" to={`${ROUTES.REPOSITORIES}?new=provider`}>
              Connect a code host
            </Link>
          )}
        </Step>
        <Step done={status.hasAiProvider} title="Add an AI provider">
          <p>The agents run on it. The first one you add becomes the default.</p>
          <Link className="btn btn-secondary" to={`${ROUTES.AI_PROVIDERS}?new=provider`}>
            Add an AI provider
          </Link>
        </Step>
        <Step done={status.hasLoopTemplate} title="Pick a loop">
          <p>A loop is the sequence of steps a work item goes through.</p>
          {!status.hasLoopTemplate && (
            <>
              <ul className="setup-loops">
                {EXAMPLE_LOOPS.map((loop) => (
                  <li key={loop.name}>
                    <strong>{loop.name}</strong> — {loop.about}
                  </li>
                ))}
              </ul>
              <div className="setup-actions">
                <button
                  type="button"
                  className="btn btn-primary"
                  disabled={busy}
                  onClick={() =>
                    void run(
                      () => setupService.importExampleLoops(),
                      "Failed to import the example loops.",
                    )
                  }
                >
                  Import example loops
                </button>
                <Link to="/loop-editor">or build your own in the Loop Editor</Link>
              </div>
            </>
          )}
        </Step>
        <Step done={status.hasWorkItem} title="Create your first work item">
          <p>Available once steps 1 to 3 are done.</p>
          <button
            type="button"
            className="btn btn-primary"
            disabled={!ready}
            onClick={onCreateWorkItem}
          >
            New work item
          </button>
        </Step>
      </ol>
      <button
        type="button"
        className="setup-dismiss"
        disabled={busy}
        onClick={() => void run(() => setupService.dismiss(), "Failed to dismiss the checklist.")}
      >
        Dismiss — I know what I'm doing
      </button>
    </section>
  );
}
