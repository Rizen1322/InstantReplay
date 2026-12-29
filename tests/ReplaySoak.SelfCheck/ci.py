"""Verify the MP4s produced by Aura with an independent FFmpeg build. Windows x64, Python 3.10+."""
import json
import math
import os
from pathlib import Path
import subprocess
import tempfile

import history
from verify import check, ffmpeg, ffprobe, frame_hashes, impulses, recovery, require, samples


def audio(path):
    return samples(ffmpeg("-i", path, "-map", "0:a:0", "-ac", "1", "-f", "f32le", "-"))


def level(pcm, hz):
    omega = math.tau * hz / 48000
    re = sum(v * math.cos(omega * i) for i, v in enumerate(pcm))
    im = sum(v * math.sin(omega * i) for i, v in enumerate(pcm))
    return 2 * math.hypot(re, im) / len(pcm)


def verify_boundaries(root):
    edges = root / "edges"
    reference = frame_hashes(root / "source.h264")
    for fps in (30, 60, 120, 240):
        for delay in (0, 240, 512, 1019):
            path = edges / f"tail-{fps}-{delay}.mp4"
            video, track = json.loads(ffprobe(path, "-show_streams", "-of", "json"))["streams"]
            require(track["codec_name"] == "aac" and track["channels"] == 2, f"{path}: wrong audio")
            require(abs(float(video["duration"]) - 142 / 60) < .0001, f"{path}: wrong duration")
            count = 142 * fps // 60
            require(frame_hashes(path) == [reference[i % len(reference)] for i in range(count)],
                    f"{path}: wrong frame order or count")
            end = 142 * 48000 // 60
            last = (float(track["duration"]) + float(track["start_time"])) * 48000
            require(end - 1 <= last <= end + 1025, f"{path}: AAC end is {last - end} samples off")
            pcm = audio(path)
            sample = end - round(float(track["start_time"]) * 48000)
            marker = pcm[sample - 960:sample]
            require(len(marker) == 960 and level(marker, 997) > .1 and level(marker, 440) < .02,
                    f"{path}: missing 997 Hz in final 20 ms")
        print(f"PASS: {fps} fps, all four AAC offsets, final 20 ms and every video frame", flush=True)

    gap = audio(edges / "audio-gap.mp4")
    require(abs(len(gap) - 6 * 48000) < 1024, "A gap spanning two fragments shortened the AAC track")
    require(level(gap[12000:36000], 440) > .1 and max(map(abs, gap[60000:132000])) < .0001 and
            level(gap[156000:180000], 997) > .1 and level(gap[-12000:], 997) > .1,
            "Audio moved across a gap between fragments")
    print("PASS: missing AAC silence from encoder, 440 Hz, gap from 1 to 3 s, 997 Hz at 3.25 and 6 s", flush=True)

    switched = audio(edges / "switch.mp4")
    require(len(switched) >= 4 * 48000, "Incomplete stable mixed track")
    for i, expected in enumerate(((True, False), (True, True), (False, True), (True, False))):
        block = switched[i * 48000 + 12000:i * 48000 + 36000]
        for required, hz in zip(expected, (440, 880), strict=True):
            value = level(block, hz)
            require((value > .07 if required else value < .005), f"Switch {i}: {hz} Hz level {value}")
    partial = audio(edges / "truncated.mp4")
    require(abs(len(partial) - 2 * 48000) < 1024, "Expected an independently confirmed half-track")
    require(not list(edges.glob("*.part*")), "Unpublished MP4 in fixture")
    print("PASS: game, game+mic, mic, game. Half-track control reported and decoded as partial.", flush=True)


def main(folder):
    project = Path(__file__).resolve().parent
    root = folder / "media"
    os.environ.update(AURA_DATA_DIR=str(folder / "data"), AURA_LOG_DIR=str(folder / "logs"))
    impulses()
    history.main(root)
    subprocess.run(["dotnet", "run", "--project", project.parent / "Lifecycle.SelfCheck",
                    "-c", "Release", "-p:Platform=x64", "--", "--audio-boundaries", root], check=True)
    verify_boundaries(root)
    subprocess.run(["dotnet", "run", "--project", project, "-c", "Release",
                    "--", root, "12", "--accelerated"], check=True)
    output, = root.glob("soak-*")
    check(output, 12, None)
    if os.name == "nt":
        subprocess.run(["dotnet", "run", "--project", project, "-c", "Release", "--no-build",
                        "--", root, "72", "--accelerated", "--disk"], check=True)
        disk_output, = set(root.glob("soak-*")) - {output}
        check(disk_output, 72, None)
    recovery(folder / "recovery")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="Aura-Media-") as work:
        main(Path(work))
    print("PASS: synthetic capture, replay, recording, AAC, format changes and MP4 recovery")
    print("SKIP: physical encoders and hour-long tests use the separate hardware and soak runs.")
