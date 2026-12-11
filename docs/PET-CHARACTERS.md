# Pet characters

The **Pet** widget draws a slime by default. It can draw a character of your own instead, from PNG frames in a folder
on the computer. Nothing has to be built or installed: the agent reads the folder, and the widget shows the animation
that fits what is going on.

## The folder

Put one folder per character in the `pets` folder next to `config.json`:

| System  | Folder |
|---------|--------|
| Windows | `%APPDATA%\PhoneBox\pets\<name>\` |
| Linux   | `~/.config/PhoneBox/pets/<name>/` |
| macOS   | `~/Library/Application Support/PhoneBox/pets/<name>/` |

The name is up to 40 characters: lower case ASCII letters, digits, `-` and `_`, starting with a letter or a digit
(`my-cat`, not `_cat`). Then type it in the widget's **Character** option. Leave the
option empty for the slime again.

Each frame is a PNG named `<animation>_<n>.png`, counted from 0: `idle_0.png`, `idle_1.png`, `thinking_0.png`… An
animation stops at the first missing number. All frames should be the same size; the widget scales them to fit and keeps
their proportions. Large frames cost memory on the phone or tablet: a few hundred pixels wide is plenty. A frame over
2048 pixels on a side is left out, and a long animation of large frames plays every second (or third…) frame at a
slower pace, so it lasts as long but fits in memory. With reduced motion or the e-ink mode on, each animation shows its
first frame.

## Animations

Only `idle` is needed. For everything else the widget tries the names below in order, and falls back to `idle`.

| What happens | Animations it looks for |
|---|---|
| Nothing to react to | `idle`, and now and then any `idle-…` (`idle-wave`, `idle-coffee`…) |
| An AI is thinking | `thinking`, `working` |
| It reads files | `reading`, `thinking` |
| It searches the web | `searching`, `reading`, `thinking` |
| It edits files or runs commands | `working`, `thinking` |
| It runs tests | `testing`, `working` |
| Tests passed | `celebrate`, `happy` |
| Tests failed | `sad`, `surprised` |
| A tool failed | `surprised`, `sad` |
| A session waits for you | `alert`, `surprised` |
| A turn finished | `happy`, `celebrate` |
| CI passed | `celebrate`, `happy` |
| CI failed, a quota is almost used up | `sad` |
| The computer is hot | `hot`, `surprised` |
| Something plays, or the Listen widget plays the computer's sound | `listening`, `music` |
| A tap | `love`, `happy` |
| Asleep | `sleeping` |

With **Show what it is doing** on, a caption above the character says what happens ("Reading…", "Tests passed!",
"Claude · Weekly: 92%"). Claude Code tells the agent each tool it uses through the Pet's own hook (**Settings › General › AI coding agent
permission prompts › Pet widget**, *Install hook*; not installed by default); Codex, Antigravity and the other tools
are read from their sessions.

## pet.json (optional)

A `pet.json` in the folder sets the pace and the transitions:

```json
{
  "fps": 6,
  "anchor": "bottom",
  "anims": { "working": { "fps": 8 } },
  "transitions": { "idle>listening": "headphones-on", "sleeping>*": "wake-up" }
}
```

- `fps`: frames per second for every animation (6 without it); `anims` sets it for one animation.
- `anchor`: `bottom` (the default) keeps the character's feet on the bottom edge; `center` centres it.
- `transitions`: an animation played once when the character moves from one animation to another. `a>b` is that move
  only, `a>*` any move out of `a`, `*>b` any move into `b`.

The widget fetches an animation's frames when it first needs them and keeps them while there is room. Change a frame and
the widget fetches it again on its next reload.

## Ready-made characters

- [Polvo](https://github.com/FabioCastilho/phonebox-pet-polvo): a pixel-art octopus with an animation for each state
  (CC0). Copy its `polvo` folder into `pets` and type `polvo` in the **Character** option.
