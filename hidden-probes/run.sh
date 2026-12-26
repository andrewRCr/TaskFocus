#!/usr/bin/env bash
# probe only: what a run on the hidden desktop passes on and leaves behind
set -uo pipefail
cd "$(dirname "$0")/.."
ps() { powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$@" | tr -d '\r'; }
hidden() { powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/hidden-desktop.ps1 -- "$@"; }
real() { env -u GITHUB_ACTIONS bash scripts/check.sh desktop-tests "$@"; }
usual() { GITHUB_ACTIONS=true bash scripts/check.sh desktop-tests "$@"; }
T=$(mktemp -d); say() { echo "##### $* $(date +%T)"; }
ps hidden-probes/state.ps1 start

real --filter "FullyQualifiedName~HiddenCheck.Passes" > $T/o 2>&1; echo "RESULT built exit=$?"
say "Ctrl+C"
for how in direct hidden; do
  powershell.exe -NoProfile -Command "[void](Start-Process powershell.exe -PassThru -WindowStyle Hidden -ArgumentList '-NoProfile -ExecutionPolicy Bypass -File hidden-probes/ctrlc.ps1 $how $(cygpath -w $T/ctrlc)').WaitForExit(150000)"
  cat $T/ctrlc || echo "no answer"; sleep 2; ps hidden-probes/state.ps1 "after-ctrlc-$how"
  taskkill //F //IM TaskFocusDesktop.Tests.exe > /dev/null 2>&1; taskkill //F //IM testhost.exe > /dev/null 2>&1; taskkill //F //IM dotnet.exe > /dev/null 2>&1; sleep 1
done
say "a test that hangs"
real --filter "FullyQualifiedName~HiddenCheck.Hangs" > $T/o 2>&1; echo "RESULT hang exit=$?"; grep -iE 'hang|Passed!|Failed!|aborted' $T/o | head -5; ps hidden-probes/state.ps1 after-hang
say "a test that hangs for good"
real --filter "FullyQualifiedName~HiddenCheck.NeverEnds" > $T/o 2>&1; echo "RESULT hang for good exit=$?"; grep -iE 'hang|Passed!|Failed!|abort' $T/o | head -8; ps hidden-probes/state.ps1 after-hang-for-good

watched() {
  local name=$1 keys=$2; shift 2; rm -f $T/stop $T/stop.ready
  ps hidden-probes/watch.ps1 "$(cygpath -w $T/stop)" "$name" $keys > $T/watch &
  local watcher=$!; for i in $(seq 30); do [ -f $T/stop.ready ] && break; sleep 1; done; "$@" > $T/o 2>&1; echo "RESULT $name exit=$?"; grep -E 'Passed!|Failed!|\[FAIL\]' $T/o
  touch $T/stop; wait $watcher; cat $T/watch
}
say "a window that takes the keyboard on purpose, on the usual desktop and then on a hidden one"
watched thief keys ps hidden-probes/thief.ps1; cat $T/o
watched hidden-thief keys hidden powershell.exe -NoProfile -ExecutionPolicy Bypass -File hidden-probes/thief.ps1; cat $T/o
say "tests on the usual desktop, nothing typed meanwhile"
watched control none usual --filter "FullyQualifiedName~TypedTextTests"
say "every test on the hidden desktop"
watched hidden none real --filter "FullyQualifiedName!~HiddenCheck"
say "the menu tests, five more times on the hidden desktop, once on the usual one"
for i in $(seq 5); do real --filter "FullyQualifiedName~TypedTextTests" > $T/o 2>&1; echo "RESULT menu tests $i exit=$?"; grep -E 'Passed!|Failed!|\[FAIL\]' $T/o; done
say "the app broken: it saves a box only when the box itself has the keyboard"
sed -i 's/if (BoxInUse(view) is not { } box) return;/if (BoxInUse(view) is not { IsKeyboardFocused: true } box) return;/' UserInterface/TaskFocusDesktop/Utilities/TypedText.cs; git diff --stat -- UserInterface | tail -1
real --filter "FullyQualifiedName~TypedTextTests" > $T/o 2>&1; echo "RESULT broken app hidden exit=$?"; grep -E 'Passed!|Failed!|\[FAIL\]' $T/o
usual --filter "FullyQualifiedName~TypedTextTests" > $T/o 2>&1; echo "RESULT broken app usual exit=$?"; grep -E 'Passed!|Failed!|\[FAIL\]' $T/o
git checkout -q -- UserInterface
ps hidden-probes/state.ps1 end
rm -rf $T
