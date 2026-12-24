# Contributing to TaskFocus

TaskFocus is maintained rather than actively developed: bug fixes, security and platform updates, and small
improvements.

## Workflow

- Branch from `main` and keep each pull request to one concern.
- `main` is protected. Changes land through a pull request whose check, `PR checks` (GitHub Actions), has passed, and
  pull requests are squash-merged.
- Azure Pipelines builds and tests `main` and deploys its API and web app to production, so `main` must always be
  releasable. Desktop releases are published separately on GitHub Releases.

## Commit messages and pull request titles

Use [Conventional Commits](https://www.conventionalcommits.org/): `type(scope): description`, in the imperative, for
example `fix(api): return 404 for a missing task`. The pull request title becomes the commit on `main`, so it follows
the same format.

**Types:** `feat`, `fix`, `docs`, `style`, `refactor`, `perf`, `test`, `build`, `ci`, `chore`, `revert`.
The scope is optional and names the area: `api`, `web`, `desktop`, `ui-lib`, `db`, `ci` or `deps`.

## Pull request descriptions

Write for a reader who is new to the project. The template has three sections:

- **Summary:** what changes and why.
- **Notes for Reviewers:** decisions, trade-offs and anything easy to miss. Leave it out when there is nothing to add.
- **Test Plan:** what you ran or checked, and what it showed.

## Code comments

Comments say why rather than what: one line by default, and a paragraph only for something the code depends on but
can't show. They don't restate the next line or carry dates or test history; Git and the pull request hold those.

Code comments, `///` XML docs included, are lowercase except for proper nouns, acronyms and identifiers, including at
the start of each sentence. A comment of one sentence or a fragment has no final period (`// the server's copy wins a
tie`); a comment of several sentences punctuates them all, the last included. Documents and the text the app shows its
users keep normal capitalization.

## Building and testing

The API, web app and libraries build with the .NET 10 SDK on any platform; the desktop app targets Windows and
cross-builds elsewhere. `scripts/check.sh` runs each check (`unit`, `integration`, `build-api`, `build-desktop`,
`publish-web`, `web-tests`) the way CI does, and `probe` runs a Python Playwright script; see
[tests/README.md](tests/README.md). The API integration tests need Docker or Podman for a SQL Server container.
