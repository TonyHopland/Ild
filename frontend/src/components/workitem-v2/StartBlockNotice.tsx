import type { ReactNode } from "react";
import { Link } from "react-router";
import type { StartBlock } from "../../types";
import { ROUTES } from "../../utils/constants";

interface Props {
  block: StartBlock;
  /** The address the item names its repository by. */
  address: string | null;
}

/** What to do about an item this ILD cannot start. */
export default function StartBlockNotice({ block, address }: Props) {
  const advice = adviceFor(block, address);
  return advice && <p className="wiv2-start-block">{advice}</p>;
}

function adviceFor({ kind, name }: StartBlock, address: string | null): ReactNode {
  const repositories = <Link to={ROUTES.REPOSITORIES}>Repositories page</Link>;
  const loops = <Link to={ROUTES.LOOP_EDITOR}>Loop Editor</Link>;
  const agents = <Link to={ROUTES.AI_PROVIDERS}>AI Providers page</Link>;
  const named = name ? <code>{name}</code> : "that name";
  switch (kind) {
    case "missingRepository":
      return (
        <>
          Add {address ? <code>{address}</code> : "the repository"} in{" "}
          <Link to={ROUTES.REPOSITORIES}>Settings</Link>, or, if it is there under another address,
          add this one to its other addresses. Or let another ILD that has it take the item.
        </>
      );
    case "noRepositoryAddress":
      return (
        <>
          Use “Fill in missing details” on the {repositories}, or edit the item and choose its
          repository.
        </>
      );
    case "severalRepositoriesMatch":
      return (
        <>
          Remove the duplicate on the {repositories}, so that only one repository has the address{" "}
          {address ? <code>{address}</code> : "the item names"}.
        </>
      );
    case "noRepositorySet":
      return "Edit the item and choose its repository.";
    case "missingLoop":
      return (
        <>
          Create or unarchive a loop named {named} in the {loops}, or edit the item and pick another
          loop. Or let another ILD that has it take the item.
        </>
      );
    case "noLoopSet":
      return (
        <>
          Edit the item and pick its loop. To do this for many items at once, use “Fill in missing
          details” on the {repositories}.
        </>
      );
    case "severalLoopsMatch":
      return name ? (
        <>
          Rename or archive a loop in the {loops}, so that only one is named {named}.
        </>
      ) : (
        "The item's tags name more than one loop. Edit the item, pick one loop and remove the tags of the others."
      );
    case "missingAgent":
      return (
        <>
          Add an AI agent named {named} on the {agents}, or edit the item and pick another agent. Or
          let another ILD that has it take the item.
        </>
      );
    case "severalAgentsMatch":
      return (
        <>
          Rename an AI agent on the {agents}, so that only one is named {named}.
        </>
      );
    default:
      return null;
  }
}
