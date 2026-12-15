import { describe, expect, test } from "vite-plus/test";
import { makeRequest } from "../../test-support.requests";
import { requestSubjectOf } from "../requests";

describe("requestSubjectOf", () => {
  test("names a work item by number and title, or the number alone, linking to it", () => {
    const merge = { kind: "merge", workItemId: "wi 1" } as const;
    expect(requestSubjectOf(makeRequest({ ...merge, workItemTitle: "Fix it" }))).toEqual({
      text: "#wi 1 Fix it",
      to: "/taskboard/wi%201",
    });
    expect(requestSubjectOf(makeRequest({ ...merge, workItemTitle: null }))?.text).toBe("#wi 1");
  });

  test("a new item, a variable and a template name themselves, without a link", () => {
    expect(
      requestSubjectOf(makeRequest({ kind: "createWorkItem", payload: { title: "New" } })),
    ).toEqual({ text: "New", to: null });
    expect(
      requestSubjectOf(makeRequest({ kind: "globalVariable", payload: { name: "v" } })),
    ).toEqual({ text: "v", to: null });
    expect(
      requestSubjectOf(makeRequest({ kind: "loopTemplate", details: { templateName: null } }))
        ?.text,
    ).toBe("Template since deleted");
  });

  test("has none without a work item, and not for the item itself when it is known", () => {
    expect(requestSubjectOf(makeRequest({ kind: "prComment", workItemId: null }))).toBeNull();
    expect(requestSubjectOf(makeRequest({ kind: "merge", workItemId: "wi-1" }), true)).toBeNull();
  });
});
