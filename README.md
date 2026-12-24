# TaskFocus

A task manager for the web and Windows, based on Getting Things Done. Every task can belong to a project (what it's
for) and a context (where or how you'd do it), and Today shows what is due or starred. The web and Windows apps work on
the same account and keep each other up to date.

**[Try the demo](https://taskfocus.andrewcreekmore.dev)** ·
[Download for Windows](https://github.com/andrewRCr/TaskFocus/releases/latest) ·
[Portfolio page](https://andrewcreekmore.dev/projects/software/taskfocus)

The demo takes one click and no sign-up, and provides sample tasks to change; they are deleted after a day.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/today-dark.png">
  <img src="docs/images/today-light.png" width="100%" alt="The Today view in the TaskFocus web app, with the menu open">
</picture>

## What it does

- **Five views:** Inbox, Today, Projects, Contexts and Completed. Drag open tasks into order, list by list.
- **Edits show at once** and save in the background. Changes from other devices come in by themselves.
- **Completed tasks clean up after themselves:** you choose when they're hidden and when deleted.
- **Works on a phone too,** and the web app follows your device's light or dark setting.
- **Full accounts,** with a confirmed email address, password reset and change of address.
- **A private demo:** every visitor gets an account of their own
  ([#65](https://github.com/andrewRCr/TaskFocus/pull/65)).

## How it's built

```mermaid
flowchart TB
    web["Web app<br>Blazor WebAssembly, MudBlazor"] --> lib
    win["Windows app<br>WPF, Caliburn.Micro"] --> lib
    lib["Shared client library<br>tasks, pending edits, syncing"] -->|HTTPS| api
    api["API<br>ASP.NET Core"] -->|Entity Framework| accounts[("Accounts")]
    api -->|Dapper, stored procedures| tasks[("Tasks")]
```

- **One client library** (`UserInterface/TaskFocusUI.Library`) holds the rules for tasks, the edits still waiting to be
  saved, and syncing. The two apps are screens on top of it, so both sync the same way.
- **The API** (`API/`) signs people in with ASP.NET Core Identity and JSON web tokens, and limits attempts.
- **Tasks go through stored procedures** (`Database/`), which check whose row it is as they change it.
- **Accounts and tasks live in two SQL Server databases.** Sign-in data stays apart from your tasks. The price is
  that no single transaction covers both, so a step that touches both, such as changing your email address, is finished
  by a background job if its second half fails.

Everything runs on .NET 10. The API and databases are on Azure, and the web app is a static site.

## How syncing works

Each app edits its own copy of your tasks, so the network can be slow or gone. The rule behind the rest is: **keep every
change until the server has confirmed that exact change.**

- **Changes are kept field by field.** Rename a task here and star it on your phone, and both last. If you change the
  same field in both places, the last save wins ([#49](https://github.com/andrewRCr/TaskFocus/pull/49)).
- **A lost reply does no harm.** A new task carries a key the app made up. If no reply arrives, the app sends the same
  request again, and the server returns the task it already has instead of making a second
  ([#58](https://github.com/andrewRCr/TaskFocus/pull/58)).
- **The web app saves a quarter of a second after an edit** and looks for changes from elsewhere every three minutes.
  The Windows app does both every minute.
- **Leaving waits for your work.** Signing out saves what is pending first, and asks you if it can't.

[How syncing works](docs/syncing.md) has the details, including what it doesn't promise.

## Testing

You need the .NET 10 SDK, plus Docker or Podman for the API tests. From the repository root:

```sh
scripts/check.sh unit            # the shared client library
scripts/check.sh integration     # the API, against a real SQL Server in a container
scripts/check.sh web-tests       # the web app, in a real browser
scripts/check.sh desktop-tests   # the Windows app's screens (Windows only)
scripts/check.sh build-api       # also build-desktop and publish-web
```

- **Client library:** what happens to an edit when a save is slow, fails or meets a change from elsewhere.
- **API:** accounts, sessions, limits and who can see what. Some tests run the real client as two devices.
- **Web app:** the published app in Chromium, from signing in to a save that fails with an edit still waiting.
- **Windows app:** the real screens and view models, typing and dragging included.

Every pull request runs all of these. Merging to `main` tests again, then deploys the databases, the API and the web
app. See [tests/README.md](tests/README.md) for the setup and [CONTRIBUTING.md](CONTRIBUTING.md) for the conventions.

## Background

TaskFocus started as a way to learn .NET. A course project gave it its first architecture, and it grew into its own app
from there. Version 1.0 was designed and written by hand, and the app still runs on that design, rough edges included.
Since then I've chosen to maintain and polish it, with AI assistance, rather than rewrite it: more reliable sync and
sign-in, a refreshed web app and a proper set of tests.

## Known limits

- Unsaved changes are held in memory. The apps warn you before closing, but a crash loses them.
- A change made on one device shows on another at its next sync, not at once.
- Every sync fetches the whole list. That's simple, and suits one person's tasks better than a team's.
