"""Run from the project root with py -3.12 -B -m unittest discover -s Tools/GaussianStream -v."""

import io
import math
import socket
import struct
import time
import unittest
import uuid
from unittest.mock import patch

import numpy as np

if __package__:
    from app import gaussian_stream as gs
else:
    from app import gaussian_stream as gs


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
    if magic not in (b"GSP1", b"GSP2") or not (1 <= rev <= 0x7fffffff or (kind == 4 and rev == 0)) or tag > 3:
        raise ValueError(header)
    v2 = magic == b"GSP2"
    if kind == 2 and v2:
        if not 0 < base < rev:
            raise ValueError(header)
    elif kind not in (1, 2, 3, 4) or base != {1: 0, 2: rev-1, 3: rev, 4: rev}[kind]:
        raise ValueError(header)
    if count > 65536 or size > 64 << 20 or bool(count) != (kind <= 2):
        raise ValueError(header)
    body = read_exact(reader, size)
    offset = (60 if kind == 1 else 0) + (20 if v2 and count else 0)
    blocks = {}
    for _ in range(count):
        key, n = struct.unpack_from("<II", body, offset)
        compact = v2 and n >= 2**31
        if compact:
            n -= 2**31
        if key in blocks or ((kind == 1 or compact) and not n):
            raise ValueError("invalid block")
        offset += 8
        if compact:
            dc = np.frombuffer(body, "<u2", n*10, offset+16*n).reshape(n,10)
            packed = np.zeros((n,36), "<u2")
            packed[:, :9], packed[:,34] = dc[:, :9], dc[:,9]
            blocks[key] = (n, body[offset:offset+16*n] + packed.tobytes())
            offset += 36 * n
        else:
            blocks[key] = (n, memoryview(body)[offset:offset+88*n])
            offset += 88 * n
    if v2 and count and struct.unpack_from("<I", body, 16)[0] != sum(n for n, _ in blocks.values()):
        raise ValueError("invalid point count")
    if offset != size:
        raise ValueError("bad payload size")
    return (kind, tag, session, rev, base), blocks, body


def connect(server):
    return socket.create_connection(("127.0.0.1", server.port), timeout=5)


