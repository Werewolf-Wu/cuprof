#!/usr/bin/env python3
# /// script
# requires-python = ">=3.8"
# dependencies = []
# ///
"""Reader for CuProf session folders (Casualties Unknown profiler).

Standard library only. pandas is used if installed (load_dataframes / --parquet).

    uv run tools/cuprof.py <session_dir>                 # summary
    uv run tools/cuprof.py <session_dir> --csv           # write frames.csv, sections.csv, net.csv, net_msgs.csv
    uv run tools/cuprof.py <session_dir> --top 25        # most expensive sections
    uv run tools/cuprof.py <session_dir> --worst 3       # per-section breakdown of the 3 slowest frames
    uv run --with pandas tools/cuprof.py <dir> --parquet # pandas/parquet export (needs pyarrow too)

Python API:
    s = load("path/to/session")
    s.frames      -> list of dict (fixed columns)
    s.sections    -> list of (frame_index_in_session, section_id, ms, calls)
    s.section_names, s.net, s.net_msgs, s.events, s.manifest
"""
from __future__ import annotations

import argparse
import csv
import gzip
import json
import os
import struct
import sys
import zlib
from dataclasses import dataclass, field

MAGIC = b"CUPF"

# u32 len, u32 frame, f64 time, f32 frameMs, cpuMainMs, gpuMs, timeScale,
# i64 monoUsed, gcReserved, gcAllocFrame, u8 gc0 gc1 gc2 fixedSteps flags reserved,
# i32 entities visibleChunks drawCalls batches setPass vertices, u16 nSections
FRAME_HEADER = struct.Struct("<IIdffffqqqBBBBBBiiiiiiH")
FRAME_FIELDS = ["frame", "time", "frameMs", "cpuMainMs", "gpuMs", "timeScale",
                "monoUsedBytes", "gcReservedBytes", "gcAllocFrameBytes",
                "gc0", "gc1", "gc2", "fixedSteps", "flags", "_reserved",
                "entities", "visibleChunks", "drawCalls", "batches", "setPass", "vertices"]
SECTION_ENTRY_V1 = struct.Struct("<HfH")   # format v1: u16 calls (saturates at 65535)
SECTION_ENTRY = struct.Struct("<HfI")      # format v2: u32 calls
SUPPORTED_VERSIONS = (1, 2)

# u32 len, f64 time, u32 frame, f32 interval, u8 status role transport players, u16 serverTick,
# u8 quality reserved, f32 localPing avgPeerPing maxPeerPing upBps downBps upPps downPps loss,
# i32 pendingReliable pendingUnreliable, f32 queueTimeMs, u16 nMsg
NET_HEADER = struct.Struct("<IdIfBBBBHBBffffffffiifH")
NET_FIELDS = ["time", "frame", "intervalSec", "status", "role", "transport", "players", "serverTick",
              "quality", "_reserved", "localPingMs", "avgPeerPingMs", "maxPeerPingMs",
              "upBytesPerSec", "downBytesPerSec", "upPacketsPerSec", "downPacketsPerSec", "packetLossPct",
              "pendingReliable", "pendingUnreliable", "queueTimeMs"]
MSG_ENTRY = struct.Struct("<BBIIf")
DIRS = {0: "recv", 1: "sent", 2: "loopback"}  # loopback = host talking to itself, never on the wire

assert FRAME_HEADER.size == 88, FRAME_HEADER.size


@dataclass
class Session:
    path: str
    manifest: dict
    frames: list = field(default_factory=list)
    sections: list = field(default_factory=list)   # (row, section_id, ms, calls)
    net: list = field(default_factory=list)
    net_msgs: list = field(default_factory=list)   # (row, msg_id, direction, count, bytes, handler_ms)
    events: list = field(default_factory=list)
    truncated: bool = False
    version: int = 0

    @property
    def section_names(self) -> list:
        return self.manifest.get("sections", [])

    @property
    def message_names(self) -> dict:
        return {int(k): v for k, v in self.manifest.get("messageNames", {}).items()}

    def section_name(self, sid: int) -> str:
        names = self.section_names
        return names[sid] if 0 <= sid < len(names) else f"section{sid}"


def _read_file(path: str) -> tuple[bytes, bool]:
    """Returns (data, truncated). Tolerates gzip streams cut off by a crash."""
    if os.path.exists(path + ".gz"):
        raw = open(path + ".gz", "rb").read()
        d = zlib.decompressobj(16 + zlib.MAX_WBITS)
        try:
            data = d.decompress(raw)
            return data, not d.eof
        except zlib.error:
            # salvage as much as possible
            out, d = bytearray(), zlib.decompressobj(16 + zlib.MAX_WBITS)
            for i in range(0, len(raw), 65536):
                try:
                    out += d.decompress(raw[i:i + 65536])
                except zlib.error:
                    break
            return bytes(out), True
    if os.path.exists(path):
        return open(path, "rb").read(), False
    return b"", False


