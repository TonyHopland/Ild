import { describe, expect, test } from "vite-plus/test";
import { AnswerDrafts } from "./answerDrafts";

describe("answer drafts", () => {
  test("a second question of the same run starts empty", () => {
    const drafts = new AnswerDrafts();
    drafts.waitsAt("run", "first");
    drafts.update(drafts.questionOf("run"), { input: "yes" });

    drafts.waitsAt("run", "second");

    expect(drafts.read("run").input).toBe("");
  });

  test("settling a question after the run has moved on leaves the new one alone", () => {
    const drafts = new AnswerDrafts();
    drafts.waitsAt("run", "first");
    const sent = drafts.questionOf("run");
    drafts.waitsAt("run", "second");
    drafts.update(drafts.questionOf("run"), { input: "next" });

    drafts.update(sent, { input: "" });

    expect(drafts.read("run").input).toBe("next");
  });
});
