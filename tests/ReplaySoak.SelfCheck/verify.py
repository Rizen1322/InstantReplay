"""Synthetic fixtures, independent media verification and post-warmup samples. Python 3.10+."""
import argparse
import array
import csv
import hashlib
import json
import math
from pathlib import Path
import re
import statistics
import subprocess
import sys


def require(condition, message):
    if not condition:
        raise ValueError(message)


def ffmpeg(*args):
    return subprocess.check_output(["ffmpeg", "-nostdin", "-v", "error", "-xerror", *args])


def ffprobe(path, *args):
    return subprocess.check_output(["ffprobe", "-v", "error", *args, path])


def make(root):
    root.mkdir(parents=True)
    source = root / "source.h264"
    ffmpeg("-f", "lavfi", "-i", "testsrc2=s=640x360:r=60:d=8", "-c:v", "libx264",
           "-threads", "2", "-preset", "veryfast", "-b:v", "6M", "-g", "60", "-bf", "0",
           "-x264-params", "repeat-headers=1:scenecut=0", "-f", "h264", source)
    (root / "source.csv").write_bytes(ffprobe(source, "-select_streams", "v",
        "-show_entries", "packet=size,flags", "-of", "csv=p=0"))
    for name, freq, channels, rate in [("game", 440, "2", "128k"), ("mic", 880, "1", "96k")]:
        ffmpeg("-f", "lavfi", "-i", f"sine=f={freq}:r=48000:d=8", "-ac", channels,
               "-c:a", "aac", "-b:a", rate, "-f", "adts", root / (name + ".aac"))


def samples(raw):
    pcm = array.array("f")
    pcm.frombytes(raw)
    if sys.byteorder != "little":
        pcm.byteswap()
    return pcm


def recovery(root):
    root.mkdir(parents=True)
    project = Path(__file__).parent.resolve()
    subprocess.run(["dotnet", "build", project, "-c", "Release", "--nologo"], check=True)
    for name, keys, prefix in [("regular", list(range(0, 1800, 60)), 1740),
                               ("initial", [0], 1680), ("interrupted", [0, 60, 120], 1680)]:
        source = root / (name + ".h264")
        gop = "60" if name == "regular" else "30000"
        minimum = "1" if name == "interrupted" else gop
        opts = ["-force_key_frames", "0,2,4"] if name == "interrupted" else []
        config = f"keyint={gop}:min-keyint={minimum}:scenecut=0:bframes=0:repeat-headers=1:aud=1"
        ffmpeg("-f", "lavfi", "-i", "testsrc2=s=320x180:r=30", "-frames:v", "1800", "-c:v", "libx264",
               "-preset", "veryfast", "-threads", "2", "-b:v", "750k", "-x264-params", config,
               *opts, "-f", "h264", source)
        packets = ffprobe(source, "-select_streams", "v", "-show_entries", "packet=size,flags", "-of", "csv=p=0")
        Path(str(source) + ".csv").write_bytes(packets)
        require([i for i, p in enumerate(packets.splitlines()) if b"K" in p] == keys, "Wrong input keyframes")
        reference = frame_hashes(source)
        require(len(reference) == 1800, "Incomplete recovery fixture")
        subprocess.run(["dotnet", "run", "--project", project, "--no-build", "-c", "Release",
                        "--", "--recovery", source.resolve()], check=True)
        for suffix, n in [(".mp4", 1800), (".prefix.mp4", prefix), (".recovered.mp4", prefix)]:
            path = Path(str(source) + suffix)
            require(frame_hashes(path) == reference[:n], f"{path}: wrong decoded frames")
            frames = json.loads(ffprobe(path, "-select_streams", "v", "-show_entries",
                                        "packet=dts,flags", "-of", "json"))["packets"]
            require([i for i, p in enumerate(frames) if "K" in p["flags"]] == [i for i in keys if i < n],
                    f"{path}: wrong keyframe flags")
            require(all(a["dts"] < b["dts"] for a, b in zip(frames, frames[1:])), f"{path}: nonmonotone DTS")
            print("PASS", path.name, n, "decoded frames, matching IDRs and strict DTS", flush=True)


