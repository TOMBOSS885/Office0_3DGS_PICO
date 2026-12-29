"""Run from the project root with py -3.12 -B -m unittest discover -s Tools/GaussianStream -v."""

from contextlib import contextmanager
import math
import queue
import socket
import struct
import subprocess
import sys
import threading
import time
import unittest
import uuid
from pathlib import Path
from unittest.mock import patch

import numpy as np

if __package__:
    from . import gaussian_stream as gs, office_sender as office
else:
    import gaussian_stream as gs
    import office_sender as office


HERE = Path(__file__).resolve().parent
PLY = HERE.parents[1] / "Assets/Office0/Data/office0.ply"
POSE_FILE = HERE.parent / "ExamplePose.json"
POSE = gs.Pose((1, 2, 3), (0, 0, 1), (0, 1, 0), (4, 5, 6), (0, -0.5, 1))


def block(key, n=1, value=1):
    centers = np.zeros((n, 4), dtype="<f4")
    centers[:, 0], centers[:, 3] = value, 0.5
    packed = np.zeros((n, 36), dtype="<f2")
    packed[:, [0, 3, 5, 34]] = 1
    return gs.Block(key, centers, packed)


def read_exact(reader, n):
    data = bytearray(n)
    remaining = memoryview(data)
    while remaining:
        got = reader.readinto(remaining)
        if not got:
            raise EOFError("short packet")
        remaining = remaining[got:]
    return data


def receive(reader):
    """Independent client, including size checks and split TCP reads."""
    header = struct.unpack("<4sHH16sIIII", read_exact(reader, 40))
    magic, kind, tag, session, rev, base, count, size = header
    if magic != b"GSP1" or not 1 <= rev <= 0x7fffffff or tag > 3:
        raise ValueError(header)
    if kind not in (1, 2, 3, 4) or base != {1: 0, 2: rev-1, 3: rev, 4: rev}[kind]:
        raise ValueError(header)
    if count > 65536 or size > 64 << 20 or bool(count) != (kind <= 2):
        raise ValueError(header)
    body = read_exact(reader, size)
    offset = 60 if kind == 1 else 0
    blocks = {}
    for _ in range(count):
        key, n = struct.unpack_from("<II", body, offset)
        if key in blocks or (kind == 1 and not n):
            raise ValueError("invalid block")
        offset += 8
        blocks[key] = (n, memoryview(body)[offset:offset+88*n])
        offset += 88 * n
    if offset != size:
        raise ValueError("bad payload size")
    return (kind, tag, session, rev, base), blocks, body


def connect(server):
    return socket.create_connection(("127.0.0.1", server.port), timeout=5)


