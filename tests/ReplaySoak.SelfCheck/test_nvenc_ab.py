"""Offline comparison tests, no GPU, FFmpeg, screen capture or encoder launch."""
import copy
from pathlib import Path
import tempfile
import unittest

import nvenc_ab as ab


def fixture():
    return dict(adapter="NVIDIA GeForce RTX 3070", sourceSha256="A", codec="HEVC", bits=10,
                height=1440, mbps=30, record=False, warmup=10, pairs=1, order=ab.order(1))


def sample(mode="Quality"):
    q = mode == "Quality"
    settings = dict(Backend="NVENC", Adapter=fixture()["adapter"], Codec="HEVC", Bits=10, Profile="Main10",
                    Width=2560, Height=1440, Fps=60, RequestedMode=mode, RequestedBps=30000000,
                    RateControl="VBR-CQ" if q else "CBR",
                    Nvenc=dict(Preset=4, Tuning="HQ", Gop=120, BFrames=0, BFrameRef=False, Lookahead=0,
                               Multipass=0, SpatialAq=False, TemporalAq=False, Buffers=8,
                               AverageBps=0 if q else 30000000, MaxBps=60000000 if q else 30000000,
                               VbvBits=60000000 if q else 30000000, TargetQuality=25.41015625 if q else None))
    times = dict(Count=3599, P99=1.0, Max=5.0)
    return dict(Schema=ab.SCHEMA, Source="file", SourceSha256="A", SeekSeconds=60, DurationSeconds=60,
                Warmup=10, RequestedBits=10, RecordMp4=False, PullPacingEnabled=True,
                Opened=settings, Final=copy.deepcopy(settings),
                Feed=dict(Frames=3600, StartUnixMs=100000, Gap=times, MissedDeadlines=1, IsHighResolution=True,
                          Upload=times, Read=times, Lateness=times, SpanMs=59984),
                Output=dict(Packets=3600, Mbps=41 if q else 30, MissingSlots=0, ExtraPacketsInSlot=0,
                            NonIncreasingDts=0, LongestMissingSlots=0, PtsBeforeDts=0, ReorderedPts=0),
                Counts=dict(Fresh=3600, Repeated=0, Dropped=0, Late=0, NoSlot=0, Over100=0,
                            PullCandidates=3600, PullSkipped=0, PacerBlocked=0, MaxSelectedAgeMs=15),
                Calls={name: times for name in ("DeviceWait", "Copy", "Map", "Picture")},
                Queue=dict(MaxDepth=1, MaxAgeMs=5, Wait=times), Submit=times, ToOutput=times,
                NvencCounters=dict(Busy=0, NeedMoreInput=2, DroppedInput=0, DroppedOutput=0, Fatal=0, Fallback=0),
                SessionMaxInFlight=3)


