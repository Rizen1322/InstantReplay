"""Fixed-input comparison for the software FFmpeg path on the six-second replay fixture."""
import hashlib
import json
from pathlib import Path
import re
import statistics
import subprocess
import sys
import tempfile
import time

from verify import amplitude, ffmpeg, frame_hashes, samples, require

try:
    import resource
except ImportError:
    resource = None


def cpu():
    if resource is None:
        return None
    r = resource.getrusage(resource.RUSAGE_CHILDREN)
    return r.ru_utime + r.ru_stime


def score(source, output, metric):
    cmd = ["ffmpeg", "-nostdin", "-v", "info", "-i", output, "-i", source,
           "-lavfi", f"[0:v][1:v]{metric}", "-an", "-f", "null", "-"]
    log = subprocess.run(cmd, check=True, stderr=subprocess.PIPE, text=True).stderr
    return float(re.search(r"All:([0-9.]+)" if metric == "ssim" else r"average:([0-9.]+)", log).group(1))


def compare(source):
    print("Source SHA256", hashlib.sha256(source.read_bytes()).hexdigest())
    timing = Path(__file__).resolve().parents[2] / "src/Aura/Core/Tools/VideoSyncTiming.cs"
    current = re.search(r'const string MixLimiter = "([^"]+)"', timing.read_text(encoding="utf-8")).group(1)
    filters = {"baseline": "alimiter=limit=0.97:level=disabled", "branch": current}
    target = int(2 * 1024**2 * 8 * .90 / 6 - 140000)
    rate = ["-b:v", str(int(target * .95)), "-maxrate", str(target), "-bufsize", str(int(target * 1.5))]
    with tempfile.TemporaryDirectory() as work:
        for encoder in ("mpeg4", "libx264"):
            rows = {name: [] for name in filters}
            hashes = {}
            for trial in range(4):  # discard paired warmup, alternate execution order
                for name in (list(filters) if trial % 2 else list(reversed(filters))):
                    dest = Path(work) / f"{encoder}-{trial}-{name}.mp4"
                    graph = ("[0:v:0]setsar=1,format=yuv420p,fps=60:start_time=0,trim=end_frame=360[v0];"
                             "anullsrc=r=48000:cl=stereo,atrim=end_sample=288000[clock0];"
                             "[v0][clock0]concat=n=1:v=1:a=1[vbase][silence];"
                             "[vbase]fps=60:start_time=0,trim=end_frame=360[v];"
                             + "".join(f"[0:a:{i}]atrim=start=0:end=6,volume=1,aresample=48000:async=1:first_pts=0,"
                                       f"aformat=channel_layouts=stereo[a{i}];" for i in range(2))
                             + "[silence][a0][a1]amix=inputs=3:duration=longest:normalize=0,"
                             + filters[name] + ",apad,atrim=duration=6,asetpts=PTS-STARTPTS[a]")
                    preset = ["-preset", "veryfast"] if encoder == "libx264" else []
                    t, c = time.monotonic(), cpu()
                    # Avoid scheduling-dependent x264 VBV decisions in the picture equality check.
                    ffmpeg("-filter_complex_threads", "1", "-threads", "1", "-t", "6", "-i", source, "-filter_complex", graph, "-map", "[v]",
                           "-map", "[a]", "-c:v", encoder, "-threads", "1", *preset, *rate, "-pix_fmt", "yuv420p",
                           "-c:a", "aac", "-b:a", "128k", "-movflags", "+faststart", "-f", "mp4", dest)
                    wall, used = time.monotonic() - t, (cpu() - c if c is not None else None)
                    if trial:
                        rows[name].append((used, wall, dest.stat().st_size))
                        require(dest.stat().st_size <= 2 * 1024**2, "Exceeded 2 MiB limit")
                        hashes[name] = frame_hashes(dest)
                        require(len(hashes[name]) == 360, "Incomplete video")
                    if trial == 3:
                        pcm = samples(ffmpeg("-i", dest, "-map", "0:a", "-ac", "1", "-f", "f32le", "-"))
                        require(all(amplitude(pcm, hz) > .05 for hz in [440, 880]), "Missing mixed tone")
                        require(len(pcm) >= 287000, "Short AAC track")
                        detail = dict(encoder=encoder, label=name, cpu_wall_size=rows[name],
                                      medians=[statistics.median(s) if s[0] is not None else None
                                               for s in zip(*rows[name])], ssim=score(source, dest, "ssim"),
                                      psnr=score(source, dest, "psnr"), fits=dest.stat().st_size <= 2 * 1024**2)
                        print(json.dumps(detail), flush=True)
                if trial:
                    require(hashes["baseline"] == hashes["branch"], "Decoded picture changed")
            print("PASS", encoder, "identical decoded frames and both tones")


if __name__ == "__main__":
    compare(Path(sys.argv[1]).resolve())
