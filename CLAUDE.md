# Utter

Dictation plus a live sales-call coach ("Earpiece", tap Right Shift). Two native apps that should behave the same.

## Always change both apps

Whatever you do for the Mac app, do for the Windows app too, and the other way around: features, fixes, speed, wording, defaults. The owner asked for this. Do both in the same piece of work, without asking which one they meant. If something only makes sense on one (Gatekeeper, WASAPI, a graphics card pack), say so instead of skipping it silently.

| What | Windows (`app/`, C#, .NET Framework 4.8) | Mac (`mac/`, Swift) |
| --- | --- | --- |
| Live coach | `src/Coach.cs`, `src/CoachWindow.cs`, `src/Loopback.cs` | `Sources/Coach.swift` |
| Speech engine and models | `src/Whisper.cs`, `src/Models.cs`, `src/Gpu.cs` | `Sources/Whisper.swift` |
| Microphone | `src/Recorder.cs` | `Sources/Audio.swift` |
| Dictation key, typing | `src/KeyHook.cs`, `src/Keys.cs`, `src/Paster.cs` | `Sources/Keys.swift`, `Sources/Paster.swift` |
| A.T.L.A.S. using the computer | `src/Computer.cs` | `Sources/Computer.swift` |
| What you see while A.T.L.A.S. drives (glow, ring, yes/no card) | `src/Stage.cs` | `Sources/Stage.swift` |
| A.T.L.A.S. watching him do a job once | `src/Watch.cs` | `Sources/Watch.swift` |
| A.T.L.A.S. playing music in Spotify | `src/Music.cs` | `Sources/Music.swift` |
| Main window | `src/MainWindow.cs`, `ui/*.xaml` | `Sources/MainView.swift` |
| Coach timing test | `test/CoachTest.cs` | `test/coach/main.swift` |
| CI | `.github/workflows/build.yml` | `.github/workflows/mac.yml` |

Keep the version number the same in both, and update both downloads in `website/downloads/` when shipping.

## Good to know

- Neither app builds on Linux. Push a side branch and take the build from GitHub Actions. The coach test in each workflow speaks questions into the app and prints how long the first words took.
- Mac pushes build on an Intel runner, which makes the same universal app but is too slow for useful timings. For real ones, run the Mac workflow by hand with `apple_silicon` on; the wait can be long.
- `whisper` on Windows keeps its full 30-second window on purpose (`FitWindow = false`): shortening it made the largest model repeat itself.
- The live coach talks to AIOS2's `/api/coach/live`. Its answers stream as one JSON object per line. Older versions of the app get a single JSON reply, so don't break that.
- A.T.L.A.S. (a page in AIOS2) drives the computer through a small local server in both apps, port 47600. It must keep refusing other websites, wrong keys, password boxes and terminals, and Esc must always stop it. On a Mac no app can see Esc while a password box has the keyboard, so there the job ends instead (Windows doesn't need that). `mac/test/computer/drive.py` checks all of that against both.
- He drives at a speed people can watch; `pace: "quick"` in `begin` skips the show. `ask` puts a yes/no card on the screen and is answered while other calls still work. He never clicks on, or types while there is, one of the system's own security questions (`notGuarded`): it can sit on top of the window he's in. On a Mac, mouse events must clear their flags, or a Cmd from a moment ago turns a click into "open in the background". `mac/test/computer/film.py` films him in a real browser.
- "Show Him Once" in A.T.L.A.S. records what he does through `watch`, `watched` (a line that stays open, one JSON object each) and `unwatch`. It reports meaning, never raw input, and nothing typed into a password box or a field with a name like one: keep it that way, `drive.py` checks it. The names it reports have to be the ones `see` gives, or a recipe can't find its buttons again. `switch` brings back an open window. `menu` is Mac only: Windows menus are inside the window, so `see` lists them and plain clicks do.
- A.T.L.A.S. music goes through that same local server. The Mac app asks Spotify with AppleScript and hears only Spotify; the Windows app uses Spotify's links, the media keys and the volume mixer, and hears everything the PC plays. Neither uses Spotify's developer platform, whose rules ban voice and gesture control. Only loudness readings leave the app. `mac/test/music/test.py` checks both against a pretend Spotify (`mac/test/music/setup.sh real` lets a test Mac use the real one).
- Never ask macOS or Windows about microphones, login items or permissions on the main thread: when the audio service is slow, the app shows as Not Responding. `mac/test/launch.sh` opens the app the way someone who just updated does, once with the Mac's audio service hung. The first two minutes of any freeze are in the app's `log.txt`.
- To macOS every new build is a different app, because it isn't signed with an Apple Developer certificate. Its old permissions look switched on but don't work, so the app clears its own entries after an update and asks again.
- `main` is live: the website deploys from it. Push there only after the owner says so.
