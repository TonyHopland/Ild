import { ChatInboxProvider } from "./components/ChatInbox";
import { NeedsYouProvider } from "./hooks/useNeedsYou";
import { WorkItemHubProvider } from "./hooks/useWorkItemHub";

/**
 * What every signed-in page sits in. The chat inbox and what waits for a person hear the board over the
 * work-item hub, so they sit inside it.
 */
export function AppProviders({ children }: { children: React.ReactNode }) {
  return (
    <WorkItemHubProvider>
      <NeedsYouProvider>
        <ChatInboxProvider>{children}</ChatInboxProvider>
      </NeedsYouProvider>
    </WorkItemHubProvider>
  );
}
