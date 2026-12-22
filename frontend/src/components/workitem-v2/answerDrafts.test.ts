import { describe, expect, test } from "vite-plus/test";
import { AnswerDrafts } from "./answerDrafts";

describe("answer drafts", () => {
  test("a second question of the same run starts empty", () => {
    const drafts = new AnswerDrafts();
    drafts.waitsAt("run", "first");
    drafts.write("run", "yes");

    drafts.waitsAt("run", "second");

    expect(drafts.read("run")).toBe("");
  });

  test("what was typed before the run was read belongs to its question", () => {
    const drafts = new AnswerDrafts();
    drafts.write("run", "early");

    drafts.waitsAt("run", "first");

    expect(drafts.read("run")).toBe("early");
  });

  test("dropping after the run has moved on leaves the new question's draft", () => {
    const drafts = new AnswerDrafts();
    drafts.waitsAt("run", "first");
    drafts.write("run", "sent");
    const drop = drafts.dropper("run");
    drafts.waitsAt("run", "second");
    drafts.write("run", "next");

    drop();

    expect(drafts.read("run")).toBe("next");
  });
});
