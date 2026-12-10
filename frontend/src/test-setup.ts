import { beforeEach, vi } from "vite-plus/test";
import { loopRunService } from "./services/auth";
import { seedPreferences } from "./utils/userPreferences";

// Global test setup. Runs once per test file before any tests.
//
// React Flow (@xyflow/react) instantiates ResizeObserver asynchronously, which
// jsdom does not provide. Define a permanent polyfill on globalThis so it is
// always available — including across `vi.unstubAllGlobals()` calls and stray
// async callbacks that fire between tests. Defining it per-test in beforeEach
// caused intermittent "ResizeObserver is not defined" failures in CI.
class ResizeObserverStub {
  private callback: ResizeObserverCallback | null = null;
  constructor(callback: ResizeObserverCallback) {
    this.callback = callback;
  }
  observe() {
    if (this.callback) {
      this.callback([], this as unknown as ResizeObserver);
    }
  }
  unobserve() {}
  disconnect() {}
}

globalThis.ResizeObserver = ResizeObserverStub as unknown as typeof ResizeObserver;

// Every test starts signed in with no preferences set: each setting at its
// default, and nothing sent to the server. A test that needs a choice seeds it.
// A run panel or an approval reads the run's checks; with no server a real read fails and shows its failure
// message, which can match what a test looks for (or not) depending on timing. A test about checks spies its own.
beforeEach(() => {
  seedPreferences();
  vi.spyOn(loopRunService, "getChecks").mockResolvedValue({
    executions: [],
    requests: [],
    currentError: null,
    warnings: [],
    definitionWarnings: [],
  });
});
