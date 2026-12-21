import { Navigate, Route } from "react-router";
import { ROUTES } from "./constants";

/** Global Variables used to be a page of its own; old bookmarks land on its Settings section. */
export const globalVariablesRedirect = (
  <Route path="/global-variables" element={<Navigate to={ROUTES.GLOBAL_VARIABLES} replace />} />
);

/** Repositories and AI Providers used to be pages of their own; old links land on their Settings sections. */
export const adminPageRedirects = [
  ["/repositories", ROUTES.REPOSITORIES],
  ["/remote-providers", ROUTES.REPOSITORIES],
  ["/ai-providers", ROUTES.AI_PROVIDERS],
].map(([from, to]) => <Route key={from} path={from} element={<Navigate to={to} replace />} />);
