import { ChatInboxProvider } from "./components/ChatInbox";
import { WorkItemHubProvider } from "./hooks/useWorkItemHub";

/** What every signed-in page sits in. The chat inbox hears requests over the work-item hub, so it sits inside it. */
export function AppProviders({ children }: { children: React.ReactNode }) {
  return (
    <WorkItemHubProvider>
      <ChatInboxProvider>{children}</ChatInboxProvider>
    </WorkItemHubProvider>
  );
}
