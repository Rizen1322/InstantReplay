"""Make a marked synthetic target or inspect an existing capture. Never starts capture."""
import argparse
import json
import math
import re
from pathlib import Path
import statistics
import subprocess

from verify import ffmpeg, ffprobe, require, samples


def make(root, seconds, height=720):
    require(3 <= seconds <= 600, "Expected 3..600 seconds")
    require(height in (720, 1440), "Target height must be 720 or 1440")
    root.mkdir(parents=True)
    # Black strip, white reference, black reference, 16 bits LSB first, check bit, beat.
    scale = height // 720
    width, side = 1280 * scale, 64 * scale

    def bar(column):
        return f"drawbox={column * side}:{8 * scale}:{56 * scale}:{side}:white:t=fill"

    bars = [f"drawbox=0:0:{width}:{80 * scale}:black:t=fill", bar(0)]
    for bit in range(16):
        bars.append(bar(bit + 2) + f":enable='bitand(n,{1 << bit})'")
    bars.append(bar(18) + ":enable='mod(n,2)'")
    bars.append(bar(19) + ":enable='not(mod(n,60))'")
    bars.append("drawtext=text='%{n}':" + f"x={28 * scale}:y={110 * scale}:fontsize={62 * scale}"
                ":fontcolor=white:box=1:boxcolor=black")
    graph = (f"[0:v][1:v]overlay=x='{scale}*(600+540*sin(t*4))':y='{scale}*(350+180*cos(t*5))':shortest=1,"
             + ",".join(bars) + "[v]")
    tone = ("aevalsrc='0.16*sin(2*PI*440*t)+0.50*lt(mod(t,1),0.012)*sin(2*PI*3000*t)'"
            f":s=48000:d={seconds}")
    ffmpeg("-f", "lavfi", "-i", f"testsrc2=s={width}x{height}:r=60:d={seconds}",
           "-f", "lavfi", "-i", f"color=white:s={side}x{side}:r=60:d={seconds}",
           "-f", "lavfi", "-i", tone, "-filter_complex", graph, "-map", "[v]", "-map", "2:a",
           "-threads", "3", "-c:v", "libx264", "-crf", "15", "-preset", "veryfast", "-g", "60",
           "-bf", "0", "-pix_fmt", "yuv420p", "-ac", "2", "-c:a", "aac", "-b:a", "192k", root / "target.mp4")
    for title, hz in [("mic", 880), ("exclude", 1373)]:
        ffmpeg("-f", "lavfi", "-i", f"sine=f={hz}:r=48000:d={seconds}", root / f"{title}.wav")


