import { useEffect, useState } from "react";
import { workItemService } from "../services/auth";

export const NO_ISSUE_PROVIDER_HINT =
  "ILD has no provider for this address, so agents cannot read or comment on it through ILD.";

/**
 * What to say about an issue address: `error` when saving it would be refused, `uncovered` when no provider covers it.
 * A typed address is checked once typing pauses; the one the item is already `linked` to only for its provider.
 * The answer is advice, so a failed lookup says nothing.
 */
export function useIssueUrlCheck(
  url: string,
  repositoryId: string | null | undefined,
  linked: boolean,
) {
  const [answer, setAnswer] = useState<{ url: string; error: string | null; covered: boolean }>();
  const address = url.trim();

  useEffect(() => {
    setAnswer(undefined);
    if (!address) return;
    let cancelled = false;
    const timer = setTimeout(
      () => {
        workItemService
          .checkIssueUrl(address, repositoryId, linked)
          .then((result) => {
            if (!cancelled) setAnswer({ url: address, ...result });
          })
          .catch(() => {});
      },
      linked ? 0 : 400,
    );
    return () => {
      cancelled = true;
      clearTimeout(timer);
    };
  }, [address, repositoryId, linked]);

  const current = answer?.url === address ? answer : undefined;
  return { error: current?.error ?? null, uncovered: current?.covered === false };
}
