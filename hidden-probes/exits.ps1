$wrong = 0; $all = 0
foreach ($round in 1..4) { foreach ($n in 0, 1, 7, 255, 259, -1, -1073741510) {
  & powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/hidden-desktop.ps1 -- cmd.exe /c exit $n
  $all++; if ($LASTEXITCODE -ne $n) { $wrong++; "exit $n came back as $LASTEXITCODE" } } }
"RESULT exit codes: $all tried, $wrong wrong"
