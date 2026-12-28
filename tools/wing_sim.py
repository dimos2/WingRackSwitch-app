#!/usr/bin/env python3
"""Behringer WING OSC simulator: check the utility without a console.

Answers network discovery (UDP 2222, "WING?"), "/?" and the "/*s" subscription (UDP 2223), queries
for channel names, show and scene. Sends messages the way a live console with firmware 3.1 does
(see docs/wing-osc-notes.md). Commands are typed in the terminal; "help" lists them.

    python3 tools/wing_sim.py [--ip 10.0.1.20] [--channels 40]
"""

import argparse
import json
import shlex
import socket
import struct
import threading
import time

DISCOVERY_PORT = 2222
OSC_PORT = 2223

BUTTON = "/$ctl/user/user/{}/bu/val"
ENCODER = "/$ctl/user/3/1/enc/val"
ENCODER_NAME = "/$ctl/user/3/1/enc/name"
TEMPO_ENCODER = "/$ctl/user/3/2/enc/val"
# What a scene stores for the Custom Controls encoder: a scene recall sends this after "$active".
SCENE_ENCODER = 43
SCENE_LABEL = "Elgtr2"

NAMES = ["Kick", "Snare", "Hat", "Tom 1", "Tom 2", "OH L", "OH R", "Bass",
         "Gtr L", "Gtr R", "Keys L", "Keys R", "Vox 1", "Vox 2", "Vox 3", "Talk"]

# Strips in "/$ctl/$stat/selidx" order: OSC node and how many. The strip number runs through, from one.
STRIPS = [("ch", 40), ("aux", 8), ("bus", 16), ("main", 4), ("mtx", 8)]
BUS_NAMES = {("bus", 1): "Drums", ("bus", 2): "Vox Bus", ("main", 1): "Main LR", ("mtx", 1): "Fill"}


def strip_number(node: str, n: int) -> int:
    first = 1
    for name, count in STRIPS:
        if name == node:
            if not 1 <= n <= count:
                raise ValueError
            return first + n - 1
        first += count
    raise ValueError


def is_button_val(address: str) -> bool:
    return address.startswith("/$ctl/user/") and (address.endswith("/bu/val") or address.endswith("/bd/val"))


def is_button_name(address: str) -> bool:
    return address.startswith("/$ctl/user/") and (address.endswith("/bu/name") or address.endswith("/bd/name"))


def strip_arg(rest):
    """"5" → (ch, 5), "bus 3" → (bus, 3); also returns the remaining arguments."""
    if rest[0].isdigit():
        return ("ch", int(rest[0])), rest[1:]
    node = rest[0].lower()
    strip_number(node, int(rest[1]))
    return (node, int(rest[1])), rest[2:]

HELP = """\
  sel N            Select channel N (1…); sel aux|bus|main|mtx N: Select on another strip
  show NAME        open show NAME.show        close   close the show
  scene NAME       recall scene NAME.snap (encoder {scene_enc} and label "{scene_label}" come with it)
  bt N             press and release Custom Controls button N ({btn}): 127, then 0
  press N          press button N the way the console does in its mode: push gives 127 and 0, only 0 at val 127;
                   toggle (MIDICCT) flips val 0⇄127
  bmode N MODE     button N mode: MIDICCP (push, default) or MIDICCT (toggle)
  enc ±K           turn the encoder K steps ({enc})
  enc2 ±K [MS]     turn the second (tempo) encoder K steps, MS between clicks (200) ({enc2})
  name N NAME      rename channel N (or name bus N NAME)
  raw ADDR [args]  send anything (numbers become int/float, the rest text)
  quiet            stop answering "/?" (simulates losing the console); again to resume
  snap FILE        take the patch (outputs, inputs, channel ALT) from a .snap scene
  io [FILTER]      show the patch: /io/… and /ch/…/in/… addresses with current values
  set ADDR VALUE   change a patch value "on the console" (goes to the subscriber)
  help, quit""".format(btn=BUTTON.format("N"), enc=ENCODER, enc2=TEMPO_ENCODER,
                  scene_enc=SCENE_ENCODER, scene_label=SCENE_LABEL)


