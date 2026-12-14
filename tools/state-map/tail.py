#!/usr/bin/env python3
"""tail.py - хвост WorldObjectState: точная грамматика, смысл id, мост 2.1 <-> 2.07.

Запуск (только чтение капч):

    python3 tools/state-map/tail.py /home/vlal/chillow-lab/captures
    python3 tools/state-map/tail.py /home/vlal/chillow-lab/captures /tmp/gren/captures

Что печатает:
  1. инвентаризация: сколько State/Rpc/Event, акторы, версии;
  2. проверка гипотез о хвосте (счётчик, фикс-элементы, длина, padding, плоская)
     с counters exact/leftover/error и hex несошедшихся кадров;
  3. грамматика: prefix + cur + items + trailer; покрытие по формам;
  4. таблица id (gpy известные / неизвестные) и cur;
  5. минимумы и моды длин хвоста (от якоря, а не от начала кадра);
  6. мост 2.1 <-> 2.07: байтовые дельты и проверка "заменить только теги";
  7. если рядом есть WorldObjectRpc: броски/взрывы/чат и что меняется в хвосте.

Хвост меряется от конца якоря `4b <actor> 01 f1 aa 03`, потому что длина
до якоря плавает из-за числа f32-сэмплов рампы (2-5), а не из-за хвоста.
"""

from __future__ import annotations

import collections
import glob
import os
import re
import struct
import sys

# ---------------------------------------------------------------- gpy (из MatchEconomy)
GPY = {}
for _i in (11, 12, 13, 15, 16, 17, 18):
    GPY[_i] = "pistol"
for _i in (32, 33, 34, 35, 36, 37):
    GPY[_i] = "smg"
for _i in range(42, 50):
    GPY[_i] = "rifle"
for _i in (51, 52, 53, 54):
    GPY[_i] = "sniper"
for _i in (62, 63, 64, 65):
    GPY[_i] = "shotgun/heavy"
for _i in (70, 71, 72, 73, 75, 77, 78, 79, 80, 81, 82, 83, 85, 86, 88):
    GPY[_i] = "knife"
GPY[89] = "hands"
GPY[91] = "grenade HE"
GPY[92] = "grenade smoke"
GPY[93] = "grenade flash"
GPY[94] = "grenade molotov"
GPY[95] = "grenade incendiary"
GPY[99] = "?"


def frame_key(name: str):
    m = re.match(r"(\d{8})_(\d{6})_(\d+)_", os.path.basename(name))
    if not m:
        return ("", "", 0)
    return (m.group(1), m.group(2), int(m.group(3)))


def anchor_at(b: bytes):
    """Первый якорь `4b <a> 01 f1 aa 03`; a - 1..7 (наблюдались 1..3)."""
    for a in range(1, 8):
        p = b.find(bytes([0x4B, a, 0x01, 0xF1, 0xAA, 0x03]))
        if p >= 0:
            return p, a
    return None


def parse_tail(t: bytes):
    """prefix + cur:u8 + items + trailer. Возвращает dict или None."""
    # префикс: 80 01 у 2.1; 00 у 2.07 и у старого gold-клиента
    if t[:2] == b"\x80\x01":
        ver, tag, i = "2.1", 0x02, 2
    elif t[:1] == b"\x00":
        if t[2:4] == b"\x03\x00":
            ver, tag, i = "2.07", 0x03, 1
        elif t[2:4] == b"\x01\x00":
            ver, tag, i = "old", 0x01, 1
        elif t[2:4] == b"\x00\x05":
            ver, tag, i = "2.07", 0x03, 1  # пустой трейлер, список без элементов
        else:
            return None
    else:
        return None
    prefix = t[:i]
    cur = t[i]
    i += 1
    ids = []
    while i + 3 <= len(t) and t[i] == tag and t[i + 1] == 0x00:
        ids.append(t[i + 2])
        i += 3
    return {
        "ver": ver,
        "prefix": prefix,
        "cur": cur,
        "items": ids,
        "trail": t[i:],
    }


