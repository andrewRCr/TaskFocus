# in a console of its own: a run, then Ctrl+C
param([string] $How, [string] $Out)
Add-Type -Name C -Namespace T -MemberDefinition '[DllImport("kernel32.dll")] public static extern bool SetConsoleCtrlHandler(IntPtr h, bool add); [DllImport("kernel32.dll")] public static extern bool GenerateConsoleCtrlEvent(uint e, uint group);'
$test = 'test tests/TaskFocusDesktop.Tests/TaskFocusDesktop.Tests.csproj -c Release --no-build --runtime win-x64 -p:SelfContained=true --filter FullyQualifiedName~HiddenCheck.NeverEnds'
$i = New-Object Diagnostics.ProcessStartInfo; $i.UseShellExecute = $false; $i.WorkingDirectory = (Get-Location).Path
if ($How -eq 'hidden') { $i.FileName = 'powershell.exe'; $i.Arguments = "-NoProfile -ExecutionPolicy Bypass -File scripts/hidden-desktop.ps1 -- dotnet.exe $test" } else { $i.FileName = 'dotnet.exe'; $i.Arguments = $test }
$p = [Diagnostics.Process]::Start($i); $null = $p.Handle
foreach ($n in 1..60) { Start-Sleep 1; if (Get-Process TaskFocusDesktop.Tests -ErrorAction SilentlyContinue) { break } }
Start-Sleep 3; $ran = [bool](Get-Process TaskFocusDesktop.Tests -ErrorAction SilentlyContinue)
[void][T.C]::SetConsoleCtrlHandler([IntPtr]::Zero, $true)
$clock = [Diagnostics.Stopwatch]::StartNew(); [void][T.C]::GenerateConsoleCtrlEvent(0, 0)
$ended = $p.WaitForExit(60000); $took = [Math]::Round($clock.Elapsed.TotalSeconds, 1)
"RESULT Ctrl+C ${How}: test was running=$ran, ended=$ended after $took s, exit=$(if ($ended) { $p.ExitCode })" | Set-Content $Out
if (-not $ended) { taskkill /T /F /PID $p.Id | Out-Null }
