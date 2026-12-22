import { describe, expect, test } from "vite-plus/test";
import type { AiAgent, AiToolDefinition } from "../../../types";
import { makeAgent } from "../../../test-fixtures/aiAgents";
import { resolveToolSelection } from "./toolSelection";

const tool = (key: string): AiToolDefinition => ({
  key,
  label: key,
  description: "",
  defaultEnabled: true,
});

const provider = (
  type: string,
  supportedTools: AiToolDefinition[],
  declared: Partial<AiAgent> = {},
): AiAgent =>
  makeAgent({ id: `${type}-1`, name: type, providerType: type, supportedTools, ...declared });

describe("resolveToolSelection matches saved keys like the backend does", () => {
  test("a saved key in another case ticks the tool under its canonical key", () => {
    expect(
      resolveToolSelection(
        provider("copilot", [tool("ild")], { emptyToolSelectionMeansNone: true }),
        ["ILD"],
      ),
    ).toEqual(["ild"]);
  });

  test("the same key saved twice in different cases is listed once", () => {
    const opencode = provider("opencode", [
      tool("read"),
      tool("write"),
      tool("execute"),
      tool("ild"),
    ]);
    expect(resolveToolSelection(opencode, ["Read", "read", "ILD"])).toEqual(["read", "ild"]);
  });
});
