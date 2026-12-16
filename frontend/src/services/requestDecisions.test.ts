// @vitest-environment jsdom
import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { requestService } from "./requests";
import { onRequestDecided } from "./requestDecisions";
import { reply, stubFetch } from "../test-support";

describe("a decision made in this window", () => {
  afterEach(() => vi.unstubAllGlobals());

  test("is announced once the server has taken it, and not when it was refused", async () => {
    const decided: string[] = [];
    const stop = onRequestDecided((id) => decided.push(id));
    stubFetch((call) =>
      call.path.endsWith("/refused/reject")
        ? reply(409, { error: "Already decided." })
        : reply(200, { id: "r", state: "approved" }),
    );

    await requestService.approve("taken");
    await requestService.reject("refused").catch(() => undefined);
    await requestService.reject("rejected", "No.");
    stop();

    expect(decided).toEqual(["taken", "rejected"]);
  });
});