def default_io():
    """A small patch without a scene: MOD 1…8 ← A1…8, names as the channels, MOD 1/2 stereo."""
    io = {}
    for n in range(1, 9):
        io[f"/io/out/MOD/{n}/grp"] = "A"
        io[f"/io/out/MOD/{n}/in"] = n
        io[f"/io/in/A/{n}/name"] = NAMES[n - 1]
        io[f"/io/in/A/{n}/mode"] = "ST" if n <= 2 else "M"
        io[f"/io/in/A/{n}/col"] = 7
    for n in range(9, 65):
        io[f"/io/out/MOD/{n}/grp"] = "OFF"
        io[f"/io/out/MOD/{n}/in"] = 1
    for n in range(1, 65):
        io[f"/io/out/CRD/{n}/grp"] = "OFF"
        io[f"/io/out/CRD/{n}/in"] = 1
    for n in range(1, 49):
        io[f"/io/out/USB/{n}/grp"] = "OFF"
        io[f"/io/out/USB/{n}/in"] = 1
    for n in range(1, 41):
        io.update({f"/ch/{n}/in/conn/grp": "A", f"/ch/{n}/in/conn/in": n, f"/ch/{n}/in/conn/altgrp": "OFF",
                   f"/ch/{n}/in/conn/altin": 1, f"/ch/{n}/in/set/altsrc": 0, f"/ch/{n}/in/set/srcauto": 0})
    io["/io/altsw"] = 0
    io["/io/autoaltovr"] = 1
    playback_modes(io)
    return io


def playback_modes(io):
    """Modes of the module, card and USB inputs the playback comes back on; mono unless the scene says so."""
    for group, count in (("MOD", 64), ("CRD", 64), ("USB", 48)):
        for n in range(1, count + 1):
            io.setdefault(f"/io/in/{group}/{n}/mode", "M")


def snap_io(path):
    """Patch from a WING scene: the ae_data tree mirrors the OSC addresses."""
    ae = json.load(open(path, encoding="utf-8"))["ae_data"]
    io = {}
    for group, outs in ae["io"]["out"].items():
        for n, c in outs.items():
            io[f"/io/out/{group}/{n}/grp"] = c.get("grp", "OFF")
            io[f"/io/out/{group}/{n}/in"] = c.get("in", 1)
    for group, ins in ae["io"]["in"].items():
        for n, d in ins.items():
            for key in ("name", "mode", "col"):
                if key in d:
                    io[f"/io/in/{group}/{n}/{key}"] = d[key]
    for n, ch in ae["ch"].items():
        conn, st = ch["in"]["conn"], ch["in"]["set"]
        for key in ("grp", "in", "altgrp", "altin"):
            io[f"/ch/{n}/in/conn/{key}"] = conn.get(key)
        io[f"/ch/{n}/in/set/altsrc"] = int(bool(st.get("altsrc")))
        io[f"/ch/{n}/in/set/srcauto"] = int(bool(st.get("srcauto")))
    io["/io/altsw"] = int(bool(ae["io"].get("altsw")))
    io["/io/autoaltovr"] = int(bool(ae["io"].get("autoaltovr")))
    playback_modes(io)
    return io


def value_args(v):
    """How WING answers: a number as ",sfi" (text, float, int), text as ",s"."""
    if isinstance(v, bool):
        v = int(v)
    if isinstance(v, (int, float)):
        return (str(v), float(v), int(v))
    return (str(v),)


def pad(b: bytes) -> bytes:
    return b + b"\0" * (4 - len(b) % 4)


def encode(address: str, *args) -> bytes:
    tags, data = ",", b""
    for a in args:
        if isinstance(a, bool):
            tags += "T" if a else "F"
        elif isinstance(a, int):
            tags, data = tags + "i", data + struct.pack(">i", a)
        elif isinstance(a, float):
            tags, data = tags + "f", data + struct.pack(">f", a)
        else:
            tags, data = tags + "s", data + pad(str(a).encode())
    return pad(address.encode()) + pad(tags.encode()) + data


