import { configure } from "@testing-library/react";
import { beforeEach } from "vite-plus/test";
import { resetChatSettingsWrites } from "./services/chatSettingsWrites";
import { seedPreferences } from "./utils/userPreferences";

// The checks run beside other suites on one machine, and a render that takes over a second there is slow, not wrong.
configure({ asyncUtilTimeout: 5000 });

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
// No chat has a settings write left over from an earlier test.
beforeEach(() => {
  seedPreferences();
  resetChatSettingsWrites();
});
