"""Local CPU-only checks. Run py -3.12 -B -m unittest -v test_rgbd_stream."""

from io import BytesIO
import socket
import struct
import threading
import time
import unittest
from unittest.mock import patch
import uuid

import numpy as np
from PIL import Image

if __package__:
    from app import rgbd_stream as video
else:
    from app import rgbd_stream as video



SID = uuid.UUID("01234567-89ab-cdef-0123-456789abcdef")


def encode(array, fmt):
    buf = BytesIO()
    Image.fromarray(array).save(buf, fmt)
    return buf.getvalue()


def arrays(i=0, shape=(8, 12)):
    rgb = np.full((*shape, 3), [210, i % 256, 17], dtype=np.uint8)
    depth = np.full(shape, 1000 + i, dtype=np.uint16)
    depth[0, :2] = 0, 65535
    return rgb, depth


def pair(i=0, shape=(8, 12)):
    rgb, depth = arrays(i, shape)
    return encode(rgb, "JPEG"), encode(depth, "PNG")


def wire(jpeg, png, *, magic=b"GSV1", sid=SID.bytes, rev=9, units=6553.5, sizes=None):
    sizes = sizes or (len(jpeg), len(png))
    return (struct.pack("<4s16sQQIdII", magic, sid, 2**35, 2**50, rev, units, *sizes)
            + jpeg + png)


class Fragments:
    """A TCP reader that never fills a large request in one read."""

    def __init__(self, data):
        self.data = BytesIO(data)

    def recv_into(self, view):
        return self.data.readinto(view[:7])


def connect(port):
    return socket.create_connection(("127.0.0.1", port), timeout=3)


class ProtocolTests(unittest.TestCase):
    def test_fragmentation_consecutive_pairs_and_partial_eof(self):
        jpeg, png = pair()
        data = wire(jpeg, png)
        sock = Fragments(data * 2)
        expected = video.RgbdFrame(SID, 2**35, 2**50, 9, jpeg, png, 6553.5)
        self.assertEqual(b"".join(expected.chunks()), data)
        self.assertEqual(video.read_frame(sock), expected)
        self.assertEqual(video.read_frame(sock), expected)
        for n in (0, 12, 56, 70, 56 + len(jpeg), len(data) - 1):
            with self.subTest(n=n), self.assertRaises(EOFError):
                video.read_frame(Fragments(data[:n]))

    def test_bad_header_rejected_before_body_and_timeout_propagates(self):
        for invalid in (dict(magic=b"GSP1"), dict(sid=bytes(16)), dict(rev=2**31),
                        dict(units=0), dict(units=float("nan")), dict(units=float("inf")),
                        dict(sizes=(0, 100)), dict(sizes=(1 << 30, 100)),
                        dict(sizes=(100, video.MAX_PNG_BYTES + 1))):
            with self.subTest(invalid=invalid), self.assertRaises(ValueError):
                video.read_frame(Fragments(wire(*pair(), **invalid)[:56]))
        a, b = socket.socketpair()
        with a, b, self.assertRaises(TimeoutError):
            a.settimeout(0.05)
            video.read_frame(a)

    def test_alignment_formats_size_and_png_integrity(self):
        jpeg, png = pair()
        gray = np.zeros((8, 12), dtype=np.uint8)
        bad_crc = png[:-13] + bytes([png[-13] ^ 1]) + png[-12:]
        for j, p in ((jpeg[:-1], png), (encode(gray, "JPEG"), png),
                     (jpeg, encode(gray, "PNG")), (jpeg, png[:-1]), (jpeg, bad_crc),
                     (jpeg, pair(shape=(8, 10))[1]), pair(shape=(2, 2561)),
                     (b"\xff\xd8broken\xff\xd9", png)):
            with self.assertRaises(ValueError):
                video.read_frame(Fragments(wire(j, p)))
            with self.assertRaises(ValueError):
                video.RgbdServer(SID).publish(0, 0, j, p, 1000)

    def test_invalid_source_metadata_and_arrays(self):
        for kwargs in ({"fps": 0}, {"fps": float("nan")}, {"send_timeout": 0},
                       {"max_clients": 0}, {"port": 65536}):
            with self.assertRaises(ValueError):
                video.RgbdServer(SID, **kwargs)
        with self.assertRaises(ValueError):
            video.RgbdServer(uuid.UUID(int=0))
        server = video.RgbdServer(SID)
        rgb, depth = arrays()
        for color, raw in ((rgb.astype("f"), depth), (rgb[..., 1], depth),
                           (rgb, depth.astype("u1")), (rgb, depth[:, :-1]),
                           arrays(shape=(2, 2561))):
            with self.assertRaises(ValueError):
                server.publish_arrays(0, 0, color, raw, 1000)
        for number, stamp, units, rev in ((-1, 0, 1, 0), (0, 2**64, 1, 0),
                                          (0, 0, -1, 0), (0, 0, 1, 2**31)):
            with self.assertRaises(ValueError):
                server.publish_arrays(number, stamp, rgb, depth, units, rev)


