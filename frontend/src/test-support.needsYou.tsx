import type { ReactNode } from "react";
import { NeedsYouProvider } from "./hooks/useNeedsYou";
import { WorkItemHubProvider } from "./hooks/useWorkItemHub";

/** The work-item hub with what waits for a person read once above it, for a test that renders the header, the tab bar or the Needs you page. */
export function NeedsYouProviders({ children }: { children: ReactNode }) {
  return (
    <WorkItemHubProvider>
      <NeedsYouProvider>{children}</NeedsYouProvider>
    </WorkItemHubProvider>
  );
}
