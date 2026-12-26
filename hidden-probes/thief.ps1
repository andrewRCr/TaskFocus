# a window that takes the keyboard as a person's click would
Add-Type -AssemblyName System.Windows.Forms
Add-Type -Name W -Namespace T -MemberDefinition '[DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr w); [DllImport("user32.dll")] public static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr x);'
$form = New-Object System.Windows.Forms.Form; $form.Text = 'thief'
$timer = New-Object System.Windows.Forms.Timer; $timer.Interval = 2000; $timer.add_Tick({ $form.Close() })
$form.add_Shown({ [T.W]::keybd_event(0x12, 0, 1, [UIntPtr]::Zero); [void][T.W]::SetForegroundWindow($form.Handle); [T.W]::keybd_event(0x12, 0, 3, [UIntPtr]::Zero); $timer.Start() })
[System.Windows.Forms.Application]::Run($form)
"thief done"
