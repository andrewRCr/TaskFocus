#!/usr/bin/env bash
# run one TaskFocus check from the repository root, locally, in CI or on an arc-offload runner
#
#   scripts/check.sh <unit|integration|build-api|build-desktop|desktop-tests|publish-web|web-tests> [extra dotnet arguments...]
#   scripts/check.sh probe <script.py> [arguments...]
#
# arc-offload routes by this script's path and the subcommand, so keep both stable. the exit status is the
# check's own.
set -euo pipefail

usage() {
  echo "usage: scripts/check.sh <unit|integration|build-api|build-desktop|desktop-tests|publish-web|web-tests> [extra dotnet arguments...]" >&2
  echo "       scripts/check.sh probe <script.py> [arguments...]" >&2
  exit 2
}
[ $# -ge 1 ] || usage
check=$1
shift

cd "$(dirname "$0")/.."

if [ "$check" = desktop-tests ]; then
  case "$(uname -s)" in
    MINGW*|MSYS*|CYGWIN*) ;;
    *) echo "check.sh: desktop-tests requires Windows and the WPF runtime" >&2; exit 2 ;;
  esac
fi

# the .NET 10 SDK: a user install wins, because a system dotnet may be older
if [ -x "$HOME/.dotnet/dotnet" ]; then
  dotnet="$HOME/.dotnet/dotnet"
  export DOTNET_ROOT="$HOME/.dotnet"
else
  dotnet=$(command -v dotnet || true)
fi
if [ -z "$dotnet" ]; then
  echo "check.sh: no dotnet found; install the .NET 10 SDK" >&2
  exit 127
fi

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false
sdk=$("$dotnet" --version 2>/dev/null || true)
case "$sdk" in
  10.*) ;;
  *) echo "check.sh: needs the .NET 10 SDK; $dotnet reports '${sdk:-no compatible SDK}'" >&2; exit 127 ;;
esac

ulimit -n "$(ulimit -Hn)" 2>/dev/null || true

# one Playwright release everywhere, so every runner drives the same Chromium build; the web tests reference the .NET release
# with that build, so change the two together
playwright=playwright==1.65.2

# Release builds, and no MSBuild node or compiler server outlives the run
common=(--configuration Release --disable-build-servers -nodeReuse:false -p:UseSharedCompilation=false)

case "$check" in
  unit|integration|desktop-tests)
    # add the inline run setting after any caller-supplied run settings
    settings_separator=(--)
    for argument in "$@"; do
      if [ "$argument" = -- ]; then
        settings_separator=()
        break
      fi
    done
    set -- "$@" "${settings_separator[@]}" RunConfiguration.TreatNoTestsAsError=true
    ;;
esac

# inside the checkout (ignored), because an offloaded run works in a snapshot of it
publish_web=("$dotnet" publish UserInterface/TaskFocusWeb/TaskFocusWeb.csproj "${common[@]}" --output artifacts/publish-web)

# with Ryuk off, a cancelled run leaves its SQL Server container behind. remove test containers older than
# 30 minutes; younger ones may belong to a run that is still going.
remove_stale_test_containers() {
  local cli cutoff id day time offset created
  cli=$(command -v podman || command -v docker || true)
  [ -n "$cli" ] || return 0
  cutoff=$(( $(date +%s) - 1800 ))
  "$cli" ps --all --filter label=org.testcontainers=true --format '{{.ID}} {{.CreatedAt}}' 2>/dev/null |
    while read -r id day time offset _; do
      created=$(date -d "$day ${time%%.*} $offset" +%s 2>/dev/null) || continue
      if [ "$created" -lt "$cutoff" ]; then
        "$cli" rm --force "$id" >/dev/null 2>&1 && echo "check.sh: removed stale test container $id"
      fi
    done
}

case "$check" in
  unit)
    exec "$dotnet" test tests/TaskFocusUI.Library.Tests/TaskFocusUI.Library.Tests.csproj "${common[@]}" "$@"
    ;;
  integration)
    # rootless Podman when its socket is there and no container host is set; CI agents use their own Docker
    podman_socket="/run/user/$(id -u)/podman/podman.sock"
    if [ -z "${DOCKER_HOST:-}" ] && [ -S "$podman_socket" ]; then
      export DOCKER_HOST="unix://$podman_socket"
    fi
    export TESTCONTAINERS_RYUK_DISABLED=true
    remove_stale_test_containers
    exec "$dotnet" test tests/TaskFocusAPI.IntegrationTests/TaskFocusAPI.IntegrationTests.csproj "${common[@]}" "$@"
    ;;
  build-api)
    exec "$dotnet" build API/TaskFocusAPI/TaskFocusAPI.csproj "${common[@]}" "$@"
    ;;
  build-desktop)
    exec "$dotnet" build UserInterface/TaskFocusDesktop/TaskFocusDesktop.csproj "${common[@]}" \
      --runtime win-x64 -p:EnableWindowsTargeting=true "$@"
    ;;
  desktop-tests)
    run=("$dotnet" test tests/TaskFocusDesktop.Tests/TaskFocusDesktop.Tests.csproj "${common[@]}"
      --runtime win-x64 -p:SelfContained=true --blame-hang-timeout 90s --blame-hang-dump-type none "$@")
    # the tests open windows, which would take the keyboard from whoever is using the computer; nobody uses GitHub's
    if [ "${GITHUB_ACTIONS:-}" != true ]; then
      run[0]=$(cygpath -w "$dotnet")
      run=(powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/hidden-desktop.ps1 -- "${run[@]}")
    fi
    exec "${run[@]}"
    ;;
  publish-web)
    exec "${publish_web[@]}" "$@"
    ;;
  web-tests)
    # a runner keeps the last run's output, which could stand in for a file the app no longer has
    rm -rf artifacts/publish-web
    "${publish_web[@]}"
    project=tests/TaskFocusWeb.Tests
    "$dotnet" build "$project/TaskFocusWeb.Tests.csproj" "${common[@]}"
    # Playwright's own installer, without its PowerShell wrapper; a no-op when this release's Chromium is already there
    driver=$project/bin/Release/net10.0/.playwright
    "$driver"/node/*/node "$driver/package/cli.js" install --only-shell chromium
    # a run that finds no tests would pass otherwise
    exec "$dotnet" test "$project/TaskFocusWeb.Tests.csproj" "${common[@]}" --no-build "$@" -- RunConfiguration.TreatNoTestsAsError=true
    ;;
  probe)
    # a Python Playwright script, such as a browser check against a published build. arc-offload runners get a
    # minimal PATH, so find uv like dotnet, and put dotnet on PATH for scripts that publish.
    [ $# -ge 1 ] || usage
    if [ -x "$HOME/.local/bin/uv" ]; then
      uv="$HOME/.local/bin/uv"
    else
      uv=$(command -v uv || true)
    fi
    if [ -z "$uv" ]; then
      echo "check.sh: probe needs uv (https://docs.astral.sh/uv/)" >&2
      exit 127
    fi
    PATH="$(dirname "$dotnet"):$PATH"
    export PATH
    # a no-op when this release's Chromium is already installed
    "$uv" run --no-project --with "$playwright" playwright install chromium
    exec "$uv" run --no-project --with "$playwright" python "$@"
    ;;
  *)
    usage
    ;;
esac
