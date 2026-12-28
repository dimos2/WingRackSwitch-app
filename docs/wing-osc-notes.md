# WING over OSC: what a live console shows

The utility's log with a WING wing-fullsize, firmware `3.1-0-g9f314617:release`, 2026-10-26.
OSC on UDP 2223, subscription `/*s`. WING answers: `,s` (text) or `,sff`/`,sfi`
(text, position 0…1, value).

## Link

- To the `/?` link check, firmware 3.1 answers with **the address `/*`**, not `/?`:
  `/*  "WING,10.0.1.5,WING-FOH,wing-fullsize,00000000000000,3.1-0-g9f314617:release"`.
  The utility accepts both addresses. It used to take this answer for an ordinary message, and
  button learning could "learn" it; then the button fired by itself every 8 seconds (the
  subscription renewal interval). Such bindings are cleared when the settings load.

## Channel select (Select)

`/$ctl/$stat/selidx  "2"  0.0133  1`: text with the number from one, position, strip number from
zero. `/cfg/mtr/$scopesrc` arrives at the same time with the same values, and on some pages also
`/cfg/rta/$src`. The index runs through: after 40 channels come other strips (strip 60 has the
value `59`). By default the utility listens to `/$ctl/$stat/selidx`, "CH 1" = 0.

The position `0.0133` at index 1 is 1/75, so there are 76 strips. The utility assumes they go in
WING order: CH 1–40 (indices 0–39), AUX 1–8 (40–47), BUS 1–16 (48–63), MAIN 1–4 (64–67),
MTX 1–8 (68–75). In the patch the row number is the strip number from one; names come from
`/ch|aux|bus|main|mtx/N/$name` (the name the console shows, see Custom link below). The order after the 40th channel is **not checked** on a live
console.

**Custom link** ("Link Customization to Source", `/ch/N/clink` and `/aux/N/clink`, 0/1; bus,
main and matrix have no `clink`). A linked channel shows the name, colour and icon of its input.
A Remora user on a WING Compact (2026-11-15) got "InCh 1", "InCh 2" instead of channel names
because of this. Checked live 2026-11-20 (WING Rack 3.1.2, aux 1 "PC" on input AUX 7 with an
empty name, clink switched on and back):
- `…/name` keeps the strip's **own** name ("PC") whether linked or not; it is not emptied.
- `…/$name` is the name the console **shows**: the own name without link, the source's name
  (`/io/in/<in/conn/grp>/<in/conn/in>/name`, here empty) with link. Every strip has it.
- With `/*s` the console pushes `…/$name` by itself on each change: clink on/off, the strip
  renamed, the linked source renamed. `$col` and `$icon` (shown colour and icon) come along.
- Renaming input AUX 7 was pushed as `/io/in/AUX/8/name`, one number higher; a query of
  `/io/in/AUX/7/name` returned the new name. Not looked into further.

So the utility reads and follows `…/$name`. A `.snap` file stores `clink` per channel
(`true`/`false`); there the shown name is taken from the input when it is set.

**Polling instead of subscribing.** Remora does not subscribe (the console has one `/*s`; a new
one pushes out Companion etc.); it asks for `/$ctl/$stat/selidx` five times a second and takes the
integer from the `,sfi` answer.

Fader layer switch: `/$ctl/layer/L/sel "2" 0.0476 1` (and `R`, `C`); user button page selection:
`/$ctl/user/sel`; the page on screen: `/$ctl/$stat/pageidx`.

## Custom Controls buttons

Presses are visible over OSC in MIDI and GPIO modes:

| Mode (`.../bu/mode`) | What arrives on press / release |
|---|---|
| `MIDINT`, `MIDINP` (MIDI Note), `MIDICCP`, `MIDICCT` (MIDI CC) | `/$ctl/user/user/1/bu/val  "127" 1 127` / `"0" 0 0` |
| `GPIO` | `/$ctl/gpio/1/gpstate  "1" 1 1` / `"0" 0 0` (the button toggles GPIO) |
| `DAWBTN` | presses not visible (checked 2026-10-27) |
| `DAWENC` | in the 10-27 log, after switching to this mode, `.../bu/val 127/0` arrived, but the mode switch may have missed the log; not certain |
| `SESSIONB` (label `SD-2 S1`) | presses not visible |
| `OTHER` | turns on a console function (TALK A → `/cfg/talk/A/$on`); the press itself is not visible |
| `SHOWCTL` ("SCN GO"), `SCENES` | GO recalls a show scene, see below; the button has `.../bu/action "GO"` |
| `FSTART`, `MIDIPGM` | not checked |

