# Contributing to ILD

Thanks for your interest in improving ILD. This guide covers how to get set up, the
checks your change must pass, and the conventions the project follows.

## Getting started

ILD runs as a split architecture (ILD API + WorkItem Server + PostgreSQL). Run the
database and WorkItem Server from compose and the app and frontend from the host, as
**[docs/development.md](docs/development.md)** describes. How the pieces fit together
is in **[docs/architecture.md](docs/architecture.md)**.

## Validation — run before opening a PR

Your change must pass the same checks CI runs ([.github/workflows/ci.yml](.github/workflows/ci.yml)):

```bash
# Backend
dotnet build ILD.sln --configuration Release
dotnet test --project ILD.Tests/ILD.Tests.csproj

# Frontend
cd frontend
vp check          # format + lint + type-check; a lint warning fails it
vp test --run     # one-shot test run
vp run e2e        # end-to-end tests of the built app in a browser
vp run build-storybook
```

New behaviour should come with tests. The suite covers loop execution, recovery,
polling, repository management, auth, provider adapters, secret handling, metrics, schema
validation, and frontend page/component behaviour.

## Database migrations

Migrations are scaffolded from model changes, which `MigrationRuleTests` checks. See
[docs/development.md](docs/development.md#database-migrations), review the generated
migration and commit it alongside the model change.

## Pull requests

- Branch off `main` and open a PR against `main`; keep PRs focused.
- Make sure all checks above pass locally.
- Update the relevant docs under `docs/` when you change behaviour or configuration.
- When a user would notice the change, add one bold sentence under the `[Unreleased]`
  section of [CHANGELOG.md](CHANGELOG.md) (the project follows [Keep a Changelog](https://keepachangelog.com) and
  [Semantic Versioning](https://semver.org)).
- Match the style and idioms of the surrounding code.

## Reporting bugs and proposing features

Open a GitHub issue with enough context to reproduce or understand the request. For
**security issues, do not open a public issue** — follow [SECURITY.md](SECURITY.md).

## Code of Conduct

This project has a [Code of Conduct](CODE_OF_CONDUCT.md). By participating you agree to
uphold it.

## License

By contributing, you agree that your contributions are licensed under the project's
[MIT License](LICENSE).
