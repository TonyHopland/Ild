import { describe, expect, test } from "vite-plus/test";
import { AnswerDrafts } from "./answerDrafts";

describe("answer drafts", () => {
  test("a second question of the same run starts empty", () => {
    const drafts = new AnswerDrafts();
    drafts.waitsAt("run", "first", "wi");
    drafts.update(drafts.questionOf("run"), { input: "yes" });

    drafts.waitsAt("run", "second", "wi");

    expect(drafts.read("run").input).toBe("");
  });

  test("settling a question after the run has moved on leaves the new one alone", () => {
    const drafts = new AnswerDrafts();
    drafts.waitsAt("run", "first", "wi");
    const sent = drafts.questionOf("run");
    drafts.waitsAt("run", "second", "wi");
    drafts.update(drafts.questionOf("run"), { input: "next" });

    drafts.update(sent, { input: "" });

    expect(drafts.read("run").input).toBe("next");
  });

  const typed = () => {
    const drafts = new AnswerDrafts();
    drafts.waitsAt("run", "first", "wi");
    const question = drafts.questionOf("run");
    drafts.update(question, { input: "yes" });
    return { drafts, question };
  };
  const reported = [{ workItemId: "wi", text: "yes" }];

  test.each([
    [
      "the run is read at another visit",
      (drafts: AnswerDrafts) => drafts.waitsAt("run", "2", "wi"),
    ],
    ["the run no longer waits", (drafts: AnswerDrafts) => drafts.keepWaiting([])],
  ])("text is reported once %s", (_, moveOn) => {
    const { drafts } = typed();
    drafts.keepWaiting(["run"]);
    expect(drafts.movedOn()).toEqual([]);

    moveOn(drafts);

    expect(drafts.movedOn()).toEqual(reported);
  });

  test("text is reported with the ILD that took its item", () => {
    const { drafts } = typed();

    drafts.keepWaiting([], new Map([["wi", "Gaming PC"]]));

    expect(drafts.movedOn()).toEqual([{ ...reported[0], claimedBy: "Gaming PC" }]);
  });

  test("text on its way is reported only if its wait ends with it unsent", () => {
    const { drafts, question } = typed();
    drafts.update(question, { loading: true });
    drafts.keepWaiting([]);
    expect(drafts.movedOn()).toEqual([]);

    drafts.update(question, { loading: false });

    expect(drafts.movedOn()).toEqual(reported);
  });

  test("text that was sent is not reported", () => {
    const { drafts, question } = typed();
    drafts.update(question, { loading: true });
    drafts.keepWaiting([]);

    drafts.update(question, { input: "", loading: false });

    expect(drafts.movedOn()).toEqual([]);
  });
});
