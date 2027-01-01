"""CPU-only tests for GPS-SLAM dispatch, native packets and lifecycle boundaries."""
from contextlib import ExitStack, redirect_stderr
from io import BytesIO, StringIO
import os
from pathlib import Path
import struct
import tempfile
import threading
import time
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

import numpy as np
from PIL import Image

from app import gpsslam_mapper as gps, gpsslam_runtime as runtime, map_server
from app.frame_source import Calibration, IDENTITY, RgbdInput
from app.gaussian_stream import Kind, MapState
from tests.test_gaussian_stream import receive


def photo(i):
    depth = np.arange(256, dtype=np.uint16).reshape(16, 16) * 239
    rgb = np.arange(768, dtype=np.uint8).reshape(16, 16, 3)
    return RgbdInput(i, 100000 + i, rgb, depth)


def pose(step):
    return f"LIVE_POSE {step} 0 0 0 1 0 0 0 1 0 0 0 1\n".encode()


def update(step, progress=None):
    data = bytearray(gps.live_map_bytes(1, 1))
    struct.pack_into("<4f", data, 0, 0, 0, 1, .7)
    struct.pack_into("<6e", data, 16384, 1, 0, 0, 1, 0, 1)
    return (pose(step) + f"LIVE_MAP {step} 1\n".encode() + data +
            f"PROGRESS frame={progress or step} gs=1 keyframes=1 blocks_free=80 gpu_MB=1900\n".encode())


