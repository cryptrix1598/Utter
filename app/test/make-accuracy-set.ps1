# Generates the dictation accuracy set: TTS clips (16 kHz mono) plus refs.txt ("file|reference text").
# AccuracyTest.cs then adds noise, a quiet mic and an early key release to each clip.
param([string]$Out = "$PSScriptRoot\accuracy")
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Speech
New-Item -ItemType Directory -Force $Out | Out-Null

# Dictation-style text: several sentences, questions, names. No digits, so scoring isn't about number formatting.
$lines = @(
  "Hi Sarah, could we move Thursday's review to the afternoon? I'm out until noon. Let me know what works for you.",
  "The quarterly report is attached. Revenue grew faster than we expected, mostly from the new subscription plan. Can you check the summary before Friday?",
  "Remind me to call the dentist tomorrow morning. Also pick up oat milk and batteries on the way home.",
  "I think the bug is in the keyboard hook. When you release the key too quickly, the last word gets cut off. I'll push a fix tonight.",
  "Thanks for the update. That sounds great.",
  "Meeting notes. Alex will draft the proposal, Priya owns the budget, and we'll regroup next Tuesday morning.",
  "Sounds good, see you then.",
  "Did you get a chance to look at the contract? The deadline is the end of the month, so there isn't much time."
)
$voices = 'Microsoft David Desktop', 'Microsoft Zira Desktop'
$rates = 0, 2   # normal and brisk speech

$fmt = New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo(16000, [System.Speech.AudioFormat.AudioBitsPerSample]::Sixteen, [System.Speech.AudioFormat.AudioChannel]::Mono)
$refs = @()
$i = 0
foreach ($line in $lines) {
  $v = $voices[$i % 2]; $r = $rates[[math]::Floor($i / 2) % 2]
  $name = 'clip{0:00}.wav' -f $i
  $s = New-Object System.Speech.Synthesis.SpeechSynthesizer
  $s.SelectVoice($v); $s.Rate = $r
  $s.SetOutputToWaveFile((Join-Path $Out $name), $fmt); $s.Speak($line); $s.Dispose()
  $refs += "$name|$line"
  $i++
}
Set-Content (Join-Path $Out 'refs.txt') $refs -Encoding utf8
"wrote $($lines.Count) clips to $Out"
