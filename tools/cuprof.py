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
    s.frame_diagnostics -> decoded trailer dicts keyed by frame row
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
DIAGNOSTICS_HEADER = struct.Struct("<4sBqq")
WALL_ENTRY = struct.Struct("<5qBHHqq")
TIMING_PAIR = struct.Struct("<qq")
CALLBACK_COUNT = struct.Struct("<H")
CALLBACK_ENTRY = struct.Struct("<Hq")
WALL_KEYS = ("beforeFirstPhaseTicks", "measuredChildrenTicks", "insidePhaseGapsTicks",
             "betweenPhasesTicks", "afterLastPhaseTicks")
GAP_KINDS = ("none", "beforeFirstPhase", "insidePhase", "betweenPhases", "afterLastPhase")
UNKNOWN_PHASE = 0xffff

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
    frame_diagnostics: dict = field(default_factory=dict)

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
        with open(path + ".gz", "rb") as f:
            raw = f.read()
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
        with open(path, "rb") as f:
            return f.read(), False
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


def _decode_diagnostics(data, pos, end, frequency, session, section_start):
    if end - pos < 4 or data[pos:pos + 4] != b"DIA1":
        return None
    if end - pos >= 5 and data[pos + 4] & ~0x0f:
        return None
    if end - pos < DIAGNOSTICS_HEADER.size:
        raise ValueError("short diagnostics header")
    _, flags, start, stop = DIAGNOSTICS_HEADER.unpack_from(data, pos)
    if start < -1 or stop < 0 or stop < start or (start == -1 and flags & 0x09):
        raise ValueError("invalid frame endpoints")
    pos += DIAGNOSTICS_HEADER.size
    out = {"startTick": start, "endTick": stop, "tickFrequency": frequency}
    if flags & 1:
        if end - pos < WALL_ENTRY.size:
            raise ValueError("short wall breakdown")
        *counts, kind, from_phase, to_phase, offset, duration = WALL_ENTRY.unpack_from(data, pos)
        span = stop - start
        gaps = (0, counts[0], counts[2], counts[3], counts[4])
        if (min(counts) < 0 or sum(counts) != span or kind >= len(gaps)
                or offset < 0 or duration < 0 or offset + duration > span or duration > gaps[kind]):
            raise ValueError("invalid wall breakdown")
        if kind == 0:
            if offset or any(gaps) or (from_phase, to_phase) != (UNKNOWN_PHASE, UNKNOWN_PHASE):
                raise ValueError("invalid empty gap")
        elif duration == 0:
            raise ValueError("empty longest gap")
        out["wall"] = {**dict(zip(WALL_KEYS, counts)), "longestGapKind": kind,
                       "fromPhase": from_phase, "toPhase": to_phase,
                       "gapStartOffsetTicks": offset, "gapDurationTicks": duration}
        pos += WALL_ENTRY.size
    if flags & 0x02:
        if end - pos < TIMING_PAIR.size:
            raise ValueError("short CPU samples")
        main, first = TIMING_PAIR.unpack_from(data, pos)
        if min(main, first) < -1:
            raise ValueError("invalid CPU samples")
        out.update(mainThreadCpu100ns=main, beforeFirstPhaseCpu100ns=first)
        pos += TIMING_PAIR.size
    if flags & 0x04:
        if end - pos < CALLBACK_COUNT.size:
            raise ValueError("short callback count")
        count, = CALLBACK_COUNT.unpack_from(data, pos)
        pos += CALLBACK_COUNT.size
        if not count or end - pos < count * CALLBACK_ENTRY.size:
            raise ValueError("invalid callback count")
        sections = set()
        for i in range(section_start, len(session.sections)):
            _, sid, _, calls = session.sections[i]
            if calls > 0:
                sections.add(sid)
        callbacks = {}
        previous_id = -1
        for _ in range(count):
            sid, ticks = CALLBACK_ENTRY.unpack_from(data, pos)
            if (sid <= previous_id or ticks < 0 or sid not in sections
                    or not session.section_name(sid).startswith("Callback/")):
                raise ValueError("invalid callback measurement")
            callbacks[sid] = ticks
            previous_id = sid
            pos += CALLBACK_ENTRY.size
        out["callbackMaxTicks"] = callbacks
    if flags & 0x08:
        if end - pos < TIMING_PAIR.size:
            raise ValueError("short ETW interval")
        emit_start, emit_end = TIMING_PAIR.unpack_from(data, pos)
        if not stop <= emit_start <= emit_end:
            raise ValueError("invalid ETW interval")
        out["etw"] = {"emitStartTick": emit_start, "emitEndTick": emit_end}
    return out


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
    metadata = manifest.get("frameDiagnostics")
    frequency = (metadata.get("tickFrequency") if s.version == 2 and isinstance(metadata, dict)
                 and metadata.get("version") == 1 else None)
    if type(frequency) is not int or not 0 < frequency <= (1 << 63) - 1:
        frequency = None
    while pos < n:
        if n - pos < FRAME_HEADER.size:
            s.truncated = True
            break
        vals = FRAME_HEADER.unpack_from(data, pos)
        end = pos + vals[0]
        p = pos + FRAME_HEADER.size
        section_end = p + vals[-1] * entry.size
        if section_end > end or end > n:
            s.truncated = True
            break
        rec = dict(zip(FRAME_FIELDS, vals[1:-1]))
        del rec["_reserved"]
        s.frames.append(rec)
        section_start = len(s.sections)
        for _ in range(vals[-1]):
            sid, ms, calls = entry.unpack_from(data, p)
            s.sections.append((row, sid, ms, calls))
            p += entry.size
        if frequency and p < end:
            try:
                diagnostic = _decode_diagnostics(data, p, end, frequency, s, section_start)
            except ValueError:
                s.truncated = True
            else:
                if diagnostic is not None:
                    s.frame_diagnostics[row] = diagnostic
        pos = end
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


