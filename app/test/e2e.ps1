# End-to-end test: real Utter.exe, real keyboard hook, real paste, with a WAV standing in for the mic.
# Aborts before sending any key if its own test window isn't in the foreground.
param([string]$Exe = "$PSScriptRoot\..\dist\Utter.exe")
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms, System.Speech
Add-Type @'
using System; using System.Runtime.InteropServices;
public static class K {
  [StructLayout(LayoutKind.Sequential)] public struct KI { public ushort vk, scan; public uint flags, time; public IntPtr extra; }
  [StructLayout(LayoutKind.Sequential)] public struct IN { public uint type; public KI ki; public long pad; }
  [DllImport("user32.dll")] static extern uint SendInput(uint n, IN[] i, int s);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, IntPtr pid);
  [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
  [DllImport("user32.dll")] static extern bool AttachThreadInput(uint a, uint b, bool attach);
  [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr h);
  public static void Front(IntPtr h) {
    uint fg = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero), me = GetCurrentThreadId();
    Key(0xE8, false); Key(0xE8, true); // unassigned VK: counts as our input, lifts the foreground lock
    bool att = fg != me && AttachThreadInput(fg, me, true);
    BringWindowToTop(h); SetForegroundWindow(h);
    if (att) AttachThreadInput(fg, me, false);
  }
  public static void Key(ushort vk, bool up) {
    var i = new IN { type = 1 }; i.ki.vk = vk; i.ki.flags = (up ? 2u : 0u) | 1u; // extended (right-hand keys)
    SendInput(1, new[] { i }, Marshal.SizeOf(typeof(IN)));
  }
}
'@

$local = Join-Path $env:LOCALAPPDATA 'Utter'
New-Item -ItemType Directory -Force "$local\models" | Out-Null
Copy-Item "$PSScriptRoot\..\..\vendor\models\ggml-base.en-q5_1.bin" "$local\models\" -Force
Set-Content "$local\settings.ini" "hotkey=163`nmodel=base.en`nmicrophone=-1`nstartWithWindows=0`ntrailingSpace=1`nsetupDone=1`ntrayHintShown=1"

$wav = "$PSScriptRoot\short.wav"
$s = New-Object System.Speech.Synthesis.SpeechSynthesizer
$fmt = New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo(16000, [System.Speech.AudioFormat.AudioBitsPerSample]::Sixteen, [System.Speech.AudioFormat.AudioChannel]::Mono)
$s.SetOutputToWaveFile($wav, $fmt); $s.Speak('Testing local dictation on Windows. It works offline.'); $s.Dispose()

$logStart = [long](Get-Item "$local\log.txt" -ErrorAction SilentlyContinue).Length
$env:UTTER_FAKE_AUDIO = $wav
$p = Start-Process $Exe -ArgumentList '--portable','--background' -PassThru
Remove-Item Env:UTTER_FAKE_AUDIO
$deadline = (Get-Date).AddSeconds(20)
while ((Get-Date) -lt $deadline) {
  $log = "$(Get-Content "$local\log.txt" -Raw -ErrorAction SilentlyContinue)"
  if ($log.Substring([Math]::Min($logStart, $log.Length)) -match 'engine ready') { break }
  Start-Sleep -Milliseconds 200
}
"engine loaded"

$form = New-Object System.Windows.Forms.Form -Property @{ Text = 'Utter E2E'; Width = 700; Height = 260; TopMost = $true; StartPosition = 'CenterScreen' }
$box = New-Object System.Windows.Forms.TextBox -Property @{ Multiline = $true; Dock = 'Fill'; Font = (New-Object System.Drawing.Font('Segoe UI', 12)) }
$form.Controls.Add($box)
$form.Show(); $form.Activate(); $box.Focus() | Out-Null
function Pump($ms) { $end = (Get-Date).AddMilliseconds($ms); while ((Get-Date) -lt $end) { [System.Windows.Forms.Application]::DoEvents(); Start-Sleep -Milliseconds 15 } }
Pump 600
function Ensure-Front {
  if ([K]::GetForegroundWindow() -ne $form.Handle) { [K]::Front($form.Handle); Pump 300; $box.Focus() | Out-Null }
  if ([K]::GetForegroundWindow() -ne $form.Handle) { "ABORT: test window is not in the foreground"; $form.Close(); $p.Kill(); exit 1 }
}
Ensure-Front

[System.Windows.Forms.Clipboard]::SetText('ORIGINAL CLIPBOARD')

# 1) Hold to talk
[K]::Key(0xA3, $false); Pump 4200; [K]::Key(0xA3, $true)
Pump 3500
"hold result: [" + $box.Text + "]"
"clipboard after hold: [" + [System.Windows.Forms.Clipboard]::GetText() + "]"

# 2) Tap for hands-free, tap again to finish
$box.Clear(); Pump 200; Ensure-Front
[K]::Key(0xA3, $false); Pump 90; [K]::Key(0xA3, $true)
Pump 4200
[K]::Key(0xA3, $false); Pump 90; [K]::Key(0xA3, $true)
Pump 3500
"tap result: [" + $box.Text + "]"

# 3) Chord (Right Ctrl + A) must not dictate
$box.Text = 'keep me'; Pump 200; Ensure-Front
[K]::Key(0xA3, $false); Pump 300; [K]::Key(0x41, $false); [K]::Key(0x41, $true); Pump 300; [K]::Key(0xA3, $true)
Pump 1500
"chord result: [" + $box.Text + "] (selected: " + $box.SelectedText + ")"

$form.Close()
$q = [System.Threading.EventWaitHandle]::OpenExisting('Local\Utter.Quit'); $q.Set() | Out-Null
if (-not $p.WaitForExit(5000)) { "app did not quit"; Stop-Process $p }
"--- log"
(Get-Content "$local\log.txt" -Raw).Substring($logStart)

