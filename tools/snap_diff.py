#!/usr/bin/env python3
"""Difference of two WING scenes (.snap): which addresses changed.

The ae_data tree mirrors the OSC addresses, so the difference shows right away what to write over OSC.
Save a scene, change one setting on the console or in WING Edit, save again, compare:

    python3 tools/snap_diff.py "before.snap" "after.snap" [--grep srcauto]
"""

import argparse
import json


def flat(node, prefix=""):
    if isinstance(node, dict):
        for k, v in node.items():
            yield from flat(v, f"{prefix}/{k}")
    else:
        yield prefix, node


def load(path):
    return dict(flat(json.load(open(path, encoding="utf-8"))["ae_data"]))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("before")
    ap.add_argument("after")
    ap.add_argument("--grep", help="show only addresses containing this string")
    a = ap.parse_args()
    x, y = load(a.before), load(a.after)
    changed = 0
    for address in sorted(x.keys() | y.keys()):
        if a.grep and a.grep not in address:
            continue
        old, new = x.get(address, "—"), y.get(address, "—")
        if old != new:
            print(f"{address}: {old} → {new}")
            changed += 1
    print(f"changed: {changed}")


if __name__ == "__main__":
    main()
