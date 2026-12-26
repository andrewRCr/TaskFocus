# a window on the usual desktop that has the keyboard and is typed into all along: what it loses, and to whom
param([string] $Stop, [string] $Name, [string] $Keys = "keys")
Add-Type -AssemblyName System.Windows.Forms
Add-Type -TypeDefinition @'
using System; using System.Diagnostics; using System.Runtime.InteropServices; using System.Text; using System.Text.RegularExpressions;
public static class Look {
  delegate bool Each(IntPtr w, IntPtr x);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr w);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr w, out uint pid);
  [DllImport("user32.dll")] static extern bool EnumWindows(Each e, IntPtr x);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr w);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr w, StringBuilder t, int n);
  [DllImport("user32.dll")] static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr x);
  [DllImport("user32.dll", SetLastError = true)] static extern bool SystemParametersInfoW(uint what, uint n, UIntPtr p, uint save);
  public static void Key(byte key) { keybd_event(key, 0, 0, UIntPtr.Zero); keybd_event(key, 0, 2, UIntPtr.Zero); }
  // Windows lets a program come to the front when the last key pressed was its own
  public static bool Front(IntPtr w) { keybd_event(0x12, 0, 1, UIntPtr.Zero); bool ok = SetForegroundWindow(w); keybd_event(0x12, 0, 3, UIntPtr.Zero); return ok; }
  // and by default it holds back other programs' windows for a while after a key press; without that, any window that asks gets the keyboard
  public static bool Unlock() { return SystemParametersInfoW(0x2001, 0, UIntPtr.Zero, 0); }
  public static string Who(IntPtr w) { uint pid; GetWindowThreadProcessId(w, out pid); var t = new StringBuilder(80); GetWindowTextW(w, t, 80); try { return Process.GetProcessById((int)pid).ProcessName + " '" + t + "'"; } catch { return "none"; } }
  public static bool Test(IntPtr w) { return Regex.IsMatch(Who(w), "^(dotnet|testhost|vstest|datacollector|TaskFocusDesktop)", RegexOptions.IgnoreCase); }
  public static int Shown() { int n = 0; EnumWindows((w, x) => { if (IsWindowVisible(w) && Test(w)) n++; return true; }, IntPtr.Zero); return n; }
}
'@
$form = New-Object System.Windows.Forms.Form; $form.Text = 'watcher'; $box = New-Object System.Windows.Forms.TextBox; $form.Controls.Add($box)
$script:lost = 0; $script:sent = 0; $script:looks = 0; $script:front = 0; $script:tests = 0; $script:shown = 0; $script:started = $false; $script:to = @{}; $script:unlocked = $false
$clock = [Diagnostics.Stopwatch]::StartNew()
$form.add_Deactivate({ if ($script:started) { $script:lost++ } })
$timer = New-Object System.Windows.Forms.Timer; $timer.Interval = 20
$timer.add_Tick({
  if (-not $script:started) {
    [void][Look]::Front($form.Handle); [void]$box.Focus()
    if ([Look]::GetForegroundWindow() -eq $form.Handle -and $box.Focused) { $script:unlocked = [Look]::Unlock(); $script:started = $true; $clock.Restart(); Set-Content "$Stop.ready" ready }
    elseif ($clock.Elapsed.TotalSeconds -gt 20) { $script:to[[Look]::Who([Look]::GetForegroundWindow())] = 1; $timer.Stop(); $form.Close() }
    return
  }
  $script:looks++
  $now = [Look]::GetForegroundWindow()
  if ($now -eq $form.Handle -and $box.Focused) { $script:front++; if ($Keys -eq "keys" -and $script:looks % 10 -eq 0) { $script:sent++; [Look]::Key(0x41) } }
  else { $who = [Look]::Who($now); $script:to[$who] = 1 + $script:to[$who]; if ([Look]::Test($now)) { $script:tests++ } }
  if ($script:looks % 10 -eq 0) { $script:shown += [Look]::Shown() }
  if ((Test-Path $Stop) -or $clock.Elapsed.TotalMinutes -gt 9) { $timer.Stop(); $script:started = $false; $script:arrived = $box.Text.Length; $form.Close() }
})
$form.add_Shown({ $timer.Start() })
[System.Windows.Forms.Application]::Run($form)
"WATCH ${Name}: started=$($script:looks -gt 0) protection off=$($script:unlocked) for $([int]$clock.Elapsed.TotalSeconds)s; lost the keyboard $($script:lost) times; looks $($script:looks), itself in front $($script:front), a test window in front $($script:tests); test windows counted on this desktop $($script:shown); keys sent $($script:sent), arrived $($script:arrived); in front otherwise: $(($script:to.GetEnumerator() | ForEach-Object { "$($_.Key) x$($_.Value)" }) -join ', ')"
