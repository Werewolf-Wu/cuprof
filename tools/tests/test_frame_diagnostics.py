import gzip
import json
import struct
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

TOOLS = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(TOOLS))
import cuprof

METADATA = {"version": 1, "tickFrequency": 1000, "phaseNames": [None, "EarlyUpdate"],
            "processId": 123, "mainThreadId": 456, "frameBreakdown": True, "modCallbacks": False}
SECTIONS = ["Engine/Update", "Callback/example/Example.Update"]
HEADER = struct.Struct("<IIdffffqqqBBBBBBiiiiiiH")
WALL = struct.pack("<5qBHHqq", 200, 49, 21, 20, 10, 1, 0xffff, 1, 0, 200)


def trailer(flags, fields=b"", start=100, stop=400):
    return struct.pack("<4sBqq", b"DIA1", flags, start, stop) + fields


def frame(number, tail=b"", *, version=2, count=2, flags=0):
    entry = struct.Struct("<HfH" if version == 1 else "<HfI")
    sections = entry.pack(0, 20., 3) + entry.pack(1, 70., 2)
    return (HEADER.pack(HEADER.size + len(sections) + len(tail), number, 1., 300., 0., 0., 1.,
                        100, 200, 300, 0, 0, 0, 0, flags, 0, 1, 2, 3, 4, 5, 6, count)
            + sections + tail)