def _report_diagnostics(raw, metadata, sections):
    start, end, frequency = (raw[k] for k in ("startTick", "endTick", "tickFrequency"))
    out = {"startTick": start, "endTick": end, "tickFrequency": frequency}
    scale = 1000.0 / frequency
    wall = raw.get("wall")
    if wall is not None:
        names = metadata.get("phaseNames")

        def phase_name(pid):
            if pid == UNKNOWN_PHASE:
                return None
            if isinstance(names, list) and pid < len(names) and isinstance(names[pid], str) and names[pid]:
                return names[pid]
            return f"phase#{pid}"

        out["wall"] = {key[:-5] + "Ms": wall[key] * scale for key in WALL_KEYS}
        out["wall"]["longestGap"] = {
            "kind": GAP_KINDS[wall["longestGapKind"]],
            "fromPhase": phase_name(wall["fromPhase"]), "toPhase": phase_name(wall["toPhase"]),
            "startOffsetMs": wall["gapStartOffsetTicks"] * scale, "durationMs": wall["gapDurationTicks"] * scale,
        }
    elif metadata.get("frameBreakdown") is True:
        out["wall"] = None
    for key in ("mainThreadCpu", "beforeFirstPhaseCpu"):
        value = raw.get(key + "100ns")
        if value is not None:
            out[key + "Ms"] = None if value == -1 else value / 10000.0
    maxima = raw.get("callbackMaxTicks")
    if maxima:
        callbacks = [{"section": name, "totalMs": ms, "calls": calls, "maxMs": maxima[sid] * scale}
                     for sid, name, ms, calls in sections if sid in maxima and calls > 0]
        callbacks.sort(key=lambda item: (-item["maxMs"], item["section"]))
        out["callbacks"] = callbacks
    etw = raw.get("etw")
    if etw is not None:
        a, b = etw["emitStartTick"], etw["emitEndTick"]
        out["etw"] = {
            "processId": metadata.get("processId"), "mainThreadId": metadata.get("mainThreadId"),
            **etw, "alignmentWidthMs": (b - a) * scale,
            "frameStartBeforeEventMs": [(a - start) * scale, (b - start) * scale],
            "frameEndBeforeEventMs": [(a - end) * scale, (b - end) * scale],
        }
    return out


def worst_frames(s: Session, n: int = 3) -> list[dict]:
    """The n slowest frames with all their sections (sorted by ms) and the time not covered by Engine/* stages."""
    rows = sorted(range(len(s.frames)), key=lambda r: s.frames[r]["frameMs"], reverse=True)[:n]
    by_row = {r: [] for r in rows}
    for r, sid, ms, calls in s.sections:
        entries = by_row.get(r)
        if entries is not None:
            entries.append((sid, s.section_name(sid), ms, calls))
    out = []
    for r in rows:
        f = s.frames[r]
        secs = by_row[r]
        secs.sort(key=lambda x: x[2], reverse=True)
        engine = sum(ms for _, name, ms, _ in secs if name.startswith("Engine/"))
        result = {"row": r, **f, "engineMs": engine,
                  "untimedMs": f["frameMs"] - engine if engine > 0 else None,
                  "sections": [{"section": name, "ms": ms, "calls": calls} for _, name, ms, calls in secs]}
        raw = s.frame_diagnostics.get(r)
        if raw is not None:
            result["diagnostics"] = _report_diagnostics(raw, s.manifest["frameDiagnostics"], secs)
        out.append(result)
    return out


