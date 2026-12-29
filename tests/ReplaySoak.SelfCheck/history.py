"""Reproduce replay across encoder/resolution changes using only synthetic audio and video."""
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile

from verify import ffmpeg, ffprobe, make, require, samples, frame_hashes


def main(root):
    make(root)
    for name, size in (("second", "640x360"), ("third", "960x540")):
        source = root / (name + ".hevc")
        ffmpeg("-f", "lavfi", "-i", f"testsrc2=s={size}:r=60:d=2", "-c:v", "libx265",
               "-preset", "ultrafast", "-x265-params",
               "pools=2:keyint=60:min-keyint=60:bframes=0:repeat-headers=1:scenecut=0:log-level=error",
               "-f", "hevc", source)
        (root / (name + ".csv")).write_bytes(ffprobe(source, "-select_streams", "v",
            "-show_entries", "packet=size,flags", "-of", "csv=p=0"))
    project = Path(__file__).resolve().parents[1] / "Lifecycle.SelfCheck"
    env = dict(os.environ, AURA_DATA_DIR=str(root), AURA_LOG_DIR=str(root / "logs"))
    subprocess.run(["dotnet", "run", "--project", project, "-c", "Release", "-p:Platform=x64",
                    "--", "--history", str(root)], env=env, check=True)
    expected = {("h264", 640): ("source.h264", 164, 16), ("hevc", 640): ("second.hevc", 0, 4),
                ("hevc", 960): ("third.hevc", 0, 10)}
    for path in (root / "history").glob("*.mp4"):
        streams = json.loads(ffprobe(path, "-count_frames", "-show_streams", "-of", "json"))["streams"]
        require(len(streams) == 3, "Missing track")
        video, *audio = streams
        name, first, seconds = expected.pop((video["codec_name"], video["width"]))
        require(int(video["nb_read_frames"]) == 60 * seconds, "Window rounded to wrong GOP")
        for i, (track, tone) in enumerate(zip(audio, (440, 880), strict=True)):
            require(abs(float(track["duration"]) - seconds) < 0.03, "Wrong AAC duration")
            raw = samples(ffmpeg("-i", path, "-map", f"0:a:{i}", "-ac", "1", "-f", "f32le", "pipe:"))
            for block in (raw[4800:28800], raw[-28800:-4800]):
                measured = sum(a < 0 <= b for a, b in zip(block, block[1:])) * 2
                require(abs(measured - tone) < 6, f"Unexpected tone {measured} Hz in {path.name}")
        reference = frame_hashes(root / name)
        require(frame_hashes(path) == [reference[(60 * first + i) % len(reference)] for i in range(60 * seconds)],
                f"Wrong frame sequence after delayed save: {path.name}")
        print(f"PASS: {video['codec_name']} {video['width']} px, {seconds} s, AAC 440 and 880 Hz")
    require(not expected, "Missing format segment")


if __name__ == "__main__":
    if len(sys.argv) > 1:
        main(Path(sys.argv[1]).resolve())
    else:
        with tempfile.TemporaryDirectory(prefix="Aura-History-") as folder:
            main(Path(folder) / "fixture")