class DiagnosticsTest(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.path = Path(temp.name)

    def session(self, *frames, version=2, metadata=METADATA, gzip_cut=False, trigger=None):
        m = {"sections": SECTIONS}
        if metadata is not None:
            m["frameDiagnostics"] = metadata
        if trigger is not None:
            m["trigger"] = trigger
        (self.path / "manifest.json").write_text(json.dumps(m), encoding="utf-8")
        data = struct.pack("<4sHH", b"CUPF", version, 1) + b"".join(frames)
        (self.path / "frames.bin.gz" if gzip_cut else self.path / "frames.bin").write_bytes(
            gzip.compress(data)[:-8] if gzip_cut else data)
        return cuprof.load(self.path)

    def test_old_versions_preserve_frames_and_sections(self):
        for version in (1, 2):
            with self.subTest(version=version):
                s = self.session(frame(11, version=version), version=version, metadata=None)
                self.assertEqual(s.frames[0]["frameMs"], 300.)
                self.assertEqual(s.sections, [(0, 0, 20., 3), (0, 1, 70., 2)])
                self.assertEqual(s.frame_diagnostics, {})
                self.assertFalse(s.truncated)

    def test_wall_and_empty_trailers(self):
        s = self.session(frame(11, trailer(1, WALL)), frame(12, trailer(0, start=-1)), frame(13))
        d = s.frame_diagnostics[0]
        self.assertEqual((d["startTick"], d["endTick"], d["tickFrequency"]), (100, 400, 1000))
        self.assertEqual(d["wall"], {"beforeFirstPhaseTicks": 200, "measuredChildrenTicks": 49,
                                    "insidePhaseGapsTicks": 21, "betweenPhasesTicks": 20,
                                    "afterLastPhaseTicks": 10, "longestGapKind": 1, "fromPhase": 0xffff,
                                    "toPhase": 1, "gapStartOffsetTicks": 0, "gapDurationTicks": 200})
        self.assertEqual(s.frame_diagnostics[1], {"startTick": -1, "endTick": 400, "tickFrequency": 1000})
        self.assertNotIn(2, s.frame_diagnostics)
        self.assertFalse(s.truncated)

    def test_malformed_trailer_does_not_consume_next_record(self):
        cases = (b"DIA1", trailer(1, WALL[:-1]), trailer(1, WALL, start=-1),
                 trailer(0, start=401), trailer(1, WALL, stop=399),
                 trailer(1, struct.pack("<5qBHHqq", 200, 49, 21, 20, 10, 1, 0xffff, 1, 0, 201)),
                 trailer(1, struct.pack("<5qBHHqq", 200, 49, 21, 20, 10, 5, 0xffff, 1, 0, 200)))
        for bad in cases:
            with self.subTest(tail=bad):
                s = self.session(frame(11, bad), frame(12, trailer(1, WALL)))
                self.assertEqual([x["frame"] for x in s.frames], [11, 12])
                self.assertEqual(len(s.sections), 4)
                self.assertEqual(list(s.frame_diagnostics), [1])
                self.assertTrue(s.truncated)

    def test_decodes_cpu_and_etw_independently_of_wall(self):
        timing = struct.pack("<qq", 300000, 10000)
        emission = struct.pack("<qq", 401, 404)
        s = self.session(frame(11, trailer(0x0b, WALL + timing + emission)),
                         frame(12, trailer(0x02, struct.pack("<qq", 0, -1), start=-1)),
                         frame(13, trailer(0x08, emission)))
        self.assertFalse(s.truncated)
        first, missing, event = (s.frame_diagnostics[i] for i in range(3))
        self.assertEqual((first["mainThreadCpu100ns"], first["beforeFirstPhaseCpu100ns"]), (300000, 10000))
        self.assertEqual((missing["mainThreadCpu100ns"], missing["beforeFirstPhaseCpu100ns"]), (0, -1))
        self.assertEqual(event["etw"], {"emitStartTick": 401, "emitEndTick": 404})
        self.assertNotIn("wall", event)

    def test_rejects_bad_cpu_and_etw_intervals(self):
        cases = (trailer(0x02, b""), trailer(0x02, struct.pack("<qq", -2, 0)),
                 trailer(0x08, struct.pack("<q", 401)), trailer(0x08, struct.pack("<qq", 399, 404)),
                 trailer(0x08, struct.pack("<qq", 404, 401)),
                 trailer(0x08, struct.pack("<qq", 401, 404), start=-1))
        for bad in cases:
            with self.subTest(tail=bad):
                s = self.session(frame(11, bad), frame(12, trailer(1, WALL)))
                self.assertTrue(s.truncated)
                self.assertEqual(list(s.frame_diagnostics), [1])

    def test_callback_max_uses_record_sections_not_manifest_switch(self):
        callbacks = struct.pack("<HHq", 1, 1, 55)
        s = self.session(frame(11, trailer(4, callbacks)), frame(12, trailer(0)))
        self.assertFalse(s.truncated)
        self.assertEqual(s.frame_diagnostics[0]["callbackMaxTicks"], {1: 55})
        self.assertNotIn("callbackMaxTicks", s.frame_diagnostics[1])

    def test_rejects_short_unmatched_or_unsorted_callbacks(self):
        for fields in (b"", struct.pack("<H", 1), struct.pack("<HHq", 1, 0, 55),
                       struct.pack("<HHq", 1, 3, 55), struct.pack("<HHq", 1, 1, -1),
                       struct.pack("<HHqHq", 2, 1, 55, 1, 50), struct.pack("<H", 0)):
            with self.subTest(fields=fields):
                s = self.session(frame(11, trailer(4, fields)), frame(12, trailer(1, WALL)))
                self.assertTrue(s.truncated)
                self.assertEqual(list(s.frame_diagnostics), [1])

    def test_unknown_trailer_and_invalid_frequency_are_skipped(self):
        for version, metadata, tail in ((2, METADATA, b"DIAX"), (2, METADATA, trailer(0x80)),
                                        (2, METADATA, b"DIA1\x80"),
                                        (1, METADATA, trailer(1, WALL)), (2, None, trailer(1, WALL)),
                                        (2, {**METADATA, "version": 2}, trailer(1, WALL)),
                                        (2, {**METADATA, "tickFrequency": 0}, trailer(1, WALL))):
            with self.subTest(version=version, metadata=metadata, tail=tail):
                s = self.session(frame(11, tail, version=version), version=version, metadata=metadata)
                self.assertEqual(s.frames[0]["frame"], 11)
                self.assertEqual(s.frame_diagnostics, {})
                self.assertFalse(s.truncated)

    def test_section_overrun_stops_at_previous_record(self):
        s = self.session(frame(11), frame(12, count=3), frame(13))
        self.assertEqual([x["frame"] for x in s.frames], [11])
        self.assertEqual(s.sections, [(0, 0, 20., 3), (0, 1, 70., 2)])
        self.assertTrue(s.truncated)

    def test_truncated_gzip_preserves_complete_frame(self):
        s = self.session(frame(11, trailer(1, WALL)), frame(12)[:50], gzip_cut=True)
        self.assertEqual([x["frame"] for x in s.frames], [11])
        self.assertIn(0, s.frame_diagnostics)
        self.assertTrue(s.truncated)

    def cli(self, *args):
        return subprocess.check_output([sys.executable, "-B", str(TOOLS / "cuprof.py"), str(self.path), *args],
                                       encoding="utf-8")

    def test_worst_cli_preserves_legacy_fields_and_reports_diagnostics(self):
        fields = WALL + struct.pack("<qqHHqqq", 300000, 10000, 1, 1, 55, 401, 404)
        self.session(frame(11, trailer(15, fields)))
        result = json.loads(self.cli("--worst", "1", "--json"))["worstFrames"][0]
        self.assertEqual((result["frame"], result["frameMs"], result["engineMs"], result["untimedMs"]),
                         (11, 300., 20., 280.))
        self.assertEqual((result["cpuMainMs"], result["gpuMs"]), (0., 0.))
        d = result["diagnostics"]
        self.assertEqual((d["mainThreadCpuMs"], d["beforeFirstPhaseCpuMs"]), (30., 1.))
        self.assertEqual(d["wall"], {"beforeFirstPhaseMs": 200., "measuredChildrenMs": 49.,
                                     "insidePhaseGapsMs": 21., "betweenPhasesMs": 20., "afterLastPhaseMs": 10.,
                                     "longestGap": {"kind": "beforeFirstPhase", "fromPhase": None,
                                                    "toPhase": "EarlyUpdate", "startOffsetMs": 0., "durationMs": 200.}})
        self.assertEqual(d["callbacks"], [{"section": SECTIONS[1], "totalMs": 70., "calls": 2, "maxMs": 55.}])
        self.assertEqual(d["etw"], {"processId": 123, "mainThreadId": 456, "emitStartTick": 401,
                                    "emitEndTick": 404, "alignmentWidthMs": 3.,
                                    "frameStartBeforeEventMs": [301., 304.], "frameEndBeforeEventMs": [1., 4.]})
        text = self.cli("--worst", "1").split("\nframe 11", 1)[1]
        self.assertNotIn("untimed (", text)
        self.assertIn("CPU/GPU frame timing unavailable", text)
        self.assertIn("Longest gap: beforeFirstPhase (EarlyUpdate)", text)
        self.assertIn("Windows main-thread CPU: frame 30.00 ms, before first phase 1.00 ms", text)
        self.assertIn("ETW alignment coarse", text)
        self.assertIn("frame start [301.000, 304.000] ms, frame end [1.000, 4.000] ms", text)
        self.assertEqual(text.count(SECTIONS[1]), 1)
        self.assertIn("(max 55.00 ms)", text)

    def test_worst_reports_unknown_phase_and_unavailable_wall_and_cpu(self):
        s = self.session(frame(11, trailer(1, WALL)), frame(12, trailer(2, struct.pack("<qq", -1, 0))),
                         metadata={**METADATA, "phaseNames": [None]})
        valid, partial = [f["diagnostics"] for f in cuprof.worst_frames(s, 2)]
        self.assertEqual(valid["wall"]["longestGap"]["toPhase"], "phase#1")
        self.assertIsNone(partial["wall"])
        self.assertIsNone(partial["mainThreadCpuMs"])
        self.assertEqual(partial["beforeFirstPhaseCpuMs"], 0.)
        self.assertIn("Frame breakdown unavailable for this frame", self.cli("--worst", "2"))

    def test_trigger_frame_is_explicit_and_independent_of_worst_frame(self):
        for trigger in ({"spikeFrame": 12}, {"spikeTime": 1.}, {"spikeFrame": "12"}, {"spikeFrame": True}):
            with self.subTest(trigger=trigger):
                self.session(frame(11), frame(12), trigger=trigger)
                result = json.loads(self.cli("--worst", "1", "--json"))
                self.assertEqual(result["worstFrames"][0]["frame"], 11)
                text = self.cli()
                if type(trigger.get("spikeFrame")) is int:
                    self.assertEqual(result["triggerFrame"], 12)
                    self.assertIn("Auto-dump trigger frame: 12", text)
                else:
                    self.assertNotIn("triggerFrame", result)
                    self.assertNotIn("Auto-dump trigger frame:", text)
