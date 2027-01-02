"""Exercise the desktop camera consumer without launching a GUI."""
import io
import queue
import threading
import time
import unittest
import uuid
from unittest.mock import patch

import numpy as np
from PIL import Image

from app import rgbd_preview as preview
from app.rgbd_stream import RgbdFrame, RgbdServer


def pair(depth=2100):
    rgb = np.zeros((8, 12, 3), dtype=np.uint8)
    rgb[:, :, 1] = 192
    z = np.full((8, 12), depth, dtype=np.uint16)
    z[0, 0] = 0
    return rgb, z


def encode(image, fmt):
    buf = io.BytesIO()
    Image.fromarray(image).save(buf, fmt)
    return buf.getvalue()


class PreviewTests(unittest.TestCase):
    def test_complete_waits_for_display_but_eof_and_stop_cancel(self):
        for line in (b"complete 47\n", b"complete\n", b"stop\n", b""):
            feed = preview.PreviewFeed("localhost", 0, uuid.uuid4(), 1)
            feed.last_id = 47
            with patch.object(preview.sys, "stdin") as stdin:
                def eof(_):
                    self.assertFalse(feed.stop.is_set())
                    self.assertTrue(feed.complete.is_set())
                    self.assertIsNone(feed.result(41, feed.deadline - 1))
                    self.assertEqual(feed.result(47, feed.deadline - 1), "drained")
                    return b""
                stdin.buffer.raw.readline.side_effect = [line, b""]
                if line.startswith(b"complete"):
                    commands = iter((line, None))
                    stdin.buffer.raw.readline.side_effect = lambda n: next(commands) or eof(n)
                preview.monitor_stdin(feed)
            self.assertTrue(feed.stop.is_set())
            self.assertEqual(feed.complete.is_set(), line.startswith(b"complete"))

    def test_last_frame_arrives_after_map_complete(self):
        feed = preview.PreviewFeed("localhost", 0, uuid.uuid4(), 1)
        feed.last_id = 41
        feed.finish(47)
        self.assertIsNone(feed.result(41, feed.deadline - 1))
        feed.last_id = 47
        self.assertIsNone(feed.result(41, feed.deadline - .1))
        self.assertEqual(feed.result(41, feed.deadline), "timeout")
        self.assertEqual(feed.result(47, feed.deadline), "drained")

    def test_finish_wakes_slow_decoder_without_dropping_the_last_pair(self):
        sid = uuid.uuid4()
        feed = preview.PreviewFeed("localhost", 0, sid, 1)
        rgb, z = pair()
        jpg, png = encode(rgb, "JPEG"), encode(z, "PNG")
        worker = threading.Thread(target=feed.decode, daemon=True)
        worker.start()
        try:
            for number in (41, 47):
                feed.last_id = number
                feed.pending.put((RgbdFrame(sid, number, number*1000, 3, jpg, png, 1000), 0))
                if number == 41:
                    self.assertEqual(feed.frames.get(timeout=1)[0], 41)
            feed.finish(47)
            self.assertEqual(feed.frames.get(timeout=.6)[:3], (47, 3, 47000))
        finally:
            feed.stop.set()
            worker.join(timeout=1)
        self.assertFalse(worker.is_alive())

    def test_depth_conversion_palette_and_scale(self):
        rgb, z = pair()
        frame = RgbdFrame(uuid.uuid4(), 11, 0, 3, encode(rgb, "JPEG"), encode(z, "PNG"), 1000)
        a, b, wh, center = preview.decode_pair(frame, (12, 8))
        self.assertEqual(wh, (12,8))
        self.assertEqual(a.size, b.size)
        self.assertAlmostEqual(center, 2.1, places=5)
        self.assertEqual(b.getpixel((0,0)), (13,20,29))
        self.assertGreater(a.getpixel((1,1))[1], 180)
        self.assertEqual(b.getpixel((5,5)), tuple(preview.PALETTE[int(2.1 * 255 / 6)]))

    def test_no_backlog(self):
        q = queue.Queue(maxsize=1)
        for n in range(500):
            preview.replace_latest(q, n)
        self.assertEqual(q.get_nowait(), 499)
        self.assertTrue(q.empty())

    def test_session_validation_and_reconnect(self):
        sid = uuid.uuid4()
        with RgbdServer(sid, port=0) as video:
            feed = preview.PreviewFeed("127.0.0.1", video.port, uuid.uuid4(), 12)
            worker = threading.Thread(target=feed.receive, daemon=True)
            worker.start()
            try:
                video.publish_arrays(1, 123, *pair(), 1000, 5)
                until = time.monotonic() + 2
                while "不匹配" not in feed.status and time.monotonic() < until:
                    time.sleep(.01)
                self.assertIn("不匹配", feed.status)
                self.assertEqual(feed.received, 0)
                feed.session = sid
                self.assertEqual(feed.pending.get(timeout=3)[0].revision, 5)
            finally:
                feed.stop.set()
        worker.join(timeout=2)
        self.assertFalse(worker.is_alive())

    def test_clock_rewind_does_not_replace_valid_pair_or_consume_frame_id(self):
        sid = uuid.uuid4()
        with RgbdServer(sid, port=0, fps=60) as video:
            feed = preview.PreviewFeed("127.0.0.1", video.port, sid, 12)
            worker = threading.Thread(target=feed.receive, daemon=True)
            worker.start()
            try:
                video.publish_arrays(4, 400, *pair(), 1000)
                self.assertEqual(feed.pending.get(timeout=2)[0].frame_id, 4)
                video.publish_arrays(5, 300, *pair(), 1000)
                until = time.monotonic() + 2
                while not feed.clock_errors and time.monotonic() < until:
                    time.sleep(.005)
                self.assertEqual((feed.clock_errors, feed.last_id, feed.received), (1, 4, 1))
                self.assertTrue(feed.pending.empty())
                video.publish_arrays(5, 500, *pair(), 1000)
                self.assertEqual(feed.pending.get(timeout=2)[0].timestamp_us, 500)
                self.assertEqual((feed.last_id, feed.received, feed.discarded), (5, 2, 1))
            finally:
                feed.stop.set()
        worker.join(timeout=2)
        self.assertFalse(worker.is_alive())

    def test_real_array_api_and_final_pair_at_low_display_rate(self):
        sid = uuid.uuid4()
        with RgbdServer(sid, port=0, fps=30) as video:
            feed = preview.PreviewFeed("127.0.0.1", video.port, sid, 3)
            workers = [threading.Thread(target=fn,daemon=True) for fn in (feed.receive, feed.decode)]
            for worker in workers:
                worker.start()
            try:
                video.publish_arrays(101, 1000000, *pair(), 1000, 1)
                first = feed.frames.get(timeout=2)
                self.assertEqual(first[:3], (101,1,1000000))
                video.publish_arrays(102, 1100000, *pair(3500), 1000, 2)
                final = feed.frames.get(timeout=2)
                self.assertEqual(final[:3], (102,2,1100000))
                self.assertEqual(final[4][3], 3.5)
            finally:
                feed.stop.set()
        for worker in workers:
            worker.join(timeout=2)
            self.assertFalse(worker.is_alive())


if __name__ == "__main__":
    unittest.main()
