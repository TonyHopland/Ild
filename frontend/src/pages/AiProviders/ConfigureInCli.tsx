import { useEffect, useRef, useState } from "react";
import TerminalView from "../../components/TerminalView";
import { terminalSocketUrl } from "../../components/ProviderTerminal";
import {
  cliConfigurePath,
  cliConfigureService,
  type CliConfigureTarget,
} from "../../services/auth";
import type { ApiError, CliReview } from "../../types";
import CliReviewDialog from "./CliReviewDialog";

interface Props {
  target: CliConfigureTarget;
  name: string;
  onClose: () => void;
  onSaved: () => void | Promise<void>;
}

/** How often the review is asked for while the server is still reading the CLI's files. */
const REVIEW_POLL_MS = 500;

/** Something the operator has to be told of, whether or not it can be saved. */
const worthShowing = (review: CliReview) =>
  review.hasChanges || !!review.error || review.notKept.length > 0;

/** The CLI of a provider or agent in a terminal, then the review of what it changed there. */
export default function ConfigureInCli({ target, name, onClose, onSaved }: Props) {
  const [phase, setPhase] = useState<"loading" | "terminal" | "reading" | "review">("loading");
  const [review, setReview] = useState<CliReview | null>(null);
  const [saveError, setSaveError] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);
  const mounted = useRef(true);

  const show = (found: CliReview) => {
    setReview(found);
    setPhase("review");
  };

  // Null once the CLI's files are read and nothing is held, as after a terminal that was refused.
  const readReview = async (): Promise<CliReview | null> => {
    for (;;) {
      const answer = await cliConfigureService.getReview(target);
      if (!answer.pending || !mounted.current) return answer.review;
      await new Promise((resolve) => setTimeout(resolve, REVIEW_POLL_MS));
    }
  };

  useEffect(() => {
    mounted.current = true;
    // Changes left unanswered, such as after a lost connection, are offered before a new session.
    cliConfigureService
      .getReview(target)
      .then(({ pending, review: held }) => {
        if (!mounted.current) return;
        if (!pending && held && worthShowing(held)) show(held);
        else setPhase("terminal");
      })
      .catch(() => {
        if (mounted.current) setPhase("terminal");
      });
    return () => {
      mounted.current = false;
    };
  }, []);

  const closeTerminal = () => {
    setPhase("reading");
    readReview()
      .then((found) => {
        if (!mounted.current) return;
        if (found) show(found);
        else onClose();
      })
      .catch(() => {
        if (mounted.current) onClose();
      });
  };

  // A CLI that changed nothing keeps its output on screen until Close: it may say why it ended.
  const showWhenChanged = () => {
    readReview()
      .then((found) => {
        if (mounted.current && found && worthShowing(found)) show(found);
      })
      .catch(() => {});
  };

  if (phase === "loading") return null;

  if (phase === "terminal")
    return (
      <TerminalView
        connectionKey={cliConfigurePath(target)}
        buildWsUrl={(cols, rows) => terminalSocketUrl(cliConfigurePath(target), cols, rows)}
        title={`Configure ${name}`}
        note="Pick a model or ask the agent to add an MCP server, then exit the CLI or press Close. Nothing is saved until you have reviewed it."
        errorHint="Connection error. Check that the provider binary is installed and on PATH."
        ariaLabel={`Configure ${name} in its CLI`}
        deferConnect
        onEnded={showWhenChanged}
        onClose={closeTerminal}
      />
    );

  if (phase === "reading" || !review)
    return (
      <div className="modal-overlay">
        <div className="modal-content" role="dialog" aria-modal="true" aria-label="Reading">
          <div className="modal-body">
            <p role="status">Reading what the CLI changed…</p>
          </div>
          <div className="modal-footer">
            <button type="button" className="btn btn-secondary" onClick={onClose}>
              Close
            </button>
          </div>
        </div>
      </div>
    );

  return (
    <CliReviewDialog
      name={name}
      review={review}
      saveError={saveError}
      saving={saving}
      onClose={onClose}
      onDiscard={() => {
        // A review that cannot be dropped expires on the server by itself.
        cliConfigureService.discard(target, review.id).catch(() => {});
        onClose();
      }}
      onSave={() => {
        setSaving(true);
        setSaveError(null);
        cliConfigureService
          .save(target, review.id)
          .then(onSaved)
          .catch((error) => {
            setSaveError((error as ApiError)?.message ?? "Saving failed.");
            setSaving(false);
          });
      }}
    />
  );
}