class PackingTests(unittest.TestCase):
    def test_covariance_rotation_order_and_sh(self):
        # 45 degrees around z, scales 2, 1, 0.5. Covariance xy must be positive.
        q = [[2 * math.cos(math.pi/8), 0, 0, 2 * math.sin(math.pi/8)]]
        for degree in range(4):
            with self.subTest(degree=degree):
                k = (degree + 1)**2
                sh = np.arange(1, k*3+1).reshape(1, k, 3)
                c, p = gs.pack_gaussians([[1, 2, 3]], [math.log(3)], np.log([[2, 1, 0.5]]), q, sh)
                self.assertEqual((c.dtype, p.dtype), ("<f4", "<f2"))
                np.testing.assert_allclose(c, [[1, 2, 3, 0.75]], atol=1e-6)
                np.testing.assert_allclose(p[0, :6], [1, 0.6, 0, 1, 0, 0.1], atol=0.0005)
                np.testing.assert_array_equal(p[0, 6:33], np.pad(sh.ravel()[:27], (0, max(0, 27-k*3))))
                np.testing.assert_allclose(p[0, 33:], [0, math.sqrt(2.5), 0], atol=0.001)

    def test_snapshot_wire_and_immutable_inputs(self):
        session = uuid.UUID("01234567-89ab-cdef-0123-456789abcdef")
        state = gs.MapState(POSE, session=session)
        c = np.array([[1, 2, -3, .25], [2, -3, 4, .75]], dtype=">f4")
        p = np.zeros((2, 36), dtype=">f2")
        p[:, 34] = [1, 2]
        state.publish_snapshot([gs.Block(0xffffffff, c, p)])
        expected = (struct.pack("<4sHH16sIIII", b"GSP1", 1, 0, session.bytes, 1, 0, 1, 244)
                    + struct.pack("<15f", 1, 2, 3, 0, 0, 1, 0, 1, 0, 4, 5, 6, 0, -.5, 1)
                    + struct.pack("<II8f", 0xffffffff, 2, *c.ravel())
                    + struct.pack("<72e", *p.ravel()))
        c.fill(0)
        p.fill(0)
        self.assertEqual(b"".join(state.packet_after(0).chunks()), expected)

    def test_invalid_inputs(self):
        for bad in (-1, 2**32, True):
            with self.assertRaises(ValueError):
                block(bad)
        for value in (1.1, -0.1, np.inf, np.nan):
            with self.assertRaises(ValueError):
                gs.Block(2, [[1, 2, 3, value]], np.zeros((1, 36)))
        with self.assertRaises(ValueError):
            gs.Block(1, np.zeros((1, 4)), np.ones((1, 36)))
        for index, value in ((1, 1.5), (3, -0.5)):
            p = np.zeros((1, 36))
            p[0, index] = value
            with self.assertRaisesRegex(ValueError, "covariance"):
                gs.Block(1, np.zeros((1, 4)), p)
        with self.assertRaises(ValueError):
            gs.pack_gaussians([[1, 2, 3]], [0], [[0]*3], [[0]*4], [[[0]*3]])
        with self.assertRaises(ValueError):
            gs.Pose((0,)*3, (0, 0, 1), (0, 0, 1), (0,)*3, (1, 0, 0))

    def test_vertical_spawn_rejected(self):
        for look in ((0, 1, 0), (0, -1, 0), (1e-7, 1, -1e-7), (0.01, 1e6, 0), (0, 0, 0)):
            with self.subTest(look=look), self.assertRaisesRegex(ValueError, "horizontal"):
                gs.Pose(POSE.translation, POSE.forward, POSE.up, POSE.eye, look)
        gs.Pose(POSE.translation, POSE.forward, POSE.up, POSE.eye, (0.1, -1, 0))


class StateTests(unittest.TestCase):
    def test_atomic_reject_and_recovery(self):
        s = gs.MapState(POSE, max_points=2)
        self.assertIsNone(s.packet_after(0))
        with self.assertRaises(ValueError):
            s.finish()
        with self.assertRaises(ValueError):
            s.publish_delta([block(0)])
        for invalid in ([], [block(1), block(1)], [gs.Block.delete(2)]):
            with self.assertRaises(ValueError):
                s.publish_snapshot(invalid)
        s.publish_snapshot([block(0), block(1)])
        old = s.packet_after(0)
        for invalid in ([], [block(2)], [block(1), block(1)], [block(0), gs.Block.delete(2)],
                        [gs.Block.delete(0), gs.Block.delete(1)]):
            with self.assertRaises(ValueError):
                s.publish_delta(invalid)
            self.assertIs(old, s.packet_after(0))
        with self.assertRaises(ValueError):
            s.publish_delta([block(1)], base_revision=0)
        with self.assertRaisesRegex(ValueError, "stale"):
            s.publish_delta([block(1)], base_revision=2)
        with self.assertRaises(ValueError):
            s.publish_delta([block(1)], tag=4)
        self.assertEqual(s.publish_delta([block(3), gs.Block.delete(1)], gs.Tag.CORRECT,
                                         base_revision=1), 2)
        self.assertEqual({b.block_id for b in s.packet_after(0).blocks}, {0, 3})
        self.assertEqual([b.count for b in s.packet_after(1).blocks], [1, 0])
        self.assertEqual(s.finish(), 2)
        with self.assertRaises(RuntimeError):
            s.publish_snapshot([block(0)])
        self.assertNotEqual(s.session, gs.MapState(POSE).session)

    def test_limits_and_snapshot_fallback(self):
        self.assertEqual((gs.MAX_BLOCKS, gs.MAX_REVISION), (65536, 2147483647))
        s = gs.MapState(POSE)
        with patch.object(gs, "MAX_BLOCKS", 2), patch.object(gs, "MAX_REVISION", 4):
            s.publish_snapshot([block(1), block(2)])
            with self.assertRaises(ValueError):
                s.publish_delta([block(3)])
            with self.assertRaises(ValueError):
                s.publish_delta([block(1), block(2), block(3)])
            s.publish_delta([block(1, value=2)])
            s.publish_delta([block(2, value=3)])
            self.assertEqual(s.packet_after(1).kind, 1)
            self.assertEqual(s.packet_after(2).kind, 2)
            s.publish_snapshot([block(4)])
            self.assertEqual(s.packet_after(3).kind, 1)
            with self.assertRaises(OverflowError):
                s.publish_delta([block(4)])
            self.assertEqual(s.revision, 4)


