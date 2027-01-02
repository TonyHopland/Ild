// What `explore` checks. Extractors and custom actions run in the page; docs/development.md says how to read a trace.
import { always, next, now, type Formula } from "@antithesishq/bombadil";
import {
  actions,
  extract,
  registerCustomAction,
  weighted,
  type ActionTemplate,
} from "@antithesishq/bombadil/browser";
import { defaultActions } from "@antithesishq/bombadil/browser/defaults";
import { clicks, reload } from "@antithesishq/bombadil/browser/defaults/actions";

export {
  noConsoleErrors,
  noHttpErrorCodes,
  noUncaughtExceptions,
  noUnhandledPromiseRejections,
} from "@antithesishq/bombadil/browser/defaults/properties";

/** The pages explored: the taskboard with its work item dialog, and the loop editor. */
const IN_SCOPE = /^\/(taskboard|loop-editor)(\/|$)/;
/** Controls that start a terminal, a chat or a run, or sign out. */
const FORBIDDEN_NAME = /^(admin|open chat|more|log out|scheduler running|start now|start anyway)/i;
const FORBIDDEN_ID = /^wiv2-tab-(container|preview)$/;

// --- Getting there ---------------------------------------------------------

// The seeded instance's own sign-in. Sign-in pages are not explored.
const signIn = registerCustomAction("signIn", async (_document, window) => {
  const response = await window.fetch("/api/v1/auth/login", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ username: "admin", password: "letmein" }),
  });
  const session = await response.json();
  window.localStorage.setItem("auth_token", session.token);
  window.localStorage.setItem(
    "auth_user",
    JSON.stringify({
      id: session.username,
      username: session.username,
      createdAt: new Date().toISOString(),
      usesEnvironmentPassword: session.usesEnvironmentPassword,
    }),
  );
  window.location.assign("/taskboard");
});

const goToTaskboard = registerCustomAction("goToTaskboard", async (_document, window) => {
  window.location.assign("/taskboard");
});

const signedIn = extract((state) => state.window.localStorage.getItem("auth_token") !== null);
const inScope = extract((state) => IN_SCOPE.test(state.window.location.pathname));

export const signInWhenSignedOut = actions(() => (signedIn.current ? [] : [signIn()]));
export const returnToScope = actions(() =>
  signedIn.current && !inScope.current ? [goToTaskboard()] : [],
);

// A loop in the editor's list and a node on its canvas are plain elements that open when clicked, which no
// default action does to them.
const open = registerCustomAction(
  "open",
  async (document, _window, selector: string, index: number) => {
    document.querySelectorAll<HTMLElement>(selector)[index]?.click();
  },
);

function targetOf(action: ActionTemplate | null) {
  if (typeof action !== "object" || action === null) return null;
  if ("Click" in action) return action.Click.fingerprint;
  if ("DoubleClick" in action) return action.DoubleClick.fingerprint;
  if ("Hover" in action) return action.Hover.fingerprint;
  return null;
}

function allowed(action: ActionTemplate): boolean {
  const target = targetOf(action);
  if (!target) return true;
  if (target.href !== null) {
    const path = target.href.replace(/^https?:\/\/[^/]+/, "");
    if (!IN_SCOPE.test(path)) return false;
  }
  if (target.id !== null && FORBIDDEN_ID.test(target.id)) return false;
  return !FORBIDDEN_NAME.test(target.accessibleName ?? target.textContent ?? "");
}

/** The buttons an edit goes through. Among everything on a page they are rarely picked by chance. */
const EDITING = /^(Edit|Update|Save|Save changes)$/;

const openable = extract((state) =>
  [".loop-list-item", ".react-flow__node"].map((selector) => ({
    selector,
    count: state.document.querySelectorAll(selector).length,
  })),
);
/** A saved edit is on screen, so a reload now tells whether it was kept. */
const showsSaved = extract(
  (state) =>
    state.document.querySelector(".save-success") !== null ||
    (state.document.querySelector("h2.wiv2-title") !== null &&
      state.document.querySelector("#wiv2-title") === null),
);

export const explore = weighted([
  [20, defaultActions.filter(allowed)],
  [4, clicks.filter((action) => EDITING.test(targetOf(action)?.textContent ?? ""))],
  [1, reload.when(() => showsSaved.current)],
  [
    2,
    actions(() =>
      openable.current.flatMap(({ selector, count }) =>
        Array.from({ length: count }, (_, index) => open(selector, index)),
      ),
    ),
  ],
]).when(() => signedIn.current && inScope.current);

// --- Properties ------------------------------------------------------------

const errorBoundary = extract(
  (state) => state.document.querySelector(".route-error pre")?.textContent ?? null,
);
export const errorBoundaryNeverShows = always(() => errorBoundary.current === null);

const sidewaysOverflow = extract((state) => {
  // The app scrolls its pages inside .app-main, not the document.
  for (const page of [state.document.documentElement, state.document.querySelector(".app-main")]) {
    if (page && page.scrollWidth > page.clientWidth) {
      return `${page.scrollWidth}px in ${page.clientWidth}px at ${state.window.location.pathname}`;
    }
  }
  return null;
});
export const pageNeverScrollsSideways = always(() => sidewaysOverflow.current === null);

