import { describe, expect, test } from "vite-plus/test";
import { permissionStateLabel } from "../permissions";

describe("permissionStateLabel", () => {
  test("names the two states and calls anything else unknown", () => {
    expect(permissionStateLabel("allow")).toBe("Allow");
    expect(permissionStateLabel("ask")).toBe("Ask");
    expect(permissionStateLabel("deny")).toBe("Unknown");
    expect(permissionStateLabel("")).toBe("Unknown");
  });
});
