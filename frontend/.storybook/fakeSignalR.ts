// Stands in for src/hooks/useSignalR in stories (see main.ts): a hub that is connected, hears
// nothing and accepts every invoke.
import type { SignalRConnection } from "../src/hooks/useSignalR";

const connection: SignalRConnection = {
  connectionState: "connected",
  on: () => {},
  off: () => {},
  invoke: () => Promise.resolve(),
};

export function useSignalR(): SignalRConnection {
  return connection;
}
