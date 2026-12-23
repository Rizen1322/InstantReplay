"""Sample the visible editor on a Windows desktop. Run from the repository root."""
import ctypes as c
import os
from pathlib import Path
import subprocess
import sys
import time

import cv2
import numpy as np

user = c.windll.user32
gdi = c.windll.gdi32
tick = c.windll.kernel32.GetTickCount64
tick.restype = c.c_ulonglong
user.SetProcessDPIAware()


def capture(process, folder, x, y, width):
    # Copy the number and barcode, including the WPF overlay above the video HWND.
    height = width // 3
    screen = user.GetDC(0)
    dc = gdi.CreateCompatibleDC(screen)
    bitmap = gdi.CreateCompatibleBitmap(screen, width, height)
    old = gdi.SelectObject(dc, bitmap)
    pixels = np.empty((height, width, 4), np.uint8)
    last = None
    deadline = time.monotonic() + 70
    try:
        with (folder / "frames.csv").open("w") as log:
            while process.poll() is None:
                if time.monotonic() > deadline:
                    raise TimeoutError("Editor did not finish")
                if not gdi.BitBlt(dc, 0, 0, width, height, screen,
                                  x - width // 2, y - height + 25, 0x00CC0020):
                    raise OSError("BitBlt failed")
                stamp = tick()
                ptr = pixels.ctypes.data_as(c.c_void_p)
                if gdi.GetBitmapBits(bitmap, pixels.nbytes, ptr) != pixels.nbytes:
                    raise OSError("Expected 32-bit desktop capture")
                code = 0
                for i in range(16):
                    code = 2 * code + int(pixels[height - 25, (2*i + 1)*width // 32, 1] > 125)
                number = code & 4095 if code >> 12 == 10 else -1
                if number != last:
                    last = number
                    print(stamp, number, sep=",", file=log, flush=True)
                    if number >= 0:
                        cv2.imwrite(str(folder / f"{stamp}-{number}.jpg"),
                                    cv2.resize(pixels, (320, 106)))
                time.sleep(.003)
    finally:
        gdi.SelectObject(dc, old)
        gdi.DeleteObject(bitmap)
        gdi.DeleteDC(dc)
        user.ReleaseDC(0, screen)


folder = Path(sys.argv[1]).resolve()
folder.mkdir()
clip = Path(sys.argv[2]).resolve(strict=True)
app = Path("src/Aura/bin/Release/net10.0-windows10.0.22621.0/Aura.dll")
process = subprocess.Popen(
    ["dotnet", str(app), "--dev", "--editor-seek-test", str(clip), str(folder)],
    env=dict(os.environ, AURA_TEST_SCREEN="1"),
)
deadline = time.monotonic() + 25
info = folder / "screen.txt"
while not info.exists() or not info.stat().st_size:
    if process.poll() is not None or time.monotonic() > deadline:
        raise RuntimeError("Editor window did not appear")
    time.sleep(.02)
capture(process, folder, *map(int, info.read_text().split()))
sys.exit(process.returncode)