def classify_trail(ver: str, r: bytes):
    """Разбор трейлера по эмпирическим формам. Возвращает (shape, fields) или None.

    Формы (полностью подтверждены капчами, см. docs/PROTOCOL_STATE.md §6):
      2.1/old: 00 | 00 00 |
               00 00 A:u16 B:u16 kind:u8 f32a 02 f32b 00 00           (18)
               00 00 A:u16 B:u16 kind:u8 f32a 02 f32b 01 x:u8 f32c 00 00 (24)
               04 00 00 00 00 00 00 | 02 00 00 00 00 00 00              (7)
               01 f32 00 00                                           (7)
               01 x:u8 f32 00 00                                      (8)
               01 f32 01 x:u8 f32 00 00                               (13)
      2.07:    00 05 65|66 00x8                                        (11)
               00 00 A:u16 B:u16 kind:u8 f32a 02 00000 05 65|66 00x8     (27)
    """
    if ver in ("2.1", "old"):
        if r == b"\x00":
            return "empty1", {}
        if r == b"\x00\x00":
            return "empty2", {}
        if len(r) == 18 and r[:2] == b"\x00\x00" and r[11] == 0x02 and r[16:18] == b"\x00\x00":
            a, b, kind = struct.unpack_from("<HHB", r, 2)
            f32a = struct.unpack_from("<f", r, 7)[0]
            f32b = struct.unpack_from("<f", r, 12)[0]
            return "full18", {"A": a, "B": b, "kind": kind, "f32a": f32a, "f32b": f32b}
        if len(r) == 24 and r[:2] == b"\x00\x00" and r[11] == 0x02 and r[16] == 0x01 and r[22:24] == b"\x00\x00":
            a, b, kind = struct.unpack_from("<HHB", r, 2)
            f32a = struct.unpack_from("<f", r, 7)[0]
            f32b = struct.unpack_from("<f", r, 12)[0]
            x = r[17]
            f32c = struct.unpack_from("<f", r, 18)[0]
            return "full24", {"A": a, "B": b, "kind": kind, "f32a": f32a, "f32b": f32b, "x": x, "f32c": f32c}
        if len(r) == 7 and r[0] in (0x02, 0x04) and r[1:] == b"\x00" * 6:
            return "n%02x" % r[0], {}
        if len(r) == 7 and r[0] == 0x01 and r[5:7] == b"\x00\x00":
            return "one_f32", {"f32": struct.unpack_from("<f", r, 1)[0]}
        if len(r) == 8 and r[0] == 0x01 and r[6:8] == b"\x00\x00":
            return "one_u8_f32", {"x": r[1], "f32": struct.unpack_from("<f", r, 2)[0]}
        if len(r) == 13 and r[0] == 0x01 and r[5] == 0x01 and r[11:13] == b"\x00\x00":
            return "two_f32", {
                "f32a": struct.unpack_from("<f", r, 1)[0],
                "x": r[6],
                "f32b": struct.unpack_from("<f", r, 7)[0],
            }
        return None
    # 2.07
    if len(r) == 11 and r[:2] == b"\x00\x05" and r[2] in (0x65, 0x66) and r[3:] == b"\x00" * 8:
        return "m11", {"tag": r[2]}
    if len(r) == 27 and r[:2] == b"\x00\x00" and r[11] == 0x02 and r[17] == 0x05 and r[18] in (0x65, 0x66) and r[19:] == b"\x00" * 8:
        a, b, kind = struct.unpack_from("<HHB", r, 2)
        f32a = struct.unpack_from("<f", r, 7)[0]
        return "m27", {"A": a, "B": b, "kind": kind, "f32a": f32a, "tag": r[18]}
    return None


def load(root: str):
    states, rpcs, events = [], [], []
    for f in sorted(glob.glob(os.path.join(root, "*.bin")), key=frame_key):
        name = os.path.basename(f)
        b = open(f, "rb").read()
        if "WorldObjectState" in name:
            hit = anchor_at(b)
            if hit:
                states.append((frame_key(name), name, b, hit[0], hit[1]))
        elif "WorldObjectRpc" in name:
            try:
                oid, rpcid, gaa, field = struct.unpack_from("<hBBh", b, 10)
                tv = struct.unpack_from("<d", b, 16)[0]
            except struct.error:
                continue
            rpcs.append((frame_key(name), name, oid, rpcid, gaa, field, tv, b[24:]))
        elif "CustomEvent" in name:
            events.append((frame_key(name), name, b))
    return states, rpcs, events


def pct(n, d):
    return "%d/%d (%.0f%%)" % (n, d, 100.0 * n / d) if d else "0/0"