def _check_header(data: bytes, kind: int, name: str) -> int:
    if not data:
        return 0
    if data[:4] != MAGIC:
        raise ValueError(f"{name}: bad magic {data[:4]!r}")
    version, k = struct.unpack_from("<HH", data, 4)
    if version not in SUPPORTED_VERSIONS or k != kind:
        raise ValueError(f"{name}: unsupported version {version} / kind {k}")
    return version


def load(path: str) -> Session:
    with open(os.path.join(path, "manifest.json"), encoding="utf-8") as f:
        manifest = json.load(f)
    s = Session(path=path, manifest=manifest)

    data, trunc = _read_file(os.path.join(path, "frames.bin"))
    s.truncated |= trunc
    s.version = _check_header(data, 1, "frames.bin")
    entry = SECTION_ENTRY_V1 if s.version == 1 else SECTION_ENTRY
    pos = 8 if data else 0
    n = len(data)
    row = 0
    while pos + FRAME_HEADER.size <= n:
        vals = FRAME_HEADER.unpack_from(data, pos)
        length = vals[0]
        if length < FRAME_HEADER.size or pos + length > n:
            s.truncated = True
            break
        rec = dict(zip(FRAME_FIELDS, vals[1:-1]))
        del rec["_reserved"]
        s.frames.append(rec)
        p = pos + FRAME_HEADER.size
        for _ in range(vals[-1]):
            sid, ms, calls = entry.unpack_from(data, p)
            s.sections.append((row, sid, ms, calls))
            p += entry.size
        pos += length
        row += 1

    data, trunc = _read_file(os.path.join(path, "net.bin"))
    s.truncated |= trunc
    pos = 8 if _check_header(data, 2, "net.bin") else 0
    n = len(data)
    row = 0
    while pos + NET_HEADER.size <= n:
        vals = NET_HEADER.unpack_from(data, pos)
        length = vals[0]
        if length < NET_HEADER.size or pos + length > n:
            s.truncated = True
            break
        rec = dict(zip(NET_FIELDS, vals[1:-1]))
        del rec["_reserved"]
        s.net.append(rec)
        p = pos + NET_HEADER.size
        for _ in range(vals[-1]):
            mid, direction, count, nbytes, ms = MSG_ENTRY.unpack_from(data, p)
            s.net_msgs.append((row, mid, direction, count, nbytes, ms))
            p += MSG_ENTRY.size
        pos += length
        row += 1

    ev = os.path.join(path, "events.jsonl")
    if os.path.exists(ev):
        with open(ev, encoding="utf-8") as f:
            for line in f:
                line = line.strip()
                if line:
                    try:
                        s.events.append(json.loads(line))
                    except json.JSONDecodeError:
                        s.truncated = True
    return s


# ---------------------------------------------------------------- analysis helpers

def section_totals(s: Session) -> list[tuple[str, float, float, float, float]]:
    """(name, avg ms/frame, max ms in a frame, avg calls/frame, share of frame time %) sorted by avg ms."""
    frames = max(1, len(s.frames))
    total_ms: dict[int, float] = {}
    max_ms: dict[int, float] = {}
    calls: dict[int, int] = {}
    for _, sid, ms, c in s.sections:
        total_ms[sid] = total_ms.get(sid, 0.0) + ms
        if ms > max_ms.get(sid, 0.0):
            max_ms[sid] = ms
        calls[sid] = calls.get(sid, 0) + c
    frame_total = sum(f["frameMs"] for f in s.frames) or 1.0
    out = [(s.section_name(sid), t / frames, max_ms.get(sid, 0.0), calls.get(sid, 0) / frames, 100.0 * t / frame_total)
           for sid, t in total_ms.items()]
    out.sort(key=lambda r: r[1], reverse=True)
    return out


