import { describe, expect, test } from "vite-plus/test";
import { codeChanges } from "./codeChanges";

const marks = (content: string, diff: string | null) => {
  const { added, removed, outdated } = codeChanges(content, diff);
  return { added: [...added], removed: [...removed], outdated };
};

const patch = (...hunks: string[]) =>
  ["diff --git a/a b/a", "--- a/a", "+++ b/a", ...hunks, ""].join("\n");

const none = { added: [], removed: [], outdated: false };

describe("codeChanges", () => {
  test("marks added and changed lines", () => {
    const diff = patch("@@ -1,3 +1,4 @@", " one", "-2", "+two", " three", "+four");
    expect(marks("one\ntwo\nthree\nfour\n", diff)).toEqual({ ...none, added: [2, 4] });
  });

  test("places removed lines before the line that follows them", () => {
    const diff = patch("@@ -1,3 +1,2 @@", " one", "-gone", " two");
    expect(marks("one\ntwo\n", diff)).toEqual({ ...none, removed: [2] });
  });

  test("places lines removed from the end after the last line", () => {
    const diff = patch("@@ -1,2 +1 @@", " one", "-gone", "\\ No newline at end of file");
    expect(marks("one\n", diff)).toEqual({ ...none, removed: [2] });
  });

  test("marks an emptied file, which has no line left to match", () => {
    const diff = patch("@@ -1,2 +0,0 @@", "-one", "-two");
    expect(marks("", diff)).toEqual({ ...none, removed: [1] });
    expect(marks("back again", diff)).toEqual({ ...none, outdated: true });
  });

  test("keeps a changed last line without a newline a change, not a removal", () => {
    const diff = patch(
      "@@ -1 +1 @@",
      "-old",
      "\\ No newline at end of file",
      "+new",
      "\\ No newline at end of file",
    );
    expect(marks("new", diff)).toEqual({ ...none, added: [1] });
  });

  test.each([
    ["a line differs", "one\nother\n"],
    ["a line is missing", "one\n"],
  ])("marks nothing when %s", (_, content) => {
    const diff = patch("@@ -1 +1,2 @@", " one", "+two");
    expect(marks(content, diff)).toEqual({ ...none, outdated: true });
  });

  test("ignores a carriage return on either side", () => {
    const diff = patch("@@ -1 +1,2 @@", " one\r", "+two\r");
    expect(marks("one\r\ntwo\r\n", diff)).toEqual({ ...none, added: [2] });
    expect(marks("one\ntwo\n", diff)).toEqual({ ...none, added: [2] });
  });

  test.each([null, "diff --git a/a b/a\nold mode 100644\nnew mode 100755\n"])(
    "has nothing to say about a diff without hunks (%s)",
    (diff) => {
      expect(marks("one", diff)).toEqual(none);
    },
  );
});
