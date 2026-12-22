import { describe, expect, test } from "vite-plus/test";
import { withoutTag } from "../loopTags";

describe("withoutTag", () => {
  test("takes the tag out whatever its case", () => {
    expect(withoutTag("frontend, developer,urgent", "Developer")).toBe("frontend, urgent");
  });

  test("leaves the field as typed when it does not hold the tag", () => {
    expect(withoutTag("frontend,urgent, ", "Developer")).toBe("frontend,urgent, ");
    expect(withoutTag("frontend,", "")).toBe("frontend,");
  });
});