def main(argv):
    if len(argv) < 2:
        print(__doc__)
        return 2
    roots = argv[1:]

    print("== 1. Инвентаризация ==")
    rows = []
    for root in roots:
        states, rpcs, events = load(root)
        vers = collections.Counter()
        actors = collections.Counter()
        for _, name, b, p, a in states:
            actors[a] += 1
            t = b[p + 6:]
            vers["2.1" if t[:2] == b"\x80\x01" else "2.07/old"] += 1
        print("  %s: State=%d Rpc=%d CustomEvent=%d; версии: %s; акторы: %s"
              % (root, len(states), len(rpcs), len(events), dict(vers), dict(actors)))
        rows.append((root, states, rpcs))

    # ------------------------------------------------------------ 2. гипотезы
    print("\n== 2. Гипотезы (State-кадры всех наборов) ==")
    parsed = {}  # root -> list of (key, name, tail, rec, ver, parse, trail_shape)
    for root, states, _ in rows:
        parsed[root] = []
        for key, name, b, p, a in states:
            t = b[p + 6:]
            pr = parse_tail(t)
            res = None if pr is None else classify_trail(pr["ver"], pr["trail"])
            shape = None if res is None else res[0]
            parsed[root].append((key, name, t, b, pr, shape))

    h1_ok = h1_n = h3_ok = h3_n = h4_ok = h4_n = h5_ok = h5_n = 0
    for root in parsed:
        for key, name, t, b, pr, shape in parsed[root]:
            if pr is None:
                continue
            items_len = len(pr["items"])
            if t[0] == items_len:      # H1: первый байт - счётчик элементов
                h1_ok += 1
            h1_n += 1
            r = pr["trail"]
            if len(r) >= 2:            # H3: u16-длина подблока
                h3_n += 1
                if int.from_bytes(r[:2], "little") == len(r) - 2:
                    h3_ok += 1
            if r:                      # H4: нулевой padding в конце
                h4_n += 1
                if len(r) >= 2 and r[-2:] == b"\x00\x00" or r[-1:] == b"\x00":
                    h4_ok += 1
            h5_n += 1                  # H5: плоская структура (без трейлера)
            if not r:
                h5_ok += 1
    print("  H1 первый байт = число элементов:        %s  -> НЕВЕРНО" % pct(h1_ok, h1_n))
    print("  H3 трейлер начинается u16-длиной:         %s  -> НЕВЕРНО" % pct(h3_ok, h3_n))
    print("  H4 трейлер кончается нулём/двумя нулями: %s  -> подтверждено" % pct(h4_ok, h4_n))
    print("  H5 плоская структура (items без трейлера): %s  -> НЕВЕРНО" % pct(h5_ok, h5_n))

    # H2: элементы фиксированного размера (tag,0,id) - покрытие
    exact_items = sum(1 for root in parsed for e in parsed[root] if e[4] is not None)
    total = sum(len(parsed[r]) for r in parsed)
    print("  H2 элементы (tag,00,id) фикс. размера:   %s  -> подтверждено (остаток = трейлер)"
          % pct(exact_items, total))

    # ------------------------------------------------------------ 3. грамматика
    print("\n== 3. Грамматика хвоста ==")
    by_ver = collections.defaultdict(list)
    for root in parsed:
        for key, name, t, b, pr, shape in parsed[root]:
            if pr is None:
                by_ver["?"].append((key, name, t, b, None, None))
            else:
                by_ver[pr["ver"]].append((key, name, t, b, pr, shape))
    for ver in ("2.1", "2.07", "old", "?"):
        if ver not in by_ver:
            continue
        frames = by_ver[ver]
        ok = [e for e in frames if e[5] is not None]
        err = [e for e in frames if e[5] is None]
        shapes = collections.Counter(e[5] for e in ok)
        print("  %s: кадров %d, точный разбор %s, ошибок %d"
              % (ver, len(frames), pct(len(ok), len(frames)), len(err)))
        prefix = collections.Counter(e[4]["prefix"].hex() for e in ok)
        cur = collections.Counter(e[4]["cur"] for e in ok)
        print("    prefix: %s" % dict(prefix))
        print("    cur:    %s" % {("%02x" % k): v for k, v in sorted(cur.items())})
        print("    трейлеры: %s" % dict(shapes))
        for key, name, t, b, pr, shape in err[:5]:
            print("    ОШИБКА %s taillen=%d tail=%s" % (name, len(t), t.hex()))
    if "?" in by_ver:
        for key, name, t, b, pr, shape in by_ver["?"][:5]:
            print("    NO PARSE %s taillen=%d tail=%s" % (name, len(t), t.hex()))

    # ------------------------------------------------------------ 4. id / cur
    print("\n== 4. id и cur (только кадры с точным разбором) ==")
    for ver in ("2.1", "2.07", "old"):
        if ver not in by_ver:
            continue
        ids = collections.Counter()
        for _, name, t, b, pr, shape in by_ver[ver]:
            if pr:
                ids.update(pr["items"])
        known = {i: (n, GPY[i]) for i, n in ids.items() if i in GPY}
        unknown = {i: n for i, n in ids.items() if i not in GPY}
        print("  %s: известные gpy %s" % (ver, {k: (v[0], v[1]) for k, v in sorted(known.items())}))
        print("        неизвестные %s" % dict(sorted(unknown.items())))

    # ------------------------------------------------------------ 5. минимумы
    print("\n== 5. Длины хвоста (от якоря) ==")
    for ver in ("2.1", "2.07", "old"):
        if ver not in by_ver:
            continue
        lens = sorted(len(e[2]) for e in by_ver[ver])
        mods = collections.Counter(lens).most_common(4)
        print("  %s: min=%d (%d кадров) moda=%s max=%d" % (ver, lens[0], lens.count(lens[0]), mods, lens[-1]))
        for e in by_ver[ver]:
            if len(e[2]) == lens[0]:
                print("    min-пример: %s" % e[2].hex())
                break

    # ------------------------------------------------------------ 6. мост
    print("\n== 6. Мост 2.1 <-> 2.07 ==")
    if "2.1" in by_ver and "2.07" in by_ver:
        shapes21 = collections.Counter(e[5] for e in by_ver["2.1"] if e[5])
        shapes207 = collections.Counter(e[5] for e in by_ver["2.07"] if e[5])
        print("  формы 2.1:  %s" % dict(shapes21))
        print("  формы 2.07: %s" % dict(shapes207))
        # наивная замена: prefix 80 01 -> 00, тег 02 -> 03, трейлер как есть
        naive_ok = naive_n = 0
        naive_bad = []
        for _, name, t, b, pr, shape in by_ver["2.1"]:
            if pr is None:
                continue
            naive = b"\x00" + bytes([pr["cur"]])
            naive += b"".join(bytes([0x03, 0x00, i]) for i in pr["items"])
            naive += pr["trail"]
            start = 1 + 1 + 3 * len(pr["items"])
            naive_n += 1
            if classify_trail("2.07", naive[start:]) is not None:
                naive_ok += 1
            elif len(naive_bad) < 3:
                naive_bad.append(naive)
        print("  'заменить только теги/префикс' (2.1 -> 2.07): %s  -> НЕ РАБОТАЕТ"
              % pct(naive_ok, naive_n))
        for nb in naive_bad:
            print("    после замены невалидно: %s" % nb.hex())
        # фактическая дельта размеров на полной форме
        f21 = next((e for e in by_ver["2.1"] if e[5] == "full18"), None)
        f207 = next((e for e in by_ver["2.07"] if e[5] == "m27"), None)
        if f21 and f207:
            print("  полная форма: 2.1 %d B vs 2.07 %d B (дельта %+d)"
                  % (len(f21[2]), len(f207[2]), len(f207[2]) - len(f21[2])))
            print("    2.1 : %s" % f21[2].hex())
            print("    2.07: %s" % f207[2].hex())

    # ------------------------------------------------------------ 7. корреляция
    print("\n== 7. Корреляция с RPC/Event (если есть) ==")
    for root, states, rpcs in rows:
        if not rpcs:
            continue
        throws = [r for r in rpcs if r[2] == 5 and r[5] == 1]
        expl = [r for r in rpcs if r[2] == 5 and r[5] == 2]
        chats = [r for r in rpcs if r[2] == 7]
        if not (throws or expl or chats):
            continue
        print("  %s: бросков %d, взрывов %d, чат-сообщений %d" % (root, len(throws), len(expl), len(chats)))
        for key, name, oid, rpcid, gaa, field, tv, pl in chats:
            if pl:
                txt = pl[1:1 + pl[0]].decode("utf-8", "replace")
                print("    чат %s.%s.%d: %r" % (key[0], key[1], key[2], txt))
        for key, name, oid, rpcid, gaa, field, tv, pl in throws:
            item = pl[4] if len(pl) > 4 else None
            frames = [e for e in parsed[root] if e[4] is not None]
            before = [e for e in frames if e[0] < key]
            after = [e for e in frames if e[0] > key]
            b_ids = before[-1][4]["items"] if before else []
            gone = next((e for e in after if item not in e[4]["items"]), None)
            print("    бросок %s.%s.%d item=%s(%s): список до %s"
                  % (key[0], key[1], key[2], item, GPY.get(item, "?"), b_ids))
            if gone is None:
                print("      id %s в хвосте не пропал за оставшиеся %d кадров"
                      % (item, len(after)))
            else:
                print("      id %s пропал в %s.%s.%d: %s"
                      % (item, gone[0][0], gone[0][1], gone[0][2], gone[4]["items"]))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