def impulses():
    # Exercise the actual filter string in both graph shapes, before AAC priming.
    timing = Path(__file__).resolve().parents[2] / "src/Aura/Core/Tools/VideoSyncTiming.cs"
    current = re.search(r'const string MixLimiter = "([^"]+)"', timing.read_text(encoding="utf-8")).group(1)
    source = "aevalsrc='0.8*eq(n,4800)+0.8*eq(n,9552)':s=48000:d=0.2"
    for trim in ("", ",apad,atrim=duration=0.2,asetpts=PTS-STARTPTS"):
        for label, limiter in [("control", current.replace(":latency=1", "")), ("Aura", current)]:
            graph = ("[0:a]asplit=2[a][b];[a][b]amix=inputs=2:duration=longest:normalize=0,"
                     + limiter + trim + "[out]")
            y = samples(ffmpeg("-f", "lavfi", "-i", source, "-filter_complex", graph, "-map", "[out]",
                               "-c:a", "pcm_f32le", "-f", "f32le", "-"))
            positions = [i for i, v in enumerate(y) if abs(v) > .1]
            print(label, "trim" if trim else "preview", len(y), positions, round(max(y), 5))
            require(len(y) == 9600 and abs(max(y) - .97) < .00001, "Length or peak changed")
            if label == "Aura":
                require(positions == [4800, 9552], "Limiter shifted the attack or cut off the tail")


def frame_hashes(path):
    raw = ffmpeg("-threads", "2", "-i", path, "-map", "0:v", "-fps_mode", "passthrough",
                 "-hash", "sha256", "-f", "framehash", "-")
    return [line.rsplit(b",", 1)[1].strip() for line in raw.splitlines() if not line.startswith(b"#")]


def amplitude(pcm, freq):
    omega = 2 * math.pi * freq / 48000
    part = pcm[24000:72000]
    x = sum(v * math.cos(omega * i) for i, v in enumerate(part))
    y = sum(v * math.sin(omega * i) for i, v in enumerate(part))
    return math.hypot(x, y) * 2 / len(part)


def verify_clip(path, reference, start, count):
    info = json.loads(ffprobe(path, "-show_streams", "-show_packets", "-show_entries",
        "stream=codec_name,avg_frame_rate,start_time,duration,channels,sample_rate:packet=stream_index,dts",
        "-of", "json"))
    streams = info["streams"]
    require([s["codec_name"] for s in streams] == ["h264", "aac", "aac"], f"{path}: wrong tracks")
    require(streams[0]["avg_frame_rate"] == "60/1" and float(streams[0]["start_time"]) == 0,
            f"{path}: wrong video rate or start")
    for idx, s in enumerate(streams):
        dts = [p["dts"] for p in info["packets"] if p["stream_index"] == idx]
        require(dts and all(a < b for a, b in zip(dts, dts[1:])), f"{path}: nonmonotone DTS {idx}")
        offset = float(s["start_time"])
        delta = offset + float(s["duration"]) - count / 60
        require(abs(offset) < .022 and abs(delta) < .022, f"{path}: stream {idx} drift {offset}, {delta}")
        if idx == 0:
            require(len(dts) == count, f"{path}: wrong frame count")
            require(frame_hashes(path) == [reference[i % len(reference)] for i in range(start, start + count)],
                    f"{path}: decoded video differs")
        else:
            require(s["channels"] == 3 - idx and s["sample_rate"] == "48000", f"{path}: wrong AAC format")
            pcm = samples(ffmpeg("-i", path, "-map", f"0:{idx}", "-ac", "1", "-f", "f32le", "-"))
            signal = amplitude(pcm, idx * 440)
            other = amplitude(pcm, (3 - idx) * 440)
            require(signal > .05 and other < signal * .01, f"{path}: wrong tone {signal}, {other}")
    print(path.name, count, "decoded frames OK, strict DTS, stereo 440 Hz, mono 880 Hz, starts",
          [s["start_time"] for s in streams])


