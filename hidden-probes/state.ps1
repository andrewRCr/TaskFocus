# desktops of this window station, and programs of a test run
Add-Type -TypeDefinition @'
using System; using System.Collections.Generic; using System.Runtime.InteropServices;
public static class Desktops {
  delegate bool Each([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr x);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDesktopsW(IntPtr station, Each each, IntPtr x);
  [DllImport("user32.dll")] static extern IntPtr GetProcessWindowStation();
  public static string All() { var l = new List<string>(); EnumDesktopsW(GetProcessWindowStation(), (n, x) => { l.Add(n); return true; }, IntPtr.Zero); return string.Join(",", l); }
}
'@
$p = @(Get-CimInstance Win32_Process | Where-Object { $_.Name -match '^(dotnet|testhost.*|vstest.*|datacollector|TaskFocusDesktop.*|MSBuild|VBCSCompiler)\.exe$' -or $_.CommandLine -match 'hidden-desktop\.ps1' })
"STATE $($args[0]) desktops=$([Desktops]::All()) programs=$($p.Count) $(($p | ForEach-Object { $_.Name }) -join ',')"