class PackingTests(unittest.TestCase):
    def test_lossless_profiles_raw_and_constant_blocks(self):
        state = gs.MapState(POSE)
        values = np.zeros((3, 36), "<f2")
        values[:, 34] = [.5, .25, 1]
        values[0, 23] = .125
        values[1, 33] = -0.
        centers = np.array([[1., 2., 3., .25]], "<f4")
        mixed = [gs.Block(i, centers, v[None,:]) for i,v in enumerate(values)]
        self.assertEqual([b.dc_only for b in mixed], [False,False,True])
        state.publish_snapshot(mixed, source=(123, 123456789))
        pkt = state.packet_after(0)
        raw = b"".join(pkt.chunks())
        small = b"".join(pkt.chunks("gsp2"))
        self.assertEqual(len(raw)-len(small), 52-20)
        self.assertEqual(receive(io.BytesIO(raw))[:2], receive(io.BytesIO(small))[:2])
        self.assertEqual(struct.unpack_from("<QQI", small, 40), (123,123456789,3))
        with self.assertRaises(ValueError):
            state.publish_delta([mixed[0]], source=(-1,42))
        self.assertEqual(state.revision,1)
        with self.assertRaises(ValueError):
            gs.StreamServer(state, protocol="bad")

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
    def test_transient_cell_does_not_force_full_resync(self):
        state = gs.MapState(POSE)
        initial = [block(10,n=50000),block(11)]
        state.publish_snapshot(initial)
        state.publish_delta([block(12)])
        state.publish_delta([gs.Block.delete(12)],source=(20,700))
        state.finish()
        pkt = state.packet_after(1, known={10,11})
        self.assertEqual((pkt.kind,pkt.base_revision,pkt.revision,pkt.source),(2,1,3,(20,700)))
        self.assertEqual(pkt.blocks,(initial[1],))
        self.assertEqual(sum(map(len,pkt.chunks("gsp2"))),104)
        self.assertEqual(state.packet_after(3).kind,gs.Kind.COMPLETE)
        self.assertEqual(state.packet_after(0).blocks,tuple(initial))

    def test_cumulative_delta_deletes_readd_and_snapshot_boundary(self):
        state = gs.MapState(POSE)
        state.publish_snapshot([block(1), block(2), block(3), block(4)])
        state.publish_delta([gs.Block.delete(2), gs.Block.delete(3), block(5)])
        state.publish_delta([block(2, value=20), gs.Block.delete(5), block(6)], source=(20,400))
        pkt = state.packet_after(1, known={1,2,3,4})
        self.assertEqual((pkt.kind,pkt.base_revision,pkt.revision,pkt.source),(2,1,3,(20,400)))
        self.assertEqual({b.block_id:b.count for b in pkt.blocks}, {2:1,3:0,6:1})
        self.assertEqual(state.packet_after(1).kind, 1)
        state.publish_snapshot([block(1),block(2)])
        state.publish_delta([block(2, value=30)])
        self.assertEqual(state.packet_after(3,known={1,2,4,6}).kind,1)

    def test_map_source_cursor_survives_unknown_updates_and_rejected_transactions(self):
        state = gs.MapState(POSE, max_points=2)
        state.publish_snapshot([block(1)], source=(10, 500))
        state.publish_delta([block(1, value=2)], gs.Tag.CORRECT, source=(10, 500))
        state.publish_delta([block(2)])
        before = state.packet_after(0)
        self.assertEqual(before.source, (gs.UNKNOWN, gs.UNKNOWN))
        for bad in ((9, 400), (9, 550), (11, 400), (10, 510), (11, 500)):
            for publish in (state.publish_delta, state.publish_snapshot):
                with self.assertRaisesRegex(ValueError, "source"):
                    publish([block(1)], source=bad)
                self.assertIs(before, state.packet_after(0))
        with self.assertRaisesRegex(ValueError, "point limit"):
            state.publish_delta([block(3)], source=(99, 900))
        self.assertEqual(state.publish_delta([block(1)], source=(12, 550)), 4)
        self.assertEqual(state.packet_after(1, known={1}).source, (12, 550))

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
    def test_slow_gsp2_viewer_recovers_without_resending_unchanged_geometry(self):
        state = gs.MapState(POSE)
        state.publish_snapshot([block(8, n=50000),block(1),block(2)])
        with gs.StreamServer(state, port=0, protocol="gsp2") as server, socket.socket() as slow:
            slow.setsockopt(socket.SOL_SOCKET,socket.SO_RCVBUF,32768)
            slow.settimeout(5)
            slow.connect(("127.0.0.1",server.port))
            self.assertEqual(slow.recv(1,socket.MSG_PEEK), b"G")
            state.publish_delta([gs.Block.delete(2),block(3)])
            for i in range(3,8):
                state.publish_delta([block(1,value=i)],source=(i,100*i))
            state.finish()
            with slow.makefile("rb") as reader:
                self.assertEqual(receive(reader)[0][3:],(1,0))
                header, changes, body = receive(reader)
                self.assertEqual(header,(2,0,state.session.bytes,7,1))
                self.assertEqual({k:v[0] for k,v in changes.items()},{1:1,2:0,3:1})
                self.assertEqual(struct.unpack_from("<f", changes[1][1])[0],7)
                self.assertEqual(len(body)+40,156)
                self.assertEqual(receive(reader)[0][0],3)
            with connect(server) as late, late.makefile("rb") as reader:
                header, blocks, body = receive(reader)
                self.assertEqual(header,(1,0,state.session.bytes,7,0))
                self.assertEqual(set(blocks), {1,3,8})
                self.assertEqual(struct.unpack_from("<QQ", body), (7,700))
                self.assertEqual(receive(reader)[0][0],3)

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


if __name__ == "__main__":
    unittest.main()
