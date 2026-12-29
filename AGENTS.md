# Working in this repository

Rules a machine can check are checks: the compiler, lint, `ILD.Tests/RepositoryRules` and
`frontend/src/repositoryRules.test.ts`. They say what to do when they fail. This file holds only what they cannot tell you.
How to run, test and preview each part is in [docs/development.md](docs/development.md).

- **Comments.** Code is the explanation. No comment that narrates what a change does or why; prefer a better name. Comment
  only a non-obvious invariant or a workaround.
- **UI.** A fix for a bug visible in the UI adds a test in `frontend/e2e` that fails without the fix; jsdom cannot see layout
  or overflow. A new or changed component gets a story per state that matters.
- **Tests.** Add one only when it can fail for a reason no other test would, at the cheapest level that proves it.
  Keep tests light: share a test host per class, use the smallest data that proves the point, and a fake clock, not waits.
- **Permissions.** Only a person sets them; no agent route or tool writes them.
- **Docs.** A change to what a user sees or sets updates its documentation in the same pull request.
- **Changelog.** One bold sentence of what a user notices, about 100 characters. No entry when a user would notice nothing.
- **Work item data.** The WorkItem Server's API must fit GitHub Issues and Azure DevOps. A fact about an item that is Ild's own
  goes in its versioned Ild block; a fact about a run, chat or request stays on the ILD instance.
- **Names.** Never name the deployment you run in or were told about (hosts, IP addresses, accounts), in tests and docs too.
  Use `example.com`, `*.example`, `*.test`.
- **SQLite** exists only in the tests. When a query fails there, fix the test side; production code is written for PostgreSQL.
  Moving the tests to PostgreSQL was considered and rejected, as runs have no Docker; do not propose it.
