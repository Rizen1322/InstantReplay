"""Check the numbers decoded from the desktop, independent of LibVLC's time."""
import csv
import sys
from pathlib import Path

folder = Path(sys.argv[1])
with (folder / "frames.csv").open() as f:
    frames = [tuple(map(int, row)) for row in csv.reader(f)]
with (folder / "actions.csv").open() as f:
    actions = list(csv.reader(f))

failed = 0
tested = 0
for stamp, action, pos, vlc in actions:
    t = int(stamp)
    visible = next((n for ts, n in reversed(frames) if ts <= t), -1)
    if action == "pause":
        paused = visible
    if not action.startswith("play"):
        continue
    tested += 1
    steps = int(action[4:])
    target = round(float(pos) * 60)
    # The frame shown at Play is already on screen. Check its first change,
    # all intermediate frames and progress over the next 0.9 seconds.
    after = [(ts - t, n) for ts, n in frames if t < ts < t + 900 and n >= 0]
    ok = (paused >= 0 and abs(visible - target) <= 1 and
          (visible - paused) * steps > 0 and len(after) >= 5 and
          0 <= after[0][1] - visible <= 4 and after[0][0] <= 250 and
          all(visible <= n <= visible + ms * .06 + 3 for ms, n in after) and
          after[-1][1] >= visible + 24)
    failed += not ok
    print("PASS" if ok else "FAIL", f"{steps:+} pause={paused} target={target} screen={visible}",
          f"after(ms,frame)={after[:4]} last={after[-1:]}")
if tested != 6 or failed or actions[-1][1] != "end":
    raise SystemExit(1)