class GpsTests(unittest.TestCase):
    def setUp(self):
        self.cal = Calibration((613.9, 614.1, 324.9, 242.2), 999.99995, 640, 480)
        self.args = map_server.arguments(["--mapper", "gpsslam", "--batch", "3"])
        self.state = MapState(IDENTITY)
        self.stack = ExitStack()
        self.addCleanup(self.stack.close)
        self.stack.enter_context(patch.object(gps, "check_memory"))
        self.stack.enter_context(patch.object(gps, "TrainerRuntime",
                                            return_value=SimpleNamespace(template=None, exe="test", total_gpu=8000)))
        self.stack.enter_context(patch.object(gps, "training_config", return_value={}))
        src = SimpleNamespace(calibration=Calibration((10, 10, 8, 8), 1000, 16, 16))
        self.mapper = gps.GpsSlamMapper(src, self.state, None, self.args)

    def test_select_independent_of_camera_and_no_fallback(self):
        self.assertEqual(map_server.arguments([]).mapper, "fusion")
        for source in ("office0", "realsense", "upstream"):
            args = map_server.arguments(["--mapper", "gpsslam", "--source", source])
            map_server.MAPPERS[args.mapper].configure(args)
            self.assertEqual(args.tracking, "internal")
        for option in (["--gps-blocks", "16385"], ["--frames", "1"]):
            with self.assertRaises(ValueError):
                gps.GpsSlamMapper.configure(map_server.arguments(["--mapper", "gpsslam", *option]))
        self.args.gps_root = None
        with self.assertRaises(ValueError):
            runtime.TrainerRuntime(self.args)

    def test_cli_rejects_flags_owned_by_other_backends_in_any_order(self):
        for options in (["--mapper", "gpsslam", "--tracking", "dataset"],
                        ["--stride", "3", "--mapper=gpsslam"], ["--gps-blocks", "16384"]):
            with self.subTest(argv=options), redirect_stderr(StringIO()) as errors, self.assertRaises(SystemExit):
                map_server.arguments(options)
            self.assertIn("unrecognized arguments", errors.getvalue())

    def test_lossless_usb_and_original_recording(self):
        frame = photo(8)
        out = BytesIO()
        gps.write_input(out, gps.encode_input(frame), 3, True)
        packet = out.getvalue()
        i, final, nc, nd = struct.unpack_from("<4I", packet)
        self.assertEqual((i, final, len(packet)), (2, 1, 16+nc+nd))
        for payload, data in ((packet[16:16+nc], frame.rgb), (packet[16+nc:], frame.depth)):
            with Image.open(BytesIO(payload)) as img:
                np.testing.assert_array_equal(np.asarray(img), data)
        self.assertEqual(gps.encode_input(SimpleNamespace(jpeg=b"original", png=b"png")), (b"original", b"png"))

    def test_redirected_native_start_and_damaged_events(self):
        startup = b"\r[> ] Convert camera: 0/1" + b" " * 48000 + b"\r\nLIVE_READY\n"
        self.assertEqual(gps.read_event(BytesIO(startup)), ["LIVE_READY"])
        for invalid in (b"LIVE_READY", b"LIVE_MAP " + b"9"*8192+b"\n"):
            with self.assertRaises(ValueError):
                gps.read_event(BytesIO(invalid))
        with self.assertRaisesRegex(RuntimeError, "TRACK_NO_MATCH"):
            gps.read_event(BytesIO(b"GPS-SLAM failed: TRACK_NO_MATCH\n"))

    def test_corrupt_or_unconfirmed_update_cannot_advance_state(self):
        self.mapper.bridge.on_input(2, photo(10))
        for packet in (pose(1), pose(2)+b"LIVE_MAP 3 2\n", update(2)[:500],
                       update(2, 3),
                       pose(2)+b"LIVE_MAP 2 3000001\n", b"LIVE_PARTIAL 0 2\n"):
            with self.subTest(header=packet[:60]), self.assertRaises((ValueError, EOFError, MemoryError)):
                self.mapper._receive_step(BytesIO(packet), 2, True)
            self.assertEqual(self.state.revision, 0)
        self.assertTrue(self.mapper._receive_step(BytesIO(update(2)), 2, True))
        self.assertEqual(self.state.packet_after(0).source, (10, 100010))

    def test_truncation_retains_last_map_even_for_late_subscriber(self):
        self.mapper.bridge.on_input(4, photo(17))
        self.mapper._receive_step(BytesIO(update(4)), 4, False)
        with self.assertLogs("gpsslam", "WARNING"):
            self.assertFalse(self.mapper._receive_step(BytesIO(b"LIVE_PARTIAL 4 5\n"), 5, False))
        self.state.finish(partial=True)
        self.state.finish()
        self.assertEqual(self.state.packet_after(0).source, (17, 100017))
        for version, tag in (("gsp1", 0), ("gsp2", 1)):
            header, _, _ = receive(BytesIO(b"".join(self.state.packet_after(1).chunks(version))))
            self.assertEqual(header[:2], (Kind.COMPLETE, tag))

    def test_bounded_capture_preserves_source_association_and_final(self):
        frames = iter([photo(i) for i in [3, 5, 6, 8, 10, 11, 12]])
        source = SimpleNamespace(read=lambda: next(frames))
        received = []
        with gps.capture_ahead(source, self.mapper.bridge, 1000, 7, threading.Event()) as pairs:
            for step, frame_id, stamp, _ in pairs:
                received.append(frame_id)
                final = step == 7
                self.mapper._receive_step(BytesIO(update(step) if step in (4, 7) else pose(step)), step, final)
                if step == 4:
                    self.assertEqual(self.state.packet_after(0).source, (frame_id, stamp))
        self.assertEqual(received, [3, 5, 6, 8, 10, 11, 12])
        self.assertEqual(self.mapper.mapped, 7)

    def test_bounded_capture_cancels_a_blocked_camera_read(self):
        started = threading.Event()
        cancelled = threading.Event()

        class BlockedSource:
            def read(self):
                started.set()
                if not cancelled.wait(2):
                    raise TimeoutError("test source was not cancelled")
                raise InterruptedError("test source cancelled")
            def cancel(self):
                cancelled.set()

        manager = gps.capture_ahead(BlockedSource(), self.mapper.bridge, 12, 1, threading.Event())
        pairs = manager.__enter__()
        failure = []
        worker = threading.Thread(target=lambda: self._next_capture(pairs, failure), daemon=True)
        worker.start()
        self.assertTrue(started.wait(1))
        manager.__exit__(None, None, None)
        worker.join(1)
        self.assertFalse(worker.is_alive())
        self.assertTrue(cancelled.is_set())
        self.assertTrue(failure and isinstance(failure[0], InterruptedError))

    @staticmethod
    def _next_capture(pairs, failure):
        try:
            next(pairs)
        except BaseException as exc:
            failure.append(exc)

    def test_memory_warnings_on_start_and_during_blocked_io(self):
        self.enterContext(patch.object(runtime, "_last_memory_warning", 0.))
        for headroom in ((10239, 7000), (11000, 6143)):
            runtime._last_memory_warning = 0.
            with (
                    self.assertLogs("gpsslam", "WARNING") as warnings,
                    patch.object(runtime, "memory_mib", return_value=headroom),
                    patch.object(runtime.subprocess, "check_output", return_value=b"4096,8192\n")):
                self.assertEqual(runtime.preflight(0), 8192)
            self.assertIn("memory warning", warnings.output[0])
        with self.assertLogs("gpsslam", "WARNING") as warnings, \
                patch.object(runtime, "memory_mib", return_value=(14000, 12000)), \
                patch.object(runtime.subprocess, "check_output", return_value=b"4095,8192\n"):
            self.assertEqual(runtime.preflight(0),8192)
        self.assertIn("GPU memory warning", warnings.output[0])
        with patch.object(runtime, "memory_mib", return_value=(5350, 8000)):
            self.assertEqual(runtime.check_memory(extra_bytes=300 << 20), (5350, 8000))
        watch = runtime.TrainerRuntime.__new__(runtime.TrainerRuntime)
        proc = Mock()
        proc.poll.return_value = None
        watch.touched = time.monotonic()
        watch.failure = None
        done = threading.Event()
        watcher = threading.Thread(target=watch._watch, args=(proc, threading.Event(), done))
        with patch.object(runtime, "memory_mib", return_value=(9000, 9000)):
            watcher.start()
            time.sleep(.25)
            done.set()
            watcher.join(1)
        self.assertFalse(watcher.is_alive())
        proc.kill.assert_not_called()
        self.assertIsNone(watch.failure)

    def test_cancel_during_blocked_io_and_exclusive_gpu(self):
        stop = threading.Event()
        stop.set()
        proc = Mock()
        proc.poll.return_value = None
        watch = runtime.TrainerRuntime.__new__(runtime.TrainerRuntime)
        watch._watch(proc, stop, threading.Event())
        proc.kill.assert_called_once()
        with tempfile.TemporaryDirectory() as work, patch.object(runtime.tempfile, "gettempdir", return_value=work):
            with runtime._exclusive_gpu(0), self.assertRaises(RuntimeError), runtime._exclusive_gpu(0):
                self.fail("duplicate trainer")
            with runtime._exclusive_gpu(0):
                pass

    def test_device_intrinsics_and_both_depth_scales(self):
        self.stack.close()
        try:
            import yaml
        except ImportError:
            self.skipTest("PyYAML optional")
        args = map_server.arguments(["--mapper", "gpsslam", "--gps-preset", "balanced", "--batch", "3"])
        with tempfile.TemporaryDirectory() as work:
            path = Path(work) / "base.yaml"
            path.write_text("READER: {}\nMODEL: {}\nPIPE: {TSDF: {}, remove_configs: {}, vis_configs: {}}\n")
            for c in (self.cal, Calibration()):
                cfg = gps.training_config(path, c, args)
                reader, pipe = cfg["READER"], cfg["PIPE"]
                self.assertEqual(reader["image_shape"], [c.width, c.height])
                self.assertEqual(reader["intrinsics"], list(c.intrinsics))
                self.assertEqual((reader["depth_scale"], pipe["stream_depth_scale"]), (c.units, c.units))
                self.assertEqual((pipe["local_opt_iters"], cfg["MODEL"]["sh_degree"]), (36, 2))
                self.assertTrue(reader["stream_frames"] and pipe["live_rgbd"])
                self.assertFalse(pipe["TSDF"]["use_gt_pose"] or pipe["save_after_train"])
                self.assertEqual(pipe["local_opt_interval"] % pipe["localframe_cam_window_interval"], 0)

    @unittest.skipUnless(os.environ.get("OFFICE0_INPUT"), "set OFFICE0_INPUT to check Replica alignment")
    def test_gravity_alignment_is_display_only(self):
        self.args.rgbd_dir = os.environ["OFFICE0_INPUT"]
        gps.GpsSlamMapper.configure(self.args)
        source = map_server.open_camera(self.args, self.stack)
        self.assertIsNone(source.read().pose)
        self.assertIsNone(source.read().pose)
        np.testing.assert_allclose(source.placement.forward, source.placement.look, atol=1e-6)
        self.assertAlmostEqual(np.dot(source.placement.up, source.placement.look), 0, places=5)