def level(pcm, hz):
    # Largest measured amplitude across one-second windows at the start, middle and end.
    levels = []
    for pos in (0, len(pcm) // 2, max(0, len(pcm) - 48000)):
        frame = pcm[pos:pos + 48000]
        if len(frame) < 4800:
            continue
        w = math.tau * hz / 48000
        x = sum(v * math.cos(w * i) for i, v in enumerate(frame))
        y = sum(v * math.sin(w * i) for i, v in enumerate(frame))
        levels.append(math.hypot(x, y) * 2 / len(frame))
    return round(max(levels, default=0), 5)


def marker(frame):
    """Read the 16-bit frame ID, reference levels, parity and flash at 160x90."""
    cells = [frame[5 * 160 + i * 8 + 3] for i in range(20)]
    bits = [x > 128 for x in cells]
    number = sum(1 << i for i in range(16) if bits[i + 2])
    if cells[0] < 190 or cells[1] > 65 or bits[18] != bits[2] or bits[19] != (number % 60 == 0):
        return None
    return number


def inspect(path, crop):
    if crop:
        require(re.fullmatch(r"[1-9]\d*:[1-9]\d*:\d+:\d+", crop), "Invalid crop geometry")
    info = json.loads(ffprobe(path, "-show_entries", "stream=index,start_time,codec_type:packet=stream_index,dts",
                              "-of", "json"))
    for s in info["streams"]:
        if s["codec_type"] not in ("video", "audio"):
            continue
        dts = [p.get("dts") for p in info["packets"] if p["stream_index"] == s["index"]]
        require(dts and None not in dts and all(a < b for a, b in zip(dts, dts[1:])),
                f"Missing or non-monotone DTS in stream {s['index']}")
    times = json.loads(ffprobe(path, "-select_streams", "v:0", "-show_entries",
                               "frame=best_effort_timestamp_time", "-of", "json"))["frames"]
    video_filter = ("crop=" + crop + "," if crop else "") + "scale=160:90:flags=area,format=gray"
    cmd = ["ffmpeg", "-nostdin", "-v", "error", "-xerror", "-threads", "2", "-i", path, "-map", "0:v:0",
           "-vf", video_filter, "-fps_mode", "passthrough", "-f", "rawvideo", "-"]
    previous = None
    flashes = []
    missing = duplicates = back = black = unreadable = 0
    with subprocess.Popen(cmd, stdout=subprocess.PIPE) as process:
        for record in times:
            frame = process.stdout.read(160 * 90)
            require(len(frame) == 160 * 90, "Incomplete decoded frame")
            number = marker(frame)
            if number is None:
                unreadable += 1
                if max(frame) < 32:
                    black += 1
                previous = None
                continue
            if previous is not None:
                delta = number - previous
                duplicates += delta == 0
                back += delta < 0
                missing += max(0, delta - 1)
            if number % 60 == 0 and number != previous:
                flashes.append(float(record["best_effort_timestamp_time"]))
            previous = number
        require(not process.stdout.read(1) and process.wait() == 0, "Video decode failed")
    print(f"{len(times)} frames, {missing} missing sequence numbers, {duplicates} repeated, {back} backwards,"
          f" {unreadable} unreadable (including {black} entirely black), {len(flashes)} beats")
    require(len(times) > unreadable, "No readable markers. Supply --crop width:height:x:y for the full target.")
    for s in info["streams"]:
        if s["codec_type"] != "audio":
            continue
        y = samples(ffmpeg("-i", path, "-map", f"0:{s['index']}", "-ar", "48000", "-ac", "1", "-f", "f32le", "-"))
        tones = {hz: level(y, hz) for hz in (440, 880, 1373)}
        print("audio", s["index"], "amplitudes", tones)
        # 3 kHz burst. Report offsets only for clear beats, independent of voice/game level.
        w = math.tau * 3000 / 48000
        sine, cosine = [math.sin(w*i) for i in range(96)], [math.cos(w*i) for i in range(96)]
        offsets = []
        start = float(s.get("start_time", 0))
        for t in flashes:
            center = round((t - start) * 48000)
            pos = max(0, center - 12000)
            while pos + 96 <= min(center + 12000, len(y)):
                block = y[pos:pos+96]
                a = sum(x*r for x, r in zip(block, sine))
                b = sum(x*r for x, r in zip(block, cosine))
                if math.hypot(a, b) / 48 > .07:
                    offsets.append((start + pos / 48000 - t) * 1000)
                    break
                pos += 96
        if offsets:
            print("Matched pulses", len(offsets), "audio minus video ms, min/median/max",
                  [round(x, 2) for x in (min(offsets), statistics.median(offsets), max(offsets))])
        else:
            print("No clear pulses within ±250 ms. A/V offset unknown for this track.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--make", metavar="NEW_DIR", type=Path)
    mode.add_argument("--check", metavar="VIDEO", type=Path)
    parser.add_argument("--seconds", type=int, default=122)
    parser.add_argument("--height", choices=[720, 1440], type=int, default=720)
    parser.add_argument("--crop", help="width:height:x:y of the unobscured target")
    options = parser.parse_args()
    if options.make:
        make(options.make, options.seconds, options.height)
    else:
        inspect(options.check.resolve(strict=True), options.crop)