def frame_stats(s: Session) -> dict:
    ms = sorted(f["frameMs"] for f in s.frames if f["frameMs"] > 0)
    if not ms:
        return {}
    k = max(1, len(ms) // 100)
    avg = sum(ms) / len(ms)
    return {
        "frames": len(ms),
        "seconds": s.frames[-1]["time"] - s.frames[0]["time"] if len(s.frames) > 1 else 0,
        "avgFps": 1000.0 / avg,
        "onePctLowFps": 1000.0 * k / sum(ms[-k:]),
        "avgMs": avg,
        "p50Ms": ms[len(ms) // 2],
        "p99Ms": ms[min(len(ms) - 1, int(len(ms) * 0.99))],
        "maxMs": ms[-1],
    }


def message_totals(s: Session) -> list[tuple[str, str, int, int, float]]:
    names = s.message_names
    agg: dict[tuple[int, int], list] = {}
    for _, mid, d, count, nbytes, ms in s.net_msgs:
        a = agg.setdefault((mid, d), [0, 0, 0.0])
        a[0] += count
        a[1] += nbytes
        a[2] += ms
    out = [(names.get(mid, f"msg{mid}"), DIRS.get(d, str(d)), a[0], a[1], a[2]) for (mid, d), a in agg.items()]
    out.sort(key=lambda r: r[3], reverse=True)
    return out


def worst_frames(s: Session, n: int = 3) -> list[dict]:
    """The n slowest frames with all their sections (sorted by ms) and the time not covered by Engine/* stages."""
    by_row: dict[int, list] = {}
    for r, sid, ms, c in s.sections:
        by_row.setdefault(r, []).append((s.section_name(sid), ms, c))
    rows = sorted(range(len(s.frames)), key=lambda r: s.frames[r]["frameMs"], reverse=True)[:n]
    out = []
    for r in rows:
        f = s.frames[r]
        secs = sorted(by_row.get(r, []), key=lambda x: x[1], reverse=True)
        engine = sum(ms for name, ms, _ in secs if name.startswith("Engine/"))
        out.append({"row": r, **f, "engineMs": engine,
                    "untimedMs": f["frameMs"] - engine if engine > 0 else None,
                    "sections": [{"section": a, "ms": b, "calls": c} for a, b, c in secs]})
    return out


def print_worst(s: Session, n: int, limit: int = 40) -> None:
    t0 = s.frames[0]["time"] if s.frames else 0.0
    for w in worst_frames(s, n):
        print(f"\nframe {w['frame']} (row {w['row']}, t={w['time'] - t0:+.2f} s from session start): {w['frameMs']:.1f} ms   "
              f"cpu {w['cpuMainMs']:.1f}  gpu {w['gpuMs']:.1f}  gc {w['gc0']}/{w['gc1']}/{w['gc2']}  "
              f"mono {w['monoUsedBytes'] / 2**20:.0f} MiB  entities {w['entities']}  chunks {w['visibleChunks']}  fixedSteps {w['fixedSteps']}")
        if w["untimedMs"] is not None:
            print(f"    {w['untimedMs']:10.2f} ms  {'':>9}   untimed (frame - sum of Engine/* stages)")
        for e in w["sections"][:limit]:
            print(f"    {e['ms']:10.2f} ms  {e['calls']:9}x  {e['section']}")
        if len(w["sections"]) > limit:
            print(f"    ... {len(w['sections']) - limit} more")


# ---------------------------------------------------------------- export

def write_csv(s: Session, out_dir: str) -> list[str]:
    os.makedirs(out_dir, exist_ok=True)
    written = []

    def w(name, header, rows):
        p = os.path.join(out_dir, name)
        with open(p, "w", newline="", encoding="utf-8") as f:
            cw = csv.writer(f)
            cw.writerow(header)
            cw.writerows(rows)
        written.append(p)

    fields = [k for k in FRAME_FIELDS if k != "_reserved"]
    w("frames.csv", fields, ([f[k] for k in fields] for f in s.frames))
    # long format: one row per (frame, section)
    w("sections.csv", ["frame", "time", "section", "ms", "calls"],
      ((s.frames[r]["frame"], s.frames[r]["time"], s.section_name(sid), ms, c) for r, sid, ms, c in s.sections))
    nfields = [k for k in NET_FIELDS if k != "_reserved"]
    w("net.csv", nfields, ([n[k] for k in nfields] for n in s.net))
    names = s.message_names
    w("net_msgs.csv", ["time", "message", "id", "direction", "count", "bytes", "handlerMs"],
      ((s.net[r]["time"], names.get(mid, f"msg{mid}"), mid, DIRS.get(d, str(d)), c, b, ms)
       for r, mid, d, c, b, ms in s.net_msgs))
    w("section_summary.csv", ["section", "avgMsPerFrame", "maxMsInFrame", "avgCallsPerFrame", "pctOfFrameTime"], section_totals(s))
    return written


def load_dataframes(path: str):
    """Returns dict of pandas DataFrames: frames, sections (long), sections_wide (ms), net, net_msgs, events."""
    import pandas as pd  # optional dependency
    s = load(path)
    frames = pd.DataFrame(s.frames)
    sections = pd.DataFrame(s.sections, columns=["row", "section_id", "ms", "calls"])
    sections["section"] = [s.section_name(i) for i in sections["section_id"]]
    sections["frame"] = frames["frame"].values[sections["row"]] if len(sections) else []
    wide = sections.pivot_table(index="frame", columns="section", values="ms", aggfunc="sum", fill_value=0.0) if len(sections) else pd.DataFrame()
    net = pd.DataFrame(s.net)
    msgs = pd.DataFrame(s.net_msgs, columns=["row", "id", "direction", "count", "bytes", "handlerMs"])
    names = s.message_names
    msgs["message"] = [names.get(i, f"msg{i}") for i in msgs["id"]]
    msgs["direction"] = msgs["direction"].map(DIRS)
    if len(msgs):
        msgs["time"] = net["time"].values[msgs["row"]]
    return {"frames": frames, "sections": sections, "sections_wide": wide, "net": net, "net_msgs": msgs,
            "events": pd.DataFrame(s.events), "manifest": s.manifest}


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description="Read a CuProf session folder.")
    ap.add_argument("session", help="session folder (contains manifest.json)")
    ap.add_argument("--csv", nargs="?", const="", metavar="OUT", help="write CSV files (default: <session>/csv)")
    ap.add_argument("--parquet", nargs="?", const="", metavar="OUT", help="write parquet via pandas")
    ap.add_argument("--top", type=int, default=15, help="sections to list in the summary")
    ap.add_argument("--worst", type=int, default=0, metavar="N", help="per-section breakdown of the N slowest frames")
    ap.add_argument("--json", action="store_true", help="print the summary as JSON")
    a = ap.parse_args(argv)

    s = load(a.session)
    m = s.manifest
    summary = {
        "session": os.path.basename(os.path.normpath(a.session)),
        "reason": m.get("reason"),
        "game": m.get("gameVersion"),
        "together": m.get("together"),
        "truncated": s.truncated,
        "frameStats": frame_stats(s),
        "topSections": [dict(zip(["section", "avgMs", "maxMs", "callsPerFrame", "pctFrame"], r)) for r in section_totals(s)[:a.top]],
        "netSeconds": len(s.net),
        "topMessages": [dict(zip(["message", "dir", "count", "bytes", "handlerMs"], r)) for r in message_totals(s)[:a.top]],
        "events": len(s.events),
    }
    if a.worst:
        summary["worstFrames"] = worst_frames(s, a.worst)

    if a.json:
        print(json.dumps(summary, indent=2))
    else:
        fs = summary["frameStats"]
        print(f"{summary['session']}  reason={summary['reason']}  game={summary['game']}  format=v{s.version}  truncated={s.truncated}")
        if fs:
            print(f"  {fs['frames']} frames / {fs['seconds']:.1f} s   avg {fs['avgFps']:.1f} fps   1% low {fs['onePctLowFps']:.1f}   "
                  f"p50 {fs['p50Ms']:.2f} ms  p99 {fs['p99Ms']:.2f} ms  max {fs['maxMs']:.1f} ms")
        print("  top sections (avg ms/frame, max ms, calls/frame, % of frame time):")
        for r in summary["topSections"]:
            print(f"    {r['avgMs']:8.3f} {r['maxMs']:9.2f} {r['callsPerFrame']:9.1f} {r['pctFrame']:6.1f}%  {r['section']}")
        if summary["topMessages"]:
            print("  top network messages (by bytes):")
            for r in summary["topMessages"]:
                print(f"    {r['dir']:8} {r['count']:8}x {r['bytes'] / 1024:10.1f} KB  {r['handlerMs']:8.1f} ms  {r['message']}")
        print(f"  {len(s.events)} events, {len(s.net)} net samples")
        if a.worst:
            print_worst(s, a.worst)

    if a.csv is not None:
        out = a.csv or os.path.join(a.session, "csv")
        for p in write_csv(s, out):
            print("wrote", p)
    if a.parquet is not None:
        out = a.parquet or os.path.join(a.session, "parquet")
        os.makedirs(out, exist_ok=True)
        for name, df in load_dataframes(a.session).items():
            if name == "manifest" or df is None or len(df) == 0:
                continue
            p = os.path.join(out, name + ".parquet")
            df.to_parquet(p)
            print("wrote", p)
    return 0


if __name__ == "__main__":
    sys.exit(main())
