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
  const repositories = <Link to={ROUTES.REPOSITORIES}>Repositories page</Link>;
  switch (block.kind) {
    case "missingRepository":
      return (
        <p className="wiv2-start-block">
          Add {address ? <code>{address}</code> : "the repository"} in{" "}
          <Link to={ROUTES.REPOSITORIES}>Settings</Link>, or, if it is there under another address,
          add this one to its other addresses. Or let another ILD that has it take the item.
        </p>
      );
    case "noRepositoryAddress":
      return (
        <p className="wiv2-start-block">
          Fill in the repository addresses on the {repositories}, or edit the item and choose its
          repository.
        </p>
      );
    case "severalRepositoriesMatch":
      return (
        <p className="wiv2-start-block">
          Remove the duplicate on the {repositories}, so that only one repository has the address{" "}
          {address ? <code>{address}</code> : "the item names"}.
        </p>
      );
    default:
      return null;
  }
}
