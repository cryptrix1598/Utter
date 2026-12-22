# BRIEF.md: Utter website

## The business
Utter is free dictation for Windows 10 and 11 and macOS 13+ that runs on the user's own computer (whisper.cpp). Hold Right Ctrl (Right Option on Mac) in any app, talk, let go, and the words are typed at the cursor. No account, no subscription, no cloud. v3.1.0, 4.3 MB, and Accurate/Best run on NVIDIA graphics cards in well under a second.

## Audience
People who type a lot on Windows (email, docs, chat, code) and have seen paid cloud dictation tools. Mostly on a desktop or laptop, often arriving from a link. They need to see, fast: what it does, that it's free and private, and the download button.

## Goal
- **Primary action:** download Utter.exe (big button, centre of the first screen).
- **Secondary:** try the simulated demo, see the models, read the FAQ (SmartScreen note).
- **Success looks like:** people download it and know what to do when Windows shows the blue warning.

## Direction
- **Style:** Dark Cinematic (palette, motion, credits) mixed with Big Type / Poster (scale of the headline, statement section). Expressive, because the user asked for it and showed two dark references.
- **References:** two screenshots from the user.
  - "evoluta" (black page, giant thin type over a robot head, orange details, stat cards, statement with a grey fade). **Taking:** a warm near-black palette with one accent (orange there; blue here at the user's request), and the giant-headline / big-statement rhythm. **Not copying:** its thin sans, the robot, the chip photo, the logo row, its words.
  - "Vocal" (monochrome halftone sphere of waveform lines with an input bar). **Taking:** a dot-drawn sphere with a text field at its base, and two mode cards. **Not copying:** its palette, type, copy or logo strip.
- **Distance:** type pairing comes from neither (Instrument Serif + Geist). The sphere is Utter's own: it only moves when you hold the key, driven by the same speech envelope as the app's listening pill.
- **Matches past site:** none.

## Must-haves
- The big download button in the middle of the first screen, with file name, size, version.
- Right Ctrl shown as the default key; hold to talk, tap for hands-free, Esc cancels.
- The SmartScreen note reachable from the download area.
- Every fact on the current site stays true (sizes, models, FAQ).

## Hard no's
- Neon, glow, glowing orbs, purple gradients, fake stats and logo walls (house rules).
- No robot or AI imagery: Utter is dictation, not a chatbot.

## Content
- **Status:** real copy, rewritten from the live site. No photos needed.
- **Draft content to replace:** none. Speed figures are our own measurements (Ryzen 7 5800X, RTX 4060, 8 test clips).

## Voice
- **Three words:** plain, exact, calm.
- **Sample headline:** Hold, talk, *let go.*
- **Words to avoid:** seamless, supercharge, AI-powered, unlock, magic.

## Pages and sections
1. **Home:** hero (headline + sphere demo + download) → four figures → privacy statement → how it works → two modes → graphics card speed → models → questions → final download → credits footer.

## Stack
Plain HTML, CSS and a little vanilla JS (one page, no CMS). Canvas for the sphere. Served locally on port 3000 from `website/`.

## Assumptions
- The design lives in `website/` (served by Vercel). BRIEF.md and DESIGN.md sit at the repo root so they are not published.