`user/1` is the button number in the layer, `bu` the upper button. Any reconfiguration sends text
messages `.../bu/mode "MIDINT"`, `.../bu/$fname "NOTE 1:0"`, `.../bu/note "1"`. So when learning,
the utility takes only messages with a number and only the press (not 0).

MIDI Note mode suits the "plugin / snapshot" buttons: `127`/`0` arrive over OSC. The console also
sends the MIDI message itself, so pick a channel/note nobody else listens to.

Both `…/mode` and `…/$fname` answer a query (2026-12-06, FW 3.1.2): an unassigned element gives
`"OFF"` and `""`. The utility takes an element as its own only in a MIDI mode with the `$fname`
it had when learned, and asks again after a connect and after a scene load.

## Custom Controls encoder

In `DAWMCU` mode (`/$ctl/user/3/1/enc/mode "DAWMCU"`) the encoder sent no values over OSC.

In `MIDICC` mode (`.../enc/mode "MIDICC"`, `.../enc/$fname "CC 1:0"`) an absolute value 0…127
arrives on every step: `/$ctl/user/3/1/enc/val  "45" 0.3541 45`. At the ends the value stops at 0
and 127. The encoder press is not seen in the log.

## Shows and snapshots

Loading a snapshot file: `/$ctl/lib/$active "I:/DIMOS/18.10.snap"` followed by a full state dump
(hundreds of messages in ~0.2 s).

The `/$ctl/lib` node returns its field list on a query: `$scenes $actidx $active $actshow $action
$actionidx $activeid`. Checked on a live console 2026-10-27:

- Show load: `/$ctl/lib/$actshow "I:/1.show"` (closing the show gives `""`), `/$ctl/lib/$scenes ""`,
  `/$ctl/lib/$activeid "0"`.
What arrives on different actions (logs of 2026-10-27, message order as received):

| Action | `lib` messages |
|---|---|
| Scene recall from the screen | `$actidx "2" 0.5 2`, `$active "I:/2.snap"`, then the changed parameters |
| GO (`SHOWCTL` button "SCN GO" or the screen) | `$action "GO"`, `$actidx`, `$active`, `$action "IDLE"`; the button also gets `.../bu/action "GO"` |
| GO on the last scene | only `$action "GO"`, `"IDLE"` |
| Add a scene | `$active "I:/5.snap"`, `$scenes "1"`, `$actidx` (the new scene's position), no parameters |
| Load a separate `.snap` | `$active`, `$scenes "1"`, `$actidx "0"` |
| Save a scene, save a show | nothing |
| Overwrite an existing scene (touch screen) | `$active` with that scene and nothing else (2026-11-19, WING Rack FW 3.1.2) |
| Save a new scene, no show (touch screen) | `$active` with the new scene and nothing else (2026-11-20, FW 3.1.2) |
| Overwrite the active scene with itself | nothing (2026-11-20, FW 3.1.2) |
| Load a scene, no show (touch screen) | the changed values and labels, then `$active` 30–60 ms after the last of them (2026-11-20, FW 3.1.2) |
| Load the scene that is already active | the changed values and labels, **no** `$active` (2026-11-20, FW 3.1.2) |
| Load / close a show | `$actshow "I:/1.show"` / `""` |

- `$actidx` is the position in the show list from zero. It changes without a recall too: once GO
  sent only `$action "GO"` and `$actidx` without `$active` and without parameter changes; when
  the list is edited, `$actidx` jumps together with `$scenes`.
- The position (the second `,sfi` field) is computed from different scene counts (`"2" 1.0`,
  `"3" 0.75`); take the integer (the third field).
- `$active` on a repeated recall of the same scene sometimes arrives and sometimes does not (GO
  at 18:09:43 did not send it).
- A scene recall loads Custom Controls too: a button set up after the scene was saved becomes
  `OFF` after the recall (`.../bu/mode "OFF"`). Buttons for the utility must be saved in all scenes.
- `$actidx` arrives only on a change. A recall from the scene screen when `$actidx` already
  matched sent one `$active "I:/1.snap"` and parameters. A repeated recall of the same scene sent
  only `$actidx "1"` (0 → 1), without `$active` and without parameters. Scrolling the scene list
  sends `$scenes "2"` and `$actidx "1"` with the same values many times.
- The same `1.snap` in one show was at both `$actidx` 1 and 0 (the list was edited in between).
- Bottom line: `$actidx` is the state of the library screen, not the number of the recalled
  scene. A recall is reliably visible only through `$active` (the scene file name), but adding a
  scene and overwriting an existing one send it too.
- Telling a save from a load: a load sends the scene's values with `$active`, a save sends
  `$active` alone. The order differs between logs (2026-10-27: `$active` first; 2026-11-20: values
  first), so the utility looks at the 150 ms before it and the 300 ms after it: values that
  came once are the scene's (a load), an address repeated is a hand on a fader and does not count,
  nor do `$scenes`/`$actidx` after `$active` (a scene added); `$action "GO"` or `$actidx` before it
  is a load. When it is unclear, the snapshot is neither recalled nor stored (`SceneTraffic.swift`,
  `SceneTraffic.cs`).
- Without a show `$actidx` = 0, `$actshow` = `""`, `$action` = `"IDLE"`.

So the utility matches scenes by name: it listens to `/$ctl/lib/$active` and
recalls the SuperRack snapshot with the scene file's name (optionally creating it with
`InsertSnapshot`).

