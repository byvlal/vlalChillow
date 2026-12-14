#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Offline byte-level map of WorldObjectState (opcode 204 / 0xcc) captures.

Reads the ``match_rx_<actor>_WorldObjectState_len<N>.bin`` dumps produced by
``server/Net/Match/Host/GameMatchHost.WorldObjects.cs`` (relay RX capture) and prints:

  1. inventory: actors, objectIds, record lengths, frame counts
  2. per-offset constant/variable map (computed on the mode length only — mixed
     lengths destroy column alignment, so the whole-set map is useless)
  3. annotated hexdump of the mode record (i32 / f32 at every 4-byte offset)
  4. common prefix / common suffix between the mode record of each version
  5. difflib byte-level alignment of those two records
  6. where the record length drifts inside a single object's own stream
  7. field hypotheses: f32 (smooth), i32/i16 (monotone, counter-like)
  8. structure probe: marker plane, tail anchor, 5-sample time ramp, ramp step

Usage:
    python3 tools/state-map/analyze.py /home/vlal/chillow-lab/captures

Read-only: only reads *.bin, writes nothing.
"""

from __future__ import annotations

import collections
import difflib
import glob
import math
import os
import re
import struct
import sys

# ---------------------------------------------------------------- known anchors
OPCODE_STATE = 0xCC  # MatchOpcode.WorldObjectState = 204
MARKER = bytes.fromhex("8b7cfd67")  # MatchSceneManagers.PawnState.Marker
MARKER_ALT = bytes.fromhex("702be212")  # second observed value at the same plane
BASE_TIME = 0.008299674  # MatchSceneManagers.PawnState.BaseTime
BASE_TIME_BYTES = bytes.fromhex("5bfb073c")
TAIL_TAG = bytes.fromhex("f1aa03")  # bytes after `02 02 4b <actor> 01`

ACTOR_LABELS = {
    "002": "client 2.1  (FuriousEffect87)",
    "003": "client 2.07 (SneekyKiller79)",
}

NAME_RE = re.compile(
    r"^(?P<ts>\d{8}_\d{6}_\d{4})_match_(?P<dir>rx|tx)_(?P<actor>\d{3})_"
    r"WorldObjectState(?P<relay>_relay)?_len(?P<len>\d+)\.bin$"
)


# ---------------------------------------------------------------- helpers
def hx(bs) -> str:
    return " ".join(f"{b:02x}" for b in bs)


def load(captures_dir: str):
    """-> {actor: [(ts, len, bytes), ...]} sorted by timestamp, rx only."""
    frames = collections.defaultdict(list)
    for path in glob.glob(os.path.join(captures_dir, "*.bin")):
        m = NAME_RE.match(os.path.basename(path))
        if not m or m.group("dir") != "rx":
            continue
        with open(path, "rb") as fh:
            body = fh.read()
        frames[m.group("actor")].append((m.group("ts"), len(body), body))
    for actor in frames:
        frames[actor].sort(key=lambda t: t[0])
    return frames


def label(actor: str) -> str:
    return ACTOR_LABELS.get(actor, f"actor {actor}")


def object_id(b: bytes) -> int:
    return b[2] | (b[3] << 8) if len(b) >= 4 else -1


def streams_by_object(frames):
    out = collections.defaultdict(list)
    for _ts, _n, b in frames:
        out[object_id(b)].append(b)
    return out


def f32(b: bytes, off: int) -> float:
    return struct.unpack_from("<f", b, off)[0]


def i32(b: bytes, off: int) -> int:
    return struct.unpack_from("<i", b, off)[0]


def i16(b: bytes, off: int) -> int:
    return struct.unpack_from("<h", b, off)[0]


def mode_length(frames):
    return collections.Counter(n for _t, n, _b in frames).most_common(1)[0][0]


def mode_frames(frames):
    L = mode_length(frames)
    return L, [b for _t, n, b in frames if n == L]


def common_prefix_suffix(a: bytes, b: bytes):
    n = min(len(a), len(b))
    p = 0
    while p < n and a[p] == b[p]:
        p += 1
    s = 0
    while s < n - p and a[len(a) - 1 - s] == b[len(b) - 1 - s]:
        s += 1
    return p, s


# ---------------------------------------------------------------- 1. inventory
def print_inventory(frames):
    print("=" * 78)
    print("1. INVENTORY")
    print("=" * 78)
    for actor in sorted(frames):
        fr = frames[actor]
        lens = collections.Counter(n for _t, n, _b in fr)
        ids = collections.Counter(object_id(b) for _t, _n, b in fr)
        opcodes = collections.Counter(b[1] for _t, _n, b in fr)
        flags = collections.Counter(b[0] for _t, _n, b in fr)
        mode_len, mode_n = lens.most_common(1)[0]
        print(f"\nactor {actor}  = {label(actor)}")
        print(f"  frames {len(fr)}   distinct lengths {len(lens)}   "
              f"range {min(lens)}..{max(lens)}   mode {mode_len} ({mode_n} frames)")
        print("  length histogram: "
              + ", ".join(f"{L}:{c}" for L, c in sorted(lens.items())))
        print("  objectIds: " + ", ".join(f"{i}:{c}" for i, c in sorted(ids.items())))
        print("  byte0 flags: " + ", ".join(f"0x{v:02x}:{c}" for v, c in sorted(flags.items())))
        print("  byte1 opcode: " + ", ".join(f"0x{v:02x}:{c}" for v, c in sorted(opcodes.items())))
        pos = collections.Counter(b.find(MARKER) for _t, _n, b in fr)
        print("  offset of 8b7cfd67 over all frames: "
              + ", ".join(f"{'-1(absent)' if k < 0 else k}:{c}"
                          for k, c in sorted(pos.items())))
        pos = collections.Counter(b.find(MARKER_ALT) for _t, _n, b in fr)
        print(f"  offset of alternate plane value 702be212: "
              + ", ".join(f"{'-1(absent)' if k < 0 else k}:{c}"
                          for k, c in sorted(pos.items())))


# ---------------------------------------------------------------- 2. offset map
def print_offset_map(frames, actor):
    total_all = len(frames)
    L, mf = mode_frames(frames)
    print(f"  mode length {L}B, {len(mf)} frames of {total_all} "
          f"({100.0 * len(mf) / total_all:.0f}% of the stream)")
    cols = [collections.Counter(b[o] for b in mf) for o in range(L)]

    rows = []
    run_start, run_kind, run_val = 0, None, None
    for off, cnt in enumerate(cols):
        kind, val = ("const", next(iter(cnt))) if len(cnt) == 1 else ("var", None)
        if run_kind is None:
            run_start, run_kind, run_val = off, kind, val
            continue
        if kind == run_kind and val == run_val:
            continue
        rows.append((run_start, off - 1, run_kind, run_val))
        run_start, run_kind, run_val = off, kind, val
    rows.append((run_start, L - 1, run_kind, run_val))

    for start, end, kind, val in rows:
        span = f"{start:3d}" if start == end else f"{start:3d}-{end:3d}"
        if kind == "const":
            print(f"  {span}  const 0x{val:02x} x{end - start + 1}B")
        else:
            distinct = max(len(cols[o]) for o in range(start, end + 1))
            print(f"  {span}  var   {end - start + 1}B, up to {distinct} values")


# ---------------------------------------------------------------- 3. annotated dump
def print_annotated(rec: bytes, title: str):
    print(f"  {title} ({len(rec)}B)")
    for base in range(0, len(rec), 16):
        chunk = rec[base:base + 16]
        print(f"   {base:3d}  {hx(chunk)}")
        ints = []
        floats = []
        for off in range(base, base + len(chunk), 4):
            if off + 4 > len(rec):
                ints.append("  ----  ")
                floats.append("   ----   ")
                continue
            ints.append(f"{i32(rec, off):>8d}")
            v = f32(rec, off)
            floats.append(f"{v:>9.4f}" if abs(v) < 1e6 else f"{v:>9.3e}")
        print(f"        i32: " + " ".join(ints))
        print(f"        f32: " + " ".join(floats))


# ---------------------------------------------------------------- 4/5. compare
def print_prefix_suffix(a: bytes, b: bytes, la: str, lb: str):
    p, s = common_prefix_suffix(a, b)
    print(f"  common prefix: {p} bytes   {hx(a[:p])}")
    print(f"  common suffix: {s} bytes   {hx(a[len(a) - s:])}")
    print("  divergent block:")
    print(f"    {la:>22} len {len(a) - p - s:3d}  [{p}..{len(a) - s})")
    print(f"      {hx(a[p:len(a) - s])}")
    print(f"    {lb:>22} len {len(b) - p - s:3d}  [{p}..{len(b) - s})")
    print(f"      {hx(b[p:len(b) - s])}")
    print(f"  block length delta {((len(b) - p - s) - (len(a) - p - s)):+d} B "
          f"(record {len(a)} -> {len(b)})")
    return p, s


def print_align(a: bytes, b: bytes, la: str, lb: str):
    sm = difflib.SequenceMatcher(None, a, b, autojunk=False)
    for tag, i1, i2, j1, j2 in sm.get_opcodes():
        if tag == "equal":
            if i2 - i1 <= 4:
                print(f"  eq      {i1:3d}..{i2 - 1:<3d} {j1:3d}..{j2 - 1:<3d}  {hx(a[i1:i2])}")
            else:
                print(f"  eq      {i1:3d}..{i2 - 1:<3d} {j1:3d}..{j2 - 1:<3d}  {i2 - i1:3d}B  "
                      f"{hx(a[i1:i1 + 6])} .. {hx(a[i2 - 4:i2])}")
        else:
            print(f"  {tag:7s} {i1:3d}..{i2 - 1:<3d} {j1:3d}..{j2 - 1:<3d}  "
                  f"{la}:{hx(a[i1:i2])}")
            print(f"  {'':7s} {'':3s}   {'':3s}  {'':3s}   {'':3s}  {lb}:{hx(b[j1:j2])}")


# ---------------------------------------------------------------- 6. length drift
def print_length_drift(frames, actor, limit=8):
    streams = streams_by_object(frames)
    best = max(streams.items(),
               key=lambda kv: len({len(b) for b in kv[1]}) * 1000 + len(kv[1]))
    oid, stream = best
    lens = {len(b) for b in stream}
    print(f"  object {oid}: {len(stream)} frames, {len(lens)} distinct lengths "
          f"{min(lens)}..{max(lens)}")
    if len(lens) < 2:
        print("  single length -> no drift")
        return
    base = max(stream, key=len)
    print(f"  base = longest frame ({len(base)} B)")
    pref = collections.Counter()
    suff = collections.Counter()
    for b in stream:
        p, s = common_prefix_suffix(b, base)
        pref[p] += 1
        suff[s] += 1
    print("  common-prefix vs base (top 5): " + ", ".join(f"{k}B x{v}" for k, v in pref.most_common(5)))
    print("  common-suffix vs base (top 5): " + ", ".join(f"{k}B x{v}" for k, v in suff.most_common(5)))
    per_len = {}
    for b in stream:
        per_len.setdefault(len(b), b)
    shown = sorted(per_len, key=lambda L: -len([1 for b in stream if len(b) == L]))[:limit]
    for L in sorted(shown):
        b = per_len[L]
        p, s = common_prefix_suffix(b, base)
        n = len([1 for x in stream if len(x) == L])
        print(f"    len {L:3d} x{n:<3d} prefix {p:3d} suffix {s:3d}  "
              f"diff [{p}..{L - s}) = {hx(b[p:L - s])}")


# ---------------------------------------------------------------- 7. hypotheses
def field_candidates(frames, min_stream=3):
    streams = streams_by_object(frames)
    total = len(frames)
    maxoff = min(n for _t, n, _b in frames)

    floats, ints32, ints16 = [], [], []
    for off in range(maxoff - 3):
        n = sum(1 for _t, nn, b in frames if nn > off + 3)
        if n < 0.4 * total:
            continue
        plausible = smooth = seen = distinct = 0
        deltas, sample = [], []
        for st in streams.values():
            vals = [f32(b, off) for b in st if len(b) > off + 3]
            if not vals:
                continue
            seen += 1
            plausible += sum(1 for v in vals if math.isfinite(v) and abs(v) < 2000)
            if len(set(vals)) > 1:
                distinct = 1
            if len(vals) >= min_stream and all(math.isfinite(v) for v in vals):
                d = [abs(vals[i + 1] - vals[i]) for i in range(len(vals) - 1)]
                nz = sum(1 for x in d if x > 0)
                if nz >= 2 and max(d) < 50 and abs(vals[0]) < 500:
                    smooth += 1
                    deltas.extend(d)
            if len(sample) < 4:
                sample.extend(round(v, 4) for v in vals[:2])
        if n and plausible >= 0.9 * n and smooth and distinct:
            floats.append((off, smooth, seen, sum(deltas) / len(deltas) if deltas else 0.0, sample))

        mono = countery = 0
        sample = []
        for st in streams.values():
            vals = [i32(b, off) for b in st if len(b) > off + 3]
            if len(vals) >= min_stream:
                if all(vals[i] <= vals[i + 1] for i in range(len(vals) - 1)) and vals[0] != vals[-1]:
                    mono += 1
                    d = [vals[i + 1] - vals[i] for i in range(len(vals) - 1)]
                    if all(0 <= x <= 100000 for x in d):
                        countery += 1
                if len(sample) < 4:
                    sample.extend(vals[:2])
        if mono:
            ints32.append((off, mono, countery, sample))

        mono = countery = 0
        sample = []
        for st in streams.values():
            vals = [i16(b, off) for b in st if len(b) > off + 1]
            if len(vals) >= min_stream:
                if all(vals[i] <= vals[i + 1] for i in range(len(vals) - 1)) and vals[0] != vals[-1]:
                    mono += 1
                    d = [vals[i + 1] - vals[i] for i in range(len(vals) - 1)]
                    if all(0 <= x <= 256 for x in d):
                        countery += 1
                if len(sample) < 4:
                    sample.extend(vals[:2])
        if mono:
            ints16.append((off, mono, countery, sample))
    return floats, ints32, ints16


def print_candidates(frames):
    floats, ints32, ints16 = field_candidates(frames)
    print("  f32 (plausible magnitude, changes smoothly frame to frame):")
    if not floats:
        print("    none")
    for off, sm, seen, md, sample in sorted(floats):
        print(f"    +{off:3d} (align {off % 4})  smooth {sm}/{seen}  mean|d| {md:7.4f}  "
              f"sample {sample}")
    print("  i32 (non-decreasing over frames):")
    if not ints32:
        print("    none")
    for off, mono, countery, sample in sorted(ints32):
        print(f"    +{off:3d} (align {off % 4})  monotone {mono}  counter-like {countery}  "
              f"sample {sample}")
    print("  i16 (non-decreasing over frames):")
    if not ints16:
        print("    none")
    for off, mono, countery, sample in sorted(ints16):
        print(f"    +{off:3d}  monotone {mono}  counter-like {countery}  sample {sample}")


# ---------------------------------------------------------------- 8. structure probe
def find_ramp(rec: bytes):
    """5 consecutive f32 forming an arithmetic ramp with a positive step."""
    hits = []
    for off in range(0, len(rec) - 20):
        vals = [f32(rec, off + 4 * k) for k in range(5)]
        if not all(math.isfinite(v) and abs(v) < 1e5 for v in vals):
            continue
        d = [vals[k + 1] - vals[k] for k in range(4)]
        if all(0 < x < 1.0 for x in d) and max(d) - min(d) < 1e-3:
            hits.append((off, vals[0], vals[-1], sum(d) / 4))
    return hits


def print_tail(frames, actor):
    """Grammar of the variable-length loadout tail that follows the tail anchor."""
    tag = b"\x4b" + bytes([int(actor)]) + b"\x01\xf1\xaa\x03"
    tails = collections.Counter()
    anchors = collections.Counter()
    ramps = collections.Counter()
    for _t, _n, b in frames:
        idx = b.find(tag)
        if idx < 0:
            continue
        anchors[idx] += 1
        tails[b[idx + 7:]] += 1
        r = find_ramp(b)
        if r:
            ramps[r[-1][0]] += 1
    print(f"  tail anchor offsets: " +
          ", ".join(f"{k}:{v}" for k, v in sorted(anchors.items())))
    print(f"  ramp (5 f32, small constant step) start offsets: " +
          ", ".join(f"{k}:{v}" for k, v in sorted(ramps.items())))
    print(f"  distinct tails after the anchor: {len(tails)}")
    for k, v in tails.most_common(6):
        print(f"    {len(k):3d}B x{v:<4d} {hx(k)}")



def print_structure(frames, actor):
    L, mf = mode_frames(frames)
    rec = collections.Counter(mf).most_common(1)[0][0]

    # --- marker plane
    plane = collections.Counter(b[60:64] for _t, _n, b in frames)
    print("  dword at [60:64] over all frames (the 8b7cfd67 plane):")
    for k, v in plane.most_common(6):
        print(f"    0x{k.hex()} ({i32(k, 0):>12d}) x{v}")

    # --- dword right after marker
    after = collections.Counter(b[64:68] for b in mf if b[60:64] == MARKER)
    print("  i32 at [64:68] on mode frames (marker == 8b7cfd67): "
          f"{len(after)} distinct, top: " +
          ", ".join(f"{i32(k, 0)}x{v}" for k, v in after.most_common(5)))

    # --- tail anchor
    tail = collections.Counter()
    for _t, _n, b in frames:
        idx = b.find(b"\x4b" + bytes([int(actor)]) + b"\x01\xf1\xaa\x03")
        tail[idx] += 1
    print("  offset of tail anchor '4b <actor> 01 f1 aa 03': "
          + ", ".join(f"{'-1(absent)' if k < 0 else k}:{c}" for k, c in sorted(tail.items())))

    # --- time ramp
    hits = find_ramp(rec)
    print(f"  5-float ramps with small constant step inside the mode record: {len(hits)}")
    for off, first, last, step in hits:
        tick = f32(rec, 12)
        print(f"    ramp at {off:3d}: {first:.4f} -> {last:.4f}  step {step:.6f}  "
              f"tick[12]={tick:.4f}  last==tick: {abs(last - tick) < 1e-4}")
    steps = [h[3] for h in hits]
    if steps:
        print(f"    ramp step: min {min(steps):.6f} max {max(steps):.6f} "
              f"| PawnState.BaseTime {BASE_TIME:.6f} "
              f"(delta {min(steps) - BASE_TIME:+.6f} .. {max(steps) - BASE_TIME:+.6f})")

    # --- does the ramp track the tick field?
    ok = total = 0
    for b in mf:
        r = find_ramp(b)
        if not r:
            continue
        total += 1
        if abs(r[-1][2] - f32(b, 12)) < 1e-3:
            ok += 1
    print(f"    ramp last value == f32[12] in {ok}/{total} mode frames")

    # --- constant dword/i16 map over mode frames (for the field table)
    print_tail(frames, actor)

    print("  dwords constant across mode frames (offset: value):")
    out = []
    for off in range(0, L - 3):
        vals = {b[off:off + 4] for b in mf}
        if len(vals) == 1:
            out.append(f"{off}=0x{next(iter(vals)).hex()}")
    print("    " + (" ".join(out) if out else "none"))


# ---------------------------------------------------------------- main
def main():
    if len(sys.argv) != 2:
        print(__doc__)
        return 2
    captures = sys.argv[1]
    frames = load(captures)
    if not frames:
        print(f"no match_rx_*_WorldObjectState_* captures in {captures}")
        return 1

    print_inventory(frames)

    for actor in sorted(frames):
        print()
        print("=" * 78)
        print(f"2. BYTE MAP (mode length only) — actor {actor}, {label(actor)}")
        print("=" * 78)
        print_offset_map(frames[actor], actor)

    for actor in sorted(frames):
        print()
        print("=" * 78)
        print(f"3. ANNOTATED MODE RECORD — actor {actor}, {label(actor)}")
        print("=" * 78)
        L, mf = mode_frames(frames[actor])
        rec = collections.Counter(mf).most_common(1)[0][0]
        print(f"  {hx(rec)}")
        print()
        print_annotated(rec, f"actor {actor}")

    actors = [a for a in ("002", "003") if a in frames] or sorted(frames)[:2]
    if len(actors) >= 2:
        a_actor, b_actor = actors[0], actors[1]
        la, mfa = mode_frames(frames[a_actor])
        lb, mfb = mode_frames(frames[b_actor])
        ca = collections.Counter(mfa).most_common(1)[0][0]
        cb = collections.Counter(mfb).most_common(1)[0][0]
        print()
        print("=" * 78)
        print(f"4. PREFIX / SUFFIX — {a_actor} ({la}B) vs {b_actor} ({lb}B)")
        print("=" * 78)
        print_prefix_suffix(ca, cb, f"{a_actor} ({la}B)", f"{b_actor} ({lb}B)")
        print()
        print("=" * 78)
        print("5. ALIGNMENT (difflib, byte level)")
        print("=" * 78)
        print_align(ca, cb, a_actor, b_actor)

    for actor in sorted(frames):
        print()
        print("=" * 78)
        print(f"6. LENGTH DRIFT INSIDE ONE OBJECT — actor {actor}, {label(actor)}")
        print("=" * 78)
        print_length_drift(frames[actor], actor)

    for actor in sorted(frames):
        print()
        print("=" * 78)
        print(f"7. FIELD HYPOTHESES — actor {actor}, {label(actor)}, "
              f"{len(frames[actor])} frames")
        print("=" * 78)
        print_candidates(frames[actor])

    for actor in sorted(frames):
        print()
        print("=" * 78)
        print(f"8. STRUCTURE PROBE — actor {actor}, {label(actor)}")
        print("=" * 78)
        print_structure(frames[actor], actor)

    return 0


if __name__ == "__main__":
    sys.exit(main())
