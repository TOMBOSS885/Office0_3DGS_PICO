"""Compare GSP1 and GSP2 on identical, sequential Office0 updates over TCP.

This is a receiver pacing experiment, not a WAN benchmark. Pacing is off
unless --mbps is supplied. Every version is checked before the next publish.
Use test_gaussian_stream for slow-consumer and backlog cases.
"""
from argparse import ArgumentParser
from contextlib import ExitStack
from concurrent.futures import ThreadPoolExecutor
import json
import os
import struct
import time

import numpy as np

from app.frame_source import Calibration, ReplicaSource
from app.gaussian_fusion import GaussianFusion
from app.gaussian_stream import Kind, MapState, StreamServer
from tests.test_gaussian_stream import connect, receive


class PacedReader:
    """Bounded socket reads with a byte clock and reproducible burst delays."""

    def __init__(self, stream, mbps, jitter_ms):
        self.stream = stream
        self.rate = mbps * 125000  # decimal megabits/sec
        self.jitter = jitter_ms / 1000
        self.total = self.calls = 0

    def begin(self, t):
        self.start = t
        self.offset = self.total

    def readinto(self, view):
        n = self.stream.readinto(view[:65536])
        if n:
            self.total += n
            self.calls += 1
            if self.rate:
                target = self.start + (self.total - self.offset) / self.rate
                if self.calls % 9 == 0:
                    target += self.jitter
                delay = target - time.perf_counter()
                if delay > 0:
                    time.sleep(delay)
        return n

    def next_map(self):
        while True:
            result = receive(self)
            if result[0][0] != Kind.HEARTBEAT:
                return result


def compare(args):
    src = ReplicaSource(args.rgbd_dir, Calibration(), frames=args.frames)
    fusion = GaussianFusion(src.calibration.intrinsics, args.voxel_mm/1000, args.stride)
    state = MapState(src.placement)
    output = {"frames": src.total, "mbps": args.mbps, "jitter_ms": args.jitter_ms}
    elapsed = {"gsp1": [], "gsp2": []}
    sizes = {k: 0 for k in elapsed}
    receive_map = {}
    with ExitStack() as stack:
        pool = stack.enter_context(ThreadPoolExecutor(2))
        readers = {}
        for protocol in elapsed:
            server = stack.enter_context(StreamServer(state, port=0, protocol=protocol, heartbeat=30))
            sock = stack.enter_context(connect(server))
            stream = stack.enter_context(sock.makefile("rb"))
            readers[protocol] = PacedReader(stream, args.mbps, args.jitter_ms)
        for i in range(src.total):
            frame = src.read()
            fusion.integrate(frame.rgb, frame.depth, frame.pose, src.calibration.units)
            if i and (i+1) % args.batch and i+1 != src.total:
                continue
            blocks = fusion.flush()
            if not blocks:
                continue
            publish = state.publish_delta if state.revision else state.publish_snapshot
            trace = frame.frame_id, frame.timestamp_us
            # One map state and one publication feed independent TCP sockets.
            # Both readers use a common start. Run each read on its own
            # worker so a slow receive cannot hide the other protocol's cost.
            start = time.perf_counter()
            futures = {k: pool.submit(read_version, r, start) for k,r in readers.items()}
            publish(blocks, source=trace)
            updates = {}
            for protocol, future in futures.items():
                header, changes, body, ms, length = future.result()
                if header[2:4] != (state.session.bytes, state.revision):
                    raise AssertionError("revision mismatch")
                if protocol == "gsp2" and struct.unpack_from("<QQ", body) != trace:
                    raise AssertionError("map source does not match the RGB-D pair")
                elapsed[protocol].append(ms)
                sizes[protocol] += length
                updates[protocol] = changes
            if updates["gsp1"] != updates["gsp2"]:
                raise AssertionError("wire profiles changed geometry or color")
            receive_map.update({k:bytes(raw) for k,(_,raw) in updates["gsp2"].items()})
        state.finish()
        for reader in readers.values():
            if reader.next_map()[0][0] != Kind.COMPLETE:
                raise AssertionError("missing final version")
        final = {b.block_id:b.wire[8:] for b in state.packet_after(0).blocks}
        if final != receive_map:
            raise AssertionError("final map differs from sender snapshot")
    output.update(versions=state.revision, points=fusion.count, last_source=i, byte_exact=True)
    for k in elapsed:
        output[k] = {"map_bytes":sizes[k], "receive_ms_p50_p95_p99":
                     np.percentile(elapsed[k], [50,95,99]).round(2).tolist()}
    return output


def read_version(reader, start):
    reader.begin(start)
    header, changes, body = reader.next_map()
    return header, changes, body, 1000*(time.perf_counter()-start), reader.total-reader.offset


if __name__ == "__main__":
    parser = ArgumentParser(description=__doc__)
    parser.add_argument("--rgbd-dir", default=os.environ.get("OFFICE0_INPUT"))
    parser.add_argument("--frames", type=int, default=60)
    parser.add_argument("--batch", type=int, default=4)
    parser.add_argument("--stride", type=int, default=9)
    parser.add_argument("--voxel-mm", type=int, default=20)
    parser.add_argument("--mbps", type=float, default=0)
    parser.add_argument("--jitter-ms", type=float, default=0)
    args = parser.parse_args()
    if not args.rgbd_dir or min(args.frames, args.batch, args.voxel_mm, args.stride) < 1:
        parser.error("Provide the Office0 directory and positive frame/mapper settings")
    if not 0 <= args.mbps <= 1e5 or not 0 <= args.jitter_ms <= 1000:
        parser.error("Invalid receiver pacing")
    print(json.dumps(compare(args), indent=2))
