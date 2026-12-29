"""Replay a static Gaussian PLY as spatial GSP1 edits. No training or tracking.

From the project directory:
    py -3.12 -u Tools/GaussianStream/office_sender.py --ply Assets/Office0/Data/office0.ply --pose Tools/ExamplePose.json

The first TCP viewer starts the timeline. Late viewers receive the current map,
including after completion. Ctrl+C stops a manual run. With --managed, read
the READY line and keep stdin open until sending "stop" or closing the pipe.
"""

from __future__ import annotations

import argparse
import json
import logging
import math
from pathlib import Path
import sys
import threading

import numpy as np

if __package__:
    from .gaussian_stream import Block, HEADER, MAX_BLOCKS, MapState, Pose, StreamServer, Tag, pack_gaussians
else:
    from gaussian_stream import Block, HEADER, MAX_BLOCKS, MapState, Pose, StreamServer, Tag, pack_gaussians


log = logging.getLogger("office")
ROOT = Path(__file__).resolve().parents[2]
MAX_POINTS = 3_000_000
TYPES = {
    "char": "i1", "int8": "i1", "uchar": "u1", "uint8": "u1",
    "short": "<i2", "int16": "<i2", "ushort": "<u2", "uint16": "<u2",
    "int": "<i4", "int32": "<i4", "uint": "<u4", "uint32": "<u4",
    "float": "<f4", "float32": "<f4", "double": "<f8", "float64": "<f8",
}


def load_pose(path):
    data = json.loads(Path(path).read_text(encoding="utf-8-sig"))
    return Pose(*(tuple(data[name][axis] for axis in "xyz")
                  for name in ("translation", "forward", "up", "eye", "look")))


def _read_header(stream):
    if stream.readline(16).strip() != b"ply":
        raise ValueError("not a PLY file")
    fmt = element = count = None
    fields = {}
    for _ in range(2048):
        line = stream.readline(65536)
        if not line.endswith(b"\n"):
            raise ValueError("truncated or oversized PLY header line")
        words = line.decode("ascii").split()
        if not words:
            continue
        if words[0] == "end_header":
            break
        if words[0] == "format":
            fmt = words[1:]
        elif words[0] == "element":
            _, element, size = words
            if element == "vertex":
                if count is not None:
                    raise ValueError("duplicate vertex element")
                count = int(size)
            elif count is None and int(size):
                raise ValueError("vertex data must come first")
        elif words[0] == "property" and element == "vertex":
            if len(words) != 3 or words[1] not in TYPES or words[2] in fields:
                raise ValueError(f"invalid vertex property {words}")
            fields[words[2]] = TYPES[words[1]]
    else:
        raise ValueError("oversized PLY header")
    if fmt != ["binary_little_endian", "1.0"]:
        raise ValueError("this replay source requires binary_little_endian PLY 1.0")
    if count is None or not 1 <= count <= MAX_POINTS:
        raise ValueError("invalid or oversized vertex count")
    rest = sum(name.startswith("f_rest_") for name in fields)
    if rest not in (0, 9, 24, 45):
        raise ValueError("expected SH degree 0..3")
    names = ["x", "y", "z", "opacity"]
    for prefix, n in (("scale", 3), ("rot", 4), ("f_dc", 3), ("f_rest", rest)):
        names.extend(f"{prefix}_{i}" for i in range(n))
    missing = set(names) - fields.keys()
    if missing:
        raise ValueError(f"missing PLY fields {sorted(missing)}")
    return count, np.dtype(list(fields.items())), rest // 3