def decode(packet: bytes):
    def string(pos):
        end = packet.index(b"\0", pos)
        return packet[pos:end].decode(errors="replace"), (end // 4 + 1) * 4

    address, pos = string(0)
    if pos >= len(packet) or packet[pos:pos + 1] != b",":
        return address, []
    tags, pos = string(pos)
    args = []
    for t in tags[1:]:
        if t == "i":
            args.append(struct.unpack_from(">i", packet, pos)[0]); pos += 4
        elif t == "f":
            args.append(round(struct.unpack_from(">f", packet, pos)[0], 4)); pos += 4
        elif t == "s":
            s, pos = string(pos); args.append(s)
        elif t in "TF":
            args.append(t == "T")
    return address, args


def local_ip() -> str:
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        s.connect(("10.255.255.255", 1))
        return s.getsockname()[0]
    except OSError:
        return "127.0.0.1"
    finally:
        s.close()


def stamp() -> str:
    return time.strftime("%H:%M:%S")


class Wing:
    def __init__(self, ip: str, channels: int):
        self.ip = ip
        self.channels = channels
        self.names = {("ch", n): NAMES[n - 1] if n <= len(NAMES) else "" for n in range(1, channels + 1)}
        for node, count in STRIPS[1:]:
            for n in range(1, count + 1):
                self.names[(node, n)] = BUS_NAMES.get((node, n), "")
        self.show = ""
        self.scene = ""
        self.scene_idx = 0
        self.encoder = 64
        self.encoder2 = 64
        self.label = ""
        # Custom Controls button labels ("…/bu/name", "…/bd/name"); "BTN N" until set.
        self.button_labels = {}
        # Custom Controls button values and modes by "…/val" address; push mode by default.
        self.button_vals = {}
        self.button_modes = {}
        self.quiet = False
        # Patch: outputs, inputs, channel ALT, by OSC address.
        self.io = default_io()
        self.client = None  # (ip, port) of whoever last subscribed or asked
        self.osc = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.osc.bind(("", OSC_PORT))
        self.disc = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.disc.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
        self.disc.bind(("", DISCOVERY_PORT))

    @property
    def info(self) -> str:
        return f"WING,{self.ip},SIM,wing-fullsize,SIM0000000001,3.1-0-sim:release"

    # ------------------------------------------------------------ network

    def serve_discovery(self):
        while True:
            data, addr = self.disc.recvfrom(1024)
            if data.startswith(b"WING?"):
                self.disc.sendto(self.info.encode(), addr)
                print(f"\r{stamp()}  discovery from {addr[0]}: answered\n> ", end="", flush=True)

    def serve_osc(self):
        while True:
            data, addr = self.osc.recvfrom(4096)
            try:
                address, args = decode(data)
            except (ValueError, IndexError, struct.error):
                continue
            if self.client != addr:
                print(f"\r{stamp()}  client {addr[0]}:{addr[1]}\n> ", end="", flush=True)
            self.client = addr
            self.handle(address, args, addr)

    def reply(self, addr, address, *args):
        self.osc.sendto(encode(address, *args), addr)

    def handle(self, address, args, addr):
        if address == "/?":
            if not self.quiet:
                self.reply(addr, "/*", self.info)  # FW 3.x answers with the address "/*"
            return
        if address == "/*s":
            return
        if args:
            # The utility sets something: encoder centre, a label etc.
            if address == ENCODER and isinstance(args[0], (int, float)):
                self.encoder = int(args[0])
            elif address == TEMPO_ENCODER and isinstance(args[0], (int, float)):
                self.encoder2 = int(args[0])
            elif address == ENCODER_NAME and isinstance(args[0], str):
                self.label = args[0]
            elif is_button_name(address) and isinstance(args[0], str):
                self.button_labels[address] = args[0]
            elif is_button_val(address) and isinstance(args[0], (int, float)):
                self.button_vals[address] = int(args[0])
                # Like the live console: a written button value comes back to the subscriber.
                self.reply(addr, address, str(int(args[0])), float(args[0]) / 127, int(args[0]))
            elif address in self.io:
                old = self.io[address]
                # Like the live console: with ALT AUTO the channel follows the global ALT switch
                # and a write to its own is ignored.
                if not (address.endswith("/in/set/altsrc") and self.io.get(address[:-6] + "srcauto")):
                    self.io[address] = args[0] if isinstance(old, str) else int(float(args[0]))
                # Like the live console: an input's mode belongs to its pair, so 31 and 32 change together.
                parts = address.split("/")
                if len(parts) == 6 and parts[1:3] == ["io", "in"] and parts[5] == "mode" and parts[4].isdigit():
                    n = int(parts[4])
                    pair = f"/io/in/{parts[3]}/{n + 1 if n % 2 else n - 1}/mode"
                    if pair in self.io:
                        self.io[pair] = self.io[address]
                        self.reply(addr, pair, *value_args(self.io[pair]))
                # The console reports every change to the subscriber, including those made over OSC.
                self.reply(addr, address, *value_args(self.io[address]))
            print(f"\r{stamp()}  ← {address}  {' '.join(map(repr, args))}\n> ", end="", flush=True)
            return
        # A value query
        if address in self.io:
            self.reply(addr, address, *value_args(self.io[address]))
            return
        parts = address.split("/")
        # "…/$name" is the name the console shows; without Custom link (clink) it equals "…/name".
        if len(parts) == 4 and parts[3] in ("name", "$name"):
            try:
                key = (parts[1], int(parts[2]))
            except ValueError:
                return
            if key in self.names:
                self.reply(addr, address, self.names[key])
        elif address == "/$ctl/lib/$actshow":
            self.reply(addr, address, self.show_path())
        elif address == "/$ctl/lib/$active":
            self.reply(addr, address, self.scene_path())
        elif address == ENCODER_NAME:
            self.reply(addr, address, self.label)
        elif is_button_name(address):
            self.reply(addr, address, self.button_labels.get(address, f"BTN {address.split('/')[-3]}"))
        elif address.startswith("/$ctl/user/") and address.endswith("/mode"):
            self.reply(addr, address, self.button_modes.get(address[:-4] + "val", "MIDICCP"))
        elif is_button_val(address):
            v = self.button_vals.get(address, 0)
            self.reply(addr, address, str(v), v / 127, v)
        else:
            print(f"\r{stamp()}  ? {address} (unknown, staying silent)\n> ", end="", flush=True)

    def push(self, address, *args):
        if self.client is None:
            print("  the utility has not connected yet: nobody to send to")
            return
        self.reply(self.client, address, *args)
        print(f"  → {address}  {' '.join(map(repr, args))}")

    # ------------------------------------------------------------ console messages

    def show_path(self):
        return f"I:/{self.show}.show" if self.show else ""

    def scene_path(self):
        return f"I:/{self.scene}.snap" if self.scene else ""

    @staticmethod
    def sfi(n: int, top: int):
        return (str(n), round(n / top, 4) if top else 0.0, n)

    def select(self, node: str, n: int):
        strip = strip_number(node, n)
        idx = strip - 1  # "/$ctl/$stat/selidx": text from one, position, strip number from zero
        self.push("/$ctl/$stat/selidx", str(strip), round(idx / 75, 4), idx)

    def load_show(self, name: str):
        self.show = name
        self.push("/$ctl/lib/$actshow", self.show_path())
        self.push("/$ctl/lib/$scenes", "")
        self.push("/$ctl/lib/$activeid", "0")

    def recall_scene(self, name: str):
        self.scene = name
        self.scene_idx += 1
        self.push("/$ctl/lib/$actidx", *self.sfi(self.scene_idx, 4))
        self.push("/$ctl/lib/$active", self.scene_path())
        self.encoder = SCENE_ENCODER
        self.push(ENCODER, *self.sfi(self.encoder, 127))
        self.label = SCENE_LABEL
        self.push(ENCODER_NAME, self.label)

    def button(self, address: str):
        self.push(address, "127", 1.0, 127)
        time.sleep(0.08)
        self.push(address, "0", 0.0, 0)

    def press(self, address: str):
        """A press the way the console sends it in the button's mode (checked on a WING Rack 2026-11-18)."""
        v = self.button_vals.get(address, 0)
        if self.button_modes.get(address, "MIDICCP") == "MIDICCT":
            v = 0 if v else 127
            self.button_vals[address] = v
            self.push(address, str(v), v / 127, v)
            return
        if v != 127:
            self.push(address, "127", 1.0, 127)
            time.sleep(0.08)
        # A lit push button does not change its value: only the release 0 arrives.
        self.button_vals[address] = 0
        self.push(address, "0", 0.0, 0)

    def turn(self, steps: int):
        step = 1 if steps > 0 else -1
        for _ in range(abs(steps)):
            self.encoder = max(0, min(127, self.encoder + step))
            self.push(ENCODER, *self.sfi(self.encoder, 127))
            time.sleep(0.03)

    def turn2(self, steps: int, pause: float):
        step = 1 if steps > 0 else -1
        for _ in range(abs(steps)):
            self.encoder2 = max(0, min(127, self.encoder2 + step))
            self.push(TEMPO_ENCODER, *self.sfi(self.encoder2, 127))
            time.sleep(pause)

    def rename(self, node: str, n: int, name: str):
        self.names[(node, n)] = name
        self.push(f"/{node}/{n}/name", name)
        self.push(f"/{node}/{n}/$name", name)


def parse_arg(s: str):
    for kind in (int, float):
        try:
            return kind(s)
        except ValueError:
            pass
    return s


def main():
    ap = argparse.ArgumentParser(description="WING OSC simulator")
    ap.add_argument("--ip", default=local_ip(), help="address to report in the discovery answer")
    ap.add_argument("--channels", type=int, default=40)
    ap.add_argument("--snap", help="take the patch from a WING scene (.snap)")
    opt = ap.parse_args()

    wing = Wing(opt.ip, opt.channels)
    if opt.snap:
        wing.io = snap_io(opt.snap)
    threading.Thread(target=wing.serve_discovery, daemon=True).start()
    threading.Thread(target=wing.serve_osc, daemon=True).start()
    print(f"WING simulator on {opt.ip}, OSC {OSC_PORT}, discovery {DISCOVERY_PORT}. "
          "In the utility: \"Find on network\" or this IP.\n" + HELP)

    while True:
        try:
            line = input("> ").strip()
        except (EOFError, KeyboardInterrupt):
            print()
            break
        if not line:
            continue
        try:
            cmd, *rest = shlex.split(line)
        except ValueError as e:
            print(" ", e)
            continue
        text = " ".join(rest)
        try:
            if cmd == "sel":
                wing.select(*strip_arg(rest)[0])
            elif cmd == "show":
                wing.load_show(text)
            elif cmd == "close":
                wing.load_show("")
            elif cmd == "scene":
                wing.recall_scene(text)
            elif cmd == "bt":
                wing.button(BUTTON.format(int(rest[0])))
            elif cmd == "press":
                wing.press(BUTTON.format(int(rest[0])))
            elif cmd == "bmode":
                wing.button_modes[BUTTON.format(int(rest[0]))] = rest[1]
                print(f"  button {rest[0]}: {rest[1]}")
            elif cmd == "enc":
                wing.turn(int(rest[0]))
            elif cmd == "enc2":
                wing.turn2(int(rest[0]), int(rest[1]) / 1000 if len(rest) > 1 else 0.2)
            elif cmd == "name":
                (node, n), tail = strip_arg(rest)
                wing.rename(node, n, " ".join(tail))
            elif cmd == "raw":
                wing.push(rest[0], *map(parse_arg, rest[1:]))
            elif cmd == "snap":
                wing.io = snap_io(text)
                print(f"  patch from {text}: {len(wing.io)} values")
            elif cmd == "io":
                if rest:
                    shown = [a for a in wing.io if rest[0] in a]
                else:
                    # Without a filter, only used outputs: "grp" not OFF, and their "in".
                    used = {a[:-4] for a, v in wing.io.items() if a.startswith("/io/out/") and a.endswith("/grp") and v != "OFF"}
                    shown = [a for a in wing.io if a.rsplit("/", 1)[0] in used]
                for a in sorted(shown):
                    print(f"  {a}  {wing.io[a]!r}")
            elif cmd == "set":
                address = rest[0]
                if address not in wing.io:
                    print("  no such address in the patch")
                else:
                    old = wing.io[address]
                    wing.io[address] = rest[1] if isinstance(old, str) else int(rest[1])
                    wing.push(address, *value_args(wing.io[address]))
            elif cmd == "quiet":
                wing.quiet = not wing.quiet
                print("  silent on \"/?\"" if wing.quiet else "  answering again")
            elif cmd in ("quit", "exit", "q"):
                break
            elif cmd == "help":
                print(HELP)
            else:
                print("  unknown command, help lists them")
        except (IndexError, ValueError):
            print("  missing argument, help lists them")


if __name__ == "__main__":
    main()