type Answer = { value: unknown; pending: boolean; failure: string | null };

/**
 * What the API answers at `path`, as of an earlier state, or null before its first answer and after a failed
 * read, which apiReadsSucceed reports. Bombadil holds the page still while it extracts, so a request can only be
 * started here and read later. A new page load starts from null.
 */
function read(window: Window, path: string): any {
  const token = window.localStorage.getItem("auth_token");
  if (!token) return null;
  const page = window as any;
  if (!page.ildAnswers) {
    page.ildAnswers = new Map<string, Answer>();
    page.ildLeaves = 0;
    window.addEventListener("pagehide", () => page.ildLeaves++);
  }
  const answers: Map<string, Answer> = page.ildAnswers;
  const answer = answers.get(path) ?? { value: null, pending: false, failure: null };
  answers.set(path, answer);
  if (!answer.pending) {
    answer.pending = true;
    const leaves = page.ildLeaves;
    const settle = (value: unknown, failure: string | null) => {
      answer.value = value;
      answer.failure = failure;
    };
    window
      .fetch(`/api/v1${path}`, { headers: { Authorization: `Bearer ${token}` } })
      .then(async (response) => {
        if (response.ok) settle(await response.json(), null);
        // A deleted work item.
        else if (response.status === 404 && /^\/workitems\/[^/?]+$/.test(path)) settle(null, null);
        else settle(null, `${response.status} from ${path}`);
      })
      .catch((error) => {
        // Leaving the page cuts the request off.
        if (page.ildLeaves === leaves) settle(null, `${error} from ${path}`);
      })
      .finally(() => (answer.pending = false));
  }
  return answer.value;
}

const failedRead = extract((state) => {
  const answers: Map<string, Answer> | undefined = (state.window as any).ildAnswers;
  return Array.from(answers?.values() ?? []).find((answer) => answer.failure)?.failure ?? null;
});
export const apiReadsSucceed = always(() => failedRead.current === null);

const clickedLabel = extract((state) => {
  const action = state.lastAction;
  if (typeof action !== "object" || action === null || !("Click" in action)) return null;
  return action.Click.fingerprint.textContent ?? action.Click.fingerprint.accessibleName;
});
/** Differs after every load of the page, so that a reload is told apart from a route change. */
const pageLoad = extract((state) => state.window.performance.timeOrigin);

// A saved work item: what the edit form held when Update was pressed is what a later load of the page shows.
const editForm = extract((state) => {
  const id = /^\/taskboard\/([^/]+)/.exec(state.window.location.pathname)?.[1];
  const title = state.document.querySelector<HTMLInputElement>("#wiv2-title");
  const description = state.document.querySelector<HTMLTextAreaElement>("#wiv2-description");
  if (!id || !title || !description) return null;
  return {
    id,
    title: title.value.trim(),
    description: description.value.trim(),
    refused: state.document.querySelector(".wiv2-footer-error") !== null,
  };
});
const shownItem = extract((state) => {
  const id = /^\/taskboard\/([^/]+)/.exec(state.window.location.pathname)?.[1];
  const heading = state.document.querySelector("h2.wiv2-title");
  if (!id || !heading) return null;
  const stored = read(state.window, `/workitems/${id}`);
  return {
    id,
    heading: heading.textContent?.trim() ?? "",
    stored: stored && {
      title: stored.title.trim(),
      description: (stored.description ?? "").replace(/\r\n/g, "\n").trim(),
    },
  };
});

type Edit = NonNullable<typeof editForm.current>;

/**
 * Until the form closes, which it does only for a save that went through. A save that a new page load
 * interrupts was never confirmed.
 */
function untilSaved(edit: Edit, pressedOn: number): Formula {
  return now(() => {
    if (pageLoad.current !== pressedOn) return true;
    const form = editForm.current;
    if (form) {
      if (form.id !== edit.id || form.refused || clickedLabel.current === "Cancel") return true;
      return next(untilSaved(edit, pressedOn));
    }
    if (shownItem.current?.id !== edit.id) return true;
    return untilLoadedAgain(edit, pressedOn);
  });
}

/** Until the item is next seen on a newly loaded page, or saved over. */
function untilLoadedAgain(edit: Edit, savedOn: number): Formula {
  return now(() => {
    const shown = shownItem.current;
    if (pageLoad.current !== savedOn && shown?.id === edit.id && shown.stored) {
      return (
        shown.heading === edit.title &&
        shown.stored.title === edit.title &&
        shown.stored.description === edit.description
      );
    }
    return next(
      now(() => (clickedLabel.current === "Update" ? true : untilLoadedAgain(edit, savedOn))),
    );
  });
}

export const savedWorkItemSurvivesReload = always(
  now(() => {
    const edit = editForm.current;
    if (!edit) return true;
    const pressedOn = pageLoad.current;
    return next(
      now(() => (clickedLabel.current === "Update" ? untilSaved(edit, pressedOn) : true)),
    );
  }),
);

