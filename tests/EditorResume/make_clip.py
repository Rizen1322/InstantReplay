"""Generate a numbered 60 fps clip with two independent audio tracks."""
import subprocess
import sys

import cv2
import imageio_ffmpeg
import numpy as np

args = [
    imageio_ffmpeg.get_ffmpeg_exe(), "-loglevel", "error", "-n",
    "-f", "rawvideo", "-pix_fmt", "bgr24", "-s", "640x360", "-r", "60", "-i", "-",
    "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000",
    "-f", "lavfi", "-i", "sine=frequency=880:sample_rate=48000",
    "-map", "0:v", "-map", "1:a", "-map", "2:a", "-c:a", "aac", "-ac", "2",
    "-c:v", "libx264", "-pix_fmt", "yuv420p", "-g", "120", "-bf", "3",
    "-preset", "veryfast", "-t", "24", sys.argv[1],
]
with subprocess.Popen(args, stdin=subprocess.PIPE) as encoder:
    for frame in range(1440):
        image = np.full((360, 640, 3), 32, np.uint8)
        cv2.putText(image, f"{frame:04}", (110, 135), cv2.FONT_HERSHEY_DUPLEX,
                    5, (250, 250, 250), 8)
        # 1010 marker followed by the 12-bit frame number.
        for i in range(16):
            bit = ((0xA000 | frame) >> (15 - i)) & 1
            image[152:211, 40 * i:40 * (i + 1)] = 235 if bit else 12
        cv2.rectangle(image, (0, 260), (frame % 600 + 1, 275), (150, 220, 70), -1)
        encoder.stdin.write(image.tobytes())
    encoder.stdin.close()
    if encoder.wait():
        raise SystemExit(1)