def load_ply(path, stop=None):
    """Load uncompressed Graphdeco PLY by name. f_rest is channel-major."""
    path = Path(path)
    with path.open("rb") as stream:
        n, dtype, rest = _read_header(stream)
        if path.stat().st_size - stream.tell() < n * dtype.itemsize:
            raise ValueError("truncated Gaussian PLY")
        degree = math.isqrt(1 + rest) - 1
        log.info("source ply=%s points=%d sh=%d conversion=%s", path, n, degree,
                 "truncate_to_SH2" if degree > 2 else "pad_to_SH2" if degree < 2 else "SH2")
        centers = np.empty((n, 4), "<f4")
        packed = np.empty((n, 36), "<f2")
        batch = min(16384, (8 << 20) // dtype.itemsize)
        for start in range(0, n, batch):
            if stop is not None and stop.is_set():
                raise InterruptedError("replay stopped")
            size = min(batch, n - start)
            rows = np.fromfile(stream, dtype=dtype, count=size)
            if len(rows) != size:
                raise ValueError("short PLY read")
            xyz = np.column_stack([rows[k] for k in "xyz"])
            scales = np.column_stack([rows[f"scale_{i}"] for i in range(3)])
            quats = np.column_stack([rows[f"rot_{i}"] for i in range(4)])
            sh = np.empty((size, 1 + rest, 3), np.float32)
            for ch in range(3):
                sh[:, 0, ch] = rows[f"f_dc_{ch}"]
                for k in range(rest):
                    sh[:, 1+k, ch] = rows[f"f_rest_{ch*rest+k}"]
            sl = slice(start, start + size)
            centers[sl], packed[sl] = pack_gaussians(xyz, rows["opacity"], scales, quats, sh)
    return centers, packed


def spatial_blocks(centers, pose):
    """Order stable 0.5 m cells by distance to a spot 1.4 m ahead of the eye."""
    def normalized(vector):
        return vector / np.linalg.norm(vector)

    forward = normalized(np.array(pose.forward))
    right = normalized(np.cross(pose.up, forward))
    up = np.cross(forward, right)
    # Row-vector equivalent of LookRotation(forward, up) after FlipY.
    axes = np.array([right, -up, forward], dtype=np.float32)
    world = np.einsum("ni,ij->nj", centers[:, :3], axes)
    world += pose.translation
    cells = np.floor(world / 0.5).astype(np.int32)
    order = np.lexsort(cells.T[::-1])
    sorted_cells = cells[order]
    starts = np.r_[0, 1 + np.flatnonzero(np.any(sorted_cells[1:] != sorted_cells[:-1], axis=1))]
    if len(starts) > MAX_BLOCKS:
        raise ValueError("source exceeds the GSP1 block limit at 0.5 m resolution")
    locations = (sorted_cells[starts] + 0.5) * 0.5
    target = np.array(pose.eye) + 1.4 * normalized(np.array(pose.look))
    # Assign IDs once, before replay. Equal distances keep lexicographic cell
    # order. An ID-sorted consumer can append each new wave after existing cells.
    near_first = np.argsort(np.linalg.norm(locations - target, axis=1), kind="stable")
    indices = np.split(order, starts[1:])
    return locations[near_first], [indices[i] for i in near_first], np.arange(len(indices))


def edits(centers, packed, pose):
    """Yield one initial snapshot, expansion waves and local replacement edits.

    IDs are fixed by the full source and spawn pose. Each expansion appends
    a contiguous range. Every patch restores the original packed points.
    """
    locations, indices, order = spatial_blocks(centers, pose)
    # Seed with a larger visible patch, then grow by roughly equal point counts.
    cumulative = np.cumsum([len(indices[i]) for i in order])
    splits = np.searchsorted(cumulative, np.linspace(0.10, 1.0, 22)[:-1] * len(centers)) + 1
    waves = np.split(order, np.unique(splits[splits < len(order)]))

    def original(key):
        idx = indices[key]
        return Block(key, centers[idx], packed[idx])

    pending = None
    for step, wave in enumerate(waves):
        patch = set()
        if step % 2 == 0:
            # A local cluster, even if the wave wraps around the whole room.
            anchor = max(wave, key=lambda i: len(indices[i]))
            patch = {key for key in wave
                     if np.linalg.norm(locations[key] - locations[anchor]) <= 0.95}
        sparse = step % 4 == 0
        blocks = []
        for key in wave:
            idx = indices[key]
            if key not in patch:
                blocks.append(original(key))
            elif sparse:
                blocks.append(Block(key, centers[idx[::3]], packed[idx[::3]]))
            else:
                shifted = centers[idx]
                shifted[:, :3] += (0.025, -0.008, 0.018)
                blocks.append(Block(key, shifted, packed[idx]))
        yield Tag.EXTEND if step else Tag.NORMAL, blocks
        if pending:
            tag, keys = pending
            yield tag, [original(key) for key in keys]
            pending = None
        if patch:
            pending = (Tag.RESCAN if sparse else Tag.CORRECT, sorted(patch))
    if pending:
        tag, keys = pending
        yield tag, [original(key) for key in keys]


def replay(state, centers, packed, pose, interval, stop):
    for tag, blocks in edits(centers, packed, pose):
        if stop.is_set() or (state.revision and stop.wait(interval)):
            return
        if tag == Tag.NORMAL:
            rev = state.publish_snapshot(blocks)
        else:
            rev = state.publish_delta(blocks, tag)
        packet = state.packet_after(rev - 1)
        log.info("publish rev=%d operation=%s blocks=%d changed_points=%d bytes=%d",
                 rev, tag.name if rev != 1 else "SNAPSHOT", len(blocks),
                 sum(b.count for b in blocks), HEADER.size + packet.payload_bytes)
    log.info("finish rev=%d points=%d", state.finish(), len(centers))


def _monitor_stdin(stop):
    # Avoid holding a BufferedReader lock at interpreter shutdown on startup errors.
    try:
        stream = sys.stdin.buffer.raw
        while line := stream.readline(4096):
            if line.strip().lower() == b"stop":
                break
    except OSError:
        log.warning("managed input closed")
    finally:
        stop.set()


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--ply", type=Path, default=ROOT / "Assets/Office0/Data/office0.ply")
    parser.add_argument("--pose", type=Path, default=ROOT / "Tools/ExamplePose.json")
    parser.add_argument("--bind", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=47652)
    parser.add_argument("--interval-ms", type=float, default=600)
    parser.add_argument("--managed", action="store_true")
    args = parser.parse_args(argv)
    logging.basicConfig(stream=sys.stdout, level=logging.INFO,
                        format="%(asctime)s.%(msecs)03d %(levelname)s %(message)s",
                        datefmt="%Y-%m-%dT%H:%M:%S")
    stop = threading.Event()
    try:
        if not math.isfinite(args.interval_ms) or not 0 <= args.interval_ms <= 3_600_000:
            raise ValueError("invalid interval-ms")
        if not args.ply.is_file():
            raise FileNotFoundError(args.ply)
        pose = load_pose(args.pose)
        state = MapState(pose, max_points=MAX_POINTS)
        server = StreamServer(state, args.bind, args.port)
        if args.managed:
            threading.Thread(target=_monitor_stdin, args=(stop,), daemon=True).start()
        with server:
            if args.managed:
                print(f"READY {server.port}", flush=True)
            log.info("listen bind=%s port=%d session=%s", args.bind, server.port, state.session.hex)
            log.info("waiting for viewer pose=%s interval_ms=%g", args.pose, args.interval_ms)
            while not server.connected.wait(0.1):
                if stop.is_set():
                    return 0
            arrays = load_ply(args.ply, stop)
            replay(state, *arrays, pose, args.interval_ms / 1000, stop)
            del arrays
            if not stop.is_set():
                log.info("final snapshot available for reconnect")
                while not stop.wait(0.25):
                    pass
    except (KeyboardInterrupt, InterruptedError):
        log.info("stopping")
    except Exception:
        log.exception("replay failed")
        return 1
    finally:
        log.info("stopped")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
