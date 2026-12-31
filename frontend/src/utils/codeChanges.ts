import { DiffRow, parseUnifiedDiff } from "./unifiedDiff";

/** What a diff changed, placed on the lines of the file as it is shown. */
export interface CodeChanges {
  /** Numbers of the added and changed lines. */
  added: ReadonlySet<number>;
  /**
   * The line each run of removed-only lines stood before; one past the last
   * line when the file's end was removed.
   */
  removed: ReadonlySet<number>;
  /** The diff's lines are not the shown file's lines, so nothing is marked. */
  outdated: boolean;
}

const UNCHANGED: CodeChanges = { added: new Set(), removed: new Set(), outdated: false };
const OUTDATED: CodeChanges = { ...UNCHANGED, outdated: true };

/** A hunk header's first new-side line and how many it has; git leaves a count of 1 out. */
const NEW_SIDE = /\+(\d+)(?:,(\d+))?/;

const withoutCr = (line: string) => line.replace(/\r$/, "");

/**
 * Place a unified diff's changes on `content`. A diff of a range that ends at a
 * commit numbers its lines as of that commit, so every line it has on its new
 * side must match the content before any of them is believed.
 */
export function codeChanges(content: string, diff: string | null): CodeChanges {
  if (!diff) return UNCHANGED;
  // A change of file type, such as a symlink made a regular file, is two patches: the old
  // file's removal, then the shown file. Content lines carry a marker, so none starts this way.
  const rows = parseUnifiedDiff(diff.slice(diff.lastIndexOf("\ndiff --git ") + 1));
  const firstHunk = rows.findIndex((row) => row.kind === "hunk");
  if (firstHunk < 0) return UNCHANGED;
  const hunks = rows.slice(firstHunk);
  const lines = content.replace(/\n$/, "").split("\n");

  const newSide = hunks.filter((row) => row.newLine !== undefined);
  const matches =
    newSide.length === 0
      ? content === ""
      : newSide.every((row) => {
          const line = lines[row.newLine! - 1];
          return line !== undefined && withoutCr(line) === withoutCr(row.text.slice(1));
        });
  if (!matches) return OUTDATED;

  const added = new Set<number>();
  const removed = new Set<number>();
  // The run of changed rows being walked, and the new line that follows the last one seen.
  let run: DiffRow["kind"][] = [];
  let next = 1;
  const endRun = (before: number) => {
    if (run.length > 0 && !run.includes("add")) removed.add(before);
    run = [];
  };
  for (const row of hunks) {
    // "\ No newline at end of file" sits inside a run without ending it.
    if (row.text.startsWith("\\")) continue;
    if (row.kind === "add" || row.kind === "del") {
      run.push(row.kind);
    } else {
      endRun(row.newLine ?? next);
      if (row.kind === "hunk") {
        // With no new-side line of its own, a header names the line before the removal.
        const [, start, count] = NEW_SIDE.exec(row.text) ?? [];
        next = Number(start) + (count === "0" ? 1 : 0);
      }
    }
    if (row.newLine !== undefined) {
      if (row.kind === "add") added.add(row.newLine);
      next = row.newLine + 1;
    }
  }
  endRun(next);
  return { added, removed, outdated: false };
}
