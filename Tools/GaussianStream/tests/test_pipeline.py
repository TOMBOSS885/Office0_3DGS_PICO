"""Short camera -> mapper -> map client + camera monitor loop, no XR or hardware."""
from contextlib import ExitStack, contextmanager, redirect_stdout
from io import StringIO
from importlib.util import find_spec
import os
import socket
import struct
import threading
import time
import uuid
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

import numpy as np

from app import camera_relay
from app import map_server
from app.camera_relay import RemoteCamera, relay_server
from app.frame_source import Calibration, ReplicaSource, IDENTITY
from app.gaussian_stream import MapState, StreamServer, Kind
from app.map_server import MappingPipeline
from app.rgbd_stream import RgbdFrame, RgbdServer, read_frame
from tests.test_gaussian_stream import connect, receive


class PipelineTests(unittest.TestCase):
    def test_registered_mapper_uses_shared_source_and_state_without_opening_devices(self):
        # A third backend can reuse a flag name with its own default.
        backend = Mock()
        backend.options.side_effect = lambda parser: parser.add_argument("--stride", type=int, default=101)
        backend.configure.side_effect = lambda args: setattr(args, "tracking", "internal")
        source = SimpleNamespace(placement=IDENTITY, calibration=Calibration())
        stop = threading.Event()
        backend.return_value.run.side_effect = lambda src, fps, event: event.set()
        with (patch.dict(map_server.MAPPERS, extra_mapper=backend),
              patch.object(map_server, "open_camera", return_value=source),
              patch.object(map_server, "StreamServer") as maps,
              patch.object(map_server, "RgbdServer") as cameras,
              redirect_stdout(StringIO())):
            args = map_server.arguments(["--mapper", "extra_mapper", "--frames", "2"])
            map_server.serve(args, stop)
        self.assertEqual(args.stride, 101)
        self.assertFalse(hasattr(args, "gps_preset"))
        self.assertEqual(map_server.arguments([]).stride, 7)
        state = maps.call_args.args[0]
        self.assertEqual(cameras.call_args.args[0], state.session)
        backend.assert_called_once_with(source, state, cameras.return_value.__enter__.return_value, args)
        backend.return_value.run.assert_called_once_with(source, args.fps, stop)

    def test_plaintext_bind_policy_identifies_loopback(self):
        self.assertTrue(map_server._is_loopback_bind("127.0.0.1"))
        self.assertTrue(map_server._is_loopback_bind("::1"))
        self.assertTrue(camera_relay._is_loopback_bind("localhost"))
        self.assertFalse(map_server._is_loopback_bind("10.42.0.20"))
        self.assertFalse(camera_relay._is_loopback_bind("0.0.0.0"))

    def test_service_stop_cancels_a_blocked_lightweight_source(self):
        stop = threading.Event()
        cancelled = threading.Event()
        started = threading.Event()
        source = SimpleNamespace(calibration=Calibration(), total=0)
        source.cancel = cancelled.set

        def read():
            started.set()
            if not cancelled.wait(2):
                raise TimeoutError("source was not cancelled")
            raise InterruptedError("source cancelled")
        source.read = read
        state = MapState(IDENTITY)
        args = SimpleNamespace(source="realsense", tracking="dataset", fps=8, frames=0,
                               batch=4, stride=7, voxel_mm=16, max_points=1000)
        pipeline = MappingPipeline(source, state, None, args)
        def run():
            with map_server.source_stop_scope(source, stop):
                pipeline.run(source, 8, stop)
        worker = threading.Thread(target=run, daemon=True)
        worker.start()
        self.assertTrue(started.wait(1))
        stop.set()
        worker.join(1)
        self.assertFalse(worker.is_alive())
        self.assertTrue(cancelled.is_set())

    def test_finite_capture_releases_watcher_before_service_shutdown(self):
        stop = threading.Event()
        source = SimpleNamespace(cancel=Mock())
        previous = set(threading.enumerate())
        try:
            with map_server.source_stop_scope(source, stop):
                watchers = [t for t in threading.enumerate()
                            if t not in previous and t.name == "source-cancel"]
                self.assertEqual(len(watchers), 1)
            self.assertFalse(watchers[0].is_alive())
            self.assertFalse(stop.is_set())
            source.cancel.assert_not_called()
        finally:
            stop.set()

    def test_remote_camera_retries_initial_connection(self):
        camera = RemoteCamera("127.0.0.1", 1)
        thread = Mock()
        with (
                patch.object(camera, "_connect", side_effect=[OSError("late camera"), None]) as connect,
                patch.object(camera_relay.threading, "Thread", return_value=thread)):
            camera.__enter__()
            self.assertEqual(connect.call_count, 2)
            thread.start.assert_called_once()
            camera.__exit__()
            thread.join.assert_called_once()

    def test_cancel_at_initial_handshake_closes_socket(self):
        stop = threading.Event()
        camera = RemoteCamera("127.0.0.1", 1, stop)
        camera.sock = Mock()
        with patch.object(camera, "_connect", side_effect=stop.set), self.assertRaises(InterruptedError):
            camera.__enter__()
        camera.sock.close.assert_called_once()
        self.assertFalse(hasattr(camera, "thread"))

    def test_cancel_wakes_remote_read_without_link_failure_or_stale_pair(self):
        for pending in (None, object()):
            camera = RemoteCamera("127.0.0.1", 1)
            camera.pending = pending
            camera.cancel()
            self.assertIsNone(camera.pending)
            with self.assertRaises(InterruptedError):
                camera.read()
        # A real failure still propagates as a failure.
        camera = RemoteCamera("127.0.0.1", 1)
        camera.failure = EOFError("disconnected")
        with self.assertRaisesRegex(ConnectionError, "disconnected"):
            camera.read()

    def test_stop_interrupts_stalled_calibration_without_starting_a_mapper(self):
        stop = threading.Event()
        args = map_server.arguments(["--source", "upstream", "--camera-host", "127.0.0.1"])
        args.stop_event = stop
        entered = threading.Event()
        errors = []

        def connect():
            with ExitStack() as stack:
                try:
                    map_server.open_camera(args, stack)
                except Exception as error:
                    errors.append(error)

        read_exact = camera_relay.read_exact

        def stalled(sock, size):
            entered.set()
            return read_exact(sock, size)

        client, remote = socket.socketpair()
        with (client, remote, patch.object(socket, "create_connection", return_value=client),
              patch.object(camera_relay, "read_exact", stalled)):
            worker = threading.Thread(target=connect, daemon=True)
            worker.start()
            self.assertTrue(entered.wait(1))
            stop.set()
            worker.join(timeout=1)
            self.assertFalse(worker.is_alive())
            self.assertEqual(len(errors), 1)
            self.assertIsInstance(errors[0], InterruptedError)
            self.assertEqual(client.fileno(), -1)

    def test_finite_input_closes_while_final_map_stays_available(self):
        source_closed = threading.Event()
        stop = threading.Event()
        source = SimpleNamespace(calibration=Calibration(width=32, height=24), total=1)
        source.read = lambda: SimpleNamespace(
            frame_id=0, timestamp_us=123, pose=np.eye(4),
            rgb=np.ones((24,32,3), np.uint8), depth=np.full((24,32),4000,np.uint16))

        @contextmanager
        def capture():
            try:
                yield source
            finally:
                source_closed.set()

        args = SimpleNamespace(source="upstream", tracking="odometry", fps=8, frames=1, batch=4,
                               stride=7, voxel_mm=16, max_points=1000, depth_units=6553.5,
                               start=0, shape=None, no_preview=True, protocol="gsp2",
                               bind="127.0.0.1", port=0, send_timeout=3)
        def open_source(options, stack):
            options.tracking = "dataset"  # fixed pose only in this lifecycle fixture
            return stack.enter_context(capture())

        with patch.object(map_server, "open_camera", open_source), redirect_stdout(StringIO()) as out:
            worker = threading.Thread(target=map_server.serve, args=(args,stop), daemon=True)
            worker.start()
            try:
                end = time.monotonic() + 3
                while "\n" not in out.getvalue() and time.monotonic() < end:
                    time.sleep(.01)
                address = ("127.0.0.1", int(out.getvalue().split()[1]))
                with socket.create_connection(address, timeout=3) as client:
                    self.assertTrue(source_closed.wait(3))
                self.assertTrue(worker.is_alive())
                with socket.create_connection(address, timeout=3) as late, late.makefile("rb") as reader:
                    header, blocks, body = receive(reader)
                    self.assertEqual(header[0], Kind.SNAPSHOT)
                    self.assertTrue(blocks)
                    self.assertEqual(struct.unpack_from("<QQ", body), (0,123))
                    self.assertEqual(receive(reader)[0][0], Kind.COMPLETE)
            finally:
                stop.set()
                worker.join(timeout=3)
            self.assertFalse(worker.is_alive())

    def test_camera_rejects_restarted_session_and_changed_calibration(self):
        calibration = Calibration((15,15,7,7), 1000, 16,16)
        rgb = np.zeros((16,16,3), np.uint8)
        depth = np.full((16,16), 1500, np.uint16)
        for mismatch in ("camera", "calibration"):
            with self.subTest(mismatch=mismatch), relay_server(calibration,"127.0.0.1",0,60) as relay:
                with RemoteCamera("127.0.0.1",relay.port) as camera:
                    relay.publish_arrays(0,100,rgb,depth,1000)
                    self.assertEqual(camera.read().frame_id,0)
                    if mismatch == "camera":
                        relay.session = uuid.uuid4()
                        relay.publish_arrays(1,200,rgb,depth,1000)
                    else:
                        different = Calibration((14,14,7,7), 1000, 16,16)
                        relay._preamble = relay_server(different,"127.0.0.1",0,60)._preamble
                        camera.sock.shutdown(socket.SHUT_RDWR)
                    camera.thread.join(timeout=3)
                    self.assertFalse(camera.thread.is_alive())
                    with self.assertRaisesRegex(ConnectionError, "upstream .* changed"):
                        camera.read()

    def test_upstream_bad_image_retries_then_recovers(self):
        calibration = Calibration((15,15,7,7), 1000, 16,16)
        rgb = np.zeros((16,16,3), np.uint8)
        depth = np.full((16,16), 1500, np.uint16)
        with relay_server(calibration,"127.0.0.1",0,60) as relay, \
                RemoteCamera("127.0.0.1",relay.port) as camera:
            relay.publish_arrays(0,100,rgb,depth,1000)
            self.assertEqual(camera.read().frame_id,0)
            # Damage the server-to-client PNG once, then resend the same
            # valid latest frame from the relay on the next connection.
            chunks = RgbdFrame.chunks
            attempts = []
            def damage_once(pair):
                header, jpeg, png = chunks(pair)
                attempts.append(pair.frame_id)
                if len(attempts) == 1:
                    png = png[:-13] + bytes([png[-13] ^ 1]) + png[-12:]
                return (header, jpeg, png)
            with patch.object(RgbdFrame, "chunks", damage_once), self.assertLogs("camera","WARNING") as logs:
                relay.publish_arrays(1,200,rgb,depth,1000)
                received = camera.read()
            self.assertIn("invalid camera packet", logs.output[0])
            self.assertEqual((received.frame_id, camera.reconnects, attempts), (1, 1, [1,1]))
            np.testing.assert_array_equal(received.depth, depth)

    def test_upstream_rejoin_ignores_duplicate_and_rejects_rewound_clock(self):
        calibration = Calibration((15,15,7,7), 1000, 16,16)
        rgb = np.zeros((16,16,3), np.uint8)
        depth = np.full((16,16), 1500, np.uint16)
        with relay_server(calibration, "127.0.0.1", 0, 60) as relay, \
                RemoteCamera("127.0.0.1", relay.port) as camera:
            relay.publish_arrays(0, 100, rgb, depth, 1000)
            self.assertEqual(camera.read().frame_id, 0)
            with self.assertLogs("camera","WARNING"):
                camera.sock.shutdown(socket.SHUT_RDWR)
                end = time.monotonic() + 3
                while not camera.reconnects and time.monotonic() < end:
                    time.sleep(.01)
                self.assertEqual(camera.reconnects,1)
            relay.publish_arrays(2, 300, rgb, depth, 1000)
            self.assertEqual(camera.read().frame_id, 2)
            relay.publish_arrays(3, 250, rgb, depth, 1000)
            with self.assertRaisesRegex(ConnectionError, "timestamp regressed"):
                camera.read()

    def test_bad_depth_and_failed_tracking_never_advance_the_map_source(self):
        state = MapState(IDENTITY)
        opts = SimpleNamespace(voxel_mm=16, stride=7, max_points=1000, tracking="dataset", batch=4, frames=4)
        pipeline = MappingPipeline(SimpleNamespace(calibration=Calibration(width=32, height=24)), state, None, opts)
        photo = SimpleNamespace(rgb=np.ones((24,32,3), np.uint8), depth=np.full((24,32),4000,np.uint16),
                                pose=np.eye(4), frame_id=0, timestamp_us=1000)
        pipeline.process(photo, False)
        photo.frame_id, photo.timestamp_us = 1, 2000
        photo.rgb.fill(128)
        pipeline.process(photo, False)
        photo.frame_id, photo.timestamp_us = 2, 3000
        photo.depth.fill(0)
        pipeline.process(photo, False)
        photo.frame_id, photo.timestamp_us, photo.pose = 3, 4000, None
        with self.assertLogs("mapping", "WARNING"):
            pipeline.process(photo, True)
        self.assertEqual((pipeline.read,pipeline.integrated,pipeline.no_depth,pipeline.lost), (4,2,1,1))
        self.assertEqual(state.packet_after(1).source,(1,2000))

    def test_invalid_fusion_metadata_never_advances_tracker_or_preview(self):
        opts = map_server.arguments(["--tracking", "dataset"])
        source = SimpleNamespace(calibration=Calibration(width=32, height=24))
        video, state = Mock(), MapState(IDENTITY)
        pipeline = MappingPipeline(source, state, video, opts)
        photo = SimpleNamespace(rgb=np.ones((24,32,3), np.uint8), depth=np.full((24,32),4000,np.uint16),
                                pose=np.eye(4), frame_id=12, timestamp_us=800)
        pipeline.process(photo, False)
        pipeline.tracker = Mock()
        for changes in (dict(frame_id=12), dict(timestamp_us=799), dict(timestamp_us=800),
                        dict(timestamp_us=2**64-1), dict(frame_id=True), dict(rgb=photo.rgb[:10]),
                        dict(depth=photo.depth.astype(np.float32))):
            fields = vars(photo) | dict(frame_id=13, timestamp_us=900) | changes
            with self.subTest(field=next(iter(changes))), self.assertRaises(ValueError):
                pipeline.process(SimpleNamespace(**fields), True)
        pipeline.tracker.track.assert_not_called()
        video.publish_input.assert_called_once()
        self.assertEqual((pipeline.read, pipeline.previous_id, pipeline.previous_stamp, state.revision),
                         (1, 12, 800, 1))

    @unittest.skipUnless(os.environ.get("OFFICE0_INPUT") and find_spec("cv2"),
                         "set OFFICE0_INPUT and install OpenCV for the network test")
    def test_upstream_rgbd_odometry_and_dual_outputs(self):
        src = ReplicaSource(os.environ["OFFICE0_INPUT"], Calibration(), dataset_pose=False)
        opts = SimpleNamespace(voxel_mm=16, stride=7, max_points=250000, tracking="odometry",
                               batch=4, frames=12)
        state = MapState(IDENTITY, max_points=opts.max_points)
        with ExitStack() as stack:
            use = stack.enter_context
            relay = use(relay_server(src.calibration, "127.0.0.1", 0, 60))
            remote = use(RemoteCamera("127.0.0.1", relay.port))
            self.assertEqual(remote.calibration, src.calibration)
            maps = use(StreamServer(state, port=0, announce_camera=True, protocol="gsp2"))
            video = use(RgbdServer(state.session, port=0, fps=60))
            client = use(connect(maps))
            reader = use(client.makefile("rb"))
            monitor = use(connect(video))
            mapping = MappingPipeline(remote, state, video, opts)
            counts = {}

            def packet(kind, source=None):
                while True:
                    (got, _, session, rev, _), data, body = receive(reader)
                    self.assertEqual(session, state.session.bytes)
                    if got != Kind.HEARTBEAT:
                        self.assertEqual((got, rev), (kind, state.revision))
                        if source is not None:
                            self.assertEqual(struct.unpack_from("<QQ", body), source)
                        return data

            for i in range(opts.frames):
                photo = src.read()
                frame_id = i if i < 6 else i + 2
                relay.publish(frame_id, photo.timestamp_us, photo.jpeg, photo.png, src.calibration.units)
                frame = remote.read()
                self.assertIsNone(frame.pose)
                np.testing.assert_array_equal(photo.depth, frame.depth)
                np.testing.assert_array_equal(photo.rgb, frame.rgb)
                prior = state.revision
                mapping.process(frame, i + 1 == opts.frames)
                pair = read_frame(monitor)
                self.assertEqual((pair.session, pair.frame_id, pair.revision, pair.timestamp_us),
                                 (state.session, frame_id, state.revision, photo.timestamp_us))
                self.assertEqual((pair.rgb_jpeg, pair.depth_png), (photo.jpeg, photo.png))
                if state.revision > prior:
                    delta = packet(Kind.DELTA if prior else Kind.SNAPSHOT, (pair.frame_id, pair.timestamp_us))
                    counts.update({k: n for k, (n, _) in delta.items()})
                    self.assertEqual(sum(counts.values()), mapping.mapper.count)
            state.finish()
            packet(Kind.COMPLETE)
            self.assertEqual((mapping.integrated, mapping.lost, state.revision), (12, 0, 4))
            self.assertEqual(mapping.input_gaps, 2)
            print(f"TCP camera -> odometry -> TCP map + RGB-D: {mapping.integrated} pairs, "
                  f"{state.revision} maps, {mapping.mapper.count} splats")
