# ADR-0060: A check's preview is self-contained

A check can say that it needs the app running (`preview` in `ild.config.json`), and ILD starts a throwaway copy of a preview profile for it. A preview profile may rely on the repository's preview `.env`, which each person types into their own ILD. A committed check that did so would work for whoever set theirs up and fail for everyone else, and since the `.env` wins over the profile's own values, a connection string in it would point a test that changes data at a database people use.

## Decision

- **Only a profile with `selfContained: true` can be a check's preview.** Such a profile never gets the `.env` or the data of "Keep preview data between runs", whoever starts it, and its state and volumes are empty at every full start. It brings what it needs, its database included. A check that names any other profile is a config error on every ILD.
- **The copy is apart from the worktree's preview.** It has its own checkout of the exact tree the result is stored for, its own ports, state and logs, and is not the repository's one running preview. So its install cannot break that preview or another check's build, and a test cannot change the data a person is looking at.
- **Reusing the running preview was rejected.** Nothing starts it or waits for it, its ports vary, it may run older code than the tree, and a test would change its data.

## Consequences

- A copy builds from scratch each time, without ignored files such as `node_modules`.
- Settings give a check's preview nothing but the package feed credentials.
