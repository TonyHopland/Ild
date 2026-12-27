import { describe, expect, test } from "vite-plus/test";
import { errorMessage } from "../errorMessage";

describe("errorMessage", () => {
  test("reads an Error, a string, and the API's plain refusal", () => {
    expect(errorMessage(new Error("broke"), "fallback")).toBe("broke");
    expect(errorMessage("said", "fallback")).toBe("said");
    expect(errorMessage({ status: 400, message: "Pick a loop first." }, "fallback")).toBe(
      "Pick a loop first.",
    );
  });

  test("falls back when there is no message", () => {
    for (const error of [null, undefined, {}, new Error("")])
      expect(errorMessage(error, "fallback")).toBe("fallback");
  });
});
