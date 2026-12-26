# the launcher killed at 40 moments around the start of its program: does the program outlive it?
$left = 0; $before = 0; $after = 0
foreach ($i in 0..39) {
  $p = Start-Process powershell.exe -PassThru -WindowStyle Hidden -ArgumentList '-NoProfile -ExecutionPolicy Bypass -File scripts/hidden-desktop.ps1 -- ping.exe -n 60 127.0.0.1'
  $clock = [Diagnostics.Stopwatch]::StartNew()
  if ($i -lt 20) { while (-not ($seen = @(Get-Process ping -ErrorAction SilentlyContinue).Count) -and $clock.Elapsed.TotalSeconds -lt 15 -and -not $p.HasExited) { }; $started = [int]$clock.ElapsedMilliseconds }
  else { Start-Sleep -Milliseconds ([Math]::Max(0, $started - 400 + 25 * ($i - 20))); $seen = @(Get-Process ping -ErrorAction SilentlyContinue).Count }
  if ($seen) { $after++ } else { $before++ }
  $p.Kill(); $p.WaitForExit(); Start-Sleep -Milliseconds 500
  $n = @(Get-Process ping -ErrorAction SilentlyContinue).Count; if ($n) { $left += $n; Get-Process ping | Stop-Process -Force }
}
"RESULT early stops: $before before the program ran, $after after; programs left behind: $left; the program usually starts after $started ms"
