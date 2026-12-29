# NFB Accessibility Mod

A BepInEx mod for **Not For Broadcast** that makes the game playable with a screen reader (NVDA).

## Requirements

- Not For Broadcast for Windows. It's sold on Steam, GOG and Epic. The mod doesn't depend on a store, but only the Steam copy has been tested.
- [BepInEx 5.x](https://github.com/BepInEx/BepInEx/releases) installed in the Not For Broadcast game folder
- [NVDA](https://www.nvaccess.org/) running

## Installation

1. Copy `NFBAccessibility.dll` into:
   ```
   Not For Broadcast\BepInEx\plugins\
   ```
2. Copy `nvdaControllerClient64.dll` into the same `plugins\` folder.
3. Launch the game. NVDA will say **"Accessibility mod loaded."** when it is working.

---

## Controls

### Menu navigation (mod)

| Key | Action |
|-----|--------|
| Down Arrow | Move to next item |
| Up Arrow | Move to previous item |
| Left / Right Arrow | Adjust a slider value |
| Enter | Activate the focused item |
| Escape | Exit a text field |

### Broadcast room — game keys

| Key | Action |
|-----|--------|
| 1 / 2 / 3 / 4 | Switch camera feed (vision mix) |
| F1 | Sound mix left |
| F2 | Sound mix up |
| F3 | Sound mix right |
| F4 | Sound mix down |
| Space | Censor |
| Z | Advert A |
| X | Advert B |
| C | Advert C |
| Left Alt | Interference adjust |
| W / A / S / D | Look up / down / left / right |

### Broadcast room — mod keys

| Key | Action |
|-----|--------|
| F5 | Read all camera assignments aloud |
| F8 | Re-read all visible story and headline text |

### Tape system (mod)

| Key | Action |
|-----|--------|
| Shift + 0 | Count available tapes |
| Shift + 1–9 | Browse tapes (announces name and position) |
| Alt + 1 | Load selected tape into player slot 1 |
| Alt + 2 | Load selected tape into player slot 2 |
| Alt + 3 | Load selected tape into player slot 3 |

---

## What the mod does automatically

- **Camera lineup** — When the broadcast starts, NVDA reads who is on each camera: *"Jeremy, cameras 1, 3 and 4."*
- **Camera changes** — When a new guest or segment appears on a camera mid-broadcast, NVDA announces it.
- **Headline choices** — When the A/B story choice opens during a broadcast, NVDA reads both options: *"A: Worrying view of Advance Leaders. B: Positive view of Advance Leaders."* — announced at the exact moment the choice becomes available, every broadcast day.
- **Switches** — When you look at a switch, NVDA announces its current state. Press Enter to toggle it. Works for power switches, fan switches, and all interactive switches throughout the game.
- **Intercom / phone** — NVDA announces when the phone is ringing. Press Enter to answer.
- **Object hover** — Announces the name of objects as you look around the room (phone, power switch, tape rack, etc.)
- **Screen text** — Reads new on-screen text as it appears (day titles, loading tips, story panels).
- **Tape filter** — Only broadcast-room tapes appear in the tape browser; archive and decorative tapes are excluded.
- **Subtitle suppression** — Narrator and subtitle text already read aloud by game audio is not repeated by NVDA.

## License

The mod is under the [MIT license](https://github.com/shaysters/NFB-Accessibility/blob/master/LICENSE): you may use, change and share it, as long as the copyright notice and the license stay with it. Parts made by other people keep their own licenses.
