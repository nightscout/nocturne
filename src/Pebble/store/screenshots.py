"""Takes the store screenshots of one platform in the SDK emulator, from made-up readings.

Run it in the SDK image, from src/Pebble, after `pebble build`:

    xvfb-run -a python3 store/screenshots.py emery
"""

import math
import subprocess
import sys
import time

READING_TIME, VALUE, DELTA, TREND, STATUS, STALE = 10003, 10004, 10005, 10006, 10007, 10008
SOURCE, GRAPH, GRAPH_END, LOW, HIGH, LOOP = 10002, 10009, 10010, 10011, 10012, 10013
# Not Nocturne: PebbleKit JS runs in the emulator with no server set, and may clear its own reading.
PRELUDE = 2
SLOTS = 36


def curve(points):
    """36 five-minute readings in mg/dL through evenly spaced `points`, eased between them."""
    out = []
    for slot in range(SLOTS):
        at = slot * (len(points) - 1) / (SLOTS - 1)
        i = min(int(at), len(points) - 2)
        ease = (1 - math.cos(math.pi * (at - i))) / 2
        out.append(round(points[i] + (points[i + 1] - points[i]) * ease))
    return out


# name: value, delta, trend, status, loop line, graph. No alerts: a server sends the watch none.
SCENES = {
    "in-range": ("117", "+2", 5, 3, "IOB 1.35U  COB 18g", curve([142, 128, 104, 98, 112, 117])),
    "high": ("11.8", "+0.3", 4, 4, "IOB 2.10U  COB 32g", curve([110, 104, 118, 150, 188, 212])),
    "low": ("66", "-5", 6, 2, "IOB 0.40U  COB 6g", curve([152, 146, 128, 104, 84, 66])),
}


def pebble(*args):
    subprocess.run(["pebble", *args], check=True, timeout=120)


def main(platform):
    emulator = ["--emulator", platform]
    pebble("install", *emulator, "build/app.pbw")
    time.sleep(4)
    for name, (value, delta, trend, status, loop, graph) in SCENES.items():
        now = int(time.time())
        uints = {SOURCE: PRELUDE, READING_TIME: now, TREND: trend, STATUS: status, STALE: 720,
                 GRAPH_END: now, LOW: 70, HIGH: 180}
        strings = {VALUE: value, DELTA: delta, LOOP: loop}
        pebble("send-app-message", *emulator,
               "--uint", *[f"{k}={v}" for k, v in uints.items()],
               "--string", *[f"{k}={v}" for k, v in strings.items()],
               "--bytes", f"{GRAPH}={bytes(v // 2 for v in graph).hex()}")
        time.sleep(2)
        pebble("screenshot", *emulator, "--no-open", f"store/images/{platform}_{name}.png")
    pebble("kill")


main(sys.argv[1])
