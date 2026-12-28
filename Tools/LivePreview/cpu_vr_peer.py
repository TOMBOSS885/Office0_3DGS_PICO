"""Fixture for Test-LiveMapPipe -ProtocolRoot, never launches Jobs or CUDA."""
import json
import struct
import sys
import threading
import time
from pathlib import Path
from types import SimpleNamespace

sys.path.insert(0, Path("source.txt").read_text(encoding="utf-8-sig"))
from vr_replay import Transport, serve
from live import snapshot_bytes


class Fixture:
    def __init__(self):
        self.lock = threading.RLock()
        self.transport = Transport(100)
        self.replay = SimpleNamespace(closed=False, origin=self.transport.origin, metrics=[{} for _ in range(100)],
                                      mapped_pose=[0.0]*12)
        self.current = dict(id="cpu-wire", state="running", name="office0_100", paused=False, updates=0)
        self.publish(13)

    def publish(self, frame):
        n = {13: 257, 25: 4097, 100: 1025}[frame]
        data = struct.pack("<ffff", 0, 0, 1, .9)*n + bytes(snapshot_bytes(n)-16*n)
        self.current.update(captured=frame, step=frame, mapped=frame, count=n, updates=self.current["updates"]+1)
        self.replay.snapshot = frame, n, data
        self.replay.metrics[frame-1]["snapshot_ms"] = 1000*(time.perf_counter()-self.replay.origin)

    def live_control(self, job, action):
        assert job == self.current["id"]
        self.current["paused"] = action == "pause"
        self.publish(25 if self.current["paused"] else 100)
        if action == "resume":
            # Complete while sending a control acknowledgement. The client must
            # request the last payload even after this done response.
            self.current["state"] = "done"


fixture = Fixture()
serve(sys.stdin.buffer, sys.stdout.buffer, 100, (fixture, "test"))
trace = fixture.transport.report(fixture.current, fixture.replay.metrics)
Path("transport.json").write_text(json.dumps(trace), encoding="utf-8")
