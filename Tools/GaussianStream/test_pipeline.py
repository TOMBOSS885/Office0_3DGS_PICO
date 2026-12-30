"""Short camera -> mapper -> map client + camera monitor loop, no XR or hardware."""
from contextlib import ExitStack
from importlib.util import find_spec
import os
import socket
import struct
import time
import uuid
from types import SimpleNamespace
import unittest

import numpy as np

if __package__:
    from .camera_relay import RemoteCamera, relay_server
    from .frame_source import Calibration, ReplicaSource, IDENTITY
    from .gaussian_stream import MapState, StreamServer, Kind
    from .map_server import MappingPipeline
    from .rgbd_stream import RgbdServer, read_frame
    from .test_gaussian_stream import connect, receive
else:
    from camera_relay import RemoteCamera, relay_server
    from frame_source import Calibration, ReplicaSource, IDENTITY
    from gaussian_stream import MapState, StreamServer, Kind
    from map_server import MappingPipeline
    from rgbd_stream import RgbdServer, read_frame
    from test_gaussian_stream import connect, receive


class PipelineTests(unittest.TestCase):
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
            # Corrupt only the next complete pair at the wire boundary.
            with camera.ready:
                camera.sock.sendall(b"GSV1" + b"bad")
            relay.publish_arrays(1,200,rgb,depth,1000)
            self.assertEqual(camera.read().frame_id,1)
            self.assertGreaterEqual(camera.reconnects,1)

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
        pipeline = MappingPipeline(SimpleNamespace(calibration=Calibration()), state, None, opts)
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
