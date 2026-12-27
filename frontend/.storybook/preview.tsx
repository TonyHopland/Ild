import type { Decorator, Preview } from "@storybook/react-vite";
import { MemoryRouter } from "react-router";
import { configure, spyOn } from "storybook/test";
import { AuthContext } from "../src/hooks/useAuth";
import { AppProviders } from "../src/AppProviders";
import { chatService, workItemService } from "../src/services/auth";
import { requestService } from "../src/services/requests";
import type { AuthState } from "../src/types";
import limits from "../test-limits.json";
// The same order as main.tsx: tokens first, then what reads them.
import "../src/tokens.css";
import "../src/index.css";
import "../src/components/shared.css";
import "../src/App.css";

configure({ asyncUtilTimeout: limits.waitTimeoutMs });

const signedIn: AuthState = {
  user: { id: "u-1", username: "story-user", createdAt: "2026-01-01T00:00:00Z" },
  token: "story-token",
  isAuthenticated: true,
  isLoading: false,
  login: () => Promise.resolve(),
  logout: () => Promise.resolve(),
};

/** What App.tsx wraps its pages in: a router, the signed-in user, the work-item hub and the chat inbox. */
const withAppProviders: Decorator = (Story) => (
  <MemoryRouter>
    <AuthContext.Provider value={signedIn}>
      <AppProviders>
        <Story />
      </AppProviders>
    </AuthContext.Provider>
  </MemoryRouter>
);

const preview: Preview = {
  decorators: [withAppProviders],
  // Services are stubbed per story with `spyOn` in its `beforeEach`, as the jsdom tests do with
  // `vi.spyOn`; the spies are restored after each story. The inbox reads the chat list on mount,
  // and what waits for a person is read in its short form; both start out empty here rather than asking a server that is not there.
  beforeEach: () => {
    spyOn(chatService, "listHistory").mockResolvedValue([]);
    spyOn(requestService, "listPendingBrief").mockResolvedValue([]);
    spyOn(workItemService, "getEveryInStatusBrief").mockResolvedValue([]);
  },
  parameters: {
    layout: "padded",
  },
};

export default preview;
