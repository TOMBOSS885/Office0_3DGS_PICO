"""Tiny command-line fixture for Unity Mono pipe tests. Does not use CUDA."""
import argparse
import json
import os
import struct
import sys
import time

parser = argparse.ArgumentParser(allow_abbrev=False)
parser.add_argument("--set", choices=["office0_100"], required=True)
parser.add_argument("--fps", type=int, required=True)
parser.add_argument("--preset", choices=["quick", "balanced"], required=True)
parser.add_argument("--voxel-blocks", type=int, required=True)
parser.add_argument("--keyframe-rgb", choices=["uint8", "float32"], required=True)
args = parser.parse_args()
if not 16384 <= args.voxel_blocks <= 262144 or args.voxel_blocks % 16:
    parser.error("invalid TSDF block count")
settings = f"synthetic {args.voxel_blocks} {args.keyframe_rgb}"

position = 0
paused = False
case = os.environ.get("ROOMXR_SYNTHETIC", "")
identity = "fixture"
sequence = iter([13, 25, 49, 73, 100])
versions = {13: 1, 25: 2, 100: 3}
if case == "slow":
    versions = {13: 1, 25: 2, 49: 4, 73: 6, 100: 8}
for request in sys.stdin.buffer:
    cmd = request.decode("ascii").strip()
    if cmd == "stop":
        break
    data = b""
    if cmd in ("pause", "resume"):
        paused = cmd == "pause"
        if paused:
            position = 25  # a completed update was pending when paused
            if case == "control-final":
                position, paused = 100, False
            if case == "control-foreign":
                identity = "foreign"
    elif cmd.startswith("next "):
        last = int(cmd.split()[1])
        if case == "slow":
            position = next(sequence, 100)
        elif case.startswith("control-"):
            position = max(13, position)
        elif not paused:
            position = 13 if position == 0 else 100
        if position > last:
            data = struct.pack("<ffff", 0, 0, 1, .9) + bytes(16384 + 18432 - 16)
        if case == "nan":
            data = struct.pack("<f", float('nan')) + data[4:]
        if case == "stall":
            time.sleep(8)
    else:
        raise ValueError("non-ASCII command or extra prefix")
    header = dict(protocol=1, id=identity, state="done" if position == 100 else "running",
                  captured=position, step=position, mapped=position, count=1, total=100,
                  updates=versions[position], paused=paused, up=[0, -1, 0], message=settings)
    blob = json.dumps(header).encode("utf-8")
    stream = sys.stdout.buffer
    stream.write(struct.pack("<II", len(blob), len(data)) + blob[:7])
    if case == "cut":
        stream.write(blob[7:] + data[:17])
        stream.flush()
        break
    stream.write(blob[7:] + data)
    stream.flush()