// A saved loop: the same for its name and nodes in the loop editor.
const loopEditor = extract((state) => {
  const id = /^\/loop-editor\/([^/]+)/.exec(state.window.location.pathname)?.[1];
  // A new loop's name is an input, a stored loop's a heading.
  const input = state.document.querySelector<HTMLInputElement>('[aria-label="Template name"]');
  const heading = state.document.querySelector(".loop-editor-header-name");
  const name = (input?.value ?? heading?.textContent ?? "").trim();
  const nodes = Array.from(state.document.querySelectorAll(".react-flow__node"), (node) => {
    // A group's buttons depend on the width of the window, not on the loop.
    const copy = node.cloneNode(true) as Element;
    for (const button of copy.querySelectorAll("button")) button.remove();
    return copy.textContent ?? "";
  });
  return {
    id: id ?? null,
    name,
    nodes: nodes.sort().join(" | "),
    saved: state.document.querySelector(".save-success") !== null,
  };
});

type Loop = NonNullable<typeof loopEditor.current>;

function untilLoopSaved(loop: Loop, confirmedOn: number): Formula {
  return now(() => {
    const editor = loopEditor.current;
    if (pageLoad.current !== confirmedOn || clickedLabel.current === "Cancel") return true;
    // A new loop gets its id, and its address, from the save.
    if (loop.id !== null && editor.id !== loop.id) return true;
    if (editor.saved && editor.id !== null) {
      return untilLoopLoadedAgain({ ...loop, id: editor.id }, confirmedOn);
    }
    return next(untilLoopSaved(loop, confirmedOn));
  });
}

function untilLoopLoadedAgain(loop: Loop, savedOn: number): Formula {
  return now(() => {
    const editor = loopEditor.current;
    if (pageLoad.current !== savedOn && editor.id === loop.id && editor.nodes !== "") {
      return editor.name === loop.name && editor.nodes === loop.nodes;
    }
    return next(
      now(() =>
        clickedLabel.current === "Save changes" ? true : untilLoopLoadedAgain(loop, savedOn),
      ),
    );
  });
}

export const savedLoopSurvivesReload = always(
  now(() => {
    const loop = loopEditor.current;
    // While an earlier save's "Saved!" still shows, it cannot tell whether this one went through.
    if (loop.name === "" || loop.saved) return true;
    const confirmedOn = pageLoad.current;
    return next(
      now(() =>
        clickedLabel.current === "Save changes" ? untilLoopSaved(loop, confirmedOn) : true,
      ),
    );
  }),
);

// The board: each card is where the API has its item and reads as the API does, and an unfiltered, unfolded
// column misses none. Null while no board is shown.
const boardMismatches = extract((state) => {
  const board = state.document.querySelector(".taskboard");
  const search = state.document.querySelector<HTMLInputElement>(".work-item-filter-search");
  if (!board || !search) return null;
  const filtered =
    search.value !== "" || state.document.querySelector(".work-item-filter-clear") !== null;
  const items: { id: string; title: string; status: string }[] | null = read(
    state.window,
    "/workitems?take=500",
  );
  if (!items) return null;
  const columnOf = (status: string) => (status === "Ready" ? "WorkQueue" : status);
  const byId = new Map(items.map((item) => [item.id, item]));
  const mismatches: string[] = [];
  for (const column of board.querySelectorAll(".taskboard-column[data-status]")) {
    const status = column.getAttribute("data-status");
    const body = column.querySelector(".taskboard-column-body");
    if (!body) continue;
    const shown = new Set<string>();
    for (const card of body.querySelectorAll("[data-work-item-id]")) {
      const id = card.getAttribute("data-work-item-id")!;
      shown.add(id);
      const item = byId.get(id);
      const title = card.querySelector(".work-item-title")?.textContent ?? "";
      if (!item) mismatches.push(`#${id} is on the board and not in the API`);
      else if (columnOf(item.status) !== status)
        mismatches.push(`#${id} is in ${status}, the API has ${item.status}`);
      else if (title !== item.title) mismatches.push(`#${id} shows an old title`);
    }
    // A column shows a page at a time.
    const inColumn = items.filter((item) => columnOf(item.status) === status);
    if (filtered || inColumn.length > 20) continue;
    for (const item of inColumn) {
      if (!shown.has(item.id)) mismatches.push(`#${item.id} is missing from ${status}`);
    }
  }
  return mismatches;
});
const clock = extract(
  (state) => state.window.performance.timeOrigin + state.window.performance.now(),
);

/** How long a card may lag behind the API: a live update and the read that follows it. */
const SETTLE_MS = 2000;

/** Leaving the board ends the wait: what is not shown cannot be compared. */
function boardSettles(since: number): Formula {
  return now(() => {
    if (!boardMismatches.current?.length) return true;
    if (clock.current - since > SETTLE_MS) return false;
    return next(boardSettles(since));
  });
}

export const boardAgreesWithApi = always(
  now(() => (boardMismatches.current?.length ? boardSettles(clock.current) : true)),
);
