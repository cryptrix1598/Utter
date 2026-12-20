# DESIGN.md: Utter website

**Style:** Dark Cinematic (`styles/dark-cinematic.md`) · mixed with Big Type / Poster for type scale
**Feeling in one line:** a quiet dark room where your words appear like subtitles
**Theme:** dark (declared: the user's references are dark and the product lives in a dark tray pill) · **Stack:** plain HTML/CSS

## Signature moves
1. The dot sphere: a halftone sphere of dots on horizontal lines that ripples only while you hold the key.
2. Words as subtitles: dictated text appears in the field under the sphere, fresh words fading in.
3. Keycaps for every key name (Right Ctrl, Esc), in Geist Mono.
4. Credits: the footer and figures are set like end titles (role in small mono, name in serif).
5. The italic phrase in every big headline is set in soft blue (let go. / in a quarter of a second / of typing it.).
6. One flat blue band for the privacy statement.
**The one memorable moment:** the hero sphere + field, which plays one dictation by itself and then responds to Right Ctrl.

## Typography
- **Display:** Instrument Serif 400 + italic · case none · tracking −0.025em · leading 0.88
- **Body:** Geist 400/500 · 17px/1.6 · measure 62ch
- **Mono:** Geist Mono 400 for keycaps, sizes, versions and credits roles
- **Loading:** `https://fonts.googleapis.com/css2?family=Instrument+Serif:ital@0;1&family=Geist:wght@400;500&family=Geist+Mono&display=swap`
- **Fallbacks:** "Times New Roman", serif · system-ui, sans-serif · ui-monospace, Consolas
- **Paid alternative:** GT Sectra Display + GT America
- **Rules:** one italic phrase per big headline; tabular figures for every number.

## Colour
| Role | Hex | Use |
|---|---|---|
| bg | `#0A0D14` | page ground (navy-black) |
| surface | `#111621` | cards, field, pill |
| raised | `#192030` | keycaps, hover |
| text | `#E9EDF5` | body and headings (never pure white) |
| muted | `#9AA4B8` | secondary text, 7.9:1 on bg |
| dim | `#6F7A91` | quiet meta, 4.5:1 on bg |
| line | `#222A3A` | hairlines |
| accent | `#4F7EF0` | listening dot, GPU bar, focus ring, sphere mid-tone. 6.1:1 on bg |
| accent-soft | `#86A4FF` | the italic phrase in each big headline, 7.9:1 on bg |
| accent-strong | `#2F5BDB` | download buttons and the statement band; white text 5.8:1 |
| accent-ink | `#0A0D14` | dark text on accent |

**Accent rules:** one blue family (changed from ember, then widened, at the user's request: "the entire website is just black and white"). Blue carries the download buttons, the italic headline phrases, the sphere, the statement band, and the live/fast states. No glow, no gradients between hues; the band is one flat colour.

## Shape, space and motion
- Radius: panels 0 · cards 4px · controls 4px · pill fully round · border 1px · shadow none
- Section rhythm: full-height hero → tight figures band → tall statement → split list → two cards → wide comparison → table → two-column FAQ → poster CTA → credits
- Motion: ease `cubic-bezier(0.23, 1, 0.32, 1)` · 600ms / 160ms · moves: hero entrance (once), sphere while listening, statement words lighting up on scroll, bars growing once. Reduced motion: no movement, everything visible.
- Breakpoints: 390, 768, 1024, 1440 · max content width 84rem

## Tokens
```css
:root {
  color-scheme: dark;
  --font-display: "Instrument Serif", "Times New Roman", serif;
  --font-body: "Geist", system-ui, sans-serif;
  --font-mono: "Geist Mono", ui-monospace, Consolas, monospace;
  --step--1: 0.8125rem;
  --step-0: clamp(1rem, 0.97rem + 0.15vw, 1.0625rem);
  --step-1: clamp(1.125rem, 1.05rem + 0.35vw, 1.3125rem);
  --step-2: clamp(1.5rem, 1.2rem + 1.2vw, 2.25rem);
  --step-3: clamp(2.5rem, 1.2rem + 4.4vw, 5.5rem);
  --step-hero: clamp(4rem, 0.6rem + 11.5vw, 12rem);
  --color-bg: #0A0D14; --color-surface: #111621; --color-raised: #192030;
  --color-text: #E9EDF5; --color-muted: #9AA4B8; --color-dim: #6F7A91;
  --color-line: #222A3A; --color-accent: #4F7EF0; --color-accent-ink: #0A0D14;
  --color-accent-soft: #86A4FF; --color-accent-strong: #2F5BDB;
  --radius: 4px; --border-width: 1px; --shadow: none;
  --gutter: clamp(1.25rem, 4vw, 4rem);
  --content: min(84rem, 100% - 2 * var(--gutter));
  --measure: 62ch;
  --ease: cubic-bezier(0.23, 1, 0.32, 1); --dur: 600ms; --dur-fast: 160ms;
}
```

## Changelog
- 2026-12-20: created from Dark Cinematic + Big Type during intake, from the user's two reference screenshots.
- 2026-12-20: accent changed from ember #E36A35 to cobalt #4F7EF0 (user request).
- 2026-12-20: navy-tinted neutrals and a wider blue family (buttons, headline italics, sphere, statement band) after the user said the site read as black and white.