def check(out, expected, minutes, decode_each=False):
    with (out / "metrics.csv").open(encoding="utf-8-sig") as file:
        rows = [{k: float(v) for k, v in r.items()} for r in csv.DictReader(file)]
    seconds = len(rows)
    require(expected is None or seconds == expected, f"Expected {expected} seconds, found {seconds}")
    require(seconds >= 12 and (seconds % 60 == 0 or seconds % 60 >= 12), "Incomplete minute of operations")
    require(all(r["frames"] == (i + 1) * 60 and r["drops"] == 0 for i, r in enumerate(rows)),
            "Missing metrics or dropped video")
    if "disk" in rows[0]:
        require(all(r["disk"] == rows[0]["disk"] and r["flush_errors"] == r["unlock_errors"] == 0
                    for r in rows), "Replay storage changed or reported errors")
    clips = {}
    for minute in range((seconds + 59) // 60):
        start = minute * 3600
        clips[out / f"record-{start}.mp4"] = (start, 360)
        clips[out / f"replay-{start + 719}.mp4"] = (start + 420, 300)
    require(set(out.glob("*.mp4")) == set(clips) and not list(out.glob("*.part*")), "Missing/extra files")
    reference = frame_hashes(out.parent / "source.h264")
    require(len(reference) == 480, "Wrong decoded input frame count")
    verified = set()
    for path, (start, count) in clips.items():
        key = (hashlib.sha256(path.read_bytes()).digest(), start % 480, count)
        if not decode_each and key in verified:
            continue
        verify_clip(path, reference, start, count)
        verified.add(key)
    decoded = len(clips) if decode_each else len(verified)
    print(f"PASS: {len(clips)} files, {decoded} decoded, {len(verified)} distinct file/phase combinations")
    summarize(rows)
    if minutes:
        minute_samples(rows, minutes)


def minute_samples(rows, destination):
    with destination.open("x", encoding="utf-8", newline="") as out:
        writer = csv.writer(out, lineterminator="\n")
        writer.writerow("minute,frames,elapsed_s,cpu_s,rss_median_B,rss_max_B,handles_low,handles_high,"
                        "managed_median_B,ring_max_B,audio_max_B,drops,add_max_us,late_max_ms,"
                        "finish_ms,discard_ms,save_ms".split(","))
        for start in range(0, len(rows), 60):
            part = rows[start:start+60]
            last = part[-1]
            def values(k):
                return [int(r[k]) for r in part]

            writer.writerow([1+start//60, int(last["frames"]), last["elapsed_s"], last["cpu_s"],
                             int(statistics.median(values("rss_bytes"))), max(values("rss_bytes")),
                             min(values("handles")), max(values("handles")),
                             int(statistics.median(values("managed_bytes"))),
                             max(values("ring_bytes")), max(values("audio_bytes")), int(last["drops"]),
                             max(r["max_add_us"] for r in part), max(r["max_late_ms"] for r in part),
                             part[5]["finish_ms"], part[9]["finish_ms"], part[11]["save_ms"]])


def summarize(rows):
    warmup = 600 if len(rows) >= 900 else 0
    data = rows[warmup:]
    first, last = data[0], data[-1]
    wall = last["elapsed_s"] - first["elapsed_s"]
    print(f"{len(rows)} media s, {warmup} s warmup, {wall:.3f} measured wall s, "
          f"{(last['cpu_s'] - first['cpu_s']) / wall * 100:.3f}% of one CPU")
    live = [r["after_gc_bytes"] for r in rows if r.get("after_gc_bytes", 0) > 0]
    if live:
        print("Accelerated test only, bytes after full GC every ten media minutes", live)
    counters = ["rss_bytes", "handles", "managed_bytes", "ring_bytes", "audio_bytes"]
    if "disk" in first:
        print("Storage:", "disk" if first["disk"] else "RAM")
        counters += ["arena_resident_bytes", "arena_reserved_bytes", "flush_backlog", "max_wake_late_ms"]
    for key in counters:
        values = [r[key] for r in data]
        n = min(300, len(data) // 2)
        print(key, f"first/last {n}s median", statistics.median(values[:n]), statistics.median(values[-n:]),
              "min/max", min(values), max(values))
    for key in ["max_add_us", "max_late_ms", "finish_ms", "discard_ms", "save_ms"]:
        if key in ("finish_ms", "discard_ms", "save_ms"):
            phase = {"finish_ms": 6, "discard_ms": 10, "save_ms": 12}[key]
            column = "save_ms" if key == "save_ms" else "finish_ms"
            values = sorted(r[column] for r in data if r["frames"] % 3600 == phase * 60)
        else:
            values = sorted(r[key] for r in data)
        if values:
            print(key, "n/p50/p95/max", len(values), statistics.median(values),
                  values[math.ceil(.95 * len(values)) - 1], values[-1])


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--make", metavar="NEW_DIR", type=Path)
    mode.add_argument("--check", metavar="SOAK_DIR", type=Path)
    mode.add_argument("--impulses", action="store_true")
    mode.add_argument("--recovery", metavar="NEW_DIR", type=Path)
    parser.add_argument("--seconds", type=int, help="Require this many media seconds when checking")
    parser.add_argument("--minutes", type=Path, help="Write a new per-minute CSV when checking")
    parser.add_argument("--decode-each", action="store_true", help="Decode every MP4 including duplicate files")
    args = parser.parse_args()
    if not args.check and (args.seconds is not None or args.minutes or args.decode_each):
        parser.error("--seconds, --minutes and --decode-each require --check")
    if args.make:
        make(args.make)
    elif args.recovery:
        recovery(args.recovery)
    elif args.check:
        check(args.check, args.seconds, args.minutes, args.decode_each)
    else:
        impulses()
