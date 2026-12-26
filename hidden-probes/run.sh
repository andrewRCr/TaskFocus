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

say "pass-through"
bash=$(command -v bash)
script='printf "[%s]" "$@"; printf "ä\nno line end"; printf "to stderr: ä" >&2; exit 7'
set -- "a b" 'c|d' 'e"f' "" '-p:X=true' '-nodeReuse:false' 'Name~A&B' 'back\slash\' '100%' '--' 'x -- y'
"$bash" -c "$script" _ "$@" > $T/o1 2> $T/e1 < /dev/null; a=$?
hidden "$bash" -c "$script" _ "$@" > $T/o2 2> $T/e2 < /dev/null; b=$?
echo "RESULT exit direct=$a hidden=$b stdout $(cmp $T/o1 $T/o2 && echo same) stderr $(cmp $T/e1 $T/e2 && echo same)"; cat $T/o2; echo; cat $T/e2; echo
echo typed | hidden "$bash" -c 'read -r x; echo "RESULT stdin $x"'
hidden no-such-program.exe > $T/o 2>&1; echo "RESULT missing program exit=$?"; head -4 $T/o

say "a run that can't start"
real --no-such-option > $T/o1 2>&1; a=$?
usual --no-such-option > $T/o2 2>&1; b=$?
echo "RESULT exit hidden=$a direct=$b output $(diff $T/o1 $T/o2 > $T/d && echo same || head -5 $T/d)"; grep -m2 -i error $T/o1

say "a passing and a failing test"
real --filter "FullyQualifiedName~HiddenCheck.Passes" > $T/o 2>&1; echo "RESULT pass exit=$?"; grep -E 'Passed!|Failed!' $T/o
real --filter "FullyQualifiedName~HiddenCheck.Fails|FullyQualifiedName~HiddenCheck.Passes" > $T/o 2>&1; a=$?
usual --filter "FullyQualifiedName~HiddenCheck.Fails|FullyQualifiedName~HiddenCheck.Passes" > $T/o2 2>&1; b=$?
echo "RESULT fail exit hidden=$a direct=$b"; grep -E 'Passed!|Failed!|on purpose' $T/o; echo "differing lines without times:"; diff <(sed -E 's/[0-9:.]+ ?(sec|ms|s)?\b//g' $T/o) <(sed -E 's/[0-9:.]+ ?(sec|ms|s)?\b//g' $T/o2) | head -10
ps hidden-probes/state.ps1 after-tests

for how in tree launcher; do
  say "stopped: $how"
  real --filter "FullyQualifiedName~HiddenCheck.Hangs" > $T/o 2>&1 &
  run=$!; for i in $(seq 60); do sleep 1; tasklist //FI "IMAGENAME eq TaskFocusDesktop.Tests.exe" 2>/dev/null | grep -qi TaskFocus && break; done
  sleep 3; ps hidden-probes/state.ps1 running
  pid=$(powershell.exe -NoProfile -Command "(Get-CimInstance Win32_Process -Filter \"Name='powershell.exe' AND CommandLine LIKE '%hidden-desktop.ps1%'\" | Where-Object ProcessId -ne \$PID | Select-Object -First 1).ProcessId" | tr -d '\r')
  if [ $how = tree ]; then taskkill //T //F //PID "$pid" > /dev/null 2>&1; else taskkill //F //PID "$pid" > /dev/null 2>&1; fi
  echo "killed $pid: $?"; sleep 2; ps hidden-probes/state.ps1 "stopped-$how"; wait $run; echo "RESULT stopped exit=$?"
done

say "exit codes"; ps hidden-probes/exits.ps1
say "stops around the start"; ps hidden-probes/early.ps1; ps hidden-probes/state.ps1 after-early-stops
say "Ctrl+C"
for how in direct hidden; do
  powershell.exe -NoProfile -Command "Start-Process powershell.exe -Wait -WindowStyle Hidden -ArgumentList '-NoProfile -ExecutionPolicy Bypass -File hidden-probes/ctrlc.ps1 $how $(cygpath -w $T/ctrlc)'"
  cat $T/ctrlc; sleep 2; ps hidden-probes/state.ps1 "after-ctrlc-$how"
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
