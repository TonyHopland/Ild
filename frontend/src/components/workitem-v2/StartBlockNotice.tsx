import { Link } from "react-router";
import type { StartBlock } from "../../types";
import { ROUTES } from "../../utils/constants";

/** Why this ILD cannot start the item, and the page where that is put right. */
export default function StartBlockNotice({ block }: { block: StartBlock }) {
  const page = pageFor(block);
  return (
    <div className="wiv2-start-block">
      <p>{block.reason}</p>
      {page && <Link to={page.to}>{page.label}</Link>}
    </div>
  );
}

function pageFor({ kind, name }: StartBlock): { to: string; label: string } | null {
  const repositories = { to: ROUTES.REPOSITORIES, label: "Open Repositories" };
  const loops = { to: ROUTES.LOOP_EDITOR, label: "Open the Loop Editor" };
  const agents = { to: ROUTES.AI_PROVIDERS, label: "Open AI Providers" };
  switch (kind) {
    case "missingRepository":
    case "severalRepositoriesMatch":
      return repositories;
    case "missingLoop":
      return loops;
    case "severalLoopsMatch":
      return name ? loops : null;
    case "missingAgent":
      return name ? agents : null;
    case "severalAgentsMatch":
      return agents;
    default:
      return null;
  }
}