class ServerTests(unittest.TestCase):
    def test_depth_keeps_all_uint16_values_including_zero_and_saturation(self):
        raw = np.arange(65536, dtype=np.uint16).reshape(256,256)
        rgb = np.zeros((256,256,3), dtype=np.uint8)
        with video.RgbdServer(SID, port=0) as server, connect(server.port) as client:
            server.publish_arrays(8, 3050, rgb, raw, 1000, 4)
            frame = video.read_frame(client)
            with Image.open(BytesIO(frame.depth_png)) as image:
                np.testing.assert_array_equal(np.asarray(image), raw)
            self.assertEqual((frame.frame_id, frame.timestamp_us, frame.revision), (8,3050,4))
            self.assertTrue(server.flush(1))

    def test_rejoin_waits_for_newest_array_after_idle(self):
        with video.RgbdServer(SID, port=0, fps=2) as server:
            with connect(server.port) as client:
                server.publish_arrays(1, 0, *arrays(), 1000)
                self.assertEqual(video.read_frame(client).frame_id, 1)
            deadline = time.monotonic() + 2
            while server.connected.is_set() and time.monotonic() < deadline:
                time.sleep(0.01)
            self.assertFalse(server.connected.is_set())
            server.publish_arrays(2, 1, *arrays(2), 1000)
            server.publish_arrays(3, 2, *arrays(3), 1000)
            with connect(server.port) as late:
                self.assertEqual(video.read_frame(late).frame_id, 3)

    def test_original_bytes_reconnect_and_idle_close(self):
        jpeg, png = pair()
        with video.RgbdServer(SID, port=0) as server:
            server.publish(5, 111, jpeg, png, 6553.5, 3)
            with connect(server.port) as first:
                frame = video.read_frame(first)
                self.assertEqual(frame, video.RgbdFrame(SID, 5, 111, 3, jpeg, png, 6553.5))
            with connect(server.port) as late:
                self.assertEqual(video.read_frame(late), frame)
                server.close()
                with self.assertRaises((EOFError, OSError)):
                    video.read_frame(late)
        self.assertFalse(server.connected.is_set())
        with self.assertRaises(RuntimeError):
            server.publish(6, 112, jpeg, png, 1000)

    def test_background_encode_copies_inputs_and_coalesces_burst(self):
        entered, release = threading.Event(), threading.Event()
        encode_pair = video._Arrays.encode
        encoded = []

        def held(pair, session):
            encoded.append(pair.frame_id)
            entered.set()
            release.wait(2)
            return encode_pair(pair, session)

        with patch.object(video._Arrays, "encode", held), video.RgbdServer(SID, port=0) as server:
            with connect(server.port) as client:
                rgb, raw = arrays(1)
                server.publish_arrays(1, 100, rgb, raw, 1000)
                self.assertTrue(entered.wait(1))
                rgb.fill(0)
                raw.fill(0)
                try:
                    for i in range(2, 101):
                        server.publish_arrays(i, i * 100, *arrays(i), 1000, 42)
                finally:
                    release.set()
                first = video.read_frame(client)
                self.assertEqual((first.frame_id, first.revision), (1, 0))
                with Image.open(BytesIO(first.depth_png)) as image:
                    np.testing.assert_array_equal(np.asarray(image), arrays(1)[1])
                with Image.open(BytesIO(first.rgb_jpeg)) as image:
                    self.assertGreater(image.getpixel((1, 1))[0], 200)
                final = video.read_frame(client)
                self.assertEqual((final.frame_id, final.timestamp_us, final.revision), (100, 10000, 42))
                self.assertEqual(encoded, [1, 100])

    def test_slow_client_times_out_independently(self):
        raw = np.random.default_rng(42).integers(0, 65536, (768, 1024), dtype=np.uint16)
        jpeg = encode(np.zeros((*raw.shape, 3), dtype=np.uint8), "JPEG")
        png = encode(raw, "PNG")
        with video.RgbdServer(SID, port=0, send_timeout=0.4) as server, socket.socket() as slow:
            slow.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 8192)
            slow.settimeout(3)
            slow.connect(("127.0.0.1", server.port))
            server.publish(0, 0, jpeg, png, 1000)
            self.assertEqual(slow.recv(1, socket.MSG_PEEK), b"G")
            with connect(server.port) as fast:
                self.assertEqual(video.read_frame(fast).frame_id, 0)
                server.publish(1, 1, *pair(1), 1000)
                self.assertEqual(video.read_frame(fast).frame_id, 1)
            deadline = time.monotonic() + 3
            while server.connected.is_set() and time.monotonic() < deadline:
                time.sleep(0.01)
            self.assertFalse(server.connected.is_set())
            with connect(server.port) as late:
                self.assertEqual(video.read_frame(late).frame_id, 1)


if __name__ == "__main__":
    unittest.main()
