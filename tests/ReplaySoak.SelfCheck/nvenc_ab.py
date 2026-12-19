"""Analyze marked video, or explicitly run an isolated Windows encoder comparison. No capture."""
import argparse
import csv
import datetime
import hashlib
import json
import math
import os
import re
from pathlib import Path
import shutil
import statistics
import subprocess
import sys

from capture_probe import marker
from verify import ffprobe, require

SCHEMA = "Aura.ExclusiveEncodeFile.v1"
MODES = ("Quality", "Economy")
FPS = 60
N = 60 * FPS


def digest(path):
    h = hashlib.sha256()
    with open(path, "rb") as src:
        for block in iter(lambda: src.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest().upper()


def write_new(path, value):
    with path.open("x", encoding="utf-8") as dst:
        json.dump(value, dst, indent=2, ensure_ascii=False, allow_nan=False)
        dst.write("\n")


def marker_counts(ids, first=N, count=N):
    # The encoder file may start with an unmarked static warmup. Never ignore
    # missing IDs at either boundary, even when no reliable neighbor survived.
    start = next((i for i, n in enumerate(ids) if n is not None), None)
    require(start is not None, "No readable frame markers")
    seen = set()
    repeated = backwards = invalid = outside = streak = longest = 0
    prev = None
    for n in ids[start:]:
        if n is None:
            invalid += 1
        elif not first <= n < first + count:
            outside += 1
        else:
            repeated += n == prev
            backwards += prev is not None and n < prev
            seen.add(n)
        streak = streak + 1 if n is not None and n == prev else 0
        longest = max(longest, streak)
        prev = n
    hole = gap = 0
    for n in range(first, first + count):
        hole = hole + 1 if n not in seen else 0
        gap = max(gap, hole)
    return dict(leadUnmarked=start, unique=len(seen), missing=count-len(seen), longestMissing=gap,
                repeated=repeated, longestRepeat=longest, backwards=backwards,
                unreadable=invalid, outOfRange=outside)


def inspect_clip(path, first=N, count=N, source=False, crop=None):
    """Decode a marked clip independently. The full source has no warmup."""
    require(0 <= first and 1 <= count and first + count <= 65536, "Invalid marker range")
    if crop:
        require(not source and re.fullmatch(r"[1-9]\d*:[1-9]\d*:\d+:\d+", crop), "Invalid crop geometry")
    video_filter = ("crop=" + crop + "," if crop else "") + "scale=160:90:flags=area,format=gray"
    stream = json.loads(ffprobe(path, "-select_streams", "v:0", "-show_entries",
        "stream=codec_name,profile,pix_fmt,width,height,avg_frame_rate:packet=pts_time,dts_time",
        "-of", "json"))
    video, packets = stream["streams"][0], stream["packets"]
    pts = [float(p["pts_time"]) for p in packets]
    dts = [float(p["dts_time"]) for p in packets]
    require(packets and all(math.isfinite(x) for x in pts + dts), "Missing timestamps")
    # Decode all frames in display order. ffmpeg must not fill gaps for us.
    cmd = ["ffmpeg", "-nostdin", "-v", "error", "-xerror", "-threads", "3", "-i", str(path),
           "-map", "0:v:0", "-an", "-vf", video_filter,
           "-fps_mode", "passthrough", "-f", "rawvideo", "-"]
    ids = []
    black = 0
    with subprocess.Popen(cmd, stdout=subprocess.PIPE) as proc:
        while True:
            frame = proc.stdout.read(160 * 90)
            if not frame:
                break
            require(len(frame) == 160 * 90, "Truncated frame")
            n = marker(frame)
            if n is None and max(frame) < 32:
                black += 1
            ids.append(n)
        require(proc.wait() == 0 and len(ids) == len(packets), "Decoder failed or packet/frame mismatch")
    if source:
        require(len(ids) >= 2 * N and ids[N:2*N] == list(range(N, 2*N)), "Invalid 60–120 s source window")
        # A VFR file with sequential markers can still be resampled by the input fps filter.
        require(all(abs(t - i / FPS) < .0001 for i, t in enumerate(sorted(pts)[:2*N])),
                "Source must start at zero with 60 distinct frames per second")
        first, count = 0, len(ids)
    shown = sorted(pts)
    deltas_ms = [(b-a) * 1000 for a, b in zip(shown, shown[1:])]
    return dict(video=video, packets=len(packets), repeatedPts=len(pts) - len(set(pts)),
                nonIncreasingDts=sum(b <= a for a, b in zip(dts, dts[1:])),
                reorderedPts=sum(b < a for a, b in zip(pts, pts[1:])),
                ptsBeforeDts=sum(p < d for p, d in zip(pts, dts)),
                maxPresentationGapMs=round(max(deltas_ms, default=0), 3),
                gapsOverOneAndHalfFrames=sum(v > 1500/FPS for v in deltas_ms),
                black=black, **marker_counts(ids, first, count))


def read_counters(path, start_ms):
    """Ignore startup, static warmup and shutdown. No value for an absent counter."""
    columns = ("cpu_machine_pct", "rss_bytes", "private_bytes", "handles", "gpu_videoencode_max_pct",
               "gpu_3d_max_pct", "gpu_copy_max_pct", "dedicated_bytes", "shared_bytes")
    samples = {k: [] for k in columns}
    if path.exists():
        with path.open(encoding="utf-8-sig", newline="") as data:
            for row in csv.DictReader(data):
                # Windows round-trip timestamps have seven decimal places, Python 3.10 reads six.
                utc = re.sub(r"(\.\d{6})\dZ$", r"\1Z", row["utc"])
                t = datetime.datetime.fromisoformat(utc.replace("Z", "+00:00")).timestamp() * 1000
                if not start_ms + 1000 <= t <= start_ms + 60000:
                    continue
                for col in columns:
                    raw = row.get(col)
                    if raw:
                        value = float(raw.replace(",", "."))
                        if math.isfinite(value) and value >= 0:
                            samples[col].append(value)
    return {k: dict(n=len(v), median=statistics.median(v), peak=max(v)) if v else None
            for k, v in samples.items()}


def accepted(report, plan, mode):
    """Require the same direct path, device and tools, allowing only RC fields to vary."""
    require(report["Schema"] == SCHEMA and report["Source"] == "file", "Unknown or non-file report")
    require(report["SourceSha256"] == plan["sourceSha256"], "Input changed")
    require(report["SeekSeconds"] == report["DurationSeconds"] == 60 and report["Warmup"] == plan["warmup"]
            and report["Feed"]["Frames"] == N and report["Output"]["Packets"] > 0, "Incomplete test")
    require(report["RecordMp4"] == plan["record"] and report["PullPacingEnabled"], "Recording path or pacer changed")
    s = report["Opened"]
    require(s["Backend"] == "NVENC" and s["Nvenc"] and s["Adapter"] == plan["adapter"],
            "Missing direct NVENC or unexpected GPU. See the report for the actual route.")
    require(s == report["Final"], "Encoder was reconfigured during the test")
    require(report["NvencCounters"]["Fatal"] == report["NvencCounters"]["Fallback"] == 0,
            "Fatal NVENC error or fallback during the trial")
    require(s["Codec"] == plan["codec"] and s["Bits"] == report["RequestedBits"] == plan["bits"]
            and (s["Width"], s["Height"], s["Fps"]) == (plan["height"] * 16 // 9, plan["height"], FPS),
            "Codec, bit depth, output size or fps mismatch")
    require(s["RequestedMode"] == mode and s["RequestedBps"] == plan["mbps"] * 1_000_000, "Selection mismatch")
    q = mode == "Quality"
    nv = s["Nvenc"]
    require(s["RateControl"] == ("VBR-CQ" if q else "CBR") and (nv["TargetQuality"] is not None) == q
            and nv["AverageBps"] == (0 if q else s["RequestedBps"])
            and nv["MaxBps"] == nv["VbvBits"] == s["RequestedBps"] * (2 if q else 1), "Rate control mismatch")
    require(report["Calls"] and all(report["Calls"][k]["Count"] for k in ("DeviceWait", "Copy", "Map", "Picture")),
            "Missing direct-call timings")
    require(s["Profile"] == (("Main10" if s["Bits"] == 10 else "Main") if s["Codec"] == "HEVC" else "preset"),
            "Encoder profile mismatch")
    return {key: nv[key] for key in ("Preset", "Tuning", "Gop", "BFrames", "BFrameRef", "Lookahead",
                                      "Multipass", "SpatialAq", "TemporalAq", "Buffers")} | {
        "profile": s["Profile"], "spsProfile": s.get("SpsProfile"),
        "highResolutionTimer": report["Feed"]["IsHighResolution"]}


def check_stream(video, session):
    codec, bits = session["Codec"], session["Bits"]
    require((video["width"], video["height"]) == (session["Width"], session["Height"])
            and video["codec_name"] == codec.lower(), "Decoded codec or geometry mismatch")
    require(video["pix_fmt"] == ("yuv420p10le" if bits == 10 else "yuv420p"), "Decoded depth mismatch")
    profile = video["profile"].replace(" ", "").removeprefix("Constrained")
    if codec == "HEVC":
        require(profile == session["Profile"], "HEVC profile mismatch")
    if session.get("SpsProfile"):
        require(profile == session["SpsProfile"], "SPS differs from decoded profile")


def summarize(root):
    plan = json.loads((root / "plan.json").read_text(encoding="utf-8"))
    rows = []
    tools = stream = cq = None
    require(1 <= plan["pairs"] <= 5 and plan["order"] == order(plan["pairs"]), "Unexpected trial order")
    for index, mode in enumerate(plan["order"], 1):
        base = root / f"{index:02}-{mode}"
        r = json.loads(base.with_suffix(".json").read_text(encoding="utf-8"))
        current = accepted(r, plan, mode)
        if tools is None:
            tools = current
        require(tools == current, "Different presets or optional encoder features between trials")
        if mode == "Quality":
            value = r["Opened"]["Nvenc"]["TargetQuality"]
            require(0 < value <= 51 and (cq is None or value == cq), "Inconsistent CQ")
            cq = value
        feed, output, counts = r["Feed"], r["Output"], r["Counts"]
        metrics = dict(mbps=output["Mbps"], feedMisses=feed["MissedDeadlines"],
                       emptySlots=output["MissingSlots"], extraSlots=output["ExtraPacketsInSlot"],
                       badDts=output["NonIncreasingDts"], late=counts["Late"], dropped=counts["Dropped"],
                       repeats=counts["Repeated"], freezesOver100=counts["Over100"],
                       busy=r["NvencCounters"]["Busy"], maxDepth=r["Queue"]["MaxDepth"],
                       maxAgeMs=r["Queue"]["MaxAgeMs"], queueP99Ms=r["Queue"]["Wait"]["P99"],
                       submitP99Ms=r["Submit"]["P99"], outputP99Ms=r["ToOutput"]["P99"])
        metrics.update(fresh=counts["Fresh"], noSlot=counts["NoSlot"], spanMs=feed["SpanMs"],
                       **{k[0].lower()+k[1:]: counts[k] for k in ("PullCandidates", "PullSkipped", "PacerBlocked",
                                                                "MaxSelectedAgeMs") if k in counts},
                       longestEmptySlots=output["LongestMissingSlots"], ptsBeforeDtsInWindow=output["PtsBeforeDts"],
                       reorderedPtsInWindow=output["ReorderedPts"], sessionMaxInFlight=r["SessionMaxInFlight"],
                       needMoreInput=r["NvencCounters"]["NeedMoreInput"],
                       nvencInputLoss=r["NvencCounters"]["DroppedInput"],
                       nvencOutputLoss=r["NvencCounters"]["DroppedOutput"])
        for name in ("Read", "Upload", "Lateness", "Gap"):
            if feed[name]["Count"]:
                key = "inputGap" if name == "Gap" else name
                metrics[key+"P99Ms"] = feed[name]["P99"]
                metrics[key+"MaxMs"] = feed[name]["Max"]
        for name in ("DeviceWait", "Copy", "Map", "Picture"):
            metrics[name+"P99Ms"] = r["Calls"][name]["P99"]
            metrics[name+"MaxMs"] = r["Calls"][name]["Max"]
        clip = None
        if plan["record"]:
            clip = inspect_clip(base.with_suffix(".mp4"))
            check_stream(clip["video"], r["Opened"])
            if stream is None:
                stream = clip["video"]
            require(stream["profile"] == clip["video"]["profile"], "Bitstream profile changed")
            metrics.update({k: clip[k] for k in ("unique", "missing", "repeated", "longestRepeat",
                "unreadable", "black", "backwards", "outOfRange", "nonIncreasingDts", "repeatedPts",
                "ptsBeforeDts", "gapsOverOneAndHalfFrames", "maxPresentationGapMs")})
        telemetry = read_counters(base.with_suffix(".csv"), feed["StartUnixMs"])
        for name, sample in telemetry.items():
            if sample is not None:
                metrics[name] = sample["median"]
        rows.append(dict(index=index, mode=mode, metrics=metrics, clip=clip, telemetry=telemetry))
    medians = {}
    for mode in MODES:
        group = [r["metrics"] for r in rows if r["mode"] == mode]
        require(len(group) == plan["pairs"], "Incomplete pair")
        keys = set.intersection(*(set(s) for s in group))
        medians[mode] = {k: round(statistics.median(s[k] for s in group), 4) for k in sorted(keys)}
    return dict(plan=plan, tools=tools, targetQuality=cq, decodedProfile=stream["profile"] if stream else None,
                medians=medians, trials=rows,
                feedLateInTrials=[r["index"] for r in rows if r["metrics"]["feedMisses"]],
                note="Compare trials, input misses and frame IDs. No automatic diagnosis. "
                     "CPU call times include scheduling. Missing GPU counters stay unavailable.")


def verify_mux(source, destination):
    """Use only the synthetic AVC / HEVC reference windows. No Aura startup or GPU."""
    source, out = source.resolve(strict=True), destination.resolve()
    require(not out.exists() and out.suffix.lower() == ".mp4", "Use a fresh .mp4 destination")
    codec = ffprobe(source, "-select_streams", "v:0", "-show_entries", "stream=codec_name",
                    "-of", "csv=p=0").decode().strip()
    require(codec in ("h264", "hevc"), "Expected H.264 or HEVC")
    project = Path(__file__).resolve().parent / "ReplaySoak.SelfCheck.csproj"
    # Use only literal names in tee's output grammar. Source paths are separate argv entries.
    import tempfile
    with tempfile.TemporaryDirectory(dir=out.parent) as tmp:
        subprocess.run(["ffmpeg", "-nostdin", "-v", "error", "-xerror", "-i", str(source), "-map", "0:v:0",
                        "-an", "-c:v", "copy", "-bsf:v", codec + "_mp4toannexb", "-f", "tee",
                        f"[f={codec}]packets.annexb|[f=framecrc]packets.crc"], cwd=tmp, check=True)
        subprocess.run(["dotnet", "run", "--project", str(project), "-c", "Release", "--",
                        "--packet-window", str(Path(tmp) / "packets"), str(out)], check=True)
    clip = inspect_clip(out)
    require(clip["unique"] == clip["packets"] == N and not any(clip[k] for k in
            ("repeatedPts", "nonIncreasingDts", "ptsBeforeDts", "backwards", "black", "gapsOverOneAndHalfFrames")),
            "Damaged marker or timestamp sequence")

    def decoded(path):
        return subprocess.check_output(["ffmpeg", "-nostdin", "-v", "error", "-xerror", "-threads", "3",
            "-i", str(path), "-map", "0:v:0", "-fps_mode", "passthrough", "-f", "hash", "-hash", "sha256", "-"])

    original = decoded(source)
    require(original == decoded(out), "Decoded output differs from input")
    return dict(decoded=original.decode().strip(), clip=clip)


def supported_build(dll):
    # Old builds could fall through into live capture. Never probe an unknown
    # build by executing it. Run that same checked DLL through dotnet, no apphost.
    require(dll.name.lower() == "aura.dll" and SCHEMA.encode("utf-16le") in dll.read_bytes(),
            "Expected the audit build with the exclusive encoder entry point. Nothing launched.")
    return digest(dll)


def order(pairs):
    return [m for i in range(pairs) for m in (MODES if i % 2 == 0 else MODES[::-1])]


def run(options):
    require(sys.platform == "win32", "The file encoder comparison requires Windows")
    require(options.aura and options.target, "--run requires --aura Aura.dll and --target target.mp4")
    dll, target = options.aura.resolve(strict=True), options.target.resolve(strict=True)
    root = options.run.resolve()
    require(not root.exists(), "Select a new results directory")
    code = supported_build(dll)
    native = dll.with_name("Aura.Media64.dll")
    native_hash = digest(native)
    require(options.codec != "H264" or options.bits == 8, "H264 requires --bits 8")
    require(4 <= options.mbps <= 150 and 1 <= options.pairs <= 5 and 0 <= options.warmup <= 120,
            "Expected 4–150 Mbps, 1–5 pairs and 0–120 warmup seconds")
    require(not any(k.startswith("AURA_NVENC_") or k in ("AURA_NO_NVENC", "AURA_PULL_PACING") for k in os.environ),
            "Unexpected NVENC/pacing overrides. Use a clean shell.")
    dotnet, ps = shutil.which("dotnet.exe"), shutil.which("pwsh.exe") or shutil.which("powershell.exe")
    ffmpeg = shutil.which("ffmpeg.exe")
    require(dotnet and ps and ffmpeg and shutil.which("ffprobe.exe"), "Need .NET 10, PowerShell and full FFmpeg/ffprobe in PATH")
    require(b"rawvideo" in subprocess.check_output([ffmpeg, "-hide_banner", "-muxers"]), "Full FFmpeg required")
    adapter_query = ("Get-CimInstance Win32_VideoController | Where-Object {$_.Name -eq 'NVIDIA GeForce RTX 3070'} "
                     "| Select-Object Name,DriverVersion | ConvertTo-Json -Compress")

    def adapter():
        return json.loads(subprocess.check_output([ps, "-NoProfile", "-NonInteractive", "-Command", adapter_query],
                                                  timeout=30) or b"null")
    gpu = adapter()
    require(isinstance(gpu, dict) and gpu.get("DriverVersion"), "This comparison targets one desktop GeForce RTX 3070")
    control = inspect_clip(target, source=True)
    require(control["nonIncreasingDts"] == control["missing"] == control["black"] == 0,
            "Use capture_probe.py --make with a clean 122-second marked target")
    require(control["video"]["height"] == 1440 and control["video"]["width"] == 2560,
            "Generate the source with --height 1440")
    plan = dict(sourceSha256=digest(target), assemblySha256=code, nativeSha256=native_hash, ffmpegSha256=digest(ffmpeg),
                adapter=gpu["Name"], driver=gpu["DriverVersion"], os=sys.getwindowsversion().build,
                codec=options.codec, bits=options.bits, height=options.height, mbps=options.mbps,
                warmup=options.warmup, pairs=options.pairs, order=order(options.pairs), record=not options.encoder_only)
    root.mkdir(parents=True)
    if plan["record"]:
        require(shutil.disk_usage(root).free > 2**30 + len(plan["order"]) * (60+options.warmup) * options.mbps * 250000,
                "Insufficient disk space for paired clips at the bitrate ceiling plus 1 GiB")
    write_new(root / "plan.json", plan)
    write_new(root / "control.json", control)
    measure = Path(__file__).resolve().with_name("Measure-Aura.ps1")
    for i, mode in enumerate(plan["order"], 1):
        require(supported_build(dll) == code and digest(native) == native_hash and digest(ffmpeg) == plan["ffmpegSha256"]
                and adapter() == gpu, "Build, FFmpeg or driver changed")
        base = root / f"{i:02}-{mode}"
        report = base.with_suffix(".json")
        cmd = [dotnet, str(dll), "--dev", "--selftest-encode-file", str(target), str(options.warmup),
               str(options.mbps), mode, str(options.height), "--encode-codec", options.codec,
               "--encode-bits", str(options.bits), "--encode-report", str(report)]
        if plan["record"]:
            cmd.append("--encode-clip")
        env = dict(os.environ, AURA_LOG_DIR=str(root / "logs"), AURA_SELFTEST_FFMPEG=ffmpeg)
        print(f"{i}/{len(plan['order'])}: {mode}", flush=True)
        app = subprocess.Popen(cmd, env=env, cwd=dll.parent)
        monitor = subprocess.Popen([ps, "-NoProfile", "-NonInteractive", "-File", str(measure),
                                    "-ProcessId", str(app.pid), "-OutputPath", str(base.with_suffix(".csv")),
                                    "-Seconds", str(options.warmup + 240)])
        # A stalled live GPU call must not be killed from this script.
        code_out = app.wait(timeout=options.warmup + 300)
        try:
            monitor_ok = monitor.wait(timeout=45) == 0
        except subprocess.TimeoutExpired:
            monitor_ok = False
        if not monitor_ok:
            print("Telemetry unavailable or interrupted. Check the per-run CSV.", file=sys.stderr)
        require(code_out == 0 and report.is_file(), f"Probe failed (exit {code_out}). See {root / 'logs'}")
        accepted(json.loads(report.read_text(encoding="utf-8")), plan, mode)
    return root


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    action = parser.add_mutually_exclusive_group(required=True)
    action.add_argument("--run", type=Path, metavar="NEW_DIR", help="Windows only, launches the isolated file mode")
    action.add_argument("--analyze", type=Path, metavar="EXISTING_DIR", help="Read existing reports only")
    action.add_argument("--inspect", type=Path, metavar="CLIP", help="Read one file with numbered markers only")
    action.add_argument("--verify-mux", type=Path, nargs=2, metavar=("SYNTHETIC", "NEW_MP4"),
                        help="Offline 1440p60 C# writer round trip with marker and decoded hash checks")
    parser.add_argument("--crop", help="For --inspect only, width:height:x:y of target")
    parser.add_argument("--first", type=int, default=N)
    parser.add_argument("--count", type=int, default=N)
    parser.add_argument("--aura", type=Path, help="Trusted local audit build, Aura.dll")
    parser.add_argument("--target", type=Path)
    parser.add_argument("--codec", choices=["HEVC", "H264"], default="HEVC")
    parser.add_argument("--bits", choices=[8, 10], type=int, default=10)
    parser.add_argument("--mbps", type=int, default=30)
    parser.add_argument("--height", type=int, choices=[1080, 1440], default=1440)
    parser.add_argument("--warmup", type=int, default=10)
    parser.add_argument("--pairs", type=int, default=3)
    parser.add_argument("--encoder-only", action="store_true")
    args = parser.parse_args()
    if args.verify_mux:
        result = verify_mux(*args.verify_mux)
    elif args.inspect:
        result = inspect_clip(args.inspect.resolve(strict=True), args.first, args.count, crop=args.crop)
    else:
        root = run(args) if args.run else args.analyze.resolve(strict=True)
        result = summarize(root)
        if args.run:
            write_new(root / "comparison.json", result)
            result = {k: v for k, v in result.items() if k != "trials"}
    print(json.dumps(result, indent=2, ensure_ascii=False, allow_nan=False))


if __name__ == "__main__":
    main()