## Other

- A query of a node without arguments returns the list of child nodes, e.g. `/$ctl` →
  `$stat cfg layer user gpio safes daw midi osc lib $globals`; `/$ctl/user/1/1` → `led col enc bu bd`.

- Mute groups: `/mgrp/N/mute`, and for each channel of the group `/ch/N/$mute "2"` (muted by the group).
- DAW mode: `/$ctl/daw/on`, `/$ctl/daw/$on`, `/$ctl/daw/emul "MCU"|"HUI"`, `/$ctl/daw/conn "USB"|"DIN"`.

## From the "WING Remote Protocols" V3.1.0 documentation

P.-G. Maillot, for firmware 3.1 (`BEHWINGCOMPACT-WING-Remote-Protocols.pdf`, published with
Behringer's permission). Of this section only what is marked above is checked on a live console.

**Library** (p. 90):

| Address | Type | Per the documentation |
|---|---|---|
| `/$ctl/lib/$scenes` | S, RO | scene names of the open show; a normal query returns only the first, the whole list is `/$ctl/lib ,s "?"` |
| `/$ctl/lib/$actidx` | I, RO | the loaded scene's number, 0 if no show scene is loaded (live it changes without a load too, see above) |
| `/$ctl/lib/$active` | S, RO | the active scene's name, e.g. `I:SHOW2/scene_1.snap` |
| `/$ctl/lib/$actshow` | S, RO | the open show |
| `/$ctl/lib/$action` | S | `IDLE`, `GO`, `GOPREV`, `GONEXT`, `PREV`, `NEXT`, `GOTAG`; a write executes the show command |
| `/$ctl/lib/$actionidx` | I | the scene number (or the tag for `GOTAG`) for `GO`; for `NEXT`/`PREV` with `GO` it must be 0 |
| `/$ctl/lib/$activeid` | I, RO | the active scene's tag |

So the utility could switch WING scenes itself (not checked).

**Custom Controls protection** (pp. 231, 238): "a scene load may overwrite the CC buttons": take
CC out of the scene's Scope or turn on Global Safes for CC. Over OSC: `/$ctl/safes/custom`, a
string of up to 31 characters, `+` protected, space not (which character maps to which element
is not checked). Next to it `/$ctl/safes/area/LEFT|CENTER|RIGHT|…` (layers), `/$ctl/safes/setup`,
`/$ctl/safes/ch` etc. Safes act on snap/snip loads and on all GOs; RESTORE and INITIALIZE ignore
them.

**Link** (pp. 16, 92): one OSC subscription per console, living 10 s. The native binary protocol
is TCP 2222, up to 16 clients (24 on p. 16), a C library wapi: https://x32ram.com/wapi. Through it
the utility would not take the subscription away from other OSC programs.

**Subscription kinds** (p. 30): the subscription goes to whoever asked last; renew it sooner than
10 s.
- `/*s~`: OSC events as a `,sfi`/`,sff` triple (the utility subscribes this way).
- `/*S~`: as one argument in the native type (`,i`, `,f`, `,s`); such a message can be sent back
  to the console unchanged.
- `/*b~`: events in the native protocol's binary format.
- `/%PORT/*s~` (and likewise `*S~`, `*b~`): events go to port `PORT` of the same IP instead of the
  port the request came from.

**Read-only OSC** (p. 90): `/$ctl/osc/ronly` 0..1 (lower case, as in the libwing property table).
With `1`, per the documentation, the console does not accept OSC writes: the utility could neither
switch ALT nor light buttons. Not checked on the console.

The document is checked against revision `WING_Remote-Protocols-3.1-03.pdf` (2026-11-16): the
addresses and pages written above match.

**Scenes over MIDI** (p. 232): Program Change on channel 7 recalls a scene by number, on channel
8 by tag `#1…#128` (Bank MSB for larger ones), channel 9: PC 1 GO, 2 PREV, 3 NEXT, 4 GO PREV,
5 GO NEXT. Needs SETUP → MIDI REMOTE CONTROL → SCENE CHANGE / SHOW CONTROL turned on.

**Custom Controls encoder**: modes `OFF, FDR, PAN, DCA, SSND, FSND, FX, DAWMCU, MON, MIDICC,
SD A, SD B` (p. 22). Elements have writable `name`, `led`, `col`; the utility could write the
plugin or rack name to the Custom Controls display (not checked).

**Patch and ALT for the virtual soundcheck** (per the documentation; **not checked on a live
console**):

| Address | What | Utility |
|---|---|---|
| `/io/out/<group>/N/grp`, `/in` | output source: input group (`A`, `LCL`, `MOD`…) and number; `OFF` means the output is unused | reads for MOD, CRD and USB (48); Soundcheck writes `grp` = the recording's group, `in` = X+k−1 |
| `/io/in/<group>/N/name`, `/mode`, `/col` | input name, `M` or `ST` (the odd input of a stereo pair), colour 1…12 | reads |
| `/ch/N/in/conn/grp`, `/in`, `/altgrp`, `/altin` | the channel's main and alternate (ALT) source | reads `grp`, `in`; Soundcheck writes them |
| `/ch/N/in/set/altsrc` | the channel listens to ALT | reads: a channel on ALT stops the enter |
| `/ch/N/in/set/srcauto`, `/aux/N/in/set/srcauto` | the channel in the Auto Input Select grid (`ch` confirmed by comparing scenes 2026-11-08, `aux` by analogy) | — |
| `/io/altsw` | the global Main/Alt switch (SETUP → Audio → Input Select) | switches only the channels marked in Auto Input Select (checked in WING Edit 2026-11-08) |
| `/io/autoaltovr` | Global Input Select Override, 0..1 (p. 40; `true` in all scenes). Apparently decides whether Main/Alt switches all channels or only those marked in Auto Input Select | find out on the console |

**Auto Input Select** (SETUP → Audio): a channel grid. A marked (yellow) channel is switched by
the global Main/Alt to its ALT; an unmarked (grey) one stays on the main source. Checked in WING
Edit 2026-11-08; sound not checked. The channel cell is `/ch/N/in/set/srcauto`: in scenes
test1 → test2 marking channels 1 and 2 changed only `ch/1|2/in/set/srcauto` (`tools/snap_diff.py`).
Not checked over OSC (writing through the subscription) yet.

In a `.snap` scene the same lives in `ae_data.io.out`, `ae_data.io.in`, `ae_data.ch.N.in.conn|set`,
`ae_data.io.altsw|autoaltovr`. So a scene recall brings back both the patch and `altsw`. The
console apparently returns numbers as `,sfi` (text, float, int), like names and Select.
`tools/wing_sim.py` answers exactly that way and takes the patch from `--snap`.

**Custom Controls button light** (checked 2026-11-11 on a WING Rack):
- `…/bu/led` and `…/bd/led` do not exist; the console does not answer them.
- `/$ctl/user/U/N/led 1` lights the blue strip of the whole element, not the button.
- The button is lit by its value: `…/bd/val 127` on, `0` off. In `MIDICCT` (toggle) it works both
  ways. In `MIDICCP` (push) the button lights but goes dark after a press: the release writes `0`.
- No echo of a `val` write is seen by subscribed clients (preliminary).
- A push button the utility keeps at 127: a press does not change the value, the console sends
  only the `0` of the release (2026-11-18, 2026-11-19).

The utility writes 127/0 to the `…/val` of the Soundcheck button and REAPER Play/Record. It asks
for the button mode through `…/mode`: in `MIDICCT` and `MIDINT` a press is any change of value
(`0` included); in the others a `0` after the console's own `127` is a release, after which the
utility writes 127 again if the button should be lit, and a `0` with no `127` from the console
while the button is lit is a press. Our own value coming back within 0.3 s is not a press.