class TransportTests(unittest.TestCase):
    def test_heartbeat_delete_reconnect_and_finish(self):
        state = gs.MapState(POSE)
        sid = state.session.bytes
        with gs.StreamServer(state, port=0, heartbeat=0.1) as server:
            with connect(server) as client, client.makefile("rb", buffering=0) as reader:
                state.publish_snapshot([block(3), block(4)])
                self.assertEqual(receive(reader)[0], (1, 0, sid, 1, 0))
                self.assertEqual(receive(reader), ((4, 0, sid, 1, 1), {}, b""))
                state.publish_delta([gs.Block.delete(3), block(4, n=2)], gs.Tag.RESCAN)
                h, blocks, _ = receive(reader)
                self.assertEqual(h, (2, 2, sid, 2, 1))
                self.assertEqual({i: n for i, (n, _) in blocks.items()}, {3: 0, 4: 2})
            with connect(server) as client, client.makefile("rb") as reader:
                h, blocks, _ = receive(reader)
                self.assertEqual(h, (1, 0, sid, 2, 0))
                self.assertEqual(list(blocks), [4])
                state.finish()
                self.assertEqual(receive(reader), ((3, 0, sid, 2, 2), {}, b""))
            with connect(server) as client, client.makefile("rb") as reader:
                self.assertEqual(receive(reader)[0], (1, 0, sid, 2, 0))
                self.assertEqual(receive(reader)[0], (3, 0, sid, 2, 2))

    def test_slow_reader_does_not_block_producer_or_fast_viewer(self):
        state = gs.MapState(POSE)
        sid = state.session.bytes
        state.publish_snapshot([block(1, n=24000)])
        with gs.StreamServer(state, port=0, heartbeat=5) as server, socket.socket() as slow:
            slow.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 32768)
            slow.settimeout(5)
            slow.connect(("127.0.0.1", server.port))
            self.assertEqual(slow.recv(1, socket.MSG_PEEK), b"G")
            with connect(server) as fast, fast.makefile("rb") as reader:
                self.assertEqual(receive(reader)[0], (1, 0, sid, 1, 0))
                for rev in range(2, 8):
                    state.publish_delta([block(1, value=rev)], gs.Tag.CORRECT)
                    self.assertEqual(receive(reader)[0], (2, 3, sid, rev, rev-1))
                state.finish()
                self.assertEqual(receive(reader)[0], (3, 0, sid, 7, 7))
            with slow.makefile("rb") as reader:
                self.assertEqual(receive(reader)[0], (1, 0, sid, 1, 0))
                header, blocks, _ = receive(reader)
                self.assertEqual(header, (1, 0, sid, 7, 0))
                self.assertEqual(struct.unpack_from("<f", blocks[1][1])[0], 7)
                self.assertEqual(receive(reader)[0], (3, 0, sid, 7, 7))

    def test_timeout_and_reconnect(self):
        state = gs.MapState(POSE)
        state.publish_snapshot([block(1, n=24000)])
        with gs.StreamServer(state, port=0, send_timeout=0.3) as server, socket.socket() as slow:
            slow.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 8192)
            slow.settimeout(3)
            with self.assertLogs(gs.log, "WARNING") as logs:
                slow.connect(("127.0.0.1", server.port))
                self.assertTrue(server.connected.wait(2))
                deadline = time.monotonic() + 3
                while server.connected.is_set() and time.monotonic() < deadline:
                    time.sleep(0.02)
                self.assertFalse(server.connected.is_set())
            self.assertIn("partial_bytes=", str(logs.output))
            state.publish_delta([block(1)])
            with connect(server) as fast, fast.makefile("rb") as reader:
                self.assertEqual(receive(reader)[0], (1, 0, state.session.bytes, 2, 0))

    def test_stop_with_completed_viewer(self):
        state = gs.MapState(POSE)
        state.publish_snapshot([block(1)])
        state.finish()
        with gs.StreamServer(state, port=0) as server, connect(server) as client, client.makefile("rb") as reader:
            receive(reader)
            receive(reader)
            server.close()
            self.assertFalse(server.connected.is_set())
            self.assertEqual(reader.read(1), b"")