def print_worst(s: Session, n: int, limit: int = 40) -> None:
    t0 = s.frames[0]["time"] if s.frames else 0.0
    for w in worst_frames(s, n):
        timing = (f"cpu {w['cpuMainMs']:.1f}  gpu {w['gpuMs']:.1f}" if w["cpuMainMs"] or w["gpuMs"]
                  else "CPU/GPU frame timing unavailable")
        print(f"\nframe {w['frame']} (row {w['row']}, t={w['time'] - t0:+.2f} s from session start): {w['frameMs']:.1f} ms   "
              f"{timing}  gc {w['gc0']}/{w['gc1']}/{w['gc2']}  "
              f"mono {w['monoUsedBytes'] / 2**20:.0f} MiB  entities {w['entities']}  chunks {w['visibleChunks']}  fixedSteps {w['fixedSteps']}")
        diagnostic = w.get("diagnostics", {})
        wall = diagnostic.get("wall")
        if wall is not None:
            print(f"    Wall: before first phase {wall['beforeFirstPhaseMs']:.2f} ms, "
                  f"children {wall['measuredChildrenMs']:.2f} ms, inside gaps {wall['insidePhaseGapsMs']:.2f} ms, "
                  f"between phases {wall['betweenPhasesMs']:.2f} ms, after last phase {wall['afterLastPhaseMs']:.2f} ms")
            gap = wall["longestGap"]
            phases = " -> ".join(p for p in (gap["fromPhase"], gap["toPhase"]) if p is not None)
            label = f"{gap['kind']} ({phases})" if phases else gap["kind"]
            print(f"    Longest gap: {label}, +{gap['startOffsetMs']:.2f} ms, {gap['durationMs']:.2f} ms")
        elif "wall" in diagnostic:
            print("    Frame breakdown unavailable for this frame")
        elif w["untimedMs"] is not None:
            print(f"    {w['untimedMs']:10.2f} ms  {'':>9}   untimed (frame - sum of Engine/* stages)")

        if "mainThreadCpuMs" in diagnostic:
            main = diagnostic["mainThreadCpuMs"]
            before = diagnostic["beforeFirstPhaseCpuMs"]
            print(f"    Windows main-thread CPU: frame {_optional_ms(main)}, before first phase {_optional_ms(before)}")
        etw = diagnostic.get("etw")
        if etw is not None:
            a, b = etw["frameStartBeforeEventMs"]
            c, d = etw["frameEndBeforeEventMs"]
            width = etw["alignmentWidthMs"]
            coarse = " (ETW alignment coarse)" if width > 2 else ""
            print(f"    ETW CuProf/FrameSpike: PID {etw['processId']} TID {etw['mainThreadId']}, "
                  f"frame {w['frame']}, end tick {diagnostic['endTick']}, attempted{coarse}")
            print(f"        Before event: frame start [{a:.3f}, {b:.3f}] ms, frame end [{c:.3f}, {d:.3f}] ms")

        callbacks = diagnostic.get("callbacks", [])
        for item in callbacks:
            print(f"    {item['totalMs']:10.2f} ms  {item['calls']:9}x  {item['section']}  (max {item['maxMs']:.2f} ms)")
        shown = {item["section"] for item in callbacks}
        sections = [entry for entry in w["sections"] if entry["section"] not in shown] if shown else w["sections"]
        for e in sections[:limit]:
            print(f"    {e['ms']:10.2f} ms  {e['calls']:9}x  {e['section']}")
        if len(sections) > limit:
            print(f"    ... {len(sections) - limit} more")


def _optional_ms(value):
    return "unavailable" if value is None else f"{value:.2f} ms"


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
    trigger = m.get("trigger")
    trigger_frame = trigger.get("spikeFrame") if isinstance(trigger, dict) else None
    if type(trigger_frame) is int:
        summary["triggerFrame"] = trigger_frame
    if a.worst:
        summary["worstFrames"] = worst_frames(s, a.worst)

    if a.json:
        print(json.dumps(summary, indent=2))
    else:
        fs = summary["frameStats"]
        print(f"{summary['session']}  reason={summary['reason']}  game={summary['game']}  format=v{s.version}  truncated={s.truncated}")
        if "triggerFrame" in summary:
            print(f"  Auto-dump trigger frame: {summary['triggerFrame']}")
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