class Comparison(unittest.TestCase):
    def test_order_and_settings(self):
        self.assertEqual(ab.order(3), ["Quality", "Economy", "Economy", "Quality", "Quality", "Economy"])
        self.assertEqual(*(ab.accepted(sample(m), fixture(), m) for m in ab.MODES))

    def test_refuse_legacy_assembly_without_launch(self):
        with tempfile.TemporaryDirectory() as d:
            old = Path(d) / "Aura.dll"
            old.write_bytes(b"old build")
            with self.assertRaisesRegex(ValueError, "Nothing launched"):
                ab.supported_build(old)

    def test_fallback_or_changed_path_is_not_a_result(self):
        for field, value in (("Backend", "MFT"), ("Backend", "NVENC-host"), ("Adapter", "Other"),
                             ("Bits", 8), ("RateControl", "CBR"), ("Fps", 30), ("RequestedMode", "Economy")):
            with self.subTest(field=field, value=value), self.assertRaises(ValueError):
                report = sample()
                report["Opened"][field] = report["Final"][field] = value
                ab.accepted(report, fixture(), "Quality")
        for field, value in (("SourceSha256", "B"), ("PullPacingEnabled", False),
                             ("RecordMp4", True), ("Calls", None), ("Warmup", 120)):
            with self.subTest(field=field), self.assertRaises(ValueError):
                ab.accepted(sample() | {field: value}, fixture(), "Quality")

    def test_late_driver_failure_is_not_a_comparable_result(self):
        for key in ("Fatal", "Fallback"):
            report = sample()
            report["NvencCounters"][key] = 1
            with self.assertRaisesRegex(ValueError, "Fatal"):
                ab.accepted(report, fixture(), "Quality")

    def test_short_or_reconfigured_trial_fails(self):
        report = sample()
        report["Feed"]["Frames"] = 3599
        with self.assertRaises(ValueError):
            ab.accepted(report, fixture(), "Quality")
        report = sample()
        report["Final"]["Nvenc"]["SpatialAq"] = True
        with self.assertRaises(ValueError):
            ab.accepted(report, fixture(), "Quality")

    def test_packet_count_is_not_motion(self):
        data = ab.marker_counts([None, None, 10, 11, 11, None, 14, 13, 99], first=9, count=7)
        self.assertEqual([data[k] for k in ("leadUnmarked", "unique", "missing", "longestMissing",
                                           "repeated", "unreadable", "backwards", "outOfRange")],
                         [2, 4, 3, 1, 1, 1, 1, 1])
        with self.assertRaises(ValueError):
            ab.marker_counts([None, None], first=0, count=2)

    def test_check_stream_against_accepted_settings(self):
        video = dict(codec_name="hevc", profile="Main 10", pix_fmt="yuv420p10le", width=2560, height=1440)
        ab.check_stream(video, sample()["Opened"] | {"SpsProfile": "Main10"})
        with self.assertRaisesRegex(ValueError, "SPS"):
            ab.check_stream(video, sample()["Opened"] | {"SpsProfile": "Main"})
        for field, value in (("pix_fmt", "yuv420p"), ("profile", "Main"), ("codec_name", "h264")):
            with self.subTest(field=field), self.assertRaises(ValueError):
                ab.check_stream(video | {field: value}, sample()["Opened"])

    def test_unknown_counter_is_not_zero_and_startup_is_excluded(self):
        with tempfile.TemporaryDirectory() as d:
            p = Path(d) / "1.csv"
            self.assertIsNone(ab.read_counters(p, 0)["rss_bytes"])
            p.write_text("utc,rss_bytes,gpu_copy_max_pct,gpu_videoencode_max_pct\n"
                         "1970-01-01T00:00:00.0000000Z,700,1,1\n"
                         "1970-01-01T00:00:02.0000000Z,23,0,\n"
                         "1970-01-01T00:01:00.0100000Z,800,5,5\n", encoding="utf-8")
            result = ab.read_counters(p, 0)
            self.assertEqual(result["rss_bytes"]["median"], 23)
            self.assertEqual(result["gpu_copy_max_pct"]["median"], 0)
            self.assertIsNone(result["gpu_videoencode_max_pct"])

    def test_aggregate_rejects_unmatched_presets(self):
        for preset in (4, 5):
            with self.subTest(preset=preset), tempfile.TemporaryDirectory() as d:
                root = Path(d)
                ab.write_new(root / "plan.json", fixture())
                ab.write_new(root / "01-Quality.json", sample())
                control = sample("Economy")
                control["Opened"]["Nvenc"]["Preset"] = control["Final"]["Nvenc"]["Preset"] = preset
                ab.write_new(root / "02-Economy.json", control)
                if preset == 4:
                    result = ab.summarize(root)
                    self.assertEqual(result["medians"]["Quality"]["mbps"], 41)
                    self.assertEqual(result["medians"]["Economy"]["mbps"], 30)
                    self.assertEqual(result["feedLateInTrials"], [1, 2])
                    self.assertEqual(result["medians"]["Quality"]["maxSelectedAgeMs"], 15)
                    self.assertEqual(result["medians"]["Economy"]["inputGapMaxMs"], 5)
                else:
                    with self.assertRaisesRegex(ValueError, "presets"):
                        ab.summarize(root)


if __name__ == "__main__":
    unittest.main()