@contextmanager
def managed_sender(interval_ms=600):
    """Keep reading stdout throughout playback, just like the embedding host."""
    command = [sys.executable, "-B", "-u", str(HERE / "office_sender.py"),
               "--ply", str(PLY), "--pose", str(POSE_FILE), "--bind", "127.0.0.1",
               "--port", "0", "--interval-ms", str(interval_ms), "--managed"]
    with subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          stderr=subprocess.STDOUT, text=True, errors="replace") as process:
        ready = queue.Queue(maxsize=1)
        lines = []

        def capture():
            ready.put(process.stdout.readline().rstrip("\r\n"))
            for line in process.stdout:
                lines.append(line.rstrip())

        logger = threading.Thread(target=capture, daemon=True)
        logger.start()
        try:
            line = ready.get(timeout=10)
            prefix, sep, port = line.partition(" ")
            if prefix != "READY" or not sep or not port.isdecimal() or not 1 <= int(port) <= 65535:
                raise AssertionError(f"expected READY <port>, got {line!r}")
            yield process, int(port), lines
        finally:
            if not process.stdin.closed:
                process.stdin.close()
            try:
                process.wait(timeout=5)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait()
                raise
            logger.join(timeout=3)
            if process.returncode:
                raise AssertionError(f"sender failed: {lines[-8:]}")


class SpatialTests(unittest.TestCase):
    def test_distance_order_and_source_indices_stay_paired(self):
        pose = gs.Pose((0, 0, 0), (0, 0, 1), (0, 1, 0), (.25, .25, 0), (0, 0, 1))
        c = np.array([[.25, -.25, -.25], [.25, -.25, .75], [.25, -.25, 1.25],
                      [.25, -.25, 1.4], [.25, -.25, 1.75]], np.float32)
        locations, indices, ids = office.spatial_blocks(c, pose)
        np.testing.assert_array_equal(locations[:, 2], [1.25, 1.75, .75, -.25])
        np.testing.assert_array_equal(locations[:, 1], [.25] * 4)
        self.assertEqual([x.tolist() for x in indices], [[2, 3], [4], [1], [0]])
        np.testing.assert_array_equal(ids, [0, 1, 2, 3])


