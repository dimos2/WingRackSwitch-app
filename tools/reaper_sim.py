#!/usr/bin/env python3
"""REAPER OSC surface simulator (Default pattern): check the utility's transport without REAPER.

Listens on the REAPER port (8000), takes /play, /stop, /record, /pause and /action <number>,
answers to the utility's port (9000) the way REAPER does: a bundle with /play, /record, /stop 1|0.
While "playing", sends /time once a second (the utility does not show it in the monitor).

    python3 tools/reaper_sim.py [--listen 8000] [--reply-ip 127.0.0.1] [--reply 9000]
"""

import argparse
import socket
import struct
import threading
import time
import functools

print = functools.partial(print, flush=True)

ACTIONS = {40157: "new marker", 40172: "previous marker", 40173: "next marker",
           40491: "unarm all tracks"}


def pad(b):
    return b + b"\0" * (4 - len(b) % 4)


def osc(address, *args):
    tags, data = ",", b""
    for a in args:
        if isinstance(a, float):
            tags += "f"
            data += struct.pack(">f", a)
        elif isinstance(a, int):
            tags += "i"
            data += struct.pack(">i", a)
        else:
            tags += "s"
            data += pad(a.encode())
    return pad(address.encode()) + pad(tags.encode()) + data


def bundle(*messages):
    out = pad(b"#bundle") + struct.pack(">Q", 1)
    for m in messages:
        out += struct.pack(">i", len(m)) + m
    return out


def parse(data):
    end = data.index(b"\0")
    address = data[:end].decode()
    pos = (end + 4) & ~3
    args = []
    if pos < len(data) and data[pos:pos + 1] == b",":
        tend = data.index(b"\0", pos)
        tags = data[pos + 1:tend].decode()
        pos = (tend + 4) & ~3
        for t in tags:
            if t == "i":
                args.append(struct.unpack(">i", data[pos:pos + 4])[0])
                pos += 4
            elif t == "f":
                args.append(struct.unpack(">f", data[pos:pos + 4])[0])
                pos += 4
            elif t == "s":
                send = data.index(b"\0", pos)
                args.append(data[pos:send].decode())
                pos = (send + 4) & ~3
    return address, args


class Reaper:
    def __init__(self, a):
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.bind(("0.0.0.0", a.listen))
        self.reply = (a.reply_ip, a.reply)
        self.playing = False
        self.recording = False
        self.pos = 0.0

    def state(self):
        p, r = int(self.playing), int(self.recording)
        self.sock.sendto(bundle(osc("/play", float(p)), osc("/record", float(r)), osc("/stop", float(1 - p))), self.reply)
        print(f"  → /play {p}  /record {r}")

    def tick(self):
        while True:
            time.sleep(1)
            if self.playing:
                self.pos += 1
                self.sock.sendto(bundle(osc("/time", float(self.pos))), self.reply)

    def run(self):
        threading.Thread(target=self.tick, daemon=True).start()
        print(f"REAPER simulator: listening on {self.sock.getsockname()[1]}, answering to {self.reply[0]}:{self.reply[1]}")
        while True:
            data, src = self.sock.recvfrom(65536)
            address, args = parse(data)
            print(f"← {address} {args}  ({src[0]}:{src[1]})")
            press = not args or args[0] != 0
            if address == "/play" and press:
                self.playing = True
            elif address == "/stop" and press:
                self.playing = self.recording = False
            elif address == "/pause" and press:
                self.playing = not self.playing
            elif address == "/record" and press:
                self.recording = not self.recording
                self.playing = self.playing or self.recording
            elif address == "/action" and args:
                print("  action", args[0], ACTIONS.get(int(args[0]), "?"))
                continue
            else:
                continue
            self.state()


if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    p.add_argument("--listen", type=int, default=8000, help="REAPER port the utility sends to")
    p.add_argument("--reply-ip", default="127.0.0.1")
    p.add_argument("--reply", type=int, default=9000, help="utility port for answers")
    try:
        Reaper(p.parse_args()).run()
    except KeyboardInterrupt:
        pass
