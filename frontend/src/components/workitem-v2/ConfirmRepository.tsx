import { useEffect, useId, useState } from "react";
import { Link } from "react-router";
import { workItemService } from "../../services/auth";
import type { RepositoryQuestion } from "../../types";
import { ROUTES } from "../../utils/constants";
import { errorMessage } from "../../utils/errorMessage";
import "./ConfirmRepository.css";

interface Props {
  workItemId: string;
  /** Whether the question is on the screen; it is read each time it comes there. */
  active: boolean;
  /** Brings the item up to date once its repository is written. */
  onConfirmed: () => Promise<unknown>;
}

function whatElseIsAnswered({ address, otherItems }: RepositoryQuestion): string {
  if (otherItems === 0) {
    const none = address
      ? "No other work item changes with it."
      : "No other work item waits for this answer.";
    return `${none} If this one is queued, it can start right away.`;
  }
  const others = otherItems === 1 ? "1 other work item" : `${otherItems} other work items`;
  const what = address
    ? `This also changes the address of ${others} that named it.`
    : `This also answers it for ${others} made for the same repository.`;
  return `${what} Queued ones can start right away.`;
}

/** Asks which repository an item belongs to that names none of this ILD's by address. */
export default function ConfirmRepository({ workItemId, active, onConfirmed }: Props) {
  const selectId = useId();
  const [question, setQuestion] = useState<RepositoryQuestion | null>(null);
  const [chosenId, setChosenId] = useState<string | null>(null);
  const [confirming, setConfirming] = useState(false);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    if (!active) return;
    let current = true;
    workItemService.getRepositoryQuestion(workItemId).then(
      (read) => {
        if (!current) return;
        setQuestion(read);
        setError(null);
      },
      (failure) => {
        if (current) setError(errorMessage(failure, "Could not read the repositories."));
      },
    );
    return () => {
      current = false;
    };
  }, [workItemId, active]);

  const suggestedId = question?.suggestedRepositoryId ?? "";
  const repositoryId = chosenId ?? suggestedId;
  const address = question?.repositories.find((r) => r.id === repositoryId)?.address;

  const confirm = async () => {
    setConfirming(true);
    setError(null);
    try {
      const { written } = await workItemService.confirmRepository(
        workItemId,
        repositoryId,
        question?.address ?? null,
      );
      if (written === 0)
        setError(
          "Nothing was written: the work item was changed meanwhile, or the WorkItem Server is older than this ILD and must be updated too.",
        );
      await onConfirmed();
    } catch (failure) {
      setError(errorMessage(failure, "The repository could not be confirmed."));
    } finally {
      setConfirming(false);
    }
  };

  return (
    <form
      className="confirm-repository"
      aria-label="Confirm repository"
      onSubmit={(event) => {
        event.preventDefault();
        void confirm();
      }}
    >
      <label htmlFor={selectId}>Which repository does this work item belong to?</label>
      {question && (
        <>
          {question.address && (
            <p>
              This ILD has no repository with its address <code>{question.address}</code>. Your
              choice replaces it.
            </p>
          )}
          <div className="confirm-repository-answer">
            <select
              id={selectId}
              value={repositoryId}
              disabled={confirming}
              onChange={(event) => setChosenId(event.target.value)}
            >
              <option value="" disabled>
                {question.repositories.length > 0
                  ? "Choose a repository"
                  : "This ILD has no repositories"}
              </option>
              {question.repositories.map(({ id, name, address }) => (
                <option key={id} value={id} disabled={!address}>
                  {address
                    ? `${name} (${address})`
                    : `${name} (no address: its clone URL needs a host and a path)`}
                </option>
              ))}
            </select>
            <button
              type="submit"
              className="btn btn-primary"
              disabled={confirming || repositoryId === ""}
            >
              Confirm
            </button>
          </div>
          {address && (
            <p className="confirm-repository-address">
              <code>{address}</code>
            </p>
          )}
          {question.otherIlds && repositoryId !== "" && repositoryId === suggestedId && (
            <p>
              Suggested by the ID the item stores. Check it: another ILD may have made the item.
            </p>
          )}
          <p>{whatElseIsAnswered(question)}</p>
          {question.otherIlds && (
            <p>
              {question.address
                ? "The change counts for the other ILDs too. If its repository is only on another ILD, leave the item alone."
                : "If its repository is not here, leave the item for the ILD that has it."}
            </p>
          )}
          {question.address && (
            <Link className="confirm-repository-settings" to={ROUTES.REPOSITORIES}>
              Add the repository or correct its URL in Settings → Repositories
            </Link>
          )}
        </>
      )}
      {!question && !error && <p>Loading the repositories…</p>}
      {error && (
        <p className="confirm-repository-error" role="alert">
          {error}
        </p>
      )}
    </form>
  );
}