@unittest.skipUnless(PLY.is_file() and POSE_FILE.is_file(), "Office0 example assets unavailable")
class OfficeTests(unittest.TestCase):
    def test_exact_final_map_after_spatial_edits(self):
        pose = office.load_pose(POSE_FILE)
        c, p = office.load_ply(PLY)
        self.assertEqual(len(c), 327508)
        # Check a raw vertex independently of the replay conversion path.
        with PLY.open("rb") as stream:
            _, dtype, rest = office._read_header(stream)
            row = np.fromfile(stream, dtype=dtype, count=1)[0]
        self.assertEqual(rest, 8)
        np.testing.assert_array_equal(c[0, :3], [row[name] for name in "xyz"])
        self.assertAlmostEqual(c[0, 3], 1 / (1 + math.exp(-row["opacity"])), places=6)
        expected = [row[f"f_dc_{ch}"] for ch in range(3)]
        expected.extend(row[f"f_rest_{8*ch+k}"] for k in range(8) for ch in range(3))
        np.testing.assert_array_equal(p[0, 6:33], np.array(expected, "<f2"))

        locations, indices, near = office.spatial_blocks(c, pose)
        np.testing.assert_array_equal(near, np.arange(len(indices)))
        target = np.array(pose.eye) + 1.4 * np.array(pose.look) / np.linalg.norm(pose.look)
        distances = np.linalg.norm(locations - target, axis=1)
        self.assertTrue(np.all(np.diff(distances) >= 0))
        current = {}
        operations = []
        for tag, blocks in office.edits(c, p, pose):
            ids = {b.block_id for b in blocks}
            self.assertEqual(len(ids), len(blocks))
            if tag == gs.Tag.NORMAL:
                self.assertIn(near[0], ids)
            if tag in (gs.Tag.EXTEND, gs.Tag.NORMAL):
                self.assertEqual([b.block_id for b in blocks],
                                 list(range(len(current), len(current) + len(blocks))))
            elif tag == gs.Tag.RESCAN:
                self.assertTrue(all(b.count >= current[b.block_id].count for b in blocks))
                self.assertTrue(any(b.count > current[b.block_id].count for b in blocks))
            elif tag == gs.Tag.CORRECT:
                for b in blocks:
                    old = current[b.block_id]
                    self.assertEqual(old.count, b.count)
                    before, after = [np.frombuffer(x.wire, "<f4", count=x.count*4,
                                                   offset=8).reshape(-1, 4) for x in (old, b)]
                    np.testing.assert_allclose(before-after, np.tile(
                        [0.025, -0.008, 0.018, 0], (b.count, 1)), atol=3e-7)
                    self.assertEqual(old.wire[8+16*b.count:], b.wire[8+16*b.count:])
            operations.append(tag)
            current.update((b.block_id, b) for b in blocks)
        self.assertEqual([operations.count(i) for i in range(4)], [1, 21, 6, 5])
        self.assertEqual(sum(b.count for b in current.values()), len(c))
        self.assertEqual(len(current), len(indices))
        for key, idx in enumerate(indices):
            payload = current[key].wire
            self.assertEqual(payload[8:8+16*len(idx)], c[idx].tobytes())
            self.assertEqual(payload[8+16*len(idx):], p[idx].tobytes())

    def test_managed_eof_before_connect(self):
        with managed_sender() as (process, _, lines):
            process.stdin.close()
            self.assertEqual(process.wait(timeout=4), 0)
        self.assertTrue(any("stopped" in line for line in lines))

    def test_managed_stop_with_live_client(self):
        with managed_sender() as (process, port, lines):
            with socket.create_connection(("127.0.0.1", port), timeout=5) as client:
                with client.makefile("rb") as reader:
                    header, blocks, body = receive(reader)
                    self.assertEqual((header[0], header[3], header[4]), (1, 1, 0))
                    self.assertEqual(body[:60], office.load_pose(POSE_FILE).encode())
                    self.assertTrue(blocks)
                    process.stdin.write("stop\n")
                    process.stdin.flush()
                    self.assertEqual(process.wait(timeout=4), 0)
        self.assertTrue(any("publish rev=1 operation=SNAPSHOT" in line for line in lines))
        self.assertTrue(any(f"bytes={40+len(body)} " in line and "send peer=" in line for line in lines))


if __name__ == "__main__":
    unittest.main()
