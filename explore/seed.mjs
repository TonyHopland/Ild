// usage: node seed.mjs <api url>
// Fills a new `seeded` preview through the HTTP API, with nothing that can start an agent or reach a remote.

const api = `${process.argv[2]}/api/v1`;
let token;

async function send(method, path, body) {
  const response = await fetch(`${api}${path}`, {
    method,
    headers: {
      "Content-Type": "application/json",
      ...(token ? { Authorization: `Bearer ${token}` } : {}),
    },
    body: body ? JSON.stringify(body) : undefined,
  });
  const text = await response.text();
  if (!response.ok) throw new Error(`${method} ${path} answered ${response.status}: ${text}`);
  return text ? JSON.parse(text) : undefined;
}

({ token } = await send("POST", "/auth/login", { username: "admin", password: "letmein" }));

// First, so that nothing queued below is ever started.
await send("PUT", "/settings/scheduler.isPaused", { value: "true" });
await send("POST", "/setup/dismiss");

const remote = await send("POST", "/remoteproviders", {
  name: "Example Forgejo",
  type: "Forgejo",
  baseUrl: "https://git.example.com",
});
const repository = await send("POST", "/repositories", {
  name: "example-app",
  cloneUrl: "https://git.example.com/example/example-app.git",
  defaultBranch: "main",
  remoteProviderId: remote.id,
});

// A person's step between Start and Cleanup: something to edit, and nothing that runs a command or an agent.
// Their names differ from those of the loops ILD ships with.
for (const name of ["Implement", "Proofread", "Investigate"]) {
  await send("POST", "/looptemplates", {
    name,
    description: `The ${name.toLowerCase()} loop of the seeded instance.`,
    recoveryPolicy: "AutoResume",
    nodes: [
      {
        id: "start",
        type: "Start",
        label: "Start",
        config: { createWorktree: false, runInstall: false, __pos: { x: 0, y: 0 } },
      },
      {
        id: "human",
        type: "Human",
        label: `${name} by hand`,
        config: { prompt: "{{Node.Input}}", __pos: { x: 300, y: 0 } },
      },
      { id: "cleanup", type: "Cleanup", label: "Cleanup", config: { __pos: { x: 600, y: 0 } } },
    ],
    edges: [
      { id: "e1", sourceNodeId: "start", targetNodeId: "human", edgeType: "OnSuccess" },
      { id: "e2", sourceNodeId: "human", targetNodeId: "cleanup", edgeType: "OnSuccess" },
    ],
  });
}

async function workItem(title, { description = "", tags = [], status, dependsOn = [] } = {}) {
  const { id } = await send("POST", "/workitems", {
    title,
    description,
    tags,
    repositoryId: repository.id,
  });
  for (const dependencyId of dependsOn) {
    await send("POST", `/workitems/${id}/dependencies`, { dependencyId });
  }
  if (status) await send("POST", `/workitems/${id}/transition`, { targetStatus: status });
  return id;
}

const schema = await workItem("Design the export format", {
  description:
    "Decide which fields an export holds.\n\n- [ ] names\n- [ ] dates\n\n`export.json` is the file.",
  tags: ["Implement", "design"],
});
await workItem("Add a dark theme to the settings page", { tags: ["ui"] });
await workItem(
  "A very long title that goes on and on to show how a card, a dialog header and a list row cope with text that does not fit on one line or even on two",
  { tags: ["ui", "a-rather-long-tag-name-without-any-place-to-break-it-anywhere", "follow-up"] },
);
await workItem(
  "Rename ThisIdentifierIsMuchTooLongToBreakAnywhereAndKeepsGoingUntilItOverflowsSomething_v2",
  {
    description: "See https://example.com/a/very/long/path/that/does/not/break/" + "x".repeat(120),
  },
);
// Queued, and waiting on the design above.
const writer = await workItem("Write the exporter", {
  tags: ["Implement"],
  dependsOn: [schema],
  status: "WorkQueue",
});
await workItem("Offer the export as a download", {
  tags: ["Proofread", "ui"],
  dependsOn: [writer],
  status: "WorkQueue",
});
// Queued with nothing to wait for: Ready, and held by the paused scheduler.
await workItem("Find out why the build is slow", { tags: ["Investigate"], status: "WorkQueue" });
await workItem("Set up the repository", { tags: ["Implement"], status: "Done" });
await workItem("Write the first page of the manual", { tags: ["docs"], status: "Done" });

console.log("Seeded: 1 repository, 3 loops, 9 work items.");
