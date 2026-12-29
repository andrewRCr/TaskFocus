# TaskFocus tests

Run checks from the repository root with the .NET 10 SDK. `scripts/check.sh` runs each one the same way locally, in
CI and on a remote runner:

```sh
scripts/check.sh unit            # client-library tests, no containers
scripts/check.sh integration     # API tests against a SQL Server container
scripts/check.sh build-api
scripts/check.sh build-desktop   # cross-targets win-x64 when not on Windows
scripts/check.sh desktop-tests   # Windows only, run from Bash
scripts/check.sh publish-web     # writes artifacts/publish-web
scripts/check.sh web-tests       # publishes the web app and tests it in Chromium
scripts/check.sh probe review-probes/check.py   # a Python Playwright script (needs uv)
```

Extra arguments go to `dotnet`, for example
`scripts/check.sh unit --logger trx --results-directory TestResults/unit`. The script uses `~/.dotnet` when it holds
an SDK, otherwise `dotnet` on `PATH`, and stops unless the SDK is 10.x. It leaves no MSBuild or compiler server running.

`unit`, `integration`, `desktop-tests`, and `web-tests` fail when no tests run, including when a `--filter` matches nothing.

`probe` runs a Python script with Playwright through [uv](https://docs.astral.sh/uv/) (`~/.local/bin/uv`, otherwise `uv`
on `PATH`), for browser checks against a published build. It pins one Playwright release, installs that release's
Chromium on first use, puts the SDK's `dotnet` on `PATH` for scripts that publish, and passes its arguments to the
script.

The API tests need Docker or a Docker-compatible Podman service and permission to start a SQL Server container with a
2.5 GiB memory limit. The first run may download the SQL Server image. With rootless Podman on Linux, start its user
socket first (`systemctl --user start podman.socket`); the script points Testcontainers at it, turns off Ryuk, and
removes test containers a cancelled run left behind more than 30 minutes earlier.

The API fixture uses a disposable SQL Server, applies the Identity migrations, and reads the TaskFocusData scripts
directly from the checkout. Email stays in memory.

The web tests drive the published web app in headless Chromium, through Playwright for .NET. A small server in the test
process serves the app and answers its API requests from the client tests' in-memory fixtures, on one `localhost`
address, so they need no API, database or network. Each test signs in to accounts of its own, and at most three run at
once. The first run downloads Chromium; after that it is reused until the Playwright version changes. Keep that version
on the Chromium build that `probe` uses. To run some of the tests, pass a filter:
`scripts/check.sh web-tests --filter "FullyQualifiedName~SignInTests"`. GitHub Actions runs them on Linux for pull
requests into `main`. The web test project is outside the solution used by Azure Pipelines.

The desktop tests run the WPF views and view models on a shared STA dispatcher, some of them in real windows. The
script runs them on a Windows desktop of their own that isn't shown (`scripts/hidden-desktop.ps1`), so they don't take
the keyboard from whoever is using the computer, and neither a locked screen nor another program's window takes it from
them. They use the client tests' in-memory HTTP fixtures. GitHub Actions runs them on Windows, on its usual desktop, for
pull requests into `main`. The desktop test project is outside the solution used by Azure Pipelines.

Azure Pipelines builds, tests and deploys `main`. Its Ubuntu `Test` job runs unit and integration tests through
the script alongside the Windows build and publishes TRX and Cobertura results. Deployment requires the whole
`Build` stage to succeed.
