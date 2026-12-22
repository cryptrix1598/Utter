# Utter

Free, local dictation for Windows and Mac. Hold a key, talk, let go: your words are typed where your cursor is.
Speech recognition runs on your own computer with [whisper.cpp](https://github.com/ggml-org/whisper.cpp) (MIT). No account, no cloud, no AI rewriting.

## What's here

| Folder | What it is |
| --- | --- |
| `website/` | The download site. Static files, no build step. `downloads/Utter.exe` is the app. |
| `app/` | The Windows app (C#, .NET Framework 4.8, WPF). |
| `mac/` | The Mac app (Swift, SwiftUI). It does what the Windows app does; change them together. |
| `vendor/` | whisper.cpp b5907 Windows x64 binaries (zipped; the build unpacks them). |

## Using the app

1. Download `Utter.exe` from the site and open it. It installs itself to `%LOCALAPPDATA%\Programs\Utter` (no admin rights) and adds a Start Menu entry.
2. Choose your dictation key. Right Ctrl is the default.
3. Hold the key in any app and talk. Let go to type it. Tap the key instead for hands-free mode, and tap again to finish. Esc cancels.

**Live coach (sales calls):** tap **Right Shift** during a Zoom or Meet call. A clear blue panel opens at the top of the screen. It hears the prospect through your speakers and you through your mic, and after each thing the prospect says it shows what to say back, from the AIOS2 coach and the deal open in AIOS2's Deal Room. It remembers the whole call while it's open; tap Right Shift again (or ×) to close it and forget the call. The panel never takes focus from the call and doesn't show up in screen shares. The first time, paste the key from AIOS2 > Assumptions > Live coach.

The first run downloads the Balanced speech model (60 MB, checked against its SHA-256). After that, everything works offline.
Transcripts are never written to disk (the live coach sends the call so far to your AIOS2 to get suggestions, and keeps it only in memory). Uninstall from Windows Settings > Apps, or run `Utter.exe --uninstall`.

## Building the app

Needs Visual Studio 2022 or later (for its C# compiler) and the .NET Framework 4.8 targeting pack. No .NET SDK is required. Build output (`app/build`, `app/dist`) isn't committed.

```powershell
pwsh -File app\build.ps1
```

This writes `app\dist\Utter.exe` (about 4.3 MB, with the speech engine embedded) and copies it to `website\downloads\Utter.exe`.

Tests:

- `app\test\EngineTest.cs` transcribes `app\test\hello.wav` directly through the engine. Both tests expect the base.en model at `vendor\models\ggml-base.en-q5_1.bin` (download it from [ggerganov/whisper.cpp on Hugging Face](https://huggingface.co/ggerganov/whisper.cpp/tree/main); models aren't in the repo).
- `app\test\make-accuracy-set.ps1` makes eight spoken test sentences with Windows' built-in voices, and `app\test\AccuracyTest.cs` scores a model on them (word error rate, sentence endings, question marks, time) in clean, noisy and rough audio. `--pack=<cuda zip>,<folder>` runs it on an NVIDIA card through the app's own graphics card loader.
- `pwsh -STA -File app\test\e2e.ps1` drives the real exe: real keyboard hook, real paste into a test window, with a WAV file standing in for the microphone. It needs its test window to be able to take focus, so run it from a normal terminal rather than from a background process.

GitHub also builds it: every push to `main` that touches `app/` runs `.github/workflows/build.yml` on a Windows machine. Download `Utter.exe` from the run's **Artifacts**.

## Running the site locally

```powershell
python -m http.server 5173 --bind 127.0.0.1 --directory website
```

Then open http://127.0.0.1:5173.

## Deploying the site on Vercel

1. In Vercel, choose **Add New > Project** and import this repo.
2. Deploy with the defaults. `vercel.json` at the repo root tells Vercel to serve only the `website` folder, so leave **Root Directory** blank.

The download button serves `website/downloads/Utter.exe`. When you rebuild the app, commit the new `website/downloads/Utter.exe` and push; Vercel redeploys on its own.

## Notes

- The exe isn't code-signed, so Windows SmartScreen shows "Windows protected your PC" the first time. Click **More info**, then **Run anyway**. Signing the exe with a certificate removes this.
- Every Windows 10 and 11 PC has .NET Framework 4.8 built in. The app also bundles the Visual C++ runtime it needs.

## Mac

A native Swift version lives in `mac/` (macOS 13+, Apple silicon and Intel). GitHub Actions builds it on every change to `mac/` (workflow "Build Utter for Mac"); download `Utter-mac.zip` from the run, or build locally with `mac/build.sh` (needs Xcode command line tools and cmake). Hold Right Option to dictate; tap Right Shift for the live coach.
